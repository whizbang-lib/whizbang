// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// Covers the default interface method body on <see cref="IServiceBusAdminClient"/>.
/// Admin clients that cannot enumerate subscriptions inherit an empty sequence rather
/// than throwing, so callers can iterate unconditionally.
/// </summary>
public class ServiceBusAdminClientDefaultsTests {

  /// <summary>
  /// Implements only the abstract members so <c>GetSubscriptionsAsync</c> stays inherited.
  /// Everything else throws, so a test that strays past the default fails loudly.
  /// </summary>
  private sealed class MinimalAdminClient : IServiceBusAdminClient {
    public Task<NamespaceProperties> GetNamespacePropertiesAsync(CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<bool> TopicExistsAsync(string topicName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task CreateTopicAsync(string topicName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<bool> SubscriptionExistsAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task CreateSubscriptionAsync(
        string topicName, string subscriptionName, int maxDeliveryCount, TimeSpan lockDuration,
        CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task CreateSubscriptionAsync(
        string topicName, string subscriptionName, bool requiresSession, int maxDeliveryCount,
        TimeSpan lockDuration, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task UpdateSubscriptionLockDurationAsync(
        string topicName, string subscriptionName, TimeSpan lockDuration,
        CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<SubscriptionProperties> GetSubscriptionAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task DeleteSubscriptionAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<long> GetSubscriptionActiveMessageCountAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public IAsyncEnumerable<RuleProperties> GetRulesAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task DeleteRuleAsync(
        string topicName, string subscriptionName, string ruleName,
        CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task CreateRuleAsync(
        string topicName, string subscriptionName, CreateRuleOptions options,
        CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
  }

  [Test]
  public async Task TopicUserMetadata_Default_IsNotSupportedAsync() {
    // #2712: an admin client that cannot read or write the marker says so; the fence then reads the broker as unverifiable.
    IServiceBusAdminClient client = new MinimalAdminClient();

    await Assert.That(async () => await client.GetTopicUserMetadataAsync("whizbang-environment.svc")).Throws<NotSupportedException>();
    await Assert.That(async () => await client.WriteTopicUserMetadataAsync("whizbang-environment.svc", "m")).Throws<NotSupportedException>();
  }

  [Test]
  public async Task WriteSubscriptionUserMetadataAsync_ByDefault_IsNotSupportedAsync() {
    // #3539: an admin client that cannot record a subscription's subscriber says so, and the check is skipped.
    IServiceBusAdminClient client = new MinimalAdminClient();

    await Assert.That(async () => await client.WriteSubscriptionUserMetadataAsync("orders", "sub", "m")).Throws<NotSupportedException>();
  }

  [Test]
  public async Task UpdateRuleAsync_Default_IsNotSupportedAsync() {
    IServiceBusAdminClient client = new MinimalAdminClient();
    var rule = ServiceBusModelFactory.RuleProperties("ExcludedEventTypes", new TrueRuleFilter());

    var thrown = await Assert.That(() => client.UpdateRuleAsync("orders", "sub", rule)).Throws<NotSupportedException>();

    await Assert.That(thrown!.Message).Contains(nameof(MinimalAdminClient));
  }

  [Test]
  public async Task GetSubscriptionsAsync_WhenNotOverridden_YieldsNoSubscriptionsAsync() {
    IServiceBusAdminClient client = new MinimalAdminClient();

    var count = 0;
    await foreach (var _ in client.GetSubscriptionsAsync("orders")) {
      count++;
    }

    await Assert.That(count).IsEqualTo(0);
  }

  [Test]
  public async Task GetSubscriptionsAsync_WhenNotOverridden_IsSafeToEnumerateTwiceAsync() {
    IServiceBusAdminClient client = new MinimalAdminClient();

    var first = 0;
    await foreach (var _ in client.GetSubscriptionsAsync("orders")) {
      first++;
    }

    var second = 0;
    await foreach (var _ in client.GetSubscriptionsAsync("orders")) {
      second++;
    }

    await Assert.That(first).IsEqualTo(0);
    await Assert.That(second).IsEqualTo(0);
  }

  [Test]
  public async Task GetSubscriptionsAsync_WhenNotOverridden_HonorsCancellationTokenParameterAsync() {
    IServiceBusAdminClient client = new MinimalAdminClient();
    using var cts = new CancellationTokenSource();

    var count = 0;
    await foreach (var _ in client.GetSubscriptionsAsync("orders", cts.Token)) {
      count++;
    }

    await Assert.That(count).IsEqualTo(0);
  }
}
