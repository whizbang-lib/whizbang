// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Dapper;
using Microsoft.EntityFrameworkCore;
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

    await Assert.That(await _lensReadAsync(provider, account)).IsEqualTo(_model(account) with { Email = null });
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

  private static ProtectedAccountOpened _opened(Guid account) =>
    new() { AccountId = account, Email = EMAIL, Nickname = "Ada", Score = SCORE, Region = "GB" };

  private static ProtectedAccountModel _model(Guid account) =>
    new() { AccountId = account, Email = EMAIL, Nickname = "Ada", Score = SCORE, Region = "GB" };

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

  private async Task<ServiceProvider> _serviceAsync(string? defaultStorage) {
    var services = new ServiceCollection();
    var failures = new FailureLog();
    services.AddSingleton(failures);
    services.AddLogging(builder => builder.AddProvider(failures));
    var settings = new Dictionary<string, string?>();
    if (defaultStorage is not null) {
      settings["Whizbang:DataProtection:DefaultProjectionStorage"] = defaultStorage;
    }
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    services.AddScoped(sp => new WorkCoordinationDbContext(
      new DbContextOptionsBuilder<WorkCoordinationDbContext>(DbContextOptions).UseApplicationServiceProvider(sp).Options));
    services.AddScoped<DbContext>(sp => sp.GetRequiredService<WorkCoordinationDbContext>());
    services.AddScoped<IEventStore>(sp => new EFCoreEventStore<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>()));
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
    var provider = services.BuildServiceProvider();
    await provider.GetRequiredService<PostgresSubjectKeyStore>().EnsureSchemaAsync();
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
}
