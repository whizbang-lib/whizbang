// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>
/// Protected perspective documents on the EF Core driver (#2918): a perspective applies events into a model with
/// protected members; its row holds no plaintext for a ciphertext member, a plaintext member is stored and queried as any
/// other, a lens read returns plaintext, a destroyed key reads its members redacted and the rest intact, and a service
/// whose default storage flips reads every row already written and rewrites it in the new form.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedDocuments.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/ProtectedDocumentMembers.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[Category("Shard4")]
public class ProtectedProjectionsTests : EFCoreTestBase {
  private const string PERSPECTIVE = "Whizbang.Data.EFCore.Postgres.Tests.DataProtection.ProtectedAccountPerspective";
  private const string EMAIL = "ada@example.com";
  private const int SCORE = 31415;
  private PerTestDatabase _keys;
  private string _keyEncryptionKey = null!;

  [Before(Test)]
  public async Task CreateKeyDatabaseAsync() {
    _keys = await PerTestDatabaseFactory.CreateAsync("keys");
    _keyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  }

  [After(Test)]
  public async Task DropKeyDatabaseAsync() {
    if (_keys.Name is not null) {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(_keys.Name);
    }
  }

  [Test]
  public async Task AppliedModel_StoresNoPlaintextForACiphertextMember_AndALensReadReturnsPlaintextAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);

    await _applyAsync(provider, _opened(account));

    var row = await _rowTextAsync(account);
    await Assert.That(row).DoesNotContain(EMAIL).And.DoesNotContain(SCORE.ToString(System.Globalization.CultureInfo.InvariantCulture));
    await Assert.That(row).Contains("\"Nickname\": \"Ada\"").And.Contains("\"Region\": \"GB\"").And.Contains("\"ct\"");
    await Assert.That(await _lensReadAsync(provider, account)).IsEqualTo(_model(account));
  }

  [Test]
  public async Task APlaintextMember_IsQueryableAsToday_AndTheRowItFindsReadsInPlaintextAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));

    await using var scope = provider.CreateAsyncScope();
    var lens = _lens(scope);
    var found = await lens.Query.Where(r => r.Data.Nickname == "Ada" && r.Id == account).Select(r => r.Data).ToListAsync();

    await Assert.That(found).IsEquivalentTo([_model(account)]);
  }

  [Test]
  public async Task AfterAClassIsDestroyed_TheLensReadsItsMembersRedacted_AndTheRestIntactAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));

    await provider.GetRequiredService<ISubjectKeyStore>().DestroyAsync(account, DataClass.PersonalData);

    // A date reads as its own default, not as the epoch its canonical number would otherwise give. An optional date reads
    // as its type's default too through Entity Framework, whose canonical reader has no null to return (documented).
    await Assert.That(await _lensReadAsync(provider, account))
      .IsEqualTo(_model(account) with { Email = null, OpenedAt = default, ClosedAt = DateTime.MinValue });
  }

  [Test]
  [Arguments("Ciphertext", "Plaintext")]
  [Arguments("Plaintext", "Ciphertext")]
  public async Task FlippingTheDefault_ReadsTheRowsAlreadyWritten_AndARebuildRewritesThemInTheNewFormAsync(string before, string after) {
    var account = Guid.CreateVersion7();
    await using (var writtenUnder = await _serviceAsync(before)) {
      await _applyAsync(writtenUnder, _opened(account));
    }
    await using var flipped = await _serviceAsync(after);

    var read = await _lensReadAsync(flipped, account);
    await _applyAsync(flipped, _opened(account) with { Region = "FR" });

    await Assert.That(read).IsEqualTo(_model(account));
    await Assert.That((await _rowTextAsync(account)).Contains(EMAIL, StringComparison.Ordinal)).IsEqualTo(after == "Plaintext");
    await Assert.That(await _lensReadAsync(flipped, account)).IsEqualTo(_model(account) with { Region = "FR" });
  }

  [Test]
  public async Task AProtectedModel_WrittenOutsideThePipeline_Throws_RatherThanStorePlaintextAsync() {
    var written = await Task.Run(() => Assert.Throws<ProtectedDataException>(() => PerspectiveDocumentSerialization.Serialize(_model(Guid.CreateVersion7()))));

    await Assert.That(written.Message).Contains("outside the perspective pipeline");
  }

  private static readonly DateTime _openedAt = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
  private static readonly DateTime _closedAt = new(2026, 9, 10, 11, 12, 13, DateTimeKind.Utc);

  private static ProtectedAccountOpened _opened(Guid account, string email = EMAIL) =>
    new() { AccountId = account, Email = email, Nickname = "Ada", Score = SCORE, Region = "GB", OpenedAt = _openedAt, ClosedAt = _closedAt };

  private static ProtectedAccountModel _model(Guid account, string email = EMAIL) =>
    new() { AccountId = account, Email = email, Nickname = "Ada", Score = SCORE, Region = "GB", OpenedAt = _openedAt, ClosedAt = _closedAt };

  private static async Task<ProtectedAccountModel?> _lensReadAsync(ServiceProvider provider, Guid account) {
    await using var scope = provider.CreateAsyncScope();
    return await _lens(scope).GetByIdAsync(account);
  }

  private static EFCorePostgresLensQuery<ProtectedAccountModel> _lens(AsyncServiceScope scope) {
    var context = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
    return new(context, _tableOf(context));
  }

  private static string _tableOf(DbContext context) =>
    context.Model.FindEntityType(typeof(PerspectiveRow<ProtectedAccountModel>))!.GetTableName()!;

  // An event appended to the stream and the perspective rebuilt over it: the perspective pipeline applying the stream.
  private static async Task _applyAsync(ServiceProvider provider, ProtectedAccountOpened opened) {
    await using (var scope = provider.CreateAsyncScope()) {
      await scope.ServiceProvider.GetRequiredService<IEventStore>().AppendAsync(opened.AccountId, new MessageEnvelope<ProtectedAccountOpened> {
        MessageId = MessageId.New(),
        Payload = opened,
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [],
      });
    }
    var rebuilder = new PerspectiveRebuilder(provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<ILogger<PerspectiveRebuilder>>());
    var result = await rebuilder.RebuildStreamsAsync(PERSPECTIVE, [opened.AccountId], CancellationToken.None);
    await Assert.That(result.Success).IsTrue()
      .Because((result.Error ?? string.Empty) + " " + string.Join(" | ", provider.GetRequiredService<FailureLog>().Entries));
  }

  private async Task<string> _rowTextAsync(Guid account) {
    await using var context = CreateDbContext();
    var table = _tableOf(context);
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return await connection.ExecuteScalarAsync<string>($"SELECT row_to_json(t)::text FROM \"{table}\" t WHERE id = @account", new { account }) ?? "";
  }

  private async Task<ServiceProvider> _serviceAsync(
      string? defaultStorage, DbCommandInterceptor? capture = null, Func<ISubjectKeyStore, ISubjectKeyStore>? keyStore = null) {
    var services = new ServiceCollection();
    var failures = new FailureLog();
    services.AddSingleton(failures);
    services.AddLogging(builder => builder.AddProvider(failures));
    var settings = new Dictionary<string, string?>();
    if (defaultStorage is not null) {
      settings["Whizbang:DataProtection:DefaultProjectionStorage"] = defaultStorage;
    }
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    services.AddScoped(sp => {
      var options = new DbContextOptionsBuilder<WorkCoordinationDbContext>(DbContextOptions).UseApplicationServiceProvider(sp);
      if (capture is not null) {
        options.AddInterceptors(capture);
      }
      return new WorkCoordinationDbContext(options.Options);
    });
    services.AddScoped<DbContext>(sp => sp.GetRequiredService<WorkCoordinationDbContext>());
    services.AddScoped<IEventStore>(sp => new EFCoreEventStore<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions(),
      protectedPayloads: sp.GetRequiredService<ProtectedPayloadLeases>()));
    services.AddScoped<IEventStoreQuery>(sp => new EFCoreFilterableEventStoreQuery(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddScoped<IPerspectiveStore<ProtectedAccountModel>>(sp => {
      var context = sp.GetRequiredService<WorkCoordinationDbContext>();
      return new EFCorePostgresPerspectiveStore<ProtectedAccountModel>(context, _tableOf(context));
    });
    services.AddScoped<ProtectedAccountPerspective>();
    var assembly = typeof(ProtectedProjectionsTests).Assembly;
    services.AddScoped(assembly.GetTypes().Single(t => t.Name == "ProtectedAccountPerspectiveRunner"));
    services.AddSingleton(typeof(IPerspectiveRunnerRegistry), assembly.GetTypes().Single(t => t.Name == "PerspectiveRunnerRegistry"
      && t.Namespace == "Whizbang.Data.EFCore.Postgres.Tests.Generated"));
    services.AddScoped<IPerspectiveCheckpointCompleter>(sp =>
      new EFCorePostgresPerspectiveCheckpointCompleter(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = _keys.ConnectionString;
      options.KeyEncryptionKey = _keyEncryptionKey;
    });
    if (keyStore is not null) {
      // The key database, behind the wrapper: every key this service reads goes through it.
      services.AddWhizbangSubjectKeyStore(sp => keyStore(sp.GetRequiredService<PostgresSubjectKeyStore>()));
    }
    var provider = services.BuildServiceProvider();
    await provider.GetRequiredService<PostgresSubjectKeyStore>().EnsureSchemaAsync();
    // What the host does at startup: the step loads every index key a protected model declares.
    await provider.GetServices<Whizbang.Core.Startup.IStartupStep>().OfType<SubjectKeyStoreStartupStep>().Single()
      .ExecuteAsync(CancellationToken.None);
    return provider;
  }

  /// <summary>Keeps every warning and error logged, with its exception, so a failed apply says why.</summary>
  private sealed class FailureLog : ILoggerProvider, ILogger {
    public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (IsEnabled(logLevel)) {
        Entries.Enqueue(formatter(state, exception) + " " + exception);
      }
    }

    public void Dispose() {
      // Nothing held.
    }
  }

  // ===== Projections of protected members =====

  [Test]
  public async Task AProjectionOfEachProtectedMember_ReturnsItsValue_NeverItsStoredFormAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));
    await using var scope = provider.CreateAsyncScope();

    var projected = await _lens(scope).Query.Where(r => r.Id == account)
      .Select(r => new { r.Data.Email, r.Data.Score, r.Data.OpenedAt, r.Data.ClosedAt, r.Data.Nickname, r.Data.Region })
      .SingleAsync();

    await Assert.That(projected).IsEqualTo(new {
      Email = (string?)EMAIL,
      Score = SCORE,
      OpenedAt = _openedAt,
      ClosedAt = (DateTime?)_closedAt,
      Nickname = (string?)"Ada",
      Region = "GB",
    });
  }

  [Test]
  public async Task AProjectionMemberByMember_AsAGraphQLLensFieldBuildsIt_ReturnsEachValueAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));
    await using var scope = provider.CreateAsyncScope();

    var projected = await _lens(scope).Query.Where(r => r.Id == account)
      .Select(r => new ProtectedAccountModel {
        AccountId = r.Data.AccountId,
        Email = r.Data.Email,
        Score = r.Data.Score,
        OpenedAt = r.Data.OpenedAt,
        ClosedAt = r.Data.ClosedAt,
        Nickname = r.Data.Nickname,
        Region = r.Data.Region,
      })
      .ToListAsync();

    await Assert.That(projected).IsEquivalentTo([_model(account)]);
  }

  [Test]
  public async Task AProjection_OfAMemberWhoseKeyWasDestroyed_ReadsItRedacted_AsTheLensReadDoesAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));
    await provider.GetRequiredService<ISubjectKeyStore>().DestroyAsync(account, DataClass.PersonalData);
    await using var scope = provider.CreateAsyncScope();

    var projected = await _lens(scope).Query.Where(r => r.Id == account)
      .Select(r => new { r.Data.Email, r.Data.Score, r.Data.Region })
      .SingleAsync();

    await Assert.That(projected).IsEqualTo(new { Email = (string?)null, Score = SCORE, Region = "GB" });
  }

  [Test]
  public async Task AQueryRunOutsideTheFlowThatTookIt_OpensItsRowsAndAnswersItsLookups_AsAGraphQLFieldRunsItAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));
    await using var scope = provider.CreateAsyncScope();
    var lens = _lens(scope);

    // A GraphQL server takes the query in its resolver and runs it in the middleware around it: the flow that read the
    // lens's query is not the one that runs it.
    var rows = await Task.Run(() => lens.Query.Where(r => r.Id == account));
    var byEmail = await Task.Run(() => lens.Query.Where(r => r.Data.Email == EMAIL));

    await Assert.That(ProtectedDocuments.Current).IsNull().Because("the runner's flow has not named the service's keys");
    await Assert.That(await rows.Select(r => r.Data).ToListAsync()).IsEquivalentTo([_model(account)]);
    await Assert.That(await byEmail.Select(r => r.Id).ToListAsync()).IsEquivalentTo([account]);
  }

  // ===== Hashed lookups (S2b) =====

  [Test]
  public async Task AnIndexedEqualityLookup_FindsEachRow_OneQueryShapeTwoValuesTwoRows_AndNotEqualAndContainsToo() {
    var ada = Guid.CreateVersion7();
    var bob = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(ada, "ada@example.com"));
    await _applyAsync(provider, _opened(bob, "bob@example.com"));

    // One method, so one query shape: a hash baked into the compiled query would find the first row for both values.
    var first = await _idsByEmailAsync(provider, "ada@example.com");
    var second = await _idsByEmailAsync(provider, "bob@example.com");
    await using var scope = provider.CreateAsyncScope();
    var lens = _lens(scope);
    List<string> both = ["ada@example.com", "bob@example.com"];
    var others = await lens.Query.Where(r => r.Data.Email != "ada@example.com" && (r.Id == ada || r.Id == bob)).Select(r => r.Id).ToListAsync();
    var contained = await lens.Query.Where(r => both.Contains(r.Data.Email!)).Select(r => r.Id).ToListAsync();

    await Assert.That(first).IsEquivalentTo([ada]);
    await Assert.That(second).IsEquivalentTo([bob]);
    await Assert.That(others).IsEquivalentTo([bob]);
    await Assert.That(contained).IsEquivalentTo([ada, bob]);
  }

  [Test]
  public async Task AStoredHash_OfSomethingThatIsNotADocumentMember_IsRefusedAtTranslationAsync() {
    await using var provider = await _serviceAsync(defaultStorage: null);
    await using var scope = provider.CreateAsyncScope();

    await Assert.That(async () => await _lens(scope).Query.Where(r => ProtectedIndex.Stored(r.Id) == "x").ToListAsync())
      .Throws<InvalidOperationException>().WithMessageContaining("only a member of the document has one");
    await Assert.That(await _lens(scope).Query.Where(r => ProtectedIndex.Stored(r.Data.Email) == "not a hash").ToListAsync())
      .IsEmpty().Because("a member named directly, unboxed, reads its stored hash too");
  }

  [Test]
  public async Task AnIndexedNumber_IsLookedUpByItsHashToo_WhileARangeOverItIsRefusedAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));
    await using var scope = provider.CreateAsyncScope();

    var found = await _lens(scope).Query.Where(r => r.Data.Score == SCORE && r.Id == account).Select(r => r.Id).ToListAsync();

    await Assert.That(found).IsEquivalentTo([account]);
  }

  private static async Task<List<Guid>> _idsByEmailAsync(ServiceProvider provider, string email) {
    await using var scope = provider.CreateAsyncScope();
    return await _lens(scope).Query.Where(r => r.Data.Email == email).Select(r => r.Id).ToListAsync();
  }

  [Test]
  public async Task ALookup_SendsTheHashAsAParameter_NeverTheValueOrAnyKey_AndTheIndexAnswersItAsync() {
    var account = Guid.CreateVersion7();
    var capture = new CommandCapture(ConnectionString);
    await using var provider = await _serviceAsync(defaultStorage: null, capture);
    await _applyAsync(provider, _opened(account));
    var indexKey = (await provider.GetRequiredService<ISubjectKeyStore>()
      .GetOrCreateIndexKeysAsync([new ProtectedIndexSlice(DataClass.PersonalData, "Contact")]))[new ProtectedIndexSlice(DataClass.PersonalData, "Contact")];
    var subjectKeys = await provider.GetRequiredService<ISubjectKeyStore>().GetManyAsync(SubjectKeySelector.ForSubject(account));
    var stored = System.Text.Json.JsonElement.Parse(await _dataTextAsync(account)).GetProperty("Email").GetProperty("h").GetString();

    capture.Explain = true;
    var found = await _idsByEmailAsync(provider, EMAIL);
    capture.Explain = false;

    await Assert.That(found).IsEquivalentTo([account]);
    var (_, lookupParameters, lookupPlan) = capture.Commands.Single(c => c.Sql.Contains("jsonb_extract_path_text", StringComparison.Ordinal));
    await Assert.That(lookupParameters).Contains(stored!).Because("the stored hash is what the lookup compares, sent as a parameter");
    foreach (var secret in subjectKeys.Values.Append(indexKey).Select(k => Convert.ToBase64String(k.Material.Span))) {
      await Assert.That(capture.Commands.Any(c => c.Sql.Contains(secret, StringComparison.Ordinal) || c.Parameters.Any(p => p.Contains(secret, StringComparison.Ordinal))))
        .IsFalse().Because("no key ever reaches the database");
    }
    await Assert.That(capture.Commands.Any(c => c.Sql.Contains(EMAIL, StringComparison.Ordinal) || c.Parameters.Contains(EMAIL))).IsFalse();
    await Assert.That(lookupPlan).Contains("_email_h").And.Contains("Index Cond").Because(lookupPlan);
  }

  [Test]
  public async Task TheHash_LivesOnlyInTheProjectionRow_NeverInTheEventStoreAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync(defaultStorage: null);
    await _applyAsync(provider, _opened(account));

    var hash = System.Text.Json.JsonElement.Parse(await _dataTextAsync(account)).GetProperty("Email").GetProperty("h").GetString();
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var events = string.Concat(await connection.QueryAsync<string>("SELECT row_to_json(e)::text FROM wh_event_store e"))
      + string.Concat(await connection.QueryAsync<string>("SELECT row_to_json(b)::text FROM wh_event_body b"));

    await Assert.That(hash).IsNotNull();
    await Assert.That(events).DoesNotContain(hash!)
      .Because("the hash is the projection row's; an event carries the value, sealed when the event is protected");
  }

  // ===== The query guard (S2b) =====

  // Each of these is a query the build refuses (WHIZ152): the runtime guard is tested on exactly what the analyzer reports.
