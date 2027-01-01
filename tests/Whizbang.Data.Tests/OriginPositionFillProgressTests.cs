// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Tests;

/// <summary>
/// #3256: a fill whose count of received events without a position does not move is reported as no progress. A count that
/// sat still for days while the fill kept asking read, from the logs alone, as work under way.
/// </summary>
public class OriginPositionFillProgressTests {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
  private static readonly Guid _origin = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
  private static readonly Guid _other = Guid.Parse("00000000-0000-0000-0000-0000000000b2");

  [Test]
  public async Task ACountThatDoesNotMove_IsStalledAtTheThirdCycle_ReportedNewlyOnce_AndOnEveryCycleAfterAsync() {
    var progress = new OriginPositionFillProgress();

    var first = progress.Observe([(_origin, 17)], _t0);
    var second = progress.Observe([(_origin, 17)], _t0.AddMinutes(5));
    var third = progress.Observe([(_origin, 17)], _t0.AddMinutes(10));
    var fourth = progress.Observe([(_origin, 17)], _t0.AddMinutes(15));

    await Assert.That(first).IsEmpty();
    await Assert.That(second).IsEmpty();
    await Assert.That(third).IsEquivalentTo([new OriginPositionFillStall(_origin, 17, _t0, 3)]);
    await Assert.That(third[0].NewlyStalled).IsTrue();
    await Assert.That(fourth.Single().Cycles).IsEqualTo(4);
    await Assert.That(fourth.Single().NewlyStalled).IsFalse().Because("the warning is given once per stall; the counter counts every cycle");
  }

  [Test]
  public async Task ACountThatMoves_StartsOver_FromTheCycleThatReadItAsync() {
    var progress = new OriginPositionFillProgress();
    _ = progress.Observe([(_origin, 17)], _t0);
    _ = progress.Observe([(_origin, 17)], _t0.AddMinutes(5));

    var moved = progress.Observe([(_origin, 12)], _t0.AddMinutes(10));
    _ = progress.Observe([(_origin, 12)], _t0.AddMinutes(15));
    var stalled = progress.Observe([(_origin, 12)], _t0.AddMinutes(20));

    await Assert.That(moved).IsEmpty();
    await Assert.That(stalled).IsEquivalentTo([new OriginPositionFillStall(_origin, 12, _t0.AddMinutes(10), 3)]);
  }

  [Test]
  public async Task NothingLeftToFill_IsNeverAStall_AndAnOriginThatLeavesIsForgottenAsync() {
    var progress = new OriginPositionFillProgress();
    for (var cycle = 0; cycle < 4; cycle++) {
      await Assert.That(progress.Observe([(_origin, 0)], _t0.AddMinutes(cycle))).IsEmpty();
    }
    _ = progress.Observe([(_other, 5)], _t0);
    _ = progress.Observe([(_other, 5)], _t0.AddMinutes(1));
    _ = progress.Observe([], _t0.AddMinutes(2));

    var back = progress.Observe([(_other, 5)], _t0.AddMinutes(3));

    await Assert.That(back).IsEmpty().Because("an origin no cycle read counts again from its next reading");
  }

  [Test]
  public async Task TwoOrigins_AreJudgedApart_InIdOrder_AndARepeatedOriginIsReadOnceAsync() {
    var progress = new OriginPositionFillProgress();
    IReadOnlyList<OriginPositionFillStall> last = [];
    for (var cycle = 0; cycle < 3; cycle++) {
      last = progress.Observe([(_other, 9), (_origin, 4), (_origin, 4)], _t0);
    }

    await Assert.That(last.Select(s => s.OriginServiceId)).IsEquivalentTo([_origin, _other], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(last.All(s => s.Cycles == 3)).IsTrue();
  }

  [Test]
  public async Task NoCounts_AreRefusedAsync() {
    await Assert.That(() => new OriginPositionFillProgress().Observe(null!, _t0)).Throws<ArgumentNullException>();
  }
}
