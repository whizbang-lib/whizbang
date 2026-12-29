// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Transport;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)
#pragma warning disable TUnit0023 // Disposable field disposed in the fire-and-forget cleanup, per this suite's idiom

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// Topology arc phase 8.5 — broker-tier lock that RabbitMQ's poison quarantine really reaches the
/// dead-letter queue.
/// <para>
/// The decision is Core's, shared with Azure Service Bus; only the mechanism is RabbitMQ's —
/// <c>BasicNack(requeue: false)</c> onto the queue's dead-letter exchange. A unit test can prove
/// the nack flag; only a real broker proves the message actually LANDS in the DLQ the recovery
/// flow drains, rather than being dropped because no dead-letter binding exists.
/// </para>
/// Also locks the capability-honesty half: RabbitMQ's timestamp is publisher-set, so the transport
/// stamps its own publishes; a message without that stamp must NOT be quarantined and must NOT
/// silently stop reporting. Since #1663 an aged message is accepted at receive, never quarantined.
/// </summary>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "#2468: the [After(Test)] hook disposes them, the fixture's one teardown; a disposable fixture would be disposed by TUnit a second time.")]
public sealed class RabbitMQPoisonQuarantineIntegrationTests {
  private IConnection? _connection;
  private RabbitMQChannelPool? _channelPool;

  [Before(Test)]
  public async Task SetupAsync(CancellationToken cancellationToken) {
    await SharedRabbitMqContainer.InitializeOrSkipAsync(cancellationToken);
    _connection = await RabbitMqTestBroker.ConnectAsync(cancellationToken);
    _channelPool = new RabbitMQChannelPool(_connection, maxChannels: 5);
  }

