// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A dispatch that runs a receptor declared long-running is allowed a stated time (#3427): the handle then takes the
/// renewals that time needs instead of the default cap, and its token is canceled at the stated maximum however far a
/// renewal would have moved the deadline.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/LeaseHandle.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/lease-cancellation</docs>
[Category("Workers")]
public class LeaseHandleRunAllowanceTests {
  private static readonly TimeSpan _lease = TimeSpan.FromSeconds(300);

  private static LeaseHandle _handle(FakeTimeProvider time, int maxRenewals) => new(
    workId: (Guid)TrackedGuid.New(),
    category: WorkCategory.Inbox,
    deadline: time.GetUtcNow() + TimeSpan.FromSeconds(270),
    maxRenewals: maxRenewals,
    timeProvider: time,
    linkedTokens: []);

  [Test]
  public async Task AnAllowance_ReplacesTheRenewalCapAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero));
    using var lease = _handle(time, maxRenewals: 1);

    await Assert.That(lease.AllowFor(TimeSpan.FromHours(1), maxRenewals: 3)).IsTrue();

    for (var renewal = 1; renewal <= 3; renewal++) {
      time.Advance(TimeSpan.FromSeconds(150));
      await Assert.That(lease.TryExtendDeadline(time.GetUtcNow() + _lease)).IsTrue();
    }
    time.Advance(TimeSpan.FromSeconds(150));
    await Assert.That(lease.TryExtendDeadline(time.GetUtcNow() + _lease)).IsFalse()
      .Because("the allowance's renewals are a cap too");
    await Assert.That(lease.RenewalCount).IsEqualTo(3);
  }

  [Test]
  public async Task TheToken_IsCanceledAtTheStatedMaximum_HoweverFarARenewalWouldReachAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero));
    using var lease = _handle(time, maxRenewals: 6);
    _ = lease.AllowFor(TimeSpan.FromSeconds(400), maxRenewals: 10);

    time.Advance(TimeSpan.FromSeconds(150));
    await Assert.That(lease.TryExtendDeadline(time.GetUtcNow() + _lease)).IsTrue()
      .Because("the renewal still moves the deadline, as far as the stated maximum");
    time.Advance(TimeSpan.FromSeconds(249));
    await Assert.That(lease.Token.IsCancellationRequested).IsFalse().Because("399 seconds of 400 have run");

    time.Advance(TimeSpan.FromSeconds(1));

    await Assert.That(lease.Token.IsCancellationRequested).IsTrue()
      .Because("the renewal asked for 450 seconds; the stated maximum is 400");
  }

  [Test]
  public async Task AStatedMaximumBeforeTheCurrentDeadline_BringsTheDeadlineInAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero));
    using var lease = _handle(time, maxRenewals: 6);

    _ = lease.AllowFor(TimeSpan.FromSeconds(60), maxRenewals: 1);

    time.Advance(TimeSpan.FromSeconds(59));
    await Assert.That(lease.Token.IsCancellationRequested).IsFalse();
    time.Advance(TimeSpan.FromSeconds(1));
    await Assert.That(lease.Token.IsCancellationRequested).IsTrue()
      .Because("a stated maximum is the handler's limit even when it is shorter than the lease");
  }

  [Test]
  public async Task ARenewalAtTheStatedMaximum_ExtendsNothingAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero));
    using var lease = _handle(time, maxRenewals: 6);
    _ = lease.AllowFor(TimeSpan.FromSeconds(200), maxRenewals: 5);
    time.Advance(TimeSpan.FromSeconds(200));

    await Assert.That(lease.TryExtendDeadline(time.GetUtcNow() + _lease)).IsFalse();
    await Assert.That(lease.RenewalCount).IsEqualTo(0);
  }

  [Test]
  public async Task TheLargestAllowanceStands_WhenASmallerOneFollowsAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero));
    using var lease = _handle(time, maxRenewals: 6);
    _ = lease.AllowFor(TimeSpan.FromHours(2), maxRenewals: 48);

    await Assert.That(lease.AllowFor(TimeSpan.FromMinutes(30), maxRenewals: 12)).IsFalse()
      .Because("a later stage's smaller maximum does not shorten what an earlier stage was allowed");
    await Assert.That(lease.AllowFor(TimeSpan.FromHours(3), maxRenewals: 72)).IsTrue();
  }

  [Test]
  public async Task ADisposedHandle_TakesNoAllowanceAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero));
    var lease = _handle(time, maxRenewals: 6);
    lease.Dispose();

    await Assert.That(lease.AllowFor(TimeSpan.FromHours(1), maxRenewals: 24)).IsFalse();
  }
}
