// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Transports;

#pragma warning disable CA1707 // Test method naming uses underscores by convention

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// What Azure Service Bus can exclude at the broker (#2835): one SQL filter of at most 1,024 characters. An exclusion
/// list past that, like 60 event types with 75-character subjects, cannot be applied, and the transport consumer must
/// learn so at startup instead of the subscription silently keeping its match-all rule.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/ServiceBusBrokerExclusionSupport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/ServiceCollectionExtensions.cs</code-under-test>
public class ServiceBusBrokerExclusionSupportTests {
  private static readonly ServiceBusBrokerExclusionSupport _support = new();

  [Test]
  public async Task TransportName_IsTheConfigurationSectionKeyAsync() {
    await Assert.That(_support.TransportName).IsEqualTo("AzureServiceBus");
  }

  [Test]
  public async Task SubscriptionNameFor_IsTheNameTheTransportSubscribesUnderAsync() {
    await Assert.That(_support.SubscriptionNameFor("OrderService", "myapp.orders.events"))
      .IsEqualTo(ServiceBusSubscriptionNameHelper.GenerateSubscriptionName("OrderService", "myapp.orders.events"));
  }

  [Test]
  public async Task WhyExclusionCannotApply_SixtyLongSubjects_IsFilterTooLongAsync() {
    // The reported case: 60 excluded types whose subjects are full lowercased type names of about 75 characters.
    var subjects = Enumerable.Range(0, 60)
      .Select(i => $"acme.contracts.order.orderlinecontracts+orderlinerowchangedeventnumber{i:D3}")
      .ToArray();
    await Assert.That(subjects[0].Length).IsGreaterThanOrEqualTo(70);

    await Assert.That(_support.WhyExclusionCannotApply(subjects)).IsEqualTo(BrokerExclusionNotAppliedReason.FilterTooLong);
  }

  [Test]
  public async Task WhyExclusionCannotApply_ShortList_IsNullAsync() {
    await Assert.That(_support.WhyExclusionCannotApply(["myapp.orders.events.orderpinged"])).IsNull();
  }

  [Test]
  public async Task WhyExclusionCannotApply_Nothing_IsNullAsync() {
    await Assert.That(_support.WhyExclusionCannotApply([])).IsNull();
  }

  [Test]
  public async Task WhyExclusionCannotApply_ExactlyAtTheLimit_IsNull_AndOneMore_IsFilterTooLongAsync() {
    var atLimit = _subjectFilling(ServiceBusEntityProvisioning.MAX_SQL_FILTER_LENGTH);
    var overLimit = atLimit + "x";
    await Assert.That(ServiceBusEntityProvisioning.BuildExcludedEventTypesExpression([atLimit]).Length)
      .IsEqualTo(ServiceBusEntityProvisioning.MAX_SQL_FILTER_LENGTH);

    await Assert.That(_support.WhyExclusionCannotApply([atLimit])).IsNull();
    await Assert.That(_support.WhyExclusionCannotApply([overLimit])).IsEqualTo(BrokerExclusionNotAppliedReason.FilterTooLong);
  }

  [Test]
  public async Task WhyExclusionCannotApply_QuoteDoubled_CountsTowardTheLimitAsync() {
    // A quote is doubled in the filter, so a subject one character short of the limit with a quote is one over.
    var oneShort = _subjectFilling(ServiceBusEntityProvisioning.MAX_SQL_FILTER_LENGTH - 1);
    var withQuote = "'" + oneShort[1..] + "x";

    await Assert.That(_support.WhyExclusionCannotApply([withQuote])).IsEqualTo(BrokerExclusionNotAppliedReason.FilterTooLong);
  }

  [Test]
  public async Task AddAzureServiceBusTransport_RegistersItsExclusionSupportAsync() {
    var services = new ServiceCollection();
    services.AddAzureServiceBusTransport(
      "Endpoint=sb://support.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=c3VwcG9ydA==");

    var descriptor = services.Single(d => d.ServiceType == typeof(IBrokerExclusionSupport));

    await Assert.That(descriptor.ImplementationType).IsEqualTo(typeof(ServiceBusBrokerExclusionSupport));
  }

  /// <summary>A subject whose one-subject exclusion filter is exactly <paramref name="filterLength"/> characters.</summary>
  private static string _subjectFilling(int filterLength) {
    var empty = ServiceBusEntityProvisioning.BuildExcludedEventTypesExpression([""]).Length;
    return new string('a', filterLength - empty);
  }
}
