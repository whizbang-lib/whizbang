// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2867: a received event whose first hop names a known origin keeps that origin; the owner of its type's namespace is
/// only the fallback. The correction (#2116) gave every row of a type another service owns to that owner, its position
/// cleared, even when the row's first hop named the service that wrote it and had positioned it. These tests run the
/// real <c>wh_integrity_correct_origins</c>, <c>_wh_first_hop_known_origin</c> and <c>wh_first_hop_origins</c>
/// (migration 983), the one-time re-walk, and the maintenance step that drives the walk.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/983_AnEventsFirstHopNamesItsOrigin.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
[Category("Integration")]
[Category("Shard5")]
public partial class OriginFirstHopCorrectionSqlTests : EFCoreTestBase {
  private const string ORDERS_TYPE = "App.Contracts.Orders.Placed, App.Contracts";
  private const string TENANT = "tenant-a";
  private const string FINGERPRINT = "fingerprint-1";
  private const int NO_REBROADCAST = 4;
  private const int COLLECTIVE = 1;
  private static readonly Guid _owner = Guid.Parse("0a000000-0000-0000-0000-0000000000a1");
  private static readonly Guid _writer = Guid.Parse("0c000000-0000-0000-0000-0000000000c1");
  private static readonly Guid _relay = Guid.Parse("0b000000-0000-0000-0000-0000000000b1");
  private static readonly string[] _billingDomain = ["app.contracts.billing"];
  private static readonly string[] _ordersDomain = ["app.contracts.orders"];

  // ── the correction ────────────────────────────────────────────────────

