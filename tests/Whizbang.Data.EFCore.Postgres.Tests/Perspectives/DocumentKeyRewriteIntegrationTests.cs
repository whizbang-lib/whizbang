// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The stored-form rewrite of a model that opts into <see cref="DocumentKeyAlignment.AlignWithModel"/> (#3139): a
/// document the atomic upsert wrote under the serializer's keys before the model was aligned is moved to the keys the
/// model reads, so reads and containment queries find it; a document already in the model's form is not touched, and
/// running it again changes nothing.
/// </summary>
/// <remarks>
/// What each writer produces is what the fixture's two forms are: the serializer form is the persistence profile's own
/// output for the model (the first test pins it), the model form is what Entity Framework and the aligned upsert write.
/// </remarks>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/DocumentKeyRewrite.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/DocumentKeyRewriteStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1395_DocumentKeysMoveToTheModelsKeys.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class DocumentKeyRewriteIntegrationTests {
  private static readonly long _lockId = BatchedRewriteLockKey.Compute("public");
  private const int TIMEOUT_SECONDS = 60;
  private const string TABLE = DocumentKeyFixtures.TABLE;
  private const string PROBE = "Host=localhost;Database=probe;Username=u;Password=p";

  private sealed class AligningContext(DbContextOptions<AligningContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.RenamedInElements(modelBuilder);
      DocumentKeyFixtures.Agreed(modelBuilder);
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    }
  }

  /// <summary>The same model, for the step's test: the step remembers a settled context type for the process.</summary>
  private sealed class StepContext(DbContextOptions<StepContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.RenamedInElements(modelBuilder);
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    }
  }

  /// <summary>The model mapped to a view only: no table to rewrite.</summary>
  private sealed class ViewContext(DbContextOptions<ViewContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.RenamedInElements(modelBuilder);
      modelBuilder.Entity<PerspectiveRow<KeyModel>>().ToTable((string?)null).ToView("v_key_model");
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    }
  }

  /// <summary>The model again, for the held step's test.</summary>
  private sealed class HeldStepContext(DbContextOptions<HeldStepContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.RenamedInElements(modelBuilder);
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    }
  }

  /// <summary>A context whose writers agree: nothing to move.</summary>
  private sealed class AgreedContext(DbContextOptions<AgreedContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.Agreed(modelBuilder);
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    }
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("doc_key_rewrite")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;

    var migrations = new PostgresMigrationProvider(typeof(PostgresMigrationProvider).Assembly, "public");
    await _executeAsync(migrations.GetMigration("000_MigrationTracking")!.Sql);
    await _executeAsync(migrations.GetMigration("176_StoredFormMigrations")!.Sql);
    await _executeAsync(migrations.GetMigration("562_StrongIdsStoredAsUuidStrings")!.Sql);
    await _executeAsync(migrations.GetMigration("1395_DocumentKeysMoveToTheModelsKeys")!.Sql);
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private async Task _executeAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<string> _scalarAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    return await command.ExecuteScalarAsync() is { } value and not DBNull ? value.ToString() ?? "<null>" : "<null>";
  }

  private async Task _createTableAsync() => await _executeAsync($"""
    CREATE TABLE {TABLE} (
      id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL DEFAULT '{"{}"}', scope jsonb NOT NULL DEFAULT '{"{}"}',
      created_at timestamptz NOT NULL DEFAULT now(), updated_at timestamptz NOT NULL DEFAULT now(), version int NOT NULL DEFAULT 1)
    """);

  private async Task<Guid> _seedAsync(string data, Guid? key = null) {
    var id = key ?? (Guid)TrackedGuid.New();
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand($"INSERT INTO {TABLE} (id, data) VALUES ($1, $2::jsonb)", db);
    command.Parameters.AddWithValue(id);
    command.Parameters.AddWithValue(data);
    await command.ExecuteNonQueryAsync();
    return id;
  }

  private static TContext _context<TContext>(string connectionString = PROBE) where TContext : DbContext =>
    (TContext)Activator.CreateInstance(typeof(TContext), new DbContextOptionsBuilder<TContext>()
      .UseNpgsql(connectionString, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options)!;

  private static ImmutableArray<DocumentKeyRewriteTable> _rewrites(int batchSize = DocumentKeyRewrite.BATCH_SIZE) {
    using var context = _context<AligningContext>();
    return DocumentKeyRewrite.ForModel(context.Model, "public", batchSize);
  }

  private async Task<BatchedRewriteRun> _runAsync(int batchSize = DocumentKeyRewrite.BATCH_SIZE, int maxBatches = int.MaxValue) =>
    await BatchedRewriteRunner.RunAsync(
      new BatchedRewriteRequest(
        () => new NpgsqlConnection(_connectionString), "public", _lockId,
        [.. _rewrites(batchSize).Select(t => (t.Name, t.Sql))], TIMEOUT_SECONDS),
      new BatchedRewriteBudget(maxBatches, TimeSpan.FromDays(1)),
      hold: null,
      applier: null,
      new FakeTimeProvider());

  private const int MAX_SETTLE_RUNS = 20;

  private async Task<int> _runUntilSettledAsync(int batchSize, int maxBatches) {
    var runs = 1;
    while ((await _runAsync(batchSize, maxBatches)).Outcome != BatchedRewriteOutcome.Settled) {
      runs++;
      if (runs >= MAX_SETTLE_RUNS) {
        throw new InvalidOperationException($"The rewrite had not settled after {runs} runs.");
      }
    }
    return runs;
  }

  private async Task<string> _journalAsync(string column) =>
    await _scalarAsync($"SELECT {column} FROM wh_stored_form_migrations WHERE name = '{_rewrites().Single().Name}'");

  private async Task<string> _dataTextAsync(Guid id) => await _scalarAsync($"SELECT data::text FROM {TABLE} WHERE id = '{id}'");

  private async Task<JsonElement> _dataAsync(Guid id) => JsonElement.Parse(await _dataTextAsync(id));

  private static Guid _key(int n) => Guid.Parse($"00000000-0000-7000-8000-{n:D12}");

  /// <summary>A document as the atomic upsert wrote it before the model was aligned: the serializer's keys.</summary>
  private static string _serializerForm(string town = "Shelbyville") =>
    $$$"""
    {"Title":"t","nt":"n","Inner":{"City":"Springfield","Town":{"Name":"{{{town}}}"}},"adr":{"Street":"Main"},
     "Lines":[{"Sku":"a","pkg":{"Street":"Dock 1"}},{"Sku":"b","pkg":{"Street":"Dock 2"}}]}
    """;

  /// <summary>
  /// A document as Entity Framework saved it on a tracked save before the convention: the model's fluent names, and the
  /// C# names of the nested objects renamed only by [JsonPropertyName].
  /// </summary>
  private const string ENTITY_FRAMEWORK_FORM =
    """
    {"Title":"t","nt":"n","inr":{"cty":"Springfield","twn":{"Name":"Shelbyville"}},"Address":{"Street":"Main"},
     "lns":[{"sk":"a","Package":{"Street":"Dock 1"}},{"sk":"b","Package":{"Street":"Dock 2"}}]}
    """;

  /// <summary>
  /// The same document as Entity Framework, and the aligned upsert, write it: the model's keys, which for a nested object
  /// renamed by attribute are the attribute's.
  /// </summary>
  private const string MODEL_FORM =
    """
    {"Title":"t","nt":"n","inr":{"cty":"Springfield","twn":{"Name":"Shelbyville"}},"adr":{"Street":"Main"},
     "lns":[{"sk":"a","pkg":{"Street":"Dock 1"}},{"sk":"b","pkg":{"Street":"Dock 2"}}]}
    """;

  [Test]
  public async Task TheSerializerForm_IsWhatTheProfileWrites_SoTheRewriteStartsFromWhatWasStoredAsync() {
    var written = JsonSerializer.Serialize(new KeyModel {
      Title = "t",
      Note = "n",
      Inner = new KeyInner { City = "Springfield", Town = new KeyTown { Name = "Shelbyville" } },
      Address = new KeyAddress { Street = "Main" },
      Lines = [new KeyLine { Sku = "a", Package = new KeyAddress { Street = "Dock 1" } }, new KeyLine { Sku = "b", Package = new KeyAddress { Street = "Dock 2" } }],
    }, PerspectiveDocumentSerialization.Options.GetTypeInfo(typeof(KeyModel)));

    await Assert.That(JsonElement.DeepEquals(JsonElement.Parse(written), JsonElement.Parse(_serializerForm()))).IsTrue();
  }

  [Test]
  public async Task TheMoves_AreEveryMismatch_FromTheSerializersKeyToTheModels_ParentsFirstAsync() {
    await using var context = _context<AligningContext>();
    var mismatches = DocumentKeyAgreement.MismatchesOf(context.Model, PerspectiveDocumentSerialization.Options);

    var moves = DocumentKeyRewrite.MovesOf(mismatches);

    await Assert.That(string.Join(" ", moves.Select(m => m.ToString()))).IsEqualTo(string.Join(" ",
      "data:Inner->inr",
      "data:Lines->lns",
      "data:inr:City->cty",
      "data:inr:Town->twn",
      "data:lns.[]:Sku->sk"))
      .Because("a nested object renamed by [JsonPropertyName] (adr, pkg) is the attribute's key to the serializer and the model");
  }

  [Test]
  public async Task TheRewrite_AlsoMovesWhatEntityFrameworkSavedUnderTheCSharpName_ForAMemberRenamedByAttributeAsync() {
    // Before the options extension's convention, Entity Framework stored a nested object renamed by [JsonPropertyName]
    // under its C# name on a tracked save; it now reads the attribute's key, so those keys move too, parents first.
    var table = _rewrites().Single();

    await Assert.That(table.Name).IsEqualTo(DocumentKeyRewrite.JournalName(TABLE, [
      new DocumentKeyMove("data", [], "Address", "adr"),
      new DocumentKeyMove("data", [], "Inner", "inr"),
      new DocumentKeyMove("data", [], "Lines", "lns"),
      new DocumentKeyMove("data", ["inr"], "City", "cty"),
      new DocumentKeyMove("data", ["inr"], "Town", "twn"),
      new DocumentKeyMove("data", ["lns", TemporalPath.COLLECTION], "Package", "pkg"),
      new DocumentKeyMove("data", ["lns", TemporalPath.COLLECTION], "Sku", "sk")]));
  }

  [Test]
  public async Task ADocumentEntityFrameworkSavedBeforeTheConvention_IsMovedToTheAttributesKeys_AndReadsWholeAsync() {
    await _createTableAsync();
    var saved = await _seedAsync(ENTITY_FRAMEWORK_FORM);
    await using var context = _context<AligningContext>(_connectionString);
    var rows = context.Set<PerspectiveRow<KeyModel>>().AsNoTracking();

    var street = "Main";
    await Assert.That(await rows.Where(r => r.Data.Address.Street == street).CountAsync()).IsEqualTo(0)
      .Because("before the rewrite the model reads adr, which a tracked save of the earlier release did not write");

    await Assert.That((await _runAsync()).Outcome).IsEqualTo(BatchedRewriteOutcome.Settled);

    await Assert.That(JsonElement.DeepEquals(await _dataAsync(saved), JsonElement.Parse(MODEL_FORM))).IsTrue()
      .Because("every key Entity Framework wrote under the C# name is moved, and every value kept");
    var read = await rows.SingleAsync(r => r.Id == saved);
    await Assert.That(read.Data.Address.Street).IsEqualTo("Main");
    await Assert.That(read.Data.Lines[1].Package.Street).IsEqualTo("Dock 2");
    await Assert.That(await rows.Where(r => r.Data.Address.Street == street).Select(r => r.Id).ToListAsync()).IsEquivalentTo([saved]);
  }

  [Test]
  public async Task AnAttributeRename_IsMovedEvenWhenTheModelOptsOutOfAlignment_AndAnExplicitNameIsNotAsync() {
    // The convention is not alignment: a model that opts out still reads the attribute's key, so what Entity Framework
    // saved under the C# name still moves. The scope's extensions here have no explicit mapping, so they move too; a
    // context that maps HasJsonPropertyName("ex") itself always wrote "ex" and is not scanned for it.
    await using var optOut = _context<OptOutAttributeProbe>();

    var table = DocumentKeyRewrite.ForModel(optOut.Model, "public").Single();

    await Assert.That(table.Name).IsEqualTo(DocumentKeyRewrite.JournalName(TABLE, [
      new DocumentKeyMove("data", [], "Address", "adr"),
      new DocumentKeyMove("scope", [], "Extensions", "ex"),
      new DocumentKeyMove("data", ["Lines", TemporalPath.COLLECTION], "Package", "pkg")]));
  }

  [Test]
  public async Task OnlyAnAlignedModelWithAMismatch_GetsARewrite_AndAlignmentIsTheDefaultAsync() {
    await using var refusing = new RefusingProbe(new DbContextOptionsBuilder<RefusingProbe>().UseNpgsql(PROBE)
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    await using var byDefault = _context<DefaultProbe>();
    await using var agreed = _context<AgreedContext>();

    await Assert.That(DocumentKeyRewrite.ForModel(refusing.Model, "public")).IsEmpty()
      .Because("a model that opts out is refused, never aligned, so nothing it stores is moved");
    await Assert.That(DocumentKeyRewrite.ForModel(byDefault.Model, "public").Select(r => r.Table).ToList()).IsEquivalentTo([TABLE])
      .Because("a model that sets nothing is aligned, so what the atomic upsert stored before is moved");
    await Assert.That(DocumentKeyRewrite.ForModel(agreed.Model, "public")).IsEmpty();
    await Assert.That(_rewrites().Select(r => r.Table).ToList()).IsEquivalentTo([TABLE])
      .Because("the agreed model's table in the same context has nothing to move");
  }

  private sealed class RefusingProbe(DbContextOptions<RefusingProbe> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.Renamed(modelBuilder);
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.Refuse);
    }
  }

  /// <summary>Only the roots configured, opted out of alignment: the writers agree, and only attribute renames move.</summary>
  private sealed class OptOutAttributeProbe(DbContextOptions<OptOutAttributeProbe> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<KeyModel>>(entity => {
        DocumentKeyFixtures.System(entity, TABLE, scopeKey: false);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
      });
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.Refuse);
    }
  }

  private sealed class DefaultProbe(DbContextOptions<DefaultProbe> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => DocumentKeyFixtures.RenamedInElements(modelBuilder);
  }

  [Test]
  public async Task ASerializerFormDocument_IsMovedToTheModelsKeys_AndReadsAndContainmentFindItAsync() {
    await _createTableAsync();
    var old = await _seedAsync(_serializerForm());
    await using var context = _context<AligningContext>(_connectionString);
    var rows = context.Set<PerspectiveRow<KeyModel>>().AsNoTracking();
    var town = "Shelbyville";

    await Assert.That(await rows.Where(r => r.Data.Inner.Town.Name == town).CountAsync()).IsEqualTo(0)
      .Because("before the rewrite Entity Framework looks for inr/twn, which the serializer form does not hold");

    var run = await _runAsync();

    await Assert.That(run.Outcome).IsEqualTo(BatchedRewriteOutcome.Settled);
    await Assert.That(await rows.Where(r => r.Data.Inner.Town.Name == town).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old]);
    var street = "Main";
    await Assert.That(await rows.Where(r => r.Data.Address.Street == street).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old]);
    await Assert.That(JsonElement.DeepEquals(await _dataAsync(old), JsonElement.Parse(MODEL_FORM))).IsTrue()
      .Because("every key is moved, not copied, and every value kept");
    var read = await rows.SingleAsync(r => r.Id == old);
    await Assert.That(read.Data.Inner.City).IsEqualTo("Springfield");
    await Assert.That(read.Data.Lines[1].Package.Street).IsEqualTo("Dock 2");
    await Assert.That(read.Data.Lines[1].Sku).IsEqualTo("b").Because("a key inside every collection element is moved too");
  }

  [Test]
  public async Task ADocumentAlreadyInTheModelsForm_IsNotTouchedAsync() {
    await _createTableAsync();
    var fresh = await _seedAsync(MODEL_FORM);
    var before = await _scalarAsync($"SELECT xmin::text FROM {TABLE} WHERE id = '{fresh}'");

    await Assert.That((await _runAsync()).Outcome).IsEqualTo(BatchedRewriteOutcome.Settled);

    await Assert.That(await _scalarAsync($"SELECT xmin::text FROM {TABLE} WHERE id = '{fresh}'")).IsEqualTo(before)
      .Because("a row with nothing to move is never updated");
    await Assert.That(await _journalAsync("rows_converted")).IsEqualTo("0");
  }

  [Test]
  public async Task ADocumentHoldingBothKeys_IsLeftWhole_NeverOverwritingTheModelsValueAsync() {
    await _createTableAsync();
    var both = await _seedAsync("""{"Inner":{"City":"old"},"inr":{"cty":"new","twn":{"Name":"x"}},"lns":[]}""");

    await Assert.That((await _runAsync()).Outcome).IsEqualTo(BatchedRewriteOutcome.Settled);

    var data = await _dataAsync(both);
    await Assert.That(data.GetProperty("inr").GetProperty("cty").GetString()).IsEqualTo("new");
    await Assert.That(data.GetProperty("Inner").GetProperty("City").GetString()).IsEqualTo("old")
      .Because("a value is never overwritten or dropped; the model reads its own key");
  }

  [Test]
  public async Task RunningItTwice_ChangesNothingAsync() {
    await _createTableAsync();
    var old = await _seedAsync(_serializerForm());
    await Assert.That((await _runAsync()).Outcome).IsEqualTo(BatchedRewriteOutcome.Settled);
    var text = await _dataTextAsync(old);
    var version = await _scalarAsync($"SELECT xmin::text FROM {TABLE} WHERE id = '{old}'");

    var again = await _runAsync();

    await Assert.That(again.Batches).IsEqualTo(0).Because("a settled table is never scanned again");
    await Assert.That(await _dataTextAsync(old)).IsEqualTo(text);

    // The statement itself, run on a journal reset to unsettled, moves nothing either: the function is idempotent.
    await _executeAsync("UPDATE wh_stored_form_migrations SET settled_at = NULL, resume_key = NULL, pass_rows_converted = 0");
    await Assert.That((await _runAsync()).Outcome).IsEqualTo(BatchedRewriteOutcome.Settled);
    await Assert.That(await _dataTextAsync(old)).IsEqualTo(text);
    await Assert.That(await _scalarAsync($"SELECT xmin::text FROM {TABLE} WHERE id = '{old}'")).IsEqualTo(version);
  }

  [Test]
  public async Task ATableLargerThanOneRun_SettlesAcrossRuns_ResumingFromTheRecordedKeyAsync() {
    await _createTableAsync();
    for (var n = 1; n <= 5; n++) {
      await _seedAsync(_serializerForm(), _key(n));
    }

    var first = await _runAsync(batchSize: 2, maxBatches: 1);

    await Assert.That(first.Outcome).IsEqualTo(BatchedRewriteOutcome.Unfinished);
    await Assert.That(await _journalAsync("resume_key")).IsEqualTo(_key(2).ToString());
    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {TABLE} WHERE data ? 'Inner'")).IsEqualTo("3");

    var runs = 1 + await _runUntilSettledAsync(batchSize: 2, maxBatches: 1);

    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {TABLE} WHERE data ? 'Inner' OR data ? 'Lines' OR jsonb_path_exists(data, '$.lns[*].Sku')")).IsEqualTo("0");
    await Assert.That(await _journalAsync("rows_converted")).IsEqualTo("5").Because("each row is moved once");
    await Assert.That(runs).IsEqualTo(8)
      .Because("two passes of three batches each: the first moves, the second finds nothing and settles");
  }

  [Test]
  public async Task ATableThatDoesNotExistYet_IsSettledAtOnceAsync() {
    await Assert.That((await _runAsync()).Outcome).IsEqualTo(BatchedRewriteOutcome.Settled);

    await Assert.That(await _journalAsync("settled_at")).IsNotEqualTo("<null>");
  }

  [Test]
  public async Task TheJournalName_ChangesWithTheMoves_SoAModelThatGainsOneIsScannedAgainAsync() {
    var moves = ImmutableArray.Create(new DocumentKeyMove("data", [], "Inner", "inr"));
    var more = moves.Add(new DocumentKeyMove("data", ["inr"], "City", "cty"));

    await Assert.That(DocumentKeyRewrite.JournalName(TABLE, moves)).StartsWith("document-key:" + TABLE + ":");
    await Assert.That(DocumentKeyRewrite.JournalName(TABLE, moves)).IsNotEqualTo(DocumentKeyRewrite.JournalName(TABLE, more));
    await Assert.That(more[1].ToString()).IsEqualTo("data:inr:City->cty");
    await Assert.That(more[1]).IsEqualTo(new DocumentKeyMove("data", ["inr"], "City", "cty"));
    await Assert.That(more[1].GetHashCode()).IsEqualTo(new DocumentKeyMove("data", ["inr"], "City", "cty").GetHashCode());
    await Assert.That(more[1]).IsNotEqualTo(more[0]);
  }

  [Test]
  public async Task TheFleetHold_WaitsWhileAnotherReleaseIsLive_AndIsAbsentWithoutAnInstanceToAskForAsync() {
    foreach (var (_, sql) in WorkCoordinationDbContextSchemaExtensions.GetBootstrapScripts()) {
      await _executeAsync(sql);
    }
    var self = Guid.CreateVersion7();
    var services = new ServiceCollection()
      .AddSingleton<ILibraryVersionProvider>(new LibraryVersionProvider("2.0.0"))
      .AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(self, "svc", "host", 1))
      .BuildServiceProvider();
    var hold = DocumentKeyRewrite.FleetHold(services, "public")!;
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();

    await Assert.That(DocumentKeyRewrite.FleetHold(null, "public")).IsNull();
    await Assert.That(DocumentKeyRewrite.FleetHold(new ServiceCollection().BuildServiceProvider(), "public")).IsNull();
    await Assert.That(await hold(connection, CancellationToken.None)).IsNull().Because("no other instance is live");

    await using (var heartbeat = new NpgsqlCommand(
        "SELECT public.register_instance_heartbeat($1, 'svc', 'old-host', 1, '{\"Version\":\"1.0.0\"}'::jsonb, now(), now() + interval '60 seconds')",
        connection)) {
      heartbeat.Parameters.AddWithValue(Guid.CreateVersion7());
      await heartbeat.ExecuteNonQueryAsync();
    }

    await Assert.That(await hold(connection, CancellationToken.None)).IsEqualTo("instances of another release are live: 1.0.0");
  }

  [Test]
  public async Task TheMaintenanceStep_FinishesWhatStartupLeft_ThenDoesNothingAsync() {
    await _createTableAsync();
    for (var n = 1; n <= 3; n++) {
      await _seedAsync(_serializerForm(), _key(n));
    }
    // Startup's slice, cut short.
    await _runAsync(batchSize: 1, maxBatches: 1);
    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {TABLE} WHERE data ? 'Inner'")).IsEqualTo("2");
    var services = new ServiceCollection();
    var connectionString = _connectionString;
    services.AddScoped(_ => _context<StepContext>(connectionString));
    await using var provider = services.BuildServiceProvider();
    var step = new DocumentKeyRewriteStep(typeof(StepContext), timeProvider: new FakeTimeProvider());

    await Assert.That(step.Name).IsEqualTo("document-key-rewrite");
    await using (var scope = provider.CreateAsyncScope()) {
      await step.RunAsync(scope.ServiceProvider, CancellationToken.None);
    }

    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {TABLE} WHERE data ? 'Inner'")).IsEqualTo("0");

    await _seedAsync(_serializerForm(), _key(9));
    await using (var scope = provider.CreateAsyncScope()) {
      await step.RunAsync(scope.ServiceProvider, CancellationToken.None);
    }

    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {TABLE} WHERE data ? 'Inner'")).IsEqualTo("1")
      .Because("a settled context is remembered for the process and never scanned again");
  }

  [Test]
  public async Task TheMaintenanceStep_OfAContextWithNothingToMove_IsSettledWithoutAConnectionAsync() {
    var services = new ServiceCollection();
    services.AddScoped(_ => _context<AgreedContext>());
    await using var provider = services.BuildServiceProvider();
    var step = new DocumentKeyRewriteStep(typeof(AgreedContext));

    await using var scope = provider.CreateAsyncScope();
    await step.RunAsync(scope.ServiceProvider, CancellationToken.None);
    await step.RunAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That(() => new DocumentKeyRewriteStep(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AModelMappedToNoTable_GetsNoRewriteAsync() {
    await using var context = _context<ViewContext>();

    await Assert.That(DocumentKeyRewrite.ForModel(context.Model, "public")).IsEmpty()
      .Because("the rewrite updates a table; a row mapped to a view alone has none");
  }

  [Test]
  public async Task TheMaintenanceStep_WaitsWhileAnotherReleaseIsLive_ThenSettles_RecordingTheReleaseThatMovedAsync() {
    foreach (var (_, sql) in WorkCoordinationDbContextSchemaExtensions.GetBootstrapScripts()) {
      await _executeAsync(sql);
    }
    await _createTableAsync();
    await _seedAsync(_serializerForm(), _key(1));
    var other = Guid.CreateVersion7();
    await _executeAsync($"SELECT public.register_instance_heartbeat('{other}', 'svc', 'old-host', 1, '{{\"Version\":\"1.0.0\"}}'::jsonb, now(), now() + interval '60 seconds')");
    var services = new ServiceCollection();
    var connectionString = _connectionString;
    services.AddScoped(_ => _context<HeldStepContext>(connectionString));
    services.AddSingleton<ILibraryVersionProvider>(new LibraryVersionProvider("2.0.0"));
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "svc", "host", 1));
    await using var provider = services.BuildServiceProvider();
    var step = new DocumentKeyRewriteStep(typeof(HeldStepContext), timeProvider: new FakeTimeProvider());

    await using (var scope = provider.CreateAsyncScope()) {
      await step.RunAsync(scope.ServiceProvider, CancellationToken.None);
    }
    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {TABLE} WHERE data ? 'Inner'")).IsEqualTo("1")
      .Because("an instance of another release may still write the serializer's keys, so nothing is moved yet");

    await _executeAsync($"DELETE FROM wh_service_instances WHERE instance_id = '{other}'");
    await using (var scope = provider.CreateAsyncScope()) {
      await step.RunAsync(scope.ServiceProvider, CancellationToken.None);
    }

    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {TABLE} WHERE data ? 'Inner'")).IsEqualTo("0");
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_stored_form_migrations WHERE name LIKE 'document-key:%' AND settled_at IS NOT NULL"))
      .IsEqualTo("1");
  }
}
