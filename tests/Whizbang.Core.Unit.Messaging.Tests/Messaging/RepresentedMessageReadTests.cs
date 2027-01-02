// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>What this service needs of version 2 of a cart it has no code for. Registered by the generators, as an application's is.</summary>
[RepresentsMessage("Elsewhere.Sales.CartCreated, Elsewhere.Contracts", Version = 2)]
public sealed record CartForShipping([property: StreamId] Guid Id) : IEvent {
  /// <summary>Only version 2 has it.</summary>
  public required string Coupon { get; init; }
}

/// <summary>What it needs of any other version.</summary>
[RepresentsMessage("Elsewhere.Sales.CartCreated, Elsewhere.Contracts")]
public sealed record AnyCartForShipping([property: StreamId] Guid Id) : IEvent {
  /// <summary>Every version has it.</summary>
  public required string Customer { get; init; }

  /// <summary>Not every version has it.</summary>
  public int Count { get; init; } = 7;
}

/// <summary>Stands for a message only one test refuses, so what it counts is its own.</summary>
[RepresentsMessage("Elsewhere.Sales.Counted, Elsewhere.Contracts")]
public sealed record CountedForShipping([property: StreamId] Guid Id) : IEvent {
  /// <summary>What the message is refused for.</summary>
  public required string Customer { get; init; }
}

/// <summary>Stands for a message whose sender protects the customer, which this type forgot to.</summary>
[RepresentsMessage("Elsewhere.Sales.Sealed, Elsewhere.Contracts")]
public sealed record CarelesslyDeclared([property: StreamId] Guid Id) : IEvent {
  /// <summary>Takes any JSON, so a sealed value would pass for one.</summary>
  public JsonElement? Customer { get; init; }
}

/// <summary>
/// #3373: a stored or received message this service has no type for, read as the local type that represents it. The stored
/// name and payload stay the sender's.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/RepresentedMessageReader.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StoredTypeResolver.cs</code-under-test>
public class RepresentedMessageReadTests {
  private const string STORED_NAME = "Elsewhere.Sales.CartCreated, Elsewhere.Sales.Contracts";
  private static readonly Guid _id = Guid.Parse("0198c5a0-0000-7000-8000-000000000001");
  private static readonly JsonSerializerOptions _options = JsonContextRegistry.CreateCombinedOptions();

  [Test]
  public async Task TheNewestTypeThatCanHoldIt_IsTheOneItIsReadAsAsync() {
    await Assert.That(_read($$"""{ "Id": "{{_id}}", "Customer": "Ann", "Coupon": "TEN", "Total": 5 }""")).IsEqualTo(new CartForShipping(_id) { Coupon = "TEN" });
    await Assert.That(_read($$"""{ "Id": "{{_id}}", "Customer": "Ann", "Total": 5 }""")).IsEqualTo(new AnyCartForShipping(_id) { Customer = "Ann", Count = 7 });
    await Assert.That(_read($$"""{ "Id": "{{_id}}", "Customer": "Ann", "Coupon": null, "Count": 2 }""")).IsEqualTo(new AnyCartForShipping(_id) { Customer = "Ann", Count = 2 });
  }

  [Test]
  public async Task BothReaders_ReadItAlikeAsync() {
    var payload = _json($$"""{ "Id": "{{_id}}", "Customer": "Ann", "Coupon": "TEN" }""");
    var envelope = new MessageEnvelope<JsonElement> { MessageId = MessageId.New(), Payload = payload, Hops = [], DispatchContext = _context };

    await Assert.That(new EnvelopeSerializer(_options).DeserializeMessage(envelope, STORED_NAME)).IsEqualTo(new CartForShipping(_id) { Coupon = "TEN" });
  }

