// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// Decides when periodic housekeeping may run, so it yields to live work and to itself.
/// </summary>
/// <remarks>
/// <para>
/// The heavy maintenance sweep runs on a fixed timer with no knowledge of what the service is
/// doing. Its statements take locks the completion path also needs, so a sweep landing mid-drain
/// puts the statement that MARKS WORK COMPLETE behind it. Workers keep claiming and processing and
/// then stall at the commit, leases stay held, and throughput collapses until the sweep finishes
/// and a burst of commits lands at once. Nothing errors, which is what makes it hard to attribute:
/// from the outside it reads as a freeze followed by a jump, on the sweep's cadence.
/// </para>
/// <para>
/// Deferring cleanup costs little. It has no deadline, and the moment its cost is highest is
/// exactly the moment it is least worth paying. What it does have is a limit — a service that
/// stays busy for hours must still reclaim space — so deferral is bounded rather than open-ended,
/// and a forced sweep is reported distinctly from a settled one because "this service never went
/// quiet" is itself worth surfacing.
/// </para>
/// <para>
/// Settledness is a SERVICE property, never an instance one. Many instances share one inbox, so an
/// instance that has finished its own slice looks idle from the inside while peers still hold
/// leases on the very rows the sweep would contend with. The measurement comes from the shared
/// store for that reason.
/// </para>
/// <para>
/// The housekeeping activities are prioritized rather than merely serialized. Integrity work is
/// correctness-bearing and runs on a far tighter cadence, so it is never held back by a cleanup
/// sweep; a sweep deferred behind it simply runs on the next tick. A refusal behind a higher rank
/// still spends the refused activity's deferral budget (#2287), so a long integrity audit cannot
/// hold cleanup back past <see cref="Settings.MaxDeferral"/>: the rank decides who holds the slot,
/// and the ceiling decides that the first ask to find it free is forced through.
/// </para>
/// <para>
/// Integrity work is idle-gated like dead-letter recovery (#2001): deferred while the service is
/// busy or cooling down, forced through after <see cref="Settings.MaxDeferral"/>. Its receive side
/// (reconciling a redelivery bundle, comparing a manifest chunk, building a redelivery for another
/// service) is the expensive part of the feature, and running it alongside the service's ordinary
/// traffic held a shared database's CPU at its ceiling. Checkpoint publishing is the one integrity
/// activity that does not ask: a consumer reads a missing checkpoint as its liveness alarm, so the
/// checkpoint must keep its cadence under load.
/// </para>
/// </remarks>
/// <docs>operations/workers/housekeeping-arbitration</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingCoordinatorTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingHigherRankDeferralTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingPersistedDeferralTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/RecoveryLifecycleHardeningTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/WorkerOptionsBindingTests.cs:HousekeepingDeferralLimit_ReachesTheArbitrationMechanismAsync</tests>
public sealed class HousekeepingCoordinator {

  /// <summary>A periodic background activity that contends for store locks.</summary>
  public enum Activity {
    /// <summary>
    /// Re-driving dead-lettered messages. The highest rank, because the dead-letter table
    /// frequently CONTAINS the very messages integrity detects as gaps.
    /// </summary>
    /// <remarks>
    /// A message fails, lands in the dead-letter table, and the resulting deficit is what the
    /// checkpoint path later confirms as a gap. Asking the origin to redeliver over the wire what
    /// is already sitting locally is the expensive way to heal that, and it is how a backlog
    /// becomes cross-service replay traffic. Recovering first closes the gap at its source and
    /// removes the reason to ask; integrity deferred behind it runs on its next tick.
    /// </remarks>
    DeadLetterRecovery,

    /// <summary>
    /// Stream-integrity work: draining queued integrity deliveries, the deep audit and the paced
    /// repair drain. Ranked above cleanup, so it is never deferred behind a sweep, and below
    /// dead-letter recovery.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Gated on settledness with the same rule as <see cref="DeadLetterRecovery"/> (#2001, reversing
    /// the earlier rule that integrity was not gated): deferred while the service is busy or cooling
    /// down, and forced through once it has been deferred for <see cref="Settings.MaxDeferral"/>.
    /// Integrity work verifies and repairs history; none of it has a deadline measured in seconds,
    /// and the expensive part of it (reconciling redelivery bundles, comparing manifests, building
    /// redeliveries) competes for the same database as the traffic it verifies. Each requester
    /// spends and re-arms its own deferral budget (see <see cref="TryBegin(Activity, ServiceBacklog?, string)"/>).
    /// </para>
    /// <para>
    /// Checkpoint publishing does not ask for this slot and is not gated: a consumer reads a missing
    /// checkpoint as its liveness alarm, so deferring checkpoints under load would raise that alarm
    /// on every busy service.
    /// </para>
    /// </remarks>
    /// <docs>operations/workers/housekeeping-arbitration</docs>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingIntegrityAdmissionTests.cs</tests>
    Integrity,

