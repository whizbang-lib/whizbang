// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Default <see cref="ISagaEventEmitter"/> implementation that adapts
/// <see cref="IDispatcher"/>. Registered automatically by
/// <see cref="SagaServiceCollectionExtensions.AddWhizbangSagas"/>.
/// </summary>
/// <remarks>
/// The primary constructor reads and releases claims in <c>claims</c>, the store <c>PublishOnceAsync</c> claims in;
/// the container chooses it whenever a claim store is registered. <c>claims</c> may be <see langword="null"/>.
/// </remarks>
/// <param name="dispatcher">The dispatcher to publish through.</param>
/// <param name="claims">The claim store, or <see langword="null"/> for none.</param>
public sealed class DispatcherSagaEventEmitter(IDispatcher dispatcher, IClaimedEmissionStore? claims) : ISagaEventEmitter {

  private readonly IDispatcher _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
  private readonly IClaimedEmissionStore? _claims = claims;
  private readonly IClosedRunReclaimer? _reclaimer;

  // The closing event's type in the form the event store holds it: the event the closed-run scan reads the tenant from.
  private static readonly string _closingEventType = TypeNameFormatter.Format(typeof(SagaClosedEvent));

  /// <summary>An emitter over <paramref name="dispatcher"/> with no claim store to read or release claims in.</summary>
  /// <param name="dispatcher">The dispatcher to publish through.</param>
  public DispatcherSagaEventEmitter(IDispatcher dispatcher) : this(dispatcher, claims: null) {
  }

  /// <summary>
  /// An emitter that also reclaims closed runs' progress through <paramref name="reclaimer"/>, the driver's; the
  /// container chooses it whenever the driver registers one.
  /// </summary>
  /// <param name="dispatcher">The dispatcher to publish through.</param>
  /// <param name="claims">The claim store, or <see langword="null"/> for none.</param>
  /// <param name="reclaimer">The closed-run reclaimer, or <see langword="null"/> for none.</param>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ReclaimClosedRunAsync_PassesTheRequestToTheReclaimer_OrReturnsNullWithoutOneAsync</tests>
  public DispatcherSagaEventEmitter(IDispatcher dispatcher, IClaimedEmissionStore? claims, IClosedRunReclaimer? reclaimer)
    : this(dispatcher, claims) {
    _reclaimer = reclaimer;
  }

  /// <inheritdoc />
  /// <remarks>
  /// A self-addressed event (<see cref="ISelfAddressedEvent"/>: a watchdog tick, an abandon deadline, a reclaim trigger)
  /// published with no ambient context is published as the system for all tenants (#3162), as a scheduled publish is
  /// (#2864): only this service acts on it, and one stored with no scope is refused by its own receiver under a policy
  /// that refuses anonymous messages, then dead-lettered. Any other event is published in the caller's context.
  /// </remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:EverySelfAddressedSagaEvent_PublishedEveryWayWithNoContext_IsAcceptedByAStrictReceiverAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:ReDriveStalledSaga_FromABackgroundJob_ArmsATickAStrictReceiverAcceptsAsync</tests>
  public async Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent {
    if (eventData is ISelfAddressedEvent) {
      await _inAContextAsync(_ => _dispatcher.PublishAsync(eventData), CancellationToken.None).ConfigureAwait(false);
      return;
    }
    await _dispatcher.PublishAsync(eventData).ConfigureAwait(false);
  }

  /// <summary>
  /// Routes the saga emission through <see cref="IDispatcher.PublishAsync{TEvent}(TEvent, DispatchOptions)"/>
  /// with <see cref="DispatchOptions.ScheduledFor"/> set so the resulting <c>wh_outbox</c> row carries
  /// <c>scheduled_for</c> and is held by the pickup query (mig 040) until the time elapses.
  /// </summary>
  /// <remarks>A scheduled publish with no ambient context is made as the system for all tenants (#2864).</remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScheduledPublish_WithNoContext_IsPublishedAsTheSystemForAllTenantsAsync</tests>
  public async Task PublishAsync<TEvent>(TEvent eventData, DateTimeOffset? scheduledFor) where TEvent : IEvent {
    if (scheduledFor is null) {
      await PublishAsync(eventData).ConfigureAwait(false);
      return;
    }
    var options = new DispatchOptions().WithScheduledFor(scheduledFor.Value);
    await _inAContextAsync(_ => _dispatcher.PublishAsync(eventData, options), CancellationToken.None).ConfigureAwait(false);
  }