  [After(Test)]
  public Task CleanupAsync() {
    var channelPool = _channelPool;
    var connection = _connection;
    _channelPool = null;
    _connection = null;

    _ = Task.Run(async () => {
      try {
        channelPool?.Dispose();
        if (connection != null) {
          await connection.CloseAsync();
          connection.Dispose();
        }
      } catch {
        // Ignore cleanup errors
      }
    }, CancellationToken.None);

    return Task.CompletedTask;
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task Subscribe_AgedMessage_IsDeliveredNotDeadLetteredAsync(CancellationToken cancellationToken) {
    // Issue #1663: AgeThreshold = zero makes the just-published message aged, the shape of a backlog.
    // The receive gate never quarantines on age, so the message reaches the handler (which stores it
    // in a host) instead of the dead-letter exchange.
    var exchange = $"poison-aged-{Guid.CreateVersion7():N}";
    var subscriber = $"sub-{Guid.CreateVersion7():N}";
    var transport = _buildTransport(_detector(TimeSpan.Zero));
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    var envelope = _createTestEnvelope();
    var awaiter = new MessageIdAwaiter(envelope.MessageId.ToString());
    var subscription = await transport.SubscribeRetryingTimeoutsAsync(
      awaiter.Handler, _destination(exchange, subscriber), cancellationToken);

    try {
      await transport.PublishAsync(
        envelope, new TransportDestination(exchange, "#"), cancellationToken: cancellationToken);

      var receivedMessageId = await awaiter.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);

      await Assert.That(receivedMessageId).IsEqualTo(envelope.MessageId.ToString())
        .Because("an aged message is accepted at receive; the gate never quarantines on age");
    } finally {
      subscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task Subscribe_QuarantineVerdict_LandsInTheDeadLetterQueueAsync(CancellationToken cancellationToken) {
    // Arrange — a real exchange/queue pair with the transport's own dead-letter exchange wiring.
    // Since #1663 the default detector never quarantines at receive, so a detector that does (a
    // custom policy) drives the mechanism: the verdict must land in the DLQ the recovery flow drains.
    var exchange = $"poison-quarantine-{Guid.CreateVersion7():N}";
    var subscriber = $"sub-{Guid.CreateVersion7():N}";
    var transport = _buildTransport(new QuarantineEveryMessage());
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    var handlerInvoked = 0;
    var subscription = await transport.SubscribeRetryingTimeoutsAsync(
      (_, _, _) => { Interlocked.Increment(ref handlerInvoked); return Task.CompletedTask; },
      _destination(exchange, subscriber),
      cancellationToken);

    try {
      // Act
      var envelope = _createTestEnvelope();
      await transport.PublishAsync(
        envelope, new TransportDestination(exchange, "#"), cancellationToken: cancellationToken);

      // Assert — the message reaches the DLQ the transport declared for this queue. Draining the
      // DLQ IS the completion signal; there is no sleep.
      var deadLettered = await _drainDeadLetterQueueAsync(
        $"{subscriber}-{exchange}.dlq", envelope.MessageId.Value.ToString(), cancellationToken);

      await Assert.That(deadLettered).IsTrue()
        .Because("a quarantine verdict must be nacked without requeue onto the dead-letter exchange");
      await Assert.That(Volatile.Read(ref handlerInvoked)).IsEqualTo(0)
        .Because("quarantine happens at the receive boundary, before the handler");
    } finally {
      subscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task Subscribe_FreshMessage_IsDeliveredNotQuarantinedAsync(CancellationToken cancellationToken) {
    // The negative half: with a realistic threshold a fresh message flows through untouched.
    var exchange = $"poison-fresh-{Guid.CreateVersion7():N}";
    var subscriber = $"sub-{Guid.CreateVersion7():N}";
    var transport = _buildTransport(_detector(TimeSpan.FromHours(6)));
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    // Await THIS message, so the assertion proves the published message was delivered rather than
    // that something arrived.
    var envelope = _createTestEnvelope();
    var awaiter = new MessageIdAwaiter(envelope.MessageId.ToString());
    var subscription = await transport.SubscribeRetryingTimeoutsAsync(
      awaiter.Handler, _destination(exchange, subscriber), cancellationToken);

    try {
      await transport.PublishAsync(
        envelope, new TransportDestination(exchange, "#"), cancellationToken: cancellationToken);

      var receivedMessageId = await awaiter.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);

      await Assert.That(receivedMessageId).IsEqualTo(envelope.MessageId.ToString())
        .Because("a fresh message must never be quarantined");
    } finally {
      subscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task Subscribe_MessageWithoutPublisherTimestamp_DegradesLoudlyAndDeliversAsync(
      CancellationToken cancellationToken) {
    // Capability honesty at broker tier. A foreign publisher (here: a raw BasicPublish with no
    // Timestamp) gives the transport no trustworthy age. Layer 1 must not invent one — an absent
    // stamp read as "infinitely old" would quarantine every foreign message on the queue — and it
    // must not go quietly inert: the surface is recorded degraded so health can show it.
    var exchange = $"poison-notime-{Guid.CreateVersion7():N}";
    var subscriber = $"sub-{Guid.CreateVersion7():N}";
    var capability = new PoisonDetectionCapabilityState();
    var transport = _buildTransport(_detector(TimeSpan.Zero, capability));
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    // Await THIS message, so the assertion proves the published message was delivered rather than
    // that something arrived.
    var envelope = _createTestEnvelope();
    var awaiter = new MessageIdAwaiter(envelope.MessageId.ToString());
    var subscription = await transport.SubscribeRetryingTimeoutsAsync(
      awaiter.Handler, _destination(exchange, subscriber), cancellationToken);

    try {
      await _publishWithoutTimestampAsync(exchange, envelope, cancellationToken);

      var receivedMessageId = await awaiter.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);

      await Assert.That(receivedMessageId).IsEqualTo(envelope.MessageId.ToString())
        .Because("no timestamp means the gate cannot judge age, and age never quarantines anyway");
      await Assert.That(capability.HasDegradedSurface).IsTrue()
        .Because("the fallback to layer 2 must be visible, never silent");
      await Assert.That(capability.DegradedSurfaces[0].Transport).IsEqualTo("rabbitmq");
      await Assert.That(capability.DegradedSurfaces[0].Entity).IsEqualTo($"{subscriber}-{exchange}");
    } finally {
      subscription.Dispose();
    }
  }

  #region Helpers

  private RabbitMQTransport _buildTransport(IPoisonMessageDetector detector) =>
    new(_connection!, JsonContextRegistry.CreateCombinedOptions(), _channelPool!,
      new RabbitMQOptions(), logger: null, discardPolicy: null, poisonDetector: detector);

  private static PoisonMessageDetector _detector(
      TimeSpan ageThreshold, PoisonDetectionCapabilityState? capability = null) =>
    new(
      Microsoft.Extensions.Options.Options.Create(new PoisonMessageOptions { AgeThreshold = ageThreshold }),
      NullLogger<PoisonMessageDetector>.Instance,
      new System.Diagnostics.Metrics.Meter("Whizbang.Transports.RabbitMQ.Integration.Tests.Poison"),
      capability);

  private static TransportDestination _destination(string exchange, string subscriber) =>
    new(exchange, "#", new Dictionary<string, JsonElement> {
      ["SubscriberName"] = JsonElement.Parse($"\"{subscriber}\"")
    });

  /// <summary>
  /// Publishes the wire shape the transport produces but WITHOUT the phase-8.5 timestamp — a
  /// stand-in for any publisher that predates it or is not Whizbang.
  /// </summary>
  private async Task _publishWithoutTimestampAsync(
      string exchange, MessageEnvelope<TestMessage> envelope, CancellationToken cancellationToken) {
    var channel = await _connection!.CreateChannelAsync(cancellationToken: cancellationToken);
    await using (channel) {
      var aqn = typeof(MessageEnvelope<TestMessage>).AssemblyQualifiedName!;
      var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
      var typeInfo = JsonContextRegistry.GetTypeInfoByName(aqn, jsonOptions)!;
      var body = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, typeInfo));
      var properties = new BasicProperties {
        MessageId = envelope.MessageId.Value.ToString(),
        ContentType = "application/json",
        Persistent = true,
        Headers = new Dictionary<string, object?> { ["EnvelopeType"] = aqn },
      };
      await channel.BasicPublishAsync(
        exchange, "poison.probe", mandatory: false, basicProperties: properties, body: body,
        cancellationToken: cancellationToken);
    }
  }

  /// <summary>
  /// Consumes the dead-letter queue until the expected message id is delivered from it. The delivery is the completion
  /// signal, under the shared hang guard: a fixed number of polls decided the outcome by how fast a loaded broker
  /// dead-lettered the message (#3401). Any other message on the queue is put back.
  /// </summary>
  private async Task<bool> _drainDeadLetterQueueAsync(
      string dlqName, string expectedMessageId, CancellationToken cancellationToken) {
    var channel = await _connection!.CreateChannelAsync(cancellationToken: cancellationToken);
    await using (channel) {
      var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      var consumer = new AsyncEventingBasicConsumer(channel);
      consumer.ReceivedAsync += async (_, args) => {
        if (args.BasicProperties.MessageId == expectedMessageId) {
          await channel.BasicAckAsync(args.DeliveryTag, multiple: false, cancellationToken);
          arrived.TrySetResult(true);
          return;
        }
        await channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: true, cancellationToken);
      };
      var consumerTag = await channel.BasicConsumeAsync(dlqName, autoAck: false, consumer, cancellationToken);
      try {
        return await arrived.Task.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);
      } finally {
        await channel.BasicCancelAsync(consumerTag, cancellationToken: cancellationToken);
      }
    }
  }

  private static MessageEnvelope<TestMessage> _createTestEnvelope() => new() {
    MessageId = MessageId.New(),
    Payload = new TestMessage("poison-quarantine-content"),
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        Timestamp = DateTimeOffset.UtcNow,
        Topic = "test-topic",
        ServiceInstance = ServiceInstanceInfo.Unknown
      }
    ]
  };

  #endregion
}

/// <summary>A custom detector that quarantines every message, to lock the broker-tier DLQ mechanism.</summary>
internal sealed class QuarantineEveryMessage : IPoisonMessageDetector {
  public PoisonVerdict Evaluate(PoisonEvaluationContext context) =>
    PoisonVerdict.Quarantine(PoisonQuarantineReason.ObservationCountExceeded, "custom policy");

  public void RecordQuarantine(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) {
  }

  public void ReportAgeCapability(string transport, string entity, bool canSupplyTrustworthyAge) {
  }
}
