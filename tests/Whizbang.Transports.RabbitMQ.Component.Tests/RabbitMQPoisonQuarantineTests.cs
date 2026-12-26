// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// Topology arc phase 8.5 — RabbitMQ executes the Core poison verdict natively.
/// <para>
/// The decision is the same one Azure Service Bus makes (one policy in Core, no drift); only the
/// mechanism differs: RabbitMQ reads the publisher-set message timestamp plus <c>redelivered</c>
/// and quarantines with <c>BasicNackAsync(requeue: false)</c>, which routes to the queue's
/// dead-letter exchange. Because the timestamp is PUBLISHER-set, not broker-set, the transport
/// must declare whether it can supply a trustworthy age — and when it cannot, degrade to layer 2
/// out loud instead of going quietly inert.
/// </para>
/// </summary>
public class RabbitMQPoisonQuarantineTests {

  private static readonly DateTimeOffset _now = new(2026, 8, 20, 12, 0, 0, TimeSpan.Zero);

  #region Layer 1 — age quarantine to the dead-letter exchange

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Deliver_AgedMessage_IsAcceptedAndReportedAsync(bool redelivered) {
    // Issue #1663: the receive gate never quarantines on age. A first delivery that waited in a
    // backlog and an aged redelivery are both handed to the handler (which stores them); the loop a
    // redelivery may belong to is bounded after storage by durable observations (layer 2).
    var detector = new RecordingPoisonDetector(_detector(ageThreshold: TimeSpan.FromMinutes(30)));
    var (channel, handled) = await _subscribeAsync(detector);
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromHours(4));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1, redelivered: redelivered);

    await Assert.That(channel.NackAttempts).IsEmpty()
      .Because("an aged message is a backlog until its stored history says otherwise");
    await Assert.That(handled).Count().IsEqualTo(1);
    await Assert.That(detector.AgedOnReceive).Count().IsEqualTo(1);
    await Assert.That(detector.AgedOnReceive[0].Gate).IsEqualTo(PoisonQuarantineGate.Receive);
    await Assert.That(detector.AgedOnReceive[0].Tags!["transport"]).IsEqualTo("rabbitmq");
    await Assert.That(detector.AgedOnReceive[0].Tags!.ContainsKey("queue")).IsTrue();
  }

  [Test]
  public async Task Deliver_DetectorQuarantines_NacksWithoutRequeueToTheDeadLetterExchangeAsync() {
    // The quarantine mechanism stays for any detector that does quarantine (a custom one): requeue
    // false is RabbitMQ's route to the per-namespace DLQ; requeue true would re-arm the loop.
    var (channel, handled) = await _subscribeAsync(new RecordingPoisonDetector(new QuarantineEverything()));
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromHours(4));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1, redelivered: true);

    await Assert.That(channel.NackAttempts).Count().IsEqualTo(1);
    await Assert.That(channel.NackAttempts[0].Requeue).IsFalse();
    await Assert.That(channel.AckAttempts).IsEmpty();
    await Assert.That(handled).IsEmpty();
  }

  [Test]
  public async Task Deliver_FreshMessage_ProcessesNormallyAsync() {
    var (channel, handled) = await _subscribeAsync(_detector(ageThreshold: TimeSpan.FromMinutes(30)));
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1);

    await Assert.That(channel.NackAttempts).IsEmpty();
    await Assert.That(handled).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Deliver_SlowButProgressingMessage_ProcessesNormallyAsync() {
    var (channel, handled) = await _subscribeAsync(
      _detector(lockRenewalDuration: TimeSpan.FromMinutes(5), maxDeliveryAttempts: 10));
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromMinutes(45));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1, redelivered: true);

    await Assert.That(channel.NackAttempts).IsEmpty();
    await Assert.That(handled).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Deliver_DetectorDisabled_ProcessesTheAgedMessageAsync() {
    var (channel, handled) = await _subscribeAsync(
      _detector(ageThreshold: TimeSpan.FromMinutes(30), enabled: false));
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromDays(30));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1, redelivered: true);

    await Assert.That(channel.NackAttempts).IsEmpty();
    await Assert.That(handled).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Deliver_NoDetectorWired_ProcessesTheAgedMessageAsync() {
    var (channel, handled) = await _subscribeAsync(poisonDetector: null);
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromDays(30));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1, redelivered: true);

    await Assert.That(channel.NackAttempts).IsEmpty();
    await Assert.That(handled).Count().IsEqualTo(1);
  }

  #endregion

  #region Capability honesty

  [Test]
  public async Task Deliver_PublisherStampedTimestamp_ReportsTheSurfaceCapableAsync() {
    var capability = new PoisonDetectionCapabilityState();
    var (channel, _) = await _subscribeAsync(
      _detector(ageThreshold: TimeSpan.FromMinutes(30), capabilityState: capability));
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1);

    await Assert.That(capability.HasDegradedSurface).IsFalse();
  }

  [Test]
  public async Task Deliver_NoPublisherTimestamp_DegradesLoudlyInsteadOfGoingInertAsync() {
    // RabbitMQ's timestamp is publisher-set and optional: a message from a foreign publisher (or
    // an older build) has none. Layer 1 cannot work on that surface — and it must SAY so, on the
    // health surface, rather than quietly enforcing nothing. Silence is how the delivery-count
    // valve went unnoticed for its entire life.
    var capability = new PoisonDetectionCapabilityState();
    var (channel, handled) = await _subscribeAsync(
      _detector(ageThreshold: TimeSpan.FromMinutes(30), capabilityState: capability));
    var (properties, body) = _wireMessage(publishedAt: null);

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1, redelivered: true);

    await Assert.That(channel.NackAttempts).IsEmpty()
      .Because("an absent publisher timestamp must never be read as an infinitely old message");
    await Assert.That(handled).Count().IsEqualTo(1);
    await Assert.That(capability.HasDegradedSurface).IsTrue();
    await Assert.That(capability.DegradedSurfaces[0].Transport).IsEqualTo("rabbitmq");
  }

  #endregion

  #region Batch subscription path (#3316)

  // Production subscribes with SubscribeBatchAsync. These lock that the batch path runs the same receive decision as the
  // single-message path: a custom detector's quarantine is executed, and the degraded-surface and aged reports fire.

  [Test]
  [Timeout(30000)]
  public async Task DeliverBatch_DetectorQuarantines_NacksWithoutRequeueAndNeverHandsItToTheHandlerAsync(
      CancellationToken cancellationToken) {
    var (channel, batches) = await _subscribeBatchAsync(new QuarantineEverything(), batchSize: 1);
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1);
    await channel.WaitForNackAttemptsAsync(1).WaitAsync(cancellationToken);

    await Assert.That(channel.NackAttempts).IsEquivalentTo([(1UL, false)])
      .Because("a quarantine verdict on the batch path is nacked without requeue onto the dead-letter exchange");
    await Assert.That(channel.AckAttempts).IsEmpty();
    await Assert.That(batches).IsEmpty()
      .Because("a quarantined message is settled at the receive boundary, before the batch handler");
  }

  [Test]
  [Timeout(30000)]
  public async Task DeliverBatch_OnePoisonedMessage_DeadLettersOnlyItAndHandsOnTheRestAsync(
      CancellationToken cancellationToken) {
    var (healthy1, healthyBody1) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));
    var (poisoned, poisonedBody) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));
    var (healthy2, healthyBody2) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));
    var (channel, batches) = await _subscribeBatchAsync(new QuarantineMessageId(poisoned.MessageId!), batchSize: 3);

    await RabbitTestWire.DeliverAsync(channel, healthy1, healthyBody1, deliveryTag: 1);
    await RabbitTestWire.DeliverAsync(channel, poisoned, poisonedBody, deliveryTag: 2);
    await RabbitTestWire.DeliverAsync(channel, healthy2, healthyBody2, deliveryTag: 3);
    await channel.WaitForNackAttemptsAsync(1).WaitAsync(cancellationToken);
    await channel.WaitForAckAttemptsAsync(2).WaitAsync(cancellationToken);

    await Assert.That(channel.NackAttempts).IsEquivalentTo([(2UL, false)]);
    await Assert.That(channel.AckAttempts).IsEquivalentTo([1UL, 3UL]);
    await Assert.That(channel.MultipleSettlementAttempts).IsEqualTo(0)
      .Because("each tag is settled on its own, so a later ACK can never settle the quarantined tag as well");
    await Assert.That(batches).Count().IsEqualTo(1);
    await Assert.That(batches[0].Select(m => m.Envelope.MessageId.Value.ToString()))
      .IsEquivalentTo([healthy1.MessageId!, healthy2.MessageId!]);
  }

  [Test]
  [Timeout(30000)]
  public async Task DeliverBatch_DetectorThrowsForOneMessage_RequeuesOnlyItAndHandsOnTheRestAsync(
      CancellationToken cancellationToken) {
    // A flush that throws is re-queued whole by the batch collector, so a decision that throws must fail only its own
    // message, as it does on the single-message path, never hold its neighbors unsettled.
    var (healthy, healthyBody) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));
    var (throwing, throwingBody) = _wireMessage(publishedAt: _now - TimeSpan.FromSeconds(3));
    var (channel, batches) = await _subscribeBatchAsync(new ThrowForMessageId(throwing.MessageId!), batchSize: 2);

    await RabbitTestWire.DeliverAsync(channel, throwing, throwingBody, deliveryTag: 1);
    await RabbitTestWire.DeliverAsync(channel, healthy, healthyBody, deliveryTag: 2);
    await channel.WaitForNackAttemptsAsync(1).WaitAsync(cancellationToken);
    await channel.WaitForAckAttemptsAsync(1).WaitAsync(cancellationToken);

    await Assert.That(channel.NackAttempts).IsEquivalentTo([(1UL, true)])
      .Because("a first delivery that fails is requeued for another attempt");
    await Assert.That(channel.AckAttempts).IsEquivalentTo([2UL]);
    await Assert.That(batches).Count().IsEqualTo(1);
    await Assert.That(batches[0].Select(m => m.Envelope.MessageId.Value.ToString()))
      .IsEquivalentTo([healthy.MessageId!]);
  }

  [Test]
  [Timeout(30000)]
  public async Task DeliverBatch_AgedMessage_IsAcceptedAndReportedAsync(CancellationToken cancellationToken) {
    var detector = new RecordingPoisonDetector(_detector(ageThreshold: TimeSpan.FromMinutes(30)));
    var (channel, batches) = await _subscribeBatchAsync(detector, batchSize: 1);
    var (properties, body) = _wireMessage(publishedAt: _now - TimeSpan.FromHours(4));

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1);
    await channel.WaitForAckAttemptsAsync(1).WaitAsync(cancellationToken);

    await Assert.That(channel.NackAttempts).IsEmpty();
    await Assert.That(batches).Count().IsEqualTo(1);
    await Assert.That(detector.AgedOnReceive).Count().IsEqualTo(1)
      .Because("the batch path reports an aged message the way the single-message path does");
    await Assert.That(detector.AgedOnReceive[0].Gate).IsEqualTo(PoisonQuarantineGate.Receive);
    await Assert.That(detector.AgedOnReceive[0].Tags!["transport"]).IsEqualTo("rabbitmq");
    await Assert.That(detector.AgedOnReceive[0].Tags!["queue"]).IsEqualTo("test-subscriber-test-exchange");
  }

  [Test]
  [Timeout(30000)]
  public async Task DeliverBatch_NoPublisherTimestamp_ReportsTheSurfaceDegradedAndDeliversAsync(
      CancellationToken cancellationToken) {
    var capability = new PoisonDetectionCapabilityState();
    var (channel, batches) = await _subscribeBatchAsync(
      _detector(ageThreshold: TimeSpan.FromMinutes(30), capabilityState: capability), batchSize: 1);
    var (properties, body) = _wireMessage(publishedAt: null);

    await RabbitTestWire.DeliverAsync(channel, properties, body, deliveryTag: 1);
    await channel.WaitForAckAttemptsAsync(1).WaitAsync(cancellationToken);

    await Assert.That(channel.NackAttempts).IsEmpty();
    await Assert.That(batches).Count().IsEqualTo(1);
    await Assert.That(capability.HasDegradedSurface).IsTrue()
      .Because("the batch path reports a surface without a trustworthy age, never going quietly inert");
    await Assert.That(capability.DegradedSurfaces[0].Transport).IsEqualTo("rabbitmq");
    await Assert.That(capability.DegradedSurfaces[0].Entity).IsEqualTo("test-subscriber-test-exchange");
  }

  #endregion

  #region Publish-side timestamp

  [Test]
  public async Task PublishAsync_StampsTheMessageTimestampAsync() {
    // Whizbang stamps its own publishes so the age signal EXISTS on this transport at all. The
    // stamp survives requeue and the dead-letter exchange, which is what makes it a first-enqueue
    // time rather than a delivery time.
    var channel = new RecordingChannel();
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(channel));
    var transport = await RabbitTestWire.NewInitializedTransportAsync(
      connection, timeProvider: new FixedTimeProvider(_now));

    await transport.PublishAsync(RabbitTestWire.NewEnvelope(), RabbitTestWire.Destination());

    await Assert.That(channel.Published[0].Properties.Timestamp.UnixTime)
      .IsEqualTo(_now.ToUnixTimeSeconds());
  }

  #endregion

  #region Threshold derivation from the transport's own options

  [Test]
  public async Task PostConfigure_FillsTheDeliveryCapFromTheTransportOptionsAsync() {
    // RabbitMQ has no lock-renewal analogue (no per-delivery lock to renew), so it supplies only
    // the delivery cap and the framework default carries the renewal term. Stating that here
    // keeps the derivation honest rather than silently inheriting an Azure-shaped number.
    var poisonOptions = new PoisonMessageOptions();
    var transportOptions = new RabbitMQOptions { MaxDeliveryAttempts = 4 };

    new RabbitMQPoisonOptionsPostConfigure(Microsoft.Extensions.Options.Options.Create(transportOptions))
      .PostConfigure(null, poisonOptions);

    await Assert.That(poisonOptions.MaxDeliveryAttempts).IsEqualTo(4);
    await Assert.That(poisonOptions.LockRenewalDuration).IsNull();
    await Assert.That(poisonOptions.EffectiveAgeThreshold).IsEqualTo(TimeSpan.FromMinutes(30))
      .Because("5-minute default renewal x 4 attempts is below the documented 30-minute floor");
  }

  [Test]
  public async Task PostConfigure_DoesNotOverrideAnExplicitOperatorValueAsync() {
    var poisonOptions = new PoisonMessageOptions { MaxDeliveryAttempts = 99 };
    var transportOptions = new RabbitMQOptions { MaxDeliveryAttempts = 4 };

    new RabbitMQPoisonOptionsPostConfigure(Microsoft.Extensions.Options.Options.Create(transportOptions))
      .PostConfigure(null, poisonOptions);

    await Assert.That(poisonOptions.MaxDeliveryAttempts).IsEqualTo(99);
  }

  #endregion

  #region Helpers

  private static (BasicProperties Properties, byte[] Body) _wireMessage(DateTimeOffset? publishedAt) {
    var (properties, body) = RabbitTestWire.ValidWireMessage();
    if (publishedAt is { } stamped) {
      properties.Timestamp = new AmqpTimestamp(stamped.ToUnixTimeSeconds());
    }
    return (properties, body);
  }

  private static PoisonMessageDetector _detector(
      TimeSpan? ageThreshold = null,
      TimeSpan? lockRenewalDuration = null,
      int? maxDeliveryAttempts = null,
      bool enabled = true,
      PoisonDetectionCapabilityState? capabilityState = null) =>
    new(
      Microsoft.Extensions.Options.Options.Create(new PoisonMessageOptions {
        Enabled = enabled,
        AgeThreshold = ageThreshold,
        LockRenewalDuration = lockRenewalDuration,
        MaxDeliveryAttempts = maxDeliveryAttempts,
      }),
      NullLogger<PoisonMessageDetector>.Instance,
      new System.Diagnostics.Metrics.Meter("Whizbang.Transports.RabbitMQ.Tests.Poison"),
      capabilityState);

  private static async Task<(RecordingChannel Channel, List<IMessageEnvelope> Handled)> _subscribeAsync(
      IPoisonMessageDetector? poisonDetector) {
    var channel = new RecordingChannel();
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(channel));
    var transport = await RabbitTestWire.NewInitializedTransportAsync(
      connection, poisonDetector: poisonDetector, timeProvider: new FixedTimeProvider(_now));

    var handled = new List<IMessageEnvelope>();
    await transport.SubscribeAsync(
      (envelope, _, _) => { handled.Add(envelope); return Task.CompletedTask; },
      RabbitTestWire.Destination());
    return (channel, handled);
  }

  private static async Task<(RecordingChannel Channel, List<IReadOnlyList<Whizbang.Core.Transports.TransportMessage>> Batches)> _subscribeBatchAsync(
      IPoisonMessageDetector poisonDetector, int batchSize) {
    var channel = new RecordingChannel();
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(channel));
    var transport = await RabbitTestWire.NewInitializedTransportAsync(
      connection, poisonDetector: poisonDetector, timeProvider: new FixedTimeProvider(_now));

    // Size-only flush: the windows outlast the test, and the fixed clock never closes them.
    var options = new Whizbang.Core.Workers.TransportBatchOptions { BatchSize = batchSize, SlideMs = 60_000, MaxWaitMs = 60_000 };
    var batches = new List<IReadOnlyList<Whizbang.Core.Transports.TransportMessage>>();
    await transport.SubscribeBatchAsync(
      (batch, _) => { batches.Add(batch); return Task.CompletedTask; },
      RabbitTestWire.Destination(),
      options);
    return (channel, batches);
  }

  #endregion
}

