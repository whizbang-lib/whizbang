// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Transports;

/// <summary>
/// Why an event subscription's excluded event types are not applied at the broker (#2835). The subscription then
/// receives every event on its topic and the receive boundary discards what nothing here consumes.
/// </summary>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs</tests>
public enum BrokerExclusionNotAppliedReason {
  /// <summary>The exclusion filter is longer than the broker accepts for one rule (Azure Service Bus: 1,024
  /// characters). One exclusion cannot be split across rules: the broker delivers a message when any rule matches.</summary>
  FilterTooLong = 0,

  /// <summary>The topic is an absorbed namespace (<see cref="Routing.RoutingOptions.AbsorbNamespaces"/>): every event on
  /// it is stored, so none of them is excluded at the broker.</summary>
  AbsorbedNamespace = 1,

  /// <summary>The transport has no broker-side exclusion (RabbitMQ). This is how the transport works, not a fault:
  /// excluded types are delivered and discarded at the receive boundary.</summary>
  TransportHasNoBrokerExclusion = 2,
}