    /// <summary>The heavy cleanup sweep: reaping, pruning, and stale-row collection.</summary>
    Maintenance,
  }

  /// <summary>Rank of an activity; lower wins the slot.</summary>
  private static int _rank(Activity activity) => activity switch {
    Activity.DeadLetterRecovery => 0,
    Activity.Integrity => 1,
    _ => 2,
  };

  /// <summary>Why an activity was or was not allowed to start.</summary>
  public enum Verdict {
    /// <summary>The service is settled and nothing else holds the slot.</summary>
    Proceed,

    /// <summary>
    /// Settledness could not be measured, so prior behavior applies. A gate that cannot measure
    /// must never silently disable what it gates.
    /// </summary>
    ProceedUnmeasured,

    /// <summary>
    /// Allowed through after being deferred for <see cref="Settings.MaxDeferral"/> (or, as a legacy
    /// fallback, <see cref="Settings.MaxConsecutiveDeferrals"/> times). The service never went
    /// quiet, which is worth an operator's attention in its own right.
    /// </summary>
    ProceedDeferralLimit,

    /// <summary>Work is still queued or a peer instance holds leases.</summary>
    ServiceBusy,

    /// <summary>
    /// The service reads settled, but not for long enough yet. Distinct from
    /// <see cref="ServiceBusy"/> because the two call for opposite operator responses: busy means
    /// the service has more work than it can finish, cooling down means it has just finished.
    /// </summary>
    ServiceCoolingDown,

    /// <summary>A higher-priority housekeeping activity holds the slot.</summary>
    /// <remarks>
    /// Spends the refused activity's deferral budget like <see cref="ServiceBusy"/> does (#2287): time
    /// held back behind a higher rank counts toward <see cref="Settings.MaxDeferral"/>, so the first ask
    /// that finds the slot free once the ceiling has passed is forced through. The higher activity is
    /// never interrupted.
    /// </remarks>
    /// <docs>operations/workers/housekeeping-arbitration#a-higher-rank-spends-the-ceiling</docs>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingHigherRankDeferralTests.cs:ARefusalBehindIntegrity_StartsTheCeiling_SoTheFirstFreeAskPastItIsForcedAsync</tests>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingHigherRankDeferralTests.cs:PastTheCeiling_IntegrityIsStillNeverInterruptedAsync</tests>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingHigherRankDeferralTests.cs:IntegrityRefusedByRecovery_SpendsItsOwnRequestersBudgetOnlyAsync</tests>
    HigherPriorityRunning,

    /// <summary>This activity is already running and must not stack a second copy.</summary>
    AlreadyRunning,
  }

  /// <summary>Tuning for <see cref="HousekeepingCoordinator"/>.</summary>
  /// <remarks>
  /// <para>
  /// The forced-pass ceiling has one precedence: an explicitly set <see cref="MaxDeferral"/> governs;
  /// without it, an explicitly set <see cref="MaxConsecutiveDeferrals"/> keeps its legacy count
  /// behavior; with neither, the default one-hour <see cref="MaxDeferral"/> governs.
  /// </para>
  /// <para>
  /// "Set" means the setter ran: an object initializer, or the configuration binder finding the key.
  /// The binder assigns only the keys present in the section, so an empty section is not a choice of
  /// the count.
  /// </para>
  /// </remarks>
  /// <docs>operations/workers/housekeeping-arbitration#precedence-over-the-legacy-count</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs</tests>
  public sealed class Settings {
    private int _maxConsecutiveDeferrals = 6;
    private bool _maxConsecutiveDeferralsSet;
    private TimeSpan _maxDeferral = TimeSpan.FromHours(1);
    private bool _maxDeferralSet;

    /// <summary>
    /// Legacy fallback: deferred requests tolerated before a pass is forced through (default 6).
    /// Consulted only when it is set and <see cref="MaxDeferral"/> is not, because a count of ticks
    /// is really the count times each activity's tick and moves whenever the tick does.
    /// </summary>
    /// <docs>operations/workers/housekeeping-arbitration#precedence-over-the-legacy-count</docs>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs:WithOnlyTheCountConfigured_TheCountStillGovernsAsync</tests>
    public int MaxConsecutiveDeferrals {
      get => _maxConsecutiveDeferrals;
      set {
        _maxConsecutiveDeferrals = value;
        _maxConsecutiveDeferralsSet = true;
      }
    }