/// <summary>TimeProvider pinned to a fixed instant so age assertions are deterministic.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider {
  public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>
/// Delegates every decision to a detector and records the aged-on-receive calls, so a transport
/// test can assert the backlog was reported with the right gate and tags (issue #1663).
/// </summary>
internal sealed class RecordingPoisonDetector(IPoisonMessageDetector inner) : IPoisonMessageDetector {
  public List<(PoisonQuarantineGate Gate, PoisonVerdict Verdict, IReadOnlyDictionary<string, object?>? Tags)> AgedOnReceive { get; } = [];

  public PoisonVerdict Evaluate(PoisonEvaluationContext context) => inner.Evaluate(context);

  public void RecordQuarantine(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) =>
    inner.RecordQuarantine(gate, verdict, context, additionalTags);

  public void ReportAgeCapability(string transport, string entity, bool canSupplyTrustworthyAge) =>
    inner.ReportAgeCapability(transport, entity, canSupplyTrustworthyAge);

  public void RecordAgedOnReceive(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) {
    if (verdict.Reason == PoisonQuarantineReason.AgedOnReceive) {
      AgedOnReceive.Add((gate, verdict, additionalTags));
    }
    inner.RecordAgedOnReceive(gate, verdict, context, additionalTags);
  }
}

/// <summary>A custom detector that quarantines every message, to lock the native quarantine mechanism.</summary>
internal sealed class QuarantineEverything : IPoisonMessageDetector {
  public PoisonVerdict Evaluate(PoisonEvaluationContext context) =>
    PoisonVerdict.Quarantine(PoisonQuarantineReason.ObservationCountExceeded, "custom policy");

