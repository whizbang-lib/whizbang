// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The receptors each PostInbox stage runs when the inbox handles a received message (#3427). A receptor with no
/// <c>[FireAt]</c>, the one a consumer writes to handle a message, runs with the inline stage: before the row's
/// completion is queued, so its failure leaves the row to be retried after its backoff and dead-lettered at its
/// attempt cap. Registered at <see cref="LifecycleStage.PostInboxDetached"/>, it once ran fire-and-forget after the
/// completion, and a failure was logged with nothing left to retry.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Order.</strong> <see cref="LifecycleStage.PostInboxInline"/> runs its own receptors first, in their order,
/// then the receptors that hold the default registration (<see cref="DefaultReceptorRegistration"/>) not already
/// among them, in the order the local handler stage runs them. They are one stage: one claim, and one failure retries
/// the stage whole. All of it comes before the row's completion, which is what stores a received event and wakes its
/// perspectives.
/// </para>
/// <para>
/// <strong>One receptor runs once per delivery.</strong> <see cref="LifecycleStage.PostInboxDetached"/> runs only what
/// is left: the receptors registered there and not at the local handler stage, which is a receptor attributed
/// <c>[FireAt(LifecycleStage.PostInboxDetached)]</c>. That one keeps the detached behavior: started without being
/// awaited, never deciding the row's completion, and not retried.
/// </para>
/// </remarks>
/// <docs>messaging/inbox-pattern</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerDefaultReceptorRetryTests.cs</tests>
internal static class InboxHandlingReceptors {
  /// <summary>The receptors <paramref name="stage"/> runs for a received message of <paramref name="messageType"/>.</summary>
  /// <param name="registry">The service's receptor registry.</param>
  /// <param name="messageType">The message's runtime type.</param>
  /// <param name="stage">The stage being invoked.</param>
  /// <returns>
  /// At PostInboxInline its receptors, then the default ones; at PostInboxDetached its receptors without the default
  /// ones; at any other stage the stage's own.
  /// </returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:TheInlineStage_RunsItsOwnReceptorsFirst_ThenTheDefaultOnes_EachOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:TheDetachedStage_RunsOnlyTheReceptorsAttributedToIt_NeverADefaultOneAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:AReceptorAtOneDefaultStageOnly_IsNotADefaultReceptorAsync</tests>
  internal static IReadOnlyList<ReceptorInfo> At(IReceptorRegistry registry, Type messageType, LifecycleStage stage) {
    var own = registry.GetReceptorsFor(messageType, stage);
    if (stage != LifecycleStage.PostInboxInline && stage != LifecycleStage.PostInboxDetached) {
      return own;
    }
    var defaults = DefaultReceptorRegistration.For(registry, messageType);
    if (defaults.Count == 0) {
      return own;
    }
    return stage == LifecycleStage.PostInboxInline
      ? [.. own, .. defaults.Where(receptor => !DefaultReceptorRegistration.Contains(own, receptor))]
      : [.. own.Where(receptor => !DefaultReceptorRegistration.Contains(defaults, receptor))];
  }

  /// <summary>
  /// Whether the detached PostInbox stage has a receptor of its own to run for <paramref name="messageType"/>: one
  /// attributed to it, as opposed to the default receptors, which run with the inline stage.
  /// </summary>
  /// <param name="registry">The service's receptor registry.</param>
  /// <param name="messageType">The message's runtime type.</param>
  /// <returns>Whether the detached stage runs anything.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerDefaultReceptorRetryTests.cs:ImmediateDetached_WaitsForTheDefaultHandler_WhenADetachedReceptorRunsBesideItAsync</tests>
  internal static bool HasDetached(IReceptorRegistry registry, Type messageType) =>
    At(registry, messageType, LifecycleStage.PostInboxDetached).Count > 0;
}