    /// <summary>
    /// The longest an activity can be held back by the idle gate (default one hour, bound from
    /// <c>Whizbang:Housekeeping:MaxDeferral</c>). Once this much time has passed since the first
    /// deferral of the current run of deferrals, the next request is forced through as
    /// <see cref="Verdict.ProceedDeferralLimit"/>. Must be positive.
    /// </summary>
    /// <remarks>
    /// Measured on the coordinator's <see cref="TimeProvider"/>, per activity, and re-armed when a
    /// pass completes. Takes precedence over <see cref="MaxConsecutiveDeferrals"/>. A refusal behind a
    /// higher-ranked activity counts toward it (#2287), and when the backlog reading carries
    /// <see cref="ServiceBacklog.HousekeepingDeferrals"/> it is measured from the earlier of the stored
    /// first deferral and this process's own, so it survives a restart (#2288).
    /// </remarks>
    /// <docs>operations/workers/housekeeping-arbitration#tick-idle-gate-and-forced-ceiling</docs>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs:AShortTick_DoesNotForceTheSweepBeforeMaxDeferralAsync</tests>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs:TheSweepIsNotForcedOneMomentBeforeMaxDeferral_AndIsForcedAtItAsync</tests>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs:ConfiguredMaxDeferral_ReachesTheCoordinator_OnTheRegisteredClockAsync</tests>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingPersistedDeferralTests.cs:AfterARestart_TheCeilingRunsFromTheStoredFirstDeferralAsync</tests>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingPersistedDeferralTests.cs:TheEarlierOfTheStoredAndTheInMemoryFirstDeferral_GovernsAsync</tests>
    public TimeSpan MaxDeferral {
      get => _maxDeferral;
      set {
        _maxDeferral = value;
        _maxDeferralSet = true;
      }
    }

    /// <summary>Whether the legacy count, rather than <see cref="MaxDeferral"/>, decides the forced pass.</summary>
    internal bool CeilingIsCount => _maxConsecutiveDeferralsSet && !_maxDeferralSet;

    /// <summary>
    /// How long the service must read settled CONTINUOUSLY before a sweep is admitted (default two
    /// minutes). Zero admits on the first settled reading, which is the pre-cooldown behavior.
    /// </summary>
    /// <remarks>
    /// Settledness is a sample, and a sample is not a state. A pipeline working through a bulk load
    /// empties its work tables between bursts, so an instant reading of zero says only "nothing is
    /// queued right now" — and cleanup admitted on that reading starts a sweep of tens of seconds
    /// just as the next burst lands, which is the case the gate exists to avoid. Requiring the
    /// reading to hold for a dwell distinguishes a trough from an ending.
    /// </remarks>
    public TimeSpan SettledCooldown { get; set; } = TimeSpan.FromMinutes(2);
  }

  /// <summary>The outcome of one admission request.</summary>
  /// <param name="Granted">Whether the activity may start.</param>
  /// <param name="Reason">Why, for logs and metrics.</param>
  public readonly record struct Decision(bool Granted, Verdict Reason) {
    /// <summary>
    /// The first deferral of a run of deferrals, for the caller to record in the service's store
    /// (<see cref="IWorkCoordinator.RecordHousekeepingDeferralAsync"/>); null when there is nothing new to record (#2288).
    /// </summary>
    /// <remarks>
    /// Reported only for a refusal judged on a backlog that carried <see cref="ServiceBacklog.HousekeepingDeferrals"/>
    /// without this budget: the store already holding it, or not holding the figure at all, leaves nothing to write.
    /// </remarks>
    /// <docs>operations/workers/housekeeping-arbitration#the-ceiling-survives-a-restart</docs>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingPersistedDeferralTests.cs:TheFirstDeferral_IsReportedForTheStore_AndOnlyOnceItHoldsNoneAsync</tests>
    public DeferralRecord? DeferralToRecord { get; init; }

    /// <summary>
    /// The budget whose stored first deferral the caller clears once the granted pass has ended
    /// (<see cref="IWorkCoordinator.ClearHousekeepingDeferralAsync"/>); null when the store held none (#2288).
    /// </summary>
    /// <docs>operations/workers/housekeeping-arbitration#the-ceiling-survives-a-restart</docs>
    /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingPersistedDeferralTests.cs:AGrantWhileTheStoreHoldsTheBudget_AsksForItToBeClearedOnceThePassEndsAsync</tests>
    public string? DeferralToClear { get; init; }
  }

