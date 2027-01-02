// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Locks;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Repositories;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Abstract base for per-saga lifecycle services. Consumers (or the
/// <c>[Saga&lt;TBase&gt;("Name")]</c> source generator) provide concrete
/// event types via the nine generic type parameters; concrete
/// subclasses fill in the <c>Build*Event</c> factory methods that
/// construct those types.
/// </summary>
/// <remarks>
/// <para>
/// Publishing each event as a derived runtime type makes Whizbang's
/// message registry route the event only to the projections that
/// subscribed to that specific type — the saga-name dispatch fan-out
/// is type-narrowed instead of relying on every projection ignoring
/// events with the wrong <see cref="ISagaEvent.SagaName"/>.
/// </para>
/// <para>
/// The factory pattern (<c>BuildInitiatedEvent</c>, etc.) avoids the
/// <c>new TInit()</c> + property-set sequence the
/// <c>new()</c> generic constraint would otherwise force; required
/// members and complex constructors all work cleanly.
/// </para>
/// <para>
/// Terminal completion uses
/// <see cref="ISagaEventEmitter.PublishOnceAsync"/> with the
/// <see cref="SagaCompletionGuard"/> claim-key convention so N concurrent
/// terminal handlers collapse to exactly one emission. All other
/// lifecycle events use <see cref="ISagaEventEmitter.PublishAsync"/>.
/// </para>
/// </remarks>
public abstract partial class BaseSagaService<TInit, TItemsDispatched, TItemStarted, TItemCompleted, TItemFailed, TCompleted, TReset, THookStarted, THookCompleted>
  : ISagaWatchdogParticipant, ISagaRunStreamOwner
  where TInit : class, ISagaInitiatedEvent
  where TItemsDispatched : class, ISagaItemsDispatchedEvent
  where TItemStarted : class, ISagaItemStartedEvent
  where TItemCompleted : class, ISagaItemCompletedEvent
  where TItemFailed : class, ISagaItemFailedEvent
  where TCompleted : class, ISagaCompletedEvent
  where TReset : class, ISagaResetEvent
  where THookStarted : class, ISagaHookStartedEvent
  where THookCompleted : class, ISagaHookCompletedEvent {

  private readonly string _sagaName;
  private readonly ISagaEventEmitter _emitter;
  private readonly ISagaItemRepository? _itemRepository;
  private readonly ISagaItemTerminalReader? _terminalReader;
  private readonly SagaOptions _options;
  // Per-item stream ids are derived under this service's host's namespace when it was given that host's options, so
  // the watchdog reads the streams its host writes however many hosts the process builds (#1888).
  private readonly ISagaItemStreamIdDeriver _itemStreams;
  private readonly ILogger _logger;

  // ── Framework-owned completion tracking (in-memory fast path) ────────
  //
  // When InitiateSagaAsync is called the framework records the saga's expected total.
  // As UpdateItemAsync(Completed) / FailItemAsync fire, the counters advance. When the
  // sum reaches the total the framework auto-emits SagaCompletedEvent via PublishOnceAsync
  // — exactly-once thanks to the claim-key dedup, so even in multi-pod scenarios where
  // each instance has its own in-memory view, only one emission lands.
  //
  // This is the "single-pod fast path." For multi-pod recovery (a per-item terminal event
  // dropped before the right pod saw it) the watchdog tick fires, the orchestrator loads
  // the consumer's saga projection through ISagaProjectionLoader, runs the event-store
  // reconciler, and emits SagaCompletedEvent from the watchdog path. The watchdog is the
  // safety net; the in-memory path keeps the common case fast and dependency-free.
  private readonly Lock _completionLock = new();
  private readonly Dictionary<Guid, SagaCompletionTracker> _completionTrackers = [];

  private sealed class SagaCompletionTracker {
    public Guid EntityId;
    public int Total;
    public int Completed;
    public int Failed;
    public bool DispatchedCompletion;
    public DateTimeOffset? InitiatedAt;
    public bool Closed;
  }

  /// <summary>The saga name this service emits events for — matches the value supplied to <c>[Saga("Name")]</c>.</summary>
  protected string SagaName => _sagaName;

  /// <summary>
  /// The name the framework's watchdog router addresses this saga's ticks to. Implemented
  /// explicitly so it neither shadows <see cref="SagaName"/> nor the <c>SagaName</c> constant that
  /// <c>[Saga]</c>-generated receptors bind to.
  /// </summary>
  string ISagaWatchdogParticipant.SagaName => _sagaName;

  /// <summary>
  /// Builds the service from the host's <see cref="SagaOptions"/>, the ones its <c>AddWhizbangSagas</c> registered, as
  /// the container injects them.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The options carry every <c>Whizbang:Sagas</c> setting, the host's saga metrics and the refusal gate's memory of
  /// which runs are open, final or closed, which every saga service given them shares. They are required: a service
  /// cannot run on default settings of its own (#2737). A hand-written service takes <see cref="SagaOptions"/> in its
  /// own constructor and passes them here, as the service a <c>[Saga]</c> declaration generates does.
  /// </para>
  /// <para>
  /// Given the options its host registered, the service derives per-item stream ids under that host's namespace, so the
  /// watchdog and the stranded-item resolution read the streams this host writes however many hosts share the process
  /// (#1888). Given options it built itself, it derives under the process-wide namespace
  /// (<see cref="SagaItemStreams.AppDefaultNamespace"/>).
  /// </para>
  /// <para>
  /// <paramref name="itemRepository"/> and <paramref name="terminalReader"/> are optional. Given both, the watchdog's slow
  /// path derives authoritative completion counts from the per-item aggregate
  /// (<see cref="SagaItemCompletionReconciler.ResolveCompletionCountsAsync(Guid, int, SagaItemAggregate, Func{CancellationToken, Task{IReadOnlyList{SagaItemModel}}}, ISagaItemTerminalReader, ISagaItemStreamIdDeriver, CancellationToken)"/>),
  /// which a saga needs when its projection does not see per-item terminal events, as under multi-pod fan-out. Without
  /// them it reads the projection's <c>CompletedItems</c> and <c>FailedItems</c>.
  /// </para>
  /// </remarks>
  /// <param name="sagaName">The saga's name, as declared in <c>[Saga("Name")]</c>.</param>
  /// <param name="emitter">Publishes the saga's events.</param>
  /// <param name="itemRepository">The saga's per-item rows, or <see langword="null"/>.</param>
  /// <param name="terminalReader">Reads per-item terminal events, or <see langword="null"/>.</param>
  /// <param name="options">The host's saga options. Required.</param>
  /// <param name="logger">The service's logger.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <exception cref="ArgumentNullException"><paramref name="emitter"/>, <paramref name="options"/> or <paramref name="logger"/> is null.</exception>
  /// <docs>fundamentals/sagas/whizbang-sagas#per-item-streams-cross-pod-safe-fan-out</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaServiceCollectionExtensionsTests.cs:SagaService_NoDispatcherAndNoEmitter_FailsNamingTheDispatcherAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaItemStreamNamespacePerHostTests.cs:TwoHostsWithDifferentNamespaces_EachHostsWatchdogReadsItsOwnItemsAsTerminalAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/BaseSagaServiceOptionsTests.cs:HandWrittenService_WithoutOptions_ThrowsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaGeneratedServiceOptionsTests.cs:GeneratedService_FromTheHost_SharesItsRunStateMemoryAndConfiguredTtlAsync</tests>
  protected BaseSagaService(
      string sagaName,
      ISagaEventEmitter emitter,
      ISagaItemRepository? itemRepository,
      ISagaItemTerminalReader? terminalReader,
      SagaOptions options,
      ILogger logger) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    _sagaName = sagaName;
    _emitter = emitter ?? throw new ArgumentNullException(nameof(emitter),
      $"Saga '{sagaName}' has no {nameof(ISagaEventEmitter)} to publish through. The default one needs an {nameof(Whizbang.Core.IDispatcher)}: register the dispatcher in this host, or an emitter of its own.");
    _itemRepository = itemRepository;
    _terminalReader = terminalReader;
    ArgumentNullException.ThrowIfNull(options);
    _options = options;
    _itemStreams = SagaItemStreamIdDeriver.For(options);
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>
  /// Registers the run stream every run of this service opens: the stream of its initiated event, <typeparamref name="TInit"/>,
  /// closed once the saga's closed claim exists for the run (#2772). <c>AddSagaService</c> calls it, so a hand-written saga
  /// is a run stream as a <c>[Saga]</c> is.
  /// </summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <docs>fundamentals/sagas/closing-the-books#archived-runs</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/HandWrittenSagaRunStreamTests.cs:AddSagaService_RegistersTheRunStreamOfTheServicesInitiatedEvent_WithTheSagasClosedClaimAsync</tests>
  static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) {
    SagaRunStreams.Register<TInit, TCompleted, TReset>(sagaName);
    // #3359: not TReset, which names an item, so a hand-written saga may store it on the item's own stream.
    SagaRunStreams.RegisterEvents<TInit>(typeof(TItemsDispatched), typeof(TCompleted), typeof(THookStarted), typeof(THookCompleted));
  }

  // ── Factory methods (consumer or generator fills in) ─────────────────

  protected abstract TInit BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, DateTimeOffset sentAt);

  /// <summary>
  /// Builds the initiation event of a run that starts over <paramref name="predecessorSagaId"/>, or of a fresh run when
  /// it is <see langword="null"/>.
  /// </summary>
  /// <remarks>
  /// The default builds the event as <see cref="BuildInitiatedEvent(SagaContext, IReadOnlyList{string}, IReadOnlyList{string}?, DateTimeOffset)"/>
  /// does and so records no link. The service a <c>[Saga]</c> declaration generates overrides it to set
  /// <see cref="ISagaInitiatedEvent.PredecessorSagaId"/>; a hand-written service whose initiation event carries the link
  /// overrides it the same way.
  /// </remarks>
  /// <param name="ctx">The new run.</param>
  /// <param name="itemIdentifiers">The items the new run tracks.</param>
  /// <param name="hookNames">The hooks the new run runs.</param>
  /// <param name="predecessorSagaId">The run this one starts over, or <see langword="null"/>.</param>
  /// <param name="sentAt">When the event is sent.</param>
  /// <returns>The initiation event.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#starting-over</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaStartOverTests.cs:StartOver_ClosedRun_InitiatesANewRunLinkedToItAsync</tests>
  protected virtual TInit BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, Guid? predecessorSagaId, DateTimeOffset sentAt)
    => BuildInitiatedEvent(ctx, itemIdentifiers, hookNames, sentAt);
  protected abstract TItemsDispatched BuildItemsDispatchedEvent(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, DateTimeOffset sentAt);
  protected abstract TItemStarted BuildItemStartedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt);
  protected abstract TItemCompleted BuildItemCompletedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt);
  protected abstract TItemFailed BuildItemFailedEvent(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, DateTimeOffset sentAt);
  protected abstract TCompleted BuildCompletedEvent(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, DateTimeOffset sentAt);
  protected abstract TReset BuildResetEvent(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, DateTimeOffset sentAt);
  protected abstract THookStarted BuildHookStartedEvent(SagaContext ctx, string hookName, string? displayName, DateTimeOffset sentAt);
  protected abstract THookCompleted BuildHookCompletedEvent(SagaContext ctx, string hookName, SagaItemState status, string? errorMessage, string? errorDetails, DateTimeOffset sentAt);

  // ── Lifecycle methods ────────────────────────────────────────────────

  /// <summary>
  /// Starts a run: records its items, publishes its initiation event and arms its completion watchdog.
  /// </summary>
  /// <remarks>
  /// A run id that is already final or closed is refused with <see cref="SagaRunClosedException"/>: a run's ending is
  /// decided once, and starting over is a new run (<see cref="StartOverAsync"/>).
  /// </remarks>
  /// <param name="ctx">The run.</param>
  /// <param name="itemIdentifiers">The items the run tracks.</param>
  /// <param name="hookNames">The hooks the run runs.</param>
  /// <param name="cancellationToken">Cancels the start.</param>
  /// <returns>A task that completes once the run is started.</returns>
  /// <exception cref="SagaRunClosedException">The run is final or closed.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#refusing-new-work</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:Initiate_ExistingClosedId_IsRefusedAsync</tests>
  public async Task InitiateSagaAsync(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(itemIdentifiers);
    cancellationToken.ThrowIfCancellationRequested();
    await _refuseIfFinalAsync(ctx, cancellationToken).ConfigureAwait(false);
    await _initiateAsync(ctx, itemIdentifiers, hookNames, predecessorSagaId: null, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Starts a run that the gate already let through: its lifetime locks first (#1390, 5.1), then the run; a start that
  /// fails gives back the locks it newly took.
  /// </summary>
  private async Task _initiateAsync(
      SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, Guid? predecessorSagaId,
      CancellationToken cancellationToken) {
    var grants = await _acquireLifetimeLocksAsync(ctx, cancellationToken).ConfigureAwait(false);
    try {
      await _startRunAsync(ctx, itemIdentifiers, hookNames, predecessorSagaId, cancellationToken).ConfigureAwait(false);
    } catch {
      await _compensateLocksAsync(grants).ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>Starts the run: its tracker, its initiation event, its watchdog and its deadline.</summary>
  private async Task _startRunAsync(
      SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, Guid? predecessorSagaId,
      CancellationToken cancellationToken) {
    // Register the saga with the in-memory completion tracker before any item events fire.
    var initiatedAt = _options.TimeProvider.GetUtcNow();
    lock (_completionLock) {
      _completionTrackers[ctx.SagaId] = new SagaCompletionTracker {
        EntityId = ctx.EntityId,
        Total = itemIdentifiers.Count,
        InitiatedAt = initiatedAt,
      };
    }

    var evt = BuildInitiatedEvent(ctx, itemIdentifiers, hookNames, predecessorSagaId, DateTimeOffset.UtcNow);
    await _emitter.PublishAsync(evt).ConfigureAwait(false);
    _options.Metrics?.SagasInitiated.Add(1, _sagaNameTag);

    // Framework-managed completion: arm a watchdog tick so the saga has a guaranteed
    // wake-up even if every per-item terminal event is silently dropped or strands the
    // projection. The orchestrator that handles this event runs the reconciler and
    // emits SagaCompletedEvent via PublishOnceAsync when the saga has reached terminal
    // state — or re-arms the watchdog with exponential backoff if not.
    //
    // ScheduledFor budget: "expected completion + slack" computed from item count. A
    // saga with N items typically finishes in O(N) — the heuristic budgets a small
    // base + per-item allowance so the first tick fires after the optimistic case
    // SHOULD have completed. Recovery loops (re-arms) layer their own exponential
    // backoff on top of this (30s → 2m → 8m → 30m → abandon).
    var watchdog = new SagaCompletionWatchdogTickEvent {
      SagaName = _sagaName,
      EntityId = ctx.EntityId,
      StreamId = ctx.SagaId,
      RescheduleCount = 0
    };
    var watchdogBudget = ComputeInitialWatchdogBudget(itemIdentifiers.Count);
    await _emitter.PublishAsync(watchdog, DateTimeOffset.UtcNow + watchdogBudget).ConfigureAwait(false);

    // The run's abandon deadline, fixed from its initiation: armed once, however often the initiation is redelivered.
    await _armDeadlineAsync(ctx, initiatedAt, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Arms the run's abandon deadline: a <see cref="SagaAbandonDeadlineEvent"/> scheduled for
  /// <paramref name="initiatedAt"/> plus the saga's timeframe, under the run's deadline claim, so it is armed once. A
  /// saga with no timeframe (a service built outside the host's registration) arms none.
  /// </summary>
  private async Task _armDeadlineAsync(SagaContext ctx, DateTimeOffset initiatedAt, CancellationToken cancellationToken) {
    if (_options.AbandonAfterFor(_sagaName) is not { } abandonAfter) {
      return;
    }
    var deadline = new SagaAbandonDeadlineEvent {
      SagaName = _sagaName,
      EntityId = ctx.EntityId,
      StreamId = ctx.SagaId,
      AbandonAfter = abandonAfter,
      InitiatedAt = initiatedAt,
    };
    await _emitter.PublishOnceAsync(SagaDeadlineGuard.ClaimKey(_sagaName, ctx.SagaId), deadline, initiatedAt + abandonAfter, cancellationToken)
      .ConfigureAwait(false);
  }

  /// <summary>Starts a closed run over as a new run of the same entity, linked to it.</summary>
  /// <remarks>
  /// <para>
  /// A closed run is never revived: its compensators may already have discarded what a later commit would apply. The
  /// legitimate way to try again is a new run, which this starts with a new time-ordered id, the closed run's entity
  /// (and account), the items the operator chooses (typically the failed items the closing event names), and an
  /// initiation event whose <see cref="ISagaInitiatedEvent.PredecessorSagaId"/> names the closed run. The new run is
  /// watched from its own initiation.
  /// </para>
  /// <para>
  /// A run that is not closed (open, stalled, or final with its books still to close) is refused with
  /// <see cref="SagaRunOpenException"/>, so two runs of the same work never overlap.
  /// </para>
  /// </remarks>
  /// <param name="closedRun">The closed run.</param>
  /// <param name="itemIdentifiers">The items the new run tracks.</param>
  /// <param name="hookNames">The hooks the new run runs.</param>
  /// <param name="reason">Why the run is started over, for the log. Required.</param>
  /// <param name="cancellationToken">Cancels the start.</param>
  /// <returns>The new run.</returns>
  /// <exception cref="ArgumentException"><paramref name="reason"/> is blank.</exception>
  /// <exception cref="SagaRunOpenException">The run is not closed.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#starting-over</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaStartOverTests.cs:StartOver_ClosedRun_InitiatesANewRunLinkedToItAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaStartOverTests.cs:StartOver_OpenRun_IsRefusedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaStartOverTests.cs:StartOver_NoItemsOrBlankReason_ThrowsAsync</tests>
  public async Task<SagaContext> StartOverAsync(
      SagaContext closedRun, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, string reason,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(itemIdentifiers);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    cancellationToken.ThrowIfCancellationRequested();
    var state = await GetRunStateAsync(closedRun, cancellationToken).ConfigureAwait(false);
    if (state != SagaRunState.Closed) {
      throw new SagaRunOpenException(_sagaName, closedRun.SagaId, state);
    }

    // A fresh id cannot be final or closed, so the new run needs no gate read.
    var next = closedRun with { SagaId = Whizbang.Core.ValueObjects.TrackedGuid.New() };
    await _initiateAsync(next, itemIdentifiers, hookNames, closedRun.SagaId, cancellationToken).ConfigureAwait(false);
    LogStartedOver(_logger, _sagaName, closedRun.SagaId, next.SagaId, reason, null);
    return next;
  }

  /// <summary>
  /// Initial watchdog delay heuristic. Returns the time-from-now the first watchdog tick
  /// should fire at, given the saga's item count. <c>30s + (TotalItems * 100ms)</c> is a
  /// deliberate over-estimate — better to be late and let the per-item terminal events
  /// finish driving completion via the fast path than fire early and uselessly re-arm.
  /// Consumers that want a different budget override this method on their subclass.
  /// </summary>
  protected virtual TimeSpan ComputeInitialWatchdogBudget(int totalItems) {
    return TimeSpan.FromSeconds(30) + TimeSpan.FromMilliseconds(100L * totalItems);
  }

  /// <summary>Records how many of the run's items were dispatched.</summary>
  /// <param name="ctx">The run.</param>
  /// <param name="totalItems">The items the run has.</param>
  /// <param name="successfullyDispatched">The items dispatched.</param>
  /// <param name="failedToDispatch">The items that could not be dispatched.</param>
  /// <param name="cancellationToken">Cancels the publish.</param>
  /// <returns>A task that completes once the record is published.</returns>
  /// <exception cref="SagaRunClosedException">The run is final or closed.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#refusing-new-work</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:Operation_FinalOrClosedRun_IsRefusedAndPublishesNothingAsync</tests>
  public async Task ItemsDispatchedAsync(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    await _refuseIfFinalAsync(ctx, cancellationToken).ConfigureAwait(false);
    var evt = BuildItemsDispatchedEvent(ctx, totalItems, successfullyDispatched, failedToDispatch, DateTimeOffset.UtcNow);
    await _emitter.PublishAsync(evt).ConfigureAwait(false);
  }

  /// <summary>Records an item starting (<see cref="SagaItemState.Running"/>) or completing (<see cref="SagaItemState.Completed"/>).</summary>
  /// <remarks>
  /// Refused with <see cref="SagaRunClosedException"/> once the run is final or closed. Inside an item's receptor that is
  /// a refusal of the item's command: no retry, no dead letter, and what the receptor queued before it is dropped.
  /// </remarks>
  /// <param name="ctx">The run.</param>
  /// <param name="itemIdentifier">The item.</param>
  /// <param name="newStatus">Running or Completed.</param>
  /// <param name="displayName">The item's display name.</param>
  /// <param name="cancellationToken">Cancels the publish.</param>
  /// <returns>A task that completes once the item event is published.</returns>
  /// <exception cref="SagaRunClosedException">The run is final or closed.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#refusing-new-work</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:Operation_FinalOrClosedRun_IsRefusedAndPublishesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaRefusalTests.cs:ItemStart_AfterFinality_IsRefusedWithoutRetryOrDeadLetterAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaRefusalTests.cs:ItemCompleted_AfterFinality_DropsTheItemsQueuedWorkAsync</tests>
  public async Task UpdateItemAsync(SagaContext ctx, string itemIdentifier, SagaItemState newStatus, string? displayName, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(itemIdentifier);
    cancellationToken.ThrowIfCancellationRequested();
    if (newStatus is SagaItemState.Running or SagaItemState.Completed) {
      await _refuseIfFinalAsync(ctx, cancellationToken, itemIdentifier).ConfigureAwait(false);
    }
    var now = DateTimeOffset.UtcNow;
    switch (newStatus) {
      case SagaItemState.Running:
        await _emitter.PublishAsync(BuildItemStartedEvent(ctx, itemIdentifier, displayName, now)).ConfigureAwait(false);
        break;
      case SagaItemState.Completed:
        await _emitter.PublishAsync(BuildItemCompletedEvent(ctx, itemIdentifier, displayName, now)).ConfigureAwait(false);
        await _tryAutoCompleteAsync(ctx, itemIdentifier, failed: false, cancellationToken).ConfigureAwait(false);
        break;
      case SagaItemState.Failed:
        throw new InvalidOperationException(
          "Use FailItemAsync to fail an item; UpdateItemAsync does not carry error context.");
      default:
        throw new InvalidOperationException(
          $"UpdateItemAsync only supports Running and Completed transitions. Got: {newStatus}");
    }
  }

  /// <summary>Records an item failing, with its error.</summary>
  /// <param name="ctx">The run.</param>
  /// <param name="itemIdentifier">The item.</param>
  /// <param name="errorMessage">What went wrong.</param>
  /// <param name="errorDetails">The error's details.</param>
  /// <param name="displayName">The item's display name.</param>
  /// <param name="cancellationToken">Cancels the publish.</param>
  /// <returns>A task that completes once the item event is published.</returns>
  /// <exception cref="SagaRunClosedException">The run is final or closed.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#refusing-new-work</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:Operation_FinalOrClosedRun_IsRefusedAndPublishesNothingAsync</tests>
  public async Task FailItemAsync(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(itemIdentifier);
    ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
    cancellationToken.ThrowIfCancellationRequested();
    await _refuseIfFinalAsync(ctx, cancellationToken, itemIdentifier).ConfigureAwait(false);
    await _emitter.PublishAsync(
      BuildItemFailedEvent(ctx, itemIdentifier, errorMessage, errorDetails, displayName, DateTimeOffset.UtcNow))
      .ConfigureAwait(false);
    await _tryAutoCompleteAsync(ctx, itemIdentifier, failed: true, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Framework-owned completion fast path. Called after every per-item terminal event
  /// (<see cref="UpdateItemAsync"/>(Completed), <see cref="FailItemAsync"/>) — advances
  /// the in-memory tracker; when (Completed + Failed) reaches the InitiateSagaAsync-supplied
  /// total, emits the SagaCompletedEvent via <see cref="CompleteSagaAsync"/>. Exactly-once
  /// across racing instances is guaranteed by <see cref="CompleteSagaAsync"/>'s
  /// PublishOnceAsync claim key, so the in-memory view doesn't have to be globally
  /// consistent — only the first emission lands.
  /// </summary>
  private async Task _tryAutoCompleteAsync(
      SagaContext ctx,
      string triggeringItemIdentifier,
      bool failed,
      CancellationToken cancellationToken) {
    int total, completed, failedCount;
    bool shouldEmit;
    lock (_completionLock) {
      if (!_completionTrackers.TryGetValue(ctx.SagaId, out var tracker) || tracker.DispatchedCompletion) {
        return;
      }
      if (failed) {
        tracker.Failed++;
      } else {
        tracker.Completed++;
      }
      total = tracker.Total;
      completed = tracker.Completed;
      failedCount = tracker.Failed;
      shouldEmit = total > 0 && completed + failedCount >= total;
      if (shouldEmit) {
        tracker.DispatchedCompletion = true;
      }
    }
    if (!shouldEmit) {
      return;
    }
    var finalStatus = failedCount > 0 ? SagaStatus.CompletedWithFailures : SagaStatus.Completed;
    try {
      await CompleteSagaAsync(
        ctx, finalStatus, triggeringItemIdentifier, completed, failedCount, total, cancellationToken)
        .ConfigureAwait(false);
    } catch {
      _releaseCompletionDispatch(ctx.SagaId);
      throw;
    }
  }

  /// <summary>
  /// Undoes the tracker's optimistic "completion dispatched" mark after an emission that did NOT
  /// happen. The flag is claimed BEFORE the emit so two threads cannot both drive one, but the
  /// emit can still fail — and a flag left set is permanent for this instance: every later
  /// per-item terminal short-circuits, and the watchdog's in-memory fast path declines too, so a
  /// saga with no projection loader wired is stranded by one transient publish failure. Releasing
  /// it costs nothing in exactly-once terms: <see cref="CompleteSagaAsync"/> claims through
  /// <c>PublishOnceAsync</c>, which is what actually dedups a retry.
  /// </summary>
  private void _releaseCompletionDispatch(Guid sagaId) {
    lock (_completionLock) {
      if (_completionTrackers.TryGetValue(sagaId, out var tracker)) {
        tracker.DispatchedCompletion = false;
      }
    }
  }

  /// <summary>
  /// Consumer-overridden hook used by the framework's watchdog recovery path to read the saga's
  /// authoritative state from the durable projection. Override and return the saga projection
  /// (typically loaded through the consumer's repository). The default returns <c>null</c>,
  /// which limits recovery to the in-memory fast path — useful for unit fixtures that don't
  /// need a real projection store.
  /// </summary>
  /// <remarks>
  /// In production this is wired to the consumer's <see cref="ILensQuery{T}"/>-backed saga
  /// repository so the watchdog can see what every pod's perspective worker has applied —
  /// the only source of truth resilient to single-instance in-memory loss (pod restart,
  /// per-item terminal events that landed on a different pod's tracker, …).
  /// </remarks>
  protected virtual Task<BaseSagaModel?> LoadProjectionAsync(Guid sagaId, CancellationToken cancellationToken) {
    // Reaching the framework default means no loader is wired, so a null here says "cannot see",
    // not "the saga is gone". The watchdog tick reads this to keep re-arming instead of ending
    // the chain on a saga it merely cannot observe.
    _noProjectionLoaderWired = true;
    return Task.FromResult<BaseSagaModel?>(null);
  }

  /// <summary>
  /// Set once the framework-default <see cref="LoadProjectionAsync"/> runs: this service has no
  /// projection loader, so a missing projection is not evidence of a missing saga.
  /// </summary>
  private volatile bool _noProjectionLoaderWired;

  /// <summary>What one recovery attempt found, before it is reduced to the public boolean.</summary>
  private enum WatchdogRecoveryResult {
    NotYet,
    Recovered,
    AlreadyComplete,
    SagaNotFound,
    AwaitingOperator,
    AwaitingQuiet,
  }

  /// <summary>
  /// Framework recovery surface invoked when a watchdog tick fires. First tries the in-memory
  /// completion tracker (fast path — same path the per-item terminal events use); if the
  /// in-memory view doesn't show terminal but the consumer has wired a projection loader via
  /// <see cref="LoadProjectionAsync"/>, falls back to the projection — which catches the case
  /// where a per-item terminal event was dropped before the right pod's tracker saw it.
  /// </summary>
  /// <returns>
  /// <c>true</c> if recovery drove an emission attempt (regardless of whether THIS caller's
  /// <see cref="ISagaEventEmitter.PublishOnceAsync"/> won the claim — multiple watchdog ticks
  /// across pods can race, the claim dedups). <c>false</c> when no recovery was attempted
  /// (saga not registered, already terminal, projection unavailable, or projection counts
  /// not yet at terminal).
  /// </returns>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogAsyncTests.cs</tests>
  public virtual async Task<bool> TryRecoverViaWatchdogAsync(SagaContext ctx, CancellationToken cancellationToken)
    => await _tryRecoverAsync(ctx, cancellationToken).ConfigureAwait(false) == WatchdogRecoveryResult.Recovered;

  /// <summary>
  /// The recovery attempt behind <see cref="TryRecoverViaWatchdogAsync"/>, keeping apart the reasons
  /// it declines: a saga still in progress, one already complete and one that does not exist. The
  /// watchdog tick acts on the difference; the public surface only says whether it recovered.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Recovery tries the in-memory tracker first and falls back to the projection, and the fallback has its own reasons not to run: no loader, the saga gone, completion already dispatched, no items, or counts not yet terminal. The two paths and their exits are the recovery contract the summary describes.")]
  private async Task<WatchdogRecoveryResult> _tryRecoverAsync(
      SagaContext ctx, CancellationToken cancellationToken, SagaCompletionWatchdogTickEvent? tick = null, DeadlineRead? deadline = null) {
    cancellationToken.ThrowIfCancellationRequested();

    // A run this instance closed is closed for good: nothing to read, nothing to recover.
    if (_isClosedHere(ctx.SagaId)) {
      return WatchdogRecoveryResult.AlreadyComplete;
    }

    // Fast path — re-check the in-memory tracker. If a per-item terminal event came in
    // between the watchdog being armed and now, the in-memory state already reflects it.
    int total, completed, failedCount;
    bool inMemoryTerminal;
    lock (_completionLock) {
      if (!_completionTrackers.TryGetValue(ctx.SagaId, out var tracker) || tracker.DispatchedCompletion) {
        // Tracker missing (e.g. process restart since InitiateSaga) or already emitted — fall through to projection.
        total = 0;
        completed = 0;
        failedCount = 0;
        inMemoryTerminal = false;
      } else {
        total = tracker.Total;
        completed = tracker.Completed;
        failedCount = tracker.Failed;
        inMemoryTerminal = total > 0 && completed + failedCount >= total;
        if (inMemoryTerminal) {
          tracker.DispatchedCompletion = true;
        }
      }
    }
    if (inMemoryTerminal) {
      var status = failedCount > 0 ? SagaStatus.CompletedWithFailures : SagaStatus.Completed;
      try {
        await CompleteSagaAsync(
          ctx, status, completedByItemIdentifier: "watchdog", completed, failedCount, total, cancellationToken)
          .ConfigureAwait(false);
      } catch {
        _releaseCompletionDispatch(ctx.SagaId);
        throw;
      }
      return WatchdogRecoveryResult.Recovered;
    }

    // Slow path — load the projection for TotalItems + CompletionEventDispatched (both come
    // from the saga's own stream so the consumer projection tracks them reliably). Counts
    // (CompletedItems / FailedItems) are NOT trusted from the projection when the per-item
    // aggregate primitives are wired: per-item terminal events ride per-item streams and
    // never reach the saga projection's Apply chain, so its CompletedItems can be stale 0
    // even when every item is terminal in the durable event store.
    var saga = await LoadProjectionAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);

    // Closure before progress (#2690): a closed run's progress may already be reclaimed, so its counts,
    // its item rows and its item streams are never read. The projection's mirror answers first, since it is
    // already loaded; the retained claims answer when it has not caught up or no loader is wired, in one
    // read with the finality claim.
    if (saga?.ClosedAt is not null) {
      _markClosedHere(ctx.SagaId);
      return WatchdogRecoveryResult.AlreadyComplete;
    }
    var closedKey = SagaClosedGuard.ClaimKey(_sagaName, ctx.SagaId);
    var finalityKey = SagaFinalityGuard.ClaimKey(_sagaName, ctx.SagaId);
    // A tick also asks, in the same read, whether the run's deadline is armed: a run open since before deadlines
    // existed has none, and its first tick on this release arms it.
    var deadlineKey = SagaDeadlineGuard.ClaimKey(_sagaName, ctx.SagaId);
    string[] keys = deadline is null ? [closedKey, finalityKey] : [closedKey, finalityKey, deadlineKey];
    var held = await _emitter.FindClaimedAsync(keys, cancellationToken).ConfigureAwait(false);
    if (deadline is not null) {
      deadline.Armed = held.Contains(deadlineKey);
      deadline.InitiatedAt = _initiatedAtOf(saga);
    }
    if (held.Contains(closedKey)) {
      _markClosedHere(ctx.SagaId);
      return WatchdogRecoveryResult.AlreadyComplete;
    }
    if (held.Contains(finalityKey) || saga is { CompletionEventDispatched: true }) {
      return await _finishFinalRunAsync(ctx, saga, finalityKey, tick, cancellationToken).ConfigureAwait(false);
    }

    if (saga is null) {
      return _noProjectionLoaderWired ? WatchdogRecoveryResult.NotYet : WatchdogRecoveryResult.SagaNotFound;
    }
    if (saga.TotalItems <= 0) {
      return WatchdogRecoveryResult.NotYet;
    }

    int authoritativeCompleted, authoritativeFailed;
    if (_itemRepository is not null && _terminalReader is not null) {
      // Framework-owned per-item aggregate: cheap GROUP BY on the projection table, with
      // event-store reconciliation for cross-pod-stranded rows. ResolveCompletionCountsAsync
      // returns null when the saga is genuinely still in progress — fall through to "no
      // recovery yet" without ever consulting the consumer projection's count fields.
      var agg = await _itemRepository.GetAggregateForSagaAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
      var reconciled = await SagaItemCompletionReconciler.ResolveCompletionCountsAsync(
          ctx.SagaId, saga.TotalItems, agg,
          ct => _itemRepository.GetItemsAsync(ctx.SagaId, ct),
          _terminalReader, _itemStreams, cancellationToken).ConfigureAwait(false);
      if (reconciled is not { } counts) {
        return WatchdogRecoveryResult.NotYet;
      }
      authoritativeCompleted = counts.Completed;
      authoritativeFailed = counts.Failed;
    } else {
      // Backwards-compatible path: trust the consumer projection's counts directly.
      if (saga.CompletedItems + saga.FailedItems < saga.TotalItems) {
        return WatchdogRecoveryResult.NotYet;
      }
      authoritativeCompleted = saga.CompletedItems;
      authoritativeFailed = saga.FailedItems;
    }

    var finalStatus = authoritativeFailed > 0 ? SagaStatus.CompletedWithFailures : SagaStatus.Completed;
    await CompleteSagaAsync(
      ctx, finalStatus, completedByItemIdentifier: "watchdog",
      authoritativeCompleted, authoritativeFailed, saga.TotalItems, cancellationToken)
      .ConfigureAwait(false);

    // Defense in depth: now that the slow path has won the SagaCompletedEvent claim, mark the
    // in-memory tracker so a late per-item terminal arriving on this instance after this
    // recovery can't drive a duplicate auto-complete attempt. PublishOnceAsync's claim key
    // already dedups at the dispatcher layer; this just avoids the wasted PublishOnceAsync
    // round-trip and keeps the in-memory view consistent with the projection.
    _markCompletionDispatched(ctx.SagaId);
    return WatchdogRecoveryResult.Recovered;
  }

  /// <summary>
  /// Watchdog-tick entry point used by the framework's tick receptor (or by a
  /// consumer-written receptor on <see cref="SagaCompletionWatchdogTickEvent"/>).
  /// Runs the same recovery as <see cref="TryRecoverViaWatchdogAsync"/> and, when the
  /// saga is still in progress, computes an adaptive next-tick delay from the
  /// observed completion rate (see <c>_computeAdaptiveNextDelay</c>) — or, when
  /// <see cref="SagaOptions.MaxConsecutiveStalls"/> is reached, publishes
  /// <see cref="SagaCompletionStalledEvent"/> once, under the saga's
  /// <see cref="SagaStallGuard"/> claim, so operators can triage the stuck saga.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Separating this from <see cref="TryRecoverViaWatchdogAsync"/> keeps the
  /// "just check completion" surface available for callers that don't want to
  /// drive the re-arm lifecycle (e.g., a per-item terminal receptor nudging
  /// recovery on every terminal event — Component 3 of the
  /// <c>sagas-framework-owns-completion</c> plan).
  /// </para>
  /// <para>
  /// The next-tick payload preserves <c>StreamId</c>, <c>SagaName</c>, and
  /// <c>EntityId</c> so the existing message-registry routing and
  /// <c>notify_instance_owners</c> wake delivery keep working without a
  /// special case. The new tick is emitted via
  /// <see cref="ISagaEventEmitter.PublishAsync{TEvent}(TEvent, DateTimeOffset?)"/>
  /// with <c>scheduledFor</c> populated so <c>wh_outbox.scheduled_for</c> is
  /// set as designed.
  /// </para>
  /// <para>
  /// A tick that finds the saga already complete (its projection carries
  /// <c>CompletionEventDispatched</c>) or missing (the projection loader returns no saga) ends the
  /// chain: no next tick, no stall counted, no stranded item resolved and no abandon event. That
  /// is the normal fate of a tick, because the per-item fast path usually completes a saga before
  /// its tick fires. The tick consults the recovery path directly for this, rather than through the
  /// overridable boolean <see cref="TryRecoverViaWatchdogAsync"/>, which cannot tell "done" from
  /// "not yet".
  /// </para>
  /// </remarks>
  /// <returns>
  /// <see cref="WatchdogTickOutcome.Recovered"/> when the slow path emitted completion;
  /// <see cref="WatchdogTickOutcome.AlreadyComplete"/> or <see cref="WatchdogTickOutcome.SagaNotFound"/>
  /// when there was nothing left to watch; <see cref="WatchdogTickOutcome.ReArmed"/> when a next tick
  /// was scheduled; <see cref="WatchdogTickOutcome.Stalled"/> when the schedule exhausted and the
  /// abandon event was published.
  /// </returns>
  /// <docs>fundamentals/sagas/completion-orchestration#watchdog-tick-outcomes</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:FirstReArm_NoSnapshot_UsesInitialBudgetAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:ProgressBetweenTicks_NextDelayIsEtaBasedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:NoProgressBetweenTicks_StallCounterIncrementsAndBacksOffAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:StallLimit_RunIsStalledNotFinalAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_StallsUnderTheRunsStallClaimAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_StallAlreadyClaimed_PublishesNoSecondStallEventAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:ProgressAfterStalls_ResetsStallCounterAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:NextDelay_ClampedAtMaxAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:CompletedSaga_TickWithProgress_EndsTheChainAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:CompletedSaga_TickAtTheStallLimit_NeitherResolvesItemsNorAbandonsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MissingSaga_TickEndsTheChainAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/BaseSagaServiceCoverageTests.cs:TryRecoverViaWatchdogTickAsync_WithNoProjectionLoaderWired_StillReArmsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_ItemsWithNoRow_AreFailedAndTheSagaCompletesAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_NoItemRowAtAll_IsStalledUnlessTheExpectedItemsAreKnownAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_ItemsWithNoRowButNoKnownTotal_IsStalledAsync</tests>
  public virtual async Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(
      SagaCompletionWatchdogTickEvent tick,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(tick);
    cancellationToken.ThrowIfCancellationRequested();

    var ctx = new SagaContext(tick.StreamId, tick.EntityId);
    var deadline = new DeadlineRead();
    if (_toTerminalOutcome(await _tryRecoverAsync(ctx, cancellationToken, tick, deadline).ConfigureAwait(false)) is { } ended) {
      return ended;
    }

    // A run open since before this release has no deadline yet: armed now, from its initiation when the projection
    // records it and from now otherwise. One already past its timeframe is then abandoned shortly after.
    if (!deadline.Armed) {
      await _armDeadlineAsync(ctx, deadline.InitiatedAt ?? _options.TimeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
    }

    // Read the current per-item snapshot up front so the next-delay computation and the
    // event payload that carries the snapshot forward see identical numbers.
    SagaItemAggregate? currentAgg = null;
    if (_itemRepository is not null) {
      currentAgg = await _itemRepository.GetAggregateForSagaAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    }
    var now = DateTimeOffset.UtcNow;

    // The run's locks (#1390, 5.3): progress renews them, and a lost one may cancel the run.
    var progressed = (currentAgg?.Completed ?? 0) + (currentAgg?.Failed ?? 0) > tick.LastObservedCompleted + tick.LastObservedFailed;
    await _keepLocksAsync(ctx, progressed, cancellationToken).ConfigureAwait(false);

    var (nextDelay, nextStallCount, shouldAbandon) = _computeAdaptiveNextDelay(tick, currentAgg, now);
    if (shouldAbandon) {
      return await _atTheStallLimitAsync(tick, ctx, currentAgg, now, cancellationToken).ConfigureAwait(false);
    }

    await _emitter.PublishAsync(_nextTick(tick, currentAgg, now, nextStallCount), now + nextDelay).ConfigureAwait(false);
    return WatchdogTickOutcome.ReArmed;
  }

  /// <summary>
  /// Re-drives a run the completion watchdog stalled: releases its stall claim and arms a fresh watchdog tick, with
  /// the whole stall budget, at once.
  /// </summary>
  /// <remarks>
  /// <para>
  /// An operator's act. The stall limit decided the run was not coming back on its own, and the stranded-saga sweep
  /// leaves it alone from then on. Once the cause is dealt with (a worker restored, an item re-dispatched), this puts
  /// the run back under the watchdog: the tick checks completion straight away, and a run still not moving stalls
  /// again only after <see cref="SagaOptions.MaxConsecutiveStalls"/> more stalls.
  /// </para>
  /// <para>
  /// A stalled run may be re-driven any number of times before its deadline, and a re-drive does not move the
  /// deadline: the saga's <c>AbandonAfter</c> says how long a run may take, not how long since someone last looked. A
  /// run whose ending is decided (abandoned at its deadline, canceled, completed or failed) is refused with
  /// <see cref="SagaRunClosedException"/>; a run that needs longer is started over (<see cref="StartOverAsync"/>).
  /// </para>
  /// <para>
  /// A run whose perspective recorded <see cref="SagaStatus.Stalled"/> is also skipped by the sweep on that status;
  /// move it back to running through the reset path as well. A run holding no stall claim is left as it is and nothing
  /// is armed, so calling this for a run that still has its chain cannot start a second one beside it.
  /// </para>
  /// </remarks>
  /// <param name="ctx">The stalled run.</param>
  /// <param name="cancellationToken">Cancels the re-drive.</param>
  /// <returns><see langword="true"/> when the run held a stall claim and was re-driven.</returns>
  /// <exception cref="SagaRunClosedException">The run is final or closed: its ending is decided and a re-drive cannot undo it.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:ReDrive_StalledRunBeforeItsDeadline_IsAllowedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:ReDrive_SagaNotStalled_ArmsNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:ReDrive_AbandonedRun_IsRefusedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:ReDrive_DoesNotMoveTheDeadlineAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:Operation_FinalOrClosedRun_IsRefusedAndPublishesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:ReDriveStalledSaga_FromABackgroundJob_ArmsATickAStrictReceiverAcceptsAsync</tests>
  public async Task<bool> ReDriveStalledSagaAsync(SagaContext ctx, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    await _refuseIfFinalAsync(ctx, cancellationToken).ConfigureAwait(false);
    if (!await _emitter.ReleaseClaimAsync(SagaStallGuard.ClaimKey(_sagaName, ctx.SagaId), cancellationToken).ConfigureAwait(false)) {
      return false;
    }
    await _emitter.PublishAsync(new SagaCompletionWatchdogTickEvent {
      StreamId = ctx.SagaId,
      SagaName = _sagaName,
      EntityId = ctx.EntityId,
      RescheduleCount = 0,
    }).ConfigureAwait(false);
    return true;
  }

  /// <summary>
  /// The watchdog's next tick: the same saga one reschedule later, carrying the progress observed now
  /// (none when there is no item repository to observe it from) and the stall count it continues with.
  /// </summary>
  private static SagaCompletionWatchdogTickEvent _nextTick(
      SagaCompletionWatchdogTickEvent tick, SagaItemAggregate? observed, DateTimeOffset now, int stallCount) => new() {
        StreamId = tick.StreamId,
        SagaName = tick.SagaName,
        EntityId = tick.EntityId,
        RescheduleCount = tick.RescheduleCount + 1,
        LastObservedAt = now,
        LastObservedCompleted = observed?.Completed ?? 0,
        LastObservedFailed = observed?.Failed ?? 0,
        ConsecutiveStallCount = stallCount,
      };

  /// <summary>
  /// What a tick does once the saga has made no progress across the whole stall limit: resolve what
  /// it can, complete the saga if nothing is left that could still move, and abandon it only when
  /// neither is possible.
  /// </summary>
  private async Task<WatchdogTickOutcome> _atTheStallLimitAsync(
      SagaCompletionWatchdogTickEvent tick, SagaContext ctx, SagaItemAggregate? currentAgg, DateTimeOffset now,
      CancellationToken cancellationToken) {
    var items = _itemRepository is null
      ? null
      : await _itemRepository.GetItemsAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);

    if (await _resolveStrandedItemsAsync(ctx, items, cancellationToken).ConfigureAwait(false) > 0) {
      // Stranded items were failed or re-dispatched. Complete now if that finished the saga, and
      // otherwise wake again with the stall count reset, so the new terminal events have time to
      // reach the projection before the saga is judged stuck a second time.
      if (_toTerminalOutcome(await _tryRecoverAsync(ctx, cancellationToken, tick).ConfigureAwait(false)) is { } endedAfterResolve) {
        return endedAfterResolve;
      }
      await _emitter.PublishAsync(_nextTick(tick, currentAgg, now, stallCount: 0), now + _options.MinWatchdogDelay).ConfigureAwait(false);
      return WatchdogTickOutcome.ReArmed;
    }

    if (await _tryCompleteWithUnstartedItemsAsync(ctx, items, cancellationToken).ConfigureAwait(false)) {
      return WatchdogTickOutcome.Recovered;
    }

    // Claimed, so the stall is recorded for every consumer, not only one whose perspective applies the event: the
    // sweep leaves a run holding this claim alone, and a tick from an older chain that reaches the stall limit again
    // publishes nothing. A stall is not final: nothing is signaled, the run's deadline still runs, and an operator
    // may re-drive it until then (ReDriveStalledSagaAsync).
    var stalled = new SagaCompletionStalledEvent {
      StreamId = tick.StreamId,
      SagaName = tick.SagaName,
      EntityId = tick.EntityId,
      RescheduleCount = tick.RescheduleCount,
    };
    await _emitter.PublishOnceAsync(SagaStallGuard.ClaimKey(_sagaName, ctx.SagaId), stalled, cancellationToken)
      .ConfigureAwait(false);
    return WatchdogTickOutcome.Stalled;
  }

  /// <summary>
  /// Completes a saga whose recorded items are all terminal but fewer than its total, counting the
  /// items that never got a row as failed.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A fan-out that stopped partway (its worker died after starting 337 of 350 items) leaves fewer item
  /// rows than the saga's total. The reconciler counts terminal rows against the total and can never
  /// reach it, and stranded-item resolution only reaches rows that exist, so the saga used to be
  /// abandoned with every finished item discarded. At the stall limit, with every recorded row
  /// terminal, nothing else can move: the items with no row were never going to start. The saga
  /// completes as <see cref="SagaStatus.CompletedWithFailures"/>, with failed = total − completed.
  /// </para>
  /// <para>
  /// This is the fallback. A service that overrides <see cref="LoadExpectedItemIdentifiersAsync"/> has
  /// each missing item failed by name first, which records which items did not run; this then applies
  /// only to what that could not name. A saga with no item row at all is not completed on this
  /// evidence and is abandoned, and neither is one whose total cannot be read.
  /// </para>
  /// <para>
  /// A row still Pending or Running here is one the store already records as terminal (any other would
  /// have been resolved first), so it counts as the store records it.
  /// </para>
  /// </remarks>
  private async Task<bool> _tryCompleteWithUnstartedItemsAsync(
      SagaContext ctx, IReadOnlyList<SagaItemModel>? items, CancellationToken cancellationToken) {
    if (items is not { Count: > 0 }) {
      return false;
    }
    var saga = await LoadProjectionAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    if (saga is not { TotalItems: > 0 }) {
      return false;
    }

    var completed = items.Count(i => i.State == SagaItemState.Completed);
    if (_terminalReader is not null) {
      foreach (var item in items.Where(i => !i.IsTerminal)) {
        var stored = await _terminalReader.CheckAsync(_itemStreams.StreamIdOf(ctx.SagaId, item.ItemIdentifier), cancellationToken)
          .ConfigureAwait(false);
        if (stored == SagaItemTerminalOutcome.Completed) {
          completed++;
        }
      }
    }

    // The recovery this tick ran first declined, so fewer than TotalItems items completed and the
    // difference is at least one.
    await CompleteSagaAsync(
      ctx, SagaStatus.CompletedWithFailures, completedByItemIdentifier: "watchdog",
      completed, saga.TotalItems - completed, saga.TotalItems, cancellationToken).ConfigureAwait(false);
    _markCompletionDispatched(ctx.SagaId);
    return true;
  }

  /// <summary>
  /// Marks the in-memory tracker once a recovery path has claimed the completion, so a late per-item
  /// terminal on this instance does not drive a second attempt.
  /// </summary>
  private void _markCompletionDispatched(Guid sagaId) {
    lock (_completionLock) {
      if (_completionTrackers.TryGetValue(sagaId, out var tracker)) {
        tracker.DispatchedCompletion = true;
      }
    }
  }

  /// <summary>
  /// The tick outcome that ends the watchdog chain for a recovery result, or <see langword="null"/>
  /// when the saga is still in progress and the tick goes on to re-arm, stall or abandon.
  /// </summary>
  private static WatchdogTickOutcome? _toTerminalOutcome(WatchdogRecoveryResult result) => result switch {
    WatchdogRecoveryResult.Recovered => WatchdogTickOutcome.Recovered,
    WatchdogRecoveryResult.AlreadyComplete => WatchdogTickOutcome.AlreadyComplete,
    WatchdogRecoveryResult.SagaNotFound => WatchdogTickOutcome.SagaNotFound,
    WatchdogRecoveryResult.AwaitingOperator => WatchdogTickOutcome.AwaitingOperator,
    WatchdogRecoveryResult.AwaitingQuiet => WatchdogTickOutcome.ReArmed,
    _ => null,
  };

  /// <summary>
  /// The sagas the stranded-saga sweep should consider: this service's incomplete sagas, each with its
  /// tenant.
  /// </summary>
  /// <remarks>
  /// Override to enumerate them from the saga projection, across tenants. The default returns none,
  /// and the sweep then does nothing for this saga, which is how every saga service behaved before
  /// the sweep existed. Returning sagas that are already complete is harmless; they are skipped. A
  /// closed run returned (its projection records the closure, or its closed claim is held) is given its
  /// reclaim trigger when it has none and none is coming, once (#2744).
  /// </remarks>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The incomplete sagas, each with its tenant.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs</tests>
  protected virtual Task<IReadOnlyList<IncompleteSaga>> LoadIncompleteSagasAsync(CancellationToken cancellationToken)
    => Task.FromResult<IReadOnlyList<IncompleteSaga>>([]);

  /// <inheritdoc cref="ISagaWatchdogParticipant.ArmStrandedSagasAsync"/>
  /// <remarks>
  /// <para>
  /// The sweep runs on a maintenance worker with no ambient scope, and one sweep crosses tenants. Each
  /// saga's work (its last-activity read, its aggregate read and the tick it arms) therefore runs inside
  /// that saga's tenant through <see cref="ISagaEventEmitter.RunInTenantAsync{TResult}"/>, so an item
  /// repository reading through a tenant-scoped lens sees the right tenant. A saga with no tenant is
  /// worked as the system for all tenants (#3162), so what it publishes carries a scope its receiver accepts.
  /// </para>
  /// <para>
  /// A failure in one saga's work is logged and the sweep moves on to the next saga, so one bad read
  /// cannot strand every saga swept after it; the failed saga is retried next cycle. Only the sweep's
  /// own cancellation stops it. The count returned is of ticks actually armed.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_OneSagasReadThrows_TheOthersAreStillArmedAndTheFailureIsLoggedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_CanceledMidSweep_StopsTheSweepAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_OperationCanceledWithoutTheSweepBeingCanceled_IsTreatedAsThatSagasFailureAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ItemRepositoryRequiresTenantScope_ReadsInTheSagasTenantAndArmsTheTickAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_SagasInDifferentTenants_EachIsReadAndArmedInItsOwnTenantAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_SagaWithNoTenant_IsReadAsTheSystemForAllTenantsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_TickLostAndSagaStillStranded_IsReArmedAfterTheInterval_NotBeforeAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_SeveralInstancesInOneInterval_ArmOneTickAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_TickStillComing_IsNotReArmedHoweverManyIntervalsHavePassedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_AbandonedSaga_IsNotReArmedInLaterIntervalsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ArmsARunningSaga_BesideOneHoldingItsAbandonmentClaimAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ClosedRunWithNoReclaimTrigger_IsGivenExactlyOneAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ClosedRunThatAlreadyHasItsTrigger_IsUntouchedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_AnotherInstanceArmsTheReclaimFirst_ThisOnePublishesNoneAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ClosedRunOfASagaThatKeepsItsProgress_IsGivenNoneAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ReclaimLookupCannotTell_ArmsNoReclaimAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ArmingAClosedRunsReclaimFails_IsLoggedAndTheOthersAreSweptAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:Sweep_ClosedRunWithNoTenant_ItsTriggerIsAcceptedByAStrictReceiver_AndTheRunIsReclaimedAsync</tests>
  public virtual async Task<int> ArmStrandedSagasAsync(ISagaWakeLookup wakes, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(wakes);

    // A stalled run is not coming back on its own, which is what the stall limit decided. Re-arming it once per
    // interval published its stall again each time and told an operator nothing new. The status covers a run whose
    // perspective records it (Abandoned too: a run an earlier release parked under that name is stalled); the stall
    // claim covers every run, including one whose perspective does not. Re-driving it is an explicit act:
    // ReDriveStalledSagaAsync.
    //
    // A closed run is not stranded either (#2690): its projection's closure, or its closed claim, read in the same
    // claim call as the stall claims, keeps it out.
    //
    // A closed run the sweep is given, by its projection or by its closed claim, is instead checked for its reclaim
    // trigger (#2744): one closed before reclaiming existed, or whose trigger failed to publish, is given one.
    var loaded = await LoadIncompleteSagasAsync(cancellationToken).ConfigureAwait(false);
    var candidates = loaded
      .Where(c => !c.Saga.CompletionEventDispatched
               && c.Saga.TotalItems > 0
               && c.Saga.ClosedAt is null)
      .ToList();
    var reclaims = _options.ProgressDispositionFor(_sagaName) != SagaProgressDisposition.Keep;
    List<IncompleteSaga> closedOnProjection = reclaims ? [.. loaded.Where(c => c.Saga.ClosedAt is not null)] : [];
    if (candidates.Count == 0 && closedOnProjection.Count == 0) {
      return 0;
    }
    var held = await _emitter.FindClaimedAsync(
        [.. candidates.SelectMany(c => _sweepClaimKeys(c.Saga.Id, reclaims)),
         .. closedOnProjection.Select(c => SagaReclaimGuard.ClaimKey(_sagaName, c.Saga.Id))], cancellationToken)
      .ConfigureAwait(false);
    if (reclaims) {
      await _armMissingReclaimsAsync(
          [.. closedOnProjection, .. candidates.Where(c => held.Contains(SagaClosedGuard.ClaimKey(_sagaName, c.Saga.Id)))],
          held, wakes, cancellationToken)
        .ConfigureAwait(false);
    }

    // A stalled run parked before deadlines existed has none, and no tick will come to arm it: the sweep arms it, so
    // the run is abandoned when its timeframe ends rather than parked for good.
    foreach (var (saga, tenantId) in candidates.Where(c => _isStalled(c.Saga, held) && !held.Contains(SagaDeadlineGuard.ClaimKey(_sagaName, c.Saga.Id)))) {
      await _sweepSafelyAsync(saga, tenantId, async ct => {
        await _armDeadlineAsync(_contextOf(saga), _initiatedAtOf(saga) ?? _options.TimeProvider.GetUtcNow(), ct).ConfigureAwait(false);
        return true;
      }, cancellationToken).ConfigureAwait(false);
    }

    candidates.RemoveAll(c => _isStalled(c.Saga, held) || held.Contains(SagaClosedGuard.ClaimKey(_sagaName, c.Saga.Id)));
    if (candidates.Count == 0) {
      return 0;
    }

    // One question for the whole set. Unknown is answered as "a tick is coming": arming beside a live
    // chain doubles it forever, while leaving a stranded saga for the next sweep costs one interval.
    var pending = await wakes.WithPendingWakeAsync([.. candidates.Select(c => c.Saga.Id)], cancellationToken)
      .ConfigureAwait(false);
    if (pending is null) {
      return 0;
    }

    var now = _options.TimeProvider.GetUtcNow();
    var armed = 0;
    foreach (var (saga, tenantId) in candidates.Where(c => !pending.Contains(c.Saga.Id))) {
      if (await _sweepSafelyAsync(saga, tenantId, ct => _sweepOneAsync(saga, tenantId, now, ct), cancellationToken).ConfigureAwait(false)) {
        armed++;
      }
    }
    return armed;
  }

  /// <summary>
  /// Runs one run's share of the sweep inside the run's tenant. A failure is that run's alone: it is logged and retried
  /// next cycle, and the runs after it are still swept. Only the sweep's own cancellation stops the sweep.
  /// </summary>
  /// <returns>What the work returned, or <see langword="false"/> when it failed.</returns>
  private async Task<bool> _sweepSafelyAsync(
      BaseSagaModel saga, string? tenantId, Func<CancellationToken, Task<bool>> work, CancellationToken cancellationToken) {
    try {
      return await _emitter.RunInTenantAsync(tenantId, work, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
      LogStrandedSagaSweepFailed(_logger, _sagaName, saga.Id, tenantId, ex);
      return false;
    }
  }

  /// <summary>
  /// The claims the sweep reads for a run, in one call for every candidate: its stall and its closure, which keep it
  /// out, its deadline, which a stalled run without one is given, and, unless the saga keeps its progress, its reclaim,
  /// which a run its closed claim shows as closed is given when it has none.
  /// </summary>
  private string[] _sweepClaimKeys(Guid sagaId, bool reclaims) => reclaims
    ? [SagaStallGuard.ClaimKey(_sagaName, sagaId), SagaClosedGuard.ClaimKey(_sagaName, sagaId), SagaDeadlineGuard.ClaimKey(_sagaName, sagaId),
       SagaReclaimGuard.ClaimKey(_sagaName, sagaId)]
    : [SagaStallGuard.ClaimKey(_sagaName, sagaId), SagaClosedGuard.ClaimKey(_sagaName, sagaId), SagaDeadlineGuard.ClaimKey(_sagaName, sagaId)];

  /// <summary>The run a projection row describes; a row with no entity names the empty one.</summary>
  private static SagaContext _contextOf(BaseSagaModel saga) => new(saga.Id, saga.EntityId ?? Guid.Empty);

  /// <summary>Whether the run is stalled: by its projection's status, or by its stall claim.</summary>
  private bool _isStalled(BaseSagaModel saga, IReadOnlySet<string> held) =>
    saga.Status is SagaStatus.Stalled or SagaStatus.Abandoned || held.Contains(SagaStallGuard.ClaimKey(_sagaName, saga.Id));

  /// <summary>
  /// One saga's share of the sweep, run inside its tenant: arms a tick when it has been idle past the guard.
  /// </summary>
  private async Task<bool> _sweepOneAsync(
      BaseSagaModel saga, string? tenantId, DateTimeOffset now, CancellationToken cancellationToken) {
    var lastActivity = await _lastActivityAsync(saga, cancellationToken).ConfigureAwait(false);
    if (now - lastActivity < _options.StrandedSagaIdleGuard) {
      return false;
    }
    return await _armStrandedAsync(saga, tenantId, lastActivity, now, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The newest change to the saga or any of its items.</summary>
  private async Task<DateTimeOffset> _lastActivityAsync(BaseSagaModel saga, CancellationToken cancellationToken) {
    var itemActivity = _itemRepository is null
      ? null
      : await _itemRepository.GetLastActivityAsync(saga.Id, cancellationToken).ConfigureAwait(false);
    return itemActivity > saga.UpdatedAt ? itemActivity.Value : saga.UpdatedAt;
  }

  /// <summary>
  /// Arms one tick for a stranded saga, already at the stall limit: the saga has been still for longer
  /// than a whole stall count, so the tick resolves stranded items on arrival instead of serving that
  /// count again. Claimed on the saga, the time of its last change and the number of whole
  /// <see cref="SagaOptions.StrandedSagaRearmInterval"/>s it has been still since, so every instance and
  /// restart sweeping the same stop in one interval arrive at one tick, a saga that moves and stops
  /// again gets one more, and a saga whose tick was lost gets another once per interval (#935).
  /// </summary>
  /// <remarks>
  /// The first interval keeps the key the sweep used before re-arming existed, so a saga already armed
  /// by an earlier version in that interval is not armed twice.
  /// </remarks>
  private async Task<bool> _armStrandedAsync(
      BaseSagaModel saga, string? tenantId, DateTimeOffset lastActivity, DateTimeOffset now, CancellationToken cancellationToken) {
    var agg = _itemRepository is null
      ? null
      : await _itemRepository.GetAggregateForSagaAsync(saga.Id, cancellationToken).ConfigureAwait(false);
    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = saga.Id,
      SagaName = _sagaName,
      EntityId = _contextOf(saga).EntityId,
      LastObservedAt = now,
      LastObservedCompleted = agg?.Completed ?? saga.CompletedItems,
      LastObservedFailed = agg?.Failed ?? saga.FailedItems,
      ConsecutiveStallCount = Math.Max(0, _options.MaxConsecutiveStalls - 1),
    };
    var rearm = (now - lastActivity).Ticks / _options.StrandedSagaRearmInterval.Ticks;
    var claimKey = $"saga-watchdog-sweep:{_sagaName}:{saga.Id:N}:{lastActivity.UtcTicks}";
    if (rearm > 0) {
      claimKey += $":rearm-{rearm}";
    }
    return await _emitter.PublishOnceInTenantAsync(tenantId, claimKey, tick, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Why a stranded item is failed; carried on the item's failed event.</summary>
  private const string STRANDED_ITEM_MESSAGE =
    "No terminal event was recorded for this item across every watchdog check before the stall limit; " +
    "the worker processing it was most likely lost.";

  /// <summary>Why an expected item that never got a row is failed; carried on the item's failed event.</summary>
  private const string UNSTARTED_ITEM_MESSAGE =
    "The item never started: no item row or terminal event was recorded for it before the stall limit, " +
    "so the fan-out that would have started it was most likely lost.";

  /// <summary>
  /// Resolves items left non-terminal once the saga has made no progress across the stall limit.
  /// </summary>
  /// <remarks>
  /// <para>
  /// At the stall limit no item has moved across every watchdog check. An item still
  /// non-terminal then, with no terminal event in its per-item stream either, was being processed by a worker
  /// that no longer exists: the message that would finish it went with the worker, so nothing will
  /// retry it and nothing will dead-letter it. Left alone, the saga could only be abandoned —
  /// discarding every item that did finish.
  /// </para>
  /// <para>
  /// Each such item is offered to <see cref="TryRedriveStrandedItemAsync"/>; one that is not
  /// re-dispatched is failed with a reason, so the saga completes with the failure visible instead of
  /// hanging on it. An item the store already records as terminal is skipped: there the projection
  /// is merely behind, which the reconciler resolves. Without an item repository nothing can be
  /// enumerated, and the saga is abandoned exactly as before.
  /// </para>
  /// <para>
  /// When the service can say which items the saga was started with
  /// (<see cref="LoadExpectedItemIdentifiersAsync"/>), each one with no row at all is resolved the same
  /// way, as an item that never started.
  /// </para>
  /// </remarks>
  /// <returns>How many items were failed or re-dispatched.</returns>
  private async Task<int> _resolveStrandedItemsAsync(
      SagaContext ctx, IReadOnlyList<SagaItemModel>? items, CancellationToken cancellationToken) {
    if (items is null) {
      return 0;
    }

    var resolved = 0;
    foreach (var item in items.Where(i => i.State is SagaItemState.Pending or SagaItemState.Running)) {
      var details = $"Started {item.StartedAt:O}; attempts {item.AttemptCount}; state {item.State}.";
      resolved += await _resolveItemAsync(ctx, item, STRANDED_ITEM_MESSAGE, details, cancellationToken).ConfigureAwait(false);
    }

    var expected = await LoadExpectedItemIdentifiersAsync(ctx, cancellationToken).ConfigureAwait(false);
    if (expected is not null) {
      var recorded = items.Select(i => i.ItemIdentifier).ToHashSet(StringComparer.Ordinal);
      foreach (var identifier in expected.Where(id => !recorded.Contains(id)).Distinct(StringComparer.Ordinal)) {
        var unstarted = new SagaItemModel {
          SagaId = ctx.SagaId,
          SagaName = _sagaName,
          ItemIdentifier = identifier,
          State = SagaItemState.Pending,
        };
        resolved += await _resolveItemAsync(ctx, unstarted, UNSTARTED_ITEM_MESSAGE, "No item row was recorded for it.", cancellationToken)
          .ConfigureAwait(false);
      }
    }
    return resolved;
  }

  /// <summary>
  /// Re-drives or fails one item that nothing will finish, unless the store already records it as
  /// terminal.
  /// </summary>
  /// <returns>1 when the item was re-dispatched or failed, 0 when the store already had it.</returns>
  private async Task<int> _resolveItemAsync(
      SagaContext ctx, SagaItemModel item, string message, string details, CancellationToken cancellationToken) {
    if (_terminalReader is not null) {
      var stored = await _terminalReader.CheckAsync(_itemStreams.StreamIdOf(ctx.SagaId, item.ItemIdentifier), cancellationToken)
        .ConfigureAwait(false);
      if (stored != SagaItemTerminalOutcome.NotTerminal) {
        return 0;
      }
    }

    if (!await TryRedriveStrandedItemAsync(ctx, item, cancellationToken).ConfigureAwait(false)) {
      await FailItemAsync(ctx, item.ItemIdentifier, message, details, item.DisplayName, cancellationToken).ConfigureAwait(false);
    }
    return 1;
  }

  /// <summary>
  /// The identifiers of every item the saga was started with, or <see langword="null"/> when this
  /// service cannot say.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Consulted only at the watchdog's stall limit. An item listed here with no item row at all was
  /// never started: the fan-out that would have started it stopped partway, typically because its
  /// worker died. Each such item is offered to <see cref="TryRedriveStrandedItemAsync"/> and, if not
  /// re-dispatched, failed with a reason, exactly as an item whose worker was lost is, so the saga can
  /// complete with every failure visible against the item that failed.
  /// </para>
  /// <para>
  /// Override when the identifiers can be read back, for example from the saga's initiation event or
  /// the command that started it. The default returns <see langword="null"/>; the watchdog then
  /// counts the items with no row as failed, without naming them, once every recorded row is terminal.
  /// </para>
  /// </remarks>
  /// <param name="ctx">The saga.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The expected item identifiers, or <see langword="null"/>.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#items-that-never-started</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_ExpectedItemsKnown_FailsEachItemThatNeverGotARowAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_ItemsWithNoRow_AreFailedAndTheSagaCompletesAsync</tests>
  protected virtual Task<IReadOnlyList<string>?> LoadExpectedItemIdentifiersAsync(SagaContext ctx, CancellationToken cancellationToken)
    => Task.FromResult<IReadOnlyList<string>?>(null);

  /// <summary>
  /// Offers a stranded item back to the saga service before it is failed.
  /// </summary>
  /// <remarks>
  /// Called when the saga has made no progress across the watchdog's stall limit and this item has no
  /// terminal event anywhere — its worker was most likely lost. A service that can safely re-dispatch
  /// the item's work (its handler is idempotent) should do so and return <see langword="true"/>; the
  /// item then stays in progress and the watchdog keeps watching. The default returns
  /// <see langword="false"/>, and the item is failed with a reason so the saga can finish.
  /// </remarks>
  /// <param name="ctx">The saga the item belongs to.</param>
  /// <param name="item">The stranded item, as the item projection last recorded it.</param>
  /// <param name="cancellationToken">Cancels the attempt.</param>
  /// <returns><see langword="true"/> when the item's work was re-dispatched.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-items</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_ConsumerRedrivesTheItem_ItIsNotFailedAsync</tests>
  protected virtual Task<bool> TryRedriveStrandedItemAsync(SagaContext ctx, SagaItemModel item, CancellationToken cancellationToken)
    => Task.FromResult(false);

  /// <summary>
  /// Adaptive next-tick delay computation. Three branches:
  /// <list type="bullet">
  /// <item><description><b>First tick (no snapshot):</b> use <see cref="ComputeInitialWatchdogBudget"/>
  ///   over the current item total — the same "expected completion + slack" heuristic the
  ///   initial post-Initiate tick uses. Stall count stays at 0 because we haven't yet measured a
  ///   delta to compare against.</description></item>
  /// <item><description><b>Progress observed (delta &gt; 0):</b> compute items-per-second from
  ///   <c>delta / elapsed</c>, project remaining work to an ETA, add the configured safety margin.
  ///   Stall count resets to 0 — a saga that's moving doesn't trigger the abandon counter even
  ///   if it's moving slowly.</description></item>
  ///   <item><description><b>No progress (delta == 0):</b> increment stall count. If it reaches
  ///   <see cref="SagaOptions.MaxConsecutiveStalls"/> return <c>shouldAbandon=true</c>. Otherwise
  ///   widen the next interval by <c>MinWatchdogDelay * Multiplier^stallCount</c> — only stuck
  ///   sagas back off exponentially.</description></item>
  /// </list>
  /// The returned delay is always clamped to
  /// <c>[MinWatchdogDelay, MaxWatchdogDelay]</c> so a very fast burst or a near-zero rate
  /// can't produce an unbounded interval.
  /// </summary>
  private (TimeSpan delay, int nextStallCount, bool shouldAbandon) _computeAdaptiveNextDelay(
      SagaCompletionWatchdogTickEvent tick,
      SagaItemAggregate? agg,
      DateTimeOffset now) {
    var min = _options.MinWatchdogDelay;
    var max = _options.MaxWatchdogDelay;

    // Branch 1: no prior measurement (the post-Initiate tick was the first; this is its re-arm).
    if (tick.LastObservedAt is not { } lastAt) {
      var initial = ComputeInitialWatchdogBudget(agg?.Total ?? 0);
      return (_clamp(initial, min, max), 0, false);
    }

    var previousTerminal = tick.LastObservedCompleted + tick.LastObservedFailed;
    var currentTerminal = (agg?.Completed ?? 0) + (agg?.Failed ?? 0);
    var delta = currentTerminal - previousTerminal;

    // Branch 2: progress made — ETA-based.
    if (delta > 0 && agg is not null) {
      var elapsed = now - lastAt;
      if (elapsed > TimeSpan.Zero) {
        var rate = delta / elapsed.TotalSeconds;
        var remaining = agg.Total - currentTerminal;
        if (rate > 0 && remaining > 0) {
          var eta = TimeSpan.FromSeconds(remaining / rate) + _options.WatchdogSafetyMargin;
          return (_clamp(eta, min, max), 0, false);
        }
      }
      // Degenerate rate (clock skew, instantaneous burst): fall through to "everything's done"
      // semantics — use the floor so the next tick double-checks completion quickly.
      return (min, 0, false);
    }

    // Branch 3: stall — no terminal events landed between ticks.
    var nextStallCount = tick.ConsecutiveStallCount + 1;
    if (nextStallCount >= _options.MaxConsecutiveStalls) {
      return (TimeSpan.Zero, nextStallCount, shouldAbandon: true);
    }
    var multiplier = Math.Pow(_options.StallBackoffMultiplier, nextStallCount);
    var stalledDelay = TimeSpan.FromTicks((long)(min.Ticks * multiplier));
    return (_clamp(stalledDelay, min, max), nextStallCount, false);
  }

  private static TimeSpan _clamp(TimeSpan value, TimeSpan min, TimeSpan max) {
    if (value < min) {
      return min;
    }
    return value > max ? max : value;
  }

  /// <summary>
  /// The refusal gate: throws <see cref="SagaRunClosedException"/> when the run is final or closed.
  /// </summary>
  private async Task _refuseIfFinalAsync(SagaContext ctx, CancellationToken cancellationToken, string? lateItem = null) {
    var state = await _finalityAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    if (state >= SagaRunState.Final) {
      if (lateItem is not null) {
        // An item that reports after its run ended: refused, and made visible, since what it did outside its
        // transaction may need compensating.
        LogLateItem(_logger, _sagaName, ctx.SagaId, lateItem, state, null);
        _options.Metrics?.ItemsAfterFinal.Add(1, new KeyValuePair<string, object?>("saga_name", _sagaName));
      }
      throw new SagaRunClosedException(_sagaName, ctx.SagaId, isClosed: state == SagaRunState.Closed);
    }
  }

  /// <summary>
  /// Whether the run is open, final or closed: from the gate's memory when it has a current answer, otherwise from one
  /// read of the run's finality and closed claims, which it then remembers (an open answer for
  /// <see cref="SagaOptions.RunStateCacheTtl"/>, a final or closed one for good).
  /// </summary>
  private async Task<SagaRunState> _finalityAsync(Guid sagaId, CancellationToken cancellationToken) {
    var now = _options.TimeProvider.GetUtcNow();
    if (_options.RunStateCache.TryGet(_sagaName, sagaId, now) is { } remembered) {
      return remembered;
    }
    var finalityKey = SagaFinalityGuard.ClaimKey(_sagaName, sagaId);
    var closedKey = SagaClosedGuard.ClaimKey(_sagaName, sagaId);
    var held = await _emitter.FindClaimedAsync([finalityKey, closedKey], cancellationToken).ConfigureAwait(false);
    if (held.Contains(closedKey)) {
      _remember(sagaId, SagaRunState.Closed);
      return SagaRunState.Closed;
    }
    if (held.Contains(finalityKey)) {
      _remember(sagaId, SagaRunState.Final);
      return SagaRunState.Final;
    }
    _options.RunStateCache.Set(_sagaName, sagaId, SagaRunState.Open, now + _options.RunStateCacheTtl);
    return SagaRunState.Open;
  }

  /// <summary>Remembers, for good, that the run is final or closed.</summary>
  private void _remember(Guid sagaId, SagaRunState state) => _options.RunStateCache.Set(_sagaName, sagaId, state, until: null);

  /// <summary>
  /// Where a run stands, from its claims: <see cref="SagaRunState.Closed"/>, <see cref="SagaRunState.Final"/>,
  /// <see cref="SagaRunState.Stalled"/> or <see cref="SagaRunState.Open"/>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// One read of the run's closed, finality and stall claims, which are the authority on the run whatever
  /// its projection says; a run this instance closed answers without a read. Closed outranks final, and
  /// final outranks stalled.
  /// </para>
  /// <para>
  /// For code that calls <see cref="SagaItemCompletionReconciler"/> directly: check that the run is open
  /// first, because a closed run's item progress may already be reclaimed and the reconciler would read a
  /// missing terminal event as "not terminal".
  /// </para>
  /// </remarks>
  /// <param name="ctx">The run.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The run's state.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#run-state</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:GetRunState_IsReadFromTheRunsClaimsInOneCallAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:ClosedOnThisInstance_RunStateAndRecoveryReadNothingAsync</tests>
  public async Task<SagaRunState> GetRunStateAsync(SagaContext ctx, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    if (_isClosedHere(ctx.SagaId)) {
      return SagaRunState.Closed;
    }
    var stallKey = SagaStallGuard.ClaimKey(_sagaName, ctx.SagaId);
    var finalityKey = SagaFinalityGuard.ClaimKey(_sagaName, ctx.SagaId);
    var closedKey = SagaClosedGuard.ClaimKey(_sagaName, ctx.SagaId);
    var held = await _emitter.FindClaimedAsync([stallKey, finalityKey, closedKey], cancellationToken).ConfigureAwait(false);
    if (held.Contains(closedKey)) {
      return SagaRunState.Closed;
    }
    if (held.Contains(finalityKey)) {
      return SagaRunState.Final;
    }
    return held.Contains(stallKey) ? SagaRunState.Stalled : SagaRunState.Open;
  }

  /// <summary>
  /// Decides the run's ending as a completion, under the run's one finality claim, and runs that ending's
  /// follow-ups behind it: continuations, the outcome signal, and then the closing of the books.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The completion event is published under <see cref="SagaFinalityGuard.ClaimKey"/> with the holder id
  /// naming <paramref name="finalStatus"/>, so concurrent terminal handlers collapse to one emission and a
  /// later reader can tell which ending won. A caller that loses runs the follow-ups only when the holder
  /// is a completion (whose winner may have died before them), and does nothing when it cannot tell.
  /// </para>
  /// <para>
  /// A closed run is never completed again: its closed claim, never pruned, is read first, so a completion
  /// arriving after the finality claim was pruned on the claim retention publishes nothing.
  /// </para>
  /// <para>
  /// The books close (<see cref="SagaClosedEvent"/> under <see cref="SagaClosedGuard.ClaimKey"/>) only once
  /// every follow-up succeeded. A failed follow-up or close is logged and does not fail the completion;
  /// the run is then final but not closed, and the next watchdog tick finishes it.
  /// </para>
  /// </remarks>
  /// <returns><c>true</c> if this caller won the finality claim and published the completion; <c>false</c> otherwise.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#one-claim-decides-how-a-run-ends</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletedRun_IsClosedWithTheBooksOnTheClosingEventAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletionLoser_HolderIsACompletion_FinishesTheFollowUpsAndClosesAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletionLoser_HolderUnknown_PublishesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:Completion_ClosedRun_PublishesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletedRun_FollowUpFailed_IsFinalButNotClosedAsync</tests>
  public async Task<bool> CompleteSagaAsync(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    var closedKey = SagaClosedGuard.ClaimKey(_sagaName, ctx.SagaId);
    if (_isClosedHere(ctx.SagaId)
        || (await _emitter.FindClaimedAsync([closedKey], cancellationToken).ConfigureAwait(false)).Contains(closedKey)) {
      _markClosedHere(ctx.SagaId);
      return false;
    }

    var finalAt = _options.TimeProvider.GetUtcNow();
    var evt = BuildCompletedEvent(ctx, finalStatus, completedByItemIdentifier, completedItems, failedItems, totalItems, DateTimeOffset.UtcNow);
    var finalityKey = SagaFinalityGuard.ClaimKey(_sagaName, ctx.SagaId);
    var won = await _emitter.PublishOnceAsync(
      finalityKey, evt, SagaFinalityGuard.HolderId(_sagaName, ctx.SagaId, finalStatus), cancellationToken).ConfigureAwait(false);
    var ending = finalStatus;
    if (!won) {
      var holder = await _emitter.GetClaimHolderAsync(finalityKey, cancellationToken).ConfigureAwait(false);
      if (SagaFinalityGuard.EndingOf(_sagaName, ctx.SagaId, holder) is not { } decided
          || !SagaFinalityGuard.IsCompletion(decided)) {
        // A cancel, or an ending this release cannot name, won the run: its follow-ups are not ours.
        _remember(ctx.SagaId, SagaRunState.Final);
        return false;
      }
      ending = decided;
    } else {
      _countEnding(finalStatus);
    }
    _remember(ctx.SagaId, SagaRunState.Final);
    await _releaseRunLocksAsync(ctx).ConfigureAwait(false);

    if (await _runFollowUpsAsync(ctx, ending, cancellationToken).ConfigureAwait(false)) {
      try {
        await _closeAsync(ctx, ending, new ClosingCounts(totalItems, completedItems, failedItems), finalAt, projection: null, cancellationToken)
          .ConfigureAwait(false);
      } catch (Exception ex) {
        LogCloseFailed(_logger, _sagaName, ctx.SagaId, ending, ex);
      }
    }
    return won;
  }

  /// <summary>The counts a closing event records.</summary>
  private readonly record struct ClosingCounts(int Total, int Completed, int Failed);

  /// <summary>The tag every saga instrument carries.</summary>
  private KeyValuePair<string, object?> _sagaNameTag => new("saga_name", _sagaName);

  /// <summary>
  /// Counts the ending a completion won the run with (#3500): a fail fast on <c>whizbang.sagas.failed</c>, a run that
  /// reached its end on <c>whizbang.sagas.completed</c> tagged by its final status. Counted only by the completion
  /// that won the finality claim, so a run is counted once however many instances complete it.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:Completion_ThatWinsTheRun_IsCountedOnce_TaggedByItsFinalStatusAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:FailFast_ThatWinsTheRun_IsCountedAsFailed_NotAsCompletedAsync</tests>
  private void _countEnding(SagaStatus ending) {
    if (ending == SagaStatus.Failed) {
      _options.Metrics?.SagasFailed.Add(1, _sagaNameTag);
    } else if (ending is SagaStatus.Completed or SagaStatus.CompletedWithFailures) {
      _options.Metrics?.SagasCompleted.Add(1, _sagaNameTag, new KeyValuePair<string, object?>("final_status", ending.ToString()));
    }
  }

  /// <summary>
  /// Records a run whose books this instance closed (#3500): its item counts, and its duration from initiation to its
  /// ending when the initiation time is known. Recorded under the closed claim, so once per run.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:ClosingTheBooks_RecordsTheRunsDurationAndItemCountsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:ClosingTheBooks_InitiationTimeUnknown_RecordsTheItemCountsAndNoDurationAsync</tests>
  private void _recordClosedRun(SagaClosedEvent closed) {
    if (_options.Metrics is not { } metrics) {
      return;
    }
    metrics.ItemsCompletedPerSaga.Record(closed.CompletedItems, _sagaNameTag);
    metrics.ItemsFailedPerSaga.Record(closed.FailedItems, _sagaNameTag);
    if (closed.InitiatedAt is { } initiatedAt) {
      metrics.SagaDurationSeconds.Record((closed.FinalAt - initiatedAt).TotalSeconds, _sagaNameTag,
        new KeyValuePair<string, object?>("final_status", closed.FinalStatus.ToString()));
    }
  }

  /// <summary>
  /// A decided ending's follow-ups: continuations, then the outcome signal. Each is claimed on its own and
  /// a failure in either is logged, not thrown.
  /// </summary>
  /// <returns>Whether every follow-up succeeded, so the books may close.</returns>
  private async Task<bool> _runFollowUpsAsync(SagaContext ctx, SagaStatus ending, CancellationToken cancellationToken) {
    var continued = await _requestContinuationsAsync(ctx, ending, cancellationToken).ConfigureAwait(false);
    var signaled = await _trySignalOutcomeAsync(ctx, ending, cancellationToken).ConfigureAwait(false);
    return continued && signaled;
  }

  /// <summary>
  /// Finishes a run whose ending was decided but whose books are not closed: the ending from the projection
  /// when it recorded one, otherwise from the finality claim's holder; its follow-ups; then the close.
  /// </summary>
  /// <remarks>
  /// A holder that names no ending, with no ending on the projection either, is left for an operator rather
  /// than guessed. A projection that says the completion was dispatched without a terminal status, and no
  /// readable holder, decides nothing and the tick ends as it did before closing existed.
  /// </remarks>
  private async Task<WatchdogRecoveryResult> _finishFinalRunAsync(
      SagaContext ctx, BaseSagaModel? saga, string finalityKey, SagaCompletionWatchdogTickEvent? tick,
      CancellationToken cancellationToken) {
    SagaStatus? ending = saga is { CompletionEventDispatched: true } && SagaFinalityGuard.IsEnding(saga.Status) ? saga.Status : null;
    if (ending is null) {
      var holder = await _emitter.GetClaimHolderAsync(finalityKey, cancellationToken).ConfigureAwait(false);
      ending = SagaFinalityGuard.EndingOf(_sagaName, ctx.SagaId, holder);
    }
    if (ending is not { } decided) {
      if (saga is { CompletionEventDispatched: true }) {
        return WatchdogRecoveryResult.AlreadyComplete;
      }
      LogFinalityUndetermined(_logger, _sagaName, ctx.SagaId, null);
      return WatchdogRecoveryResult.AwaitingOperator;
    }

    _markCompletionDispatched(ctx.SagaId);
    _remember(ctx.SagaId, SagaRunState.Final);
    await _releaseRunLocksAsync(ctx).ConfigureAwait(false);
    if (await _runFollowUpsAsync(ctx, decided, cancellationToken).ConfigureAwait(false)) {
      if (SagaFinalityGuard.IsStopped(decided)
          && await _awaitQuietAsync(ctx, saga, tick, cancellationToken).ConfigureAwait(false)) {
        return WatchdogRecoveryResult.AwaitingQuiet;
      }
      var counts = await _closingCountsAsync(ctx, saga, cancellationToken).ConfigureAwait(false);
      // Propagates: this tick ends the chain, so a failed close is retried by the tick's redelivery.
      await _closeAsync(ctx, decided, counts, saga?.CompletedAt ?? _options.TimeProvider.GetUtcNow(), new ProjectionRead(saga), cancellationToken)
        .ConfigureAwait(false);
    }
    return WatchdogRecoveryResult.AlreadyComplete;
  }

  /// <summary>
  /// Whether a canceled run's items are still settling: some item, or the projection, changed less than
  /// <see cref="SagaOptions.CanceledRunQuietPeriod"/> ago. When they are and a tick is asking, the next tick is armed a
  /// quiet period after that change. With nothing that records activity, the run is taken as quiet: the tick asking
  /// was itself armed a quiet period after the cancel.
  /// </summary>
  /// <returns><see langword="true"/> when the run is not yet quiet and must not close.</returns>
  private async Task<bool> _awaitQuietAsync(
      SagaContext ctx, BaseSagaModel? saga, SagaCompletionWatchdogTickEvent? tick, CancellationToken cancellationToken) {
    var itemActivity = _itemRepository is null
      ? null
      : await _itemRepository.GetLastActivityAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    var last = itemActivity;
    if (saga is not null && !(itemActivity > saga.UpdatedAt)) {
      last = saga.UpdatedAt;
    }
    var now = _options.TimeProvider.GetUtcNow();
    if (last is not { } changed || now - changed >= _options.CanceledRunQuietPeriod) {
      return false;
    }
    if (tick is not null) {
      await _emitter.PublishAsync(_nextTick(tick, null, now, stallCount: 0), changed + _options.CanceledRunQuietPeriod).ConfigureAwait(false);
    }
    return true;
  }

  /// <summary>
  /// The counts a repaired run closes with: the item rows' when an item repository is wired (the saga
  /// projection's counts can be stale when item events ride per-item streams), against the projection's
  /// declared total; otherwise the projection's; otherwise this instance's tracker.
  /// </summary>
  private async Task<ClosingCounts> _closingCountsAsync(SagaContext ctx, BaseSagaModel? saga, CancellationToken cancellationToken) {
    if (_itemRepository is not null) {
      var agg = await _itemRepository.GetAggregateForSagaAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
      var total = saga is { TotalItems: > 0 } ? saga.TotalItems : _trackedTotal(ctx.SagaId) ?? agg.Total;
      return new ClosingCounts(total, agg.Completed, agg.Failed);
    }
    if (saga is not null) {
      return new ClosingCounts(saga.TotalItems, saga.CompletedItems, saga.FailedItems);
    }
    lock (_completionLock) {
      return _completionTrackers.TryGetValue(ctx.SagaId, out var tracker)
        ? new ClosingCounts(tracker.Total, tracker.Completed, tracker.Failed)
        : default;
    }
  }

  /// <summary>The total this instance recorded at initiation, when it started the run.</summary>
  private int? _trackedTotal(Guid sagaId) {
    lock (_completionLock) {
      return _completionTrackers.TryGetValue(sagaId, out var tracker) ? tracker.Total : null;
    }
  }

  /// <summary>
  /// What a tick's recovery read learned about the run's deadline: whether it is armed (a run reaching the tick's
  /// read always says; one that never reaches it reads as armed, so nothing is armed for it), and when the projection
  /// says the run was initiated.
  /// </summary>
  private sealed class DeadlineRead {
    public bool Armed { get; set; } = true;
    public DateTimeOffset? InitiatedAt { get; set; }
  }

  /// <summary>A projection already read, possibly <see langword="null"/>, so closing does not read it again.</summary>
  private sealed record ProjectionRead(BaseSagaModel? Saga);

  /// <summary>
  /// Closes the run's books: publishes <see cref="SagaClosedEvent"/> under the run's closed claim, and
  /// records the closure in this instance's tracker.
  /// </summary>
  private async Task _closeAsync(
      SagaContext ctx, SagaStatus ending, ClosingCounts counts, DateTimeOffset finalAt, ProjectionRead? projection,
      CancellationToken cancellationToken) {
    var (failures, omitted) = await _failuresAsync(ctx, counts.Failed, cancellationToken).ConfigureAwait(false);
    var closed = new SagaClosedEvent {
      SagaName = _sagaName,
      EntityId = ctx.EntityId,
      StreamId = ctx.SagaId,
      FinalStatus = ending,
      Outcome = _outcomeOf(ending),
      Reason = _reasonFor(ending),
      InitiatedAt = await _initiatedAtAsync(ctx, projection, cancellationToken).ConfigureAwait(false),
      FinalAt = finalAt,
      ClosedAt = _options.TimeProvider.GetUtcNow(),
      TotalItems = counts.Total,
      CompletedItems = counts.Completed,
      FailedItems = counts.Failed,
      NotStartedItems = Math.Max(0, counts.Total - counts.Completed - counts.Failed),
      Failures = failures,
      FailuresOmitted = omitted,
      AbandonAfter = _options.AbandonAfterFor(_sagaName),
    };
    if (await _emitter.PublishOnceAsync(SagaClosedGuard.ClaimKey(_sagaName, ctx.SagaId), closed, cancellationToken).ConfigureAwait(false)) {
      _recordClosedRun(closed);
      // The instance that closed the books schedules the reclaim, in the same flush; one that lost the claim leaves it.
      await _scheduleReclaimAsync(ctx, closed.ClosedAt, cancellationToken).ConfigureAwait(false);
    }
    _markClosedHere(ctx.SagaId);
  }

  /// <summary>
  /// The failed items the closing event names, up to <see cref="SagaOptions.ClosingSummaryFailureLimit"/>,
  /// and how many failures it leaves out. Without an item repository none can be named.
  /// </summary>
  private async Task<(IReadOnlyList<SagaClosedItemFailure> Failures, int Omitted)> _failuresAsync(
      SagaContext ctx, int failedCount, CancellationToken cancellationToken) {
    if (_itemRepository is null) {
      return ([], failedCount);
    }
    var items = await _itemRepository.GetItemsAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    List<SagaClosedItemFailure> named = [.. items
      .Where(i => i.State == SagaItemState.Failed)
      .Take(_options.ClosingSummaryFailureLimit)
      .Select(i => new SagaClosedItemFailure(i.ItemIdentifier, i.ErrorMessage))];
    return (named, Math.Max(0, failedCount - named.Count));
  }

  /// <summary>
  /// When the run was initiated: as this instance recorded it, otherwise as its projection records it
  /// (read once here when no caller read it already), otherwise unknown.
  /// </summary>
  private async Task<DateTimeOffset?> _initiatedAtAsync(SagaContext ctx, ProjectionRead? projection, CancellationToken cancellationToken) {
    lock (_completionLock) {
      if (_completionTrackers.TryGetValue(ctx.SagaId, out var tracker) && tracker.InitiatedAt is { } initiated) {
        return initiated;
      }
    }
    var saga = projection is null
      ? await LoadProjectionAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false)
      : projection.Saga;
    return _initiatedAtOf(saga);
  }

  /// <summary>When the projection says the run was initiated, or <see langword="null"/> when it does not say.</summary>
  private static DateTimeOffset? _initiatedAtOf(BaseSagaModel? saga) =>
    saga is { CreatedAt: var created } && created != default ? created : null;

  /// <summary>Whether this instance closed the run, or saw it closed.</summary>
  private bool _isClosedHere(Guid sagaId) {
    lock (_completionLock) {
      return _completionTrackers.TryGetValue(sagaId, out var tracker) && tracker.Closed;
    }
  }

  /// <summary>
  /// Records in this instance's tracker that the run is closed, so per-item recovery on this instance ends
  /// without a read. A run this instance never tracked gains no entry.
  /// </summary>
  private void _markClosedHere(Guid sagaId) {
    _remember(sagaId, SagaRunState.Closed);
    lock (_completionLock) {
      if (_completionTrackers.TryGetValue(sagaId, out var tracker)) {
        tracker.Closed = true;
        tracker.DispatchedCompletion = true;
      }
    }
  }

  /// <summary>
  /// Cancels the run: decides its ending as <see cref="SagaStatus.Canceled"/> under the run's one finality claim,
  /// signals the rollback at once for every saga, refuses the run's new work from then on, and closes its books once its
  /// in-flight items are quiet.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The steps: <see cref="SagaCanceledEvent"/> is published under the finality claim (the completion claim, so a
  /// completion in flight, on this release or the previous one, publishes nothing once the cancel won); continuations
  /// whose trigger names <see cref="SagaContinuationTriggers.Canceled"/> are requested; <see cref="SagaRolledBackEvent"/>
  /// with <c>FinalStatus = Canceled</c> and <paramref name="reason"/> is published under the outcome claim, whether or
  /// not the saga declared <c>[SignalsOutcome]</c>; and a watchdog tick is armed
  /// <see cref="SagaOptions.CanceledRunQuietPeriod"/> ahead, which closes the run once no item has moved for that long.
  /// </para>
  /// <para>
  /// A failed rollback signal is logged and does not undo the cancel: the run is final, and the watchdog's repair
  /// signals it again. A run that is already final or closed is left as it is: the result says which ending won.
  /// </para>
  /// </remarks>
  /// <param name="ctx">The run.</param>
  /// <param name="reason">Why the run is canceled, for the compensators and the audit trail. Required.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns>What the cancel decided.</returns>
  /// <exception cref="ArgumentException"><paramref name="reason"/> is blank.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_Repeated_IsAlreadyCanceledAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_CommittedRun_IsAlreadyFinalAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_FinalOrClosedRun_ReportsHowItStandsAndPublishesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_SagaWithoutSignalsOutcome_StillSignalsRollbackAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_SignalFails_IsLoggedAndTheCancelStandsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaFinalityTests.cs:CancelAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaFinalityTests.cs:OlderReleaseCompleter_LosesToACancelOnTheSameKeyAsync</tests>
  public async Task<SagaCancelResult> CancelSagaAsync(SagaContext ctx, string reason, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    cancellationToken.ThrowIfCancellationRequested();
    var finalityKey = SagaFinalityGuard.ClaimKey(_sagaName, ctx.SagaId);
    // A closed run is never canceled, even once its finality claim was pruned on the claim retention.
    var closed = await _isClosedAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    if (!closed) {
      var now = _options.TimeProvider.GetUtcNow();
      var canceled = new SagaCanceledEvent {
        SagaName = _sagaName,
        EntityId = ctx.EntityId,
        StreamId = ctx.SagaId,
        Reason = reason,
        RequestedAt = now,
      };
      if (await _emitter.PublishOnceAsync(
            finalityKey, canceled, SagaFinalityGuard.HolderId(_sagaName, ctx.SagaId, SagaStatus.Canceled), cancellationToken)
          .ConfigureAwait(false)) {
        await _followStopAsync(ctx, SagaStatus.Canceled, reason, now, cancellationToken).ConfigureAwait(false);
        return new SagaCancelResult(SagaCancelStatus.Canceled, SagaStatus.Canceled, IsClosed: false);
      }
      closed = await _isClosedAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    }

    var ending = SagaFinalityGuard.EndingOf(
      _sagaName, ctx.SagaId, await _emitter.GetClaimHolderAsync(finalityKey, cancellationToken).ConfigureAwait(false));
    return new SagaCancelResult(
      ending == SagaStatus.Canceled ? SagaCancelStatus.AlreadyCanceled : SagaCancelStatus.AlreadyFinal, ending, closed);
  }

  /// <summary>Whether the run is closed: on this instance's record, or by its closed claim.</summary>
  private async Task<bool> _isClosedAsync(Guid sagaId, CancellationToken cancellationToken) {
    var closedKey = SagaClosedGuard.ClaimKey(_sagaName, sagaId);
    return _isClosedHere(sagaId)
      || (await _emitter.FindClaimedAsync([closedKey], cancellationToken).ConfigureAwait(false)).Contains(closedKey);
  }

  /// <summary>
  /// A won cancel's or abandonment's follow-ups: refuse new work, request the continuations that name the ending,
  /// signal the rollback, arm the closing tick a quiet period ahead.
  /// </summary>
  private async Task _followStopAsync(
      SagaContext ctx, SagaStatus ending, string reason, DateTimeOffset now, CancellationToken cancellationToken) {
    _remember(ctx.SagaId, SagaRunState.Final);
    _markCompletionDispatched(ctx.SagaId);
    await _releaseRunLocksAsync(ctx).ConfigureAwait(false);
    await _requestContinuationsAsync(ctx, ending, cancellationToken).ConfigureAwait(false);
    try {
      await _publishOutcomeAsync(ctx, SagaOutcome.Rollback, ending, reason, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) {
      LogOutcomeSignalFailed(_logger, _sagaName, ctx.SagaId, ending, ex);
    }
    await _emitter.PublishAsync(new SagaCompletionWatchdogTickEvent {
      StreamId = ctx.SagaId,
      SagaName = _sagaName,
      EntityId = ctx.EntityId,
      RescheduleCount = 0,
    }, now + _options.CanceledRunQuietPeriod).ConfigureAwait(false);
  }

  /// <summary>
  /// Abandons the run its deadline names, when the run is still not final: decides its ending as
  /// <see cref="SagaStatus.Abandoned"/> under the run's one finality claim and then does what a cancel does, with the
  /// framework as the caller.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <see cref="SagaAbandonedEvent"/> is published under the finality claim, so a completion or a cancel that won first
  /// keeps the run and this does nothing; then continuations naming <see cref="SagaContinuationTriggers.Abandoned"/>
  /// are requested, <see cref="SagaRolledBackEvent"/> with <c>FinalStatus = Abandoned</c> is published for every saga,
  /// whether or not it declared <c>[SignalsOutcome]</c>, new work is refused, and a watchdog tick is armed
  /// <see cref="SagaOptions.CanceledRunQuietPeriod"/> ahead, which closes the run once its in-flight items are quiet.
  /// Counted on <c>whizbang.sagas.runs_abandoned</c>, tagged by saga name.
  /// </para>
  /// <para>
  /// The deadline's generated receptor (for a <c>[Saga]</c>) or the framework's router (for a service registered with
  /// <c>AddSagaService</c>) calls this when the deadline arrives; nothing else needs to.
  /// </para>
  /// </remarks>
  /// <param name="deadline">The delivered deadline.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns><see langword="true"/> when this call abandoned the run.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="deadline"/> is null.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_RunAlreadyFinal_DoesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Abandonment_SagaWithoutSignalsOutcome_StillSignalsRollbackAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaFinalityTests.cs:AbandonmentAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync</tests>
  public virtual async Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(deadline);
    cancellationToken.ThrowIfCancellationRequested();
    var ctx = new SagaContext(deadline.StreamId, deadline.EntityId);
    // A closed run is never abandoned, even once its finality claim was pruned on the claim retention.
    if (await _isClosedAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false)) {
      return false;
    }
    var now = _options.TimeProvider.GetUtcNow();
    var abandoned = new SagaAbandonedEvent {
      SagaName = _sagaName,
      EntityId = ctx.EntityId,
      StreamId = ctx.SagaId,
      AbandonAfter = deadline.AbandonAfter,
      InitiatedAt = deadline.InitiatedAt,
      AbandonedAt = now,
    };
    if (!await _emitter.PublishOnceAsync(
          SagaFinalityGuard.ClaimKey(_sagaName, ctx.SagaId), abandoned,
          SagaFinalityGuard.HolderId(_sagaName, ctx.SagaId, SagaStatus.Abandoned), cancellationToken)
        .ConfigureAwait(false)) {
      // Another ending won the run first; its follow-ups are its own.
      _remember(ctx.SagaId, SagaRunState.Final);
      return false;
    }
    _options.Metrics?.RunsAbandoned.Add(1, new KeyValuePair<string, object?>("saga_name", _sagaName));
    LogAbandoned(_logger, _sagaName, ctx.SagaId, deadline.AbandonAfter, null);
    await _followStopAsync(ctx, SagaStatus.Abandoned, _reasonFor(SagaStatus.Abandoned), now, cancellationToken).ConfigureAwait(false);
    return true;
  }

  /// <summary>
  /// Cancels a run on another service's request (<see cref="CancelSagaCommand"/>), as <see cref="CancelSagaAsync"/>
  /// does, and answers the sender.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A cancel that decided the run, or a run an earlier cancel decided, answers <see cref="SagaCancelAccepted"/>,
  /// published as the command's response. A run another ending won first (it committed, failed, completed or was
  /// abandoned) refuses the command with <see cref="SagaRunClosedException"/>, so the sender receives
  /// <c>CommandRefused</c> with code <c>saga-run-closed</c>, and the command completes with no retry and no dead letter.
  /// </para>
  /// <para>
  /// The saga's generated receptor (for a <c>[Saga]</c>) or the framework's router (for a service registered with
  /// <c>AddSagaService</c>) calls this when the command arrives; a local caller uses <see cref="CancelSagaAsync"/>.
  /// </para>
  /// </remarks>
  /// <param name="command">The delivered command.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns>The answer the sender receives.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
  /// <exception cref="ArgumentException">The command's reason is blank.</exception>
  /// <exception cref="SagaRunClosedException">Another ending won the run first.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-from-another-service</docs>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_AcceptedRun_RespondsAcceptedAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_FinalRun_IsRefusedWithSagaRunClosedAsync</tests>
  public async Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(command);
    var ctx = new SagaContext(command.SagaId, command.EntityId);
    var result = await CancelSagaAsync(ctx, command.Reason, cancellationToken).ConfigureAwait(false);
    if (result.Status == SagaCancelStatus.AlreadyFinal) {
      throw new SagaRunClosedException(_sagaName, ctx.SagaId, result.IsClosed);
    }
    var accepted = new SagaCancelAccepted {
      SagaName = _sagaName,
      SagaId = ctx.SagaId,
      Status = result.Status,
      IsClosed = result.IsClosed,
      StreamId = SagaCancelAccepted.StreamOf(ctx.SagaId),
    };
    await _emitter.PublishAsync(accepted).ConfigureAwait(false);
    return accepted;
  }

  /// <summary>
  /// Retired: signaled a rollback but left the run running, so items kept starting after the compensators ran and a
  /// completion in flight still published its completion event. Cancels the run instead.
  /// </summary>
  /// <param name="ctx">The run.</param>
  /// <param name="reason">Why. Required.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns><see langword="true"/> when this call canceled the run.</returns>
  /// <docs>fundamentals/sagas/commit-rollback#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:RollbackSagaAsync_IsObsoleteAsAnErrorAsync</tests>
  [Obsolete("RollbackSagaAsync signaled a rollback but left the run running. Use CancelSagaAsync, which decides the run's ending, rolls it back and refuses its new work.", error: true)]
  public async Task<bool> RollbackSagaAsync(SagaContext ctx, string reason, CancellationToken cancellationToken)
    => (await CancelSagaAsync(ctx, reason, cancellationToken).ConfigureAwait(false)).Status == SagaCancelStatus.Canceled;

  /// <summary>
  /// Signals the run's outcome for a final status, when the saga declared <c>[SignalsOutcome]</c> and
  /// the status has one. Propagates a publish failure.
  /// </summary>
  /// <returns>Whether this call published the signal.</returns>
  private async Task<bool> _signalOutcomeAsync(SagaContext ctx, SagaStatus finalStatus, CancellationToken cancellationToken) {
    if (_outcomeOf(finalStatus) is not { } outcome) {
      return false;
    }
    return await _publishOutcomeAsync(ctx, outcome, finalStatus, _reasonFor(finalStatus), cancellationToken)
      .ConfigureAwait(false);
  }

  /// <summary>
  /// <see cref="_signalOutcomeAsync"/> for a completion, which a failed signal must not undo.
  /// </summary>
  /// <remarks>
  /// The rule continuations follow, for the same reason: the run did finish and its completion event
  /// records it, and propagating would roll back the caller's transaction and re-run the terminal
  /// path. The watchdog tick that finds the run complete signals again from the recorded status.
  /// </remarks>
  /// <returns>Whether the signal went out or was not needed; <see langword="false"/> when it failed.</returns>
  private async Task<bool> _trySignalOutcomeAsync(SagaContext ctx, SagaStatus finalStatus, CancellationToken cancellationToken) {
    try {
      await _signalOutcomeAsync(ctx, finalStatus, cancellationToken).ConfigureAwait(false);
      return true;
    } catch (Exception ex) {
      LogOutcomeSignalFailed(_logger, _sagaName, ctx.SagaId, finalStatus, ex);
      return false;
    }
  }

  /// <summary>
  /// Publishes the run's one outcome under its outcome claim, as the concrete event for that outcome.
  /// </summary>
  /// <remarks>
  /// Two calls rather than one generic one, so each is published as its own runtime type and routed to
  /// the receptors on that type.
  /// </remarks>
  private async Task<bool> _publishOutcomeAsync(
      SagaContext ctx, SagaOutcome outcome, SagaStatus? finalStatus, string reason, CancellationToken cancellationToken) {
    var claimKey = SagaOutcomeGuard.ClaimKey(_sagaName, ctx.SagaId);
    bool won;
    if (outcome == SagaOutcome.Commit) {
      var committed = new SagaCommittedEvent {
        SagaName = _sagaName,
        EntityId = ctx.EntityId,
        StreamId = ctx.SagaId,
        FinalStatus = finalStatus,
        Reason = reason,
      };
      won = await _emitter.PublishOnceAsync(claimKey, committed, cancellationToken).ConfigureAwait(false);
    } else {
      var rolledBack = new SagaRolledBackEvent {
        SagaName = _sagaName,
        EntityId = ctx.EntityId,
        StreamId = ctx.SagaId,
        FinalStatus = finalStatus,
        Reason = reason,
      };
      won = await _emitter.PublishOnceAsync(claimKey, rolledBack, cancellationToken).ConfigureAwait(false);
    }
    if (won) {
      LogOutcomeSignaled(_logger, outcome, _sagaName, ctx.SagaId, reason, null);
    }
    return won;
  }

  /// <summary>
  /// The outcome a run that ended in <paramref name="ending"/> signals: a cancel or an abandonment rolls back for every
  /// saga, since the run was stopped partway; any other ending, only for a saga that declared <c>[SignalsOutcome]</c>.
  /// </summary>
  private SagaOutcome? _outcomeOf(SagaStatus ending) =>
    SagaFinalityGuard.IsStopped(ending) ? SagaOutcome.Rollback : SagaOutcomeRegistry.For(_sagaName)?.OutcomeFor(ending);

  /// <summary>A short account of a final status, for a signal or a closing event that no caller gave a reason for.</summary>
  /// <remarks>
  /// Only an ending reaches here (a status <see cref="SagaFinalityGuard.IsEnding"/> accepts); a cancel and an
  /// abandonment are answered first, so the switch's last arm is <see cref="SagaStatus.Failed"/>.
  /// </remarks>
  private static string _reasonFor(SagaStatus finalStatus) => SagaFinalityGuard.IsStopped(finalStatus)
    ? _stoppedReason(finalStatus)
    : finalStatus switch {
      SagaStatus.Completed => "Every item completed.",
      SagaStatus.CompletedWithFailures => "The run reached the end with some items failed.",
      _ => "The run failed before every item finished.",
    };

  /// <summary>
  /// The account of an ending imposed from outside. Answered apart from <see cref="_reasonFor"/>'s switch, so that
  /// switch's jump table stays over the statuses next to each other and has no slot for a status that never reaches it.
  /// </summary>
  private static string _stoppedReason(SagaStatus stopped) => stopped == SagaStatus.Canceled
    ? "A caller canceled the run."
    : "The run reached its abandon timeframe with no outcome.";

  /// <summary>
  /// Asks for each declared continuation whose trigger matches the final status.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Attempted whether or not this caller won the completion claim, and each request carries its own
  /// claim key. If only the completion winner asked, a process dying between the two publishes would
  /// strand the chain for good: the completion claim is taken, so no retry and no watchdog tick
  /// re-emits it. Letting every terminal caller ask, deduped by the continuation's own claim, removes
  /// that single point of failure and still yields one request.
  /// </para>
  /// <para>
  /// A failed request does not fail the completion. The saga did finish, the completion event is the
  /// durable record of that, and propagating a transient publish failure here would roll back the
  /// caller's transaction and re-run the terminal path. The watchdog can drive the request again; an
  /// undone completion is worse.
  /// </para>
  /// </remarks>
  /// <returns>Whether every matching request went out; <see langword="false"/> when one failed.</returns>
  private async Task<bool> _requestContinuationsAsync(
      SagaContext ctx, SagaStatus finalStatus, CancellationToken cancellationToken) {
    var allRequested = true;
    var continuations = SagaContinuationRegistry.For(_sagaName);

    foreach (var continuation in continuations) {
      if (!continuation.StartsAfter(finalStatus)) {
        continue;
      }

      var request = new SagaContinuationRequestedEvent {
        SagaName = continuation.SagaName,
        EntityId = ctx.EntityId,
        StreamId = ctx.SagaId,
        ParentSagaName = _sagaName,
        ParentSagaId = ctx.SagaId,
        ParentFinalStatus = finalStatus,
      };
      var continuationClaim =
        SagaContinuationGuard.ClaimKey(_sagaName, ctx.SagaId, continuation.SagaName);

      try {
        await _emitter.PublishOnceAsync(continuationClaim, request, cancellationToken)
          .ConfigureAwait(false);
        LogContinuationRequested(_logger, continuation.SagaName, _sagaName, ctx.SagaId, null);
      } catch (Exception ex) {
        LogContinuationRequestFailed(_logger, continuation.SagaName, _sagaName, ctx.SagaId, ex);
        allRequested = false;
      }
    }
    return allRequested;
  }

  /// <summary>Puts an item back so it can run again.</summary>
  /// <remarks>
  /// Refused with <see cref="SagaRunClosedException"/> once the run is final or closed: a finished run cannot take an
  /// item back (its completion was decided once); start it over instead (<see cref="StartOverAsync"/>).
  /// </remarks>
  /// <param name="ctx">The run.</param>
  /// <param name="itemIdentifier">The item.</param>
  /// <param name="previousStatus">The state the item is reset from.</param>
  /// <param name="cancellationToken">Cancels the publish.</param>
  /// <returns>A task that completes once the reset is published.</returns>
  /// <exception cref="SagaRunClosedException">The run is final or closed.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#refusing-new-work</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:ResetItem_ClosedRun_IsRefusedAsync</tests>
  public async Task ResetItemAsync(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(itemIdentifier);
    cancellationToken.ThrowIfCancellationRequested();
    await _refuseIfFinalAsync(ctx, cancellationToken).ConfigureAwait(false);
    var evt = BuildResetEvent(ctx, itemIdentifier, previousStatus, DateTimeOffset.UtcNow);
    await _emitter.PublishAsync(evt).ConfigureAwait(false);
    _options.Metrics?.ItemsReset.Add(1, _sagaNameTag);
  }

  /// <summary>
  /// Runs <paramref name="work"/> bracketed by Hook Started and Completed
  /// events. Skips silently (returns <c>false</c>) when the hook has
  /// already terminated on <paramref name="sagaProjection"/> — relies on
  /// projection-side <c>Hooks</c> state for dedup. Returns <c>true</c>
  /// when the work actually ran.
  /// </summary>
  /// <remarks>
  /// Re-throws if <paramref name="work"/> throws — but publishes a
  /// Hook Completed (Failed) event first so the projection records the
  /// failure even when the receptor's transaction rolls back.
  /// </remarks>
  public async Task<bool> TryRunHookAsync(
      SagaContext ctx,
      Models.BaseSagaModel? sagaProjection,
      string hookName,
      string? displayName,
      Func<CancellationToken, Task> work,
      CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(hookName);
    ArgumentNullException.ThrowIfNull(work);
    cancellationToken.ThrowIfCancellationRequested();

    if (sagaProjection?.Hooks.FirstOrDefault(h => h.HookName == hookName) is { IsTerminal: true }) {
      LogHookSkipped(_logger, hookName, _sagaName, ctx.SagaId, null);
      return false;
    }

    // A step range starting at this hook is taken before it starts (#1390, 5.2).
    _ = await _acquireRangeLocksAsync(ctx, hookName, cancellationToken).ConfigureAwait(false);
    var now = DateTimeOffset.UtcNow;
    await _emitter.PublishAsync(BuildHookStartedEvent(ctx, hookName, displayName, now)).ConfigureAwait(false);

    try {
      await work(cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) {
      LogHookFailed(_logger, hookName, _sagaName, ctx.SagaId, ex);
      _options.Metrics?.HooksFailed.Add(1, _sagaNameTag, new KeyValuePair<string, object?>("hook_name", hookName));
      await _emitter.PublishAsync(
        BuildHookCompletedEvent(ctx, hookName, SagaItemState.Failed, ex.Message, ex.ToString(), DateTimeOffset.UtcNow))
        .ConfigureAwait(false);
      await _releaseRangeLocksAsync(ctx, hookName, failed: true).ConfigureAwait(false);
      throw;
    }

    _options.Metrics?.HooksCompleted.Add(1, _sagaNameTag, new KeyValuePair<string, object?>("hook_name", hookName));
    await _emitter.PublishAsync(
      BuildHookCompletedEvent(ctx, hookName, SagaItemState.Completed, null, null, DateTimeOffset.UtcNow))
      .ConfigureAwait(false);
    await _releaseRangeLocksAsync(ctx, hookName, failed: false).ConfigureAwait(false);

    LogHookCompleted(_logger, hookName, _sagaName, ctx.SagaId, null);
    return true;
  }

  // ── LoggerMessage source-gen partials ────────────────────────────────

  [LoggerMessage(EventId = 21, Level = LogLevel.Error, Message = "Could not release the locks of {SagaName} {SagaId} after its ending was decided; the run still ended, and its holdings are freed once their leases run out")]
  private static partial void LogLockReleaseFailed(ILogger logger, string SagaName, Guid SagaId, Exception exception);

  [LoggerMessage(EventId = 22, Level = LogLevel.Warning, Message = "{SagaName} {SagaId} lost lock {LockName}, which another holder took; its loss rule is {OnLost}")]
  private static partial void LogLockLost(ILogger logger, string SagaName, Guid SagaId, string LockName, SagaLockLoss OnLost, Exception? exception);


  [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Stranded-saga sweep could not check {SagaName} saga {SagaId} in tenant {TenantId}; the other sagas were still swept and this one retries next cycle")]
  private static partial void LogStrandedSagaSweepFailed(ILogger logger, string SagaName, Guid SagaId, string? TenantId, Exception exception);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Requested continuation saga {ContinuationSagaName} after {SagaName} {SagaId}")]
  private static partial void LogContinuationRequested(ILogger logger, string ContinuationSagaName, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "Could not request continuation saga {ContinuationSagaName} after {SagaName} {SagaId} — the saga still completed; the watchdog can drive the request again")]
  private static partial void LogContinuationRequestFailed(ILogger logger, string ContinuationSagaName, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "Signaled {Outcome} for {SagaName} {SagaId}: {Reason}")]
  private static partial void LogOutcomeSignaled(ILogger logger, SagaOutcome Outcome, string SagaName, Guid SagaId, string Reason, Exception? exception);

  [LoggerMessage(EventId = 8, Level = LogLevel.Error, Message = "Could not signal the outcome of {SagaName} {SagaId} after it ended {FinalStatus}; the run still completed, and the next watchdog tick signals it again")]
  private static partial void LogOutcomeSignalFailed(ILogger logger, string SagaName, Guid SagaId, SagaStatus FinalStatus, Exception exception);

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning, Message = "{SagaName} {SagaId} has decided how it ends but not closed, and its finality claim's holder cannot be read, so which ending won is unknown; it is left for an operator rather than guessed between commit and rollback")]
  private static partial void LogFinalityUndetermined(ILogger logger, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 10, Level = LogLevel.Error, Message = "Could not close the books of {SagaName} {SagaId} after it ended {FinalStatus}; the run still ended, and the next watchdog tick closes it")]
  private static partial void LogCloseFailed(ILogger logger, string SagaName, Guid SagaId, SagaStatus FinalStatus, Exception exception);

  [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Started {SagaName} {SagaId} over as run {NewSagaId}: {Reason}")]
  private static partial void LogStartedOver(ILogger logger, string SagaName, Guid SagaId, Guid NewSagaId, string Reason, Exception? exception);

  [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "{SagaName} {SagaId} reached its abandon timeframe of {AbandonAfter} with no outcome; it was abandoned and is rolled back")]
  private static partial void LogAbandoned(ILogger logger, string SagaName, Guid SagaId, TimeSpan AbandonAfter, Exception? exception);

  [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "Item {ItemIdentifier} of {SagaName} {SagaId} reported after the run was {RunState}; it was refused, and anything it did outside its transaction may need compensating")]
  private static partial void LogLateItem(ILogger logger, string SagaName, Guid SagaId, string ItemIdentifier, SagaRunState RunState, Exception? exception);

  // The closed-run reclaim (BaseSagaService.Reclaim.cs) logs through these: one partial declaration holds every [LoggerMessage].
  [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "Reclaimed the progress of closed run {SagaName} {SagaId}: {ItemStreams} item stream(s) and {EventsTruncated} saga stream event(s), disposition {Disposition}")]
  private static partial void LogReclaimed(ILogger logger, string SagaName, Guid SagaId, long ItemStreams, long EventsTruncated, SagaProgressDisposition Disposition, Exception? exception);

  [LoggerMessage(EventId = 15, Level = LogLevel.Information, Message = "The reclaim of closed run {SagaName} {SagaId} was deferred ({Status}); it is tried again in {Backoff}")]
  private static partial void LogReclaimDeferred(ILogger logger, string SagaName, Guid SagaId, global::Whizbang.Core.Messaging.ClosedRunReclaimStatus Status, TimeSpan Backoff, Exception? exception);

  [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "A reclaim reached {SagaName} {SagaId}, which has no closed claim; nothing was reclaimed and nothing more is scheduled")]
  private static partial void LogReclaimNotClosed(ILogger logger, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 17, Level = LogLevel.Warning, Message = "Closed run {SagaName} {SagaId} has no closing event on its stream, so its progress cannot be truncated to it; nothing was reclaimed and nothing more is scheduled")]
  private static partial void LogReclaimNoClosingEvent(ILogger logger, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 18, Level = LogLevel.Warning, Message = "Closed run {SagaName} {SagaId} is due to have its progress reclaimed, but no closed-run reclaimer is registered (a Postgres driver registers one); nothing was reclaimed")]
  private static partial void LogReclaimUnsupported(ILogger logger, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 19, Level = LogLevel.Information, Message = "Armed the reclaim of {Count} closed {SagaName} run(s) that had none")]
  private static partial void LogReclaimArmedBySweep(ILogger logger, int Count, string SagaName, Exception? exception);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Hook {HookName} already terminal on saga {SagaName} {SagaId} — skip")]
  private static partial void LogHookSkipped(ILogger logger, string HookName, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Hook {HookName} failed on saga {SagaName} {SagaId} — publishing Failed completion before rethrow")]
  private static partial void LogHookFailed(ILogger logger, string HookName, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Hook {HookName} completed on saga {SagaName} {SagaId}")]
  private static partial void LogHookCompleted(ILogger logger, string HookName, string SagaName, Guid SagaId, Exception? exception);
}
