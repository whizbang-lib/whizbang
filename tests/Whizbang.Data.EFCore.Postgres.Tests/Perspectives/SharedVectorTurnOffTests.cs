// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pgvector;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2631: turning <c>Shared</c> off never holds a start. The start only records it; the maintenance step gives the rows
/// their vectors back in the background, resuming across restarts; meanwhile the build that no longer shares the field
/// reads the table through its view, which reads either place, because the framework chose that from the state it read,
/// and writes the vector inline. The view, the reference column and the vector table go only once every live instance
/// has read that the field settled.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/SharedVectorFieldStates.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/SharedVectorMaintenanceStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/SharedVectorCommandInterceptor.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
[NotInParallel(SharedVectorStates.KEY)]   // the shared vector field states are process-wide
public class SharedVectorTurnOffTests : EFCoreTestBase {
  private const string TABLE = SharedVectorDbContext.SHARED_TABLE;
  private const string VIEW = SharedVectorDbContext.SHARED_CONTRACT + "__rw";

  private static readonly float[][] _vectors = [[1f, 0f, 0f], [0f, 1f, 0f], [0f, 0f, 1f], [-0f, 2f, 3f], [float.Epsilon, 4f, 5f], [6f, 7f, float.MaxValue]];

  private NpgsqlDataSource _dataSource = null!;
  private string _store = "";
  private readonly SharedVectorSearchTests.CapturingInterceptor _captured = new();
  private readonly List<Guid> _ids = [];

  [Before(Test)]
  public async Task SetupSharedVectorStatesAsync() {
    var builder = new NpgsqlDataSourceBuilder(ConnectionString);
    builder.UseVector();
    _dataSource = builder.Build();
    await SharedVectorDbContext.InitializeAsync(_dataSource);
    await using var connection = await _dataSource.OpenConnectionAsync();
    _store = SharedVectorFields.Store(connection.Database, "public");
    foreach (var vector in _vectors) {
      var id = Guid.CreateVersion7();
      _ids.Add(id);
      await using var context = _context();
      await new EFCorePostgresPerspectiveStore<SharedVectorDocument>(context, TABLE).UpsertWithPhysicalFieldsAsync(
        id, new SharedVectorDocument { Title = "t", Embedding = [] },
        new Dictionary<string, object?> { ["embedding"] = new Vector(vector), ["embedding_hash"] = null });
    }
    // The registry as the build that turned the field off wrote it: the table, with no reference column.
    await _executeAsync("""
      INSERT INTO wh_perspective_registry (clr_type_name, table_name, schema_json, schema_hash, service_name, created_at, updated_at)
      VALUES ('UnsharedVectorDocument', @t, '{"columns": [{"name": "embedding"}]}'::jsonb, 'h', 'svc', now(), now())
      """, ("t", TABLE));
  }

  [After(Test)]
  public async Task TeardownSharedVectorStatesAsync() {
    SharedVectorFields.Replace(_store, []);
    SharedVectorFields.Declare([]);
    await _dataSource.DisposeAsync();
  }

  [Test]
  public async Task TheStart_RecordsTheTurnOff_AndReadsTheStates_WithoutMovingARowAsync() {
    await _startAsync();

    await Assert.That(await _scalarAsync<string>($"SELECT state FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'"))
      .IsEqualTo("converting_out");
    await Assert.That(await _referencedAsync()).IsEqualTo((long)_vectors.Length).Because("the start moves no row");
    await Assert.That(SharedVectorFields.ViewOf(_store, TABLE)).IsEqualTo(VIEW);
    await Assert.That(await _scalarAsync<long>(
      $"SELECT count(*) FROM wh_stored_form_migrations WHERE name = '{TABLE}.embedding:inline-vectors' AND settled_at IS NULL")).IsEqualTo(1L);
  }

