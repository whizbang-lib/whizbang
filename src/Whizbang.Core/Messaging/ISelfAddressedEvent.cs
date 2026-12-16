// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// An event only the service that publishes it acts on, such as a saga's watchdog tick, abandon deadline or reclaim
/// trigger (#3078). The dispatcher writes it to the outbox addressed to the publishing service
/// (<see cref="Observability.IMessageEnvelope.Target"/>), so another service that receives it from a shared topic stores
/// it settled as a message directed at someone else: no body kept, no event-store append, no dispatch. A service that
/// cannot name itself sends it as a broadcast, since a target it cannot name would make every receiver discard it.
/// </summary>
/// <docs>fundamentals/messaging/directed-messages#self-addressed-events</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/SelfAddressedEventComponentTests.cs:ASelfAddressedEvent_IsWrittenAddressedToThePublishingServiceAsync</tests>
public interface ISelfAddressedEvent : IEvent;
