// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2861: rows an earlier release marked unhealable on the evidence of one window are asked again after the upgrade,
/// with no repair of their data. Which answer marked a row is not recorded, and a windowed row's window may have been
/// replaced by a later comparison's, so every per-stream windowed row marked unhealable takes a fresh ladder, once per
/// database, and a named missing event recorded for one comparison is cleared from every windowed row. A row that is
/// still unhealable is marked again by an answer that covers its whole window.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/935_AWindowedMarkFromOneWindowIsAskedAgain.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
public partial class IntegrityLedgerWindowUnionSqlTests {
  [Test]
  public async Task Correction_ReArmsWindowedRowsMarkedUnhealable_AndClearsWindowedNamedEvents_OnceAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    IntegrityRepairLedger.DivergenceKey Key(Guid stream) => new(origin, null, type, stream);
    var (windowedMarked, windowedOpen, wholeMarked, laneMarked, later) =
      (Key(TrackedGuid.New().Value), Key(TrackedGuid.New().Value), Key(TrackedGuid.New().Value), Key(Guid.Empty), Key(TrackedGuid.New().Value));
    foreach (var key in new[] { windowedMarked, windowedOpen, wholeMarked, laneMarked, later }) {
      await _reportAsync(coordinator, key);
    }
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [windowedMarked, windowedOpen, laneMarked, later], 501, 601);
    await _execAsync(conn, null, """
      UPDATE wh_integrity_ledger
      SET missing_event_id = gen_random_uuid(), repair_attempts = 3, last_repair_at = $1, answered_at = $1,
          unhealable_at = CASE WHEN stream_id = ANY($2) THEN $1 END
      WHERE origin_service_id = $3
      """, _t0, new[] { windowedMarked.StreamId, wholeMarked.StreamId, laneMarked.StreamId }, origin);
    // The test database ran 935 when it was made; this test runs the correction as a database that has not.
    await _execAsync(conn, null, "DELETE FROM wh_settings WHERE setting_key = 'integrity_rearm_windowed_marks_version'");

    var reArmed = await _scalarAsync<int>(conn, "SELECT wh_integrity_rearm_windowed_marks()");
    await _execAsync(conn, null, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE stream_id = $2", _t0, later.StreamId);
    var again = await _scalarAsync<int>(conn, "SELECT wh_integrity_rearm_windowed_marks()");

    await Assert.That(reArmed).IsEqualTo(1);
    await Assert.That(await _scalarAsync<bool>(conn, """
      SELECT unhealable_at IS NULL AND answered_at IS NULL AND last_repair_at IS NULL AND repair_attempts = 0
             AND missing_event_id IS NULL
      FROM wh_integrity_ledger WHERE stream_id = $1
      """, windowedMarked.StreamId)).IsTrue().Because("its mark may rest on an answer for one window of several");
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT missing_event_id IS NULL AND unhealable_at IS NULL AND repair_attempts = 3 FROM wh_integrity_ledger WHERE stream_id = $1",
      windowedOpen.StreamId)).IsTrue().Because("an open windowed row keeps its ladder and loses only one comparison's named event");
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND unhealable_at IS NOT NULL AND missing_event_id IS NOT NULL AND stream_id = ANY($2)",
      origin, new[] { wholeMarked.StreamId, laneMarked.StreamId })).IsEqualTo(2L)
      .Because("a row with no window and a type lane were not stamped per comparison, and are left as they are");
    await Assert.That(again).IsEqualTo(0).Because("the correction runs once per database");
  }
}
