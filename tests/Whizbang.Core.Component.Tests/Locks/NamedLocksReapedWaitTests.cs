// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Tests.Locks;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Component.Tests.Locks;

[LockDefinition("component-reaped-wait", Order = 10, Scope = LockScope.Global)]
public sealed partial class ComponentReapedWaitLock;

/// <summary>
/// #1390: a wait the store gave up at its deadline before the waiter's poll was answered ends as a timeout. A Component
/// test: the waiter's poll runs on its own flow after the clock's tick wakes it, and the test fixes where that poll stands
/// relative to the reap with signals, never with time.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Locks/NamedLocks.cs</code-under-test>
[Category("Locks")]
public sealed class NamedLocksReapedWaitTests {
  // The store gives a waiter up at its deadline (the reaper's timeout) while the waiter, woken by the same tick of the
  // clock, is on its way to poll: the poll finds it gone and past its deadline, which is a timeout, not a deadlock. The
  // poll is held at the store until the reap has run, so the waiter never finds itself still queued and abandons the
  // wait itself, which is the other way a wait times out.
  [Test]
  public async Task Wait_ReapedAtItsDeadline_BeforeItsNextPoll_IsATimeoutAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(time));
    var locks = new NamedLocks(faulting, new LockOptions(), time, () => Guid.Empty, () => null, new DiscardingLockEventSink(),
      NullLogger<NamedLocks>.Instance);
    var wait = new LockAcquireOptions { OnContention = LockContention.Wait, WaitTimeout = TimeSpan.FromSeconds(5) };
    _ = await locks.AcquireAsync<ComponentReapedWaitLock>("k", (Guid)TrackedGuid.New());
    var waiting = locks.AcquireAsync<ComponentReapedWaitLock>("k", (Guid)TrackedGuid.New(), wait);
    var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    faulting.BeforePickup = () => {
      faulting.BeforePickup = null;
      polling.SetResult();
      return answer.Task;
    };

    time.Advance(TimeSpan.FromSeconds(5));
    await polling.Task;
    var reaped = await faulting.ReapAsync(10, TimeSpan.FromSeconds(30), CancellationToken.None);
    answer.SetResult();

    await Assert.That(reaped.Waits.Single().Reason).IsEqualTo(LockReasons.TIMEOUT)
      .Because("precondition: the store gave the waiter up before its poll was answered");
    var timedOut = await Assert.That(async () => await waiting).Throws<LockContendedException>();
    await Assert.That(timedOut!.Refused.Code).IsEqualTo("lock-" + LockReasons.TIMEOUT);
    await Assert.That(await faulting.WaitersAsync(LockFilter.All, CancellationToken.None)).IsEmpty();
  }

  private sealed class DiscardingLockEventSink : ILockEventSink {
    public ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }
}
