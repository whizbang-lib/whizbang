// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Component.Tests.Temporal;

/// <summary>
/// <see cref="ScheduleTimer"/> on the system clock (#3167). A fake clock's timer takes any due time, so only the real
/// timer shows its limit of about 49.7 days: arming a fire further away threw on .NET 10 and failed every drain pass.
/// Nothing here waits on real time; the test arms and returns.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleTimer.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine</docs>
[Category("Component")]
public class ScheduleTimerSystemClockTests {
  [Test]
  public async Task ArmFor_TenYearsAway_OnTheSystemClock_DoesNotThrowAsync() {
    using var timer = new ScheduleTimer(TimeProvider.System, () => ValueTask.CompletedTask, logger: NullLogger<ScheduleTimer>.Instance); // review-checks:allow the real timer's due-time limit is what is tested; no wait on real time
    var farFire = TimeProvider.System.GetUtcNow().AddDays(3650); // review-checks:allow the arming time is read from the same real clock; no wait on real time

    await Assert.That(() => timer.ArmFor(farFire)).ThrowsNothing();
    await Assert.That(timer.ArmedFor).IsEqualTo(farFire);
  }
}
