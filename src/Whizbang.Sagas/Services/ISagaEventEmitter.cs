// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Narrow emission surface that
/// <see cref="BaseSagaService{TInit, TItemsDispatched, TItemStarted, TItemCompleted, TItemFailed, TCompleted, TReset, THookStarted, THookCompleted}"/>
/// publishes events through. Decouples the saga service from
/// <c>IDispatcher</c>'s 27-method API so the saga library can be
/// unit-tested in isolation and so a future consumer that wants to
/// route saga events through a non-dispatcher pipeline (e.g. an
/// in-memory simulator) can swap the implementation.
/// </summary>
/// <docs>fundamentals/sagas/whizbang-sagas</docs>
public interface ISagaEventEmitter {

  /// <summary>Publishes an event through the dispatcher's normal path. Used for non-terminal saga events.</summary>
  Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent;

  /// <summary>
  /// Publishes an event with an optional <paramref name="scheduledFor"/> wake-up time. Implementations
  /// that bridge to <c>IDispatcher</c> wire this through <c>DispatchOptions.ScheduledFor</c> so
  /// <c>wh_outbox.scheduled_for</c> gates pickup until the instant elapses (mig 040 +
  /// mig 049 NOTIFY wake-up). Default-interface-method fallback ignores the schedule and emits
  /// immediately — preserves backward compatibility for existing test fixtures and any consumer
  /// implementation that hasn't yet adopted the scheduled-emission surface.
  /// </summary>
  /// <remarks>
  /// Used by the saga framework's completion watchdog: <c>BaseSagaService.InitiateSagaAsync</c>
  /// arms the first tick at "expected completion + slack" via this overload so the framework's
  /// recovery loop doesn't burn through ticks before the saga has had a chance to complete.
  /// </remarks>
  Task PublishAsync<TEvent>(TEvent eventData, DateTimeOffset? scheduledFor) where TEvent : IEvent
    => PublishAsync(eventData);

  /// <summary>
  /// Publishes an event exactly once per <paramref name="claimKey"/>.
  /// Used for the terminal saga completion event so N concurrent
  /// completion handlers collapse to exactly one emission.
  /// </summary>
  Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent;