  /// <summary>
  /// #3372: both types can hold the payload, and only the version it was written as says which is meant. Without one, the
  /// newest that fits reads it, as before versions were carried.
  /// </summary>
  [Test]
  [Arguments(2, typeof(CartForShipping))]
  [Arguments(1, typeof(AnyCartForShipping))]
  [Arguments(3, typeof(AnyCartForShipping))]
  [Arguments(null, typeof(CartForShipping))]
  public async Task AKnownVersion_IsReadByTheTypeMadeForIt_OrTheOneForAnyAsync(int? version, Type expected) {
    var payload = $$"""{ "Id": "{{_id}}", "Customer": "Ann", "Coupon": "TEN" }""";
    var contract = version is { } number ? new MessageContractStamp { Version = number } : null;
    var envelope = new MessageEnvelope<JsonElement> { MessageId = MessageId.New(), Payload = _json(payload), Hops = [], DispatchContext = _context, Contract = contract };
    var lookup = EventTypeMatchingHelper.BuildTypeLookup([typeof(CartForShipping), typeof(AnyCartForShipping)]);
    _ = EventTypeMatchingHelper.TryResolveReadType(lookup, STORED_NAME, payload, contract, _options, Whizbang.Core.DataProtection.ProtectedPayloadLeases.None, out var stored);
    var deserializer = new JsonLifecycleMessageDeserializer(_options);

    await Assert.That(deserializer.DeserializePayload(envelope, STORED_NAME).GetType()).IsEqualTo(expected);
    await Assert.That(deserializer.DeserializeFromEnvelope(envelope, EnvelopeTypeNameHelper.Format(STORED_NAME)).GetType()).IsEqualTo(expected);
    await Assert.That(new EnvelopeSerializer(_options).DeserializeMessage(envelope, STORED_NAME).GetType()).IsEqualTo(expected);
    await Assert.That(stored).IsEqualTo(expected);
  }

  [Test]
  public async Task AKnownVersionItsTypeCanNotHold_IsStillReadByOneThatCanAsync() {
    // Its sender broke its own version: what can be read still is, as it always was.
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = _json($$"""{ "Id": "{{_id}}", "Coupon": "TEN" }"""),
      Hops = [],
      DispatchContext = _context,
      Contract = new MessageContractStamp { Version = 1 },
    };

