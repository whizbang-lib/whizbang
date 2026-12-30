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
/// <strong>The default registration is a receptor registered at both default stages.</strong> What holds it, and how
/// one receptor is recognized across stages, is one rule shared with the inbox's handling of a received message:
/// <see cref="DefaultReceptorRegistration"/>. A receptor attributed with a single stage, a default stage included, is
/// at that stage only and is not handed an occurrence.
/// </para>
/// <para>
/// <strong>One receptor runs once.</strong> The receptors at <see cref="LifecycleStage.PreOutboxInline"/> run first,
/// in their order, then the default registrations not already among them
/// (<see cref="DefaultReceptorRegistration.Contains"/>).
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
    ReceptorInfo[] defaults = [.. DefaultReceptorRegistration.For(registry, messageType)
      .Where(receptor => !DefaultReceptorRegistration.Contains(atPreOutbox, receptor))];
    return defaults.Length == 0 ? atPreOutbox : [.. atPreOutbox, .. defaults];
  }
}
