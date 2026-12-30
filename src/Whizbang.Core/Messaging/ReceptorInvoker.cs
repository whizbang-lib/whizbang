// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Exceptions;
using Whizbang.Core.Tags;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Default implementation of <see cref="IReceptorInvoker"/> that invokes receptors
/// based on lifecycle stage.
/// </summary>
/// <remarks>
/// <para>
/// This implementation queries the <see cref="IReceptorRegistry"/> for receptors registered
/// at the specified stage and invokes them. All categorization (which receptors fire at which
/// stages) is done at compile time by the source generator:
/// </para>
/// <list type="bullet">
/// <item><description>Receptors WITH [FireAt(X)] are registered at stage X only</description></item>
/// <item><description>Receptors WITHOUT [FireAt] are registered at LocalImmediateInline and PostInboxDetached, never at an outbox stage</description></item>
/// </list>
/// <para>
/// No runtime logic is needed to determine when a receptor fires - it's all compile-time categorization. One caller
/// asks for more: when the inbox handles a received message, a receptor WITHOUT [FireAt] runs with PostInboxInline,
/// before the row is completed, and not at PostInboxDetached (#3427, <see cref="InboxHandlingReceptors"/>), so its
/// failure leaves the row to be retried.
/// </para>
/// <para>
/// <strong>Scoped Service:</strong> This invoker is registered as a scoped service and uses the
/// ambient scope for resolving dependencies. Workers create a scope per message, then resolve
/// the invoker from that scope. This follows industry patterns from MediatR and MassTransit.
/// </para>
/// <para>
/// <strong>Event Cascading:</strong> When receptors return IEvent instances (directly, in tuples, or arrays),
/// these events are cascaded (published) via the optional <see cref="IEventCascader"/>.
/// </para>
/// </remarks>
/// <docs>fundamentals/receptors/lifecycle-receptors</docs>
/// <docs>fundamentals/receptors/exactly-once-firing</docs>
/// <docs>operations/observability/tracing#parent-context</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorHandlingTests.cs</tests>
public sealed partial class ReceptorInvoker : IReceptorInvoker {
  private readonly IReceptorRegistry _registry;
  private readonly IServiceProvider _scopedProvider;
  private readonly IEventCascader? _eventCascader;
  private IWorkCoordinatorStrategy? _outboxStrategyInstance;
  private bool _outboxStrategyResolved;
  private HeldWritesWatch? _heldWritesWatch;
  private readonly TimeSpan _heldWritesWarningThreshold;
  private readonly Locks.NamedLocks? _namedLocks;
  private readonly IPerspectiveSyncAwaiter? _syncAwaiter;
  private readonly HashSet<string> _ownedDomains;
  private readonly string? _serviceName;
  private readonly LifecycleStageTracker? _stageTracker;
  private readonly IReceptorDedupStore? _dedupStore;
  private readonly Configuration.ReceptorInvocationTracking _invocationTracking;
  private readonly Configuration.DoubleFireBehavior _onDoubleFire;
  private readonly IReceptorFiringObserver? _firingObserver;
  // The receptor interceptors (#1996): null when none is registered, so a receptor then costs one null check
  private readonly ReceptorInterceptorPipeline? _receptorInterceptors;
  private ILogger? _logger;

  /// <summary>
  /// Creates a new ReceptorInvoker.
  /// </summary>
  /// <param name="registry">The receptor registry to query for discovered receptors.</param>
  /// <param name="scopedProvider">The scoped service provider (ambient scope from worker).</param>
  public ReceptorInvoker(IReceptorRegistry registry, IServiceProvider scopedProvider)
    : this(registry, scopedProvider, eventCascader: null, syncAwaiter: null) {
  }

  /// <summary>
  /// Creates a new ReceptorInvoker with event cascading support.
  /// </summary>
  /// <param name="registry">The receptor registry to query for discovered receptors.</param>
  /// <param name="scopedProvider">The scoped service provider (ambient scope from worker).</param>
  /// <param name="eventCascader">Optional cascader for publishing events returned by receptors.</param>
  /// <remarks>
  /// <para>
  /// <strong>Security Context:</strong> When <see cref="IMessageSecurityContextProvider"/> is registered,
  /// it will be resolved from the scoped provider during message processing to establish security context.
  /// </para>
  /// <para>
  /// When a security provider is available, the invoker will:
  /// </para>
  /// <list type="number">
  /// <item><description>Extract security context from the message envelope's hops</description></item>
  /// <item><description>Call <see cref="IMessageSecurityContextProvider.EstablishContextAsync"/> to establish security context</description></item>
  /// <item><description>Set <see cref="IScopeContextAccessor.Current"/> with the established context</description></item>
  /// </list>
  /// <para>
  /// This enables scoped services (like a user/tenant context manager) to access security information during receptor execution.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/security/message-security#lifecycle-receptors</docs>
  public ReceptorInvoker(
    IReceptorRegistry registry,
    IServiceProvider scopedProvider,
    IEventCascader? eventCascader)
    : this(registry, scopedProvider, eventCascader, syncAwaiter: null) {
  }

  /// <summary>
  /// Creates a new ReceptorInvoker with event cascading and perspective sync support.
  /// </summary>
  /// <param name="registry">The receptor registry to query for discovered receptors.</param>
  /// <param name="scopedProvider">The scoped service provider (ambient scope from worker).</param>
  /// <param name="eventCascader">Optional cascader for publishing events returned by receptors.</param>
  /// <param name="syncAwaiter">Optional sync awaiter for [AwaitPerspectiveSync] attribute handling.</param>
  /// <docs>fundamentals/perspectives/perspective-sync</docs>
  public ReceptorInvoker(
    IReceptorRegistry registry,
    IServiceProvider scopedProvider,
    IEventCascader? eventCascader,
    IPerspectiveSyncAwaiter? syncAwaiter) {
    ArgumentNullException.ThrowIfNull(registry);
    ArgumentNullException.ThrowIfNull(scopedProvider);
    _registry = registry;
    _scopedProvider = scopedProvider;
    _eventCascader = eventCascader;
    _syncAwaiter = syncAwaiter;

    // Resolve owned domains for lifecycle stage filtering (AOT-safe, no reflection)
    var routingOptions = scopedProvider.GetService<Microsoft.Extensions.Options.IOptions<Routing.RoutingOptions>>()?.Value;
    _ownedDomains = routingOptions?.OwnedDomains.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

    // Resolve service name for source-service filtering (PostInbox: only fire for other services)
    _serviceName = scopedProvider.GetService<Observability.IServiceInstanceProvider>()?.ServiceName;

    // Resolve lifecycle stage tracker for cross-worker dedup (singleton)
    _stageTracker = scopedProvider.GetService<LifecycleStageTracker>();

    // Resolve the receptor dedup store (per-message per-receptor guardrail).
    // Default registration is EnvelopeReceptorDedupStore via AddWhizbangReceptorRegistry.
    // A consumer may replace it with a DB-backed impl. Null means the guardrail is disabled.
    _dedupStore = scopedProvider.GetService<IReceptorDedupStore>();

    // Resolve guardrail options. Defaults: TrackAndEnforce, Warn on double-fire.
    var whizbangOptions = scopedProvider.GetService<Microsoft.Extensions.Options.IOptions<Configuration.WhizbangOptions>>()?.Value;
    var guardrails = whizbangOptions?.Guardrails ?? new Configuration.WhizbangGuardrailsOptions();
    _invocationTracking = guardrails.ReceptorInvocationTracking;
    _onDoubleFire = guardrails.OnDoubleFire;
    _heldWritesWarningThreshold = guardrails.HeldWritesWarningThreshold;

    // Optional test-only observer. Null in production when nothing is registered.
    _firingObserver = scopedProvider.GetService<IReceptorFiringObserver>();

    _receptorInterceptors = ReceptorInterceptorGate.ForInvocation(scopedProvider);

    // #1390: the named-lock engine, when the host has one: the gate before every receptor, and the endings' releases.
    _namedLocks = scopedProvider.GetService<Locks.NamedLocks>();
  }

  /// <summary>Whether any receptor interceptor (#1996) or admission recorder (#2470) is registered, so receptor invocations pass the gate.</summary>
  internal bool HasReceptorInterceptors => _receptorInterceptors is not null;

  /// <inheritdoc/>
  /// <remarks>
  /// The interceptors are shown the scope context the receptors would be shown: the one the security provider
  /// establishes from the envelope, or the scope the envelope carries when no provider is registered. With no
  /// interceptor registered this returns at once without looking up a receptor.
  /// </remarks>
  public async ValueTask<InterceptorResult> EvaluateAdmissionAsync(
      IMessageEnvelope envelope,
      IReadOnlyList<LifecycleStage> stages,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(envelope);
    ArgumentNullException.ThrowIfNull(stages);
    // A pipeline that only records (command audit, #2470) can deny nothing, so it is not asked ahead of time
    if (_receptorInterceptors is not { HasInterceptors: true } || _extractMessage(envelope) is not { } message) {
      return InterceptorResult.Allowed;
    }
    var messageType = message.GetType();
    var receptorTypes = new List<Type>();
    foreach (var stage in stages) {
      foreach (var receptor in _registry.GetReceptorsFor(messageType, stage)) {
        if (_receptorTypeOf(receptor) is { } receptorType && !receptorTypes.Contains(receptorType)) {
          receptorTypes.Add(receptorType);
        }
      }
    }
    if (receptorTypes.Count == 0) {
      return InterceptorResult.Allowed;
    }

    var securityContext = await _establishStageSecurityContextAsync(envelope, stages[0], messageType, cancellationToken).ConfigureAwait(false);
    var context = securityContext ?? envelope.GetCurrentScope() ?? ReceptorInterceptorGate.ReceptorScopeContext(_scopedProvider);
    foreach (var receptorType in receptorTypes) {
      var result = await _receptorInterceptors.EvaluateFirstDenialAsync(receptorType, envelope, context, cancellationToken).ConfigureAwait(false);
      if (!result.Allow && result.OnDenied != Security.Attributes.DeniedAction.DropQuiet) {
        return result;
      }
    }
    return InterceptorResult.Allowed;
  }

