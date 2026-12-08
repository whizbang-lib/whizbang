// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2943, against the real functions (migration 1036): the origin proves what it holds as received from an asker from its
/// database archive and from the digest bucket it keeps under the asker's lane; the asker returns to its own lane only
/// the events its own publish wrote that fold to that bucket exactly.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1036_AnArchivedStreamsLaneSplitIsReturnedByItsBucket.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class LaneSplitProofSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.ChatMessagePosted, Upstream.Contracts";
  private const string SERVICE = "consumer-svc";
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task HeldAsReceivedFrom_NamesAnEventItsDatabaseArchiveHoldsFromTheAskerAsync() {
    var (coordinator, conn, type) = await _arrangeAsync();
    var asker = TrackedGuid.New().Value;
    var (fromAsker, fromAnother) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    foreach (var (id, origin) in new[] { (fromAsker, asker), (fromAnother, TrackedGuid.New().Value) }) {
      await _execAsync(conn, """
        INSERT INTO wh_event_archive (event_id, stream_id, event_type, version, origin_service_id)
        VALUES ($1, $2, $3, 1, $4)
        """, id, TrackedGuid.New().Value, type, origin);
    }
    IWorkCoordinator work = coordinator;

    var held = await work.IntegrityHeldAsReceivedFromAsync(asker, [fromAsker, fromAnother, TrackedGuid.New().Value]);

    await Assert.That(held).IsEquivalentTo([fromAsker])
      .Because("the archive keeps the origin each event was received from; only the asker's prove the asker wrote them");
  }

  [Test]
  public async Task RequesterLaneDigests_AreTheBucketsUnderTheAskersLane_ForTheNamedStreamsAsync() {
    var (coordinator, conn, type) = await _arrangeAsync();
    var asker = TrackedGuid.New().Value;
    var (named, empty, unnamed) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _bucketAsync(conn, asker, type, named, 25);
    await _bucketAsync(conn, TrackedGuid.New().Value, type, named, 15);   // another lane of the same stream
    await _bucketAsync(conn, asker, type, empty, 0);                      // holds nothing
    await _bucketAsync(conn, asker, type, unnamed, 4);                    // a stream the ask did not name
    IWorkCoordinator work = coordinator;

    var buckets = await work.IntegrityRequesterLaneDigestsAsync(asker, null, [named, empty]);
    var ofAnotherType = await work.IntegrityRequesterLaneDigestsAsync(asker, ["Upstream.Contracts.Other, Upstream.Contracts"], [named]);
    var none = await work.IntegrityRequesterLaneDigestsAsync(asker, null, []);

    await Assert.That(buckets.Select(b => (b.StreamId, b.EventCount))).IsEquivalentTo([(named, 25)]);
    await Assert.That(ofAnotherType).IsEmpty();
    await Assert.That(none).IsEmpty();
  }

  [Test]
  public async Task RestoreByLane_ReturnsTheEventsThatFoldToTheOriginsBucket_AndNoneWhenTheyDoNotAsync() {
    var (coordinator, conn, type) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var mine = new List<Guid>();
    for (var v = 1; v <= 3; v++) {
      mine.Add(await _storeAsync(conn, stream, origin, type, v, SERVICE));
    }
    var theOrigins = await _storeAsync(conn, stream, origin, type, 4, "origin-svc");
    var bucket = await _foldAsync(conn, [.. mine], type, stream);
    IWorkCoordinator work = coordinator;

    var wrongCount = await work.IntegrityRestoreWrittenHereByLaneAsync(origin, SERVICE, [bucket with { EventCount = 4 }]);
    var wrongDigest = await work.IntegrityRestoreWrittenHereByLaneAsync(origin, SERVICE, [bucket with { DigestLo = bucket.DigestLo + 1 }]);
    var otherName = await work.IntegrityRestoreWrittenHereByLaneAsync(origin, "another-svc", [bucket]);
    var noName = await work.IntegrityRestoreWrittenHereByLaneAsync(origin, " ", [bucket]);
    var nothing = await work.IntegrityRestoreWrittenHereByLaneAsync(origin, SERVICE, []);
    await Assert.That((wrongCount, wrongDigest, otherName, noName, nothing)).IsEqualTo((0, 0, 0, 0, 0))
      .Because("nothing moves unless this service's own events fold to the origin's bucket exactly");

    var moved = await work.IntegrityRestoreWrittenHereByLaneAsync(origin, SERVICE, [bucket]);

    await Assert.That(moved).IsEqualTo(3);
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY($1) AND origin_service_id IS NULL", mine.ToArray())).IsEqualTo(3L);
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = $1 AND origin_service_id = $2", theOrigins, origin)).IsEqualTo(1L)
      .Because("the origin's own event stays under the origin");
  }

  // ===== helpers =====

  private static Task _bucketAsync(NpgsqlConnection conn, Guid lane, string type, Guid stream, int count) =>
    _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, id_lo, id_hi)
      VALUES ($1, '', $2, $3, 7, 8, $4, 9, 10)
      """, lane, type, stream, count);

  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, Guid stream, Guid origin, string type, int version, string writer) {
    var id = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'Upstream', $3, $4, nextval('wh_commit_seq'), 0, NOW() - INTERVAL '1 minute', $5, NULL)
      """, id, stream, type, version, origin);
    await _execAsync(conn, """
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      VALUES ($1, '{}'::jsonb, jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', $2::text)))))
      """, id, writer);
    await _execAsync(conn, """
      SELECT _wh_fold_stream_digests(ARRAY[$2]::uuid[], ARRAY['']::text[], ARRAY[$3]::text[], ARRAY[$4]::uuid[], ARRAY[$1]::uuid[], 'fold', NOW())
      """, id, origin, type, stream);
    return id;
  }

  // The bucket the given events fold to, as the origin would report it.
  private static async Task<StreamDigest> _foldAsync(NpgsqlConnection conn, Guid[] ids, string type, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT bit_xor(_wh_digest_lane(event_id, 0)), bit_xor(_wh_digest_lane(event_id, 1)),
             bit_xor(_wh_digest_lane(event_id, 2)), bit_xor(_wh_digest_lane(event_id, 3)), COUNT(*)::int
      FROM unnest($1::uuid[]) AS event_id
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = ids });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return new StreamDigest {
      TenantScope = "",
      EventType = type,
      StreamId = stream,
      DigestLo = reader.GetInt64(0),
      DigestHi = reader.GetInt64(1),
      IdLo = reader.GetInt64(2),
      IdHi = reader.GetInt64(3),
      EventCount = reader.GetInt32(4),
    };
  }

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, NpgsqlConnection Conn, string Type)> _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    return (coordinator, conn, await _scalarAsync<string>(conn, "SELECT normalize_event_type($1)", MESSAGE_TYPE));
  }

  [After(Test)]
  public async Task DisposeAsync() {
    foreach (var conn in _connections) {
      await conn.DisposeAsync();
    }
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
