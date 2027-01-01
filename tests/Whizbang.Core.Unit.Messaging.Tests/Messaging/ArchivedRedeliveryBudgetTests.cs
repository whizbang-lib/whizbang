// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2970: what one redelivery answer may read of the archive's objects. An object is admitted while objects and bytes are
/// left, the first one whatever its size, and once one is turned away every later one is too, so an answer stops at one
/// point of its order.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ArchivedRedelivery.cs</code-under-test>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
[Category("Messaging")]
public class ArchivedRedeliveryBudgetTests {
  [Test]
  public async Task TryTake_AdmitsObjectsWhileObjectsAndBytesAreLeft_AndCountsThemAsync() {
    var budget = new ArchivedRedeliveryBudget(maxObjects: 3, maxBytes: 100);

    await Assert.That(budget.TryTake(40)).IsTrue();
    await Assert.That(budget.TryTake(60)).IsTrue();

    await Assert.That(budget.ObjectsRead).IsEqualTo(2);
    await Assert.That(budget.BytesRead).IsEqualTo(100L);
    await Assert.That(budget.ObjectsLeft).IsEqualTo(1);
    await Assert.That(budget.Exhausted).IsFalse();
  }

  [Test]
  public async Task TryTake_TheFirstObject_IsAdmittedWhateverItsSize_SoAnAnswerAlwaysMakesProgressAsync() {
    var budget = new ArchivedRedeliveryBudget(maxObjects: 3, maxBytes: 10);

    await Assert.That(budget.TryTake(1_000)).IsTrue();
    await Assert.That(budget.TryTake(1)).IsFalse().Because("past the first object the bytes are spent");
    await Assert.That(budget.Exhausted).IsTrue();
  }

  [Test]
  public async Task TryTake_PastTheObjectBound_IsRefused_AndEveryLaterObjectTooAsync() {
    var budget = new ArchivedRedeliveryBudget(maxObjects: 1, maxBytes: long.MaxValue);

    await Assert.That(budget.TryTake(1)).IsTrue();
    await Assert.That(budget.TryTake(1)).IsFalse();
    await Assert.That(budget.Exhausted).IsTrue();
  }

  [Test]
  public async Task TryTake_OnceAnObjectIsTurnedAway_ASmallerOneIsTurnedAwayTooAsync() {
    var budget = new ArchivedRedeliveryBudget(maxObjects: 10, maxBytes: 50);

    await Assert.That(budget.TryTake(40)).IsTrue();
    await Assert.That(budget.TryTake(20)).IsFalse();
    await Assert.That(budget.TryTake(5)).IsFalse().Because("the answer stops at one point of its order, never skipping ahead");
  }

  [Test]
  public async Task ABudgetOfNoObjects_ReadsNone_AndANegativeBoundReadsNoneAsync() {
    var none = new ArchivedRedeliveryBudget(maxObjects: 0, maxBytes: 100);
    var negative = new ArchivedRedeliveryBudget(maxObjects: -5, maxBytes: 100);

    await Assert.That(none.TryTake(1)).IsFalse();
    await Assert.That(negative.ObjectsLeft).IsEqualTo(0);
    await Assert.That(negative.TryTake(1)).IsFalse();
  }

  [Test]
  public async Task Position_NamesItsObject_OnlyWhenAnObjectHoldsItAsync() {
    var stream = Guid.CreateVersion7();

    await Assert.That(new ArchivedRedeliveryPosition(Guid.CreateVersion7(), stream, 5, ObjectFirstVersion: 3).ObjectKey)
      .IsEqualTo((stream, 3L));
    await Assert.That(new ArchivedRedeliveryPosition(Guid.CreateVersion7(), stream, 5, Version: 2).ObjectKey).IsNull();
    await Assert.That(ArchivedRedeliverySelection.None.Positions).IsEmpty();
    await Assert.That(ArchivedRedeliverySelection.None.StreamsAwaitingPositions).IsEmpty();
  }

  [Test]
  public async Task PumpOptions_ReadThroughTheArchive_ByDefault_WithinThirtyTwoObjectsAnd64MiBAsync() {
    var options = new RedeliveryPumpOptions();

    await Assert.That(options.MaxArchiveObjectsPerAnswer).IsEqualTo(32);
    await Assert.That(options.MaxArchiveBytesPerAnswer).IsEqualTo(64L * 1024 * 1024);
  }

  /// <summary>
  /// #3073 (owner's decision): a backfill window answer reads several ordinary budgets, eight by default, bounded by its own
  /// total of stored bytes, 256 MiB by default; a bound set below one is read as one.
  /// </summary>
  [Test]
  public async Task PumpOptions_ABackfillWindowAnswer_ReadsEightBudgets_Within256MiB_ByDefaultAsync() {
    var options = new RedeliveryPumpOptions();

    await Assert.That(options.ArchiveBudgetsPerBackfillAnswer).IsEqualTo(8);
    await Assert.That(options.MaxArchiveBytesPerBackfillAnswer).IsEqualTo(256L * 1024 * 1024);
    var budget = options.BackfillAnswerBudget();
    await Assert.That(budget.ObjectsLeft).IsEqualTo(256).Because("eight budgets of thirty-two objects");

    var floor = new RedeliveryPumpOptions { MaxArchiveObjectsPerAnswer = 4, ArchiveBudgetsPerBackfillAnswer = 0 }.BackfillAnswerBudget();
    await Assert.That(floor.ObjectsLeft).IsEqualTo(4).Because("a window answer reads at least one ordinary budget");
    var huge = new RedeliveryPumpOptions { MaxArchiveObjectsPerAnswer = int.MaxValue, ArchiveBudgetsPerBackfillAnswer = 8 }.BackfillAnswerBudget();
    await Assert.That(huge.ObjectsLeft).IsEqualTo(int.MaxValue).Because("the product saturates instead of overflowing");
    await Assert.That(new RedeliveryPumpOptions().OrdinaryAnswerBudget().ObjectsLeft).IsEqualTo(32);
  }
}
