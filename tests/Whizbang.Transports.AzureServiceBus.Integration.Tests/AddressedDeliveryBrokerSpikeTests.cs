// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Transports.AzureServiceBus.Integration.Tests.Containers;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Transports.AzureServiceBus.Integration.Tests;

/// <summary>
/// The broker facts addressed delivery (#2847) rests on, checked against the emulator with the raw SDK and no framework
/// code (phase 0 of the design). Verified: a SQL rule over a bracketed dotted property name compares the typed boolean,
/// and <c>[whizbang.addressed] IS NULL</c> admits exactly the unstamped messages, while <c>whizbang_addressed IS NULL</c>
/// (another property's name) admits everything. Not verifiable here: correlation rules on application properties. The topic <c>topic-addressed-spike</c> in Config.json carries one subscription per rule
/// shape the design uses: a correlation rule on <c>whizbang.to.&lt;service&gt;</c>, a correlation rule on
/// <c>whizbang.broadcast</c>, the unstamped safety net as a SQL rule over the marker (bracketed, because the marker's
/// name holds dots), the same net spelled with an underscore as the design note first wrote it, and a match-all control.
/// </summary>
/// <remarks>
/// Absence is proven against a sentinel published last that every filtered subscription matches: the broker applies a
/// subscription's rules when the topic fans a message out, so once the sentinel has reached a subscription every
/// earlier message has already been admitted or rejected there.
/// </remarks>
/// <docs>messaging/addressed-delivery#broker-facts</docs>
[Category("Integration")]
[NotInParallel("ServiceBus")]
[Timeout(180_000)]
[ClassDataSource<ServiceBusEmulatorFixtureSource>(Shared = SharedType.PerAssembly)]
public class AddressedDeliveryBrokerSpikeTests(ServiceBusEmulatorFixtureSource fixtureSource) {
  private readonly ServiceBusEmulatorFixture _fixture = fixtureSource.Emulator;

  private const string TOPIC = "topic-addressed-spike";
  private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

  [Test]
  public async Task CorrelationAndSqlRules_OnDottedPropertyNames_SelectExactlyTheStampedMessagesAsync(CancellationToken cancellationToken) {
    var toSelf = Guid.NewGuid().ToString();
    var broadcast = Guid.NewGuid().ToString();
    var toOther = Guid.NewGuid().ToString();
    var unstamped = Guid.NewGuid().ToString();
    var stringTrue = Guid.NewGuid().ToString();
    var undotted = Guid.NewGuid().ToString();
    var sentinel = Guid.NewGuid().ToString();

    await using (var sender = _fixture.Client.CreateSender(TOPIC)) {
      await sender.SendMessageAsync(_message(toSelf, ("whizbang.addressed", true), ("whizbang.to.spike-svc", true)), cancellationToken);
      await sender.SendMessageAsync(_message(broadcast, ("whizbang.addressed", true), ("whizbang.broadcast", true)), cancellationToken);
      await sender.SendMessageAsync(_message(toOther, ("whizbang.addressed", true), ("whizbang.to.other-svc", true)), cancellationToken);
      await sender.SendMessageAsync(_message(unstamped), cancellationToken);
      // The stamp's type matters: a string "true" is not the boolean the rule names.
      await sender.SendMessageAsync(_message(stringTrue, ("whizbang.addressed", true), ("whizbang.to.spike-svc", "true")), cancellationToken);
      await sender.SendMessageAsync(_message(undotted, ("whizbang.addressed", true), ("whizbang_to_spike", true)), cancellationToken);
      // The sentinel carries every shape, so every subscription admits it (no marker: the unstamped nets admit it too).
      await sender.SendMessageAsync(_message(sentinel, ("whizbang.to.spike-svc", true), ("whizbang.broadcast", true),
        ("whizbang_to_spike", true)), cancellationToken);
    }

    var names = new Dictionary<string, string> {
      [toSelf] = "to-self",
      [broadcast] = "broadcast",
      [toOther] = "to-other",
      [unstamped] = "unstamped",
      [stringTrue] = "string-true",
      [undotted] = "undotted",
    };
    var matrix = new Dictionary<string, List<string>?>();
    foreach (var subscription in new[] {
      "sub-everything", "sub-addressed-to-self", "sub-addressed-broadcast", "sub-unstamped-bracketed", "sub-unstamped-underscore",
      "sub-corr-string-value", "sub-corr-undotted", "sub-corr-label", "sub-sql-dotted-true" }) {
      matrix[subscription] = await _receivedBeforeSentinelAsync(subscription, sentinel, cancellationToken);
      Console.WriteLine($"[addressed-spike] {subscription}: "
        + (matrix[subscription] is { } got ? "[" + string.Join(", ", got.Select(id => names[id])) + "]" : "nothing, not even the sentinel"));
    }

    await Assert.That(matrix["sub-everything"]).IsEquivalentTo([toSelf, broadcast, toOther, unstamped, stringTrue, undotted]);
    await Assert.That(matrix["sub-unstamped-bracketed"]).IsEquivalentTo([unstamped])
      .Because("[whizbang.addressed] IS NULL admits only an unstamped message");
    await Assert.That(matrix["sub-unstamped-underscore"]).IsEquivalentTo([toSelf, broadcast, toOther, unstamped, stringTrue, undotted])
      .Because("whizbang_addressed names another property, which no message carries: the net would admit everything");
    await Assert.That(matrix["sub-sql-dotted-true"]).IsEquivalentTo([toSelf])
      .Because("a SQL rule over the bracketed dotted name compares the boolean");
    await Assert.That(matrix["sub-corr-label"]).IsEquivalentTo([toSelf, broadcast, toOther, unstamped, stringTrue, undotted])
      .Because("a correlation rule on a system property works on the emulator");
    // The emulator's configuration stores a correlation rule's application-property values as strings ("True") and, in
    // this run, matched no application property at all, string or boolean, dotted or not. Correlation rules on the
    // recipient properties therefore cannot be verified here; phase 3 verifies them on a real namespace before relying
    // on them. If the emulator starts matching, these assertions fail and the spike is read again.
    foreach (var correlation in new[] { "sub-addressed-to-self", "sub-addressed-broadcast", "sub-corr-string-value", "sub-corr-undotted" }) {
      await Assert.That(matrix[correlation]).IsNull()
        .Because($"{correlation}: the emulator does not apply correlation rules on application properties");
    }
  }

