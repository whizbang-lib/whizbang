// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The receptors a schedule occurrence's one delivery runs (#3398). An occurrence the temporal engine fired has no
/// destination and was never dispatched, so the outbox drain's hand-off at
/// <see cref="LifecycleStage.PreOutboxInline"/> is the only time this service receives it. A receptor with no
/// <c>[FireAt]</c>, the one a consumer writes for a scheduled message, is registered at the two default stages
/// (<see cref="LifecycleStage.LocalImmediateInline"/> and <see cref="LifecycleStage.PostInboxDetached"/>) and at no
/// outbox stage, so that hand-off also runs the receptors that hold the default registration.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The default registration is a receptor registered at both default stages.</strong> A registry answers per
/// stage and keeps no record of whether a stage came from an attribute, so that is how the registration is recognized:
/// a receptor with no <c>[FireAt]</c> is at both; one attributed with a single stage, a default stage included, is at
/// that stage only and is not handed an occurrence. A receptor attributed with exactly the two default stages has the
/// same registration as one with no attribute, and is treated the same.
/// </para>
/// <para>
/// <strong>One receptor runs once.</strong> A receptor registered at several of the stages involved is recognized the
/// way the registry identifies it: a generated receptor carries one <see cref="ReceptorInfo.ReceptorId"/> at every
/// stage and no <see cref="ReceptorInfo.RuntimeInstance"/>; a runtime registration's id names its stage, so the
/// instance is what its stages share. The receptors at <see cref="LifecycleStage.PreOutboxInline"/> run first, in
/// their order, then the default registrations not already among them.
/// </para>
/// </remarks>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceDefaultReceptors.cs</tests>
internal static class OccurrenceReceptors {
  /// <summary>The receptors an occurrence of <paramref name="messageType"/> is delivered to, each once.</summary>
  /// <param name="registry">The service's receptor registry.</param>
  /// <param name="messageType">The occurrence's message type.</param>
  /// <returns>The receptors at PreOutboxInline, then the default registrations not already among them.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:AnOccurrenceDelivery_RunsThePreOutboxInlineReceptorsFirst_ThenTheDefaultOnes_EachOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:TwoRuntimeInstancesOfOneClass_AreTwoReceptors_AndAGeneratedIdIsNotARuntimeInstanceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:AReceptorAtOneDefaultStageOnly_OrAtAnotherStage_IsNotRunAsync</tests>
  internal static IReadOnlyList<ReceptorInfo> For(IReceptorRegistry registry, Type messageType) {
    var atPreOutbox = registry.GetReceptorsFor(messageType, LifecycleStage.PreOutboxInline);
    var atPostInbox = registry.GetReceptorsFor(messageType, LifecycleStage.PostInboxDetached);
    ReceptorInfo[] defaults = [.. registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateInline)
      .Where(receptor => _contains(atPostInbox, receptor) && !_contains(atPreOutbox, receptor))];
    return defaults.Length == 0 ? atPreOutbox : [.. atPreOutbox, .. defaults];
  }

  /// <summary>
  /// Whether any receptor holds the default registration for <paramref name="messageType"/>: what the outbox drain
  /// asks before it hands an occurrence over, since its compiled stage lookup lists no outbox stage for such a receptor.
  /// </summary>
  /// <param name="registry">The service's receptor registry.</param>
  /// <param name="messageType">The occurrence's message type; null when its wire name resolved to no type.</param>
  /// <returns>Whether a receptor is registered at both default stages.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:TheDefaultRegistration_IsAnsweredForTheGate_OnlyWhenAReceptorIsAtBothDefaultStagesAsync</tests>
  internal static bool HasDefaultRegistration(IReceptorRegistry registry, Type? messageType) {
    if (messageType is null) {
      return false;
    }
    var atPostInbox = registry.GetReceptorsFor(messageType, LifecycleStage.PostInboxDetached);
    return registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateInline).Any(receptor => _contains(atPostInbox, receptor));
  }

  private static bool _contains(IReadOnlyList<ReceptorInfo> receptors, ReceptorInfo receptor) =>
    receptors.Any(candidate => _isSameReceptor(candidate, receptor));

  /// <summary>One runtime instance, or one generated id: never a generated receptor and a runtime one.</summary>
  private static bool _isSameReceptor(ReceptorInfo one, ReceptorInfo other) =>
    one.RuntimeInstance is null
      ? other.RuntimeInstance is null && string.Equals(one.ReceptorId, other.ReceptorId, StringComparison.Ordinal)
      : ReferenceEquals(one.RuntimeInstance, other.RuntimeInstance);
}
