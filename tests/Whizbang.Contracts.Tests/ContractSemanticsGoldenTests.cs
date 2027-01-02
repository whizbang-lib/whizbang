// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;

namespace Whizbang.Contracts.Tests;

/// <summary>
/// #3536: the contracts library has its own version track, bumped only when a shared name or function changes. The
/// golden file (<c>src/Whizbang.Contracts/contract-semantics.golden.txt</c>) records, per released contracts version,
/// the hash of what the contracts give: every axis and its floor, the fingerprint, and each shared name for a fixed
/// set of inputs. A change to any of them fails here until a line with a new version is appended and
/// <c>contracts-version.txt</c> names it.
/// </summary>
/// <docs>fundamentals/contracts/shared-contracts#versions</docs>
[Category("Contracts")]
public class ContractSemanticsGoldenTests {
  [Test]
  public async Task TheContractsSemantics_MatchTheGoldenLineOfTheCurrentContractsVersionAsync() {
    var version = (await Resources.LinesAsync("WhizbangContracts/contracts-version.txt")).Single();
    var golden = (await Resources.LinesAsync("WhizbangContracts/contract-semantics.golden.txt"))
      .ConvertAll(l => l.Split(' ', 2));

    await Assert.That(golden.Count).IsGreaterThan(0);
    await Assert.That(golden.Select(g => g[0]).Distinct().Count()).IsEqualTo(golden.Count)
      .Because("each contracts version records one meaning; a version is never reused for another");
    await Assert.That(golden.Select(g => g[1]).Distinct().Count()).IsEqualTo(golden.Count)
      .Because("a meaning recorded twice is a version bump without a change");
    await Assert.That(golden[^1][0]).IsEqualTo(version).Because("contracts-version.txt names the newest golden line");
    await Assert.That(golden[^1][1]).IsEqualTo(Semantics())
      .Because("a shared name changed: append a line with a new version and this hash, set contracts-version.txt to it, "
        + "and record the step in contract-versions.txt");
  }

  /// <summary>The hash of what the shared contracts give today.</summary>
  internal static string Semantics() {
    var text = string.Join('\n',
      $"naming={ContractSemantics.NAMING_VERSION}",
      $"min_naming={ContractSemantics.MIN_NAMING_VERSION}",
      $"fingerprint={ContractVersionSupport.Current.Max.Fingerprint()}",
      $"topic_entity={TransportNames.TopicEntity("MyApp.Orders.Events")}",
      $"event_topic={TransportNames.EventTopic("MyApp.Orders.Events")}",
      $"command_inbox={TransportNames.CommandInboxTopic("MyApp.Orders.Commands")}",
      $"shared_inbox={TransportNames.SHARED_INBOX_TOPIC}",
      $"system_broadcast={TransportNames.SYSTEM_BROADCAST_TOPIC}",
      $"control_broadcast={TransportNames.CONTROL_BROADCAST_TOPIC}",
      $"service_control={TransportNames.ServiceControlTopic(" Order Service/West ")}",
      $"operating_mode={TransportNames.OPERATING_MODE_TOPIC}",
      $"asb_subscription={TransportNames.AzureServiceBusSubscription("Order#Service", "MyApp/Orders.Events")}",
      $"asb_subscription_cut={TransportNames.AzureServiceBusSubscription("a-subscriber-with-a-long-name", "a.topic.with.a.name.that.passes.the.limit")}",
      $"rabbitmq_queue={TransportNames.RabbitMqQueue(null, "OrderService", "myapp.orders.events")}",
      $"rabbitmq_default_queue={TransportNames.RabbitMqQueue("shared", "OrderService", "myapp.orders.events")}",
      $"rabbitmq_dlq={TransportNames.RabbitMqDeadLetterQueue("OrderService-myapp.orders.events")}",
      $"rabbitmq_dlx={TransportNames.RabbitMqDeadLetterExchange("myapp.orders.events")}",
      $"rabbitmq_earlier_dlx={TransportNames.RabbitMqEarlierFanoutDeadLetterExchange("myapp.orders.events")}");
    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
  }
}
