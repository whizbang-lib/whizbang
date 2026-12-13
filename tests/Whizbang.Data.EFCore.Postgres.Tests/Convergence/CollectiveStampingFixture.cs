// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

#pragma warning disable WHIZ105

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

// The models, events and collective handlers of the collective stamping scenarios (#3028, phase 0). One account model
// carries every field a scenario's predicate or setter needs; a second model folds the same streams so one collective can
// reach two models of one stream at different positions (H15). The account's perspective soft deletes, undeletes, starts
// new lives and purges (#3063), so the coverage scenarios run on framework-owned lives.

/// <summary>An account: the record every collective stamping scenario reads.</summary>
[SuppressIndexAdvisory("A scenario model of a few rows: its collective predicates read every row by design.")]
public sealed record StampAccount {
  /// <summary>The account: the stream.</summary>
  [StreamId] public Guid AccountId { get; init; }

  /// <summary>A sum the account's own credits add to, and a reset collective sets.</summary>
  public decimal Balance { get; init; }

  /// <summary>Set by the bonus collective: the last bonus the account received.</summary>
  public decimal Bonus { get; init; }

  /// <summary>A predicate field: Open or Closed, or Archived by a collective.</summary>
  public string Status { get; init; } = "Open";

  /// <summary>A predicate field: Low or High.</summary>
  public string Priority { get; init; } = "Low";

  /// <summary>A predicate field a collective fills when it is null.</summary>
  public string? Region { get; init; }

  /// <summary>Set by a collective whose predicate reads another field.</summary>
  public bool Flagged { get; init; }

  /// <summary>Set by the count collective: the last count the account received.</summary>
  public int Counter { get; init; }

  /// <summary>Set by the count collective with its counter: the last mark the account received.</summary>
  public string Marks { get; init; } = "";
}

/// <summary>A second model of the account's stream: its credits summed by a perspective of its own.</summary>
public sealed record StampLedger {
  /// <summary>The account: the stream.</summary>
  [StreamId] public Guid AccountId { get; init; }

  /// <summary>The credits.</summary>
  public decimal Total { get; init; }

  /// <summary>Set by the bonus collective.</summary>
  public decimal Bonus { get; init; }
}

/// <summary>An account opened.</summary>
public sealed record StampOpened([property: StreamId] Guid AccountId) : IEvent;

/// <summary>An account credited.</summary>
public sealed record StampCredited([property: StreamId] Guid AccountId, decimal Amount) : IEvent;

/// <summary>An account's status set.</summary>
public sealed record StampStatusSet([property: StreamId] Guid AccountId, string Status) : IEvent;

/// <summary>An account's priority set.</summary>
public sealed record StampPrioritySet([property: StreamId] Guid AccountId, string Priority) : IEvent;

/// <summary>An account's region set.</summary>
public sealed record StampRegionSet([property: StreamId] Guid AccountId, string Region) : IEvent;

/// <summary>An account closed: soft deleted.</summary>
public sealed record StampClosed([property: StreamId] Guid AccountId) : IEvent;

/// <summary>A closed account reopened: undeleted.</summary>
public sealed record StampReopened([property: StreamId] Guid AccountId) : IEvent;

/// <summary>A closed or purged account opened again: a new life.</summary>
public sealed record StampRecreated([property: StreamId] Guid AccountId) : IEvent;

/// <summary>An account erased: every life purged.</summary>
public sealed record StampErased([property: StreamId] Guid AccountId) : IEvent;

/// <summary>The account perspective.</summary>
public sealed class StampAccounts :
    IPerspectiveFor<StampAccount, StampOpened>,
    IPerspectiveFor<StampAccount, StampCredited>,
    IPerspectiveFor<StampAccount, StampStatusSet>,
    IPerspectiveFor<StampAccount, StampPrioritySet>,
    IPerspectiveFor<StampAccount, StampRegionSet>,
    IPerspectiveWithActionsFor<StampAccount, StampClosed>,
    IPerspectiveWithActionsFor<StampAccount, StampReopened>,
    IPerspectiveWithActionsFor<StampAccount, StampRecreated>,
    IPerspectiveWithActionsFor<StampAccount, StampErased> {
  /// <inheritdoc />
  public StampAccount Apply(StampAccount current, StampOpened eventData) => new() { AccountId = eventData.AccountId };

  /// <inheritdoc />
  public StampAccount Apply(StampAccount current, StampCredited eventData) =>
    current with { AccountId = eventData.AccountId, Balance = current.Balance + eventData.Amount };

  /// <inheritdoc />
  public StampAccount Apply(StampAccount current, StampStatusSet eventData) =>
    current with { AccountId = eventData.AccountId, Status = eventData.Status };

  /// <inheritdoc />
  public StampAccount Apply(StampAccount current, StampPrioritySet eventData) =>
    current with { AccountId = eventData.AccountId, Priority = eventData.Priority };

  /// <inheritdoc />
  public StampAccount Apply(StampAccount current, StampRegionSet eventData) =>
    current with { AccountId = eventData.AccountId, Region = eventData.Region };

  /// <inheritdoc />
  public ApplyResult<StampAccount> Apply(StampAccount current, StampClosed eventData) => ModelAction.Delete;

  /// <inheritdoc />
  public ApplyResult<StampAccount> Apply(StampAccount current, StampReopened eventData) => ApplyResult<StampAccount>.Undelete();

  /// <inheritdoc />
  public ApplyResult<StampAccount> Apply(StampAccount current, StampRecreated eventData) =>
    ApplyResult<StampAccount>.Resurrect(new StampAccount { AccountId = eventData.AccountId });

  /// <inheritdoc />
  public ApplyResult<StampAccount> Apply(StampAccount current, StampErased eventData) => ModelAction.Purge;
}

