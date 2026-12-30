// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Default implementation of <see cref="ILifecycleContext"/> that provides contextual information
/// about lifecycle stage invocations.
/// </summary>
/// <remarks>
/// This record is typically instantiated by infrastructure code (e.g., PerspectiveWorker, Dispatcher)
/// when invoking lifecycle receptors. User code rarely needs to create instances directly.
/// Uses record type for convenient 'with' syntax when updating context properties.
/// </remarks>
/// <docs>fundamentals/receptors/lifecycle-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LifecycleContextTests.cs:LifecycleExecutionContext_Constructor_StoresAllPropertiesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LifecycleContextTests.cs:LifecycleExecutionContext_OptionalProperties_CanBeNullAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/LifecycleContextAccessorTests.cs:Current_DifferentAsyncContexts_AreIsolatedAsync</tests>
public sealed record LifecycleExecutionContext : ILifecycleContext {
  /// <inheritdoc/>
  public required LifecycleStage CurrentStage { get; init; }

  /// <inheritdoc/>
  public Guid? EventId { get; init; }

  /// <inheritdoc/>
  public Guid? StreamId { get; init; }

  /// <inheritdoc/>
  public Type? PerspectiveType { get; init; }

  /// <inheritdoc/>
  public Guid? LastProcessedEventId { get; init; }

  /// <inheritdoc/>
  public MessageSource? MessageSource { get; init; }

  /// <inheritdoc/>
  public int? AttemptNumber { get; init; }

  /// <inheritdoc/>
  public ProcessingMode? ProcessingMode { get; init; }

  /// <inheritdoc/>
  public bool IsReplay =>
    ProcessingMode is Messaging.ProcessingMode.Replay or Messaging.ProcessingMode.Rebuild;

  /// <inheritdoc/>
  public bool IsNewEvent { get; init; } = true;

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerRepairTests.cs</tests>
  public bool IsRepair { get; init; }

  /// <summary>
  /// Set by the outbox drain when the invocation is a schedule occurrence's one delivery in this service (#3398): at
  /// <see cref="LifecycleStage.PreOutboxInline"/> the invoker then also runs the receptors that hold the default
  /// registration (<see cref="OccurrenceReceptors"/>). False for every other invocation, which runs its stage's own
  /// receptors as always.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs</tests>
  internal bool IsOccurrenceDelivery { get; init; }

  /// <summary>
  /// Set by the inbox dispatch on the PostInbox stages of a received message it is handling (#3427): the invoker then
  /// runs the receptors that hold the default registration (no <c>[FireAt]</c>) with
  /// <see cref="LifecycleStage.PostInboxInline"/>, before the row's completion, and leaves them out of
  /// <see cref="LifecycleStage.PostInboxDetached"/> (<see cref="InboxHandlingReceptors"/>). False for every other
  /// invocation, which runs its stage's own receptors as always.
  /// </summary>
  /// <docs>messaging/inbox-pattern</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs</tests>
  internal bool IsInboxHandling { get; init; }

  /// <summary>
  /// Set by a dispatch that holds a lease on the stages it awaits (the inbox's inline stages, #3427): the invoker tells
  /// it the largest maximum of the stage's receptors declared long-running, before the first of them runs. Null for
  /// every other invocation, which has no lease to keep.
  /// </summary>
  /// <docs>fundamentals/receptors/long-running-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerLongRunningTests.cs</tests>
  internal InlineRunAllowance? RunAllowance { get; init; }

  /// <summary>
  /// The fields the message changed, when the stage knows them better than the message does: a collective event's
  /// applied specs (#1045). Tag hooks receive it as <see cref="Tags.TagContext{TAttribute}.Changes"/>.
  /// </summary>
  public Tags.MessageChanges? Changes { get; init; }
}
