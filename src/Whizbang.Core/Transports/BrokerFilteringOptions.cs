// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Transports;

/// <summary>
/// Broker filtering for this service's event subscriptions (#2835), bound from
/// <c>Whizbang:Transports:&lt;transport&gt;:BrokerFiltering</c> over the values set in code.
/// </summary>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs</tests>
public sealed class BrokerFilteringOptions {
  /// <summary>
  /// How event subscriptions are filtered at the broker. Default <see cref="BrokerFilteringMode.Exclude"/>.
  /// </summary>
  public BrokerFilteringMode Mode { get; set; } = BrokerFilteringMode.Exclude;

  /// <summary>
  /// When true, startup fails when an event subscription's excluded event types cannot be applied at the broker (a
  /// filter over the broker's limit, or an absorbed namespace), instead of falling back to receiving every event on
  /// that topic. Default false: the subscription falls back, and the fallback is reported by the
  /// <c>whizbang_broker_filtering</c> health check, the <c>whizbang.transport.exclusion_not_applied</c> counter and a
  /// warning. A transport with no broker exclusion at all (RabbitMQ) never fails startup for it.
  /// </summary>
  public bool FailStartupWhenExclusionCannotApply { get; set; }
}
