// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2867: a redelivery child's first hop is the bundle's lineage hop, naming whoever answered. It names the writer when the
/// writer answered about its own events (every answer since #2032 says so, and the child is stored marked
/// AnsweredByWriter, 512), or when the type's owner disowned the row (answered it unknown), which a relay's rows never
/// are: their owner wrote them. These run the real <c>_wh_first_hop_known_origin</c>, <c>wh_integrity_correct_origins</c>,
/// <c>wh_integrity_return_disowned</c> and the one-time re-walk (migration 985), and the answer receptor that calls the
/// return.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/985_AWritersOwnAnswerNamesItsOrigin.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/OriginPositionReceptors.cs</code-under-test>
/// <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
[Category("Integration")]
[Category("Shard5")]
public class WriterAnsweredOriginSqlTests : EFCoreTestBase {
  private const string ORDERS_TYPE = "App.Contracts.Orders.Placed, App.Contracts";
  private const int NO_REBROADCAST = 4;
  private const int ANSWERED_BY_WRITER = 512;
  private static readonly Guid _owner = Guid.Parse("0a000000-0000-0000-0000-0000000000a1");
  private static readonly Guid _writer = Guid.Parse("0c000000-0000-0000-0000-0000000000c1");

  [Test]
  public async Task Correct_AChildAWriterAnsweredAbout_KeepsTheWriterAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var answered = await _storeAsync(conn, _writer, 41, NO_REBROADCAST | ANSWERED_BY_WRITER);
    var unmarked = await _storeAsync(conn, _writer, 42, NO_REBROADCAST);
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through);

    await Assert.That(await _originOfAsync(conn, answered)).IsEqualTo(((Guid?)_writer, (long?)41, NO_REBROADCAST | ANSWERED_BY_WRITER))
      .Because("its writer answered about it, so its lineage hop names its writer");
    await Assert.That(await _originOfAsync(conn, unmarked)).IsEqualTo(((Guid?)_owner, (long?)null, NO_REBROADCAST))
      .Because("an answer that made no claim could be a relay's, so ownership still decides (#2116)");
  }

  [Test]
  public async Task Correct_AChildItsOwnerDisowned_GoesToTheServiceThatAnsweredIt_MarkedAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var disowned = await _storeAsync(conn, _owner, null, NO_REBROADCAST);
    await _unknownAsync(conn, disowned, _owner);
    var relayed = await _storeAsync(conn, _owner, null, NO_REBROADCAST);
    var (after, through) = await _windowAsync(conn);

    _ = await _correctAsync(conn, after, through);
    await _execAsync(conn, "UPDATE wh_integrity_origin_correction SET through_commit_sequence = 0");
    var (again, againThrough) = await _windowAsync(conn);
    var second = await _correctAsync(conn, again, againThrough);

    await Assert.That(await _originOfAsync(conn, disowned)).IsEqualTo(((Guid?)_writer, (long?)null, NO_REBROADCAST | ANSWERED_BY_WRITER))
      .Because("the owner disowned it, so the service that answered it is the only one left that can have written it");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = $1", disowned))
      .IsEqualTo(0L);
    await Assert.That(await _originOfAsync(conn, relayed)).IsEqualTo(((Guid?)_owner, (long?)null, NO_REBROADCAST))
      .Because("a row its owner has not disowned may be a relay's, whose owner wrote it");
    await Assert.That(second.Sum(r => r.Count)).IsEqualTo(0)
      .Because("the mark keeps the writer's word once the move forgot the owner's answer, so a later walk leaves it");
  }

  [Test]
  public async Task ReturnDisowned_MovesWhatTheOwnerDisowned_ToItsAnswerer_AndNothingElseAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var disowned = await _storeAsync(conn, _owner, null, NO_REBROADCAST);
    await _unknownAsync(conn, disowned, _owner);
    var direct = await _storeAsync(conn, _owner, null, 0);
    await _unknownAsync(conn, direct, _owner);
    var notDisowned = await _storeAsync(conn, _owner, null, NO_REBROADCAST);
    var positioned = await _storeAsync(conn, _owner, 9, NO_REBROADCAST);
    await _unknownAsync(conn, positioned, _owner);
    var store = new OriginPositionStore(_connection());

    var moved = await store.ReturnDisownedAsync(_owner, [disowned, direct, notDisowned, positioned], CancellationToken.None);
    var none = await store.ReturnDisownedAsync(_owner, [], CancellationToken.None);

    await Assert.That(moved).IsEquivalentTo([(disowned, _writer), (direct, _writer)]);
    await Assert.That(none).IsEmpty();
    await Assert.That(await _originOfAsync(conn, disowned)).IsEqualTo(((Guid?)_writer, (long?)null, NO_REBROADCAST | ANSWERED_BY_WRITER));
    await Assert.That(await _originOfAsync(conn, direct)).IsEqualTo(((Guid?)_writer, (long?)null, 0))
      .Because("a direct delivery's first hop is its writer's own and needs no mark");
    await Assert.That((await _originOfAsync(conn, notDisowned)).Origin).IsEqualTo(_owner);
    await Assert.That((await _originOfAsync(conn, positioned)).Origin).IsEqualTo(_owner).Because("a placed row is not disowned");
  }

  [Test]
  public async Task TheAnswerReceptor_ReturnsWhatTheOriginDisowned_ToItsAnswererAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var disowned = await _storeAsync(conn, _owner, null, NO_REBROADCAST);
    await using var services = new ServiceCollection().AddSingleton(_connection()).BuildServiceProvider();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<OriginPositionsAnswerReceptor>.Instance);

    await receptor.HandleAsync(new OriginPositionsAnswer {
      OriginServiceId = _owner,
      OriginServiceName = "owner-service",
      Unknown = [disowned],
      AnswersStreamVersions = true,
      // #3087: an owner at the level that places composite children; its unknown is evidence, and disowns.
      IntegrityLevel = Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS,
    });

    await Assert.That(await _originOfAsync(conn, disowned)).IsEqualTo(((Guid?)_writer, (long?)null, NO_REBROADCAST | ANSWERED_BY_WRITER))
      .Because("the owner's unknown answer disowns it, and the next ask goes to the service that answered it");
  }

  /// <summary>
  /// #3076 against #2867, now one rule (#3087): an owner instance below the level that places composite children (one
  /// whose answer carries no integrity level) answers a fan-out child unknown because it cannot place it, not because it never wrote it. That answer is
  /// set aside and asked again; it does not disown the child, which stays with its owner until a release that can answer.
  /// </summary>
  [Test]
  public async Task TheAnswerReceptor_DoesNotDisownOnTheUnknownAnswerOfAReleaseThatCannotPlaceChildrenAsync() {
    await using var conn = await _openAsync();
    await _knownAsync(conn, _writer, "writer-service");
    var child = await _storeAsync(conn, _owner, null, NO_REBROADCAST);
    await using var services = new ServiceCollection().AddSingleton(_connection()).BuildServiceProvider();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<OriginPositionsAnswerReceptor>.Instance);

    await receptor.HandleAsync(new OriginPositionsAnswer { OriginServiceId = _owner, OriginServiceName = "owner-service", Unknown = [child] });

    await Assert.That(await _originOfAsync(conn, child)).IsEqualTo(((Guid?)_owner, (long?)null, NO_REBROADCAST))
      .Because("an earlier release's unknown answer about a fan-out child is set aside, never read as disowning it");
  }

  [Test]
  public async Task Migration952_RewalksOnce_ReturningWhatTheOwnerDisownedAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, "INSERT INTO wh_integrity_origin_correction (singleton, through_commit_sequence, ownership_fingerprint) VALUES (true, 999999, 'f') ON CONFLICT (singleton) DO UPDATE SET through_commit_sequence = 999999");
    // The upgrade runs once per database; the template this database was copied from already ran it.
    await _execAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'origin_correction_disowned_rewalked'");

    await _execAsync(conn, _migrationSql("985_"));
    var afterUpgrade = await _scalarAsync<long>(conn, "SELECT through_commit_sequence FROM wh_integrity_origin_correction");
    await _execAsync(conn, "UPDATE wh_integrity_origin_correction SET through_commit_sequence = 5");
    await _execAsync(conn, _migrationSql("985_"));

    await Assert.That(afterUpgrade).IsEqualTo(0L).Because("the upgrade walks the store again from the start");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT through_commit_sequence FROM wh_integrity_origin_correction")).IsEqualTo(5L)
      .Because("once: running it again leaves the cursor where it is");
  }

  // ── fixture ───────────────────────────────────────────────────────────

  // A redelivery child: an id its bundle carried (not derived from its cause), and the bundle's lineage hop naming the
  // service that answered.
  private static string _lineage(string answerer) =>
    JsonSerializer.Serialize(new Dictionary<string, object> {
      ["Hops"] = new[] {
        new Dictionary<string, object> {
          ["si"] = new Dictionary<string, string> { ["sn"] = answerer }, ["ca"] = TrackedGuid.New().Value.ToString("D"), ["ts"] = "2026-11-01T00:00:00Z",
        },
      },
    });

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static Task _knownAsync(NpgsqlConnection conn, Guid origin, string name) =>
    _execAsync(conn, "INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, last_checkpoint_at) VALUES (@id, @name, NOW())",
      ("id", origin), ("name", name));

  private static Task _unknownAsync(NpgsqlConnection conn, Guid eventId, Guid origin) =>
    _execAsync(conn, "INSERT INTO wh_origin_position_unknown (event_id, origin_service_id) VALUES (@id, @origin)", ("id", eventId), ("origin", origin));

  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, Guid origin, long? originSequence, int flags) {
    var id = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      VALUES (@event, @stream, @stream, 'Thing', @type, jsonb_build_object('t', 'tenant-a'), 1,
              nextval('wh_commit_seq'), @flags, NOW() - INTERVAL '2 hours', @origin, @sequence);
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@event, '{}'::jsonb, @meta::jsonb);
      """, ("event", id), ("stream", stream), ("type", ORDERS_TYPE), ("flags", flags), ("origin", origin),
      ("sequence", (object?)originSequence ?? DBNull.Value), ("meta", _lineage("writer-service")));
    await _execAsync(conn,
      "SELECT _wh_fold_stream_digests(ARRAY[@lane], ARRAY['tenant-a'::text], ARRAY[@type::text], ARRAY[@stream], ARRAY[@event], 'fold', NOW())",
      ("lane", origin), ("type", ORDERS_TYPE), ("stream", stream), ("event", id));
    return id;
  }

  private static async Task<(long After, long Through)> _windowAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT after_commit_sequence, through_commit_sequence FROM wh_integrity_origin_correction_window('f', 100)";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<List<(string? Type, int Count)>> _correctAsync(NpgsqlConnection conn, long after, long through) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type, corrected_count FROM wh_integrity_correct_origins($1, $2, ARRAY[$3::text], ARRAY[$4::uuid])";
    cmd.Parameters.AddWithValue(after);
    cmd.Parameters.AddWithValue(through);
    cmd.Parameters.AddWithValue(ORDERS_TYPE);
    cmd.Parameters.AddWithValue(_owner);
    var rows = new List<(string?, int)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt32(1)));
    }
    return rows;
  }

  private static async Task<(Guid? Origin, long? Sequence, int Flags)> _originOfAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_service_id, origin_commit_sequence, COALESCE(flags, 0) FROM wh_event_store WHERE event_id = $1";
    cmd.Parameters.AddWithValue(eventId);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (await reader.IsDBNullAsync(0) ? null : reader.GetGuid(0), await reader.IsDBNullAsync(1) ? null : reader.GetInt64(1),
      reader.GetInt32(2));
  }

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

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
