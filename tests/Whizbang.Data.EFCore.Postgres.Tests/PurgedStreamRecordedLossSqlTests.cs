// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3052: an event the origin purged before the consumer received it is a recorded loss. The origin names the requested
/// streams it purged; the consumer marks its deficit rows of them as ones repair cannot change; and a window whose
/// type-level mismatch those recorded losses account for exactly is not drilled down again.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
[Category("Integration")]
[Category("Shard2")]
public class PurgedStreamRecordedLossSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.PurgedProbe, Contracts";
  private const string OTHER = "Contracts.OtherProbe, Contracts";

  private static IWorkCoordinator _coordinator(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>A ledger row of one stream with one window and its digests; unhealable when <paramref name="unhealable"/>.</summary>
  private static Task _rowAsync(NpgsqlConnection conn, Guid origin, string type, Guid stream, long from, long until,
      long originLo, long originHi, long localLo, long localHi, long deficit, bool unhealable, bool isDeficit = true) =>
    _executeAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit, deficit_events,
        given_up_rearms, unhealable_at,
        window_parts_from, window_parts_until, window_parts_deficit, window_parts_origin_lo, window_parts_origin_hi,
        window_parts_local_lo, window_parts_local_hi, window_parts_unhealable_at)
      VALUES (@o, '', @t, @s, @olo, @ohi, @llo, @lhi, NOW(), 1, NOW(), NOW(), @f, @u, @d, @n, 0,
        CASE WHEN @m THEN NOW() END,
        ARRAY[@f]::bigint[], ARRAY[@u]::bigint[], ARRAY[@n]::bigint[], ARRAY[@olo]::bigint[], ARRAY[@ohi]::bigint[],
        ARRAY[@llo]::bigint[], ARRAY[@lhi]::bigint[], ARRAY[NULL]::timestamptz[])
      """, ("o", origin), ("t", type), ("s", stream), ("olo", originLo), ("ohi", originHi), ("llo", localLo), ("lhi", localHi),
      ("f", from), ("u", until), ("d", isDeficit), ("n", deficit), ("m", unhealable));

  [Test]
  public async Task PurgedStreams_NamesOnlyTheStreamsAPurgeRecorded_ByMarkerOrKeptPositionAsync() {
    await using var conn = await _openAsync();
    var (marked, kept, live) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var perspectiveOnly = TrackedGuid.New().Value;
    await _executeAsync(conn, "INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at) VALUES (@s, '*', NOW())", ("s", marked));
    await _executeAsync(conn, "INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at) VALUES (@s, 'Orders', NOW())",
      ("s", perspectiveOnly));
    await _executeAsync(conn, """
      INSERT INTO wh_purged_event_positions (event_id, stream_id, commit_sequence, tenant_scope, event_type, purged_at)
      VALUES (@e, @s, 7, NULL, @t, NOW())
      """, ("e", TrackedGuid.New().Value), ("s", kept), ("t", TYPE));
    await using var ctx = CreateDbContext();

    var purged = await _coordinator(ctx).IntegrityPurgedStreamsAsync([marked, kept, live, perspectiveOnly]);

    await Assert.That(purged).IsEquivalentTo([marked, kept])
      .Because("a stream nothing purged is not named, nor one a single perspective's purge marked: its events are still held");
    await Assert.That(await _coordinator(ctx).IntegrityPurgedStreamsAsync([])).IsEmpty();
  }

  [Test]
  public async Task MarkPurgedStreams_MarksThatOriginsDeficitRowsOfThoseStreams_EachOnceAsync() {
    await using var conn = await _openAsync();
    var (origin, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var (purged, kept) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _rowAsync(conn, origin, TYPE, purged, 130, 140, 5, 6, 0, 0, 1, unhealable: false);
    await _rowAsync(conn, origin, OTHER, purged, 130, 140, 5, 6, 0, 0, 0, unhealable: false, isDeficit: false);
    await _rowAsync(conn, origin, TYPE, kept, 130, 140, 5, 6, 0, 0, 1, unhealable: false);
    await _rowAsync(conn, other, TYPE, purged, 130, 140, 5, 6, 0, 0, 1, unhealable: false);
    await using var ctx = CreateDbContext();
    var now = await DatabaseClock.NowAsync(conn);

    var marked = await _coordinator(ctx).IntegrityMarkPurgedStreamsUnhealableAsync(origin, [purged], now);
    var again = await _coordinator(ctx).IntegrityMarkPurgedStreamsUnhealableAsync(origin, [purged], now);

    await Assert.That(marked).IsEquivalentTo([new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, purged)])
      .Because("only that origin's deficit rows of the purged stream: a surplus row, another stream and another origin stay");
    await Assert.That(again).IsEmpty().Because("a row already marked is not marked, or reported, again");
    await Assert.That(await _coordinator(ctx).IntegrityMarkPurgedStreamsUnhealableAsync(origin, [], now)).IsEmpty();
  }

  [Test]
  public async Task RecordedLoss_AccountsForAWindowsMismatch_OnlyWhenItsUnhealableRowsExplainAllOfItAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (a, b, open) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    // Two streams recorded lost in [130, 140): differences (5^1, 6^2, 1) and (8^0, 9^0, 2).
    await _rowAsync(conn, origin, TYPE, a, 130, 140, 5, 6, 1, 2, 1, unhealable: true);
    await _rowAsync(conn, origin, TYPE, b, 130, 140, 8, 9, 0, 0, 2, unhealable: true);
    await using var ctx = CreateDbContext();
    var c = _coordinator(ctx);
    long lo = 5 ^ 1 ^ 8, hi = 6 ^ 2 ^ 9;

    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(origin, null, TYPE, 130, 140, lo, hi, 3)).IsTrue()
      .Because("the two recorded losses are the whole difference");
    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(origin, null, TYPE, 130, 140, lo ^ 1, hi, 3)).IsFalse()
      .Because("a difference in a lane the losses do not account for is something else");
    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(origin, null, TYPE, 130, 140, lo, hi, 4)).IsFalse()
      .Because("one more event missing beside the recorded losses");
    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(origin, null, TYPE, 120, 130, lo, hi, 3)).IsFalse()
      .Because("the losses lie in another window");
    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(origin, null, OTHER, 130, 140, lo, hi, 3)).IsFalse();
    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(TrackedGuid.New().Value, null, TYPE, 130, 140, lo, hi, 3)).IsFalse();

    await _rowAsync(conn, origin, TYPE, open, 130, 140, 3, 4, 0, 0, 1, unhealable: false);
    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(origin, null, TYPE, 130, 140, lo ^ 3, hi ^ 4, 4)).IsFalse()
      .Because("a row repair can still change is not a recorded loss: the window drills down for it");
    await Assert.That(await c.IntegrityWindowMismatchIsRecordedLossAsync(origin, null, TYPE, 130, 140, 0, 0, 0)).IsFalse()
      .Because("nothing to account for is not a recorded loss");
  }

  [Test]
  public async Task ClaimLedgerRecheck_ARowMarkedAsAFinalLoss_IsNeitherRecheckedNorReArmed_UntilTheMarkIsLiftedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (lost, givenUp) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _rowAsync(conn, origin, TYPE, lost, 130, 140, 5, 6, 0, 0, 1, unhealable: false);
    await _rowAsync(conn, origin, TYPE, givenUp, 130, 140, 5, 6, 0, 0, 1, unhealable: true);
    await using var ctx = CreateDbContext();
    var c = _coordinator(ctx);
    var now = await DatabaseClock.NowAsync(conn);
    _ = await c.IntegrityMarkPurgedStreamsUnhealableAsync(origin, [lost], now.AddDays(-30));
    // Both rows were last touched, reported and re-checked long ago: any lane would take them, and a re-arm is due.
    await _executeAsync(conn, """
      UPDATE wh_integrity_ledger SET last_reported_at = @old, rechecked_at = @old, unhealable_at = @old, first_seen_at = @old
      WHERE origin_service_id = @o
      """, ("old", now.AddDays(-30)), ("o", origin));
    var rearm = new IntegrityGivenUpRearm(8, TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(1440));

    var claimed = await c.IntegrityClaimLedgerRecheckAsync([origin], now.AddHours(-2), now.AddMinutes(-10), now, 50, rearm);

    await Assert.That(claimed.Select(r => r.StreamId)).IsEquivalentTo([givenUp])
      .Because("a row given up on for another reason is re-checked and re-armed; a loss the origin declared final is not (#3015)");

    // A changed digest lifts the mark (249): the row is then judged as any other.
    await _executeAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = NULL WHERE stream_id = @s", ("s", lost));
    var after = await c.IntegrityClaimLedgerRecheckAsync([origin], now.AddHours(-2), now.AddMinutes(-10), now, 50, rearm);
    await Assert.That(after.Select(r => r.StreamId)).Contains(lost);
  }
}