  /// <summary>
  /// Runs a scheduled publish in the caller's context, or as the system for all tenants when the caller has none
  /// (#2864). A trigger scheduled by background work with no context of its own (the stranded-saga sweep arming a run
  /// whose tenant it cannot read) was stored with no scope: under a strict security policy every lifecycle stage of the
  /// flush that stored it failed to establish a context, and its receptor would have fired days later still without one.
  /// A trigger stored with the system's context carries it through the outbox, a dead letter and its recovery, to the
  /// receptor. Reads are left in the caller's context; only the emission is given one.
  /// </summary>
  private Task<TResult> _inAContextAsync<TResult>(Func<CancellationToken, Task<TResult>> publish, CancellationToken cancellationToken) =>
    Whizbang.Core.Security.ScopeContextAccessor.CurrentContext is null
      ? _dispatcher.AsSystem().ForAllTenants().RunAsync(publish, cancellationToken)
      : publish(cancellationToken);

  /// <inheritdoc />
  /// <remarks>
  /// A self-addressed event published with no ambient context is published as the system for all tenants (#3162), as
  /// <see cref="PublishAsync{TEvent}(TEvent)"/> publishes one.
  /// </remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:EverySelfAddressedSagaEvent_PublishedEveryWayWithNoContext_IsAcceptedByAStrictReceiverAsync</tests>
  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent =>
    eventData is ISelfAddressedEvent
      ? _inAContextAsync(ct => _dispatcher.PublishOnceAsync(claimKey, eventData, ct), cancellationToken)
      : _dispatcher.PublishOnceAsync(claimKey, eventData, cancellationToken);

