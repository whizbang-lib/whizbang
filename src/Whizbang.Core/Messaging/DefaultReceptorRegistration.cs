// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The default registration: what a receptor with no <c>[FireAt]</c> holds. The generator registers such a receptor at
/// the two default stages, <see cref="LifecycleStage.LocalImmediateInline"/> (a message dispatched in this service) and
/// <see cref="LifecycleStage.PostInboxDetached"/> (a message received from another), and at no other.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A registry answers per stage and keeps no record of whether a stage came from an attribute</strong>, so this
/// is how the registration is recognized: a receptor registered at both default stages. One attributed with a single
/// stage, a default stage included, is at that stage only and does not hold it; one attributed with exactly the two
/// default stages has the same registration as one with no attribute, and is treated the same.
/// </para>
/// <para>
/// <strong>One receptor is recognized the way the registry identifies it.</strong> A generated receptor carries one
/// <see cref="ReceptorInfo.ReceptorId"/> at every stage and no <see cref="ReceptorInfo.RuntimeInstance"/>; a runtime
/// registration's id names its stage, so the instance is what its stages share. A generated receptor and a runtime one
/// are never the same receptor.
/// </para>
/// </remarks>
/// <docs>messaging/inbox-pattern</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs</tests>
internal static class DefaultReceptorRegistration {
  /// <summary>
  /// The receptors that hold the default registration for <paramref name="messageType"/>, in the order the local
  /// handler stage runs them.
  /// </summary>
  /// <param name="registry">The service's receptor registry.</param>
  /// <param name="messageType">The message's runtime type.</param>
  /// <returns>The receptors registered at both default stages.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:TheDefaultRegistration_IsAReceptorAtBothDefaultStages_InItsLocalOrderAsync</tests>
  internal static IReadOnlyList<ReceptorInfo> For(IReceptorRegistry registry, Type messageType) {
    var atPostInbox = registry.GetReceptorsFor(messageType, LifecycleStage.PostInboxDetached);
    if (atPostInbox.Count == 0) {
      return [];
    }
    return [.. registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateInline).Where(receptor => Contains(atPostInbox, receptor))];
  }

  /// <summary>Whether any receptor holds the default registration for <paramref name="messageType"/>.</summary>
  /// <param name="registry">The service's receptor registry.</param>
  /// <param name="messageType">The message's runtime type; null when its wire name resolved to no type.</param>
  /// <returns>Whether a receptor is registered at both default stages.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:TheDefaultRegistration_IsAReceptorAtBothDefaultStages_InItsLocalOrderAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerOccurrenceDeliveryTests.cs:TheDefaultRegistration_IsAnsweredForTheGate_OnlyWhenAReceptorIsAtBothDefaultStagesAsync</tests>
  internal static bool Any(IReceptorRegistry registry, Type? messageType) {
    if (messageType is null) {
      return false;
    }
    // Asked once per received message: answered without building the list
    var atPostInbox = registry.GetReceptorsFor(messageType, LifecycleStage.PostInboxDetached);
    return atPostInbox.Count > 0
      && registry.GetReceptorsFor(messageType, LifecycleStage.LocalImmediateInline).Any(receptor => Contains(atPostInbox, receptor));
  }

  /// <summary>Whether <paramref name="receptor"/> is among <paramref name="receptors"/>.</summary>
  /// <param name="receptors">The receptors of one stage.</param>
  /// <param name="receptor">The receptor looked for.</param>
  /// <returns>Whether one of them is the same receptor.</returns>
  internal static bool Contains(IReadOnlyList<ReceptorInfo> receptors, ReceptorInfo receptor) =>
    receptors.Any(candidate => IsSameReceptor(candidate, receptor));

  /// <summary>One runtime instance, or one generated id: never a generated receptor and a runtime one.</summary>
  /// <param name="one">A receptor as one stage lists it.</param>
  /// <param name="other">A receptor as another stage lists it.</param>
  /// <returns>Whether the two entries are one receptor.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerInboxHandlingTests.cs:ARuntimeReceptor_IsRecognizedByItsInstance_AndAGeneratedIdIsNeverARuntimeInstanceAsync</tests>
  internal static bool IsSameReceptor(ReceptorInfo one, ReceptorInfo other) =>
    one.RuntimeInstance is null
      ? other.RuntimeInstance is null && string.Equals(one.ReceptorId, other.ReceptorId, StringComparison.Ordinal)
      : ReferenceEquals(one.RuntimeInstance, other.RuntimeInstance);
}
