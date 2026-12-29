// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// The ledger of the schedule occurrences an instance is delivering (#3406): the pre-fire gate begins an attempt, the
/// completion and failure flushes read it, and it is forgotten once its outcome landed.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
[Category("Unit")]
public class OccurrenceRunLedgerTests {
  [Test]
  public async Task AnAttempt_IsTimedFromWhenItBegan_OnTheGivenClockAsync() {
    var clock = new FakeTimeProvider();
    var ledger = new OccurrenceRunLedger(clock);
    var occurrence = TrackedGuid.New().Value;

    ledger.Begin(occurrence);
    clock.Advance(TimeSpan.FromMilliseconds(250));
    var known = ledger.TryRead(occurrence, out var attempt);

    await Assert.That(known).IsTrue();
    await Assert.That(attempt.Decided).IsNull().Because("no hook dropped it: it ran");
    await Assert.That(attempt.DurationMilliseconds).IsEqualTo(250);
    await Assert.That(attempt.Note).IsNull();
    await Assert.That(ledger.IsEmpty).IsFalse().Because("reading leaves the entry for a flush that has to be retried");
  }

  [Test]
  public async Task AMessageThatIsNoOccurrence_IsNotKnownAsync() {
    var ledger = new OccurrenceRunLedger();

    var known = ledger.TryRead(TrackedGuid.New().Value, out var attempt);

    await Assert.That(known).IsFalse();
    await Assert.That(attempt).IsEqualTo(default(OccurrenceAttempt));
    await Assert.That(ledger.IsEmpty).IsTrue();
  }

  [Test]
  public async Task ADroppedOccurrence_CarriesWhatTheHookDecided_AndNoDurationAsync() {
    var clock = new FakeTimeProvider();
    var ledger = new OccurrenceRunLedger(clock);
    var begun = TrackedGuid.New().Value;
    var neverBegun = TrackedGuid.New().Value;

    ledger.Begin(begun);
    clock.Advance(TimeSpan.FromSeconds(3));
    ledger.Decide(begun, ScheduleRunStatus.Skipped, "skipped by pre-fire hook");
    ledger.Decide(neverBegun, ScheduleRunStatus.Canceled, "schedule canceled by pre-fire hook");

    await Assert.That(ledger.TryRead(begun, out var skipped)).IsTrue();
    await Assert.That(skipped).IsEqualTo(new OccurrenceAttempt(ScheduleRunStatus.Skipped, null, "skipped by pre-fire hook"))
      .Because("a dropped occurrence did not run, so it has no duration");
    await Assert.That(ledger.TryRead(neverBegun, out var canceled)).IsTrue();
    await Assert.That(canceled.Decided).IsEqualTo(ScheduleRunStatus.Canceled);
  }

  [Test]
  public async Task AnewAttempt_ReplacesTheLast_AndForgettingRemovesItAsync() {
    var clock = new FakeTimeProvider();
    var ledger = new OccurrenceRunLedger(clock);
    var occurrence = TrackedGuid.New().Value;

    ledger.Decide(occurrence, ScheduleRunStatus.Skipped, "first");
    clock.Advance(TimeSpan.FromSeconds(10));
    ledger.Begin(occurrence);
    clock.Advance(TimeSpan.FromMilliseconds(40));
    _ = ledger.TryRead(occurrence, out var retried);
    ledger.Forget(occurrence);
    ledger.Forget(occurrence);

    await Assert.That(retried).IsEqualTo(new OccurrenceAttempt(null, 40, null)).Because("the retry is a new attempt, timed from its own start");
    await Assert.That(ledger.IsEmpty).IsTrue();
    await Assert.That(ledger.TryRead(occurrence, out _)).IsFalse();
  }
}
