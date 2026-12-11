// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2943 on the REAL shape a read of live rows found (three streams of one origin), across two services
/// (<see cref="TwoServiceHarness"/>): the origin holds a stream's events split across two of its lanes, 15 as its own and
/// 25 under the CONSUMER's lane (events the consumer wrote, which an earlier release's repair shipped back to the consumer
/// under the answering origin's id), and the stream is archived WHOLE at the origin. The consumer holds all 40 under the
/// origin. The origin's answers fold its own lane (15), so the consumer reads 25 too many, a surplus nothing repairs; and
/// the written-here proof that returns such events to the consumer's own lane read only the origin's live store, where an
/// archived stream holds nothing. The events' first hop names no service, as on the live rows, and the archive is an
/// object store, which records the position of the origin's own events and nothing of the events it had received.
/// </summary>
/// <remarks>
/// Passes only when the consumer's re-check returns exactly the 25 events to its own lane and the surplus row heals. The
/// control is a real surplus: the consumer holds five events under the origin that the origin never held under either
/// lane (it holds five OTHER events under the consumer's lane), so nothing may be re-attributed and the row stays.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1036_AnArchivedStreamsLaneSplitIsReturnedByItsBucket.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1275_AnEventAnotherServiceWroteStaysInItsLane.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceLaneSplitRealShapeTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.ChatMessagePosted, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int OWN = 15;
  private const int CONSUMERS = 25;

  [Test]
  public async Task AStreamArchivedWholeAtTheOrigin_SplitAcrossItsLanes_ReturnsTheConsumersEventsAndHealsAsync() {
    await using var h = await _harnessAsync();
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, OWN + CONSUMERS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    Guid[] written = [.. ids.Skip(OWN)];
    foreach (var id in written) {
      await h.RecordAsReceivedOnTheOriginAsync(id, h.ConsumerId);
    }
    await h.DeliverAsync(ids);
    await _archiveWholeAsync(h, stream);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT event_count FROM wh_stream_digests WHERE stream_id = @s AND origin_service_id = @c", ("s", stream), ("c", h.ConsumerId)))
      .IsEqualTo((long)CONSUMERS).Because("precondition: the origin holds 25 of the stream under the consumer's lane, archived");
    await _surplusRowAsync(h, stream, -CONSUMERS);

    await h.RunConsumerRecheckAsync();
    await h.RunConsumerRecheckAsync();

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _heldAsOwnAsync(h, written)).IsEqualTo((long)CONSUMERS)
      .Because($"the origin holds exactly these events under the consumer's lane, so they are the consumer's own; ledger: {ledger}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s AND origin_service_id = @o", ("s", stream), ("o", h.OriginId)))
      .IsEqualTo((long)OWN).Because("the origin's own 15 stay under the origin");
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(0L).Because($"both sides now hold the same 15 under the origin; ledger: {ledger}");
  }

  /// <summary>
  /// The second real shape (nine streams of another origin): the stream is live at the origin, its prefix cut into an
  /// object; the events the origin holds under the consumer's lane sit in that prefix, and the consumer holds them under
  /// the origin WITHOUT the origin's position (they came back under the answering origin, which had none for them).
  /// </summary>
  [Test]
  public async Task AStreamWhosePrefixTheOriginCut_WithItsSplitEventsHeldWithoutAPosition_ReturnsThemAndHealsAsync() {
    await using var h = await _harnessAsync();
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, 12).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    Guid[] written = [ids[0], ids[1]];
    foreach (var id in written) {
      await h.RecordAsReceivedOnTheOriginAsync(id, h.ConsumerId);
    }
    await h.DeliverAsync(written, withSequence: false);
    await h.DeliverAsync([.. ids.Skip(2)]);
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      """);
    await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT * FROM wh_archive_stream(@s, 8, 'test://archive')", ("s", stream));
    await _movedToAnObjectStoreAsync(h, stream);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo(4L).Because("precondition: the origin cut the prefix through version 8");
    await _surplusRowAsync(h, stream, -2);

    await h.RunConsumerRecheckAsync();
    await h.RunConsumerRecheckAsync();

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _heldAsOwnAsync(h, written)).IsEqualTo(2L)
      .Because($"the origin holds exactly these two under the consumer's lane; ledger: {ledger}");
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(0L).Because($"both sides now hold the same ten under the origin; ledger: {ledger}");
  }

  [Test]
  public async Task ARealSurplus_EventsTheOriginNeverHeldUnderEitherLane_IsNotReattributedAsync() {
    await using var h = await _harnessAsync();
    var stream = (Guid)TrackedGuid.New();
    var own = await h.EmitAsync([.. Enumerable.Range(0, 10).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    // The origin holds five events under the consumer's lane, which the consumer does not hold.
    var others = await h.EmitAsync([.. Enumerable.Range(0, 5).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    foreach (var id in others) {
      await h.RecordAsReceivedOnTheOriginAsync(id, h.ConsumerId);
    }
    await h.DeliverAsync(own);
    // The consumer holds five OTHER events under the origin, its own by their first hop, which the origin never held.
    var extra = await h.EmitOnConsumerAsync([.. Enumerable.Range(0, 5).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_event_store SET origin_service_id = @o, origin_commit_sequence = NULL WHERE event_id = ANY(@ids);
      DELETE FROM wh_stream_digests WHERE stream_id = @s;
      SELECT _wh_fold_stream_digests(
        array_agg(COALESCE(e.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
        array_agg(COALESCE(e.scope ->> 't', '')), array_agg(e.event_type), array_agg(e.stream_id), array_agg(e.event_id), 'fold', NOW())
      FROM wh_event_store e WHERE e.stream_id = @s;
      """, ("o", h.OriginId), ("ids", extra), ("s", stream));
    await _archiveWholeAsync(h, stream);
    await _surplusRowAsync(h, stream, -5);

    await h.RunConsumerRecheckAsync();
    await h.RunConsumerRecheckAsync();

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _heldAsOwnAsync(h, extra)).IsEqualTo(0L)
      .Because($"the origin never held these under either lane: the consumer's own claim to them proves nothing to the origin; ledger: {ledger}");
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(1L).Because($"the real surplus stays recorded; ledger: {ledger}");
  }

  /// <summary>
  /// #3047: the split the other way round. The consumer holds copies of the origin's events under ids the origin never wrote
  /// as its own, each copy's first hop naming the origin, and an earlier release of the consumer shipped them back, so the
  /// origin holds them under the consumer's lane, their first hop naming the consumer that sent them. Both proofs (the
  /// origin naming them as received from here, and its bucket under this lane) said they were the consumer's own; their
  /// first hop says the origin wrote them, so they stay under the origin.
  /// </summary>
  [Test]
  public async Task CopiesOfTheOriginsEvents_ItHoldsUnderTheConsumersLane_StayUnderTheOriginAsync() {
    await using var h = await _harnessAsync();
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, 4).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync(ids);
    Guid[] copies = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    for (var k = 0; k < copies.Length; k++) {
      _ = await h.DeliverUnderAsync(ids[k], copies[k]);
      _ = await h.EmitAsync(new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD, copies[k]));
      await h.RecordAsReceivedOnTheOriginAsync(copies[k], h.ConsumerId);
    }
    await _firstHopAsync(h.Consumer, copies, TwoServiceHarness.ORIGIN_NAME);
    await _firstHopAsync(h.Origin, copies, TwoServiceHarness.CONSUMER_NAME);
    await h.CheckpointAsync();
    await _surplusRowAsync(h, stream, -copies.Length);

    await h.RunConsumerRecheckAsync();
    await h.RunConsumerRecheckAsync();

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _heldAsOwnAsync(h, copies)).IsEqualTo(0L)
      .Because("their first hop names the origin, which wrote them; the origin holding copies under this lane proves only "
               + $"that an earlier release shipped them back; ledger: {ledger}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_service_id = @o", ("ids", copies), ("o", h.OriginId)))
      .IsEqualTo((long)copies.Length).Because("the copies stay under the origin, beside the events they copy");
  }

  // ===== the real shape =====

  private Task<TwoServiceHarness> _harnessAsync() =>
    TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true);

  /// <summary>The origin archives the stream whole; the carried detail then rolls off, as on the live rows.</summary>
  private static async Task _archiveWholeAsync(TwoServiceHarness h, Guid stream) {
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      """);
    // A NULL version archives the stream whole (the lifecycle records it Archived).
    await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT * FROM wh_archive_stream(@s, NULL, 'test://archive')", ("s", stream));
    await _movedToAnObjectStoreAsync(h, stream);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo(0L).Because("precondition: the origin archived the stream whole");
  }

  /// <summary>
  /// The archive's events move into an object, as on the live rows: the database archive no longer holds them, the
  /// position index records the origin's own events (those written there, with a position) and nothing records the lane
  /// of the events it had received. The carried detail then rolls off.
  /// </summary>
  private static async Task _movedToAnObjectStoreAsync(TwoServiceHarness h, Guid stream) {
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation)
      SELECT @s, MIN(version), MAX(version), COUNT(*), 'test://object', 1, 'sha', 0 FROM wh_event_archive WHERE stream_id = @s;
      INSERT INTO wh_archived_event_positions (event_id, stream_id, first_version, commit_sequence, tenant_scope, event_type)
      SELECT a.event_id, a.stream_id, (SELECT MIN(version) FROM wh_event_archive WHERE stream_id = @s), a.commit_sequence,
             a.scope ->> 't', a.event_type
      FROM wh_event_archive a WHERE a.stream_id = @s AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL;
      DELETE FROM wh_event_archive WHERE stream_id = @s;
      SELECT wh_roll_off_carried_detail(INTERVAL '0 seconds', 1000);
      """, ("s", stream));
  }

  /// <summary>The whole-history surplus row an earlier audit recorded, as the live rows hold it.</summary>
  private static async Task _surplusRowAsync(TwoServiceHarness h, Guid stream, long deficit) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit, deficit_events)
      SELECT d.origin_service_id, d.scope_tenant, d.event_type, d.stream_id, 11, 12, d.digest_lo, d.digest_hi,
        NOW() - INTERVAL '1 hour', 0, NOW(), NOW() - INTERVAL '10 days', NULL, NULL, false, @deficit
      FROM wh_stream_digests d WHERE d.stream_id = @s AND d.origin_service_id = @o
      """, ("s", stream), ("o", h.OriginId), ("deficit", deficit));
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(1L).Because("precondition: the surplus row is open");
  }

  /// <summary>Each event's stored first hop names <paramref name="service"/>.</summary>
  private static Task _firstHopAsync(TwoServiceStore store, Guid[] ids, string service) =>
    TwoServiceHarness.ExecuteAsync(store, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', @s::text))))
      WHERE event_id = ANY(@ids)
      """, ("ids", ids), ("s", service));

  private static Task<long> _heldAsOwnAsync(TwoServiceHarness h, Guid[] ids) =>
    TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_service_id IS NULL",
      ("ids", ids));

  private static Task<long> _rowsAsync(TwoServiceHarness h, Guid stream) =>
    TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream));
}
