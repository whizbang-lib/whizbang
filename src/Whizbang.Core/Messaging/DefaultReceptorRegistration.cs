// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The default registration: what a receptor with no <c>[FireAt]</c> holds (#3427).
/// </summary>
internal static class DefaultReceptorRegistration {
  /// <summary>The receptors that hold the default registration for <paramref name="messageType"/>.</summary>
  internal static IReadOnlyList<ReceptorInfo> For(IReceptorRegistry registry, Type messageType) {
    _ = registry;
    _ = messageType;
    return [];
  }

  /// <summary>Whether any receptor holds the default registration for <paramref name="messageType"/>.</summary>
  internal static bool Any(IReceptorRegistry registry, Type? messageType) {
    _ = registry;
    _ = messageType;
    return false;
  }
}