/// <summary>The ledger perspective: a second model of the account's stream.</summary>
public sealed class StampLedgers :
    IPerspectiveFor<StampLedger, StampOpened>,
    IPerspectiveFor<StampLedger, StampCredited> {
  /// <inheritdoc />
  public StampLedger Apply(StampLedger current, StampOpened eventData) => new() { AccountId = eventData.AccountId };

  /// <inheritdoc />
  public StampLedger Apply(StampLedger current, StampCredited eventData) =>
    current with { AccountId = eventData.AccountId, Total = current.Total + eventData.Amount };
}

// ===== Collectives =====

/// <summary>Sets every account's balance in scope.</summary>
public sealed record StampReset : CollectiveEventBase {
  /// <summary>The balance to set.</summary>
  public decimal To { get; init; }
}

/// <summary>Sets the balance of every open account in scope.</summary>
public sealed record StampResetOpen : CollectiveEventBase {
  /// <summary>The balance to set.</summary>
  public decimal To { get; init; }
}

/// <summary>
/// Sets every account's bonus, and every ledger's: one collective on two models. A set, not an increment: the EF Core
/// driver's live apply takes constant setters and property comparisons only, so a scenario that must tell one apply from
/// two reads the record's version, which the apply's timestamps hook bumps once per apply.
/// </summary>
public sealed record StampBonus : CollectiveEventBase {
  /// <summary>The bonus.</summary>
  public decimal Amount { get; init; }
}

/// <summary>Flags every high-priority account.</summary>
public sealed record StampFlagHigh : CollectiveEventBase;

/// <summary>Fills the region of every account that has none.</summary>
public sealed record StampRegionDefault : CollectiveEventBase;

/// <summary>Sets every account's counter and mark: two setters of one apply.</summary>
public sealed record StampCount : CollectiveEventBase {
  /// <summary>The counter.</summary>
  public int Value { get; init; } = 1;

  /// <summary>The mark.</summary>
  public string Mark { get; init; } = "+";
}

/// <summary>Archives every open account and, in a second handler, flags every open account (H13).</summary>
public sealed record StampArchiveOpen : CollectiveEventBase;

/// <summary>Sets every account's region: a last-write-wins setter whose order on a shared key shows (H14).</summary>
public sealed record StampSetRegion : CollectiveEventBase {
  /// <summary>The region.</summary>
  public string Region { get; init; } = "";
}

/// <summary>Sets the balance, holding soft-deleted accounts back until they are undeleted (handler layer: Defer).</summary>
public sealed record StampResetDeferDeleted : CollectiveEventBase {
  /// <summary>The balance to set.</summary>
  public decimal To { get; init; }
}

/// <summary>Sets the balance, never on a soft-deleted account (handler layer: Skip).</summary>
public sealed record StampResetSkipDeleted : CollectiveEventBase {
  /// <summary>The balance to set.</summary>
  public decimal To { get; init; }
}

/// <summary>Sets the balance, never on an archived or evicted account (handler layer: Skip).</summary>
public sealed record StampResetSkipAbsent : CollectiveEventBase {
  /// <summary>The balance to set.</summary>
  public decimal To { get; init; }
}

/// <summary>
/// Sets the balance with per-apply options chosen from the event over a handler that defers soft-deleted accounts and
/// skips archived ones: the layers of H54.
/// </summary>
public sealed record StampResetWithOptions : CollectiveEventBase {
  /// <summary>The balance to set.</summary>
  public decimal To { get; init; }

