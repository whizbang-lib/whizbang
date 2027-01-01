// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The worker loops' backoff after a database failure (#2915): each wait is drawn with full jitter under the doubling
/// bound, a refused connection waits at least the refusal floor, and with the instance's shared unavailability state the
/// loop waits out its window and reports to it. The draw is fixed and the clock is fake, so each wait is proven by the
/// exact advance that ends it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/WorkerLoopRecovery.cs</code-under-test>
public class WorkerLoopRecoveryJitterTests {
  private sealed class Availability : IDatabaseAvailability {
    public bool IsAvailable => true;
    public TimeSpan WaitBeforeAttempt => TimeSpan.Zero;
    public TimeSpan Window { get; set; }
    public int Failures { get; private set; }
    public int Successes { get; private set; }
    public Action<bool>? Handlers { get; private set; }
    public event Action<bool>? AvailabilityChanged { add => Handlers += value; remove => Handlers -= value; }
    public TimeSpan ReportFailure(Exception exception) {
      Failures++;
      return Window;
    }
    public void ReportSuccess() => Successes++;
  }

  private static async Task _assertWaitIsExactlyAsync(FakeTimeProvider time, Task recovering, TimeSpan wait) {
    time.Advance(wait - TimeSpan.FromTicks(1));
    await Assert.That(recovering.IsCompleted).IsFalse();
    time.Advance(TimeSpan.FromTicks(1));
    await Assert.That(recovering.IsCompleted).IsTrue()
      .Because("the advance that reaches the drawn wait is the one that ends it");
    await recovering;
  }

  [Test]
  public async Task AFailure_WaitsTheDrawsShareOfTheBoundAsync() {
    var time = new FakeTimeProvider();
    var recovery = new WorkerLoopRecovery(time, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), () => 0.25);

    var recovering = recovery.RecoverAsync(FakeDbException.WithSqlState("40P01"), (_, _) => { }, _ => { }, CancellationToken.None);

    await _assertWaitIsExactlyAsync(time, recovering, TimeSpan.FromMilliseconds(250));
    await Assert.That(recovery.NextBackoff).IsEqualTo(TimeSpan.FromSeconds(2));
  }

  [Test]
  public async Task ARefusedConnection_WaitsAtLeastTheRefusalFloorAsync() {
    var time = new FakeTimeProvider();
    var recovery = new WorkerLoopRecovery(time, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(30), () => 0d) {
      RefusalFloor = TimeSpan.FromSeconds(7),
    };

    var recovering = recovery.RecoverAsync(FakeDbException.WithSqlState("53300"), (_, _) => { }, _ => { }, CancellationToken.None);

    await _assertWaitIsExactlyAsync(time, recovering, TimeSpan.FromSeconds(7));
  }

  [Test]
  public async Task TheDefaultRefusalFloor_IsFiveSecondsAsync() {
    var recovery = new WorkerLoopRecovery(new FakeTimeProvider());

    await Assert.That(recovery.RefusalFloor).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(recovery.Availability).IsNull();
  }

  [Test]
  public async Task WithTheSharedState_TheLoopWaitsOutItsWindowAndReportsToItAsync() {
    var time = new FakeTimeProvider();
    var availability = new Availability { Window = TimeSpan.FromSeconds(12) };
    var recovery = new WorkerLoopRecovery(time, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(30), () => 1d) {
      Availability = availability,
    };

    var recovering = recovery.RecoverAsync(FakeDbException.WithSqlState("08006"), (_, _) => { }, _ => { }, CancellationToken.None);

    await _assertWaitIsExactlyAsync(time, recovering, TimeSpan.FromSeconds(12));
    await Assert.That(availability.Failures).IsEqualTo(1);

    recovery.Recovered();
    await Assert.That(availability.Successes).IsEqualTo(1);
  }

  [Test]
  public async Task WithTheSharedState_ALongerOwnWaitStillAppliesAsync() {
    var time = new FakeTimeProvider();
    var availability = new Availability { Window = TimeSpan.Zero };
    var recovery = new WorkerLoopRecovery(time, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), () => 1d) {
      Availability = availability,
    };

    var recovering = recovery.RecoverAsync(FakeDbException.WithSqlState("40001"), (_, _) => { }, _ => { }, CancellationToken.None);

    await _assertWaitIsExactlyAsync(time, recovering, TimeSpan.FromSeconds(2));
  }
}