  /// <summary>
  /// The receptor class an interceptor is asked about: the generated entry's type, or a runtime registration's instance
  /// type. Null for a hand-built entry that names neither.
  /// </summary>
  private static Type? _receptorTypeOf(ReceptorInfo receptor) => receptor.ReceptorType ?? receptor.RuntimeInstance?.GetType();

  /// <summary>
  /// Asks the interceptors whether this receptor may run, immediately before it would (#1996). True to run; false for a
  /// quiet drop; throws <see cref="ReceptorInvocationDeniedException"/> for every other denial.
  /// </summary>
  private ValueTask<bool> _admitAsync(ReceptorInfo receptor, IMessageEnvelope envelope, CancellationToken cancellationToken) =>
    _receptorInterceptors is null || _receptorTypeOf(receptor) is not { } receptorType
      ? new ValueTask<bool>(true)
      : ReceptorInterceptorGate.AdmitAsync(_receptorInterceptors, receptorType, envelope,
          ReceptorInterceptorGate.ReceptorScopeContext(_scopedProvider), _scopedProvider, cancellationToken);

  /// <inheritdoc/>
  public ValueTask InvokeAsync(
      IMessageEnvelope envelope,
      LifecycleStage stage,
      ILifecycleContext? context = null,
      CancellationToken cancellationToken = default) =>
    _invokeCoreAsync(envelope, stage, context, failures: null, cancellationToken);

  /// <inheritdoc/>
  /// <remarks>
  /// Every receptor runs; one that throws is reported to <paramref name="failures"/> and the next still runs (#2310). As
  /// when a receptor's exception is thrown, the message's tags are not processed when any receptor failed. A failure
  /// outside the receptors, and a cancellation of <paramref name="cancellationToken"/>, are thrown.
  /// </remarks>
  /// <docs>fundamentals/lifecycle/lifecycle-stages#distribute-failures</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerFailureIsolationTests.cs</tests>
  public ValueTask InvokeEveryReceptorAsync(
      IMessageEnvelope envelope,
      LifecycleStage stage,
      ILifecycleContext? context,
      IReceptorFailureSink failures,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(failures);
    return _invokeCoreAsync(envelope, stage, context, failures, cancellationToken);
  }

