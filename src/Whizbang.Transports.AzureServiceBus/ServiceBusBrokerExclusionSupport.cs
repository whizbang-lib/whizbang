// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Transports;

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// What Azure Service Bus can exclude at the broker (#2835): one SQL filter rule of at most
/// <see cref="ServiceBusEntityProvisioning.MAX_SQL_FILTER_LENGTH"/> characters. A longer exclusion cannot be split across
/// rules (the broker delivers a message when any rule matches), so it is not applied.
/// </summary>
/// <docs>messaging/transports/azure-service-bus#excluded-event-types</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusBrokerExclusionSupportTests.cs</tests>
internal sealed class ServiceBusBrokerExclusionSupport : IBrokerExclusionSupport {
  /// <summary>The transport's configuration section key.</summary>
  internal const string TRANSPORT_NAME = "AzureServiceBus";

  /// <inheritdoc />
  public string TransportName => TRANSPORT_NAME;

  /// <inheritdoc />
  public string SubscriptionNameFor(string subscriberName, string topic) =>
    ServiceBusSubscriptionNameHelper.GenerateSubscriptionName(subscriberName, topic);

  /// <inheritdoc />
  public BrokerExclusionNotAppliedReason? WhyExclusionCannotApply(IReadOnlyList<string> excludedSubjects) =>
    excludedSubjects.Count > 0
    && ServiceBusEntityProvisioning.BuildExcludedEventTypesExpression(excludedSubjects).Length
      > ServiceBusEntityProvisioning.MAX_SQL_FILTER_LENGTH
      ? BrokerExclusionNotAppliedReason.FilterTooLong
      : null;
}
