// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Sagas;

/// <summary>
/// One recovery receptor the saga generator emits into a <c>[Saga]</c>-marked class.
/// </summary>
/// <param name="ClassName">Nested receptor class name, e.g. <c>SagaItemCompletedRecoveryHandler</c>.</param>
/// <param name="SagaEventClassName">Nested saga event class it handles, or <c>null</c> when it handles
/// a framework-owned event named by <paramref name="FrameworkMessageType"/> instead.</param>
/// <param name="FrameworkMessageType">Fully qualified framework event type it handles, or <c>null</c>
/// when it handles one of the saga's own generated events.</param>
/// <param name="LifecycleStage">Fully qualified <c>LifecycleStage</c> enum member the emitted
/// <c>[FireAt]</c> names. Every recovery receptor declares its stage: each one has to run inline at a
/// specific point, and the default stages are detached.</param>
/// <param name="IsCommand">True when the receptor handles a command rather than an event, so it is routed and
/// subscribed as a command handler.</param>
public sealed record SagaRecoveryReceptorShape(
    string ClassName,
    string? SagaEventClassName,
    string? FrameworkMessageType,
    string LifecycleStage,
    bool IsCommand = false);

/// <summary>
/// The compile-time shape of the six recovery receptors
/// <c>Whizbang.Sagas.Generators.SagaGenerator._emitRecoveryReceptors</c> emits into every
/// <c>[Saga]</c>-marked class that generates a service.
///
/// <para><b>Why this exists.</b> Source generators do not observe each other's output, so
/// <c>ReceptorDiscoveryGenerator</c> — which discovers receptors syntactically — cannot see these
/// classes. Left undescribed they are neither DI-registered nor routed, and the framework-owned
/// completion path never runs: a saga dispatches every item, every item finishes, and the saga
/// silently never completes. This is the receptor-side twin of <see cref="SagaEventShapes"/>.</para>
///
/// <para><b>Keeping it honest.</b> A drift guard in Whizbang.Sagas.Tests resolves each described
/// receptor against the classes actually emitted and fails if a name, message type, or lifecycle
/// stage here stops matching.</para>
/// </summary>
/// <docs>fundamentals/sagas/completion-orchestration</docs>
public static class SagaRecoveryReceptorShapes {
  /// <summary>Stage the two per-item terminal handlers declare via <c>[FireAt]</c>.</summary>
  private const string POST_ALL_PERSPECTIVES_INLINE =
      "global::Whizbang.Core.Messaging.LifecycleStage.PostAllPerspectivesInline";

  /// <summary>
  /// Stage the watchdog tick handler declares via <c>[FireAt]</c>: the receiving side, once per inbox row
  /// whichever service published the tick. The post-inbox default skips a message whose last hop is this
  /// same service, which is nearly every tick a saga has, so a saga's own scheduled ticks reached nothing.
  /// </summary>
  private const string PRE_INBOX_INLINE =
      "global::Whizbang.Core.Messaging.LifecycleStage.PreInboxInline";

  /// <summary>The framework-owned tick event the watchdog handler receives, shared by every saga.</summary>
  internal const string WATCHDOG_TICK_EVENT = "Whizbang.Sagas.SagaCompletionWatchdogTickEvent";

  /// <summary>The framework-owned abandon deadline the deadline handler receives, shared by every saga.</summary>
  internal const string ABANDON_DEADLINE_EVENT = "Whizbang.Sagas.SagaAbandonDeadlineEvent";

  /// <summary>The framework-owned reclaim trigger the reclaim handler receives, shared by every saga.</summary>
  internal const string RECLAIM_DUE_EVENT = "Whizbang.Sagas.SagaReclaimDueEvent";

  /// <summary>The framework-owned cross-service cancel command the cancel handler receives, shared by every saga.</summary>
  internal const string CANCEL_SAGA_COMMAND = "Whizbang.Sagas.CancelSagaCommand";

  /// <summary>
  /// Named argument on <c>[Saga]</c> that suppresses the generated service — and with it these
  /// receptors, which take that service as their constructor dependency.
  /// </summary>
  internal const string GENERATE_SERVICE_ARGUMENT = "GenerateService";

  /// <summary>
  /// Every recovery receptor the generator emits, in emission order. Mirrors
  /// <c>SagaGenerator._emitRecoveryReceptors</c> one-for-one.
  /// </summary>
  public static readonly SagaRecoveryReceptorShape[] All = [
    // Per-item terminals nudge recovery on every completion so the last item across all pods drives
    // SagaCompletedEvent — the in-memory completion tracker is per-pod sharded and never reaches
    // Total alone.
    new("SagaItemCompletedRecoveryHandler",
        SagaEventClassName: "ItemCompletedEvent",
        FrameworkMessageType: null,
        LifecycleStage: POST_ALL_PERSPECTIVES_INLINE),

    new("SagaItemFailedRecoveryHandler",
        SagaEventClassName: "ItemFailedEvent",
        FrameworkMessageType: null,
        LifecycleStage: POST_ALL_PERSPECTIVES_INLINE),

    // The safety net, received at the pre-inbox stage like the framework's router (#942). Its message
    // is the framework's own tick type, NOT a per-saga generated one, so all sagas share the tick shape.
    new("SagaCompletionWatchdogTickHandler",
        SagaEventClassName: null,
        FrameworkMessageType: WATCHDOG_TICK_EVENT,
        LifecycleStage: PRE_INBOX_INLINE),

    // The run's abandon deadline (#2693), scheduled and received by the saga's own service like the tick.
    new("SagaAbandonDeadlineHandler",
        SagaEventClassName: null,
        FrameworkMessageType: ABANDON_DEADLINE_EVENT,
        LifecycleStage: PRE_INBOX_INLINE),

    // A closed run's reclaim trigger (#2695), scheduled and received by the saga's own service like the deadline.
    new("SagaReclaimDueHandler",
        SagaEventClassName: null,
        FrameworkMessageType: RECLAIM_DUE_EVENT,
        LifecycleStage: PRE_INBOX_INLINE),

    // Another service's cancel of a run (#2694): a command, received at the pre-inbox stage like the router's.
    new("SagaCancelHandler",
        SagaEventClassName: null,
        FrameworkMessageType: CANCEL_SAGA_COMMAND,
        LifecycleStage: PRE_INBOX_INLINE,
        IsCommand: true),
  ];
}
