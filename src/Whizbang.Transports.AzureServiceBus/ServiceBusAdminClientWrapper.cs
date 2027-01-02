// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Azure.Messaging.ServiceBus.Administration;

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// Wrapper for ServiceBusAdministrationClient that implements IServiceBusAdminClient.
/// Provides a testable abstraction over the Azure SDK's sealed classes.
/// </summary>
/// <docs>messaging/transports/azure-service-bus#admin-client</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusInfrastructureProvisionerTests.cs</tests>
public sealed class ServiceBusAdminClientWrapper : IServiceBusAdminClient {
  private readonly ServiceBusAdministrationClient _adminClient;

  /// <summary>
  /// Initializes a new instance wrapping a ServiceBusAdministrationClient.
  /// </summary>
  /// <param name="adminClient">The underlying admin client</param>
  public ServiceBusAdminClientWrapper(ServiceBusAdministrationClient adminClient) {
    ArgumentNullException.ThrowIfNull(adminClient);
    _adminClient = adminClient;
  }

  #region Namespace Management

  /// <inheritdoc />
  public async Task<NamespaceProperties> GetNamespacePropertiesAsync(CancellationToken cancellationToken = default) {
    var response = await _adminClient.GetNamespacePropertiesAsync(cancellationToken);
    return response.Value;
  }

  #endregion

  #region Topic Management

  /// <inheritdoc />
  public async Task<bool> TopicExistsAsync(string topicName, CancellationToken cancellationToken = default) {
    var response = await _adminClient.TopicExistsAsync(topicName, cancellationToken);
    return response.Value;
  }

  /// <inheritdoc />
  public async Task CreateTopicAsync(string topicName, CancellationToken cancellationToken = default) {
    var options = new CreateTopicOptions(topicName) {
      SupportOrdering = true
    };
    await _adminClient.CreateTopicAsync(options, cancellationToken);
  }

  /// <inheritdoc />
  public async Task<string?> GetTopicUserMetadataAsync(string topicName, CancellationToken cancellationToken = default) {
    if (!(await _adminClient.TopicExistsAsync(topicName, cancellationToken)).Value) {
      return null;
    }
    return (await _adminClient.GetTopicAsync(topicName, cancellationToken)).Value.UserMetadata;
  }

  /// <inheritdoc />
  public async Task WriteTopicUserMetadataAsync(string topicName, string userMetadata, CancellationToken cancellationToken = default) {
    if (!(await _adminClient.TopicExistsAsync(topicName, cancellationToken)).Value) {
      await _adminClient.CreateTopicAsync(new CreateTopicOptions(topicName) { UserMetadata = userMetadata }, cancellationToken);
      return;
    }
    var topic = (await _adminClient.GetTopicAsync(topicName, cancellationToken)).Value;
    topic.UserMetadata = userMetadata;
    await _adminClient.UpdateTopicAsync(topic, cancellationToken);
  }

  #endregion

  #region Subscription Management

  /// <inheritdoc />
  public async Task<bool> SubscriptionExistsAsync(
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken = default) {
    var response = await _adminClient.SubscriptionExistsAsync(topicName, subscriptionName, cancellationToken);
    return response.Value;
  }

  /// <inheritdoc />
  public async Task CreateSubscriptionAsync(
    string topicName,
    string subscriptionName,
    int maxDeliveryCount,
    TimeSpan lockDuration,
    CancellationToken cancellationToken = default) {
    var options = new CreateSubscriptionOptions(topicName, subscriptionName) {
      MaxDeliveryCount = maxDeliveryCount,
      LockDuration = lockDuration
    };
    await _adminClient.CreateSubscriptionAsync(options, cancellationToken);
  }

  /// <inheritdoc />
  public async Task CreateSubscriptionAsync(
    string topicName,
    string subscriptionName,
    bool requiresSession,
    int maxDeliveryCount,
    TimeSpan lockDuration,
    CancellationToken cancellationToken = default) {
    var options = new CreateSubscriptionOptions(topicName, subscriptionName) {
      RequiresSession = requiresSession,
      MaxDeliveryCount = maxDeliveryCount,
      LockDuration = lockDuration
    };
    await _adminClient.CreateSubscriptionAsync(options, cancellationToken);
  }

  /// <inheritdoc />
  public async Task UpdateSubscriptionLockDurationAsync(
    string topicName,
    string subscriptionName,
    TimeSpan lockDuration,
    CancellationToken cancellationToken = default) {
    var response = await _adminClient.GetSubscriptionAsync(topicName, subscriptionName, cancellationToken);
    var properties = response.Value;
    properties.LockDuration = lockDuration;
    await _adminClient.UpdateSubscriptionAsync(properties, cancellationToken);
  }

  /// <inheritdoc />
  public async Task WriteSubscriptionUserMetadataAsync(
    string topicName,
    string subscriptionName,
    string userMetadata,
    CancellationToken cancellationToken = default) {
    var properties = (await _adminClient.GetSubscriptionAsync(topicName, subscriptionName, cancellationToken)).Value;
    properties.UserMetadata = userMetadata;
    await _adminClient.UpdateSubscriptionAsync(properties, cancellationToken);
  }

  /// <inheritdoc />
  public async Task<SubscriptionProperties> GetSubscriptionAsync(
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken = default) {
    var response = await _adminClient.GetSubscriptionAsync(topicName, subscriptionName, cancellationToken);
    return response.Value;
  }

  /// <inheritdoc />
  public async Task DeleteSubscriptionAsync(
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken = default) {
    await _adminClient.DeleteSubscriptionAsync(topicName, subscriptionName, cancellationToken);
  }

  /// <inheritdoc />
  public async Task<long> GetSubscriptionActiveMessageCountAsync(
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken = default) {
    var response = await _adminClient.GetSubscriptionRuntimePropertiesAsync(topicName, subscriptionName, cancellationToken);
    return response.Value.ActiveMessageCount;
  }

  /// <inheritdoc />
  public async IAsyncEnumerable<SubscriptionProperties> GetSubscriptionsAsync(
    string topicName,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {
    await foreach (var subscription in _adminClient.GetSubscriptionsAsync(topicName, cancellationToken)) {
      yield return subscription;
    }
  }

  #endregion

  #region Rule Management

  /// <inheritdoc />
  public async IAsyncEnumerable<RuleProperties> GetRulesAsync(
    string topicName,
    string subscriptionName,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {
    await foreach (var rule in _adminClient.GetRulesAsync(topicName, subscriptionName, cancellationToken)) {
      yield return rule;
    }
  }

  /// <inheritdoc />
  public async Task DeleteRuleAsync(
    string topicName,
    string subscriptionName,
    string ruleName,
    CancellationToken cancellationToken = default) {
    await _adminClient.DeleteRuleAsync(topicName, subscriptionName, ruleName, cancellationToken);
  }

  /// <inheritdoc />
  public async Task CreateRuleAsync(
    string topicName,
    string subscriptionName,
    CreateRuleOptions options,
    CancellationToken cancellationToken = default) {
    await _adminClient.CreateRuleAsync(topicName, subscriptionName, options, cancellationToken);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusAdminClientWrapperTests.cs:UpdateRuleAsync_PassesTheRuleThroughAsync</tests>
  public async Task UpdateRuleAsync(
    string topicName,
    string subscriptionName,
    RuleProperties rule,
    CancellationToken cancellationToken = default) {
    await _adminClient.UpdateRuleAsync(topicName, subscriptionName, rule, cancellationToken);
  }

  #endregion
}