  [Test]
  public async Task MidTurnOff_TheBuildThatNoLongerSharesTheField_ReadsEveryRowFromEitherPlace_AndWritesInlineAsync() {
    await _startAsync();
    await _stepAsync(batch: 3, batches: 1);
    var referenced = await _referencedAsync();

    await using var context = _context();
    var rows = await context.Set<PerspectiveRow<UnsharedVectorDocument>>().ToListAsync();
    var nearest = await context.Set<PerspectiveRow<UnsharedVectorDocument>>().AsNoTracking()
      .OrderByL2Distance(m => m.Embedding, _vectors[4]).Take(1).SingleAsync();
    var withVector = await context.Set<PerspectiveRow<UnsharedVectorDocument>>().WhereHasVector(m => m.Embedding).CountAsync();
    var loaded = await new EFCorePostgresPerspectiveStore<UnsharedVectorDocument>(context, TABLE).GetByStreamIdAsync(_ids[^1]);
    var written = Guid.CreateVersion7();
    await new EFCorePostgresPerspectiveStore<UnsharedVectorDocument>(context, TABLE).UpsertWithPhysicalFieldsAsync(
      written, new UnsharedVectorDocument { Title = "new", Embedding = [] },
      new Dictionary<string, object?> { ["embedding"] = new Vector(_vectors[0]) });
    var reads = _captured.Texts.Where(t => t.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
      || t.Contains("\nSELECT", StringComparison.Ordinal)).ToList();

    await Assert.That(referenced).IsEqualTo(3L).Because("control: half the rows still hold a reference");
    foreach (var (id, vector) in _ids.Zip(_vectors)) {
      await Assert.That(_bits(rows.Single(r => r.Id == id).Data.Embedding!)).IsEquivalentTo(_bits(vector));
    }
    await Assert.That(nearest.Id).IsEqualTo(_ids[4]);
    await Assert.That(withVector).IsEqualTo(_vectors.Length);
    await Assert.That(_bits(loaded!.Embedding!)).IsEquivalentTo(_bits(_vectors[^1]));
    await Assert.That(reads).IsNotEmpty();
    await Assert.That(reads.Any(t => t.Contains(TABLE + " AS ", StringComparison.Ordinal) || t.Contains($"\"{TABLE}\" AS ", StringComparison.Ordinal)))
      .IsFalse().Because("nothing reads the bare column while the conversion is open");
    await Assert.That(await _scalarAsync<long>(
      $"SELECT count(*) FROM {TABLE} WHERE id = @id AND embedding IS NOT NULL AND embedding_hash IS NULL", ("id", written))).IsEqualTo(1L)
      .Because("a write keeps its vector inline");
  }

  [Test]
  public async Task ATurnOff_ResumesAcrossRestarts_Settles_AndItsObjectsGoOnlyOnceEveryLiveInstanceReadThatAsync() {
    var instance = Guid.CreateVersion7();
    await _startAsync();
    var partial = await _stepAsync(batch: 2, batches: 1);
    await _startAsync();
    var afterRestart = await _referencedAsync();
    await _beatAsync(instance);
    var settled = await _stepAsync(batch: 2, batches: 10);
    var viewWhileUnseen = SharedVectorFields.ViewOf(_store, TABLE);
    var tableWhileUnseen = await _scalarAsync<string?>($"SELECT to_regclass('{VIEW}')::text");

    await using (var command = (await _dataSource.OpenConnectionAsync()).CreateCommand()) {
      await SharedVectorFieldStates.RefreshAsync(command, "", _store, NullLogger.Instance, CancellationToken.None);
      await command.Connection!.DisposeAsync();
    }
    var viewOnceSeen = SharedVectorFields.ViewOf(_store, TABLE);
    await _beatAsync(instance);
    var dropped = await _stepAsync(batch: 2, batches: 10);
    await using var context = _context();
    var rows = await context.Set<PerspectiveRow<UnsharedVectorDocument>>().ToListAsync();

    await Assert.That(partial.RowsConverted).IsEqualTo(2L);
    await Assert.That(afterRestart).IsEqualTo((long)_vectors.Length - 2).Because("a restart resumes; it neither redoes nor holds");
    await Assert.That(settled.FieldsDropped).IsEqualTo(0).Because("the live instance has not read that the field settled");
    await Assert.That(viewWhileUnseen).IsEqualTo(VIEW).Because("its last reading is the open conversion, so it still reads the view");
    await Assert.That(tableWhileUnseen).IsEqualTo(VIEW);
    await Assert.That(viewOnceSeen).IsNull().Because("every row holds its vector again, so the table is read as it is");
    await Assert.That(dropped.FieldsDropped).IsEqualTo(1);
    await Assert.That(await _scalarAsync<string?>($"SELECT to_regclass('{VIEW}')::text")).IsNull();
    await Assert.That(await _scalarAsync<long>(
      $"SELECT count(*) FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attname = 'embedding_hash' AND NOT attisdropped")).IsEqualTo(0L);
    foreach (var (id, vector) in _ids.Zip(_vectors)) {
      await Assert.That(_bits(rows.Single(r => r.Id == id).Data.Embedding!)).IsEquivalentTo(_bits(vector));
    }
  }

