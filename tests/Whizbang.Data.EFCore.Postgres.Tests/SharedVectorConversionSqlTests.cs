// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Versioning;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2631 (V8 of the vector storage plan): turning <c>Shared</c> on or off for a field whose table has rows converts
/// them, in journaled batches that resume, and every row reads its exact vector in either place until the conversion
/// finishes; the journal records the versions, so a rollback across it stands down.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/772_TurningSharedOnOrOffConvertsTheRows.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SharedVectorConversionSqlTests : EFCoreTestBase {
  private const string TABLE = "wh_per_sv_convert";
  private const string VECTORS = "wh_per_sv_convert__embedding_vectors";
  private const string VIEW = "wh_per_sv_convert__read";
  private const string IN_JOURNAL = "wh_per_sv_convert.embedding:shared-vectors";
  private const string OUT_JOURNAL = "wh_per_sv_convert.embedding:inline-vectors";

  private static readonly float[] _late = [7f, 8f, 9f];
  private static readonly float[][] _vectors = [[-0f, 1f, 2f], [float.Epsilon, 3f, 4f], [float.MaxValue, 5f, 6f], [-0f, 1f, 2f]];

  [Test]
  public async Task TurningSharedOn_OverInlineRows_ReadsBothPlacesMidway_ResumesAfterOneBatch_AndSettlesAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    var ids = await _insertInlineAsync(conn);

    await _shareAsync(conn);
    var state = await _stateAsync(conn);
    var first = await _convertAsync(conn, 1);
    var readMidway = await _readAllAsync(conn, ids);
    var inlineMidway = await _inlineAsync(conn);
    var rest = await _convertAsync(conn, 10);

    await Assert.That(state).IsEqualTo("converting_in");
    await Assert.That(first).IsEqualTo((1L, false));
    await Assert.That(inlineMidway).IsEqualTo(3L).Because("the first batch moved one row");
    await _assertBitsAsync(readMidway, ids.Count);
    await Assert.That(rest).IsEqualTo((3L, true)).Because("the next batch resumes after the first, and the walk settles");
    await Assert.That(await _stateAsync(conn)).IsEqualTo("shared");
    await Assert.That(await _inlineAsync(conn)).IsEqualTo(0L);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT count(*) FROM {VECTORS}")).IsEqualTo(3L)
      .Because("two of the four rows held the same bits");
    await _assertBitsAsync(await _readAllAsync(conn, ids), ids.Count);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT rows_converted FROM wh_stored_form_migrations WHERE name = '{IN_JOURNAL}' AND settled_at IS NOT NULL")).IsEqualTo(4L);
  }

  [Test]
  public async Task AConversionThatMeetsARowWrittenInlineBehindItsCursor_StartsAgain_AndSettlesOnlyOnceNoneIsLeftAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _insertInlineAsync(conn);
    await _shareAsync(conn);
    await _convertAsync(conn, 10);
    // A row an older build wrote inline after the walk passed its id: the trigger is off for this one write.
    await SharedVectorSqlTests._executeAsync(conn, $"ALTER TABLE {TABLE} DISABLE TRIGGER wh_share_vectors");
    var late = Guid.CreateVersion7();
    await _insertAsync(conn, late, _late);
    await SharedVectorSqlTests._executeAsync(conn, $"ALTER TABLE {TABLE} ENABLE TRIGGER wh_share_vectors");
    await SharedVectorSqlTests._executeAsync(conn,
      $"UPDATE wh_shared_vector_fields SET state = 'converting_in', convert_after = @id WHERE table_name = '{TABLE}'", ("id", late));

    var behind = await _convertAsync(conn, 10);
    var again = await _convertAsync(conn, 10);

    await Assert.That(behind).IsEqualTo((0L, false)).Because("the walk reached the end with a row still inline, so it starts again");
    await Assert.That(again).IsEqualTo((1L, true));
    await Assert.That(await _inlineAsync(conn)).IsEqualTo(0L);
  }

  [Test]
  public async Task TurningSharedOff_RestoresTheInlineColumnWithTheExactVectors_ThenDropsTheSharedObjectsOnceSeenAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _shareAsync(conn);
    var ids = await _insertInlineAsync(conn);

    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_unshare_vector_field('{TABLE}', 'embedding')");
    var writtenDuring = Guid.CreateVersion7();
    await _insertAsync(conn, writtenDuring, _late);
    ids.Add(writtenDuring);
    var writtenDuringReference = await SharedVectorSqlTests._scalarAsync<byte[]?>(conn,
      $"SELECT embedding_hash FROM {TABLE} WHERE id = @id", ("id", writtenDuring));
    var triggersWhileConverting = await _triggersAsync(conn);
    var first = await _convertAsync(conn, 2);
    var readMidway = await _readAllAsync(conn, ids);
    var (_, finished) = await _convertAsync(conn, 10);
    var settled = await _stateAsync(conn);
    var viewWhileSettled = await SharedVectorSqlTests._scalarAsync<string?>(conn, $"SELECT to_regclass('{VIEW}')::text");
    var again = await _convertAsync(conn, 10);
    var dropped = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_drop_settled_shared_vector_fields()");

    await Assert.That(writtenDuringReference).IsNull().Because("once a field converts out, a write keeps its vector inline");
    await Assert.That(triggersWhileConverting).IsEqualTo(2L)
      .Because("the trigger stays while the field converts out (it clears a write's reference), beside the view's");
    await Assert.That(first).IsEqualTo((2L, false));
    await _assertBitsAsync(readMidway, ids.Count - 1);
    await Assert.That(finished).IsTrue();
    await Assert.That(settled).IsEqualTo("converted_out");
    await Assert.That(viewWhileSettled).IsEqualTo(VIEW)
      .Because("the view stays until every live instance has read that the field settled");
    await Assert.That(again).IsEqualTo((0L, true)).Because("a settled field has nothing left to convert");
    await Assert.That(dropped).IsEqualTo(1).Because("no live instance holds it back");
    var inline = new List<float[]>();
    foreach (var id in ids) {
      inline.Add(await SharedVectorSqlTests._scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {TABLE} WHERE id = @id", ("id", id)));
    }
    await _assertBitsAsync(inline, ids.Count - 1);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT count(*) FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attname = 'embedding_hash' AND NOT attisdropped")).IsEqualTo(0L)
      .Because("the table is the unshared field's again");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string?>(conn, $"SELECT to_regclass('{VECTORS}')::text")).IsNull();
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string?>(conn, $"SELECT to_regclass('{VIEW}')::text")).IsNull();
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT count(*) FROM pg_trigger WHERE tgrelid = '{TABLE}'::regclass AND NOT tgisinternal")).IsEqualTo(0L);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT count(*) FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'")).IsEqualTo(0L);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT count(*) FROM wh_stored_form_migrations WHERE name = '{OUT_JOURNAL}' AND settled_at IS NOT NULL")).IsEqualTo(1L);
  }

  [Test]
  public async Task TurningSharedOff_KeepsTheVectorTable_WhileAKeptPreviousTableStillReferencesItAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _shareAsync(conn);
    var previous = TABLE + "_bg_old";
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, previous);
    await SharedVectorSqlTests._executeAsync(conn, $"ALTER TABLE {previous} ADD COLUMN embedding_hash bytea");
    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_attach_shared_vectors('{TABLE}', '{previous}')");

    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_unshare_vector_field('{TABLE}', 'embedding')");
    var (_, finished) = await _convertAsync(conn, 10);
    var dropped = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_drop_settled_shared_vector_fields()");

    await Assert.That(finished).IsTrue();
    await Assert.That(dropped).IsEqualTo(1);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string?>(conn, $"SELECT to_regclass('{VECTORS}')::text")).IsEqualTo(VECTORS);
  }

  [Test]
  public async Task TurningSharedOnAgain_WhileConvertingOut_ConvertsBackInAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _shareAsync(conn);
    await _insertInlineAsync(conn);
    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_unshare_vector_field('{TABLE}', 'embedding')");
    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_unshare_vector_field('{TABLE}', 'embedding')");
    await _convertAsync(conn, 2);

    await _shareAsync(conn);
    var state = await _stateAsync(conn);
    var (_, finished) = await _convertAsync(conn, 10);

    await Assert.That(state).IsEqualTo("converting_in").Because("the two rows the walk wrote back inline are moved again");
    await Assert.That(finished).IsTrue();
    await Assert.That(await _inlineAsync(conn)).IsEqualTo(0L);
    await Assert.That(await _stateAsync(conn)).IsEqualTo("shared");
  }

  [Test]
  public async Task AFieldTheRegistryNoLongerDescribesShared_IsConvertedOut_AndOneItDoes_IsLeftAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _shareAsync(conn);
    var other = "wh_per_sv_convert_kept";
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, other);
    await SharedVectorSqlTests._executeAsync(conn,
      $"SELECT wh_share_vector_field('{other}', 'embedding', '{other}__embedding_vectors', 3, '{other}__read', NULL, NULL)");
    var unregistered = "wh_per_sv_convert_unregistered";
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, unregistered);
    await SharedVectorSqlTests._executeAsync(conn,
      $"SELECT wh_share_vector_field('{unregistered}', 'embedding', '{unregistered}__embedding_vectors', 3, '{unregistered}__read', NULL, NULL)");
    await _registerAsync(conn, TABLE, "embedding");
    await _registerAsync(conn, other, "embedding", "embedding_hash");

    var started = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_unshare_undeclared_vector_fields()");

    await Assert.That(started).IsEqualTo(1);
    await Assert.That(await _stateAsync(conn)).IsEqualTo("converting_out");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string>(conn,
      $"SELECT state FROM wh_shared_vector_fields WHERE table_name = '{other}'")).IsEqualTo("shared")
      .Because("the registry still describes its reference column");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string>(conn,
      $"SELECT state FROM wh_shared_vector_fields WHERE table_name = '{unregistered}'")).IsEqualTo("shared")
      .Because("a table the registry does not describe is not this build's to convert");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_unshare_undeclared_vector_fields()")).IsEqualTo(0)
      .Because("a field already converting out is not started again");
  }

  [Test]
  public async Task AFieldThatIsNotConverting_ConvertsNothing_AndIsFinishedAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _shareAsync(conn);

    await Assert.That(await _convertAsync(conn, 10)).IsEqualTo((0L, true));
    await Assert.That(await _convertAsync(conn, 10, table: "wh_per_not_shared")).IsEqualTo((0L, true));
    await SharedVectorSqlTests._executeAsync(conn, "SELECT wh_unshare_vector_field('wh_per_not_shared', 'embedding')");
  }

  [Test]
  [Timeout(60000)]
  public async Task TheJournal_RecordsTheVersionsThatStartedTheConversion_AndARollbackAcrossItStandsDownAsync(CancellationToken ct) {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _insertInlineAsync(conn);
    await _shareAsync(conn);

    var recorded = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_record_shared_vector_conversions('9.0.0', '2.0.0')");
    var again = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_record_shared_vector_conversions('9.9.9', '9.9.9')");
    var none = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_record_shared_vector_conversions(NULL, NULL)");
    var assessment = await _assessor("1.0.0", "1.0.0").AssessAsync(ct);

    await Assert.That(recorded).IsEqualTo(1);
    await Assert.That(again).IsEqualTo(0).Because("the versions that started a conversion are kept");
    await Assert.That(none).IsEqualTo(0);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string>(conn,
      $"SELECT applied_library_version FROM wh_stored_form_migrations WHERE name = '{IN_JOURNAL}'")).IsEqualTo("9.0.0");
    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(assessment.Reason).Contains($"stored-form:{IN_JOURNAL}");
  }

  // ===== helpers =====

  private static Task _shareAsync(NpgsqlConnection conn) =>
    SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_share_vector_field('{TABLE}', 'embedding', '{VECTORS}', 3, '{VIEW}', NULL, NULL)");

  private static async Task<List<Guid>> _insertInlineAsync(NpgsqlConnection conn) {
    var ids = new List<Guid>();
    foreach (var vector in _vectors) {
      var id = Guid.CreateVersion7();
      await _insertAsync(conn, id, vector);
      ids.Add(id);
    }
    return ids;
  }

  [Test]
  public async Task ATurnedOffField_IsDroppedOnlyOnceEveryLiveInstanceHasReadThatItSettledAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _shareAsync(conn);
    await _insertInlineAsync(conn);
    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_unshare_vector_field('{TABLE}', 'embedding')");
    await _convertAsync(conn, 100);
    var settledAt = await SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT state_sequence FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'");
    var behind = Guid.CreateVersion7();
    var older = Guid.CreateVersion7();
    await _beatAsync(conn, behind, $"{{\"shared_vector_fields_observed\":{settledAt - 1}}}");
    await _beatAsync(conn, older, "{}");

    var heldBack = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_drop_settled_shared_vector_fields()");
    var viewHeld = await SharedVectorSqlTests._scalarAsync<string?>(conn, $"SELECT to_regclass('{VIEW}')::text");
    await _beatAsync(conn, behind, $"{{\"shared_vector_fields_observed\":{settledAt}}}");
    var released = await SharedVectorSqlTests._scalarAsync<int>(conn, "SELECT wh_drop_settled_shared_vector_fields()");

    await Assert.That(heldBack).IsEqualTo(0).Because("a live instance has not read that the field settled, and may read through the view");
    await Assert.That(viewHeld).IsEqualTo(VIEW);
    await Assert.That(released).IsEqualTo(1)
      .Because("every live instance has read it; one that reports no number is a build that never reads through a view");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string?>(conn, $"SELECT to_regclass('{VIEW}')::text")).IsNull();
  }

  [Test]
  public async Task EveryStateAFieldEnters_IsNumberedInOrder_AndEveryInstanceReadsThemAllAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await _shareAsync(conn);
    var shared = await _sequenceAsync(conn);
    await SharedVectorSqlTests._executeAsync(conn, $"UPDATE wh_shared_vector_fields SET dimensions = 3 WHERE table_name = '{TABLE}'");
    var unchanged = await _sequenceAsync(conn);
    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_unshare_vector_field('{TABLE}', 'embedding')");
    var off = await _sequenceAsync(conn);
    var states = await SharedVectorSqlTests._scalarAsync<string>(conn, "SELECT wh_shared_vector_field_states()::text");

    await Assert.That(shared).IsGreaterThan(0L);
    await Assert.That(unchanged).IsEqualTo(shared).Because("only a change of state is numbered");
    await Assert.That(off).IsGreaterThan(shared);
    await Assert.That(states).IsEqualTo($"""[["{TABLE}", "embedding", "converting_out", "{VIEW}", {off}]]""");
  }

  private static Task<long> _sequenceAsync(NpgsqlConnection conn) =>
    SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT state_sequence FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'");

  private static Task<long> _triggersAsync(NpgsqlConnection conn) =>
    SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT count(*) FROM pg_trigger WHERE tgrelid IN ('{TABLE}'::regclass, '{VIEW}'::regclass) AND NOT tgisinternal");

  private static Task _beatAsync(NpgsqlConnection conn, Guid instance, string metadata) =>
    SharedVectorSqlTests._executeAsync(conn, "SELECT record_heartbeat(@id, 'svc', 'host', 1, @m::jsonb)", ("id", instance), ("m", metadata));

  private static Task _insertAsync(NpgsqlConnection conn, Guid id, float[] vector) =>
    SharedVectorSqlTests._executeAsync(conn, $"""
      INSERT INTO {TABLE} (id, data, metadata, scope, created_at, updated_at, version, embedding)
      VALUES (@id, '{"{}"}', '{"{}"}', '{"{}"}', now(), now(), 1, @v::real[]::vector)
      """, ("id", id), ("v", vector));

  private static async Task<(long Converted, bool Finished)> _convertAsync(NpgsqlConnection conn, int batch, string table = TABLE) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT rows_converted, finished FROM wh_convert_shared_vectors(@t, 'embedding', @b)";
    cmd.Parameters.AddWithValue("t", table);
    cmd.Parameters.AddWithValue("b", batch);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetBoolean(1));
  }

  private static Task<string> _stateAsync(NpgsqlConnection conn) =>
    SharedVectorSqlTests._scalarAsync<string>(conn, $"SELECT state FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'");

  private static Task<long> _inlineAsync(NpgsqlConnection conn) =>
    SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE} WHERE embedding IS NOT NULL");

  private static async Task<List<float[]>> _readAllAsync(NpgsqlConnection conn, List<Guid> ids) {
    var read = new List<float[]>();
    foreach (var id in ids) {
      read.Add(await SharedVectorSqlTests._scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id)));
    }
    return read;
  }

  private static async Task _assertBitsAsync(List<float[]> read, int count) {
    for (var i = 0; i < count; i++) {
      await Assert.That(read[i].Select(BitConverter.SingleToInt32Bits).ToArray())
        .IsEquivalentTo(_vectors[i].Select(BitConverter.SingleToInt32Bits).ToArray());
    }
  }

  private static Task _registerAsync(NpgsqlConnection conn, string table, params string[] columns) =>
    SharedVectorSqlTests._executeAsync(conn, """
      INSERT INTO wh_perspective_registry (clr_type_name, table_name, schema_json, schema_hash, service_name, created_at, updated_at)
      VALUES (@t, @t, @json::jsonb, 'h', 'svc', now(), now())
      """, ("t", table), ("json", "{\"columns\": [" + string.Join(", ", columns.Select(c => $"{{\"name\": \"{c}\"}}")) + "]}"));

  private EFCorePostgresStartupAssessor _assessor(string library, string? application) {
    var services = new ServiceCollection();
    services.AddScoped(_ => CreateDbContext());
    return new EFCorePostgresStartupAssessor(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), typeof(WorkCoordinationDbContext),
      new LibraryVersionProvider(library), new ApplicationVersionProvider(ApplicationVersion.FromRecorded(application)));
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }
}