  /// <summary>
  /// Invokes the stage's receptors for the message. With no <paramref name="failures"/> the first receptor that throws
  /// stops the stage; with one, each failure is reported there and the next receptor still runs.
  /// </summary>
  private async ValueTask _invokeCoreAsync(
      IMessageEnvelope envelope,
      LifecycleStage stage,
      ILifecycleContext? context,
      IReceptorFailureSink? failures,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(envelope);

    // Extract payload from envelope, unwrapping Routed<T> wrappers
    var message = _messageToHandle(envelope);
    if (message is null) {
      return;
    }

    // GetType() is AOT-safe - returns the runtime type
    var messageType = message.GetType();

    // Establish security context from the envelope BEFORE checking for receptors
    var securityContext = await _establishStageSecurityContextAsync(envelope, stage, messageType, cancellationToken).ConfigureAwait(false);

    // Extract caller info from the first Current hop (captured at dispatch time)
    var callerInfo = _extractCallerInfo(envelope);

    // Set message context from envelope for injectable IMessageContext
    // CRITICAL: This must happen BEFORE early return to ensure InitiatingContext is always set
    var messageContextAccessor = _scopedProvider.GetService<IMessageContextAccessor>();
    if (messageContextAccessor is not null) {
      var establishedContext = await _setMessageContextAsync(envelope, securityContext, callerInfo, cancellationToken).ConfigureAwait(false);
      // Establish-side symmetry (the boundary fix): the InitiatingContext (correlation/causation) written INSIDE
      // the awaited _setMessageContextAsync is lost across its ConfigureAwait(false) boundary — AsyncLocal flows
      // parent→child, not child→parent. Re-set both accessors SYNCHRONOUSLY here, on the same flow that reaches
      // the receptor body (exactly how ScopeContextAccessor.CurrentContext scope survives just below). Without
      // this, a worker-dispatched receptor's PublishAsync read a null InitiatingContext and its cascaded child
      // minted a fresh correlation while scope survived — the asymmetric boundary bug.
      _publishEstablishedContext(messageContextAccessor, establishedContext);
    }

    // Extract both trace context and scope from envelope hops.
    // MUST happen before the early-return for receptors.Count == 0 so that tag hooks
    // at terminal stages (PostAllPerspectivesDetached, PostLifecycleDetached, etc.) — which have
    // no registered receptors — still receive ambient scope via AsyncLocal.
    var extracted = EnvelopeContextExtractor.ExtractFromHops(envelope.Hops);
    var parentContext = extracted.TraceContext;

    // Establish ambient scope context from envelope data (security propagation via AsyncLocal)
    if (extracted.Scope is not null) {
      ScopeContextAccessor.CurrentContext = extracted.Scope;
    }

    // #1390 (7.2): an event that ends a lock releases its operation's holding at its PostLifecycle, in the service that
    // owns the holding; before the receptors, which may be none.
    await _endLocksAsync(stage, message, envelope, cancellationToken).ConfigureAwait(false);

    // Registry already has categorized receptors at compile time
    var receptors = _receptorsFor(messageType, stage, context);

    // #2273: a repaired event this service never handled runs only the receptors declared [RunOnRepair]; for every other
    // receptor it is state only. Nothing else runs for it either, tag hooks included, since they react like receptors.
    if (context?.IsRepair == true) {
      receptors = _onlyRunOnRepair(receptors);
      if (receptors.Count == 0) {
        return;
      }
    }

    // Resolve scope for tag processing — use security context or extracted scope from hops
    var scopeForTags = securityContext ?? extracted.Scope;

    var isPreOutbox = stage == LifecycleStage.PreOutboxInline || stage == LifecycleStage.PreOutboxDetached;
    var isPostInbox = stage == LifecycleStage.PostInboxInline || stage == LifecycleStage.PostInboxDetached;

    if (_shouldSkipSameServicePostInbox(envelope, messageType, stage, receptors, isPostInbox)
        || _shouldSkipOwnedDomainFilter(envelope, message, messageType, stage, receptors, isPreOutbox, context)) {
      return;
    }

    if (receptors.Count == 0) {
      await _handleNoReceptorsRegisteredAsync(message, messageType, stage, envelope, scopeForTags, context, (context as LifecycleExecutionContext)?.Changes).ConfigureAwait(false);
      return;
    }

    receptors = _withoutRuntimeReceptorsThatRanLocally(envelope, messageType, stage, receptors, isPreOutbox);
    if (receptors.Count == 0) {
      return;
    }

    if (!_tryClaimStageTracker(envelope, messageType, stage, context)) {
      return;
    }

    receptors = _filterForReplayMode(receptors, context);
    if (receptors.Count == 0) {
      _logSkippedReplayModeFilter(envelope, messageType, stage);
      return;
    }

    // Try to get stream ID extractor for stream-based sync
    var streamIdExtractor = _scopedProvider.GetService<IStreamIdExtractor>();
    Guid? extractedStreamId = streamIdExtractor?.ExtractStreamId(message, messageType);

    var invocationCtx = new ReceptorInvocationContext(message, messageType, envelope, stage, context, callerInfo, extractedStreamId, parentContext);

    await _invokeClaimedStageAsync(receptors, invocationCtx, failures, scopeForTags, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Runs a stage this invocation holds the claim of: its receptors, then the message's tags. A stage that throws has not
  /// fired, so its claim is given back and the worker's retry of the message runs the stage again (#3364); a claim kept
  /// made the retry skip the stage and complete a message whose receptor never succeeded.
  /// </summary>
  /// <remarks>
  /// A stage whose receptors run in isolation reports a failure instead of throwing it, and it has not fired either: its
  /// claim is given back the same way (#3427), so an invocation of the stage for the same message runs it again, whole.
  /// A refusal is the message's outcome, not a failure (#2653), and keeps the claim.
  /// </remarks>
  /// <docs>fundamentals/receptors/exactly-once-firing</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerStageRetryTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerIsolatedStageRetryTests.cs</tests>
  private async ValueTask _invokeClaimedStageAsync(
      IReadOnlyList<ReceptorInfo> receptors,
      ReceptorInvocationContext ctx,
      IReceptorFailureSink? failures,
      IScopeContext? scopeForTags,
      CancellationToken cancellationToken) {
    try {
      _allowDeclaredRun(receptors, ctx.LifecycleContext);
      // As when a receptor's exception is thrown: tags are processed only once every receptor succeeded.
      if (!await _invokeEachReceptorAsync(receptors, ctx, failures, cancellationToken).ConfigureAwait(false)) {
        if (!CommandRefusal.IsRefused(ctx.Envelope)) {
          // #3427: a failure was reported to the sink; the stage has not fired
          _stageTracker?.Release(ctx.Envelope.MessageId.Value, ctx.Stage, ctx.LifecycleContext?.PerspectiveType);
        }
        return;
      }

      // Process message tags after all receptors complete at the current lifecycle stage
      await _processTagsAsync(ctx.Message, ctx.MessageType, ctx.Stage, scopeForTags, ctx.LifecycleContext, (ctx.LifecycleContext as LifecycleExecutionContext)?.Changes).ConfigureAwait(false);
    } catch (Exception) {
      _stageTracker?.Release(ctx.Envelope.MessageId.Value, ctx.Stage, ctx.LifecycleContext?.PerspectiveType);
      throw;
    }
  }

  /// <summary>
  /// Tells the dispatch that holds this message's lease how long the stage may run (#3427): the largest maximum of the
  /// receptors declared long-running among those about to run, once, before the first starts. Nothing is said for a
  /// stage with no declared receptor, which keeps the default renewal cap, or for an invocation that carries no
  /// allowance (every path but the inbox's inline stages).
  /// </summary>
  /// <remarks>
  /// The declaration is read from the <see cref="ReceptorInfo"/> entries this invocation already holds, so a dispatch
  /// with no declared receptor pays one null check per stage and no lookup.
  /// </remarks>
  /// <docs>fundamentals/receptors/long-running-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerLongRunningTests.cs</tests>
  private static void _allowDeclaredRun(IReadOnlyList<ReceptorInfo> receptors, ILifecycleContext? context) {
    if (context is not LifecycleExecutionContext { RunAllowance: { } allowance }) {
      return;
    }
    var largest = TimeSpan.Zero;
    for (var i = 0; i < receptors.Count; i++) {
      if (receptors[i].LongRunning is { } declared && declared.MaxDuration > largest) {
        largest = declared.MaxDuration;
      }
    }
    if (largest > TimeSpan.Zero) {
      allowance.Budget.Allow(allowance.WorkId, largest);
    }
  }

  /// <summary>
  /// The receptors this invocation runs: the stage's own, with two exceptions that also run the receptors holding the
  /// default registration (no <c>[FireAt]</c>), each once. A schedule occurrence's one delivery (the outbox drain's
  /// hand-off at PreOutboxInline, #3398) runs them with that stage. When the inbox handles a received message (#3427)
  /// the PostInbox stages are split as <see cref="InboxHandlingReceptors"/> splits them, so such a receptor runs with
  /// the inline stage, before the row's completion, and not again at the detached one.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
  /// <docs>messaging/inbox-pattern</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:AnOccurrenceDelivery_RunsTheReceptorRegisteredAtBothDefaultStages_OnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:ADeliveryThatIsNotAnOccurrencesPreOutboxInline_RunsOnlyItsStagesOwnReceptorsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:WithNoLifecycleContext_OrAnotherContextType_TheStagesOwnReceptorsRunAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:TheInlineStage_RunsItsOwnReceptorsFirst_ThenTheDefaultOnes_EachOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:AnInvocationThatIsNotTheInboxHandlingAPostInboxStage_RunsItsStagesOwnReceptorsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:WithNoLifecycleContext_OrAnotherContextType_TheStagesOwnReceptorsRunAsync</tests>
  private IReadOnlyList<ReceptorInfo> _receptorsFor(Type messageType, LifecycleStage stage, ILifecycleContext? context) {
    if (_isOccurrenceDelivery(stage, context)) {
      return OccurrenceReceptors.For(_registry, messageType);
    }
    return context is LifecycleExecutionContext { IsInboxHandling: true }
      ? InboxHandlingReceptors.At(_registry, messageType, stage)
      : _registry.GetReceptorsFor(messageType, stage);
  }

  /// <summary>
  /// Whether this invocation is a schedule occurrence's one delivery: the outbox drain's hand-off at PreOutboxInline.
  /// It runs the default-registration receptors too (<see cref="_receptorsFor"/>), and no other invocation does.
  /// </summary>
  private static bool _isOccurrenceDelivery(LifecycleStage stage, ILifecycleContext? context) =>
    stage == LifecycleStage.PreOutboxInline && context is LifecycleExecutionContext { IsOccurrenceDelivery: true };

  /// <summary>
  /// Whether the outbox drain marked this invocation as a schedule occurrence's. At either pre-outbox stage, inline or
  /// detached, such an invocation is exempt from the owned-domain filter (<see cref="_shouldSkipOwnedDomainFilter"/>,
  /// which only applies at those two stages).
  /// </summary>
  private static bool _isOccurrenceHandOff(ILifecycleContext? context) =>
    context is LifecycleExecutionContext { IsOccurrenceDelivery: true };

  /// <summary>At an event's PostLifecycle, releases the locks it ends (7.2); nothing at any other stage.</summary>
  private async ValueTask _endLocksAsync(LifecycleStage stage, object message, IMessageEnvelope envelope, CancellationToken cancellationToken) {
    if (stage == LifecycleStage.PostLifecycleInline && _namedLocks is not null) {
      _ = await _namedLocks.EndAsync(message, envelope, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Runs each receptor in turn. With no <paramref name="failures"/> the first receptor that throws stops the stage and
  /// its exception propagates; with one, each failure is reported there and the next receptor still runs (#2310).
  /// </summary>
  /// <returns><see langword="true"/> when every receptor succeeded.</returns>
  private async ValueTask<bool> _invokeEachReceptorAsync(
      IReadOnlyList<ReceptorInfo> receptors,
      ReceptorInvocationContext invocationCtx,
      IReceptorFailureSink? failures,
      CancellationToken cancellationToken) {
    var allSucceeded = true;
    foreach (var receptor in receptors) {
      try {
        await _invokeReceptorAsync(receptor, invocationCtx, cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (CommandRefusal.Find(ex) is { } refused) {
        // #2653: a refusal is the message's outcome, not a failure. It ends here on every dispatch path that runs
        // receptors through this invoker, so no worker fails, retries or dead-letters a refused message.
        await _endRefusalAsync(receptor, invocationCtx, refused, cancellationToken).ConfigureAwait(false);
        return false;
      } catch (Exception ex) when (failures is not null && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)) {
        // #2310: this receptor's failure is its own; the message's other receptors still run.
        allSucceeded = false;
        failures.OnReceptorFailed(invocationCtx.Envelope, invocationCtx.Stage, receptor.ReceptorId, ex);
      }
    }
    return allSucceeded;
  }

  /// <summary>
  /// Ends a receptor's refusal of the message it was handling (#2653): no later receptor or stage handles the message,
  /// and the refusal event (the app's own, or the framework's <see cref="CommandRefused"/>) is sent the way a returned
  /// event is, with the receptor's default routing and the message as its source. What the receptor queued before
  /// refusing was already dropped with its body's held writes.
  /// </summary>
  /// <docs>fundamentals/receptors/command-refusal</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerRefusalTests.cs</tests>
  private async ValueTask _endRefusalAsync(
      ReceptorInfo receptor, ReceptorInvocationContext ctx, CommandRefusedException refused, CancellationToken cancellationToken) {
    CommandRefusal.MarkRefused(ctx.Envelope, refused);
    _ensureLogger();
    if (_logger is not null) {
      ReceptorInvokerLog.ReceptorRefused(_logger, receptor.ReceptorId, ctx.Stage, ctx.Envelope.MessageId.Value, refused.Code, refused.Reason);
    }
    if (_eventCascader is null) {
      return;
    }
    var refusal = CommandRefusal.EventFor(refused, ctx.Message, ctx.Envelope);
    if (CommandRefusal.Capture is not { } capture) {
      await _eventCascader.CascadeFromResultAsync(refusal, sourceEnvelope: ctx.Envelope, receptorDefault: receptor.DefaultRouting, cancellationToken).ConfigureAwait(false);
      return;
    }
    // A dispatch step commits the refusal with its own completion (the inbox's PreInbox stage)
    using var collecting = DispatchOutboxCollector.BeginCollecting();
    await _eventCascader.CascadeFromResultAsync(refusal, sourceEnvelope: ctx.Envelope, receptorDefault: receptor.DefaultRouting, cancellationToken).ConfigureAwait(false);
    capture.AddRange(collecting.Release());
  }

  /// <summary>
  /// Sets the established message context on both accessors. Synchronous on purpose: called from
  /// <see cref="InvokeAsync"/> after the awaited establish returns, so the AsyncLocal writes land on the flow that
  /// reaches the receptor body rather than being lost across an await boundary.
  /// </summary>
  private void _publishEstablishedContext(IMessageContextAccessor messageContextAccessor, MessageContext establishedContext) {
    messageContextAccessor.Current = establishedContext;
    var initiatingAccessor = _scopedProvider.GetService<IScopeContextAccessor>();
    if (initiatingAccessor is not null) {
      initiatingAccessor.InitiatingContext = establishedContext;
    }
  }

  /// <summary>
  /// Source-service filtering: PostInbox only fires for messages from OTHER services. Messages
  /// from THIS service already fired at LocalImmediate — returning true here skips PostInbox to
  /// prevent double-fire.
  /// </summary>
  private bool _shouldSkipSameServicePostInbox(
      IMessageEnvelope envelope,
      Type messageType,
      LifecycleStage stage,
      IReadOnlyList<ReceptorInfo> receptors,
      bool isPostInbox) {
    if (!isPostInbox || _serviceName is null || receptors.Count == 0) {
      return false;
    }
    // A scheduled copy whose local handling was deferred is handled here when it comes back (#1401)
    if (envelope.DispatchContext.LocalDeferred) {
      return false;
    }
    var sourceService = envelope.Hops.Count > 0 ? envelope.Hops[^1].ServiceInstance.ServiceName : null;
    if (!string.Equals(sourceService, _serviceName, StringComparison.OrdinalIgnoreCase)) {
      return false;
    }
    _ensureLogger();
    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through (#2548)
      ReceptorInvokerLog.SkippedSameServicePostInbox(_logger, stage, TypeNameFormatter.ForLog(messageType), envelope.MessageId.Value, _serviceName);
#pragma warning restore CA1873
    }
    return true;
  }

  /// <summary>
  /// PreOutbox ownership filtering (AOT-safe, no reflection). Skips owned commands and
  /// non-owned events at the outbox stage so domain-owned commands don't re-fire as events
  /// and non-owned events aren't pushed back through their originating outbox.
  /// A schedule occurrence's delivery is exempt (#3398). The filter stops the outbox echo of a message this service dispatched, and an occurrence was never
  /// dispatched: the temporal engine writes it straight into the outbox, and the drain's hand-off at PreOutboxInline
  /// is the only place its receptors run. Filtered, a scheduled command in an owned namespace, or a scheduled event
  /// in a namespace owned elsewhere, completed with no receptor run. The exemption covers PreOutboxDetached as well,
  /// for the same reason: a receptor observing the occurrence there is observing no echo either.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceOwnedDomainTests.cs:AnOccurrenceDelivery_ReachesItsReceptors_WhateverTheOwnedDomainFilterSaysOfItsTypeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceOwnedDomainTests.cs:ADeliveryThatIsNotAnOccurrences_IsFilteredByOwnedDomain_AsBeforeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceOwnedDomainTests.cs:AnOccurrenceAtPreOutboxDetached_IsExemptFromTheOwnedDomainFilter_AndRunsOnlyThatStagesReceptorsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceOwnedDomainTests.cs:AnOccurrenceAtAPostOutboxStage_RunsThatStagesReceptors_AsBeforeAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceOwnedDomains.cs</tests>
  private bool _shouldSkipOwnedDomainFilter(
      IMessageEnvelope envelope,
      object message,
      Type messageType,
      LifecycleStage stage,
      IReadOnlyList<ReceptorInfo> receptors,
      bool isPreOutbox,
      ILifecycleContext? context) {
    // #3398: an occurrence's delivery is no echo of a dispatch, so it is never filtered, at either pre-outbox stage
    if (_ownedDomains.Count == 0 || receptors.Count == 0 || !isPreOutbox || _isOccurrenceHandOff(context)) {
      return false;
    }
    var isOwned = _isOwnedNamespace(TypeNameFormatter.NamespaceOf(messageType));
    // A composite carries events, so it is filtered as one
    var isEvent = message is IEvent or Whizbang.Core.Minting.ICompositeEvent;
    if (isOwned ? isEvent : !isEvent) {
      return false;
    }
    _ensureLogger();
    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through (#2548)
      ReceptorInvokerLog.SkippedOwnedDomainFilter(_logger, stage, TypeNameFormatter.ForLog(messageType), envelope.MessageId.Value);
#pragma warning restore CA1873
    }
    return true;
  }

  /// <summary>
  /// Double-fire prevention on the outbox copy of a message this service already handled (marked
  /// <see cref="Dispatch.DispatchModes.LocalDispatch"/>): a receptor that also fires at a local stage is
  /// dropped, because the local run already ran it. A runtime registration always; a generated receptor
  /// when owned domains are configured. A receptor registered only at PreOutbox observes the outbox and
  /// is always kept, now that every send, publish and cascade marks the copies it handled (#1398).
  /// Details for RUNTIME registrations, with or without owned domains: on the outbox
  /// copy of a message this service already dispatched locally (<see cref="Dispatch.DispatchModes.LocalDispatch"/>),
  /// drops a runtime receptor that is also registered at a local dispatch stage, because that local
  /// dispatch already ran it. A framework registrar registers one receptor at the local stage AND at
  /// PreOutbox, the latter for outbox rows nothing dispatched locally. A generated receptor needs no
  /// such rule: its dedup record carries one id at every stage, while a runtime registration's id names
  /// its stage, so nothing else stops the second run. A receptor registered only at PreOutbox, which
  /// observes the outbox rather than handling the message, is kept.
  /// </summary>
  /// <docs>fundamentals/lifecycle/lifecycle-stages#when-each-stage-fires</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/RuntimeReceptorLocalDispatchComponentTests.cs:PreOutbox_LocallyDispatchedCopy_SkipsARuntimeReceptorThatAlsoRegisteredLocallyAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/RuntimeReceptorLocalDispatchComponentTests.cs:PreOutbox_UnflaggedCopy_RunsARuntimeReceptorThatAlsoRegisteredLocallyAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/RuntimeReceptorLocalDispatchComponentTests.cs:PreOutbox_LocallyDispatchedCopy_StillRunsARuntimeReceptorRegisteredOnlyAtPreOutboxAsync</tests>
  private IReadOnlyList<ReceptorInfo> _withoutRuntimeReceptorsThatRanLocally(
      IMessageEnvelope envelope,
      Type messageType,
      LifecycleStage stage,
      IReadOnlyList<ReceptorInfo> receptors,
      bool isPreOutbox) {
    if (!isPreOutbox || !envelope.DispatchContext.Mode.HasFlag(Dispatch.DispatchModes.LocalDispatch)) {
      return receptors;
    }
    List<ReceptorInfo>? kept = null;
    for (var i = 0; i < receptors.Count; i++) {
      var receptor = receptors[i];
      var ranLocally = receptor.RuntimeInstance is not null
        ? _isRegisteredForLocalDispatch(messageType, receptor.RuntimeInstance)
        // A generated receptor also registered at a local stage: with owned domains configured its
        // outbox echo is suppressed (with none, every stage fires, as it always has). One registered
        // only at PreOutbox observes the outbox and never ran locally, so it is kept either way.
        : _ownedDomains.Count > 0 && _isGeneratedReceptorRegisteredForLocalDispatch(messageType, receptor.ReceptorId);
      if (ranLocally) {
        kept ??= [.. receptors.Take(i)];
        continue;
      }
      kept?.Add(receptor);
    }
    if (kept is null) {
      return receptors;
    }
    if (kept.Count == 0) {
      _ensureLogger();
      if (_logger?.IsEnabled(LogLevel.Debug) == true) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through (#2548)
        ReceptorInvokerLog.SkippedLocalDispatchPreOutbox(_logger, stage, TypeNameFormatter.ForLog(messageType), envelope.MessageId.Value);
#pragma warning restore CA1873
      }
    }
    return kept;
  }

  private bool _isGeneratedReceptorRegisteredForLocalDispatch(Type messageType, string receptorId) =>
    _registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateInline).Any(r => r.RuntimeInstance is null && r.ReceptorId == receptorId)
    || _registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateDetached).Any(r => r.RuntimeInstance is null && r.ReceptorId == receptorId);

  private bool _isRegisteredForLocalDispatch(Type messageType, object instance) =>
    _registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateInline).Any(r => ReferenceEquals(r.RuntimeInstance, instance))
    || _registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateDetached).Any(r => ReferenceEquals(r.RuntimeInstance, instance));

  /// <summary>
  /// Handles the "no receptors registered" branch: logs the skip and still fires message tags
  /// so that terminal-stage tag hooks (PostAllPerspectivesDetached, PostLifecycleDetached) run.
  /// </summary>
  private async ValueTask _handleNoReceptorsRegisteredAsync(
      object message,
      Type messageType,
      LifecycleStage stage,
      IMessageEnvelope envelope,
      IScopeContext? scopeForTags,
      ILifecycleContext? context,
      Tags.MessageChanges? changes) {
    _ensureLogger();
    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through (#2548)
      ReceptorInvokerLog.NoReceptorsRegistered(_logger, stage, TypeNameFormatter.ForLog(messageType), envelope.MessageId.Value);
#pragma warning restore CA1873
    }
    await _processTagsAsync(message, messageType, stage, scopeForTags, context, changes).ConfigureAwait(false);
  }

  /// <summary>
  /// Cross-worker dedup: prevents the same message+stage from being processed twice (e.g.
  /// TransportConsumerWorker and InboxDispatchWorker both firing PostInbox). For
  /// perspective-scoped stages the dedup key also includes context.PerspectiveType so each of
  /// N perspectives gets its own claim. Returns false when the stage was already claimed so the
  /// caller can short-circuit.
  /// </summary>
  private bool _tryClaimStageTracker(
      IMessageEnvelope envelope,
      Type messageType,
      LifecycleStage stage,
      ILifecycleContext? context) {
    if (_stageTracker is null) {
      return true;
    }
    if (_stageTracker.TryClaim(envelope.MessageId.Value, stage, context?.PerspectiveType)) {
      return true;
    }
    _ensureLogger();
    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through (#2548)
      ReceptorInvokerLog.SkippedStageTrackerDedup(_logger, stage, TypeNameFormatter.ForLog(messageType), envelope.MessageId.Value);
#pragma warning restore CA1873
    }
    return false;
  }

  /// <summary>Logs that replay-mode filtering removed every remaining receptor.</summary>
  private void _logSkippedReplayModeFilter(IMessageEnvelope envelope, Type messageType, LifecycleStage stage) {
    _ensureLogger();
    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through (#2548)
      ReceptorInvokerLog.SkippedReplayModeFilter(_logger, stage, TypeNameFormatter.ForLog(messageType), envelope.MessageId.Value);
#pragma warning restore CA1873
    }
  }

  /// <summary>
  /// Extracts the payload from an envelope, unwrapping Routed&lt;T&gt; wrappers.
  /// Returns null if the message should be skipped (RoutedNone or null value).
  /// </summary>
  /// <summary>
  /// The message a stage handles: the envelope's payload, or null when there is none or a receptor refused the message
  /// at an earlier stage (#2653), so no later stage handles a refused message.
  /// </summary>
  private static object? _messageToHandle(IMessageEnvelope envelope) =>
    CommandRefusal.IsRefused(envelope) ? null : _extractMessage(envelope);

  private static object? _extractMessage(IMessageEnvelope envelope) {
    var message = envelope.Payload;

    // Unwrap Routed<T> if the payload contains a routing wrapper
    if (message is Dispatch.IRouted routed) {
      if (routed.Mode == Dispatch.DispatchModes.None || routed.Value == null) {
        return null;
      }
      message = routed.Value;
    }

    return message;
  }

  /// <summary>
  /// The stage's security context, from <see cref="_establishSecurityContextAsync"/>. A stage of a dispatch handled
  /// in this process, which its entry already admitted, runs without one rather than being refused (#1419).
  /// </summary>
  private async ValueTask<IScopeContext?> _establishStageSecurityContextAsync(
      IMessageEnvelope envelope,
      LifecycleStage stage,
      Type messageType,
      CancellationToken cancellationToken) {
    try {
      return await _establishSecurityContextAsync(envelope, cancellationToken).ConfigureAwait(false);
    } catch (SecurityContextRequiredException) when (Dispatch.LocalDispatchAdmission.IsAdmitted) {
      // Refusing it here, after its handler ran, would protect nothing, so it runs without a context
      _ensureLogger();
      if (_logger is not null) {
#pragma warning disable CA1873 // an exception path: the name is read only once the refusal was thrown
        ReceptorInvokerLog.LocalStageRanWithoutContext(_logger, stage, TypeNameFormatter.ForLog(messageType), envelope.MessageId.Value);
#pragma warning restore CA1873
      }
      return null;
    }
  }

  /// <summary>
  /// Establishes security context from the envelope via the registered security provider.
  /// Sets the scope context accessor if security context is established.
  /// </summary>
  private async ValueTask<IScopeContext?> _establishSecurityContextAsync(
      IMessageEnvelope envelope,
      CancellationToken cancellationToken) {
    var securityProvider = _scopedProvider.GetService<IMessageSecurityContextProvider>();
    if (securityProvider is null) {
      return null;
    }

    var securityContext = await securityProvider
      .EstablishContextAsync(envelope, _scopedProvider, cancellationToken)
      .ConfigureAwait(false);

    if (securityContext is not null) {
      var accessor = _scopedProvider.GetService<IScopeContextAccessor>();
      if (accessor is not null) {
        accessor.Current = securityContext;
      }
    }

    return securityContext;
  }

  /// <summary>
  /// Extracts caller info from the first Current hop in the envelope (captured at dispatch time).
  /// </summary>
  private static CallerInfo? _extractCallerInfo(IMessageEnvelope envelope) {
    if (envelope.Hops is not { Count: > 0 }) {
      return null;
    }

    for (int i = 0; i < envelope.Hops.Count; i++) {
      var hop = envelope.Hops[i];
      if (hop.Type == HopType.Current && hop.CallerMemberName is not null) {
        return new CallerInfo(
            hop.CallerMemberName,
            hop.CallerFilePath ?? string.Empty,
            hop.CallerLineNumber ?? 0);
      }
    }

    return null;
  }

  /// <summary>
  /// Sets message context from envelope for injectable IMessageContext.
  /// Establishes ImmutableScopeContext with propagation when security extraction failed but envelope has scope.
  /// </summary>
  private async ValueTask<MessageContext> _setMessageContextAsync(
      IMessageEnvelope envelope,
      IScopeContext? securityContext,
      CallerInfo? callerInfo,
      CancellationToken cancellationToken) {
    IScopeContext? scopeForContext = securityContext ?? envelope.GetCurrentScope();

    // When extraction fails but envelope has scope, wrap in ImmutableScopeContext with propagation.
    if (securityContext is null && scopeForContext is not null) {
      scopeForContext = await _promoteScopeWithPropagationAsync(scopeForContext, envelope, cancellationToken).ConfigureAwait(false);
    }

    // Build + establish via the ONE shared step (identity + scope + both accessors). Non-null here: the caller
    // only invokes this when an IMessageContextAccessor is registered. The AsyncLocal writes inside do NOT flow
    // back across this method's ConfigureAwait(false) boundary — InvokeAsync re-establishes the returned context
    // synchronously so it reaches the receptor body (the boundary fix). See InvokeAsync.
    return Security.SecurityContextHelper.BuildAndEstablishMessageContext(envelope, scopeForContext, _scopedProvider, callerInfo)!;
  }

  /// <summary>
  /// Wraps an existing scope in ImmutableScopeContext with ShouldPropagate=true so that
  /// CascadeContext.GetSecurityFromAmbient() can find it when receptors return events.
  /// Also invokes security callbacks.
  /// </summary>
  private async ValueTask<IScopeContext> _promoteScopeWithPropagationAsync(
      IScopeContext scopeForContext,
      IMessageEnvelope envelope,
      CancellationToken cancellationToken) {
    var immutableScope = ImmutableScopeContext.PromoteToPropagating(scopeForContext);

    // Set on accessor so GetSecurityFromAmbient() can find it
    var accessor = _scopedProvider.GetService<IScopeContextAccessor>();
    if (accessor is not null) {
      accessor.Current = immutableScope;
    }

    // Invoke security callbacks so a consumer's security callback sets its tenant context
    var callbacks = _scopedProvider.GetServices<ISecurityContextCallback>();
    foreach (var callback in callbacks) {
      cancellationToken.ThrowIfCancellationRequested();
      await callback.OnContextEstablishedAsync(immutableScope, envelope, _scopedProvider, cancellationToken)
        .ConfigureAwait(false);
    }

    return immutableScope;
  }

  /// <summary>
  /// Filters receptors during Replay/Rebuild based on per-event idempotency semantics.
  /// <list type="bullet">
  ///   <item>Live mode → all receptors pass through.</item>
  ///   <item>Replay/Rebuild + <see cref="ILifecycleContext.IsNewEvent"/> true → all receptors
  ///   fire (this event has never been processed before).</item>
  ///   <item>Replay/Rebuild + <c>IsNewEvent</c> false → only receptors declared fully
  ///   idempotent via <c>[ReceptorIdempotent(AlwaysFire = true)]</c> fire
  ///   (<see cref="ReceptorInfo.FireDuringReplay"/>).</item>
  /// </list>
  /// </summary>
  private static List<ReceptorInfo> _onlyRunOnRepair(IReadOnlyList<ReceptorInfo> receptors) {
    var opted = new List<ReceptorInfo>(receptors.Count);
    foreach (var receptor in receptors) {
      if (receptor.RunOnRepair) {
        opted.Add(receptor);
      }
    }
    return opted;
  }

  private static IReadOnlyList<ReceptorInfo> _filterForReplayMode(
      IReadOnlyList<ReceptorInfo> receptors,
      ILifecycleContext? context) {
    if (context is null || context.ProcessingMode is not (ProcessingMode.Replay or ProcessingMode.Rebuild)) {
      return receptors;
    }

    // In Replay/Rebuild, new events still fire all receptors — they have never had their
    // lifecycle invoked before, so there is nothing to be idempotent about. Only
    // already-processed events need to filter down to AlwaysFire receptors.
    if (context.IsNewEvent) {
      return receptors;
    }

    var filtered = new List<ReceptorInfo>(receptors.Count);
    for (int i = 0; i < receptors.Count; i++) {
      if (receptors[i].FireDuringReplay) {
        filtered.Add(receptors[i]);
      }
    }
    return filtered;
  }

  /// <summary>
  /// Groups parameters for a single receptor invocation to reduce parameter count.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Positional record whose purpose is to group invocation parameters — it is itself the fix for S107 on methods that would otherwise take these 8 values individually.")]
  private readonly record struct ReceptorInvocationContext(
    object Message,
    Type MessageType,
    IMessageEnvelope Envelope,
    LifecycleStage Stage,
    ILifecycleContext? LifecycleContext,
    CallerInfo? CallerInfo,
    Guid? ExtractedStreamId,
    ActivityContext ParentContext);

  /// <summary>
  /// Invokes a single receptor with tracing, sync awaiting, and event cascading.
  /// </summary>
  /// <remarks>
  /// Emits paired structured Debug logs (EventIds 16/17) bracketing the actual receptor
  /// dispatch so that an operator can observe firing counts per <c>(ReceptorId, MessageId, Stage)</c>
  /// in Aspire or file sinks. The post-invocation log runs from a <c>finally</c> block so
  /// exceptions are still reported with <c>IsError=true</c> plus the exception type.
  /// </remarks>
  /// <docs>operations/observability/tracing#exception-recording</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerLoggingTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerBranchCoverageTests.cs:InvokeAsync_SampledActivity_ThrowingReceptor_MarksTheSpanErrorAndRecordsOneExceptionEventAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerBranchCoverageTests.cs:InvokeAsync_SampledActivity_SuccessfulReceptor_RecordsNoExceptionEventAsync</tests>
  private async ValueTask _invokeReceptorAsync(
      ReceptorInfo receptor,
      ReceptorInvocationContext ctx,
      CancellationToken cancellationToken) {
    using var receptorActivity = WhizbangActivitySource.Tracing.StartActivity(
      $"Receptor {receptor.ReceptorId}",
      ActivityKind.Internal,
      parentContext: ctx.ParentContext);
    receptorActivity?.SetTag("whizbang.receptor.id", receptor.ReceptorId);
    receptorActivity?.SetTag("whizbang.receptor.message_type", TypeNameFormatter.DisplayName(ctx.MessageType));
    receptorActivity?.SetTag("whizbang.lifecycle.stage", ctx.Stage.ToString());

    // Pre-resolve log fields once per receptor invocation so both the "firing" and "fired" lines
    // share the same identity tuple. The envelope is single-threaded per message, so these values
    // do not change between the two log calls.
    var messageId = ctx.Envelope.MessageId.Value;
    var streamId = ctx.ExtractedStreamId ?? Guid.Empty;
    var messageTypeName = TypeNameFormatter.DisplayName(ctx.MessageType);
    Guid correlationId = Guid.Empty;
    string sourceService = string.Empty;
    if (ctx.Envelope.Hops is { Count: > 0 } hops) {
      correlationId = hops[0].CorrelationId?.Value ?? Guid.Empty;
      sourceService = hops[^1].ServiceInstance.ServiceName ?? string.Empty;
    }

    _ensureLogger();

    if (await _isDoubleFireAndSkipOrThrowAsync(receptor, ctx, messageId, streamId, sourceService, cancellationToken).ConfigureAwait(false)) {
      return;
    }

    // The receptor interceptors decide before anything of the receptor runs (#1996). A denial skips it, records no
    // invocation and cascades nothing; a denial that must not pass silently throws to the stage's caller.
    if (!await _admitAsync(receptor, ctx.Envelope, cancellationToken).ConfigureAwait(false)) {
      return;
    }

    if (_logger is not null) {
      ReceptorInvokerLog.ReceptorFiring(_logger, receptor.ReceptorId, ctx.Stage, messageId, streamId, messageTypeName, correlationId, sourceService);
    }
    if (_firingObserver is not null) {
      await _firingObserver.OnReceptorFiringAsync(receptor.ReceptorId, ctx.Stage, messageId, ctx.Envelope, cancellationToken).ConfigureAwait(false);
    }
    var stopwatch = Stopwatch.StartNew();

    // The fired notification goes out on both paths; the failure path carries the exception with it.
    async ValueTask RecordFiredAsync(bool isError, string? exceptionTypeName, Exception? capturedException) {
      stopwatch.Stop();
      var fireFields = new ReceptorFireLogFields(
        messageId,
        streamId,
        messageTypeName,
        correlationId,
        sourceService,
        stopwatch,
        isError,
        exceptionTypeName,
        capturedException);
      await _notifyReceptorFiredAsync(receptor, ctx, fireFields, cancellationToken).ConfigureAwait(false);
    }

    try {
      await _invokeReceptorBodyAsync(receptor, ctx, receptorActivity, stopwatch, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) {
      var exceptionTypeName = TypeNameFormatter.DisplayName(ex.GetType());
      receptorActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
      // One OpenTelemetry exception event carries the type, message and stack trace (#1902); backends turn it into
      // an exception record tied to the trace, so a handler need not log the exception again to keep it.
      receptorActivity?.AddException(ex);
      await RecordFiredAsync(isError: true, exceptionTypeName, ex).ConfigureAwait(false);
      throw;
    }
    await RecordFiredAsync(isError: false, exceptionTypeName: null, capturedException: null).ConfigureAwait(false);
  }

  /// <summary>
  /// Double-fire guardrail: consults the dedup store for a prior invocation of this receptor
  /// against this envelope. Per-receptor (not per-stage), so a filter bug that lets the same
  /// receptor fire at both LocalImmediateInline AND PreOutboxInline is caught here. Receptors
  /// declared <c>[ReceptorIdempotent]</c> bypass — they've opted in to re-firing. Perspective-
  /// scoped stages are exempt because the SAME receptor legitimately fires once per perspective
  /// per event. Returns true when the caller should skip the invocation; throws
  /// <see cref="DuplicateReceptorFireException"/> when configured behaviour is Throw.
  /// </summary>
  private async ValueTask<bool> _isDoubleFireAndSkipOrThrowAsync(
      ReceptorInfo receptor,
      ReceptorInvocationContext ctx,
      Guid messageId,
      Guid streamId,
      string sourceService,
      CancellationToken cancellationToken) {
    if (_invocationTracking != Configuration.ReceptorInvocationTracking.TrackAndEnforce
        || _dedupStore is null
        || receptor.IsIdempotent) {
      return false;
    }
    var currentIsPerspectiveScoped = ctx.LifecycleContext?.PerspectiveType is not null
      || ctx.Stage is LifecycleStage.PrePerspectiveInline
                   or LifecycleStage.PrePerspectiveDetached
                   or LifecycleStage.PostPerspectiveInline
                   or LifecycleStage.PostPerspectiveDetached;
    if (currentIsPerspectiveScoped) {
      return false;
    }
    // Once per service: only a record this service wrote stops the receptor, unless it is marked to run
    // once across services. A host that does not know its own name compares with every record, as before.
    var serviceName = receptor.IsOnceAcrossServices ? null : _serviceName;
    var prior = await _dedupStore.TryGetPriorInvocationAsync(ctx.Envelope, receptor.ReceptorId, serviceName, cancellationToken).ConfigureAwait(false);
    if (prior is null) {
      return false;
    }
    if (_onDoubleFire == Configuration.DoubleFireBehavior.Throw) {
      throw new DuplicateReceptorFireException(
        receptorId: receptor.ReceptorId,
        currentStage: ctx.Stage,
        priorStage: prior.Stage,
        messageId: messageId,
        priorInvocation: prior);
    }
    if (_logger is not null) {
      ReceptorInvokerLog.ReceptorAlreadyFiredSkip(
        _logger,
        receptor.ReceptorId,
        ctx.Stage,
        prior.Stage,
        messageId,
        streamId,
        sourceService,
        prior.CompletedAt);
    }
    return true;
  }

  /// <summary>
  /// Runs the receptor body: establishes AwaitPerspectiveSync context, sets ambient lifecycle
  /// context, logs caller info, dispatches to the compiled receptor delegate, cascades any
  /// returned messages, and records the invocation in the dedup store on success. Exceptions
  /// propagate so the outer catch can flag the activity and rethrow.
  /// </summary>
  private async ValueTask _invokeReceptorBodyAsync(
      ReceptorInfo receptor,
      ReceptorInvocationContext ctx,
      Activity? receptorActivity,
      Stopwatch stopwatch,
      CancellationToken cancellationToken) {
    // #1390 (7.1): the locks the message takes are acquired before its receptor runs (a refusal ends as a command
    // refusal), and a receptor that fails gives back what it acquired (D6). Its grants ride what it causes (D4).
    var held = _namedLocks is null ? null : await _namedLocks.EnterAsync(ctx.Message, ctx.Envelope, cancellationToken).ConfigureAwait(false);
    if (held is null) {
      await _invokeReceptorBodyUnlockedAsync(receptor, ctx, receptorActivity, stopwatch, cancellationToken).ConfigureAwait(false);
      return;
    }
    using var grants = Locks.LockGrantCarrier.Enter(held.Grants);
    try {
      await _invokeReceptorBodyUnlockedAsync(receptor, ctx, receptorActivity, stopwatch, cancellationToken).ConfigureAwait(false);
    } catch {
      await _namedLocks!.CompensateAsync(held).ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>The receptor body, sync wait, invocation, cascade and dedup record, under whatever locks the caller holds.</summary>
  private async ValueTask _invokeReceptorBodyUnlockedAsync(
      ReceptorInfo receptor,
      ReceptorInvocationContext ctx,
      Activity? receptorActivity,
      Stopwatch stopwatch,
      CancellationToken cancellationToken) {
    // #2659: one handling's reads span its body and the cascade of what it returns, which runs after the body's held
    // writes are released, so the event a receptor returns names the stream version its body read.
    using var reads = StreamReads.Begin();
    // Await perspective sync if needed — returns SyncContext to set in THIS execution context
    // (AsyncLocal values set inside child async methods don't flow back to the parent).
    var syncContext = await _awaitPerspectiveSyncAsync(receptor, ctx.ExtractedStreamId, ctx.LifecycleContext, ctx.Message is IEvent, cancellationToken).ConfigureAwait(false);
    if (syncContext is not null) {
      SyncContextAccessor.CurrentContext = syncContext;
    }

    _setAmbientLifecycleContext(ctx.LifecycleContext);
    _logCallerInfo(receptor, ctx.CallerInfo);

    // InvokeAsync is a pre-compiled delegate (no reflection). The body runs inside the handling of its envelope, so an
    // event it publishes explicitly derives its id from the handling, as what it returns does (#2274), and a strong id
    // it creates derives from the handling, its service and its receptor (#2604)
    object? result;
    using (ReceptorHandling.Enter(ctx.Envelope, _serviceName, receptor.ReceptorId)) {
      result = await _invokeHoldingWritesAsync(receptor, ctx, cancellationToken).ConfigureAwait(false);
    }

    receptorActivity?.SetStatus(ActivityStatusCode.Ok);
    receptorActivity?.SetTag("whizbang.receptor.has_result", result is not null);

    if (result is not null && _eventCascader is not null) {
      // The receptor's [DefaultRouting] applies here as it does on a local call (#1410 follow-up)
      await _eventCascader.CascadeFromResultAsync(result, sourceEnvelope: ctx.Envelope, receptorDefault: receptor.DefaultRouting, cancellationToken).ConfigureAwait(false);
    }

    // Record the invocation on success. RecordInvocationAsync is the only mutation of the
    // envelope's ReceptorInvocations list, so on exception (caught by caller) nothing is
    // recorded and a retry can re-fire cleanly.
    if (_invocationTracking != Configuration.ReceptorInvocationTracking.Off && _dedupStore is not null) {
      var record = new ReceptorInvocationRecord {
        ReceptorId = receptor.ReceptorId,
        Stage = ctx.Stage,
        CompletedAt = DateTimeOffset.UtcNow,
        Duration = stopwatch.Elapsed,
        ServiceName = _serviceName ?? string.Empty
      };
      await _dedupStore.RecordInvocationAsync(ctx.Envelope, record, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Runs the receptor's body with the outbox writes it makes held back until it returns (#2653), so a refusal can drop
  /// them: on success, and on any failure that is not a refusal, they go where the dispatcher would have put them (the
  /// unit of work an outer step opened, or the outbox strategy, queued and flushed); on a refusal they are dropped.
  /// With no outbox to write to, nothing is held, so the dispatcher still sees a host without an outbox.
  /// </summary>
  /// <docs>fundamentals/receptors/command-refusal#what-the-receptor-queued-is-dropped</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerRefusalTests.cs</tests>
  private async ValueTask<object?> _invokeHoldingWritesAsync(
      ReceptorInfo receptor, ReceptorInvocationContext ctx, CancellationToken cancellationToken) {
    if (DispatchOutboxCollector.Current is null && _outboxStrategy() is null) {
      return await receptor.InvokeAsync(_scopedProvider, ctx.Message, ctx.Envelope, ctx.CallerInfo, cancellationToken).ConfigureAwait(false);
    }
    return await CommandRefusal.HoldingWritesAsync(
      (Invoker: this, Receptor: receptor, Ctx: ctx, Token: cancellationToken),
      static s => s.Receptor.InvokeAsync(s.Invoker._scopedProvider, s.Ctx.Message, s.Ctx.Envelope, s.Ctx.CallerInfo, s.Token),
      static (s, held) => CommandRefusal.QueueAndFlushAsync(s.Invoker._outboxStrategy()!, held, s.Token),
      new HeldHandling(_heldWrites(), receptor.ReceptorId, ctx.Message.GetType(), ctx.Envelope.MessageId.Value)).ConfigureAwait(false);
  }

  /// <summary>The watch this invoker's holds are measured on (#2782), made the first time a body holds its writes.</summary>
  private HeldWritesWatch _heldWrites() =>
    _heldWritesWatch ??= new HeldWritesWatch(
      _scopedProvider.GetService<TimeProvider>() ?? TimeProvider.System, _heldWritesWarningThreshold,
      _scopedProvider.GetService<Observability.DispatcherMetrics>(), _scopedProvider);

  /// <summary>The outbox strategy of this invoker's scope, resolved once; null in a host without an outbox.</summary>
  private IWorkCoordinatorStrategy? _outboxStrategy() {
    if (!_outboxStrategyResolved) {
      _outboxStrategyInstance = _scopedProvider.GetService<IWorkCoordinatorStrategy>();
      _outboxStrategyResolved = true;
    }
    return _outboxStrategyInstance;
  }

  /// <summary>Sets the ambient lifecycle context so runtime-registered receptors
  /// (IAcceptsLifecycleContext) can resolve it via the accessor.</summary>
  private void _setAmbientLifecycleContext(ILifecycleContext? lifecycleContext) {
    if (lifecycleContext is null) {
      return;
    }
    var lifecycleContextAccessor = _scopedProvider.GetService<ILifecycleContextAccessor>();
    if (lifecycleContextAccessor is not null) {
      lifecycleContextAccessor.Current = lifecycleContext;
    }
  }

  /// <summary>
  /// Groups the pre-resolved log identity and outcome fields that bracket a receptor invocation,
  /// so the paired Firing/Fired log lines share the same tuple without a long parameter list.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Positional record whose purpose is to group the fields of a single receptor fire log emission — it is itself the fix for S107 on the notify-fired helper.")]
  private readonly record struct ReceptorFireLogFields(
    Guid MessageId,
    Guid StreamId,
    string MessageTypeName,
    Guid CorrelationId,
    string SourceService,
    Stopwatch Stopwatch,
    bool IsError,
    string? ExceptionTypeName,
    Exception? CapturedException);

  /// <summary>Paired "fired" log + observer notification from the finally block. The observer's
  /// exception rides out with whatever is already propagating.</summary>
  private async ValueTask _notifyReceptorFiredAsync(
      ReceptorInfo receptor,
      ReceptorInvocationContext ctx,
      ReceptorFireLogFields fields,
      CancellationToken cancellationToken) {
    if (_logger is not null) {
      ReceptorInvokerLog.ReceptorFired(_logger, receptor.ReceptorId, ctx.Stage, fields.MessageId, fields.StreamId, fields.MessageTypeName, fields.CorrelationId, fields.SourceService, fields.Stopwatch.ElapsedMilliseconds, fields.IsError, fields.ExceptionTypeName);
    }
    if (_firingObserver is not null) {
      await _firingObserver.OnReceptorFiredAsync(
        receptor.ReceptorId,
        ctx.Stage,
        fields.MessageId,
        ctx.Envelope,
        fields.Stopwatch.Elapsed,
        fields.CapturedException,
        cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Checks for [AwaitPerspectiveSync] attributes and awaits sync if needed.
  /// Returns the last SyncContext so the caller can set it on the ambient AsyncLocal
  /// (AsyncLocal values set inside child async methods don't flow back to the parent).
  /// </summary>
  /// <param name="messageIsEvent">Whether the message is an event: only an event's own id is one a perspective applies.</param>
  private async ValueTask<SyncContext?> _awaitPerspectiveSyncAsync(
      ReceptorInfo receptor,
      Guid? extractedStreamId,
      ILifecycleContext? context,
      bool messageIsEvent,
      CancellationToken cancellationToken) {
    if (_syncAwaiter is null || receptor.SyncAttributes is not { Count: > 0 }) {
      return null;
    }

    SyncContext? lastSyncContext = null;
    foreach (var syncAttr in receptor.SyncAttributes) {
      var timeout = TimeSpan.FromMilliseconds(syncAttr.EffectiveTimeoutMs);
      SyncResult syncResult;

      if (extractedStreamId.HasValue) {
        (syncResult, lastSyncContext) = await _awaitStreamSyncAsync(syncAttr, extractedStreamId.Value, timeout, messageIsEvent ? context : null, cancellationToken).ConfigureAwait(false);
      } else {
        // Fall back to scope-based sync when no stream ID extractor
        var syncOptions = syncAttr.EventTypes is { Count: > 0 }
            ? SyncFilter.ForEventTypes([.. syncAttr.EventTypes]).WithTimeout(timeout).Build()
            : SyncFilter.CurrentScope().WithTimeout(timeout).Build();

        syncResult = await _syncAwaiter.WaitAsync(syncAttr.PerspectiveType, syncOptions, cancellationToken).ConfigureAwait(false);
      }

      // If FireBehavior is FireOnSuccess and we timed out, throw an exception
      if (syncAttr.FireBehavior == SyncFireBehavior.FireOnSuccess && syncResult.Outcome == SyncOutcome.TimedOut) {
        throw new PerspectiveSyncTimeoutException(
            syncAttr.PerspectiveType,
            timeout,
            $"Perspective sync timed out waiting for {TypeNameFormatter.ForLog(syncAttr.PerspectiveType)} before invoking receptor {receptor.ReceptorId}");
      }
    }

    return lastSyncContext;
  }

  /// <summary>
  /// Awaits stream-based sync and creates SyncContext for receptor access.
  /// Returns both the SyncResult and the SyncContext so the caller can set it
  /// on the ambient AsyncLocal in the correct execution context.
  /// </summary>
  private async ValueTask<(SyncResult Result, SyncContext Context)> _awaitStreamSyncAsync(
      ReceptorSyncAttributeInfo syncAttr,
      Guid streamId,
      TimeSpan timeout,
      ILifecycleContext? context,
      CancellationToken cancellationToken) {
    var eventTypes = syncAttr.EventTypes?.ToArray();

    // When EventTypes is explicitly specified, the events being waited for may differ
    // from the current message (cross-scope sync). In that case, we must NOT pass
    // context.EventId as eventIdToAwait — it would be the current message's ID (e.g.,
    // a command ID), not the ID of the tracked event. This would cause Priority 1 in
    // _resolveExpectedEventIds to return the wrong ID, bypassing the correct
    // stream-based lookup (Priority 2) and returning immediately without waiting.
    // #2640: a command's own id is never awaited either (the caller passes no context for one): no perspective applies a
    // command, so that wait could only time out. The stream's tracked events are waited for instead.
    var eventIdToAwait = eventTypes is { Length: > 0 } ? null : context?.EventId;

    var syncResult = await _syncAwaiter!.WaitForStreamAsync(
        syncAttr.PerspectiveType,
        streamId,
        eventTypes,
        timeout,
        eventIdToAwait: eventIdToAwait,
        cancellationToken).ConfigureAwait(false);

    // Create SyncContext - caller sets it on AsyncLocal to ensure it flows to receptor
    var syncContext = new SyncContext {
      StreamId = streamId,
      PerspectiveType = syncAttr.PerspectiveType,
      Outcome = syncResult.Outcome,
      EventsAwaited = syncResult.EventsAwaited,
      ElapsedTime = syncResult.ElapsedTime,
      FailureReason = syncResult.Outcome == SyncOutcome.TimedOut ? "Timeout exceeded" : null
    };

    return (syncResult, syncContext);
  }

  /// <summary>
  /// Logs caller info for debugging dispatch-to-receptor traceability.
  /// </summary>
  private void _logCallerInfo(ReceptorInfo receptor, CallerInfo? callerInfo) {
    if (callerInfo is null) {
      return;
    }

    _ensureLogger();
    if (_logger is not null) {
      var callerInfoString = callerInfo.ToString();
      ReceptorInvokerLog.ReceptorInvokedFromCaller(_logger, receptor.ReceptorId, callerInfoString);
    }
  }

  /// <summary>
  /// Processes message tags after all receptors complete at the current lifecycle stage.
  /// Tags (signaltags, UI notification pushes, metric emitters, etc.) fire-and-forget so
  /// slow tag handlers cannot throttle pipeline throughput — a slow SignalR push or HTTP
  /// notification must not gate perspective progress. Exceptions thrown by tag handlers are
  /// observed asynchronously and logged via <see cref="ReceptorInvokerLog.TagProcessingError"/>; they do not
  /// propagate to the caller. The tag processor itself is a singleton (see
  /// <c>ServiceCollectionExtensions</c>) and creates its own DI scope internally, so scope
  /// lifetime is safe across the fire-and-forget boundary.
  /// </summary>
  /// <remarks>
  /// <b>Semantic change (2026-04-23):</b> tags were previously awaited, which coupled
  /// pipeline throughput to external notification latency. Tags must therefore be used only
  /// for <em>side-effects</em> (notifications, metrics, audit emits) — never for validation
  /// or gating. Receptors remain the correct place for side effects that must complete
  /// before the next stage fires.
  /// </remarks>
  /// <docs>fundamentals/messages/message-tags#when-tag-processing-is-skipped</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorSuppressionTests.cs:InvokeAsync_ReplayOrRebuild_NoReceptorsRegistered_AlreadyProcessedEvent_SuppressesTagProcessingAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorSuppressionTests.cs:InvokeAsync_ReplayOrRebuild_AlwaysFireReceptor_AlreadyProcessedEvent_SuppressesTagProcessingAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorSuppressionTests.cs:InvokeAsync_ReplayMode_NewLateEvent_ProcessesTagHooksOnceAsync</tests>
  private ValueTask _processTagsAsync(
      object message,
      Type messageType,
      LifecycleStage stage,
      IScopeContext? scope,
      ILifecycleContext? context,
      Tags.MessageChanges? changes) {
    // Already-processed events re-traversed during Replay or Rebuild must not re-fire side-effect tag hooks;
    // brand-new late arrivals (IsNewEvent == true) still run their tag hooks once (#3129).
    if (context is { IsReplay: true, IsNewEvent: false }) {
      return ValueTask.CompletedTask;
    }

    var tagProcessor = _scopedProvider.GetService<IMessageTagProcessor>();
    if (tagProcessor is null) {
      return ValueTask.CompletedTask;
    }

    // The handlers outlive the stage that starts them, so they run on the detached-stage token, never the stage's own:
    // a lease or a caller's token ends with the stage, and the host's stop ends them only after the grace period (#2683)
    var task = tagProcessor.ProcessTagsAsync(message, messageType, stage, scope, changes, Lifecycle.DetachedStageCancellation.HostStopping(_scopedProvider));

    // Fast-path: if ProcessTagsAsync completed synchronously (common case: no tags
    // registered for this message type), no background observation is needed.
    if (task.IsCompletedSuccessfully) {
      return ValueTask.CompletedTask;
    }

    // Recorded, so a stopping host waits for the handler instead of disposing the provider it resolves from (#1721)
    var observed = _observeTagProcessingAsync(task.AsTask(), messageType, stage);
    _scopedProvider.GetService<DetachedLifecycleWork>()?.Track(observed);
    return ValueTask.CompletedTask;
  }

  private async Task _observeTagProcessingAsync(Task task, Type messageType, LifecycleStage stage) {
    try {
      await task.ConfigureAwait(false);
    } catch (OperationCanceledException ex) {
      // A canceled tag handler did not finish its side effect, whether the host stopped or the handler gave up (#2661)
      _ensureLogger();
      if (_logger?.IsEnabled(LogLevel.Information) == true) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through
        ReceptorInvokerLog.TagProcessingCanceled(_logger, ex, TypeNameFormatter.ForLog(messageType), stage);
#pragma warning restore CA1873
      }
    } catch (Exception ex) {
      _ensureLogger();
      if (_logger is not null) {
        ReceptorInvokerLog.TagProcessingError(_logger, ex, TypeNameFormatter.ForLog(messageType), stage);
      }
    }
  }

  /// <summary>
  /// Checks whether a namespace belongs to this service's owned domains.
  /// Uses hierarchical matching: exact match or child namespace (prefix with '.' separator).
  /// AOT-safe — string comparison only, no reflection.
  /// </summary>
  /// <docs>fundamentals/dispatcher/routing#owned-domain-routing</docs>
  private bool _isOwnedNamespace(string? ns) =>
    // The one hierarchical ownership rule, shared with event-subscription discovery and the integrity local lane.
    Whizbang.Core.Routing.OwnedNamespaceMatcher.IsOwned(ns, _ownedDomains);

  private void _ensureLogger() {
    _logger ??= _scopedProvider.GetService<ILoggerFactory>()?.CreateLogger("Whizbang.Core.Messaging.ReceptorInvoker");
  }

  private static partial class ReceptorInvokerLog {
    [LoggerMessage(
      EventId = 1,
      Level = LogLevel.Debug,
      Message = "Invoking receptor {ReceptorId} called from {CallerInfo}")]
    public static partial void ReceptorInvokedFromCaller(ILogger logger, string receptorId, string callerInfo);

    [LoggerMessage(
      EventId = 10,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] Skipped {Stage} for {MessageType} ({MessageId}): same-service PostInbox (source={ServiceName})")]
    public static partial void SkippedSameServicePostInbox(ILogger logger, LifecycleStage stage, string messageType, Guid messageId, string serviceName);

    [LoggerMessage(
      EventId = 11,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] Skipped {Stage} for {MessageType} ({MessageId}): owned-domain namespace filter")]
    public static partial void SkippedOwnedDomainFilter(ILogger logger, LifecycleStage stage, string messageType, Guid messageId);

    [LoggerMessage(
      EventId = 12,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] Skipped {Stage} for {MessageType} ({MessageId}): LocalDispatch flag at PreOutbox")]
    public static partial void SkippedLocalDispatchPreOutbox(ILogger logger, LifecycleStage stage, string messageType, Guid messageId);

    [LoggerMessage(
      EventId = 13,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] Skipped {Stage} for {MessageType} ({MessageId}): LifecycleStageTracker dedup (already claimed)")]
    public static partial void SkippedStageTrackerDedup(ILogger logger, LifecycleStage stage, string messageType, Guid messageId);

    [LoggerMessage(
      EventId = 14,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] Skipped {Stage} for {MessageType} ({MessageId}): all receptors filtered by replay mode")]
    public static partial void SkippedReplayModeFilter(ILogger logger, LifecycleStage stage, string messageType, Guid messageId);

    [LoggerMessage(
      EventId = 15,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] No receptors registered for {Stage} / {MessageType} ({MessageId})")]
    public static partial void NoReceptorsRegistered(ILogger logger, LifecycleStage stage, string messageType, Guid messageId);

    [LoggerMessage(
      EventId = 16,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] Firing {ReceptorId} at {Stage} for {MessageType} (MessageId={MessageId}, StreamId={StreamId}, CorrelationId={CorrelationId}, SourceService={SourceService})")]
    [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source-generated method — parameter list mirrors the structured log template placeholders and cannot be grouped without losing structured-logging semantics.")]
    public static partial void ReceptorFiring(
      ILogger logger,
      string receptorId,
      LifecycleStage stage,
      Guid messageId,
      Guid streamId,
      string messageType,
      Guid correlationId,
      string sourceService);

    [LoggerMessage(
      EventId = 17,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] Fired {ReceptorId} at {Stage} for {MessageType} in {ElapsedMs}ms (MessageId={MessageId}, StreamId={StreamId}, CorrelationId={CorrelationId}, SourceService={SourceService}, IsError={IsError}, ExceptionType={ExceptionType})")]
    [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source-generated method — parameter list mirrors the structured log template placeholders and cannot be grouped without losing structured-logging semantics.")]
    public static partial void ReceptorFired(
      ILogger logger,
      string receptorId,
      LifecycleStage stage,
      Guid messageId,
      Guid streamId,
      string messageType,
      Guid correlationId,
      string sourceService,
      long elapsedMs,
      bool isError,
      string? exceptionType);

    [LoggerMessage(
      EventId = 18,
      Level = LogLevel.Warning,
      Message = "[ReceptorInvoker] Receptor {ReceptorId} already fired at {PriorStage}, skipping duplicate attempt at {CurrentStage} (MessageId={MessageId}, StreamId={StreamId}, SourceService={SourceService}, PriorCompletedAt={PriorCompletedAt})")]
    [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source-generated method — parameter list mirrors the structured log template placeholders and cannot be grouped without losing structured-logging semantics.")]
    public static partial void ReceptorAlreadyFiredSkip(
      ILogger logger,
      string receptorId,
      LifecycleStage currentStage,
      LifecycleStage priorStage,
      Guid messageId,
      Guid streamId,
      string sourceService,
      DateTimeOffset priorCompletedAt);

    [LoggerMessage(
      EventId = 19,
      Level = LogLevel.Error,
      Message = "[ReceptorInvoker] Fire-and-forget tag processing faulted for {MessageType} at {Stage}. Tags are side-effects and do not gate pipeline throughput; check the tag handler for a bug but pipeline continues.")]
    public static partial void TagProcessingError(
      ILogger logger,
      Exception exception,
      string messageType,
      LifecycleStage stage);

    [LoggerMessage(
      EventId = 22,
      Level = LogLevel.Information,
      Message = "[ReceptorInvoker] Fire-and-forget tag processing for {MessageType} at {Stage} was canceled before it finished.")]
    public static partial void TagProcessingCanceled(ILogger logger, Exception exception, string messageType, LifecycleStage stage);

    [LoggerMessage(
      EventId = 20,
      Level = LogLevel.Debug,
      Message = "[ReceptorInvoker] {Stage} for {MessageType} ({MessageId}) ran without a security context: a stage of a dispatch handled in this process")]
    public static partial void LocalStageRanWithoutContext(ILogger logger, LifecycleStage stage, string messageType, Guid messageId);

    [LoggerMessage(
      EventId = 21,
      Level = LogLevel.Information,
      Message = "[ReceptorInvoker] Receptor {ReceptorId} refused message {MessageId} at {Stage} ({Code}): {Reason}. It completes without a retry and the refusal is sent")]
    public static partial void ReceptorRefused(ILogger logger, string receptorId, LifecycleStage stage, Guid messageId, string code, string reason);
  }
}

/// <summary>
/// No-op implementation of <see cref="IReceptorInvoker"/> used when no registry is available.
/// </summary>
/// <remarks>
/// This is used as a fallback when <c>AddWhizbangReceptorRegistry()</c> has not been called.
/// It allows the system to function without lifecycle receptor invocation.
/// </remarks>
internal sealed class NullReceptorInvoker : IReceptorInvoker {
  /// <inheritdoc/>
  public ValueTask InvokeAsync(
      IMessageEnvelope envelope,
      LifecycleStage stage,
      ILifecycleContext? context = null,
      CancellationToken cancellationToken = default) {
    // No-op - no receptors to invoke
    return ValueTask.CompletedTask;
  }
}