  /// <inheritdoc />
  /// <remarks>
  /// Claims in the claim store, then publishes on schedule; a publish that fails gives the claim back, as the
  /// dispatcher's own once-only publish does, so a retry can arm it. With no claim store it publishes on schedule
  /// without a claim. With no ambient context the publish is made as the system for all tenants (#2864).
  /// </remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScheduledPublishOnce_WithNoContext_IsPublishedAsTheSystemForAllTenantsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScheduledPublishOnce_InTheCallersContext_IsPublishedInItAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScheduledPublishOnce_ClaimsThenPublishesOnSchedule_OnceAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScheduledPublishOnce_PublishFails_GivesTheClaimBackAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScheduledPublishOnce_NoClaimStore_PublishesOnScheduleAsync</tests>
  public async Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, DateTimeOffset scheduledFor, CancellationToken cancellationToken)
      where TEvent : IEvent {
    var options = new DispatchOptions { CancellationToken = cancellationToken }.WithScheduledFor(scheduledFor);
    if (_claims is null) {
      await _inAContextAsync(_ => _dispatcher.PublishAsync(eventData, options), cancellationToken).ConfigureAwait(false);
      return true;
    }
    if (!await _claims.TryClaimAsync(claimKey, Whizbang.Core.ValueObjects.TrackedGuid.New(), cancellationToken).ConfigureAwait(false)) {
      return false;
    }
    Exception failure;
    try {
      await _inAContextAsync(_ => _dispatcher.PublishAsync(eventData, options), cancellationToken).ConfigureAwait(false);
      return true;
    } catch (Exception ex) {
      failure = ex;
    }
    // Given back outside the catch, as the dispatcher's own once-only publish does: an await inside a catch leaves a
    // sequence point after its rethrow that nothing can reach. Rethrown with its original stack trace.
    await _claims.ReleaseAsync(claimKey, CancellationToken.None).ConfigureAwait(false);
    return await Task.FromException<bool>(failure).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <remarks>
  /// Claims through the dispatcher's holder overload, so the holder lands in the claim store. A self-addressed event
  /// published with no ambient context is published as the system for all tenants (#3162).
  /// </remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:PublishOnceWithAHolder_AndGetClaimHolder_GoThroughTheDispatcherAndTheStoreAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:EverySelfAddressedSagaEvent_PublishedEveryWayWithNoContext_IsAcceptedByAStrictReceiverAsync</tests>
  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, Guid holderId, CancellationToken cancellationToken)
      where TEvent : IEvent
    => eventData is ISelfAddressedEvent
      ? _inAContextAsync(ct => _dispatcher.PublishOnceAsync(claimKey, eventData, holderId, ct), cancellationToken)
      : _dispatcher.PublishOnceAsync(claimKey, eventData, holderId, cancellationToken);

  /// <inheritdoc />
  /// <remarks>
  /// Published as the system through the dispatcher's explicit security context: for the saga's tenant
  /// when it has one, for all tenants when sagas are not tenant-scoped.
  /// </remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:PublishOnceInTenantAsync_PublishesAsTheSystemInThatTenantAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:PublishOnceInTenantAsync_NoTenant_PublishesForAllTenantsAsync</tests>
  public Task<bool> PublishOnceInTenantAsync<TEvent>(string? tenantId, string claimKey, TEvent eventData, CancellationToken cancellationToken)
      where TEvent : IEvent {
    var system = _dispatcher.AsSystem();
    var scoped = string.IsNullOrWhiteSpace(tenantId) ? system.ForAllTenants() : system.ForTenant(tenantId);
    return scoped.PublishOnceAsync(claimKey, eventData, cancellationToken);
  }

  /// <inheritdoc />
  /// <remarks>
  /// Runs through the dispatcher's explicit security context, the same one
  /// <see cref="PublishOnceInTenantAsync{TEvent}"/> publishes under, so the reads inside the work and
  /// the events published after them are made as one identity in one tenant. With no tenant the work runs
  /// as the system for all tenants, as <see cref="PublishOnceInTenantAsync{TEvent}"/> publishes with no tenant
  /// (#3162): the sweep that calls it runs on a maintenance worker with no context of its own, and a trigger
  /// published inside the work with none was refused by its receiver and dead-lettered.
  /// </remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:RunInTenantAsync_RunsTheWorkAsTheSystemInThatTenantAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:RunInTenantAsync_NoTenant_RunsTheWorkAsTheSystemForAllTenantsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:RunInTenantAsync_NullWork_ThrowsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:Sweep_ClosedRunWithNoTenant_ItsTriggerIsAcceptedByAStrictReceiver_AndTheRunIsReclaimedAsync</tests>
  public Task<TResult> RunInTenantAsync<TResult>(string? tenantId, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(work);
    var system = _dispatcher.AsSystem();
    var scoped = string.IsNullOrWhiteSpace(tenantId) ? system.ForAllTenants() : system.ForTenant(tenantId);
    return scoped.RunAsync(work, cancellationToken);
  }

  /// <inheritdoc />
  /// <remarks>
  /// Reads the claim store. A store that cannot tell, or no store at all, answers that none is held,
  /// which leaves the sweep arming as it did before the abandonment claim existed.
  /// </remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:FindClaimedAndRelease_GoToTheClaimStoreAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:FindClaimed_StoreCannotTellOrNoStore_ReadsAsNoneHeldAsync</tests>
  public async Task<IReadOnlySet<string>> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) {
    var held = _claims is null ? null : await _claims.FindClaimedAsync(claimKeys, cancellationToken).ConfigureAwait(false);
    return held ?? new HashSet<string>(StringComparer.Ordinal);
  }

  /// <inheritdoc />
  /// <remarks>Reads the claim store; with no store there is no holder to read.</remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:PublishOnceWithAHolder_AndGetClaimHolder_GoThroughTheDispatcherAndTheStoreAsync</tests>
  public Task<Guid?> GetClaimHolderAsync(string claimKey, CancellationToken cancellationToken)
    => _claims is null ? Task.FromResult<Guid?>(null) : _claims.GetClaimedByAsync(claimKey, cancellationToken);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:FindClaimedAndRelease_GoToTheClaimStoreAsync</tests>
  public Task<bool> ReleaseClaimAsync(string claimKey, CancellationToken cancellationToken)
    => _claims is null ? Task.FromResult(false) : _claims.ReleaseAsync(claimKey, cancellationToken);

  /// <inheritdoc />
  /// <remarks>Asks the driver's reclaimer about the closing event in the form the event store holds it.</remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ScanClosedRunsAsync_AsksTheReclaimerForTheClosingEventsType_OrReturnsNullWithoutOneAsync</tests>
  public Task<ClosedRunScan?> ScanClosedRunsAsync(string? after, int window, CancellationToken cancellationToken) =>
    _reclaimer is null
      ? Task.FromResult<ClosedRunScan?>(null)
      : _reclaimer.ScanClosedRunsAsync(after, window, _closingEventType, cancellationToken);

  /// <inheritdoc />
  /// <remarks>Asks the driver's reclaimer about the trigger and the closing event in the forms the stores hold them.</remarks>
  /// <tests>tests/Whizbang.Sagas.Tests/DispatcherSagaEventEmitterTests.cs:ReleaseDeadLetteredReclaimsAsync_AsksTheReclaimerForTheTriggerAndClosingTypes_OrReturnsNullWithoutOneAsync</tests>
  public Task<IReadOnlyList<UnarmedClosedRun>?> ReleaseDeadLetteredReclaimsAsync(
      IReadOnlyCollection<string> sagaNames, int limit, int maxRearms, CancellationToken cancellationToken) =>
    _reclaimer is null
      ? Task.FromResult<IReadOnlyList<UnarmedClosedRun>?>(null)
      : _reclaimer.ReleaseDeadLetteredReclaimsAsync(_reclaimTriggerType, sagaNames, _closingEventType, limit, maxRearms, cancellationToken);

  private static readonly string _reclaimTriggerType = TypeNameFormatter.Format(typeof(SagaReclaimDueEvent));


  /// <inheritdoc />
  public async Task<ClosedRunReclaimResult?> ReclaimClosedRunAsync(ClosedRunReclaimRequest request, CancellationToken cancellationToken) =>
    _reclaimer is null ? null : await _reclaimer.ReclaimAsync(request, cancellationToken).ConfigureAwait(false);
}