  /// <summary>When a housekeeping deferral budget was first deferred, for the service's store (#2288).</summary>
  /// <param name="BudgetKey">
  /// The budget: <c>maintenance</c>, <c>dead-letter-recovery</c>, or <c>integrity:&lt;requester&gt;</c>. A stored key, so
  /// renaming one orphans the rows already written under it.
  /// </param>
  /// <param name="FirstDeferredAt">The first deferral of the current run of deferrals.</param>
  /// <docs>operations/workers/housekeeping-arbitration#the-ceiling-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingPersistedDeferralTests.cs:EachIntegrityRequester_HasItsOwnStoredBudgetAsync</tests>
  public readonly record struct DeferralRecord(string BudgetKey, DateTimeOffset FirstDeferredAt);

  private readonly Settings _settings;
  private readonly TimeProvider _timeProvider;
  private readonly Observability.HousekeepingMetrics? _metrics;
  private readonly Lock _gate = new();
  private bool _dlqRunning;
  private bool _integrityRunning;
  private bool _maintenanceRunning;
  private readonly DeferralBudget _maintenanceDeferrals = new();
  private readonly DeferralBudget _recoveryDeferrals = new();
  // One budget per integrity requester (#2001). The requesters share one slot; with one shared
  // budget, whichever asked first after the ceiling would take the forced pass and re-arm the
  // ceiling for all of them, starving a requester on a slower tick for as long as the load lasts.
  private readonly Dictionary<string, DeferralBudget> _integrityDeferrals = new(StringComparer.Ordinal);
  private string? _integrityHolder;
  // When each held slot was taken, for how long the run lasted (#3341): written with its running flag, read when it clears.
  private long _dlqStarted;
  private long _integrityStarted;
  private long _maintenanceStarted;

  // One activity's run of consecutive deferrals: how many, and when the first one happened. Both
  // re-arm only when a pass of that activity actually completes.
  private sealed class DeferralBudget {
    public int Count { get; set; }
    public DateTimeOffset? FirstDeferredAt { get; set; }

    public void Reset() {
      Count = 0;
      FirstDeferredAt = null;
    }
  }

  // When the service most recently STARTED reading settled, or null while it reads unsettled. Every
  // unsettled reading clears it, so the dwell measures an unbroken run of settled readings rather
  // than the time since the first one ever seen.
  private DateTimeOffset? _settledSince;

  // The LOOSER reading, kept for the idle band: whether the last measurement showed no work anyone
  // waits for, with the idle band itself excluded. Separate from _settledSince, which is the
  // quiescent dwell that gates sweeps -- the band must be admitted while it still holds rows, and
  // the dwell by construction never is.
  private bool _serviceReadsSettled;
  private DateTimeOffset? _serviceSettledReadAt;

  /// <summary>
  /// Initializes a new instance of the <see cref="HousekeepingCoordinator"/> class with default
  /// tuning. This is the constructor container registration uses; a host wanting different tuning
  /// registers its own instance, which the framework's TryAdd defers to.
  /// </summary>
  public HousekeepingCoordinator() : this(new Settings()) { }

  /// <summary>Initializes a new instance with metrics.</summary>
  /// <param name="settings">Tuning.</param>
  /// <param name="metrics">Optional observability; null records nothing.</param>
  public HousekeepingCoordinator(Settings settings, Observability.HousekeepingMetrics? metrics)
    : this(settings, metrics, timeProvider: null) { }

  /// <summary>
  /// Initializes a new instance with metrics and the clock the settled dwell and the deferral
  /// ceiling are measured on. This is the constructor container registration uses.
  /// </summary>
  /// <param name="settings">Tuning.</param>
  /// <param name="metrics">Optional observability; null records nothing.</param>
  /// <param name="timeProvider">The clock; null uses <see cref="TimeProvider.System"/>.</param>
  /// <docs>operations/workers/housekeeping-arbitration</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs:AForcedPassByTime_IsCountedAsADeferralLimitVerdictAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs:ConfiguredMaxDeferral_ReachesTheCoordinator_OnTheRegisteredClockAsync</tests>
  public HousekeepingCoordinator(Settings settings, Observability.HousekeepingMetrics? metrics, TimeProvider? timeProvider)
    : this(settings, timeProvider ?? TimeProvider.System) {
    _metrics = metrics;
  }

