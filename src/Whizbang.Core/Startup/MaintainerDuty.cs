// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.Startup;

/// <summary>
/// Whether fleet-wide background work (the maintenance sweep, claim pruning, partition maintenance, stream-integrity
/// work) is this instance's to do.
/// </summary>
/// <remarks>
/// <para>
/// When role assignment manages the <see cref="StartupDuties.MAINTAINER"/> duty, only the instance holding it does the
/// work, so N instances do it once instead of N times against the same shared tables (#1377, #2001). When role
/// assignment does not manage it (no duty loop registered, or a loop without that role), every instance does the work,
/// as before: there is no holder to defer to, and a gate that waited for one would disable the work it gates.
/// </para>
/// <para>
/// No instance has a turn while its run permit is closed (#2045): a paused, stood-down or stopping instance does no
/// fleet-wide work, even in the moment between the run-control path releasing the maintainer role and the duty loop
/// learning of it. Every maintenance worker and step asks this question, so the permit is obeyed here once for all.
/// </para>
/// <para>
/// An answer of no also tells the maintenance lane (#2910), when one is registered, to close its connections: the lane
/// exists only on the instance whose turn it is.
/// </para>
/// <para>
/// An answer of yes tells the integrity gap tracker (#3497), when one is registered, which tenure it is, so an instance
/// that took the duty back reads the pending gaps again.
/// </para>
/// <para>
/// One helper, so every caller asks the same question the same way. The rule used to be written out in each caller,
/// and four copies of a three-clause condition are four chances for one to drift.
/// </para>
/// </remarks>
/// <docs>operations/startup/capabilities-and-duties</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/MaintainerDutyTests.cs</tests>
public static class MaintainerDuty {
  /// <summary>
  /// True when this instance's run permit is open and it holds the maintainer duty, or role assignment does not manage
  /// that duty.
  /// </summary>
  /// <param name="services">The provider the duty loop (<see cref="DutyHolderWorker"/>) is registered in, if any.</param>
  /// <returns>Whether this instance should do the maintainer's work now.</returns>
  /// <docs>operations/startup/capabilities-and-duties</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/MaintainerDutyTests.cs:WithTheMaintainerDutyAssigned_OnlyItsHolderHasATurnAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/MaintainerDutyTests.cs:WithoutRoleAssignment_EveryInstanceHasATurnAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/MaintainerDutyTests.cs:WithADutyLoopThatDoesNotManageTheMaintainerDuty_EveryInstanceHasATurnAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/MaintainerDutyTests.cs:WhileTheRunPermitIsClosed_NoInstanceHasATurnAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs:MaintainerDuty_TellsARegisteredLaneToLetGo_OnlyWhenTheAnswerIsNoAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/MaintainerDutyTests.cs:ATurnInANewTenure_ForgetsThePendingGapsOfTheLastOneAsync</tests>
  public static bool IsThisInstancesTurn(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    var holder = services.GetService<DutyHolderWorker>() is { } loop && loop.Roles.Contains(StartupDuties.MAINTAINER, StringComparer.Ordinal)
      ? loop
      : null;
    var turn = services.GetService<Whizbang.Core.RunControl.WhizbangRunPermit>() is not { IsRunning: false }
      && holder?.Holds(StartupDuties.MAINTAINER) is not false;
    if (!turn) {
      // #2910: the maintenance lane is the holder's alone. Every role-gated worker asks this on every tick, so an
      // instance that lost the role (or was paused) lets the lane's connections go within one tick of any of them.
      services.GetService<Whizbang.Core.Workers.IMaintenanceLane>()?.ReleaseOnRoleLoss();
    } else if (holder is not null) {
      // #3497: an instance that took the duty back works from what the store keeps, not from the pending gaps it held
      // before another instance had the duty. Said here because every integrity worker asks this before it reads them.
      services.GetService<Whizbang.Core.Messaging.IntegrityGapTracker>()?.NoteTenure(holder.TenureOf(StartupDuties.MAINTAINER));
    }
    return turn;
  }
}
