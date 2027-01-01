// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.NativeAot.Integration.Tests.Dispatch;

namespace Whizbang.NativeAot.Integration.Tests.Json;

/// <summary>An event declared in this assembly, so its metadata comes from this assembly's generated context.</summary>
public sealed record NativeOrderPlaced([property: StreamId] Guid OrderId, string Customer, decimal Total) : IEvent;

/// <summary>
/// The options every Whizbang store and transport serializes with, exercised under native AOT (#3121). On the JIT the
/// same calls succeed with reflection when no context describes a type, so only a native run proves they do not need it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Serialization/JsonContextRegistry.cs</code-under-test>
public class CombinedJsonOptionsTests {
  [Test]
  public async Task CombinedOptions_RoundTripAMessageOfThisAssembly_WithoutReflectionAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var placed = new NativeOrderPlaced(Guid.CreateVersion7(), "customer-1", 42.50m);

    var json = JsonSerializer.Serialize(placed, options.GetTypeInfo(typeof(NativeOrderPlaced)));
    var back = (NativeOrderPlaced?)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(NativeOrderPlaced)));

    await Assert.That(back).IsEqualTo(placed);
  }

  [Test]
  public async Task CombinedOptions_RoundTripAnEventThroughItsInterface_ByDiscriminatorAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = JsonContextRegistry.GetPolymorphicTypeInfo<IEvent>(options);
    await Assert.That(typeInfo).IsNotNull();
    IEvent placed = new NativeOrderPlaced(Guid.CreateVersion7(), "customer-2", 7m);

    var json = JsonSerializer.Serialize(placed, typeInfo!);
    var back = JsonSerializer.Deserialize(json, typeInfo!);

    await Assert.That(back).IsTypeOf<NativeOrderPlaced>();
    await Assert.That(back).IsEqualTo(placed);
  }

  [Test]
  public async Task CombinedOptions_ResolveAStoredTypeName_AndReadTheRowBackAsync() {
    // What the outbox, the inbox and the event store do with every row: find the metadata by the stored type name.
    var options = JsonContextRegistry.CreateCombinedOptions();
    var placed = new NativeOrderPlaced(Guid.CreateVersion7(), "customer-3", 1.25m);
    var json = JsonSerializer.Serialize(placed, options.GetTypeInfo(typeof(NativeOrderPlaced)));

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(TypeNameFormatter.Format(typeof(NativeOrderPlaced)), options);

    await Assert.That(typeInfo).IsNotNull();
    await Assert.That(JsonSerializer.Deserialize(json, typeInfo!)).IsEqualTo(placed);
  }

  [Test]
  public async Task CombinedOptions_RoundTripAnEnvelope_WithItsHopsAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = JsonContextRegistry.GetPolymorphicEnvelopeTypeInfo<IEvent>(options);
    await Assert.That(typeInfo).IsNotNull();
    var messageId = MessageId.New();
    var envelope = new MessageEnvelope<IEvent>(
      messageId,
      new NativeOrderPlaced(Guid.CreateVersion7(), "customer-4", 3m),
      [new MessageHop {
        ServiceInstance = new ServiceInstanceInfo { ServiceName = "native-host", InstanceId = Guid.CreateVersion7(), HostName = "host-1", ProcessId = 1 },
        Topic = "native-orders",
      }]);

    var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(envelope, typeInfo!), typeInfo!);

    await Assert.That(back!.MessageId).IsEqualTo(messageId);
    await Assert.That(back.Payload).IsEqualTo(envelope.Payload);
    await Assert.That(back.Hops.Count).IsEqualTo(1);
    await Assert.That(back.Hops[0].Topic).IsEqualTo("native-orders");
    await Assert.That(back.Hops[0].ServiceInstance.ServiceName).IsEqualTo("native-host");
  }

  [Test]
  public async Task CombinedOptions_WriteAStrongId_AsItsUuidStringAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var id = NativeCustomerId.From(Guid.Parse("01938a5e-0000-7000-8000-0000000000aa"));

    var json = JsonSerializer.Serialize(id, options.GetTypeInfo(typeof(NativeCustomerId)));

    await Assert.That(json).IsEqualTo("\"01938a5e-0000-7000-8000-0000000000aa\"");
    await Assert.That((NativeCustomerId)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(NativeCustomerId)))!).IsEqualTo(id);
  }
}
