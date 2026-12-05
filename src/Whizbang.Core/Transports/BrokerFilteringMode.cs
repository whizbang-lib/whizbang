// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Transports;

/// <summary>
/// How a transport filters event subscriptions at the broker (#2835): which events the broker delivers to this
/// service, before the receive boundary decides what to keep.
/// </summary>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs</tests>
public enum BrokerFilteringMode {
  /// <summary>
  /// No broker filtering: every event subscription delivers every event on its topic, and the receive boundary
  /// discards what nothing here consumes. On Azure Service Bus the subscription keeps only its match-all rule.
  /// </summary>
  ReceiveEverything = 0,

  /// <summary>
  /// The broker excludes the event types this service opts out of (<see cref="Routing.RoutingOptions.ExcludedEventTypes"/>)
  /// where the transport can: every other event on the topic is still delivered. The default. An exclusion that cannot
  /// be applied falls back to <see cref="ReceiveEverything"/> for that subscription, visibly.
  /// </summary>
  Exclude = 1,
}