  /// <summary>Initializes a new instance of the <see cref="HousekeepingCoordinator"/> class.</summary>
  /// <param name="settings">Tuning; defaults are production-safe.</param>
  public HousekeepingCoordinator(Settings settings) : this(settings, TimeProvider.System) { }

  /// <summary>Initializes a new instance with an explicit clock.</summary>
  /// <param name="settings">Tuning; defaults are production-safe.</param>
  /// <param name="timeProvider">The clock the settled dwell is measured on.</param>
  public HousekeepingCoordinator(Settings settings, TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(settings);
    ArgumentNullException.ThrowIfNull(timeProvider);
    _settings = settings;
    _timeProvider = timeProvider;
  }

  /// <summary>
  /// Records a settledness reading without asking to start anything, so the dwell is measured from
  /// readings taken between sweeps rather than only the one taken when a sweep is due.
  /// </summary>
  /// <param name="backlog">The reading, or null when the backend could not report one.</param>
  /// <remarks>
  /// A gate that samples only when it wants to run cannot tell a trough from an ending: its
  /// resolution is its own interval. Any worker holding a fresh reading can feed it here.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingCooldownTests.cs</tests>
  public void Observe(ServiceBacklog? backlog) {
    lock (_gate) {
      _trackSettled(backlog);
    }
  }

  // Caller holds _gate. Null (unmeasured) does not clear the dwell: a reading that could not be
  // taken is not evidence of work, and treating it as one would let a flaky probe starve cleanup.
  private void _trackSettled(ServiceBacklog? backlog) {
    if (backlog is null) {
      return;
    }
    // Apart from the framework's steady-state integrity traffic (#2263), as the dwell below is (#2253): with stream
    // integrity on, a checkpoint or its redelivery chatter is a row for a moment every half minute, and counted as work it
    // kept a service with nothing else to do from ever draining its idle band.
    _serviceReadsSettled = backlog.IsSettledApartFromIntegrity;
    _serviceSettledReadAt = _timeProvider.GetUtcNow();
    // Quiescent, not merely settled (167). Settled is the signal that ADMITS the idle drain, so a
    // sweep gated on it would start at the moment the drain does and compete with it for the same
    // backends -- the very pile-up the gate exists to prevent. Maintenance is the one caller that
    // can afford to queue behind the idle band, because the deferral ceiling (MaxDeferral) already
    // bounds how long it will wait before forcing a pass through anyway.
    // Apart from the framework's steady-state integrity traffic (#2253): every peer's checkpoint, and the redelivery
    // chatter it sets off, is a background-band row for a moment whether or not the service has any work, and counted
    // as work it reset this dwell every half minute, so the sweep only ever ran as the forced pass. Integrity already
    // outranks maintenance through the slots below, so it need not also hold it back through the reading.
    if (!backlog.IsQuiescentApartFromIntegrity) {
      _settledSince = null;
      return;
    }
    _settledSince ??= _timeProvider.GetUtcNow();
  }

  // Caller holds _gate.
  private bool _cooldownElapsed() {
    if (_settings.SettledCooldown <= TimeSpan.Zero) {
      return true;
    }
    // Reached only for a quiescent reading, which _trackSettled recorded first under the same
    // lock (_tryBeginCore), so the dwell has started.
    return _timeProvider.GetUtcNow() - _settledSince!.Value >= _settings.SettledCooldown;
  }

  /// <summary>
  /// Whether the latest service-wide reading showed the service settled, provided that reading is
  /// no older than <paramref name="maxAge"/>. This is the signal that admits the idle band at full
  /// width.
  /// </summary>
  /// <param name="maxAge">
  /// How stale a reading may be and still be acted on. Readings arrive on the maintenance cadence,
  /// not the claim's, so an unbounded answer would drain the band at full width off a measurement
  /// taken before the load that is running now.
  /// </param>
  /// <remarks>
  /// Deliberately the looser settled reading and not the quiescent one: the band is admitted BECAUSE it still holds
  /// rows, so a signal that required them to be gone could never admit it. Read as
  /// <see cref="ServiceBacklog.IsSettledApartFromIntegrity"/>, so the framework's steady-state integrity traffic does not
  /// hold the band back (#2263); without that figure every row counts, as <see cref="ServiceBacklog.IsSettled"/>.
  /// </remarks>
  /// <docs>operations/workers/housekeeping-arbitration#what-counts-as-work</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingIntegrityTrafficTests.cs:IntegrityOnlyTraffic_AdmitsTheIdleDrainAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingIntegrityTrafficTests.cs:ApplicationWork_StillHoldsTheIdleDrainBackAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingIntegrityTrafficTests.cs:WithoutTheFigure_TheIdleDrainStillReadsEveryRowAsWorkAsync</tests>
  public bool ServiceReadsSettled(TimeSpan maxAge) {
    lock (_gate) {
      return _serviceReadsSettled
        && _serviceSettledReadAt is { } at
        && _timeProvider.GetUtcNow() - at <= maxAge;
    }
  }

