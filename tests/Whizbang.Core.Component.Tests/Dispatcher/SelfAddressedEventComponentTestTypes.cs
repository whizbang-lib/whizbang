// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

// Types for SelfAddressedEventComponentTests (#3078).

namespace Whizbang.Core.Component.Tests.SelfAddressed;

/// <summary>An event only its publisher acts on, like a saga's reclaim trigger.</summary>
public record SaTriggerEvent([property: StreamId] Guid Id) : ISelfAddressedEvent;

/// <summary>An ordinary event, broadcast to every subscriber.</summary>
public record SaBroadcastEvent([property: StreamId] Guid Id) : IEvent;
