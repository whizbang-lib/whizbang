// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.RunControl;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// The one answer to "is fleet-wide background work this instance's to do?" (#2001). With role assignment managing
/// the maintainer duty, only its holder does it; without that (no duty loop, or a loop that does not manage the
/// duty) every instance does, because there is no holder to defer to.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Startup/MaintainerDuty.cs</code-under-test>
/// <docs>operations/startup/capabilities-and-duties#the-maintainer-duty-governs-fleet-wide-work</docs>
public class MaintainerDutyTests {
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task WithTheMaintainerDutyAssigned_OnlyItsHolderHasATurnAsync(bool holds) {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: holds);
    await using var services = new ServiceCollection().AddSingleton(holder).BuildServiceProvider();

    await Assert.That(MaintainerDuty.IsThisInstancesTurn(services)).IsEqualTo(holds)
      .Because("with the duty assigned, the work is done once, by its holder");
  }

  [Test]
  public async Task WithoutRoleAssignment_EveryInstanceHasATurnAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();

    await Assert.That(MaintainerDuty.IsThisInstancesTurn(services)).IsTrue()
      .Because("with no duty loop there is no holder to defer to");
  }

  [Test]
  public async Task WithADutyLoopThatDoesNotManageTheMaintainerDuty_EveryInstanceHasATurnAsync() {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: false, role: StartupDuties.MIGRATOR);
    await using var services = new ServiceCollection().AddSingleton(holder).BuildServiceProvider();

    await Assert.That(MaintainerDuty.IsThisInstancesTurn(services)).IsTrue()
      .Because("the maintainer duty is not assigned, so no instance holds it");
  }

  [Test]
  public async Task ANullProvider_IsRefusedAsync() {
    await Assert.That(() => MaintainerDuty.IsThisInstancesTurn(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  [Arguments(RunState.Paused, true)]
  [Arguments(RunState.Stopped, true)]
  [Arguments(RunState.Paused, false)]
  public async Task WhileTheRunPermitIsClosed_NoInstanceHasATurnAsync(RunState closed, bool holds) {
    // #2045: every fleet-wide maintenance worker and step asks this one question, so the run permit is obeyed here once
    // for all of them. A paused, stood-down or stopping instance does no fleet-wide work, even while it still holds the
    // maintainer duty in memory (the path releases the role, and the holder learns of it on its next pass).
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: holds);
    var permit = new WhizbangRunPermit();
    await permit.ChangeAsync(closed, CancellationToken.None);
    await using var services = new ServiceCollection().AddSingleton(holder).AddSingleton(permit).BuildServiceProvider();

    await Assert.That(MaintainerDuty.IsThisInstancesTurn(services)).IsFalse();
  }

  [Test]
  public async Task WithoutRoleAssignment_AClosedPermit_StillHasNoTurnAsync() {
    var permit = new WhizbangRunPermit();
    await permit.ChangeAsync(RunState.Paused, CancellationToken.None);
    await using var services = new ServiceCollection().AddSingleton(permit).BuildServiceProvider();

    await Assert.That(MaintainerDuty.IsThisInstancesTurn(services)).IsFalse();
  }

  [Test]
  public async Task AnOpenPermit_LeavesTheAnswerToTheDutyAsync() {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var services = new ServiceCollection().AddSingleton(holder).AddSingleton(new WhizbangRunPermit()).BuildServiceProvider();

    await Assert.That(MaintainerDuty.IsThisInstancesTurn(services)).IsTrue();
  }

  /// <summary>
  /// #3497: every integrity worker asks whose turn it is before it reads the gap tracker, so the answer is where an instance
  /// that took the duty back stops working from the pending gaps it held before another instance had it.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-handover</docs>
  [Test]
  public async Task ATurnInANewTenure_ForgetsThePendingGapsOfTheLastOneAsync() {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    var tracker = new Whizbang.Core.Messaging.IntegrityGapTracker();
    await using var services = new ServiceCollection().AddSingleton(holder).AddSingleton(tracker).BuildServiceProvider();
    var origin = Guid.Parse("0f000000-0000-0000-0000-00000000000f");
    tracker.AddPending(new Whizbang.Core.Messaging.IntegrityGapTracker.PendingGap {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      EventType = "Contracts.TypeX",
      FromCommitSequence = 0,
      ToCommitSequence = 5,
      ExpectedCount = 3,
    });
    _ = MaintainerDuty.IsThisInstancesTurn(services);
    _ = MaintainerDuty.IsThisInstancesTurn(services);
    var withinTheTenure = tracker.PeekPending(origin).Count;

    await holder.ReleaseHeldAsync();
    var awayHeld = MaintainerDuty.IsThisInstancesTurn(services);
    await holder.RunOnceAsync(CancellationToken.None);
    _ = MaintainerDuty.IsThisInstancesTurn(services);

    await Assert.That(withinTheTenure).IsEqualTo(1);
    await Assert.That(awayHeld).IsFalse();
    await Assert.That(tracker.PeekPending(origin)).IsEmpty();
  }
}