  /// <summary>Requests permission to start <paramref name="activity"/>.</summary>
  /// <param name="activity">The housekeeping activity about to run.</param>
  /// <param name="backlog">
  /// Service-wide settledness from the shared store, or null when the backend cannot report it.
  /// </param>
  /// <returns>Whether to proceed, and why.</returns>
  public Decision TryBegin(Activity activity, ServiceBacklog? backlog) =>
    TryBegin(activity, backlog, requester: string.Empty);

  /// <summary>
  /// Requests permission to start <paramref name="activity"/> on behalf of <paramref name="requester"/>.
  /// </summary>
  /// <param name="activity">The housekeeping activity about to run.</param>
  /// <param name="backlog">
  /// Service-wide settledness from the shared store, or null when the backend cannot report it.
  /// </param>
  /// <param name="requester">
  /// Who is asking, for <see cref="Activity.Integrity"/>: each integrity requester spends and re-arms
  /// its own deferral budget, so one requester's forced pass never re-arms another's ceiling. Ignored
  /// for the other activities, which have one requester each.
  /// </param>
  /// <returns>Whether to proceed, and why.</returns>
  /// <docs>operations/workers/housekeeping-arbitration</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingIntegrityAdmissionTests.cs:Integrity_EachRequesterSpendsAndRearmsItsOwnBudgetAsync</tests>
  public Decision TryBegin(Activity activity, ServiceBacklog? backlog, string requester) {
    ArgumentNullException.ThrowIfNull(requester);
    var decision = _tryBeginCore(activity, backlog, requester);
    _metrics?.RecordDecision(activity, decision.Reason, decision.Granted);
    return decision;
  }

  private Decision _tryBeginCore(Activity activity, ServiceBacklog? backlog, string requester) {
    lock (_gate) {
      // Every reading feeds the dwell, including the ones that go on to be refused for an unrelated
      // reason: settledness is a property of the service, not of this admission request.
      _trackSettled(backlog);

      // Self-overlap is refused for every activity: a cycle must never race itself.
      var alreadyRunning = activity switch {
        Activity.DeadLetterRecovery => _dlqRunning,
        Activity.Integrity => _integrityRunning,
        _ => _maintenanceRunning,
      };
      if (alreadyRunning) {
        return new Decision(false, Verdict.AlreadyRunning);
      }

      // Ranked, not merely serialized: an activity yields only to a STRICTLY higher rank, so
      // recovery never waits behind integrity or cleanup, and integrity never waits behind cleanup.
      var budget = _budgetFor(activity, requester);
      var budgetKey = _budgetKey(activity, requester);
      // The store's first deferral (#2288), read with the backlog: the earlier of it and this process's own governs.
      var stored = backlog?.HousekeepingDeferrals;
      var storedAt = _storedFirstDeferral(stored, budgetKey);
      if (storedAt < (budget.FirstDeferredAt ?? DateTimeOffset.MaxValue)) {
        budget.FirstDeferredAt = storedAt;
      }

      var rank = _rank(activity);
      Decision decision;
      if ((_dlqRunning && rank > _rank(Activity.DeadLetterRecovery))
          || (_integrityRunning && rank > _rank(Activity.Integrity))) {
        // Time held back behind a higher rank is time held back (#2287): the refusal spends this activity's budget, so a
        // long integrity audit cannot keep cleanup waiting past its ceiling. The rank still wins while the slot is held;
        // the ceiling only decides that the first ask to find it free is forced through.
        _ = _spend(budget);
        decision = new Decision(false, Verdict.HigherPriorityRunning);
      } else {
        // Recovery, integrity and cleanup ask the same question of the service and differ only in
        // which budget they spend and which slot they take, so they share one admission rule rather
        // than copies of it that can drift.
        decision = _admitWhenQuiet(backlog, budget);
        if (decision.Granted) {
          _claim(activity, requester);
        }
      }
      return stored is null ? decision : _withStoreChange(decision, budgetKey, budget, storedAt);
    }
  }

