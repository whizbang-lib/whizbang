// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2861: a windowed row whose gap has already closed is healed instead of marked. The row records the origin's digest of
/// its window when one comparison compared all of it, and before an answer that brought nothing marks the row, this
/// service folds the bucket over that window again. A row whose window joins several comparisons has no such digest, and
/// the one event a single comparison found missing does not describe it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/935_AWindowedGapAlreadyClosedIsHealed.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-windowed-gap-already-closed-is-healed</docs>
public partial class IntegrityLedgerWindowUnionSqlTests {
  [Test]
  public async Task RecordBundleAnswer_AWindowedRowWhoseGapAlreadyClosed_IsHealedNotMarkedAsync() {
    // The comparison of [101, 201) found the event at 150 missing. It arrived since by ordinary delivery, so the answer
    // brings nothing new, and this service's fold of the window now equals the origin's.
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stored, stream) = await _storeEventAsync(conn, origin, 150);
    var (lo, hi) = await _digestOfAsync(conn, stored);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, lo, hi);
    await ((IWorkCoordinator)coordinator).IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, lo, hi)], 101, 201);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [stored], [150], new RedeliveryAnswerWindow(100, 200), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEquivalentTo([key]);
    await Assert.That(answer.MarkedUnchanged).IsEmpty();
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = $1", stream))
      .IsEqualTo(0L);
  }

  [Test]
  public async Task RecordBundleAnswer_AWindowedRowWhoseWindowFoldDiffers_IsStillMarkedAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stored, stream) = await _storeEventAsync(conn, origin, 150);
    var (lo, hi) = await _digestOfAsync(conn, TrackedGuid.New().Value);   // the origin holds an event this service does not
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, lo, hi);
    await ((IWorkCoordinator)coordinator).IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, lo, hi)], 101, 201);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [stored], [150], new RedeliveryAnswerWindow(100, 200), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEmpty();
    await Assert.That(answer.MarkedUnchanged).IsEquivalentTo([key])
      .Because("the answer covered the whole window, brought nothing, and the window still folds short");
  }

  [Test]
  public async Task RecordBundleAnswer_ARowWhoseWindowJoinsTwoComparisons_IsNotFoldedByEitherDigestAsync() {
    // Each comparison stated its own window's digest; the joined window has none, so no fold can prove it.
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stored, stream) = await _storeEventAsync(conn, origin, 150);
    var (lo, hi) = await _digestOfAsync(conn, stored);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, lo, hi);
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, lo, hi)], 101, 201);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, 5, 7)], 501, 601);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [stored], [150], new RedeliveryAnswerWindow(100, 600), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEmpty();
    await Assert.That(answer.MarkedUnchanged).IsEquivalentTo([key])
      .Because("the answer covered the whole joined window and brought nothing");
  }

  [Test]
  public async Task RecordBundleAnswer_TheNamedMissingEventOfOneComparison_DoesNotMarkARowWhoseWindowJoinsTwoAsync() {
    // An older release records the one event a comparison found missing after the stamp that joined the windows. The
    // answer to the ask for that event carries it, already stored; the other window's gap is untouched.
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stored, stream) = await _storeEventAsync(conn, origin, 550);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 101, 201);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 501, 601);
    await _execAsync(conn, null, "UPDATE wh_integrity_ledger SET missing_event_id = $1 WHERE stream_id = $2", stored, stream);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [stored], [550], new RedeliveryAnswerWindow(549, 550), _t0.AddMinutes(5));
    var batch = await _scalarAsync<long>(conn, """
      SELECT count(*) FROM wh_integrity_mark_unhealable_covered_batch(
        $1, ARRAY['']::text[], ARRAY[$2]::text[], ARRAY[$3]::uuid[], $4, 549, 550, ARRAY[$5]::uuid[])
      """, origin, type, stream, _t0.AddMinutes(6), stored);

    await Assert.That(answer!.MarkedUnchanged).IsEmpty();
    await Assert.That(batch).IsEqualTo(0L).Because("the reconcile's mark follows the same rule");
  }

  [Test]
  public async Task RecordBundleAnswer_TheNamedMissingEventOfARowWithOneComparisonsWindow_StillMarksItAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stored, stream) = await _storeEventAsync(conn, origin, 550);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key);
    await ((IWorkCoordinator)coordinator).IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, 5, 7)], 101, 601);
    await coordinator.IntegrityRecordMissingEventsAsync(origin, [key], [stored]);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [stored], [550], new RedeliveryAnswerWindow(549, 550), _t0.AddMinutes(5));

    await Assert.That(answer!.MarkedUnchanged).IsEquivalentTo([key])
      .Because("the event is all one comparison of the whole window found missing, and it was already here");
  }

  [Test]
  public async Task RecordMissingEvents_ARowWhoseWindowJoinsTwoComparisons_KeepsNoNamedEventAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var joined = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var single = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var whole = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    foreach (var key in new[] { joined, single, whole }) {
      await _reportAsync(coordinator, key);
    }
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(joined, 5, 7), _observation(single, 5, 7)], 101, 201);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(joined, 5, 7)], 501, 601);
    Guid[] named = [TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value];

    await coordinator.IntegrityRecordMissingEventsAsync(origin, [joined, single, whole], [named[0], named[1], named[2]]);

    await Assert.That(await _missingAsync(conn, joined.StreamId)).IsNull()
      .Because("one comparison's missing event is not what a joined window is missing");
    await Assert.That(await _missingAsync(conn, single.StreamId)).IsEqualTo(named[1]);
    await Assert.That(await _missingAsync(conn, whole.StreamId)).IsEqualTo(named[2]);
  }

  [Test]
  public async Task Stamp_AWindowThatJoinsTheRowsWindow_ClearsTheNamedEvent_AndAWindowThatContainsItKeepsItsDigestAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var widened = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var contained = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    foreach (var key in new[] { widened, contained }) {
      await _reportAsync(coordinator, key);
    }
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(widened, 5, 7), _observation(contained, 5, 7)], 101, 201);
    await coordinator.IntegrityRecordMissingEventsAsync(origin, [widened, contained], [TrackedGuid.New().Value, TrackedGuid.New().Value]);

    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(widened, 9, 9)], 150, 301);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(contained, 9, 9)], 1, 401);

    await Assert.That(await _windowDigestAsync(conn, widened.StreamId)).IsEqualTo((101L, 301L, (long?)null, (long?)null));
    await Assert.That(await _missingAsync(conn, widened.StreamId)).IsNull();
    await Assert.That(await _windowDigestAsync(conn, contained.StreamId)).IsEqualTo((1L, 401L, (long?)9, (long?)9))
      .Because("the stamped window is the whole window, so its digest is the window's");
  }

  [Test]
  public async Task WindowMatchesOrigin_IsTheComparisonsFoldOfTheWindow_AndZeroMatchesNothingAsync() {
    var (_, conn, origin, type) = await _arrangeAsync();
    var (stored, stream) = await _storeEventAsync(conn, origin, 150);
    var (lo, hi) = await _digestOfAsync(conn, stored);

    async Task<bool> MatchesAsync(long from, long until, long l, long h) =>
      await _scalarAsync<bool>(conn, "SELECT _wh_integrity_window_matches_origin($1, '', $2, $3, $4, $5, $6, $7)",
        origin, type, stream, from, until, l, h);

    await Assert.That(await MatchesAsync(101, 201, lo, hi)).IsTrue();
    await Assert.That(await MatchesAsync(151, 201, lo, hi)).IsFalse().Because("the event lies before the window");
    await Assert.That(await MatchesAsync(101, 201, lo ^ 1, hi)).IsFalse();
    await Assert.That(await MatchesAsync(151, 201, 0, 0)).IsFalse()
      .Because("an empty window folds to zero, and a zero origin digest records no event, so the equality proves nothing");
  }

  // ===== helpers =====

  private static IntegrityReportObservation _observation(IntegrityRepairLedger.DivergenceKey key, long lo, long hi) =>
    new(key, lo, hi, 0, 0, IsDeficit: true, DeficitEvents: 1);

  // The digest lanes one event contributes, as every fold computes them.
  private static async Task<(long Lo, long Hi)> _digestOfAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT _wh_digest_lane($1, 0), _wh_digest_lane($1, 1)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = eventId });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<Guid?> _missingAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT missing_event_id FROM wh_integrity_ledger WHERE stream_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    var value = await cmd.ExecuteScalarAsync();
    return value is Guid id ? id : null;
  }

  private static async Task<(long From, long Until, long? Lo, long? Hi)> _windowDigestAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT window_from, window_until, window_lo, window_hi FROM wh_integrity_ledger WHERE stream_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1),
      reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3));
  }
}
