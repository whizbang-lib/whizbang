// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// The pipeline's serialize and deserialize entry points resolve a protected payload's keys themselves (#2850): the envelope
/// serializer, the lifecycle deserializer and the synchronous lease entry they share. No caller handles a key.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/EnvelopeSerializer.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/JsonLifecycleMessageDeserializer.cs</code-under-test>
public class ProtectedPayloadEntryPointTests {
  private static readonly Guid _customer = Guid.CreateVersion7();
  private static readonly GeneratedProtectionRegistered _event = new(_customer, "Ada Lovelace", "TAX-9", 42, "GB");

  private static (ProtectedPayloadLeases Leases, FakeSubjectKeyStore Store) _leases() {
    var store = new FakeSubjectKeyStore();
    return (new ProtectedPayloadLeases(new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher()), store);
  }

  [Test]
  public async Task EnterForWrite_AndEnterForRead_EnterTheKeysSynchronously_AndNothingForAPlainPayloadAsync() {
    var (leases, store) = _leases();
    var typeInfo = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(GeneratedProtectionRegistered));

    string json;
    using (leases.EnterForWrite(_event)) {
      json = JsonSerializer.Serialize(_event, typeInfo);
    }
    object? fromText;
    using (leases.EnterForRead(typeof(GeneratedProtectionRegistered), json)) {
      fromText = JsonSerializer.Deserialize(json, typeInfo);
    }
    var element = JsonElement.Parse(json);
    object? fromElement;
    using (leases.EnterForRead(typeof(GeneratedProtectionRegistered), element)) {
      fromElement = element.Deserialize(typeInfo);
    }
    using (leases.EnterForWrite("plain")) {
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
    }
    using (leases.EnterForRead(null, "{}")) {
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
    }
    using (leases.EnterForRead(null, JsonElement.Parse("{}"))) {
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
    }
    using (leases.EnterForRead(typeof(string), JsonElement.Parse("\"plain\""))) {
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
    }

    await Assert.That(json).DoesNotContain("Ada Lovelace");
    await Assert.That(fromText).IsEqualTo(_event);
    await Assert.That(fromElement).IsEqualTo(_event);
    await Assert.That(store.GetOrCreateManyCalls).IsEqualTo(1);
    await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
  }

  [Test]
  public async Task AcquireForStreamEvents_ResolvesEachRowsType_AndHoldsOneLeaseForTheBatchAsync() {
    var (leases, store) = _leases();
    var typeInfo = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(GeneratedProtectionRegistered));
    string json;
    using (leases.EnterForWrite(_event)) {
      json = JsonSerializer.Serialize(_event, typeInfo);
    }
    StreamEventData[] rows = [
      _row(TypeNameFormatter.Format(typeof(GeneratedProtectionRegistered)), json),
      _row("Unknown.Type, Unknown", "{}"),
    ];

    await using var lease = await leases.AcquireForStreamEventsAsync(rows, [typeof(GeneratedProtectionRegistered)]);
    object? read;
    using (lease.Enter()) {
      read = JsonSerializer.Deserialize(json, typeInfo);
    }

    await Assert.That(read).IsEqualTo(_event);
    await Assert.That(store.GetManyCalls).IsEqualTo(0).Because("the write cached the keys the batch needs");
    await Assert.That(async () => await leases.AcquireForStreamEventsAsync(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(async () => await leases.AcquireForStreamEventsAsync(rows, null!)).Throws<ArgumentNullException>();
    await using var prefetched = await leases.PrefetchForStreamEventsAsync(rows, [typeof(GeneratedProtectionRegistered)]);
    await Assert.That(prefetched).IsNotSameReferenceAs(ProtectedPayloadLease.None);
    await Assert.That(await ProtectedPayloadLeases.None.PrefetchForStreamEventsAsync(rows, [typeof(GeneratedProtectionRegistered)]))
      .IsSameReferenceAs(ProtectedPayloadLease.None).Because("with no key store a protected row fails on its own when it is read");
  }

  [Test]
  public async Task EnvelopeSerializer_SealsTheProtectedPayload_AndOpensItAgain_UnderItsLeasesAsync() {
    var (leases, _) = _leases();
    var serializer = new EnvelopeSerializer(null, leases);
    var envelope = new MessageEnvelope<GeneratedProtectionRegistered> { MessageId = MessageId.New(), Payload = _event, Hops = [], DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local } };

    var serialized = serializer.SerializeEnvelope(envelope);
    var read = serializer.DeserializeMessage(serialized.JsonEnvelope, serialized.MessageType);

    await Assert.That(serialized.JsonEnvelope.Payload.GetRawText()).DoesNotContain("Ada Lovelace");
    await Assert.That(read).IsEqualTo(_event);
    await Assert.That(() => new EnvelopeSerializer().SerializeEnvelope(envelope)).Throws<ProtectedDataException>();
  }

  [Test]
  public async Task LifecycleDeserializer_OpensTheProtectedPayload_UnderItsLeasesAsync() {
    var (leases, _) = _leases();
    var serialized = new EnvelopeSerializer(null, leases)
      .SerializeEnvelope(new MessageEnvelope<GeneratedProtectionRegistered> { MessageId = MessageId.New(), Payload = _event, Hops = [], DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local } });
    var deserializer = new JsonLifecycleMessageDeserializer(null, leases);

    await Assert.That(deserializer.DeserializeFromJsonElement(serialized.JsonEnvelope.Payload, serialized.MessageType)).IsEqualTo(_event);
    await Assert.That(deserializer.DeserializeFromEnvelope(serialized.JsonEnvelope, serialized.EnvelopeType)).IsEqualTo(_event);
    await Assert.That(deserializer.DeserializeFromBytes(JsonSerializer.SerializeToUtf8Bytes(serialized.JsonEnvelope.Payload), serialized.MessageType))
      .IsEqualTo(_event);
    await Assert.That(() => new JsonLifecycleMessageDeserializer().DeserializeFromJsonElement(serialized.JsonEnvelope.Payload, serialized.MessageType))
      .Throws<ProtectedDataException>();
  }

  [Test]
  public async Task EnvelopeMetadata_CarriesTheSubjectIds_AsDs_ThroughTheSlimFormAsync() {
    var metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [], SubjectIds = [_customer] };
    var withHop = new EnvelopeMetadata {
      MessageId = MessageId.New(),
      Hops = [new MessageHop { ServiceInstance = ServiceInstanceInfo.Unknown }],
      SubjectIds = [_customer],
    };

    var json = JsonSerializer.Serialize(metadata, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(EnvelopeMetadata)));

    await Assert.That(json).Contains($"\"ds\":[\"{_customer}\"]");
    await Assert.That(metadata.ToSlim().SubjectIds).IsEquivalentTo([_customer]);
    await Assert.That(withHop.ToSlim().SubjectIds).IsEquivalentTo([_customer]);
  }

  private static StreamEventData _row(string eventType, string json) => new() {
    StreamId = _customer,
    EventId = Guid.CreateVersion7(),
    EventType = eventType,
    EventData = json,
    EventWorkId = Guid.CreateVersion7(),
  };
}