  // The stored key of a budget (#2288). A persisted contract: renaming one orphans the rows already written under it.
  private static string _budgetKey(Activity activity, string requester) => activity switch {
    Activity.DeadLetterRecovery => "dead-letter-recovery",
    Activity.Integrity => "integrity:" + requester,
    _ => "maintenance",
  };

  private static DateTimeOffset? _storedFirstDeferral(IReadOnlyDictionary<string, DateTimeOffset>? stored, string budgetKey) =>
    stored is not null && stored.TryGetValue(budgetKey, out var at) ? at : null;

  // What the caller changes in the store after a decision judged on a reading that carried the figure (#2288): a refusal
  // while the store held no first deferral records this process's; a grant while it held one clears it once the pass
  // ends. Every refusal reaching here has spent the budget, so its first deferral is set.
  private static Decision _withStoreChange(Decision decision, string budgetKey, DeferralBudget budget, DateTimeOffset? storedAt) {
    if (storedAt is not null) {
      return decision.Granted ? decision with { DeferralToClear = budgetKey } : decision;
    }
    return decision.Granted
      ? decision
      : decision with { DeferralToRecord = new DeferralRecord(budgetKey, budget.FirstDeferredAt!.Value) };
  }

  // Caller holds _gate. The budget an ask spends: one per activity, and one per requester for integrity (#2001), because
  // the integrity requesters share one slot and one shared budget would let whichever asked first after the ceiling take
  // the forced pass and re-arm the ceiling for all of them.
  private DeferralBudget _budgetFor(Activity activity, string requester) {
    if (activity == Activity.DeadLetterRecovery) {
      return _recoveryDeferrals;
    }
    if (activity == Activity.Maintenance) {
      return _maintenanceDeferrals;
    }
    if (!_integrityDeferrals.TryGetValue(requester, out var budget)) {
      budget = new DeferralBudget();
      _integrityDeferrals[requester] = budget;
    }
    return budget;
  }

  // Caller holds _gate. Takes the slot for an admitted activity.
  private void _claim(Activity activity, string requester) {
    var started = _timeProvider.GetTimestamp();
    if (activity == Activity.DeadLetterRecovery) {
      _dlqRunning = true;
      _dlqStarted = started;
    } else if (activity == Activity.Integrity) {
      _integrityRunning = true;
      _integrityHolder = requester;
      _integrityStarted = started;
    } else {
      _maintenanceRunning = true;
      _maintenanceStarted = started;
    }
  }

  // Caller holds _gate. Records one deferral against the budget; true when that deferral reaches the ceiling.
  private bool _spend(DeferralBudget deferrals) {
    var now = _timeProvider.GetUtcNow();
    deferrals.Count++;
    var firstDeferredAt = deferrals.FirstDeferredAt ??= now;
    return _settings.CeilingIsCount
      ? deferrals.Count > _settings.MaxConsecutiveDeferrals
      : now - firstDeferredAt >= _settings.MaxDeferral;
  }

  /// <summary>
  /// The settledness rule every deferrable activity applies, over the caller's own deferral budget.
  /// Decides only whether to admit; the caller claims its own slot.
  /// </summary>
  /// <remarks>
  /// Unmeasured proceeds: a gate that cannot measure must never silently disable what it gates.
  /// Busy and cooling-down both spend the budget, so a service that alternates between working and
  /// brief troughs still reaches its forced pass instead of deferring forever — observed once as
  /// 20,000 due dead letters behind a service whose backlog never touched zero. The forced pass is
  /// reported distinctly, because "this service never went quiet" is worth an operator's attention
  /// on its own. The budget re-arms on End, so this is a trickle under load, never an open gate.
  /// The ceiling is <see cref="Settings.MaxDeferral"/> measured from the first deferral, or the
  /// legacy count when only that is configured (see <see cref="Settings"/> for the precedence).
  /// </remarks>
  private Decision _admitWhenQuiet(ServiceBacklog? backlog, DeferralBudget deferrals) {
    if (backlog is null) {
      return new Decision(true, Verdict.ProceedUnmeasured);
    }

    Verdict reason;
    // IsQuiescent is what IsSettled meant before 167 -- every count at zero, the idle band
    // included. Sweeps keep that meaning exactly; only the idle drain itself runs on the looser
    // signal, or it could never be admitted. The framework's steady-state integrity traffic is not
    // counted (#2253; see _trackSettled).
    if (!backlog.IsQuiescentApartFromIntegrity) {
      reason = Verdict.ServiceBusy;
    } else if (!_cooldownElapsed()) {
      reason = Verdict.ServiceCoolingDown;
    } else {
      return new Decision(true, Verdict.Proceed);
    }

    return _spend(deferrals)
      ? new Decision(true, Verdict.ProceedDeferralLimit)
      : new Decision(false, reason);
  }

