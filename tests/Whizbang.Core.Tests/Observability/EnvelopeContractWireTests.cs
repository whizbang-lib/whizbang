// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Observability;

/// <summary>Version 2 of a message named after its type.</summary>
[SchemaVersion(2, Reason = "For the wire")]
public sealed record ContractWireSecond([property: StreamId] Guid OrderId, string Note) : IEvent;

/// <summary>Version 3 of a message with a name of its own.</summary>
[SchemaVersion("contract-wire/order", 3, Reason = "For the wire")]
public sealed record ContractWireNamed([property: StreamId] Guid OrderId) : IEvent;

/// <summary>A message that never changed.</summary>
public sealed record ContractWireUnchanged([property: StreamId] Guid OrderId) : IEvent;

/// <summary>
/// #3372: a message carries which version of which message its payload was written as (wire <c>cv</c>), through every shape a
/// producer writes and a receiver reads.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/EnvelopeSerializer.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Serialization/JsonContextRegistry.cs</code-under-test>
[Category("MessageContracts")]
public class EnvelopeContractWireTests {
  private static readonly JsonSerializerOptions _options = JsonContextRegistry.CreateCombinedOptions();
  private static readonly Guid _order = Guid.Parse("0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f");

  private static MessageEnvelope<T> _typed<T>(T payload, MessageContractStamp? contract = null) => new() {
    MessageId = MessageId.New(),
    Payload = payload,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    Contract = contract,
  };

  private static SerializedEnvelope _serialized<T>(T payload, MessageContractStamp? contract = null) =>
    new EnvelopeSerializer(_options).SerializeEnvelope(_typed(payload, contract));

  private static string _wireOf<T>(MessageEnvelope<T> envelope) => JsonSerializer.Serialize(envelope, _options.GetTypeInfo(typeof(MessageEnvelope<T>)));

  private static MessageEnvelope<T> _read<T>(string json) => (MessageEnvelope<T>)JsonSerializer.Deserialize(json, _options.GetTypeInfo(typeof(MessageEnvelope<T>)))!;

  [Test]
  public async Task AMessageWrittenHere_CarriesItsTypesVersionAsync() {
    var second = JsonNode.Parse(_wireOf(_serialized(new ContractWireSecond(_order, "n")).JsonEnvelope))!["cv"]!.ToJsonString();
    var named = JsonNode.Parse(_wireOf(_serialized(new ContractWireNamed(_order)).JsonEnvelope))!["cv"]!.ToJsonString();

    await Assert.That(second).IsEqualTo("""{"v":2}""").Because("a key that is the type's name says nothing the message doesn't already");
    await Assert.That(named).IsEqualTo("""{"k":"contract-wire/order","v":3}""");
  }

  [Test]
  public async Task AMessageThatNeverChanged_IsWhatItWasOnTheWireAsync() {
    foreach (var wire in new[] { _wireOf(_serialized(new ContractWireUnchanged(_order)).JsonEnvelope), _wireOf(_typed(new ContractWireUnchanged(_order))) }) {
      await Assert.That(JsonNode.Parse(wire)!.AsObject().ContainsKey("cv")).IsFalse();
    }
  }

  [Test]
  public async Task AnEnvelopeMadeInThisProcess_SaysNothingUntilItIsSerializedAsync() {
    // Nothing in memory asks for a version, so nothing looks one up there.
    await Assert.That(_typed(new ContractWireSecond(_order, "n")).Contract).IsNull();
  }

  [Test]
  public async Task EveryShapeAReceiverReads_KeepsItAsync() {
    var json = _wireOf(_serialized(new ContractWireSecond(_order, "n")).JsonEnvelope);
    var expected = new MessageContractStamp { Version = 2 };

    await Assert.That(_read<JsonElement>(json).Contract).IsEqualTo(expected);
    var typed = _read<ContractWireSecond>(json);
    await Assert.That(typed.Contract).IsEqualTo(expected).Because("a transport receives through the generated typed contract");
    await Assert.That(_read<IEvent>(_wireOf(_typed<IEvent>(new ContractWireSecond(_order, "n"), expected))).Contract).IsEqualTo(expected);
    await Assert.That(_read<JsonElement>(json).ReconstructWithPayload(typed.Payload).Contract).IsEqualTo(expected);
    await Assert.That(_read<JsonElement>(json).ReconstructWithPayload((object)typed.Payload, null, null).Contract).IsEqualTo(expected);
    await Assert.That(MessageEnvelope<ContractWireSecond>.RetypedFrom(_typed<object>(typed.Payload, expected), typed.Payload).Contract).IsEqualTo(expected);
  }