  [Test]
  public async Task AHeartbeatRead_WhereTheFunctionIsMissing_ReadsNone_AndOneThatFails_KeepsTheLastReadingAsync() {
    await _startAsync();
    await _executeAsync("CREATE SCHEMA sv_bare");
    await using var connection = await _dataSource.OpenConnectionAsync();

    await using (var missing = connection.CreateCommand()) {
      await SharedVectorFieldStates.RefreshAsync(missing, "sv_bare.", "db/sv_bare", NullLogger.Instance, CancellationToken.None);
    }
    await using var closed = new NpgsqlConnection(ConnectionString);
    await using (var failing = closed.CreateCommand()) {
      await SharedVectorFieldStates.RefreshAsync(failing, "", _store, NullLogger.Instance, CancellationToken.None);
      await SharedVectorFieldStates.RefreshAsync(failing, "", _store, null, CancellationToken.None);
    }

    await Assert.That(SharedVectorFields.ObservedSequence("db/sv_bare")).IsEqualTo(0L);
    await Assert.That(SharedVectorFields.ViewOf(_store, TABLE)).IsEqualTo(VIEW).Because("a failed read leaves the last reading");
    await Assert.That(() => SharedVectorFieldStates.RefreshAsync(null!, "", _store, null, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AStartOnASchemaWithoutSharedVectors_ReadsNothing_AndAFailedReadIsNotFatalAsync() {
    await _executeAsync("CREATE SCHEMA sv_bare");
    await using var connection = await _dataSource.OpenConnectionAsync();
    var declared = new PerspectiveRegistryPayload("svc", $$$"""
      [{"TableName": "{{{TABLE}}}", "SchemaJson": {"columns": [{"name": "embedding"}, {"name": "embedding_hash"}, {"name": "id_hash"}]}},
       {"TableName": "wh_per_other"}, {"TableName": "wh_per_bare", "SchemaJson": {}},
       {"TableName": "wh_per_names", "SchemaJson": {"columns": ["embedding", "embedding_hash", {"name": 1}]}}]
      """);

    await SharedVectorFieldStates.StartAsync(connection, "sv_bare", [declared], 30, NullLogger.Instance, CancellationToken.None);
    var bare = SharedVectorFields.ObservedSequence(SharedVectorFields.Store(connection.Database, "sv_bare"));
    await using var closed = new NpgsqlConnection(ConnectionString);
    await SharedVectorFieldStates.StartAsync(closed, "public", [], 30, NullLogger.Instance, CancellationToken.None);

    await Assert.That(bare).IsEqualTo(0L);
    await Assert.That(SharedVectorFieldStates.DeclaredShared([declared])).IsEquivalentTo([(TABLE, "embedding")])
      .Because("only a reference column beside its vector column marks a shared field; a column that is not an object naming itself marks none");
    await Assert.That(SharedVectorFields.ObservedSequence(SharedVectorFields.Store(connection.Database, "public"))).IsEqualTo(0L)
      .Because("control: the store this test reads in was never read");
    var garbled = new PerspectiveRegistryPayload("svc", "not json");
    await SharedVectorFieldStates.StartAsync(connection, "public", [garbled], 30, NullLogger.Instance, CancellationToken.None);
    await Assert.That(await _scalarAsync<string>($"SELECT state FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'"))
      .IsEqualTo("shared").Because("a start that could not read anything changed nothing, and was not stopped");
    await Assert.That(() => SharedVectorFieldStates.StartAsync(null!, "public", [], 30, NullLogger.Instance, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(() => SharedVectorFieldStates.StartAsync(connection, "public", null!, 30, NullLogger.Instance, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(() => SharedVectorFieldStates.StartAsync(connection, "public", [], 30, null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(() => SharedVectorFieldStates.DeclaredShared(null!)).Throws<ArgumentNullException>();
  }

  // ===== helpers =====

  private SharedVectorDbContext _context() =>
    new(new DbContextOptionsBuilder<SharedVectorDbContext>(SharedVectorDbContext.Options(_dataSource)).AddInterceptors(_captured).Options);

  private async Task _startAsync() {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await SharedVectorFieldStates.StartAsync(connection, "public", [], 30, NullLogger.Instance, CancellationToken.None);
  }

  private async Task<SharedVectorMaintenanceResult> _stepAsync(int batch, int batches) {
    var services = new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => await _dataSource.OpenConnectionAsync(ct), "public"))
      .BuildServiceProvider();
    return await new SharedVectorMaintenanceStep(NullLogger.Instance, batch, batches).RunOnceAsync(services, CancellationToken.None);
  }

  private Task _beatAsync(Guid instance) =>
    _executeAsync("SELECT record_heartbeat(@id, 'svc', 'host', 1, @m::jsonb)",
      ("id", instance),
      ("m", $"{{\"{Whizbang.Core.Messaging.HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY}\": {SharedVectorFields.ObservedSequence(_store)}}}"));

  private Task<long> _referencedAsync() => _scalarAsync<long>($"SELECT count(*) FROM {TABLE} WHERE embedding_hash IS NOT NULL");

  private async Task<T> _scalarAsync<T>(string sql, params (string Name, object? Value)[] parameters) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
    var result = await command.ExecuteScalarAsync();
    return result is DBNull ? default! : (T)result!;
  }

  private async Task _executeAsync(string sql, params (string Name, object? Value)[] parameters) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
    await command.ExecuteNonQueryAsync();
  }

  private static int[] _bits(float[] vector) => [.. vector.Select(BitConverter.SingleToInt32Bits)];
}