  /// <summary>This apply's treatment of soft-deleted accounts; Inherit takes the handler's.</summary>
  public SoftDeletedRowTreatment SoftDeleted { get; init; }

  /// <summary>This apply's treatment of archived accounts; Inherit takes the handler's.</summary>
  public AbsentRowTreatment Archived { get; init; }
}

/// <summary>Flags every account of the priority the running release's handler picks (H59: a predicate that changed).</summary>
public sealed record StampFlagByPriority : CollectiveEventBase;

/// <summary>
/// The handler code a scenario's "release" runs: the priority <see cref="StampCollectiveHandlers.FlagByPriority"/> selects.
/// Flowing with the test's own calls, so scenarios running at once each see their own release.
/// </summary>
public static class StampRelease {
  private static readonly AsyncLocal<string?> _flagPriority = new();

  /// <summary>The priority the flag handler selects; High unless a scenario's release says otherwise.</summary>
  public static string FlagPriority {
    get => _flagPriority.Value ?? "High";
    set => _flagPriority.Value = value;
  }
}

/// <summary>The collective handlers of the account and ledger models.</summary>
public sealed class StampCollectiveHandlers {
  /// <summary>Sets every account's balance.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> Reset(StampReset e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Balance, e.To));

  /// <summary>Sets the balance of every open account.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> ResetOpen(StampResetOpen e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Balance, e.To)) { Where = r => r.Data.Status == "Open" };

  /// <summary>Sets every account's bonus.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> Bonus(StampBonus e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Bonus, e.Amount));

  /// <summary>Flags every high-priority account.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> FlagHigh(StampFlagHigh e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Flagged, true)) { Where = r => r.Data.Priority == "High" };

  /// <summary>Fills a missing region.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> RegionDefault(StampRegionDefault e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Region, "EU")) { Where = r => r.Data.Region == null };

  /// <summary>Sets every account's counter and mark.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> Count(StampCount e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s
      .SetProperty(a => a.Counter, e.Value)
      .SetProperty(a => a.Marks, e.Mark));

  /// <summary>Archives every open account.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> ArchiveOpen(StampArchiveOpen e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Status, "Archived")) { Where = r => r.Data.Status == "Open" };

  /// <summary>Sets every account's region.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> SetRegion(StampSetRegion e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Region, e.Region));

  /// <summary>Sets the balance, deferring soft-deleted accounts.</summary>
  [CollectiveApplyFor(SoftDeletedRows = SoftDeletedRowTreatment.Defer)]
  public ICollectiveSpec<StampAccount> ResetDeferDeleted(StampResetDeferDeleted e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Balance, e.To));

  /// <summary>Sets the balance, skipping soft-deleted accounts.</summary>
  [CollectiveApplyFor(SoftDeletedRows = SoftDeletedRowTreatment.Skip)]
  public ICollectiveSpec<StampAccount> ResetSkipDeleted(StampResetSkipDeleted e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Balance, e.To));

  /// <summary>Sets the balance, skipping archived and evicted accounts.</summary>
  [CollectiveApplyFor(ArchivedRows = AbsentRowTreatment.Skip, EvictedRows = AbsentRowTreatment.Skip)]
  public ICollectiveSpec<StampAccount> ResetSkipAbsent(StampResetSkipAbsent e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Balance, e.To));

  /// <summary>Sets the balance with the event's options over the handler's.</summary>
  [CollectiveApplyFor(SoftDeletedRows = SoftDeletedRowTreatment.Defer, ArchivedRows = AbsentRowTreatment.Skip)]
  public ICollectiveSpec<StampAccount> ResetWithOptions(StampResetWithOptions e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Balance, e.To)) {
      Options = new CollectiveApplyCoverage { SoftDeletedRows = e.SoftDeleted, ArchivedRows = e.Archived },
    };

  /// <summary>Flags every account of the release's priority.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> FlagByPriority(StampFlagByPriority e, ICollectiveQuery _) {
    var priority = StampRelease.FlagPriority;
    return new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Flagged, true)) { Where = r => r.Data.Priority == priority };
  }

  /// <summary>Sets every ledger's bonus.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampLedger> LedgerBonus(StampBonus e, ICollectiveQuery _) =>
    new CollectiveSpec<StampLedger>(s => s.SetProperty(l => l.Bonus, e.Amount));
}

/// <summary>A second handler of <see cref="StampArchiveOpen"/> on the same model, whose predicate reads the first's setter.</summary>
public sealed class StampFlagOpenHandler {
  /// <summary>Flags every open account.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> FlagOpen(StampArchiveOpen e, ICollectiveQuery _) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Flagged, true)) { Where = r => r.Data.Status == "Open" };
}
