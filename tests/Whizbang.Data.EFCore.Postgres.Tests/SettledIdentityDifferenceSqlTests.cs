// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3010 (migration 1304): an equal-count, different-fold stream bucket an earlier audit reported with exactly the same
/// digests is recorded as a difference no repair changes; one reported with other digests, a deficit, one never reported,
/// or one recorded already is not.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1304_AnIdentityDifferenceSeenTwiceIsRecordedOnce.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
[Category("Integration")]
[Category("Shard2")]
public class SettledIdentityDifferenceSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.IdentityProbe, Contracts";

  private static IWorkCoordinator _coordinator(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private static StreamDigest _digest(Guid stream, long lo, long hi) =>
    new() { StreamId = stream, TenantScope = null, EventType = TYPE, DigestLo = lo, DigestHi = hi, EventCount = 2 };

  private async Task _reportedAsync(Guid origin, Guid stream, long originLo, long localLo, bool deficit, string reportedAt) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, is_deficit, deficit_events, given_up_rearms)
      VALUES (@o, '', @t, @s, @olo, 2, @llo, 4, @at::timestamptz, 0, NOW(), NOW(), @d, 0, 0)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("olo", originLo);
    cmd.Parameters.AddWithValue("llo", localLo);
    cmd.Parameters.AddWithValue("at", reportedAt);
    cmd.Parameters.AddWithValue("d", deficit);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private async Task<string> _rowAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT concat_ws('|', lost_reason, unhealable_at IS NOT NULL, window_from, window_until) FROM wh_integrity_ledger WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  [Test]
  public async Task Record_MarksOnlyARowReportedBeforeWithTheSameDigests_AsALossNoRepairChangesAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    var origin = TrackedGuid.New().Value;
    // A fixed instant after the earlier audits' reports (2000-01-01): the record compares only with those.
    var (same, moved, deficit, fresh, now) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value,
      TrackedGuid.New().Value, new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    await _reportedAsync(origin, same, 1, 3, deficit: false, "2000-01-01");
    await _reportedAsync(origin, moved, 1, 3, deficit: false, "2000-01-01");
    await _reportedAsync(origin, deficit, 1, 3, deficit: true, "2000-01-01");
    StreamDigest[] theirs = [_digest(same, 1, 2), _digest(moved, 1, 2), _digest(deficit, 1, 2), _digest(fresh, 1, 2)];
    StreamDigest?[] mine = [_digest(same, 3, 4), _digest(moved, 5, 4), _digest(deficit, 3, 4), _digest(fresh, 3, 4)];

    var first = await coordinator.IntegrityRecordSettledIdentityDifferencesAsync(origin, theirs, mine, 20, 30, now);
    var again = await coordinator.IntegrityRecordSettledIdentityDifferencesAsync(origin, theirs, mine, 20, 30, now.AddDays(1));

    await Assert.That(first.Select(d => (d.Key.StreamId, d.RecordedNow))).IsEquivalentTo([(same, true)])
      .Because("only the row an earlier audit reported with these same digests, and no deficit, is settled");
    await Assert.That(again.Select(d => (d.Key.StreamId, d.RecordedNow))).IsEquivalentTo([(same, false)])
      .Because("recorded once; seen the same way again it is named as recorded before, so it is left out of the report again");
    await Assert.That(await _rowAsync(same)).IsEqualTo("identity|t|20|30");
    await Assert.That(await _rowAsync(moved)).IsEqualTo("f").Because("its digests moved: the engine may still be resolving it");
    var movedSince = await coordinator.IntegrityRecordSettledIdentityDifferencesAsync(origin, [_digest(same, 1, 2)], [_digest(same, 7, 4)], 20, 30,
      now.AddDays(2));
    await Assert.That(movedSince).IsEmpty().Because("a recorded stream whose local digest moved since is not one recorded before");
    await Assert.That(await coordinator.IntegrityRecordSettledIdentityDifferencesAsync(origin, [], [], 20, 30, now)).IsEmpty();
  }
}
