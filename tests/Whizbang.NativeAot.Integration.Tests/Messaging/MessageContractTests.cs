// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.NativeAot.Integration.Tests.Messaging;

/// <summary>An event in its second version, with a key of its own and a member that was renamed.</summary>
[SchemaVersion("native/shipment", 2, Reason = "Who gets it may not be who ordered it")]
public sealed record NativeShipmentSent([property: StreamId] Guid Id) : IEvent {
  /// <summary>Called Customer in version 1.</summary>
  [InVersions(Through = 1, Name = "Customer", Reason = "Who gets it may not be who ordered it")]
  public string? Recipient { get; init; }
}

/// <summary>What this service needs of another's event.</summary>
[RepresentsMessage("Elsewhere.Depot.ParcelWeighed, Elsewhere.Contracts")]
public sealed record NativeParcelWeight([property: StreamId] Guid Id) : IEvent {
  /// <summary>In grams.</summary>
  public required int Grams { get; init; }
}

/// <summary>
/// Message contract versions under native AOT (#3372, #3375): what a message was called and what its members were called come from
/// generated registrations, so an event of an earlier version, one another service renamed, and one only represented here are
/// all read with no reflection. On the JIT a gap in the generated metadata could go unnoticed.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/LearnedMessageNames.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/MessageContracts.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
public class MessageContractTests {
  private static readonly Guid _id = Guid.Parse("01900000-0000-7000-8000-000000000001");

  [Test]
  public async Task AMemberIsRead_UnderEveryNameItHadAsync() {
    var name = TypeNameFormatter.Format(typeof(NativeShipmentSent));

    foreach (var member in new[] { "Customer", "Recipient" }) {
      await Assert.That(_read($$"""{ "Id": "{{_id}}", "{{member}}": "Ada" }""", name)).IsEqualTo(new NativeShipmentSent(_id) { Recipient = "Ada" });
    }
  }

  [Test]
  public async Task AMessageSaysItsKeyAndVersion_AndIsWrittenSoThatItReadsBackAsync() {
    var sent = new NativeShipmentSent(_id) { Recipient = "Ada" };
    IMessageEnvelope envelope = new MessageEnvelope<NativeShipmentSent> {
      MessageId = MessageId.New(),
      Payload = sent,
      Hops = [],
      DispatchContext = _context,
    };

    var written = new EnvelopeSerializer().SerializeEnvelope(envelope);

    await Assert.That(written.JsonEnvelope.Contract).IsEqualTo(new MessageContractStamp { Key = "native/shipment", Version = 2 });
    await Assert.That(written.JsonEnvelope.Payload.GetProperty("Customer").GetString()).IsEqualTo("Ada").Because("a service still on version 1 looks there");
    await Assert.That(_read(written.JsonEnvelope.Payload.GetRawText(), written.MessageType)).IsEqualTo(sent);
  }

  [Test]
  public async Task ANameOnlyTheSenderHas_IsReadAsTheTypeOfItsKeyAsync() {
    const string RENAMED = "Elsewhere.Native.ShipmentDispatched, Elsewhere.Contracts";
    _receive(RENAMED, "native/shipment", version: 2);

    await Assert.That(_read($$"""{ "Id": "{{_id}}", "Recipient": "Ada" }""", RENAMED)).IsEqualTo(new NativeShipmentSent(_id) { Recipient = "Ada" });
  }

  [Test]
  public async Task ARepresentedMessage_IsRead_UnderItsNameAndUnderOneItWasGivenSinceAsync() {
    const string RENAMED = "Elsewhere.Depot.ParcelMeasured, Elsewhere.Contracts";
    _receive(RENAMED, "Elsewhere.Depot.ParcelWeighed", version: 1);

    foreach (var name in new[] { "Elsewhere.Depot.ParcelWeighed, Elsewhere.Contracts", RENAMED }) {
      await Assert.That(_read($$"""{ "Id": "{{_id}}", "Grams": 250, "Shelf": "B" }""", name)).IsEqualTo(new NativeParcelWeight(_id) { Grams = 250 });
    }
  }

  private static object _read(string payload, string storedName) =>
    new JsonLifecycleMessageDeserializer(JsonContextRegistry.CreateCombinedOptions()).DeserializeFromJsonElement(JsonElement.Parse(payload), storedName);

  private static MessageDispatchContext _context => new() { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox };

  // A redelivered event, by which this process learns the name.
  private static void _receive(string name, string key, int version) {
    var bundle = new RedeliveryComposite {
      StreamId = _id,
      InnerPayloads = [JsonElement.Parse("{}")],
      InnerTypeNames = [name],
      InnerEventIds = [Guid.CreateVersion7()],
      InnerContracts = [new MessageContractStamp { Key = key, Version = version }],
    };
    var source = new MessageEnvelope<JsonElement> { MessageId = MessageId.New(), Payload = JsonElement.Parse("{}"), Hops = [], DispatchContext = _context };
    using var services = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer()).BuildServiceProvider();
    _ = CompositeInboxFanout.TryExpand(bundle, source, services);
  }
}
