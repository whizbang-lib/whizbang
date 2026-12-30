// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core;

// #3412: the dispatcher says how it addresses an event only its publisher acts on, so a schedule's occurrence can be
// sent to the same place.
public abstract partial class Dispatcher : ISelfAddressResolver {
  /// <inheritdoc />
  /// <remarks>
  /// The destination is the one a published event of the type is stored with, and the target is the name
  /// <see cref="_addressToPublisher"/> writes on a self-addressed event's envelope; with no name there is no address,
  /// as that event stays a broadcast.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/SelfAddressResolverComponentTests.cs:TheDispatcher_AddressesAnEventToItself_AsItAddressesASelfAddressedEventItPublishesAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/SelfAddressResolverComponentTests.cs:ADispatcher_OfAServiceThatDoesNotKnowItsName_HasNoAddressAsync</tests>
  SelfAddress? ISelfAddressResolver.ResolveSelfAddress(Type eventType) {
    ArgumentNullException.ThrowIfNull(eventType);
    return _ownServiceName is { } serviceName ? new SelfAddress(_resolveEventTopic(eventType), serviceName) : null;
  }
}
