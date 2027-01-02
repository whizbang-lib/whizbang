// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// The Azure Service Bus subscription name of a subscriber on a topic. The rule itself is in the shared contracts
/// (<see cref="Whizbang.Contracts.TransportNames.AzureServiceBusSubscription"/>, #3539), so a tool that reads a running
/// system computes the same name without this assembly or the broker SDK.
/// </summary>
/// <remarks>
/// Azure Service Bus subscription names:
/// - Maximum 50 characters
/// - Cannot contain: #, *, /, \, ,
/// - Should be lowercase for consistency
/// </remarks>
/// <docs>messaging/transports/azure-service-bus#subscription-naming</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusSubscriptionNameHelperTests.cs</tests>
public static class ServiceBusSubscriptionNameHelper {
  /// <summary>
  /// Generates a valid Azure Service Bus subscription name from subscriber and topic names.
  /// </summary>
  /// <param name="subscriberName">The service/subscriber name (e.g., "order-service").</param>
  /// <param name="topicName">The topic name being subscribed to (e.g., "app.contracts.orders").</param>
  /// <returns>A valid Azure Service Bus subscription name in format: {subscriberName}-{topicName}</returns>
  /// <exception cref="ArgumentException">Thrown when subscriberName or topicName is null or whitespace.</exception>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusSubscriptionNameHelperTests.cs:GenerateSubscriptionNameWithValidNamesReturnsExpectedFormatAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusSubscriptionNameHelperTests.cs:GenerateSubscriptionNameWithWildcardSanitizesCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusSubscriptionNameHelperTests.cs:GenerateSubscriptionNameExceedsMaxLengthTruncatesTo50CharsAsync</tests>
  public static string GenerateSubscriptionName(string subscriberName, string topicName) =>
    Whizbang.Contracts.TransportNames.AzureServiceBusSubscription(subscriberName, topicName);
}