#pragma warning disable WHIZ152
  public static IEnumerable<Func<(string Operator, Func<IQueryable<PerspectiveRow<ProtectedAccountModel>>, Task>)>> RefusedQueries() {
    yield return () => ("Where", q => q.Where(r => r.Data.OpenedAt == _openedAt).ToListAsync());
    yield return () => ("Where", q => q.Where(r => r.Data.OpenedAt < _openedAt).ToListAsync());
    yield return () => ("Where", q => q.Where(r => r.Data.Email!.StartsWith("ada")).ToListAsync());
    yield return () => ("Where", q => q.Where(r => r.Data.Email!.Contains('@')).ToListAsync());
    yield return () => ("OrderBy", q => q.OrderBy(r => r.Data.Email).ToListAsync());
    yield return () => ("ThenBy", q => q.OrderBy(r => r.Id).ThenBy(r => r.Data.OpenedAt).ToListAsync());
    yield return () => ("GroupBy", q => q.GroupBy(r => r.Data.Score).Select(g => g.Key).ToListAsync());
    yield return () => ("Join", q => q.Join(q, a => a.Data.Email, b => b.Data.Email, (a, b) => a.Id).ToListAsync());
    yield return () => ("Any", q => q.AnyAsync(r => r.Data.Score > 3));
    yield return () => ("Where", q => q.Select(r => r.Data.Email).Where(e => e == EMAIL).ToListAsync());
    yield return () => ("Distinct", q => q.Select(r => r.Data.Score).Distinct().ToListAsync());
  }
