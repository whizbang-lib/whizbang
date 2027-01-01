// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2962, end to end over two real Postgres stores and the real integrity receptors (<see cref="TwoServiceHarness"/>): a
/// receiver holds a composite's children under the ids it derived before #2266, hashing its own build's rendering of the type
/// at a contract version neither side renders now. The origin stored them under ids of its own, numbered over the non-null
/// children, each first hop naming the inbound command, and never stored the composite, which held a null inner event. The
/// origin answered the ids unknown until the receiver asked only once a day; the next daily ask carries every child the
/// receiver holds under the prefix, and the origin places each at its own copy.
/// </summary>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class LegacyChildPlacementE2ETests : EFCoreTestBase {
  private const string DURABLE = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string OLDER_BUILD = "TwoService.Contracts.OrderPlaced, TwoService.Contracts, Version=1.65.0.0, Culture=neutral, PublicKeyToken=null";
  private const string PAYLOAD = """{"k":"v"}""";

  [Test]
  public async Task TheNullGapShape_AnsweredUnknownThreeTimes_IsPlacedChildByChildOnTheNextDailyAskAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var (copies, held) = await _heldUnderTheirPre2266IdsAsync(h);

    var cycle = await h.RunConsumerPositionFillAsync();

    await Assert.That(cycle.Requested).IsEqualTo(3L);
    await _assertPlacedAsync(h, copies, held);
  }

  /// <summary>
  /// One child per ask: the held set travels with every ask, so each request carries the whole prefix and is answered
  /// exactly, wherever the batch boundaries fall.
  /// </summary>
  [Test]
  public async Task APrefixSplitAcrossAskBatches_IsPlacedInEveryBatchAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      configure: o => o.OriginPositionFill.BatchSize = 1);
    var (copies, held) = await _heldUnderTheirPre2266IdsAsync(h);

    var cycle = await h.RunConsumerPositionFillAsync();

    await Assert.That(cycle.Requested).IsEqualTo(3L);
    await Assert.That(cycle.Batches).IsGreaterThanOrEqualTo(3).Because("precondition: one child per ask");
    await _assertPlacedAsync(h, copies, held);
  }

  /// <summary>
  /// #2991: the receiver also holds the origin's copy of the first child under the origin's own id (a repair delivered it),
  /// so its legacy child of the same event was excluded from integrity as a duplicate (#2818). The excluded duplicate is
  /// not sent with the held set, the copy both sides hold is set aside, and the remaining children correspond to the
  /// origin's remaining copies, so they are placed. Sent, it made the receiver hold one child more than the origin's copies
  /// and left every child of the composite unknown.
  /// </summary>
  [Test]
  public async Task TheNullGapShape_WithAnExcludedDuplicateChild_PlacesTheRemainingChildrenAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var (copies, held) = await _heldUnderTheirPre2266IdsAsync(h);
    await h.DeliverUnderAsync(copies[0], copies[0]);
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 256 WHERE event_id = @id", ("id", held[0]));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "DELETE FROM wh_origin_position_unknown WHERE event_id = @id", ("id", held[0]));

    await h.RunConsumerPositionFillAsync();

    await _assertPlacedAsync(h, copies[1..], held[1..]);
  }

  /// <summary>
  /// #2991 (b): the remaining children are placed under the legacy ids they are held under, and the origin folds its own
  /// copies' ids at those positions. The fill records the origin's id beside each position, so the receiver's windowed type
  /// fold equals the origin's, over the epochs both sides sealed before the fill (refolded at its commit) and the open
  /// window alike, and the windowed audit's seal passes the children.
  /// </summary>
  [Test]
  public async Task TheNullGapShape_WithAnExcludedDuplicateChild_FoldsTheOriginsIds_AndTheSealPassesThemAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [DURABLE],
      configure: o => o.RepairMode = IntegrityRepairMode.ReportOnly);
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      await TwoServiceHarness.ExecuteAsync(store, """
        INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
        ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
        """);
    }
    var (copies, held) = await _heldUnderTheirPre2266IdsAsync(h);
    await h.DeliverUnderAsync(copies[0], copies[0]);
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 256 WHERE event_id = @id", ("id", held[0]));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "DELETE FROM wh_origin_position_unknown WHERE event_id = @id", ("id", held[0]));
    var fillers = (Guid)TrackedGuid.New();
    _ = await h.DeliverAsync(await h.EmitAsync([.. Enumerable.Range(0, 25).Select(_ => new TwoServiceEmit(fillers, DURABLE, 0, null, PAYLOAD))]));
    await h.CheckpointAsync();
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      await TwoServiceHarness.ExecuteAsync(store, "SELECT close_digest_epochs(NOW(), 0, 100)");
    }
    var last = await TwoServiceHarness.CountAsync(h.Origin, "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", copies));
    var head = await TwoServiceHarness.CountAsync(h.Origin, "SELECT MAX(commit_sequence) FROM wh_event_store");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_digest_epochs WHERE origin_service_id = @o AND epoch_id = @e", ("o", h.OriginId), ("e", last / 10)))
      .IsGreaterThan(0L).Because("precondition: the epoch holding the children is sealed before they are placed");

    await h.RunConsumerPositionFillAsync();

    await _assertPlacedAsync(h, copies[1..], held[1..]);
    await Assert.That(await _typeWindowAsync(h.Consumer, h.OriginId, head + 1))
      .IsEqualTo(await _typeWindowAsync(h.Origin, null, head + 1))
      .Because("each placed child folds under the origin's id, so the receiver's windowed type fold is the origin's");

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, DURABLE);

    await Assert.That(await h.SealAsync()).IsGreaterThan(last)
      .Because("the windows holding the placed children agree, so the seal passes them");
  }

  /// <summary>
  /// #3035: the null-gap shape placed child by child, each with the origin's id recorded. The stored per-stream digest still
  /// folds the legacy ids the children are held under, and is never rewritten. The table-level manifests an older peer asks
  /// for read it, at the type level and the stream level alike: each names the difference as known, explained by the
  /// recorded placements. Nothing is reported, no ledger row is opened, no stream is drilled down into, and nothing asks
  /// repair for it.
  /// </summary>
  [Test]
  public async Task TheNullGapShape_Placed_TheTableLevelManifestsNameTheStreamKnown_AndNothingIsReportedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [DURABLE]);
    var (copies, held) = await _heldUnderTheirPre2266IdsAsync(h);
    _ = await h.RunConsumerPositionFillAsync();
    await _assertPlacedAsync(h, copies, held);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = ANY(@ids)", ("ids", held)))
      .IsEqualTo((long)held.Length).Because("precondition: each child was placed with the origin's id recorded");

    await _assertTheTableLevelManifestsNameTheStreamKnownAsync(h, copies, held);
  }

  private static async Task _assertTheTableLevelManifestsNameTheStreamKnownAsync(TwoServiceHarness h, Guid[] copies, Guid[] held) {
    var stream = await _streamOfAsync(h.Consumer, held[1]);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, """
        SELECT count(*) FROM wh_stream_digests d
        WHERE d.origin_service_id = @o AND d.stream_id = @s
          AND (d.digest_lo, d.digest_hi) = (SELECT bit_xor(_wh_digest_lane(e.event_id, 0)), bit_xor(_wh_digest_lane(e.event_id, 1))
                                            FROM wh_event_store e WHERE e.event_id = ANY(@held))
        """, ("o", h.OriginId), ("s", stream), ("held", held)))
      .IsEqualTo(1L).Because("precondition: the stored digest still folds each child under the legacy id it is held under");
    var before = h.Tally();
    var asks = h.ManifestAskRequests().Count;

    await h.AuditAsync(TwoServiceAudit.TypesTable, DURABLE);
    await h.AuditAsync(TwoServiceAudit.Streams, DURABLE);

    var after = h.Tally();
    await Assert.That(after.Reports).IsEqualTo(before.Reports)
      .Because("a stored digest that differs only by the placed children is a known difference, not a divergence");
    await Assert.That(after.RepairRequests).IsEqualTo(before.RepairRequests).Because("nothing asks repair for it");
    await Assert.That(h.ManifestAskRequests().Count).IsEqualTo(asks)
      .Because("the type-level answer names it known, so no stream is drilled down into");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = @o AND stream_id = ANY(@s)",
        ("o", h.OriginId), ("s", new[] { stream, Guid.Empty })))
      .IsEqualTo(0L).Because("and no ledger row is kept open for the stream or its type");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, "SELECT count(*) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", copies)))
      .IsEqualTo((long)copies.Length).Because("precondition: the origin still holds every copy it answered with");
  }

  private static async Task<Guid> _streamOfAsync(TwoServiceStore store, Guid eventId) {
    await using var conn = new Npgsql.NpgsqlConnection(store.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_event_store WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _typeWindowAsync(TwoServiceStore store, Guid? lane, long until) {
    await using var conn = new Npgsql.NpgsqlConnection(store.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT string_agg(tenant || ':' || digest_lo || ':' || digest_hi || ':' || event_count, ',' ORDER BY tenant)
      FROM compute_type_digests_epoch_window(@l, ARRAY[@t], 0, @u, NOW(), 0)
      """;
    cmd.Parameters.Add(new Npgsql.NpgsqlParameter("l", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)lane ?? DBNull.Value });
    cmd.Parameters.AddWithValue("t", DURABLE);
    cmd.Parameters.AddWithValue("u", until);
    return await cmd.ExecuteScalarAsync() is string folded ? folded : string.Empty;
  }

  // The composite was [A, null, B, C]: the origin's copies at its ordinals 0, 1, 2, the receiver's children at 0, 2, 3, each
  // answered unknown three times, the last more than a day ago.
  private static async Task<(Guid[] Copies, Guid[] Held)> _heldUnderTheirPre2266IdsAsync(TwoServiceHarness h) {
    var command = (Guid)TrackedGuid.New();
    var composite = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var copies = await h.EmitAsync([.. Enumerable.Range(0, 3)
      .Select(k => new TwoServiceEmit(stream, DURABLE, 0, null, PAYLOAD, CompositeChildIdentity.ForChild(composite, k, DURABLE)))]);
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('ca', @command::text)))
      WHERE event_id = ANY(@ids)
      """, ("ids", copies), ("command", command));
    await TwoServiceHarness.ExecuteAsync(h.Origin, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    Guid[] held = [_legacy(composite, 0, OLDER_BUILD), _legacy(composite, 2, OLDER_BUILD), _legacy(composite, 3, OLDER_BUILD)];
    for (var k = 0; k < 3; k++) {
      await Assert.That((await h.DeliverUnderAsync(copies[k], held[k], withSequence: false)).Single()).IsEqualTo(held[k]);
    }
    await h.CheckpointAsync();
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      SELECT id, @origin, NOW() - INTERVAL '2 days', 3 FROM unnest(@ids) AS id
      """, ("ids", held), ("origin", h.OriginId));
    return (copies, held);
  }

  private static async Task _assertPlacedAsync(TwoServiceHarness h, Guid[] copies, Guid[] held) {
    for (var k = 0; k < copies.Length; k++) {
      await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT COALESCE(origin_commit_sequence, -1) FROM wh_event_store WHERE event_id = @id", ("id", held[k])))
        .IsEqualTo(await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", copies[k])))
        .Because($"the receiver's child {k} is placed at the origin's copy {k}, not at the copy sharing its ordinal");
    }
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_origin_position_unknown WHERE event_id = ANY(@ids)", ("ids", held))).IsEqualTo(0L)
      .Because("a positioned event is no longer one its origin cannot place");
  }

  // The pre-#2266 layout: the composite's first 80 bits, the ordinal, and SHA-256 over the name exactly as the receiver wrote it.
  private static Guid _legacy(Guid composite, int ordinal, string name) {
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"whizbang.composite-child.v2\n{composite:N}\n{ordinal}\n{name}"));
    var id = new byte[16];
    composite.TryWriteBytes(id, bigEndian: true, out _);
    id[6] = (byte)(0x70 | (id[6] & 0x0F));
    id[8] = (byte)(0x80 | (id[8] & 0x3F));
    id[10] = (byte)(ordinal >> 4);
    id[11] = (byte)(((ordinal & 0x0F) << 4) | (hash[0] & 0x0F));
    Array.Copy(hash, 1, id, 12, 4);
    return new Guid(id, bigEndian: true);
  }
}
