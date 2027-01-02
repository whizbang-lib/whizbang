// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Sagas;

/// <summary>
/// App-level configuration for <c>Whizbang.Sagas</c>. Applied at
/// container build via <c>AddWhizbangSagas(opts => …)</c>; all sagas in
/// the process pick up the configured values uniformly.
/// </summary>
/// <remarks>
/// <para>
/// The per-item stream namespace is the only setting that <em>must</em>
/// be configured before any saga operation runs — changing it later
/// re-derives every per-item stream id and orphans existing projection
/// rows. Configure once at startup, never at runtime.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/completion-orchestration</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaServiceCollectionExtensionsTests.cs:AddWhizbangSagas_RegistersSagaOptionsAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:StallLimit_RunIsStalledNotFinalAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:NextDelay_ClampedAtMaxAsync</tests>
public sealed class SagaOptions {

  /// <summary>
  /// Namespace UUID used by <see cref="SagaItemStreams.Of(Guid, string)"/>
  /// (the no-namespace-passed overload) and by every framework call that
  /// derives per-item stream ids by default. Fresh consumers leave this
  /// at the Whizbang default; consumers with pre-existing per-item
  /// streams derived from a different namespace set this to their
  /// historical value so existing rows keep resolving.
  /// </summary>
  public Guid PerItemStreamNamespace { get; set; } = SagaItemStreams.DefaultNamespace;

  /// <summary>
  /// True for the options a container's <c>AddWhizbangSagas</c> registered, which are that host's own. A saga service
  /// given these options derives per-item stream ids under their namespace rather than the process-wide one (#1888).
  /// </summary>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaItemStreamIdDeriverTests.cs:For_OptionsAContainerRegistered_DeriveUnderThoseOptionsAsync</tests>
  internal bool RegisteredWithHost { get; set; }

