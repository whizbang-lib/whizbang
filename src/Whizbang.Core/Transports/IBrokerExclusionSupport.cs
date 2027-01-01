// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Transports;

/// <summary>
/// What a transport can exclude at the broker (#2835). A transport registers one, so the transport consumer decides at
/// startup, before anything subscribes, whether an event subscription's excluded event types can be applied, and
/// reports the subscriptions where they cannot.
/// </summary>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs</tests>
public interface IBrokerExclusionSupport {
  /// <summary>The transport's configuration section key, e.g. <c>AzureServiceBus</c>.</summary>
  string TransportName { get; }

  /// <summary>The broker subscription (or queue) a subscriber has on a topic, as the transport names it.</summary>
  /// <param name="subscriberName">The subscriber (service) name.</param>
  /// <param name="topic">The topic.</param>
  /// <returns>The subscription name.</returns>
  string SubscriptionNameFor(string subscriberName, string topic);

  /// <summary>
  /// Why the transport cannot exclude these subjects at the broker, or <see langword="null"/> when it can.
  /// </summary>
  /// <param name="excludedSubjects">The subjects one event subscription excludes, at least one.</param>
  /// <returns>The reason, or <see langword="null"/>.</returns>
  BrokerExclusionNotAppliedReason? WhyExclusionCannotApply(IReadOnlyList<string> excludedSubjects);
}
