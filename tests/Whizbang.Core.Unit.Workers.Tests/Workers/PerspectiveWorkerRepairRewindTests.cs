// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3256: the one rule that tells a repair rewind (nothing live waits on it, so it runs under the instance's budget) from a
/// rewind live work waits on (it runs at once). A repair is flagged by a writer and holds no event past the cursor.
/// </summary>
public class PerspectiveWorkerRepairRewindTests {
  [Test]
  public async Task AFlaggedPair_WhoseEventsAllSitAtOrBelowTheCursor_IsARepairAsync() {
    await Assert.That(PerspectiveWorker.IsRepairRewind(true, 100, [50, 100])).IsTrue();
  }

  [Test]
  public async Task AFlaggedPair_WithAnEventPastTheCursor_IsLiveWorkAsync() {
    await Assert.That(PerspectiveWorker.IsRepairRewind(true, 100, [50, 101])).IsFalse()
      .Because("a live event waits on the rewind, so the rewind takes its priority");
  }

  [Test]
  public async Task AnInversionALiveEventFound_IsNeverARepairAsync() {
    await Assert.That(PerspectiveWorker.IsRepairRewind(false, 100, [50])).IsFalse();
  }

  [Test]
  public async Task APairWhosePositionCannotBeTold_IsLiveWorkAsync() {
    await Assert.That(PerspectiveWorker.IsRepairRewind(true, null, [50])).IsFalse().Because("a cursor with no commit sequence");
    await Assert.That(PerspectiveWorker.IsRepairRewind(true, 100, [50, null])).IsFalse().Because("an event not stamped yet");
  }

  [Test]
  public async Task TheDefaultBudget_RunsOneRepairRewindAtATimeAsync() {
    await Assert.That(new PerspectiveRewindOptions().MaxConcurrentRepairRewinds).IsEqualTo(1)
      .Because("one repair at a time leaves every other consumer loop to live work, with no configuration");
  }
}