  /// <summary>
  /// Floor for the watchdog tick's next-fire delay. The adaptive scheduler
  /// in <c>BaseSagaService.TryRecoverViaWatchdogTickAsync</c> clamps the
  /// computed delay against this minimum so a very high observed completion
  /// rate (e.g. a burst of in-flight items completing between ticks) can't
  /// trigger a tight re-arm loop.
  /// </summary>
  public TimeSpan MinWatchdogDelay { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// Ceiling for the watchdog tick's next-fire delay. The adaptive scheduler
  /// clamps the computed delay against this maximum so a stalled saga still
  /// gets re-checked on a finite cadence and a near-zero completion rate
  /// (one trailing item taking minutes) doesn't push the next tick far into
  /// the future.
  /// </summary>
  public TimeSpan MaxWatchdogDelay { get; set; } = TimeSpan.FromMinutes(30);

  /// <summary>
  /// Extra slack added on top of the ETA-based next-tick delay when progress
  /// has been observed since the previous tick. The ETA is computed as
  /// <c>remaining_items / observed_rate</c>; without this margin the tick
  /// would fire at the projected completion moment and almost always still
  /// see one or two items in flight. Defaults to 30s — short enough that
  /// stuck sagas surface quickly, long enough that healthy sagas finish by
  /// the next tick.
  /// </summary>
  public TimeSpan WatchdogSafetyMargin { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// Number of consecutive ticks observing zero progress (no new terminal
  /// events since the previous tick) before the framework abandons the saga
  /// and emits <see cref="SagaCompletionStalledEvent"/>. Progress between
  /// ticks resets the counter — slow sagas don't trigger abandon, only stuck
  /// ones do. Defaults to 4 stalls; combined with the multiplier the abandon
  /// horizon lands ~30 minutes past the last observed progress.
  /// </summary>
  public int MaxConsecutiveStalls { get; set; } = 4;

  /// <summary>
  /// Exponential factor applied to the next-tick delay when the previous
  /// tick observed zero progress. Each stalled tick widens the next interval
  /// by <c>MinWatchdogDelay * Multiplier^stallCount</c>, then the result is
  /// clamped against <see cref="MaxWatchdogDelay"/>. Defaults to 2 — doubling
  /// (30s → 60s → 120s → 240s → 480s) before the ceiling kicks in.
  /// </summary>
  public double StallBackoffMultiplier { get; set; } = 2.0;

  /// <summary>
  /// How long a saga with no tick coming must go without any change, to itself or any of its items,
  /// before the stranded-saga sweep arms a tick for it.
  /// </summary>
  /// <remarks>
  /// Covers the one moment the pending-wake check cannot see: a tick on the transport, between the
  /// outbox that sent it and the inbox that will receive it. A saga that changed this recently is
  /// either moving or has a tick in flight; either way it needs nothing. Defaults to five minutes.
  /// </remarks>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  public TimeSpan StrandedSagaIdleGuard { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>
  /// How often the stranded-saga sweep arms another tick for a saga that stays stranded. Counted in
  /// whole intervals of stillness since the saga's last change: a saga idle for k intervals is owed
  /// its (k+1)th tick, one per interval however many instances sweep it.
  /// </summary>
  /// <remarks>
  /// The sweep's claim records that a tick was published, not that it was handled. Without a re-arm
  /// interval a stranded saga, which by definition does not change, kept one claim forever, and a
  /// single lost tick was its last. A saga with a tick still waiting in an outbox or inbox is never
  /// re-armed, whatever the interval, and neither is an abandoned one: the tick that abandons a saga
  /// claims its abandonment, and the sweep leaves a saga holding that claim alone. Defaults to one
  /// hour; must be positive.
  /// </remarks>
  /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_TickLostAndSagaStillStranded_IsReArmedAfterTheInterval_NotBeforeAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Options_RearmInterval_DefaultsToAnHour_AndMustBePositiveAsync</tests>
  public TimeSpan StrandedSagaRearmInterval {
    get => _strandedSagaRearmInterval;
    set {
      ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
      _strandedSagaRearmInterval = value;
    }
  }

  private TimeSpan _strandedSagaRearmInterval = TimeSpan.FromHours(1);

  /// <summary>The clock the stranded-saga sweep reads; replaced only by tests.</summary>
  internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

  /// <summary>
  /// The lock engine a saga's <c>[HoldsLock]</c> declarations use (#1390); set from the container when the options first
  /// resolve, or by tests.
  /// </summary>
  internal Whizbang.Core.Locks.NamedLocks? Locks { get; set; }

  private int _closingSummaryFailureLimit = 1000;

  /// <summary>
  /// The most failed items a run's <see cref="SagaClosedEvent"/> names, each by identifier and error
  /// message; any beyond it are counted in <see cref="SagaClosedEvent.FailuresOmitted"/>. Default 1,000.
  /// </summary>
  /// <remarks>
  /// Keeps one event's body bounded for a run with mass failures. Bound from
  /// <c>Whizbang:Sagas:ClosingSummaryFailureLimit</c>.
  /// </remarks>
  /// <exception cref="ArgumentOutOfRangeException">Set to zero or less.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:ClosingEvent_MoreFailuresThanTheLimit_CarriesTheLimitAndTheRestCountAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaOptionsConfigurationBindingTests.cs:ClosingSummaryFailureLimit_DefaultsTo1000_AndMustBePositiveAsync</tests>
  public int ClosingSummaryFailureLimit {
    get => _closingSummaryFailureLimit;
    set {
      ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
      _closingSummaryFailureLimit = value;
    }
  }

  private TimeSpan _runStateCacheTtl = TimeSpan.FromSeconds(2);

  /// <summary>
  /// How long the refusal gate trusts an answer that a run is open before it reads the run's claims again. A final
  /// or closed answer is kept for good, since finality never reverts. Default 2 seconds.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Every call that would add work to a run (an item starting or finishing, a reset, a dispatch record, a re-drive)
  /// first asks whether the run is final or closed, in one read of its finality and closed claims. Caching the open
  /// answer keeps that to about one read per run per instance per interval rather than one per item: a run of 10,000
  /// items at 1,000 items a second costs each instance about one read every 2 seconds.
  /// </para>
  /// <para>
  /// The cost is the window: an instance can start an item up to this long after another instance canceled the run.
  /// That item's terminal update is refused, as for an item already in flight at the cancel. Zero reads the claims on
  /// every call. Bound from <c>Whizbang:Sagas:RunStateCacheTtl</c>.
  /// </para>
  /// </remarks>
  /// <exception cref="ArgumentOutOfRangeException">Set to a negative duration.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#refusing-new-work</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:GateRead_OpenRun_IsCachedForTheTtl_FinalRunForGoodAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaOptionsConfigurationBindingTests.cs:RunStateCacheTtl_DefaultsToTwoSeconds_AndMustNotBeNegativeAsync</tests>
  public TimeSpan RunStateCacheTtl {
    get => _runStateCacheTtl;
    set {
      ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
      _runStateCacheTtl = value;
    }
  }

  private TimeSpan _canceledRunQuietPeriod = TimeSpan.FromSeconds(30);

  /// <summary>
  /// How long a canceled run's items must be still before its books close. Default 30 seconds.
  /// </summary>
  /// <remarks>
  /// A cancel decides the run's ending and signals its rollback at once, then arms a watchdog tick this long ahead. A
  /// tick that finds item activity inside the period looks again a period after it; one that finds none closes the
  /// run. Zero closes at the first tick. Bound from <c>Whizbang:Sagas:CanceledRunQuietPeriod</c>.
  /// </remarks>
  /// <exception cref="ArgumentOutOfRangeException">Set to a negative duration.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaOptionsConfigurationBindingTests.cs:CanceledRunQuietPeriod_DefaultsToThirtySeconds_AndMustNotBeNegativeAsync</tests>
  public TimeSpan CanceledRunQuietPeriod {
    get => _canceledRunQuietPeriod;
    set {
      ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
      _canceledRunQuietPeriod = value;
    }
  }

  private readonly ConcurrentDictionary<string, TimeSpan> _declaredAbandonAfter = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, TimeSpan> _configuredAbandonAfter = new(StringComparer.Ordinal);

  /// <summary>
  /// How long a run of <paramref name="sagaName"/> may go without an outcome before it is abandoned, or
  /// <see langword="null"/> when nothing declares it.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The one place the effective value is read. <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:AbandonAfter</c> wins when it
  /// is set, so an environment can shorten or lengthen it (a test environment may want minutes); then the timeframe
  /// this host declared for a hand-written saga service (<c>AddSagaService</c>); then the saga's <c>[Saga]</c>
  /// declaration (<see cref="SagaAbandonRegistry"/>). Configuration never replaces the declaration: a saga without one
  /// still fails the build, and a hand-written service without one is refused at registration.
  /// </para>
  /// <para>
  /// A run whose saga has no timeframe here arms no deadline. That is only possible for a service built outside the
  /// host's registration, since the host refuses to start with a registered saga service that has none.
  /// </para>
  /// </remarks>
  /// <param name="sagaName">The saga's name.</param>
  /// <returns>The timeframe, or <see langword="null"/>.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:ConfiguredAbandonAfter_OverridesTheDeclarationAsync</tests>
  public TimeSpan? AbandonAfterFor(string sagaName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    if (_configuredAbandonAfter.TryGetValue(sagaName, out var configured)) {
      return configured;
    }
    return _declaredAbandonAfter.TryGetValue(sagaName, out var declared) ? declared : SagaAbandonRegistry.For(sagaName);
  }

  /// <summary>
  /// Every saga this host knows a timeframe for, from its declarations, its configuration and the generated registry: the
  /// sagas whose closed runs the stranded-saga sweep may reclaim (#3077).
  /// </summary>
  internal IReadOnlyList<string> KnownSagaNames() =>
    [.. _declaredAbandonAfter.Keys.Concat(_configuredAbandonAfter.Keys).Concat(SagaAbandonRegistry.Names).Distinct(StringComparer.Ordinal)];

  /// <summary>Records the timeframe this host declared for a hand-written saga service; the first declaration stands.</summary>
  internal void DeclareAbandonAfter(string sagaName, TimeSpan abandonAfter) => _declaredAbandonAfter.TryAdd(sagaName, abandonAfter);

  /// <summary>Records the timeframe configuration sets for a saga, which wins over its declaration.</summary>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="abandonAfter"/> is zero or negative.</exception>
  internal void ConfigureAbandonAfter(string sagaName, TimeSpan abandonAfter) {
    if (abandonAfter <= TimeSpan.Zero) {
      throw new ArgumentOutOfRangeException(
        nameof(abandonAfter), abandonAfter, $"Whizbang:Sagas:Types:{sagaName}:AbandonAfter must be greater than zero.");
    }
    _configuredAbandonAfter[sagaName] = abandonAfter;
  }

  /// <summary>The saga metrics of the host these options belong to, when it has them.</summary>
  internal Observability.SagaMetrics? Metrics { get; set; }

  /// <summary>What the refusal gate last learned about each run, shared by every saga service given these options.</summary>
  internal SagaRunStateCache RunStateCache { get; } = new();

  private TimeSpan _claimRetention = TimeSpan.FromDays(7);

  /// <summary>
  /// How long a saga's spent claims are kept before the maintenance cycle prunes them.
  /// </summary>
  /// <remarks>
  /// Pruned: the stranded-saga sweep's claims, dead once their interval has passed, and the completion
  /// and continuation claims, which exist only once the saga has completed. Kept: the abandonment
  /// claim, the record that stops the sweep re-arming an abandoned saga, which goes only when an
  /// operator re-drives it. Past the window a completion claim no longer dedups a very late second
  /// completion attempt; the saga projection's completion flag still ends the watchdog's. Defaults to
  /// seven days; must be positive.
  /// </remarks>
  /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
  /// <docs>fundamentals/sagas/completion-orchestration#claim-retention</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/SagaClaimPruneStepTests.cs:Run_UsesTheConfiguredRetentionAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/SagaClaimPruneStepTests.cs:Options_ClaimRetention_MustBePositiveAsync</tests>
  public TimeSpan ClaimRetention {
    get => _claimRetention;
    set {
      ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
      _claimRetention = value;
    }
  }

  private TimeSpan _closedRunReclaimGrace = TimeSpan.FromDays(7);

  /// <summary>
  /// How long a run's books must have been closed before its progress is reclaimed: the grace, measured from the run's
  /// closed claim on the database clock. Defaults to seven days; must not be negative.
  /// <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:ReclaimGrace</c> overrides it per saga.
  /// </summary>
  /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Options_ReclaimSettings_RefuseValuesOutOfRangeAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Close_SchedulesTheReclaimForTheEndOfTheGraceAsync</tests>
  public TimeSpan ClosedRunReclaimGrace {
    get => _closedRunReclaimGrace;
    set {
      ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
      _closedRunReclaimGrace = value;
    }
  }

  private int _reclaimBatchSize = 100;

  /// <summary>
  /// How many item streams one reclaim call removes, each call a transaction of its own. Defaults to 100, the stream
  /// purge's batch; must be positive.
  /// </summary>
  /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_PerItemStreams_GoesInBatches_TheLastCarryingTheSagaStreamAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Options_ReclaimSettings_RefuseValuesOutOfRangeAsync</tests>
  public int ReclaimBatchSize {
    get => _reclaimBatchSize;
    set {
      ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
      _reclaimBatchSize = value;
    }
  }

  /// <summary>The configuration key of <see cref="ClosedRunReclaimMaxDuration"/>, named when a value is refused.</summary>
  internal const string CLOSED_RUN_RECLAIM_MAX_DURATION_KEY = "Whizbang:Sagas:ClosedRunReclaimMaxDuration";

  private TimeSpan _closedRunReclaimMaxDuration = TimeSpan.FromHours(4);

  /// <summary>
  /// The longest one delivery of a closed run's reclaim trigger may run (#3427). The reclaim removes every item stream
  /// of the run inside that one delivery, <see cref="ReclaimBatchSize"/> streams per call, so the router that receives
  /// the trigger is registered as long-running with this maximum: the trigger's inbox row keeps its lease for that
  /// long, and at the maximum the reclaim is canceled and the trigger retried. A retry finds the batches already
  /// removed and goes on from there. Defaults to four hours; must be positive, since a maximum cannot be turned off.
  /// Read when the router is registered, at startup.
  /// </summary>
  /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Options_ClosedRunReclaimMaxDuration_DefaultsToFourHours_AndMustBePositiveAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Configuration_ClosedRunReclaimMaxDurationOfZero_IsRefusedNamingItsKeyAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:Registrar_DeclaresTheReclaimRouterLongRunning_AndNoOtherAsync</tests>
  public TimeSpan ClosedRunReclaimMaxDuration {
    get => _closedRunReclaimMaxDuration;
    set {
      if (value <= TimeSpan.Zero) {
        throw new ArgumentOutOfRangeException(
          nameof(value), value, $"{CLOSED_RUN_RECLAIM_MAX_DURATION_KEY} must be a positive duration: a reclaim's maximum cannot be zero, negative or turned off.");
      }
      _closedRunReclaimMaxDuration = value;
    }
  }

  /// <summary>
  /// How long a reclaim that a guard of the removal deferred (unprocessed work, a hold, debug mode) waits before it tries
  /// again: the maintenance worker's <c>DestructionRetryBackoffSeconds</c> when the host registers it, otherwise 300
  /// seconds.
  /// </summary>
  internal TimeSpan ReclaimRetryBackoff { get; set; } = TimeSpan.FromSeconds(300);

  private readonly ConcurrentDictionary<string, TimeSpan> _configuredReclaimGrace = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, SagaProgressDisposition> _configuredProgress = new(StringComparer.Ordinal);

  /// <summary>The reclaim grace of a saga: its configured grace, otherwise <see cref="ClosedRunReclaimGrace"/>.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Configuration_PerSagaGraceAndDisposition_WinOverTheDeclarationAsync</tests>
  public TimeSpan ReclaimGraceFor(string sagaName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return _configuredReclaimGrace.TryGetValue(sagaName, out var grace) ? grace : ClosedRunReclaimGrace;
  }

  /// <summary>
  /// What happens to a saga's closed runs' progress: its configured disposition, otherwise what its <c>[Saga]</c>
  /// declared, otherwise <see cref="SagaProgressDisposition.Delete"/>.
  /// </summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Configuration_PerSagaGraceAndDisposition_WinOverTheDeclarationAsync</tests>
  public SagaProgressDisposition ProgressDispositionFor(string sagaName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    if (_configuredProgress.TryGetValue(sagaName, out var configured)) {
      return configured;
    }
    return SagaProgressRegistry.For(sagaName) ?? SagaProgressDisposition.Delete;
  }

  /// <summary>Sets a saga's reclaim grace from <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:ReclaimGrace</c>.</summary>
  internal void ConfigureReclaimGrace(string sagaName, TimeSpan grace) {
    if (grace < TimeSpan.Zero) {
      throw new ArgumentOutOfRangeException(
        nameof(grace), grace, $"Whizbang:Sagas:Types:{sagaName}:ReclaimGrace must not be negative.");
    }
    _configuredReclaimGrace[sagaName] = grace;
  }

  /// <summary>Sets a saga's disposition from <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:ProgressDisposition</c>.</summary>
  internal void ConfigureProgressDisposition(string sagaName, SagaProgressDisposition disposition) =>
    _configuredProgress[sagaName] = disposition;
}
