// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Contracts;
using Whizbang.Core.Transports;

namespace Whizbang.Transports.RabbitMQ;

/// <summary>
/// RabbitMQ has no broker-side exclusion (#2835): a topic binding can name what to deliver but not what to leave out,
/// so an event queue is bound to everything on its exchange and excluded event types are discarded at the receive
/// boundary. Reported, so nobody reads an exclusion on RabbitMQ as a broker saving.
/// </summary>
/// <param name="options">The transport's options, for the queue name.</param>
/// <docs>messaging/transports/rabbitmq#excluded-event-types</docs>
/// <tests>tests/Whizbang.Transports.RabbitMQ.Tests/RabbitMQBrokerExclusionSupportTests.cs</tests>
internal sealed class RabbitMQBrokerExclusionSupport(RabbitMQOptions options) : IBrokerExclusionSupport {
  private readonly RabbitMQOptions _options = options;

  /// <inheritdoc />
  public string TransportName => RabbitMQOptionsConfigurationBinder.TRANSPORT_SECTION_NAME;

  /// <inheritdoc />
  public string SubscriptionNameFor(string subscriberName, string topic) =>
    TransportNames.RabbitMqQueue(_options.DefaultQueueName, subscriberName, topic);

  /// <inheritdoc />
  public BrokerExclusionNotAppliedReason? WhyExclusionCannotApply(IReadOnlyList<string> excludedSubjects) =>
    excludedSubjects.Count > 0 ? BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion : null;
}