  [Test]
  public async Task ThePayloadFirst_AsPostgresStoresIt_ReadsTheSameAsync() {
    // jsonb sorts keys by length, so "p" is always ahead of "cv" there.
    var node = JsonNode.Parse(_wireOf(_serialized(new ContractWireNamed(_order)).JsonEnvelope))!.AsObject();
    var sorted = new JsonObject(node.OrderBy(static m => m.Key.Length).ThenBy(static m => m.Key, StringComparer.Ordinal)
      .Select(static m => KeyValuePair.Create(m.Key, m.Value?.DeepClone())));

    await Assert.That(sorted.Select(static m => m.Key).First()).IsEqualTo("h");
    await Assert.That(_read<ContractWireNamed>(sorted.ToJsonString()).Contract).IsEqualTo(new MessageContractStamp { Key = "contract-wire/order", Version = 3 });
  }

  [Test]
  public async Task AStampDescribesThePayloadBesideItAsync() {
    var senders = new MessageContractStamp { Version = 9 };

    var rewritten = _serialized(new ContractWireSecond(_order, "n"), senders).JsonEnvelope;
    await Assert.That(rewritten.Contract).IsEqualTo(new MessageContractStamp { Version = 2 }).Because("this service wrote the payload, in its own version");
    await Assert.That(_serialized(new ContractWireUnchanged(_order), senders).JsonEnvelope.Contract).IsNull();

    var asSent = EnvelopeSerializer.ToStorageForm(_typed(new ContractWireSecond(_order, "n"), senders), JsonElement.Parse("{}"));
    await Assert.That(asSent.Contract).IsEqualTo(senders).Because("the payload is the sender's");
    var unknown = EnvelopeSerializer.ToStorageForm(_typed(new ContractWireSecond(_order, "n")), JsonElement.Parse("{}"));
    await Assert.That(unknown.Contract).IsNull().Because("an older sender said nothing, and this service's version would be a guess");
  }

  [Test]
  [Arguments("""{ "cv": { "k": "a", "v": 3 } }""", "a", 3)]
  [Arguments("""{ "cv": { "v": 3, "later": true } }""", null, 3)]
  [Arguments("""{ "cv": { "k": 7, "v": 3 } }""", null, 3)]
  [Arguments("""{ "cv": { "k": "a" } }""", null, null)]
  [Arguments("""{ "cv": { "v": 0 } }""", null, null)]
  [Arguments("""{ "cv": { "v": 1.5 } }""", null, null)]
  [Arguments("""{ "cv": { "v": "3" } }""", null, null)]
  [Arguments("""{ "cv": null }""", null, null)]
  [Arguments("{ }", null, null)]
  public async Task StoredMetadata_GivesTheStamp_OrNoneWhereNoVersionCanBeReadAsync(string metadata, string? key, int? version) {
    var expected = version is { } number ? new MessageContractStamp { Key = key, Version = number } : null;
    var document = JsonElement.Parse(metadata);

    await Assert.That(MessageContractStamp.In(document)).IsEqualTo(expected);
    await Assert.That(MessageContractStamp.In(document.EnumerateObject().ToDictionary(static m => m.Name, static m => m.Value))).IsEqualTo(expected);
    await Assert.That(MessageContractStamp.In(JsonElement.Parse("[]"))).IsNull();
  }

  /// <summary>A reader that has the metadata only as text gets the same stamp, and none from text that is no JSON.</summary>
  [Test]
  public async Task StoredMetadataAsText_GivesTheStamp_AndNoneWhenTheTextIsNoJsonAsync() {
    await Assert.That(MessageContractStamp.InText("""{ "cv": { "k": "a", "v": 3 } }""")).IsEqualTo(new MessageContractStamp { Key = "a", Version = 3 });
    await Assert.That(MessageContractStamp.InText("""{ "cv": { "k": "a", "v": 3 }""")).IsNull()
      .Because("text cut short is no JSON, and whoever reads the metadata for itself is the one to say so");
    await Assert.That(MessageContractStamp.InText("""{ "other": { "v": 3 } }""")).IsNull();
    await Assert.That(MessageContractStamp.InText(null)).IsNull();
  }

  [Test]
  public async Task WhatALaterVersionAdds_IsPassedOverAsync() {
    var node = JsonNode.Parse(_wireOf(_serialized(new ContractWireSecond(_order, "n")).JsonEnvelope))!;
    node["cv"]!["later"] = "something";

    await Assert.That(_read<JsonElement>(node.ToJsonString()).Contract).IsEqualTo(new MessageContractStamp { Version = 2 });
  }
}
