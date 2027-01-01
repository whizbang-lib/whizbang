// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Tests.OperatingMode;
using Whizbang.Core.Tests.OperatingMode.Fleet;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// #3066: the erasure notification and its topic. A notice carries only the feed's head, as JSON on every transport, and
/// reads back from a received message; the topic is published in one session and subscribed once per service; it passes
/// the messaging Hold like the operating-mode control topic, judged on the payload's own type, except on a broker another
/// environment owns; and the notice is control-plane traffic, never dead-lettered.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureNotice.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/OperatingMode/OperatingModeTransportGuard.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ControlPlaneTypeRegistry.cs</code-under-test>
[Category("DataProtection")]
public class SubjectErasureTopicTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");
  private static readonly DateTimeOffset _at = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

  private static MessageEnvelope<T> _envelope<T>(T payload) => new() {
    MessageId = new MessageId(TrackedGuid.New()),
    Payload = payload,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
  };

  private static string _envelopeTypeOf<T>() => TypeNameFormatter.Format(typeof(MessageEnvelope<T>));

  [Test]
  public async Task ANotice_TravelsAsJsonCarryingOnlyTheSequence_AndReadsBackAsync() {
    var instance = new ServiceInstanceProvider(Guid.CreateVersion7(), "central", "host-1", 7);

    var envelope = SubjectErasureTopic.Envelope(new SubjectErasureNotice(42), instance, _at);
    var read = SubjectErasureTopic.Read(new TransportMessage(envelope, SubjectErasureTopic.EnvelopeType));

    await Assert.That(envelope.Payload.ValueKind).IsEqualTo(JsonValueKind.Object);
    await Assert.That(envelope.Payload.EnumerateObject().Select(p => p.Name)).IsEquivalentTo(["sequence"]);
    await Assert.That(envelope.Payload.GetProperty("sequence").GetInt64()).IsEqualTo(42L);
    await Assert.That(envelope.Hops.Single().Timestamp).IsEqualTo(_at);
    await Assert.That(envelope.Hops.Single().ServiceInstance.ServiceName).IsEqualTo("central");
    await Assert.That(envelope.MessageId.Value.Version).IsEqualTo(7);
    await Assert.That(read).IsEqualTo(new SubjectErasureNotice(42));
    await Assert.That(SubjectErasureTopic.EnvelopeType).IsEqualTo(_envelopeTypeOf<SubjectErasureNotice>());
    await Assert.That(SubjectErasureTopic.Envelope(new SubjectErasureNotice(1), null, _at).Hops.Single().ServiceInstance).IsNotNull();
    await Assert.That(() => SubjectErasureTopic.Envelope(null!, instance, _at)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Read_TakesOnlyANoticeItCanRead_AndAnObjectPayloadIsJudgedByItselfAsync() {
    var notice = SubjectErasureTopic.Envelope(new SubjectErasureNotice(5), null, _at);
    var noticeType = SubjectErasureTopic.EnvelopeType;
    var other = JsonElement.Parse("""{"sequence":5}""");

    // A notice delivered as the object itself (an in-process publisher).
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(_envelope(new SubjectErasureNotice(9)), null))).IsEqualTo(new SubjectErasureNotice(9));
    // The right JSON under another type, or no type, is not a notice.
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(_envelope(other), _envelopeTypeOf<string>()))).IsNull();
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(notice, null))).IsNull();
    // A notice's type over JSON it cannot read is dropped: no sequence, a sequence that is not a whole number, or not an object.
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(_envelope(JsonElement.Parse("{}")), noticeType))).IsNull();
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(_envelope(JsonElement.Parse("""{"sequence":"5"}""")), noticeType))).IsNull();
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(_envelope(JsonElement.Parse("""{"sequence":1.5}""")), noticeType))).IsNull();
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(_envelope(JsonElement.Parse("[5]")), noticeType))).IsNull();
    // Any other object is not a notice, whatever the envelope type claims.
    await Assert.That(SubjectErasureTopic.Read(new TransportMessage(_envelope("five"), noticeType))).IsNull();
  }

  [Test]
  public async Task IsNotice_IsDecidedOnThePayloadsRealTypeAsync() {
    var json = JsonElement.Parse("""{"sequence":5}""");

    await Assert.That(SubjectErasureTopic.IsNotice(_envelope(new SubjectErasureNotice(1)), null)).IsTrue();
    await Assert.That(SubjectErasureTopic.IsNotice(_envelope(json), SubjectErasureTopic.EnvelopeType)).IsTrue();
    await Assert.That(SubjectErasureTopic.IsNotice(_envelope(json), TypeNameFormatter.Format(typeof(SubjectErasureNotice)))).IsTrue();
    await Assert.That(SubjectErasureTopic.IsNotice(_envelope(json), _envelopeTypeOf<string>())).IsFalse();
    await Assert.That(SubjectErasureTopic.IsNotice(_envelope(json), null)).IsFalse();
    await Assert.That(SubjectErasureTopic.IsNotice(_envelope("x"), SubjectErasureTopic.EnvelopeType)).IsFalse();
    await Assert.That(() => SubjectErasureTopic.IsNotice(null!, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Destinations_PublishInTheTopicsOneSession_SubscribeOncePerServiceAsync() {
    var publish = SubjectErasureTopic.PublishDestination();
    var again = SubjectErasureTopic.PublishDestination();
    var subscribe = SubjectErasureTopic.SubscribeDestination("billing");

    await Assert.That(publish.Address).IsEqualTo(SubjectErasureTopic.NAME);
    await Assert.That(publish.RoutingKey).IsEqualTo("whizbang.core.dataprotection.subjecterasurenotice");
    await Assert.That(publish.Metadata!["StreamId"].GetString()).IsEqualTo(again.Metadata!["StreamId"].GetString());
    await Assert.That(subscribe.Address).IsEqualTo(SubjectErasureTopic.NAME);
    await Assert.That(subscribe.RoutingKey).IsEqualTo("#");
    await Assert.That(subscribe.Metadata!["SubscriberName"].GetString()).IsEqualTo("billing");
    await Assert.That(() => SubjectErasureTopic.SubscribeDestination(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task ANotice_IsControlPlane_NeverDeadLetteredAsync() {
    await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(TypeNameFormatter.Format(typeof(SubjectErasureNotice)))).IsTrue();
    await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(SubjectErasureTopic.EnvelopeType)).IsTrue();
  }

  [Test]
  public async Task TheTopic_PassesTheMessagingHold_ButNotOnAForeignBrokerAsync() {
    // Isolated: relay and consume are held; an erasure notice still goes out and is still received, because it only
    // wakes the follower, whose key-store calls are infrastructure that every mode allows.
    var held = new OperatingModeControlTopicTests.RecordingTransport();
    var guard = new OperatingModeTransportGuard(held, Engines.Build(TestOptionsMonitor.Of(ISOLATED)));
    var topic = SubjectErasureTopic.SubscribeDestination("billing");
    var notice = SubjectErasureTopic.Envelope(new SubjectErasureNotice(3), null, _at);

    _ = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, topic, new TransportBatchOptions());
    await guard.PublishAsync(notice, SubjectErasureTopic.PublishDestination(), SubjectErasureTopic.EnvelopeType);
    await guard.PublishAsync(_envelope(new SubjectErasureNotice(4)), SubjectErasureTopic.PublishDestination());
    await Assert.That(held.Calls).IsEquivalentTo(
      ["subscribe:" + SubjectErasureTopic.NAME, "publish:" + SubjectErasureTopic.NAME, "publish:" + SubjectErasureTopic.NAME],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);

    // Anything else on the topic, and a notice anywhere else, is held like any other message.
    await Assert.That(async () => await guard.PublishAsync(_envelope("x"), SubjectErasureTopic.PublishDestination())).Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.PublishAsync(null!, SubjectErasureTopic.PublishDestination())).Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.PublishAsync(notice, new TransportDestination("orders"), SubjectErasureTopic.EnvelopeType))
      .Throws<CapabilityHeldException>();

    // A broker another environment owns: nothing goes out or comes in, the notice included.
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
    };
    var foreignEngine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(bindings, new FakeBrokerMarker { Marker = Guid.NewGuid() }));
    var foreign = new OperatingModeControlTopicTests.RecordingTransport();
    var foreignGuard = new OperatingModeTransportGuard(foreign, foreignEngine);

    await Assert.That(async () => await foreignGuard.SubscribeBatchAsync((_, _) => Task.CompletedTask, topic, new TransportBatchOptions()))
      .Throws<CapabilityHeldException>();
    await Assert.That(async () => await foreignGuard.PublishAsync(notice, SubjectErasureTopic.PublishDestination(), SubjectErasureTopic.EnvelopeType))
      .Throws<CapabilityHeldException>();
    await Assert.That(foreign.Calls).IsEmpty();
  }
}
