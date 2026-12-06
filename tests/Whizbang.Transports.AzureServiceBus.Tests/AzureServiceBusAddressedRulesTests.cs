// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;

#pragma warning disable CA1707 // Test method naming uses underscores by convention

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// #2847: a subscription whose destination names an addressed recipient (the addressed-delivery control topic) gets two
/// fixed correlation rules, "addressed to me" and "broadcast", each a boolean true, provisioned once: added before the
/// match-all rule is removed, never rewritten when they already stand, and repaired in place when one is wrong (C19).
/// </summary>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/ServiceBusEntityProvisioning.cs</code-under-test>
[Timeout(10_000)]
public class AzureServiceBusAddressedRulesTests {
  private const string TOPIC = "whizbang.addressed-delivery";

  [Test]
  public async Task Subscribe_AnAddressedRecipient_GetsTheTwoCorrelationRules_BeforeTheMatchAllGoesAsync(CancellationToken cancellationToken) {
    var admin = new StatefulRuleAdminClient(_default());

    await _subscribeAsync(admin, "billing-service", cancellationToken: cancellationToken);

    await Assert.That(admin.Writes).IsEquivalentTo(
      ["create addressed-to-self", "create addressed-broadcast", "delete $Default"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(admin.NeverWithoutARule).IsTrue();
    var toSelf = (CorrelationRuleFilter)admin.Rules.Single(r => r.Name == "addressed-to-self").Filter;
    var broadcast = (CorrelationRuleFilter)admin.Rules.Single(r => r.Name == "addressed-broadcast").Filter;
    await Assert.That(toSelf.ApplicationProperties.Single().Key).IsEqualTo("whizbang.to.billing-service");
    await Assert.That((bool)toSelf.ApplicationProperties.Single().Value).IsTrue().Because("a correlation rule compares typed values (C13)");
    await Assert.That(broadcast.ApplicationProperties.Single().Key).IsEqualTo("whizbang.broadcast");
    await Assert.That((bool)broadcast.ApplicationProperties.Single().Value).IsTrue();
  }

  [Test]
  public async Task Subscribe_RulesAlreadyInPlace_WritesNothingAsync(CancellationToken cancellationToken) {
    var admin = new StatefulRuleAdminClient(
      _correlation("addressed-to-self", "whizbang.to.billing-service"), _correlation("addressed-broadcast", "whizbang.broadcast"));

    await _subscribeAsync(admin, "billing-service", cancellationToken: cancellationToken);

    await Assert.That(admin.Writes).IsEmpty();
  }

  [Test]
  public async Task Subscribe_AWrongRuleUnderOurName_IsRepairedInPlace_AndAForeignRuleRemovedAsync(CancellationToken cancellationToken) {
    var stringTrue = new CorrelationRuleFilter();
    stringTrue.ApplicationProperties["whizbang.to.billing-service"] = "true";
    var admin = new StatefulRuleAdminClient(
      ServiceBusModelFactory.RuleProperties("addressed-to-self", stringTrue),
      ServiceBusModelFactory.RuleProperties("addressed-broadcast", new SqlRuleFilter("1=1")),
      ServiceBusModelFactory.RuleProperties("legacy", new SqlRuleFilter("1=1")));

    await _subscribeAsync(admin, "billing-service", cancellationToken: cancellationToken);

    await Assert.That(admin.Writes).IsEquivalentTo(
      ["update addressed-to-self", "update addressed-broadcast", "delete legacy"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(admin.RuleNames).IsEquivalentTo(["addressed-to-self", "addressed-broadcast"]);
  }

  [Test]
  public async Task Subscribe_ARuleOfOursForAnotherServiceOrWithTwoProperties_IsRepairedInPlaceAsync(CancellationToken cancellationToken) {
    var two = new CorrelationRuleFilter();
    two.ApplicationProperties["whizbang.broadcast"] = true;
    two.ApplicationProperties["whizbang.extra"] = true;
    var admin = new StatefulRuleAdminClient(
      _correlation("addressed-to-self", "whizbang.to.someone-else"), ServiceBusModelFactory.RuleProperties("addressed-broadcast", two));

    await _subscribeAsync(admin, "billing-service", cancellationToken: cancellationToken);

    await Assert.That(admin.Writes).IsEquivalentTo(["update addressed-to-self", "update addressed-broadcast"]);
  }

  [Test]
  public async Task Subscribe_ARaceWithAnotherInstance_IsTheStateWantedAsync(CancellationToken cancellationToken) {
    // Another instance created our rule between the read and the create (409), and removed $Default first (404).
    var admin = new StatefulRuleAdminClient(_default()) {
      CreateConflictRule = _correlation("addressed-to-self", "whizbang.to.billing-service"),
      DeleteNotFound = true,
    };
    var logger = new RecordingTransportLogger();

    await _subscribeAsync(admin, "billing-service", logger: logger, cancellationToken: cancellationToken);

    await Assert.That(admin.RuleNames).IsEquivalentTo(["addressed-to-self", "addressed-broadcast"]);
    await Assert.That(logger.Contains(LogLevel.Warning, "Failed to apply the addressed rules")).IsFalse();
  }

  [Test]
  public async Task Subscribe_AFailedRuleWrite_IsLogged_AndTheMatchAllStaysAsync(CancellationToken cancellationToken) {
    var admin = new StatefulRuleAdminClient(_default()) { CreateException = new RequestFailedException(500, "boom") };
    var logger = new RecordingTransportLogger();

    await _subscribeAsync(admin, "billing-service", logger: logger, cancellationToken: cancellationToken);

    await Assert.That(admin.RuleNames).IsEquivalentTo(["$Default"]).Because("over-delivery, never a subscription with no rule");
    await Assert.That(logger.Contains(LogLevel.Warning, "Failed to apply the addressed rules")).IsTrue();
  }

  [Test]
  public async Task Subscribe_WithoutTheKey_OrWithoutTheManagementPlane_TouchesNoRuleAsync(CancellationToken cancellationToken) {
    var untouched = new StatefulRuleAdminClient(_default());
    var blank = new StatefulRuleAdminClient(_default());
    var notProvisioning = new StatefulRuleAdminClient(_default());
    var logger = new RecordingTransportLogger();

    await _subscribeAsync(untouched, recipient: null, cancellationToken: cancellationToken);
    await _subscribeAsync(blank, " ", cancellationToken: cancellationToken);
    await _subscribeAsync(notProvisioning, "billing-service", autoProvision: false, logger: logger, cancellationToken: cancellationToken);
    await _subscribeAsync(null, "billing-service", logger: logger, cancellationToken: cancellationToken);

    await Assert.That(untouched.GetRulesCalls).IsEqualTo(0);
    await Assert.That(blank.GetRulesCalls).IsEqualTo(0);
    await Assert.That(notProvisioning.GetRulesCalls).IsEqualTo(0);
    await Assert.That(logger.Contains(LogLevel.Information, "cannot write its rules")).IsTrue()
      .Because("the listener ignores what is not for it, so the subscription only over-delivers");
  }

  private static async Task _subscribeAsync(
      StatefulRuleAdminClient? admin,
      string? recipient,
      bool autoProvision = true,
      RecordingTransportLogger? logger = null,
      CancellationToken cancellationToken = default) {
    var values = new Dictionary<string, JsonElement> { ["SubscriberName"] = JsonSerializer.SerializeToElement("billing service") };
    if (recipient is not null) {
      values[TransportSubscriptionBuilder.AddressedRecipientMetadataKey] = JsonSerializer.SerializeToElement(recipient);
    }
    await using var transport = new AzureServiceBusTransport(
      new RaisableServiceBusClient(),
      AsbTransportTestData.CombinedOptions,
      new AzureServiceBusOptions { EnableSessions = false, AutoProvisionInfrastructure = autoProvision },
      logger ?? new RecordingTransportLogger(),
      admin);

    using var subscription = await transport.SubscribeAsync(
      (_, _, _) => Task.CompletedTask, new TransportDestination(TOPIC, "#", values), cancellationToken);
  }

  private static RuleProperties _default() => ServiceBusModelFactory.RuleProperties("$Default", new TrueRuleFilter());

  private static RuleProperties _correlation(string name, string property) {
    var filter = new CorrelationRuleFilter();
    filter.ApplicationProperties[property] = true;
    return ServiceBusModelFactory.RuleProperties(name, filter);
  }
}