  public void RecordQuarantine(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) {
  }

  public void ReportAgeCapability(string transport, string entity, bool canSupplyTrustworthyAge) {
  }
}

/// <summary>A custom detector that quarantines one message by id and lets every other one through (#3316).</summary>
internal sealed class QuarantineMessageId(string messageId) : IPoisonMessageDetector {
  public PoisonVerdict Evaluate(PoisonEvaluationContext context) =>
    context.MessageId == messageId
      ? PoisonVerdict.Quarantine(PoisonQuarantineReason.ObservationCountExceeded, "custom policy")
      : PoisonVerdict.Proceed();

  public void RecordQuarantine(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) {
  }

  public void ReportAgeCapability(string transport, string entity, bool canSupplyTrustworthyAge) {
  }
}

/// <summary>A custom detector that throws for one message by id and lets every other one through (#3316).</summary>
internal sealed class ThrowForMessageId(string messageId) : IPoisonMessageDetector {
  public PoisonVerdict Evaluate(PoisonEvaluationContext context) =>
    context.MessageId == messageId
      ? throw new InvalidOperationException("custom policy failed")
      : PoisonVerdict.Proceed();

  public void RecordQuarantine(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) {
  }

  public void ReportAgeCapability(string transport, string entity, bool canSupplyTrustworthyAge) {
  }
}