  /// <summary>
  /// Claims the slot for integrity work for the lifetime of the returned scope, without a
  /// settledness reading.
  /// </summary>
  /// <remarks>
  /// Exclusion only exists if the higher-priority activity actually announces itself, and a manual
  /// begin/end pair around a cycle that can throw is a slot leak waiting to happen — a leaked slot
  /// disables the cleanup sweep for the life of the process. Disposing a REFUSED scope is a no-op,
  /// so a second concurrent cycle cannot hand away the slot the first one still holds.
  /// <para>
  /// It passes no reading, so it is admitted as <see cref="Verdict.ProceedUnmeasured"/> whenever the
  /// slot is free: it is a hold, not an admission. Since #2001 the idle gate is asked by the caller
  /// that schedules integrity work (the integrity delivery drain, the audit, the repair drain), and a
  /// receptor invoked inside that drain finds the slot already held, so its scope is refused and its
  /// dispose a no-op.
  /// </para>
  /// </remarks>
  /// <returns>A scope that releases the slot on dispose.</returns>
  public IntegrityScope BeginIntegrityScope() {
    var decision = TryBegin(Activity.Integrity, backlog: null);
    return new IntegrityScope(this, decision.Granted);
  }

  /// <summary>A scoped hold on the integrity slot.</summary>
  public readonly struct IntegrityScope : IDisposable, IEquatable<IntegrityScope> {
    private readonly HousekeepingCoordinator? _owner;

    internal IntegrityScope(HousekeepingCoordinator owner, bool granted) {
      _owner = granted ? owner : null;
      Granted = granted;
    }

    /// <summary>Whether this caller actually took the slot.</summary>
    public bool Granted { get; }

    /// <summary>Releases the slot, if this scope holds it.</summary>
    public void Dispose() => _owner?.End(Activity.Integrity);

    /// <inheritdoc />
    public bool Equals(IntegrityScope other) => ReferenceEquals(_owner, other._owner) && Granted == other.Granted;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is IntegrityScope other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_owner, Granted);

    /// <summary>Equality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when equal.</returns>
    public static bool operator ==(IntegrityScope left, IntegrityScope right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when not equal.</returns>
    public static bool operator !=(IntegrityScope left, IntegrityScope right) => !left.Equals(right);
  }

  /// <summary>Releases the slot held by <paramref name="activity"/>.</summary>
  /// <remarks>
  /// Releasing an activity that never started is harmless and must not hand away another
  /// activity's slot — a stray release cancelling someone else's exclusion would reintroduce the
  /// overlap this type exists to prevent.
  /// </remarks>
  /// <param name="activity">The activity that has finished.</param>
  /// <docs>operations/workers/housekeeping-arbitration#when-each-activity-ran-and-for-how-long</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/HousekeepingMetricsTests.cs:AStrayRelease_RecordsNoRun_AndDoesNotLowerTheRunningGaugeAsync</tests>
  public void End(Activity activity) {
    long started;
    var requester = string.Empty;
    lock (_gate) {
      if (activity == Activity.DeadLetterRecovery) {
        // Mirror of maintenance below: only a recovery pass that actually ran re-arms the budget, so
        // the forced-through branch cannot re-open every cycle on a service that stays busy.
        if (!_dlqRunning) {
          return;
        }
        _dlqRunning = false;
        started = _dlqStarted;
        _recoveryDeferrals.Reset();
      } else if (activity == Activity.Integrity) {
        // As for maintenance: only a pass that actually ran re-arms its requester's ceiling, so a
        // stray release cannot re-open the forced-through branch every cycle.
        if (!_integrityRunning) {
          return;
        }
        _integrityRunning = false;
        started = _integrityStarted;
        requester = _integrityHolder!;
        _integrityDeferrals[requester].Reset();
        _integrityHolder = null;
      } else {
        // Reset only on a sweep that actually ran. Resetting on a stray release would let the
        // forced-through branch re-arm every cycle, which is the un-gated behavior it bounds.
        if (!_maintenanceRunning) {
          return;
        }
        _maintenanceRunning = false;
        started = _maintenanceStarted;
        _maintenanceDeferrals.Reset();
      }
    }
    // Only a run that held the slot is recorded (#3341): a stray release would push the running gauge below zero.
    _metrics?.RecordEnd(activity);
    _metrics?.RecordRun(activity, _timeProvider.GetElapsedTime(started), requester);
  }
}