  /// <summary>
  /// Publishes at most once per <paramref name="claimKey"/>, scheduled for <paramref name="scheduledFor"/>: the
  /// claim is taken now, and the event is held in the outbox until its time.
  /// </summary>
  /// <remarks>
  /// For a run's abandon deadline, armed when the run is initiated and again by a watchdog tick for a run open before
  /// deadlines existed: the claim arms it once. The default, for an emitter written before scheduled claims existed,
  /// publishes on schedule without a claim and reports that it published; a second deadline for one run is harmless,
  /// since the run's ending is decided under its finality claim.
  /// </remarks>
  /// <typeparam name="TEvent">The event type.</typeparam>
  /// <param name="claimKey">The claim key.</param>
  /// <param name="eventData">The event to publish if the claim is won.</param>
  /// <param name="scheduledFor">When the event is delivered.</param>
  /// <param name="cancellationToken">Cancels the publish.</param>
  /// <returns><see langword="true"/> when this caller won the claim and published.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:EmitterDefaults_ScheduledPublishOnce_PublishesOnScheduleWithoutAClaimAsync</tests>
  async Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, DateTimeOffset scheduledFor, CancellationToken cancellationToken)
      where TEvent : IEvent {
    await PublishAsync(eventData, scheduledFor).ConfigureAwait(false);
    return true;
  }

  /// <summary>
  /// Publishes exactly once per <paramref name="claimKey"/>, recording <paramref name="holderId"/> as the
  /// claim's holder.
  /// </summary>
  /// <remarks>
  /// For the run's finality claim, which several endings compete for: each takes it under a holder naming
  /// it (<see cref="Helpers.SagaFinalityGuard.HolderId"/>), and a caller that loses reads the winner back
  /// through <see cref="GetClaimHolderAsync"/>. The default publishes through
  /// <see cref="PublishOnceAsync{TEvent}(string, TEvent, CancellationToken)"/> without recording the holder,
  /// for an emitter written before holders existed; the run's ending then reads as "cannot tell".
  /// </remarks>
  /// <typeparam name="TEvent">The event type.</typeparam>
  /// <param name="claimKey">The claim key.</param>
  /// <param name="eventData">The event to publish if the claim is won.</param>
  /// <param name="holderId">The holder recorded with the claim.</param>
  /// <param name="cancellationToken">Cancels the publish.</param>
  /// <returns><see langword="true"/> when this caller won the claim and published.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#one-claim-decides-how-a-run-ends</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:EmitterDefaults_HolderPublishDelegates_AndNoHolderIsReadAsync</tests>
  Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, Guid holderId, CancellationToken cancellationToken) where TEvent : IEvent
    => PublishOnceAsync(claimKey, eventData, cancellationToken);

  /// <summary>
  /// Arms a run's deadline at most once per <paramref name="claimKey"/> (#3412): <paramref name="deadline"/> reaches
  /// this service's saga at <paramref name="at"/>, unless the deadline is canceled first
  /// (<see cref="CancelDeadlineAsync"/>).
  /// </summary>
  /// <remarks>
  /// The default, for an emitter written before deadlines could be canceled and for a host with no temporal engine,
  /// publishes the deadline on schedule under the claim
  /// (<see cref="PublishOnceAsync{TEvent}(string, TEvent, DateTimeOffset, CancellationToken)"/>): it is delivered as it
  /// always was, and cannot be canceled.
  /// </remarks>
  /// <typeparam name="TEvent">The deadline's event type.</typeparam>
  /// <param name="claimKey">The claim that says the deadline is armed.</param>
  /// <param name="sagaStreamId">The run's stream.</param>
  /// <param name="deadlineName">The deadline's name within the run.</param>
  /// <param name="deadline">The event delivered when the deadline is reached.</param>
  /// <param name="at">When the deadline is reached.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns><see langword="true"/> when this caller armed the deadline.</returns>
  /// <docs>fundamentals/temporal/saga-deadlines</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaDeadlineEmitterTests.cs:EmitterDefaults_ArmADeadlineByPublishingItOnSchedule_AndCancelNothingAsync</tests>
  Task<bool> ArmDeadlineAsync<TEvent>(
      string claimKey, Guid sagaStreamId, string deadlineName, TEvent deadline, DateTimeOffset at, CancellationToken cancellationToken)
      where TEvent : IEvent
    => PublishOnceAsync(claimKey, deadline, at, cancellationToken);

  /// <summary>
  /// Cancels a run's deadline by name (#3412), so it does not reach the saga. The default cancels nothing: a deadline
  /// published on schedule cannot be recalled, and the run's finality claim makes one that arrives late do nothing.
  /// </summary>
  /// <param name="sagaStreamId">The run's stream.</param>
  /// <param name="deadlineName">The deadline's name within the run.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns><see langword="true"/> when a deadline still to come was canceled.</returns>
  /// <docs>fundamentals/temporal/saga-deadlines</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaDeadlineEmitterTests.cs:EmitterDefaults_ArmADeadlineByPublishingItOnSchedule_AndCancelNothingAsync</tests>
  Task<bool> CancelDeadlineAsync(Guid sagaStreamId, string deadlineName, CancellationToken cancellationToken)
    => Task.FromResult(false);

  /// <summary>The holder <paramref name="claimKey"/> was claimed under, from the claim store.</summary>
  /// <remarks>
  /// <see langword="null"/> when the key is not held or the store cannot say, and from the default, for an
  /// emitter with no claim store to read. The watchdog reads <see langword="null"/> for a held finality
  /// claim as "cannot tell" and leaves the run for an operator.
  /// </remarks>
  /// <param name="claimKey">The claim key.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The holder, or <see langword="null"/>.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#repairing-a-crashed-winner</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:EmitterDefaults_HolderPublishDelegates_AndNoHolderIsReadAsync</tests>
  Task<Guid?> GetClaimHolderAsync(string claimKey, CancellationToken cancellationToken)
    => Task.FromResult<Guid?>(null);

  /// <summary>
  /// Publishes at most once per <paramref name="claimKey"/>, as the system acting in
  /// <paramref name="tenantId"/>.
  /// </summary>
  /// <remarks>
  /// For background work with no request of its own, such as the stranded-saga sweep: the claim makes
  /// every instance and restart arrive at one emission, and the tenant makes the event handled where
  /// it belongs. <see langword="null"/> publishes for all tenants. The default ignores the tenant and
  /// claims as <see cref="PublishOnceAsync{TEvent}"/> does, for an emitter with no notion of scope.
  /// </remarks>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs</tests>
  Task<bool> PublishOnceInTenantAsync<TEvent>(string? tenantId, string claimKey, TEvent eventData, CancellationToken cancellationToken)
      where TEvent : IEvent
    => PublishOnceAsync(claimKey, eventData, cancellationToken);


  /// <summary>
  /// Runs <paramref name="work"/> as the system acting in <paramref name="tenantId"/>, so reads inside it
  /// see that tenant as the ambient scope.
  /// </summary>
  /// <remarks>
  /// For background work with no request of its own that must read a tenant's records before it
  /// publishes, such as the stranded-saga sweep: a repository reading through a tenant-scoped lens
  /// refuses to run without an ambient tenant. <see langword="null"/> runs the work as the system for all
  /// tenants (#3162), the context <see cref="PublishOnceInTenantAsync{TEvent}"/> publishes in with no tenant,
  /// so a trigger the work publishes carries a scope its receiver accepts. The default ignores the tenant
  /// and runs the work as is, for an emitter with no notion of scope.
  /// </remarks>
  /// <typeparam name="TResult">What the work returns.</typeparam>
  /// <param name="tenantId">The tenant to run in, or <see langword="null"/> for all tenants.</param>
  /// <param name="work">The work to run; receives <paramref name="cancellationToken"/>.</param>
  /// <param name="cancellationToken">Passed to the work.</param>
  /// <returns>The work's result.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:EmitterDefault_RunInTenant_RunsTheWorkAsIsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:EmitterDefault_RunInTenant_NullWork_ThrowsAsync</tests>
  Task<TResult> RunInTenantAsync<TResult>(string? tenantId, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(work);
    return work(cancellationToken);
  }

  /// <summary>
  /// Which of <paramref name="claimKeys"/> are held in the claim store <see cref="PublishOnceAsync{TEvent}"/>
  /// claims in.
  /// </summary>
  /// <remarks>
  /// The stranded-saga sweep reads the abandonment claims of its candidates through this, and leaves a
  /// saga holding one alone. The default, for an emitter with no claim store to read, answers that none
  /// is held, and the sweep then arms as it did before the claim existed: a saga it cannot see as
  /// abandoned is treated as stranded, which costs a repeated abandonment rather than a saga left
  /// stranded for good.
  /// </remarks>
  /// <param name="claimKeys">The keys to check.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The held subset of <paramref name="claimKeys"/>.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#abandoned-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_EmitterThatCannotReadClaims_ArmsAsBeforeAsync</tests>
  Task<IReadOnlySet<string>> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken)
    => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

  /// <summary>Releases a held claim, so what it gated can happen once more.</summary>
  /// <remarks>
  /// Used to re-drive an abandoned saga. The default, for an emitter with no claim store, releases
  /// nothing and returns <see langword="false"/>.
  /// </remarks>
  /// <param name="claimKey">The key to release.</param>
  /// <param name="cancellationToken">Cancels the release.</param>
  /// <returns><see langword="true"/> when a held claim was released.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#abandoned-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_EmitterThatCannotReadClaims_ArmsAsBeforeAsync</tests>
  Task<bool> ReleaseClaimAsync(string claimKey, CancellationToken cancellationToken)
    => Task.FromResult(false);

  /// <summary>
  /// Reclaims one batch of a closed run's progress through the driver's <see cref="IClosedRunReclaimer"/>, which decides
  /// from the run's bookkeeping whether it may.
  /// </summary>
  /// <remarks>
  /// The default, for an emitter with no reclaimer (no Postgres driver), reclaims nothing and returns
  /// <see langword="null"/>, which the saga service reads as "progress cannot be reclaimed here" and stops.
  /// </remarks>
  /// <param name="request">The run's closed claim, the grace and the streams of the batch.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns>What the call did, or <see langword="null"/> when no reclaimer is registered.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_WithNoReclaimerRegistered_StopsAndSchedulesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ReclaimClosedRunAsync_PassesTheRequestToTheReclaimer_OrReturnsNullWithoutOneAsync</tests>
  Task<ClosedRunReclaimResult?> ReclaimClosedRunAsync(ClosedRunReclaimRequest request, CancellationToken cancellationToken)
    => Task.FromResult<ClosedRunReclaimResult?>(null);

  /// <summary>
  /// Reads the next window of closed runs from their closed claims through the driver's <see cref="IClosedRunReclaimer"/>,
  /// naming the ones whose reclaim was never armed (#2762).
  /// </summary>
  /// <remarks>
  /// The default, for an emitter with no reclaimer (no Postgres driver), cannot tell and returns <see langword="null"/>;
  /// the stranded-saga sweep then arms nothing from the claims.
  /// </remarks>
  /// <param name="after">Where the previous window ended, or <see langword="null"/> to start from the first.</param>
  /// <param name="window">The most closed claims one call reads; positive.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The window's unarmed runs and where the next starts, or <see langword="null"/> when this cannot be told.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScanClosedRunsAsync_AsksTheReclaimerForTheClosingEventsType_OrReturnsNullWithoutOneAsync</tests>
  Task<ClosedRunScan?> ScanClosedRunsAsync(string? after, int window, CancellationToken cancellationToken)
    => Task.FromResult<ClosedRunScan?>(null);

  /// <summary>
  /// Gives back, through the driver's <see cref="IClosedRunReclaimer"/>, the reclaim claim of closed runs of
  /// <paramref name="sagaNames"/> whose trigger was armed and then dead-lettered for good, settling those dead letters as
  /// superseded, and names the runs so the stranded-saga sweep arms them again (#3077).
  /// </summary>
  /// <remarks>The default, for an emitter with no reclaimer, cannot tell and returns <see langword="null"/>.</remarks>
  /// <param name="sagaNames">The sagas this host reclaims.</param>
  /// <param name="limit">The most runs one call releases.</param>
  /// <param name="maxRearms">How many times one run's trigger may be armed again.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns>The runs released, or <see langword="null"/> when this cannot be told.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#a-trigger-that-dead-lettered</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ReleaseDeadLetteredReclaimsAsync_AsksTheReclaimerForTheTriggerAndClosingTypes_OrReturnsNullWithoutOneAsync</tests>
  Task<IReadOnlyList<UnarmedClosedRun>?> ReleaseDeadLetteredReclaimsAsync(
      IReadOnlyCollection<string> sagaNames, int limit, int maxRearms, CancellationToken cancellationToken)
    => Task.FromResult<IReadOnlyList<UnarmedClosedRun>?>(null);
}