#pragma warning restore WHIZ152

  [Test]
  [MethodDataSource(nameof(RefusedQueries))]
  public async Task EveryQueryTheDatabaseCannotAnswer_IsRefusedAtTranslation_NamingModelMemberAndOperatorAsync(
      string op, Func<IQueryable<PerspectiveRow<ProtectedAccountModel>>, Task> run) {
    await using var provider = await _serviceAsync(defaultStorage: null);
    await using var scope = provider.CreateAsyncScope();

    await Assert.That(async () => await run(_lens(scope).Query))
      .Throws<ProtectedDataException>()
      .WithMessageContaining($"'{op}'").And.WithMessageContaining("ProtectedAccountModel.").And.WithMessageContaining("WHIZ152");
  }

  [Test]
  public async Task UnderAPlaintextDefault_AnUnmarkedMember_IsQueryable_AndAnExplicitCiphertextOneIsNotAsync() {
    var account = Guid.CreateVersion7();
    await using var provider = await _serviceAsync("Plaintext");
    await _applyAsync(provider, _opened(account));
    await using var scope = provider.CreateAsyncScope();

    // The build treats an unmarked member as ciphertext, the shipped default (WHIZ152); this service runs with plaintext.
#pragma warning disable WHIZ152
    var found = await _lens(scope).Query.Where(r => r.Data.OpenedAt == _openedAt && r.Id == account).Select(r => r.Id).ToListAsync();

    await Assert.That(found).IsEquivalentTo([account]).Because("the runtime guard applies the resolved storage");
    await Assert.That(async () => await _lens(scope).Query.OrderBy(r => r.Data.Score).ToListAsync())
      .Throws<ProtectedDataException>().WithMessageContaining("Score");
#pragma warning restore WHIZ152
  }

  // ===== Reads that never wait on a thread (S2b) =====

  [Test]
  public async Task AnAsynchronousLensRead_ResolvesItsRowsKeysBeforeMaterializing_ASynchronousOneWaitsBoundedAsync() {
    var account = Guid.CreateVersion7();
    await using (var writer = await _serviceAsync(defaultStorage: null)) {
      await _applyAsync(writer, _opened(account));
    }

    // Fresh services, so the account's keys are cached nowhere.
    await using var asyncReader = await _serviceAsync(defaultStorage: null);
    var asyncRead = await _lensReadAsync(asyncReader, account);
    await using var syncReader = await _serviceAsync(defaultStorage: null);
    var syncRead = await Task.Run(() => {
      using var scope = syncReader.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
      return new EFCorePostgresLensQuery<ProtectedAccountModel>(context, _tableOf(context)).Query.Where(r => r.Id == account).Select(r => r.Data).ToList();
    });

    await Assert.That(asyncRead).IsEqualTo(_model(account));
    await Assert.That(asyncReader.GetRequiredService<ProtectedPayloadLeases>().BlockingFetches).IsEqualTo(0)
      .Because("an asynchronous lens query fetches its rows' keys asynchronously before it materializes them");
    await Assert.That(syncRead).IsEquivalentTo([_model(account)]);
    await Assert.That(((SubjectKeyCache)syncReader.GetRequiredService<ISubjectKeyCache>()).Misses).IsGreaterThan(0)
      .Because("fresh services: the synchronous reader's cache held none of the account's keys");
    await Assert.That(syncReader.GetRequiredService<ProtectedPayloadLeases>().BlockingFetches).IsGreaterThan(0)
      .Because("a synchronous query cannot await, so its first read of an uncached key waits, bounded");
  }

  // #3262: the database's reply can already be on the socket when the key store reads it, so the store's fetch, and the
  // cache's acquire with it, completes before the synchronous reader looks. The reader still went to the key store.
  [Test]
  public async Task ASynchronousLensRead_WhoseKeyStoreAnswersAtOnce_StillCountsItsFetchOfAnUncachedKeyAsync() {
    var account = Guid.CreateVersion7();
    await using (var writer = await _serviceAsync(defaultStorage: null)) {
      await _applyAsync(writer, _opened(account));
    }
    var store = (AnswersAtOnce?)null;
    await using var syncReader = await _serviceAsync(defaultStorage: null, keyStore: inner => store = new AnswersAtOnce(inner));

    var syncRead = await Task.Run(() => {
      using var scope = syncReader.CreateScope();
      var context = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
      return new EFCorePostgresLensQuery<ProtectedAccountModel>(context, _tableOf(context)).Query.Where(r => r.Id == account).Select(r => r.Data).ToList();
    });

    await Assert.That(syncRead).IsEquivalentTo([_model(account)]);
    await Assert.That(store!.AnsweredAtOnce).IsGreaterThan(0).Because("the read fetched its key through the wrapper");
    await Assert.That(syncReader.GetRequiredService<ProtectedPayloadLeases>().BlockingFetches).IsGreaterThan(0)
      .Because("the read fetched a key that was not cached, on the reading thread, however fast the store answered");
  }

  /// <summary>
  /// The key database, with every key read answered before it returns: what a read whose reply was already waiting on the
  /// socket looks like to the cache. Everything else goes to the database as it is.
  /// </summary>
  private sealed class AnswersAtOnce(ISubjectKeyStore inner) : ISubjectKeyStore {
    private int _answeredAtOnce;

    public int AnsweredAtOnce => Volatile.Read(ref _answeredAtOnce);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
        IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
      // Answered on the calling thread, so the returned value has completed.
#pragma warning disable VSTHRD002 // the point of this store: its answer is ready before it returns
      var keys = inner.GetManyAsync(refs, cancellationToken).AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
      Interlocked.Increment(ref _answeredAtOnce);
      return ValueTask.FromResult(keys);
    }

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
        SubjectKeySelector selector, CancellationToken cancellationToken = default) => inner.GetManyAsync(selector, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(
        IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) => inner.GetOrCreateManyAsync(refs, cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      inner.DescribeAsync(selector, cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
        SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.DestroyManyAsync(selector, dryRun, cancellationToken);

    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
      inner.GetErasureSequenceAsync(cancellationToken);

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      inner.ReadErasuresAsync(afterSequence, max, cancellationToken);

    public ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
        IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) =>
      inner.GetOrCreateIndexKeysAsync(slices, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(
        IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      inner.GetKeyVersionsAsync(refs, cancellationToken);
  }

  private async Task<string> _dataTextAsync(Guid account) {
    await using var context = CreateDbContext();
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return await connection.ExecuteScalarAsync<string>($"SELECT data::text FROM \"{_tableOf(context)}\" WHERE id = @account", new { account }) ?? "";
  }

  /// <summary>Records each statement Entity Framework sends with its parameters, and on request its plan with sequential scans off.</summary>
  private sealed class CommandCapture(string connectionString) : DbCommandInterceptor {
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Sql, List<string> Parameters, string Plan)> _commands = new();

    public bool Explain { get; set; }

    public IReadOnlyList<(string Sql, List<string> Parameters, string Plan)> Commands => [.. _commands];

    public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
        System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
        CancellationToken cancellationToken = default) {
      List<string> parameters = [.. command.Parameters.Cast<NpgsqlParameter>().Select(p => _text(p.Value))];
      var plan = "";
      if (Explain) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection)) {
          await off.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var explain = new NpgsqlCommand($"EXPLAIN {command.CommandText}", connection);
        foreach (var parameter in command.Parameters.Cast<NpgsqlParameter>()) {
          explain.Parameters.Add(parameter.Clone());
        }
        List<string> lines = [];
        await using var reader = await explain.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) {
          lines.Add(reader.GetString(0));
        }
        plan = string.Join('\n', lines);
      }
      _commands.Enqueue((command.CommandText, parameters, plan));
      return result;
    }

    private static string _text(object? value) => value switch {
      null or DBNull => "",
      System.Collections.IEnumerable items and not string => string.Join("|", items.Cast<object?>()),
      _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };
  }
}
