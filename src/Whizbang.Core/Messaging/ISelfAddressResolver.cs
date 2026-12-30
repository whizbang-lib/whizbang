// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Where a message is sent so that only this service acts on it (#3412): the destination events of its type are
/// published to, and this service's name as the target every other subscriber skips by.
/// </summary>
/// <param name="Destination">The destination an event of the type is published to.</param>
/// <param name="Target">This service's name, which the envelope is addressed to.</param>
/// <docs>fundamentals/messaging/directed-messages#self-addressed-events</docs>
public readonly record struct SelfAddress(string Destination, string Target);

/// <summary>
/// Answers how an event this service publishes to itself is addressed (#3412), the way the dispatcher addresses an
/// <see cref="ISelfAddressedEvent"/> it publishes (#3078). It is what lets something that does not publish through the
/// dispatcher, a schedule whose occurrences the temporal engine writes, send its message to the same place. The
/// dispatcher implements it.
/// </summary>
/// <docs>fundamentals/messaging/directed-messages#self-addressed-events</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/SelfAddressResolverComponentTests.cs</tests>
public interface ISelfAddressResolver {
  /// <summary>
  /// The address of an event of <paramref name="eventType"/> published to this service, or <see langword="null"/> when
  /// the service cannot name itself: an event it publishes then stays a broadcast, and there is no address to give.
  /// </summary>
  /// <param name="eventType">The event's type.</param>
  /// <returns>The destination and the target, or <see langword="null"/>.</returns>
  SelfAddress? ResolveSelfAddress(Type eventType);
}
