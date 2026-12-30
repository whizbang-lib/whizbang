// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The receptors each PostInbox stage runs when the inbox handles a received message (#3427).
/// </summary>
internal static class InboxHandlingReceptors {
  /// <summary>The receptors <paramref name="stage"/> runs for a received message of <paramref name="messageType"/>.</summary>
  internal static IReadOnlyList<ReceptorInfo> At(IReceptorRegistry registry, Type messageType, LifecycleStage stage) =>
    registry.GetReceptorsFor(messageType, stage);
}
