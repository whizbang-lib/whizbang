// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2977: a whole-type answer whose last bundle says it left something behind settles the type lanes it carried and never
/// marks one, whatever order its bundles commit in. The unmarked lane is the difference from the positive control beside
/// it: the same answer without the statement marks.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1680_AnAnswerThatLeftSomethingOutGivesUpOnNoType.sql</code-under-test>
/// <docs>resilience/stream-integrity#an-answer-that-left-something-out</docs>
public partial class IntegrityTypeLaneAnswerSqlTests {
  [Test]
  [Arguments("0,1", true)]
  [Arguments("1,0", true)]
  [Arguments("0,1", false)]
  [Arguments("1,0", false)]
  public async Task RecordBundleAnswer_AnAnswerThatLeftSomethingOut_SettlesTheTypeLane_AndNeverMarksItAsync(string order, bool leftSomething) {
    var (coordinator, conn, origin, lane) = await _arrangeAsync();
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], 101, 401, _t0, _timeout);
    var events = new[] { await _storeEventAsync(conn, origin, 150), await _storeEventAsync(conn, origin, 250) };
    var answerId = TrackedGuid.New().Value;

    foreach (var i in _order(order)) {
      _ = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [events[i]], [150 + (i * 100)],
        new RedeliveryAnswerWindow(100, 400) {
          Continues = i == 0,
          Part = new RedeliveryAnswerPart(answerId, i, i == 1 ? 2 : null, WholeType: true),
          MoreRemains = i == 1 && leftSomething,
        }, _t0.AddMinutes(5));
    }

    await Assert.That(await _laneMarkedAsync(conn)).IsEqualTo(!leftSomething)
      .Because("what the type lacks may be in the part the answer left; only an answer that left nothing shows repair cannot change it");
    await Assert.That(await _laneAwaitingAsync(conn)).IsFalse().Because("the answer is in either way, so the lane stops waiting for it");
    await Assert.That(await _progressRowsAsync(conn)).IsEqualTo(0L).Because("a complete answer keeps no state");
    await conn.DisposeAsync();
  }

  [Test]
  public async Task RecordBundleAnswer_AnAnswerToNamedStreamsThatLeftSomethingOut_KeepsNoStateAsync() {
    var (coordinator, conn, origin, _) = await _arrangeAsync();
    var held = await _storeEventAsync(conn, origin, 150);

    _ = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [held], [150], new RedeliveryAnswerWindow(100, 400) {
      Part = new RedeliveryAnswerPart(TrackedGuid.New().Value, 0, 1, WholeType: false),
      MoreRemains = true,
    }, _t0.AddMinutes(5));

    await Assert.That(await _progressRowsAsync(conn)).IsEqualTo(0L)
      .Because("an answer to named streams marks no type lane, so there is nothing to remember about it");
    await conn.DisposeAsync();
  }
}