    await Assert.That(new JsonLifecycleMessageDeserializer(_options).DeserializePayload(envelope, STORED_NAME)).IsTypeOf<CartForShipping>();
  }

  [Test]
  public async Task AMessageNoneCanHold_IsRefused_WithWhatEachIsMissing_AndCountedAsync() {
    long counted = 0;
    string? message = null;
    using var listener = new MeterListener();
    listener.InstrumentPublished = static (instrument, l) => {
      if (instrument.Name == "whizbang.messages.representation_refused") {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "message" && tag.Value as string == "Elsewhere.Sales.Counted") {
          Interlocked.Add(ref counted, value);
          message = tag.Value as string;
        }
      }
    });
    listener.Start();

    var refused = await Assert.That(() => _read($$"""{ "Id": "{{_id}}" }""")).Throws<MessageRepresentationRefusedException>();

    await Assert.That(refused!.StoredName).IsEqualTo(STORED_NAME);
    await Assert.That(refused.Reasons.ToArray()).IsEquivalentTo([
      "CartForShipping (version 2) requires Coupon", "AnyCartForShipping (any version) requires Customer"]);
    await Assert.That(refused.Message).Contains("can't be read here");
    await Assert.That(() => new JsonLifecycleMessageDeserializer(_options).DeserializeFromJsonElement(_json("{}"), "Elsewhere.Sales.Counted, Elsewhere"))
      .Throws<MessageRepresentationRefusedException>();
    await Assert.That(counted).IsEqualTo(1);
    await Assert.That(message).IsNotNull();
  }

  [Test]
  public async Task AValueOfAnotherType_IsARefusalToo_AndTheNextTypeIsTriedAsync() {
    await Assert.That(_read($$"""{ "Id": "{{_id}}", "Customer": "Ann", "Coupon": 5 }""")).IsEqualTo(new AnyCartForShipping(_id) { Customer = "Ann" });

    var refused = await Assert.That(() => _read($$"""{ "Id": "{{_id}}", "Customer": "Ann", "Count": "many" }""")).Throws<MessageRepresentationRefusedException>();
    await Assert.That(refused!.Reasons[1]).StartsWith("AnyCartForShipping (any version) can't hold it");
    await Assert.That(refused.InnerException).IsTypeOf<JsonException>();
  }

  [Test]
  public async Task AMessageNothingRepresents_FailsAsItAlwaysDidAsync() {
    var failed = await Assert.That(() => new JsonLifecycleMessageDeserializer(_options).DeserializeFromJsonElement(_json("{}"), "Elsewhere.Unknown, Elsewhere"))
      .Throws<InvalidOperationException>();

    await Assert.That(failed).IsNotTypeOf<MessageRepresentationRefusedException>();
    await Assert.That(failed!.Message).Contains("Failed to resolve message type");
  }

  [Test]
  public async Task AReceivedEnvelope_KeepsItsPayloadAsItWasSentAsync() {
    // It is not known yet which type will read it, and what the sender wrote is what gets stored.
    const string envelopeName = "Whizbang.Core.Observability.MessageEnvelope`1[[Elsewhere.Sales.CartCreated, Elsewhere.Sales.Contracts]], Whizbang.Core";

    await Assert.That(StoredTypeResolver.TypeInfoOf(envelopeName, _options)!.Type).IsEqualTo(typeof(MessageEnvelope<JsonElement>));
    await Assert.That(StoredTypeResolver.TypeInfoOf(envelopeName.Replace("CartCreated", "Unknown"), _options)).IsNull();
  }

  [Test]
  public async Task ARepresentation_IsNoNameOfTheMessageAsync() {
    // Everything that asks what a name is called now, or writes a message, must not take the stand-in for the message.
    await Assert.That(StoredTypeResolver.TypeInfoOf(STORED_NAME, _options)).IsNull();
    await Assert.That(StoredTypeResolver.TryResolve(STORED_NAME, out _)).IsFalse();
    await Assert.That(StoredTypeResolver.TryGetCurrentName(STORED_NAME, out _)).IsFalse();
    await Assert.That(StoredTypeResolver.CurrentThenStored(STORED_NAME).ToArray()).IsEquivalentTo([STORED_NAME]);
  }

  [Test]
  public async Task AStoredEvent_IsReadByWhoeverHandlesTheTypeThatHoldsItAsync() {
    var second = $$"""{ "Id": "{{_id}}", "Customer": "Ann", "Coupon": "TEN" }""";
    var first = $$"""{ "Id": "{{_id}}", "Customer": "Ann" }""";

    await Assert.That(_readType(second, typeof(CartForShipping), typeof(AnyCartForShipping))).IsEqualTo(typeof(CartForShipping));
    await Assert.That(_readType(first, typeof(CartForShipping), typeof(AnyCartForShipping))).IsEqualTo(typeof(AnyCartForShipping));
    // One answer for the service: a reader that handles only the other type has no part in this event.
    await Assert.That(_readType(second, typeof(AnyCartForShipping))).IsNull();
    await Assert.That(_readType(first, typeof(CartForShipping))).IsNull();
  }

  [Test]
  public async Task AStoredEventNoTypeCanHold_IsRefusedToItsReaders_AndNobodyElseAsync() {
    const string empty = "{}";

    await Assert.That(() => _readType(empty, typeof(CartForShipping))).Throws<MessageRepresentationRefusedException>();
    await Assert.That(_readType(empty, typeof(RepresentedMessageReadTests))).IsNull().Because("a reader of other events never asked for this one");
  }

  [Test]
  public async Task WhatAnEventIs_IsNotWhatItIsReadAsAsync() {
    // Audit, tags, retention and integrity ask this one: a stand-in must not make the event one of this service's types.
    var lookup = EventTypeMatchingHelper.BuildTypeLookup([typeof(CartForShipping), typeof(AnyCartForShipping)]);

    await Assert.That(EventTypeMatchingHelper.TryResolveType(lookup, STORED_NAME, out _)).IsFalse();
  }

  [Test]
  public async Task AValueItsSenderSealed_IsNeverTakenForAPlainOneAsync() {
    // The member could hold it, and whoever uses it would store or show ciphertext as if it were the customer.
    const string name = "Elsewhere.Sales.Sealed, Elsewhere";
    var sealedCustomer = $$"""{ "Id": "{{_id}}", "Customer": { "dek": "{{_id}}", "ver": 1, "alg": "A256GCM", "nonce": "AAAA", "ct": "AAAA" } }""";
    object read(string payload) => new JsonLifecycleMessageDeserializer(_options).DeserializeFromJsonElement(_json(payload), name);

    var refused = await Assert.That(() => read(sealedCustomer)).Throws<MessageRepresentationRefusedException>();
    await Assert.That(refused!.Reasons.ToArray()).IsEquivalentTo(["CarelesslyDeclared (any version) doesn't protect Customer, which the message does"]);
    await Assert.That(read($$"""{ "Id": "{{_id}}", "Customer": { "name": "Ann" } }""")).IsTypeOf<CarelesslyDeclared>();
  }

  [Test]
  public async Task AMessageNothingRepresents_HasNoReadTypeAmongAnyCandidatesAsync() {
    var candidates = EventTypeMatchingHelper.BuildTypeLookup([typeof(CartForShipping), typeof(AnyCartForShipping)]);
    var keys = Whizbang.Core.DataProtection.ProtectedPayloadLeases.None;
    var cart = _json($$"""{ "Id": "{{_id}}", "Customer": "Ann", "Coupon": "TEN" }""");

    var isUnknownFound = RepresentedMessageReader.TryFindReadType(candidates, "Elsewhere.Unknown, Elsewhere", cart, null, _options, keys, out var unknown);
    var isCartFound = RepresentedMessageReader.TryFindReadType(candidates, STORED_NAME, cart, null, _options, keys, out var found);

    await Assert.That(isUnknownFound).IsFalse();
    await Assert.That(unknown).IsNull();
    await Assert.That(isCartFound).IsTrue();
    await Assert.That(found).IsEqualTo(typeof(CartForShipping));
  }

  /// <summary>A payload that is JSON's null holds no message: every type refuses it, and it is said why.</summary>
  [Test]
  public async Task APayloadThatIsNull_IsRefused_AsOneNoTypeCanHoldAsync() {
    var refused = await Assert.That(() => RepresentedMessageReader.Read(
      "Elsewhere.Sales.Sealed, Elsewhere", _json("null"), null, _options, Whizbang.Core.DataProtection.ProtectedPayloadLeases.None))
      .Throws<MessageRepresentationRefusedException>();

    await Assert.That(refused!.Reasons.ToArray()).IsEquivalentTo(["CarelesslyDeclared (any version) can't hold it: The payload is null."]);
    await Assert.That(refused.InnerException).IsTypeOf<JsonException>();
  }

  private sealed class NeverSerialized;

  /// <summary>
  /// A representing type the JSON contexts don't know is a fault of this build, and not of the message: it is said which type,
  /// and the message is not counted as one no type can hold.
  /// </summary>
  [Test]
  public async Task ARepresentingTypeWithNoJsonMetadata_FailsNamingTheType_AndRefusesNothingAsync() {
    const string name = "Elsewhere.Sales.NeverWritten, Elsewhere.Contracts";
    MessageRepresentations.Registered.Register(new(name, 0, typeof(NeverSerialized), [], []));

    var failed = await Assert.That(() => RepresentedMessageReader.Read(
      name, _json("{}"), null, _options, Whizbang.Core.DataProtection.ProtectedPayloadLeases.None)).Throws<InvalidOperationException>();

    await Assert.That(failed!.Message)
      .IsEqualTo($"No JSON metadata is registered for '{TypeNameFormatter.Format(typeof(NeverSerialized))}', which represents a message.");
    await Assert.That(failed).IsNotTypeOf<MessageRepresentationRefusedException>();
  }

  // The answer for a payload that is JSON already and for one that is text, which have to be the same.
  private static Type? _readType(string payload, params Type[] candidates) {
    var lookup = EventTypeMatchingHelper.BuildTypeLookup(candidates);
    var keys = Whizbang.Core.DataProtection.ProtectedPayloadLeases.None;
    _ = EventTypeMatchingHelper.TryResolveReadType(lookup, STORED_NAME, _json(payload), contract: null, _options, keys, out var fromJson);
    _ = EventTypeMatchingHelper.TryResolveReadType(lookup, STORED_NAME, payload, contract: null, _options, keys, out var fromText);
    return fromJson == fromText ? fromJson : throw new InvalidOperationException($"{fromJson} and {fromText}");
  }

  private static readonly MessageDispatchContext _context = new() {
    Mode = Whizbang.Core.Dispatch.DispatchModes.Local,
    Source = MessageSource.Local,
  };

  private static object _read(string payload) => new JsonLifecycleMessageDeserializer(_options).DeserializeFromJsonElement(_json(payload), STORED_NAME);

  private static JsonElement _json(string text) => JsonElement.Parse(text);
}
