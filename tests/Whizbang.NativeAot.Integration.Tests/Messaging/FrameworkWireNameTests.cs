// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Offloads;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Sagas;

namespace Whizbang.NativeAot.Integration.Tests.Messaging;

/// <summary>
/// A framework message type's envelope binds by the name a sender writes, under native AOT (#3221). The registrations
/// that make it resolve are generic calls the compiler instantiates ahead of time, so nothing is built at run time; a
/// native run proves that, and that a referenced turnkey package (Whizbang.Sagas) registers itself from this host's
/// generated module initializer. The JIT suite that finds every such type is Whizbang.Packages.Component.Tests.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Generated/SagasJsonContextInitializer.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Generated/WhizbangJsonContextInitializer.cs</code-under-test>
public class FrameworkWireNameTests {
  [Test]
  public async Task ASagaEventEnvelope_BindsByItsVersionedWireName_AndReadsBackAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var envelope = new MessageEnvelope<SagaClosedEvent>(MessageId.New(), new SagaClosedEvent { SagaName = "native-saga" }, []);
    var json = JsonSerializer.Serialize(envelope, options.GetTypeInfo(typeof(MessageEnvelope<SagaClosedEvent>)));
    var wireName = TypeNameFormatter.AssemblyQualifiedName(typeof(MessageEnvelope<SagaClosedEvent>));

    var bound = new MultiPassMessageTypeBinder().Bind(wireName);
    var typeInfo = JsonContextRegistry.GetTypeInfoByName(wireName, options);

    await Assert.That(bound).IsEqualTo(typeof(MessageEnvelope<SagaClosedEvent>));
    await Assert.That(typeInfo).IsNotNull();
    var back = (MessageEnvelope<SagaClosedEvent>?)JsonSerializer.Deserialize(json, typeInfo!);
    await Assert.That(back!.Payload.SagaName).IsEqualTo("native-saga");
  }

  [Test]
  public async Task TheBodyClaimEnvelope_BindsByItsVersionedWireNameAsync() {
    var wireName = EnvelopeTypeNameHelper.Format(TypeNameFormatter.AssemblyQualifiedName(typeof(BodyClaimEnvelopePayload)));

    var bound = new MultiPassMessageTypeBinder().Bind(wireName);
    var typeInfo = JsonContextRegistry.GetTypeInfoByName(wireName, JsonContextRegistry.CreateCombinedOptions());

    await Assert.That(bound).IsEqualTo(typeof(MessageEnvelope<BodyClaimEnvelopePayload>));
    await Assert.That(typeInfo?.Type).IsEqualTo(typeof(MessageEnvelope<BodyClaimEnvelopePayload>));
  }
}
