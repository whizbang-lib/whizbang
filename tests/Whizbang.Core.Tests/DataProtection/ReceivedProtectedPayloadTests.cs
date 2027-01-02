// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// A received payload is stored as its sender wrote it (#3389), except a protected type's: a sender on a build from
/// before a member was protected sends it in the clear, and serializing the typed payload is what seals it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/ReceivedInboxMessageBuilder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CompositeInboxFanout.cs</code-under-test>
public class ReceivedProtectedPayloadTests {
  private static readonly GeneratedProtectionRegistered _protected = new(Guid.CreateVersion7(), "Ada Lovelace", null, null, "GB");
  private static readonly JsonElement _sentInTheClear = JsonElement.Parse("""{"FullName":"Ada Lovelace","Country":"GB"}""");

  [Test]
  public async Task AsSent_AProtectedType_IsLeftForTheSerializerToSealAsync() {
    await Assert.That(ReceivedInboxMessageBuilder.AsSent(_envelope(_protected), _sentInTheClear)).IsNull()
      .Because("storing what was sent would store the name in the clear");
  }

  [Test]
  public async Task AsSent_NothingSentToKeep_IsNullAsync() {
    await Assert.That(ReceivedInboxMessageBuilder.AsSent(_envelope(_protected), receivedPayload: null)).IsNull();
  }

  [Test]
  public async Task AsSent_APayloadReadAsNull_IsNullAsync() {
    await Assert.That(ReceivedInboxMessageBuilder.AsSent(_envelope<GeneratedProtectionRegistered>(null!), JsonElement.Parse("null"))).IsNull();
  }

  [Test]
  public async Task Fanout_AProtectedChildSentInTheClear_IsStoredSealedAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(new FakeSubjectKeyStore(), Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher());
    await using var services = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(options, leases)).BuildServiceProvider();
    var composite = new InnerPositionsWireProbeComposite { StreamId = _protected.CustomerId, Inner = [_protected] };
    var source = _envelope(JsonElement.Parse($$"""{"Inner":[{{_sentInTheClear.GetRawText()}}]}"""));

    var result = CompositeInboxFanout.TryExpand(composite, source, services);

    var stored = result.Children.Single().Envelope.Payload.GetRawText();
    await Assert.That(stored).DoesNotContain("Ada Lovelace");
    await Assert.That(stored).Contains("\"Country\":\"GB\"");
  }

  /// <summary>
  /// #3374: a type that represents another service's message holds part of it. Written back sealed, as a protected type of
  /// this service's own is, the child would lose everything the local type doesn't have.
  /// </summary>
  [Test]
  public async Task Fanout_AChildAProtectedTypeRepresents_IsStoredAsItWasSentAsync() {
    const string sent = "Elsewhere.Protected.Registered, Elsewhere.Contracts";
    MessageRepresentations.Registered.Register(new(sent, 0, typeof(GeneratedProtectionRegistered), [], []));
    var options = JsonContextRegistry.CreateCombinedOptions();
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(new FakeSubjectKeyStore(), Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher());
    await using var services = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(options, leases)).BuildServiceProvider();
    var composite = new InnerPositionsWireProbeComposite { StreamId = _protected.CustomerId, Inner = [new UnresolvedMessage()] };
    var source = _envelope(JsonElement.Parse(
      $$"""{"Inner":[{"$type":"Elsewhere.Protected.Registered","CustomerId":"{{_protected.CustomerId}}","Country":"GB","OnlyTheSenderKnows":7}]}"""));

    var result = CompositeInboxFanout.TryExpand(composite, source, services);

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded).Because(result.Detail ?? "it can be read");
    var child = result.Children.Single();
    await Assert.That(child.MessageType).IsEqualTo(sent);
    await Assert.That(child.Envelope.Payload.GetRawText()).IsEqualTo(
      $$"""{"CustomerId":"{{_protected.CustomerId}}","Country":"GB","OnlyTheSenderKnows":7}""");
  }

  private static MessageEnvelope<T> _envelope<T>(T payload) => new() {
    MessageId = MessageId.New(),
    Payload = payload,
    Hops = [new MessageHop {
      Type = HopType.Current,
      ServiceInstance = ServiceInstanceInfo.Unknown,
      Timestamp = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
      Metadata = new Dictionary<string, JsonElement> { ["AggregateId"] = JsonSerializer.SerializeToElement(_protected.CustomerId.ToString()) },
    }],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
  };
}
