// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Tests;

/// <summary>
/// Locks <see cref="TestTimeouts"/>'s scaling contract. Both overloads read the same
/// <see cref="TestTimeouts.Multiplier"/>, so they must produce the same scaled duration for the
/// same input: a suite that mixes the two would otherwise get two different CI budgets for what
/// the author wrote as one timeout.
/// </summary>
public class TestTimeoutsTests {

  [Test]
  public async Task Scale_TimeSpan_AppliesTheSameMultiplierAsTheMillisecondOverloadAsync() {
    var scaled = TestTimeouts.Scale(TimeSpan.FromMilliseconds(250));

    await Assert.That(scaled).IsEqualTo(TimeSpan.FromMilliseconds(250 * TestTimeouts.Multiplier));
    await Assert.That((int)scaled.TotalMilliseconds).IsEqualTo(TestTimeouts.Scale(250));
  }

  [Test]
  public async Task Scale_TimeSpan_IsProportionalAndKeepsZeroAtZeroAsync() {
    // Scaling must be a multiplication, not an offset: doubling the input doubles the budget,
    // and a zero timeout stays zero however large the CI multiplier is.
    await Assert.That(TestTimeouts.Scale(TimeSpan.Zero)).IsEqualTo(TimeSpan.Zero);
    await Assert.That(TestTimeouts.Scale(TimeSpan.FromSeconds(4)))
      .IsEqualTo(TestTimeouts.Scale(TimeSpan.FromSeconds(2)) * 2);
  }

  private static readonly DateTimeOffset _started = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Bound_AWaitLongerThanTheTestsBudget_EndsAReserveBeforeTheTestTimesOutAsync() {
    // #3113: a 45 s wait scaled five times (225 s) inside a 150 s test could never report what it waited for: the
    // test timed out first, and its message named nothing. Bounded, the wait ends with the reserve still left.
    var bounded = TestTimeouts.Bound(
      TimeSpan.FromSeconds(225), TimeSpan.FromSeconds(150), _started, bodyEnded: null, _started.AddSeconds(10));

    await Assert.That(bounded).IsEqualTo(TimeSpan.FromSeconds(150 - 15 - 10))
      .Because("the budget is the timeout less the time already spent and a tenth of the timeout kept in reserve");
  }

  [Test]
  public async Task Bound_AShortTimeout_KeepsTheMinimumReserveAsync() {
    var bounded = TestTimeouts.Bound(
      TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), _started, bodyEnded: null, _started);

    await Assert.That(bounded).IsEqualTo(TimeSpan.FromSeconds(30) - TestTimeouts.MinimumReserve)
      .Because("a tenth of a short timeout is too little time for the wait to throw and the test to report it");
  }

  [Test]
  public async Task Bound_AWaitWithinTheBudget_IsUnchangedAsync() {
    var bounded = TestTimeouts.Bound(
      TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(150), _started, bodyEnded: null, _started.AddSeconds(10));

    await Assert.That(bounded).IsEqualTo(TimeSpan.FromSeconds(20));
  }

  [Test]
  public async Task Bound_TheBudgetAlreadySpent_EndsTheWaitAtOnceAsync() {
    var bounded = TestTimeouts.Bound(
      TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(150), _started, bodyEnded: null, _started.AddSeconds(140));

    await Assert.That(bounded).IsEqualTo(TimeSpan.Zero)
      .Because("a wait that starts inside the reserve reports at once rather than run into the test's timeout");
  }

  [Test]
  public async Task Bound_OutsideATestBody_IsUnchangedAsync() {
    var wait = TimeSpan.FromMinutes(10);

    await Assert.That(TestTimeouts.Bound(wait, TimeSpan.FromSeconds(150), bodyStarted: null, bodyEnded: null, _started))
      .IsEqualTo(wait).Because("a before-test hook runs before the body starts and is not bounded by its timeout");
    await Assert.That(TestTimeouts.Bound(wait, TimeSpan.FromSeconds(150), _started, _started.AddSeconds(5), _started.AddSeconds(6)))
      .IsEqualTo(wait).Because("an after-test hook runs once the body has ended and is not bounded by its timeout");
  }

  [Test]
  public async Task Bound_ATestWithNoTimeout_IsUnchangedAsync() {
    var wait = TimeSpan.FromMinutes(10);

    await Assert.That(TestTimeouts.Bound(wait, testTimeout: null, _started, bodyEnded: null, _started.AddHours(1)))
      .IsEqualTo(wait);
  }

  [Test]
  public async Task Scale_WithNoRunningTest_IsScaledOnlyAsync() {
    await Assert.That(TestTimeouts.Scale(TimeSpan.FromHours(1), context: null))
      .IsEqualTo(TimeSpan.FromHours(1) * TestTimeouts.Multiplier)
      .Because("code running outside any test (a background flow that outlived it) has no test timeout to end before");
  }

  [Test]
  [Timeout(60_000)]
  public async Task Scale_InsideATestBody_EndsBeforeTheTestsTimeoutAsync(CancellationToken cancellationToken) {
    _ = cancellationToken;

    var scaled = TestTimeouts.Scale(TimeSpan.FromHours(1));
    var scaledMilliseconds = TestTimeouts.Scale(3_600_000);

    await Assert.That(scaled).IsLessThanOrEqualTo(TimeSpan.FromSeconds(60) - TestTimeouts.MinimumReserve)
      .Because("every scaled wait is bounded by the running test's own timeout, so the wait reports before the test does");
    await Assert.That(scaledMilliseconds).IsLessThanOrEqualTo((int)(TimeSpan.FromSeconds(60) - TestTimeouts.MinimumReserve).TotalMilliseconds);
  }
}