  [Test]
  public async Task Correct_ARowWhoseFirstHopNamesItsKnownOrigin_KeepsItsOriginAndPositionAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "Writer-Service");
    var stream = TrackedGuid.New().Value;
    var written = await _storeAsync(conn, stream, 1, _writer, 41, _hop(" writer-service "));
    var (after, through) = await _windowAsync(conn);

    var rows = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, written)).IsEqualTo(((Guid?)_writer, (long?)41))
      .Because("the first hop names the service that wrote it, a known origin, so the namespace's owner is not asked");
    await Assert.That(rows).IsEquivalentTo([(true, (string?)null, (Guid?)null, (Guid?)null, 0)])
      .Because("nothing was corrected, and the walk advanced");
    await Assert.That(await _bucketsAsync(conn, _writer, stream)).IsEqualTo(1L).Because("its digest stays in the writer's lane");
  }

  [Test]
  public async Task Correct_ARowMovedToTheOwner_ReturnsToTheWriterItsFirstHopNames_AndForgetsTheOwnersUnknownAnswerAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var stream = TrackedGuid.New().Value;
    var moved = await _storeAsync(conn, stream, 1, _owner, null, _hop("writer-service"));
    await _execAsync(conn, "INSERT INTO wh_origin_position_unknown (event_id, origin_service_id) VALUES (@id, @origin)",
      ("id", moved), ("origin", _owner));
    var (after, through) = await _windowAsync(conn);

    var rows = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, moved)).IsEqualTo(((Guid?)_writer, (long?)null))
      .Because("the earlier rule moved it to the owner; its first hop names the writer, which fills its position when asked");
    await Assert.That(rows).IsEquivalentTo([(true, (string?)ORDERS_TYPE, (Guid?)_owner, (Guid?)_writer, 1)]);
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = $1", moved))
      .IsEqualTo(0L).Because("the owner's unknown answer is forgotten, so the position fill asks the writer");
    await Assert.That(await _bucketsAsync(conn, _writer, stream)).IsEqualTo(1L).Because("its digest moves to the writer's lane");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_stream_digests WHERE origin_service_id = $1", _owner))
      .IsEqualTo(0L).Because("the owner's emptied bucket is removed");
  }

  [Test]
  public async Task Correct_AFirstHopNamingAThirdKnownOrigin_TakesThatOriginAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    await _knownAsync(conn, _relay, "relay-service");
    var relayed = await _storeAsync(conn, TrackedGuid.New().Value, 1, _relay, 51, _hop("writer-service"));
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, relayed)).IsEqualTo(((Guid?)_writer, (long?)null))
      .Because("the first hop's known origin wins over the namespace's owner, and the relay's position is not the writer's");
  }

  [Test]
  public async Task Correct_AFirstHopNamingNoKnownOrigin_FallsBackToTheOwnerAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var unknownName = await _storeAsync(conn, TrackedGuid.New().Value, 1, _relay, 61, _hop("someone-else"));
    var noName = await _storeAsync(conn, TrackedGuid.New().Value, 1, _relay, 62, metadata: null);
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, unknownName)).IsEqualTo(((Guid?)_owner, (long?)null))
      .Because("a first hop naming no known origin is no evidence, so ownership decides as before");
    await Assert.That(await _originOfAsync(conn, noName)).IsEqualTo(((Guid?)_owner, (long?)null))
      .Because("a row with no stored body names nothing either");
  }

  [Test]
  public async Task Correct_ANameTwoKnownOriginsShare_FallsBackToTheOwnerAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "shared-name");
    await _knownAsync(conn, _relay, "Shared-Name");
    var row = await _storeAsync(conn, TrackedGuid.New().Value, 1, _writer, 71, _hop("shared-name"));
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, row)).IsEqualTo(((Guid?)_owner, (long?)null))
      .Because("a name two services answer to names neither");
  }

  [Test]
  public async Task Correct_AnOwnerAnnouncedOnlyByItsClaim_IsAKnownOriginByNameAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, "SELECT * FROM wh_integrity_record_domain_claims(@owner, @name, NULL, @domains)",
      ("owner", _writer), ("name", "writer-service"), ("domains", _billingDomain));
    var row = await _storeAsync(conn, TrackedGuid.New().Value, 1, _writer, 72, _hop("writer-service"));
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, row)).IsEqualTo(((Guid?)_writer, (long?)72))
      .Because("a service known only from the domains it announces is known by the name it announced");
  }

  [Test]
  public async Task Correct_ACarriedFanOutChild_FollowsTheOwner_ADerivedOneItsFirstHopAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _relay, "relay-service");
    var composite = TrackedGuid.New().Value;
    // A redelivery child keeps the id its bundle carried; its first hop is the bundle's lineage hop, naming the answerer.
    var carried = await _storeAsync(conn, TrackedGuid.New().Value, 1, _relay, 81, _hop("relay-service", causation: composite),
      flags: NO_REBROADCAST);
    // A composite's child derives its id from the composite, so it keeps the composite's first 80 bits.
    var derivedId = CompositeChildIdentity.ForChild(composite, 0, ORDERS_TYPE);
    var derived = await _storeAsync(conn, TrackedGuid.New().Value, 1, _relay, 82, _hop("relay-service", causation: composite),
      flags: NO_REBROADCAST, eventId: derivedId);
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, carried)).IsEqualTo(((Guid?)_owner, (long?)null))
      .Because("a carried child's first hop names whoever answered the bundle, not its writer: ownership decides (#2116)");
    await Assert.That(await _originOfAsync(conn, derived)).IsEqualTo(((Guid?)_relay, (long?)82))
      .Because("a composite's derived child was sent by the service that wrote the composite, which its first hop names");
  }

  [Test]
  public async Task Correct_ACollectiveRow_FollowsTheSameRuleAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var kept = await _storeAsync(conn, TrackedGuid.New().Value, 1, _writer, 91, _hop("writer-service"), flags: COLLECTIVE);
    var moved = await _storeAsync(conn, TrackedGuid.New().Value, 1, _writer, 92, _hop("nobody-known"), flags: COLLECTIVE);
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through, (ORDERS_TYPE, _owner));

    await Assert.That(await _originOfAsync(conn, kept)).IsEqualTo(((Guid?)_writer, (long?)91));
    await Assert.That(await _originOfAsync(conn, moved)).IsEqualTo(((Guid?)_owner, (long?)null));
  }

  // ── the receive path's question ───────────────────────────────────────

  [Test]
  public async Task FirstHopOrigins_NameTheKnownOriginOfEachHeldEvent_AndNoOtherAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var named = await _storeAsync(conn, TrackedGuid.New().Value, 1, _owner, null, _hop("writer-service"));
    var unnamed = await _storeAsync(conn, TrackedGuid.New().Value, 1, _owner, null, _hop("nobody-known"));
    var notHeld = TrackedGuid.New().Value;

    var answer = await _firstHopOriginsAsync(conn, named, unnamed, notHeld, named);

    await Assert.That(answer).IsEquivalentTo([(named, _writer)])
      .Because("only a held event whose first hop names a known origin is answered, once");
  }

  [Test]
  public async Task FirstHopOrigins_ThroughTheCoordinator_AnswerTheHeldEventsAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var named = await _storeAsync(conn, TrackedGuid.New().Value, 1, _owner, null, _hop("writer-service"));
    await using var context = CreateDbContext();
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions());

    await using var gatedContext = CreateDbContext();
    using var gate = new WorkCoordinatorGate(maxConcurrent: 1, logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkCoordinatorGate>.Instance);
    IWorkCoordinator gated = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(gatedContext, JsonContextRegistry.CreateCombinedOptions(), gate: gate);

    var answer = await coordinator.GetFirstHopOriginsAsync([named, TrackedGuid.New().Value]);
    var none = await coordinator.GetFirstHopOriginsAsync([]);
    var throughTheGate = await gated.GetFirstHopOriginsAsync([named]);

    await Assert.That(answer.Count).IsEqualTo(1);
    await Assert.That(answer[named]).IsEqualTo(_writer);
    await Assert.That(none.Count).IsEqualTo(0).Because("no ids asks nothing");
    await Assert.That(throughTheGate[named]).IsEqualTo(_writer).Because("a gated coordinator answers the same, inside its gate");
  }

  // ── the re-walk ───────────────────────────────────────────────────────

  [Test]
  public async Task Migration950_SendsTheWalkBackToTheStart_Once_AndTheStepReturnsEveryMovedRowToItsWriterAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    await _execAsync(conn, "SELECT * FROM wh_integrity_record_domain_claims(@owner, @name, NULL, @domains)",
      ("owner", _owner), ("name", "owner-service"), ("domains", _ordersDomain));
    var stream = TrackedGuid.New().Value;
    var first = await _storeAsync(conn, stream, 1, _owner, null, _hop("writer-service"));
    var second = await _storeAsync(conn, stream, 2, _owner, null, _hop("writer-service"));
    var owners = await _storeAsync(conn, stream, 3, _owner, 7, _hop("owner-service"));
    // The earlier rule already walked the whole store: its cursor sits past every row.
    var services = _services();
    var fingerprint = await _scalarAsync<long>(conn, "SELECT max(commit_sequence) FROM wh_event_store");
    _ = await new MisattributedOriginCorrectionStep(NullLogger.Instance).CorrectAsync(services, CancellationToken.None);
    await _execAsync(conn, "UPDATE wh_integrity_origin_correction SET through_commit_sequence = @t", ("t", fingerprint));
    await _execAsync(conn, "UPDATE wh_event_store SET origin_service_id = @owner, origin_commit_sequence = NULL WHERE event_id = ANY(@ids)",
      ("owner", _owner), ("ids", new[] { first, second }));
    // The upgrade runs once per database; the template this database was copied from already ran it.
    await _execAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'origin_correction_first_hop_rewalked'");

    await _execAsync(conn, _migrationSql("983_"));
    var cursorAfterUpgrade = await _scalarAsync<long>(conn, "SELECT through_commit_sequence FROM wh_integrity_origin_correction");
    var walked = await new MisattributedOriginCorrectionStep(NullLogger.Instance).CorrectAsync(services, CancellationToken.None);
    await _execAsync(conn, _migrationSql("983_"));
    var cursorAfterRerun = await _scalarAsync<long>(conn, "SELECT through_commit_sequence FROM wh_integrity_origin_correction");
    await _execAsync(conn, "UPDATE wh_integrity_origin_correction SET through_commit_sequence = 0");
    var again = await new MisattributedOriginCorrectionStep(NullLogger.Instance).CorrectAsync(services, CancellationToken.None);

    await Assert.That(cursorAfterUpgrade).IsEqualTo(0L).Because("the upgrade sends the walk back to the start");
    await Assert.That(walked.Corrected).IsEqualTo(2L);
    await Assert.That(await _originOfAsync(conn, first)).IsEqualTo(((Guid?)_writer, (long?)null));
    await Assert.That(await _originOfAsync(conn, second)).IsEqualTo(((Guid?)_writer, (long?)null));
    await Assert.That(await _originOfAsync(conn, owners)).IsEqualTo(((Guid?)_owner, (long?)7))
      .Because("the owner's own event, whose first hop names it, stands");
    await Assert.That(cursorAfterRerun).IsGreaterThan(0L).Because("running the migration again leaves the cursor: the re-walk is once");
    await Assert.That(again.Corrected).IsEqualTo(0L).Because("walking again changes nothing: every row is at its origin");
  }

  // ── fixture ───────────────────────────────────────────────────────────

  private static string _hop(string service, Guid? causation = null) {
    var hop = new Dictionary<string, object> { ["si"] = new Dictionary<string, string> { ["sn"] = service }, ["ts"] = "2026-11-01T00:00:00Z" };
    if (causation is { } ca) {
      hop["ca"] = ca.ToString("D");
    }
    return JsonSerializer.Serialize(new Dictionary<string, object> { ["Hops"] = new[] { hop } });
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static Task _knownAsync(NpgsqlConnection conn, Guid origin, string name) =>
    _execAsync(conn, "INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, last_checkpoint_at) VALUES (@id, @name, NOW())",
      ("id", origin), ("name", name));

  /// <summary>Stores one event as the emit chain does, with its body and metadata, folding its digest into its lane.</summary>
  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, Guid stream, int version, Guid? origin, long? originSequence,
      string? metadata, int flags = 0, Guid? eventId = null) {
    var id = eventId ?? TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      VALUES (@event, @stream, @stream, 'Thing', @type, jsonb_build_object('t', @tenant::text), @version,
              nextval('wh_commit_seq'), @flags, NOW() - INTERVAL '2 hours', @origin, @sequence)
      """, ("event", id), ("stream", stream), ("type", ORDERS_TYPE), ("tenant", TENANT), ("version", version),
      ("flags", flags), ("origin", (object?)origin ?? DBNull.Value), ("sequence", (object?)originSequence ?? DBNull.Value));
    if (metadata is not null) {
      await _execAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@event, '{}'::jsonb, @meta::jsonb)",
        ("event", id), ("meta", metadata));
    }
    await _execAsync(conn,
      "SELECT _wh_fold_stream_digests(ARRAY[@lane], ARRAY[@tenant::text], ARRAY[@type::text], ARRAY[@stream], ARRAY[@event], 'fold', NOW())",
      ("lane", origin ?? Guid.Empty), ("tenant", TENANT), ("type", ORDERS_TYPE), ("stream", stream), ("event", id));
    return id;
  }

  private static async Task<(long After, long Through)> _windowAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT after_commit_sequence, through_commit_sequence FROM wh_integrity_origin_correction_window($1, $2)";
    cmd.Parameters.AddWithValue(FINGERPRINT);
    cmd.Parameters.AddWithValue(100);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<List<(bool Advanced, string? Type, Guid? From, Guid? To, int Count)>> _correctAsync(
      NpgsqlConnection conn, long after, long through, params (string Type, Guid Owner)[] targets) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT advanced, event_type, from_origin, to_owner, corrected_count FROM wh_integrity_correct_origins($1, $2, $3, $4)";
    cmd.Parameters.AddWithValue(after);
    cmd.Parameters.AddWithValue(through);
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, Value = targets.Select(t => t.Type).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, Value = targets.Select(t => t.Owner).ToArray() });
    var rows = new List<(bool, string?, Guid?, Guid?, int)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetInt32(4)));
    }
    return rows;
  }

  private static async Task<List<(Guid EventId, Guid Origin)>> _firstHopOriginsAsync(NpgsqlConnection conn, params Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id, origin_service_id FROM wh_first_hop_origins($1)";
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, Value = ids });
    var rows = new List<(Guid, Guid)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetGuid(1)));
    }
    return rows;
  }

  private static async Task<(Guid? Origin, long? Sequence)> _originOfAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_service_id, origin_commit_sequence FROM wh_event_store WHERE event_id = $1";
    cmd.Parameters.AddWithValue(eventId);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (await reader.IsDBNullAsync(0) ? null : reader.GetGuid(0), await reader.IsDBNullAsync(1) ? null : reader.GetInt64(1));
  }

  /// <summary>How many digest buckets of the lane equal a recompute over the stream's events recorded in it.</summary>
  private static Task<long> _bucketsAsync(NpgsqlConnection conn, Guid lane, Guid stream) =>
    _scalarAsync<long>(conn, """
      SELECT count(*) FROM (
        SELECT event_type, bit_xor(_wh_digest_lane(event_id, 0)) AS lo, bit_xor(_wh_digest_lane(event_id, 1)) AS hi, count(*)::int AS n
        FROM wh_event_store
        WHERE stream_id = $2 AND COALESCE(origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid) = $1
        GROUP BY event_type
      ) e
      JOIN wh_stream_digests d ON d.origin_service_id = $1 AND d.stream_id = $2 AND d.event_type = e.event_type
      WHERE d.digest_lo = e.lo AND d.digest_hi = e.hi AND d.event_count = e.n
      """, lane, stream);

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

  private ServiceProvider _services() =>
    new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(new StreamIntegrityOptions()))
      .BuildServiceProvider();

  private static string _migrationSql(string prefix) =>
    new PostgresMigrationProvider().GetMigrations().Single(m => m.Name.StartsWith(prefix, StringComparison.Ordinal)).Sql;

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
