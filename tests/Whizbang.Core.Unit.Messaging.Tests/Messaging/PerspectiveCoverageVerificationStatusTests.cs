// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3496: the coverage status never says a store is verified while a part of it has still to be read, and says how far the
/// full pass is.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/PerspectiveCoverageVerification.cs</code-under-test>
public class PerspectiveCoverageVerificationStatusTests {
  private static readonly DateTimeOffset _began = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task AStore_IsReadWhole_OnlyOnceAPassEnded_AndNoneIsAskedForAsync() {
    var verified = new CoverageVerificationStatus { JudgedThrough = 9, LastPassCompletedAt = _began };

    await Assert.That(verified.WholeStoreRead).IsTrue();
    await Assert.That((verified with { PassStartedAt = _began }).WholeStoreRead).IsTrue().Because("a pass that is only due repeats what is verified");
    await Assert.That((verified with { LastPassCompletedAt = null }).WholeStoreRead).IsFalse();
    await Assert.That((verified with { PassUrgent = true }).WholeStoreRead).IsFalse().Because("a change asked for the store to be read again");
    await Assert.That((verified with { RequestsPending = 1 }).WholeStoreRead).IsFalse();
  }

  [Test]
  public async Task ThePass_SaysHowFarItIs_AndNeverThatItIsDoneBeforeItEndsAsync() {
    var status = new CoverageVerificationStatus { PassStartedAt = _began, PassEvents = 30, EstimatedEvents = 120 };

    await Assert.That(status.PassPercent).IsEqualTo(25);
    await Assert.That((status with { PassEvents = 500 }).PassPercent).IsEqualTo(99).Because("the size is an estimate");
    await Assert.That((status with { EstimatedEvents = 0 }).PassPercent).IsNull();
    await Assert.That((status with { PassStartedAt = null }).PassPercent).IsNull();
  }

  [Test]
  public async Task APass_IsOverdue_ByTheTimePastItsPeriodAsync() {
    var status = new CoverageVerificationStatus { PassStartedAt = _began };
    var period = TimeSpan.FromHours(24);

    await Assert.That(status.PassOverdueBy(period, _began.AddHours(24))).IsEqualTo(TimeSpan.Zero);
    await Assert.That(status.PassOverdueBy(period, _began.AddHours(27))).IsEqualTo(TimeSpan.FromHours(3));
    await Assert.That((status with { PassStartedAt = null }).PassOverdueBy(period, _began.AddDays(9))).IsEqualTo(TimeSpan.Zero);
  }

  [Test]
  public async Task TheSentence_SaysWhatIsVerified_WhatIsOpen_AndHowFarThePassIsAsync() {
    var verified = new CoverageVerificationStatus { JudgedThrough = 9, LastPassCompletedAt = _began, GapPairs = 3, GapStreams = 2, WaitingPairs = 1 };
    var first = new CoverageVerificationStatus { JudgedThrough = 9, PassStartedAt = _began, PassUrgent = true, PassEvents = 30, EstimatedEvents = 120 };

    await Assert.That(verified.ToString()).IsEqualTo("perspective coverage is verified through commit sequence 9, the whole store last read by "
      + "2027-01-01 12:00:00Z; 3 open gap(s) on 2 stream(s), 1 pair(s) waiting; no full pass under way");
    await Assert.That(first.ToString()).StartsWith("perspective coverage is NOT verified yet: new events are judged through commit sequence 9, ")
      .And.EndsWith("a full pass began 2027-01-01 12:00:00Z and has read 30 event(s), about 25% of the store");
    await Assert.That((first with { EstimatedEvents = 0 }).ToString()).EndsWith("has read 30 event(s)");
    await Assert.That(new CoverageVerificationStatus().ToString()).Contains("NOT verified yet: the first audit waits to start");
  }
}