  [Test]
  public async Task Stamps_CostAboutThePlannedBytesPerMessageAsync(CancellationToken cancellationToken) {
    await using var sender = _fixture.Client.CreateSender(TOPIC);
    var bare = await _sizeAsync(sender, _message("size-probe"), cancellationToken);
    var marker = await _sizeAsync(sender, _message("size-probe", ("whizbang.addressed", true)), cancellationToken);
    var broadcast = await _sizeAsync(sender, _message("size-probe", ("whizbang.addressed", true), ("whizbang.broadcast", true)), cancellationToken);
    var threeRecipients = await _sizeAsync(sender, _message("size-probe", ("whizbang.addressed", true),
      ("whizbang.to.order-service", true), ("whizbang.to.billing-service", true), ("whizbang.to.shipping-service", true)), cancellationToken);

    Console.WriteLine($"[addressed-spike] bare={bare} marker=+{marker - bare} broadcast=+{broadcast - bare} three-recipients=+{threeRecipients - bare}");
    await Assert.That(marker - bare).IsBetween(15, 40);
    await Assert.That(threeRecipients - bare).IsBetween(60, 160);
  }

  /// <summary>What a subscription received ahead of the sentinel, or null when the sentinel never arrived there (the
  /// rule admits nothing the sentinel carries).</summary>
  private async Task<List<string>?> _receivedBeforeSentinelAsync(string subscription, string sentinel, CancellationToken cancellationToken) {
    await using var receiver = _fixture.Client.CreateReceiver(TOPIC, subscription);
    try {
      var (_, before) = await CorrelatedReceive.UntilAsync(receiver, sentinel, _budget, cancellationToken);
      return [.. before];
    } catch (TimeoutException) {
      return null;
    }
  }

  private static async Task<long> _sizeAsync(ServiceBusSender sender, ServiceBusMessage message, CancellationToken cancellationToken) {
    using var batch = await sender.CreateMessageBatchAsync(cancellationToken);
    if (!batch.TryAddMessage(message)) {
      throw new InvalidOperationException("the probe message did not fit an empty batch");
    }
    return batch.SizeInBytes;
  }

  private static ServiceBusMessage _message(string messageId, params (string Name, object Value)[] properties) {
    var message = new ServiceBusMessage("{\"probe\":true}") { MessageId = messageId, Subject = "spike.addressed", ContentType = "application/json" };
    foreach (var (name, value) in properties) {
      message.ApplicationProperties[name] = value;
    }
    return message;
  }
}
