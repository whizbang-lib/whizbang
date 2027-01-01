// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// Unit tests for AzureServiceBusTransport's publish paths (topic auto-provisioning, session ids, batch grouping and
/// failure results) and its option defaults.
/// </summary>
/// <remarks>
/// The client is <see cref="RaisableServiceBusClient"/>, the SDK's mocking surface, so every send completes in memory.
/// These tests once used a real client against <c>sb://localhost</c>: each send then opened an AMQP connection, and
/// how long that took to fail depended on what the host had listening on the port, so on some hosts a test outran its
/// timeout. The client's namespace is still <c>localhost</c>, so the transport runs in emulator mode as before.
/// </remarks>
[Timeout(60_000)]
public class AzureServiceBusTransportUnitTests {
  /// <summary>The emulator's namespace: it triggers emulator detection, skipping admin verification in InitializeAsync.</summary>
  private const string EMULATOR_NAMESPACE = "localhost";

  /// <summary>
  /// When auto-provisioning is enabled and a topic does not exist,
  /// PublishAsync should create the topic via the admin client before sending.
  /// </summary>
  [Test]
  public async Task PublishAsync_WithAdminClient_EnsuresTopicExistsAsync() {
    // Arrange
    var adminClient = new TestableAdminClient();
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var envelope = _createTestEnvelope();
    var destination = new TransportDestination("test-topic");

    // Act - PublishAsync calls _getOrCreateSenderAsync -> _ensureTopicExistsViaAdminAsync before the send
    await transport.PublishAsync(envelope, destination);

    // Assert - topic was created, then the message was sent to it
    await Assert.That(adminClient.TopicExistsCalls).Contains("test-topic");
    await Assert.That(adminClient.CreatedTopics).Contains("test-topic");
    await Assert.That(client.CreatedSenderTopics).IsEquivalentTo(["test-topic"]);
    await Assert.That(client.LastSender!.Sent).Count().IsEqualTo(1);
  }

  /// <summary>
  /// When a topic already exists, PublishAsync should skip topic creation.
  /// </summary>
  [Test]
  public async Task PublishAsync_WithAdminClient_TopicAlreadyExists_SkipsCreationAsync() {
    // Arrange
    var adminClient = new TestableAdminClient {
      ExistingTopics = { "test-topic" }
    };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var envelope = _createTestEnvelope();
    var destination = new TransportDestination("test-topic");

    // Act
    await transport.PublishAsync(envelope, destination);

    // Assert - TopicExistsAsync was called but CreateTopicAsync was not, and the message was sent
    await Assert.That(adminClient.TopicExistsCalls).Contains("test-topic");
    await Assert.That(adminClient.CreatedTopics).IsEmpty();
    await Assert.That(client.LastSender!.Sent).Count().IsEqualTo(1);
  }

  /// <summary>
  /// When topic creation throws a 409 conflict (race condition with another instance),
  /// the transport should handle it gracefully and continue.
  /// </summary>
  [Test]
  public async Task PublishAsync_WithAdminClient_RaceCondition_HandlesGracefullyAsync() {
    // Arrange
    var adminClient = new TestableAdminClient {
      SimulateRaceConditionForTopic = "test-topic"
    };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var envelope = _createTestEnvelope();
    var destination = new TransportDestination("test-topic");

    // Act - does not throw: the 409 is caught and swallowed
    await transport.PublishAsync(envelope, destination);

    // Assert - TopicExistsAsync was called, CreateTopicAsync was attempted (threw 409), and the send went ahead
    await Assert.That(adminClient.TopicExistsCalls).Contains("test-topic");
    // CreatedTopics is empty because the 409 threw before adding to the list
    await Assert.That(adminClient.CreatedTopics).IsEmpty();
    await Assert.That(client.LastSender!.Sent).Count().IsEqualTo(1);
  }

  /// <summary>
  /// Azure Service Bus Standard tier enforces a 256 KB per-message ceiling
  /// (envelope+body+headers). Surfacing this on ITransport lets size-aware
  /// strategies (composite events, body offload) decide pre-flight whether a
  /// message fits the wire or needs to be sent via claim-check pattern.
  /// </summary>
  /// <remarks>
  /// 256 KB matches the documented Standard tier max — Premium tier supports
  /// up to 100 MB, but we ship the conservative Standard default. Consumers
  /// who run Premium can override at the options layer in a follow-up; the
  /// transport-default ceiling is the safe one to start from.
  /// </remarks>
  [Test]
  public async Task MaxMessageSizeBytes_Returns256KB_StandardTierCeilingAsync() {
    var transport = _createTransport();

    var max = transport.MaxMessageSizeBytes;

    await Assert.That(max).IsEqualTo(256L * 1024L)
      .Because("Azure Service Bus Standard tier enforces 256 KB max message size (including envelope headers). Offload strategies set their threshold BELOW this to leave headroom for envelope metadata.");
  }

  // ========================================
  // HELPERS
  // ========================================

  private static AzureServiceBusTransport _createTransport(
    TestableAdminClient? adminClient = null,
    AzureServiceBusOptions? options = null,
    RaisableServiceBusClient? client = null) {
    client ??= new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var jsonOptions = new JsonSerializerOptions {
      TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
    options ??= new AzureServiceBusOptions {
      AutoProvisionInfrastructure = true
    };
    var logger = LoggerFactory
      .Create(builder => builder.SetMinimumLevel(LogLevel.Debug))
      .CreateLogger<AzureServiceBusTransport>();

    return new AzureServiceBusTransport(
      client,
      jsonOptions,
      options,
      logger,
      adminClient
    );
  }

  private static MessageEnvelope<TestMessage> _createTestEnvelope() {
    return new MessageEnvelope<TestMessage> {
      MessageId = MessageId.New(),
      Payload = new TestMessage("unit-test-content"),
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
  }

  // ========================================
  // SESSION OPTIONS TESTS
  // ========================================

  [Test]
  public async Task EnableSessions_DefaultsToTrueAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.EnableSessions).IsTrue()
      .Because("FIFO ordering should work out of the box — no configuration required");
  }

  [Test]
  public async Task MaxConcurrentSessions_DefaultsTo200Async() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.MaxConcurrentSessions).IsEqualTo(200)
      .Because("Parity with MaxConcurrentCalls. Consumer is now a pure delivery pipe (flushing architecture) so per-session DB pressure that motivated the earlier 16 cap no longer applies. Fan-out workloads (one event per stream × many streams) need high session parallelism because each session carries only one message and session-open overhead dominates.");
  }

  [Test]
  public async Task PrefetchCount_DefaultsTo50Async() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.PrefetchCount).IsEqualTo(50)
      .Because("Fan-out tuning: MaxConcurrentSessions=200 × PrefetchCount=50 bounds buffered messages to 10,000 per consumer. Most fan-out sessions have only 1 message so prefetch beyond ~10 adds no throughput but multiplies memory/lock risk on crash recovery.");
  }

  [Test]
  public async Task SessionIdleTimeout_DefaultsToSixtySecondsAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.SessionIdleTimeout).IsEqualTo(TimeSpan.FromSeconds(60))
      .Because("A waiting AcceptNextSession is push-completed by the broker the moment a message arrives, so a long idle timeout adds NO pickup latency — it only removes empty re-accept churn. A short timeout makes every idle concurrency slot spin accept cycles (MaxConcurrentSessions / SessionIdleTimeout ops/sec per subscription, per instance); at the old 1s default a modest fleet saturated an ASB Standard namespace's shared request quota AT IDLE, starving keepalives and session locks until live traffic redelivered indefinitely. 60s matches the Azure SDK default and bounds idle churn at 200/60 ≈ 3.3 ops/sec per subscription.");
  }

  [Test]
  public async Task EnableAdaptiveAcceptors_DefaultsToTrueAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.EnableAdaptiveAcceptors).IsTrue()
      .Because("the spec's stated intent replaces the standing acceptor army: session acceptors scale with observed demand and the idle cost of the receive machinery trends to zero by construction");
  }

  [Test]
  public async Task AcceptorFloor_DefaultsToFourAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.AcceptorFloor).IsEqualTo(4)
      .Because("a small always-on acceptor pool keeps first-message pickup instant while costing ≈0.07 idle ops/sec per subscription at the 60s idle timeout");
  }

  [Test]
  public async Task AcceptorEvaluationInterval_DefaultsToThirtySecondsAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.AcceptorEvaluationInterval).IsEqualTo(TimeSpan.FromSeconds(30))
      .Because("one growth/decay decision per half-minute reacts to a fan-out burst within one window without thrashing UpdateConcurrency on every session event");
  }

  [Test]
  public async Task AcceptorShrinkHoldTime_DefaultsToFiveMinutesAsync() {
    var options = new AzureServiceBusOptions();

    await Assert.That(options.AcceptorShrinkHoldTime).IsEqualTo(TimeSpan.FromMinutes(5))
      .Because("a pool held through a short lull between bursts skips the shrink, and with it the receivers every shrink orphans (#2654)");
  }

  [Test]
  public async Task AcceptorOrphanBudget_DefaultsToFiveHundredAsync() {
    var options = new AzureServiceBusOptions();

    await Assert.That(options.AcceptorOrphanBudget).IsEqualTo(500)
      .Because("about 0.6 MB of orphaned receivers per processor bounds the leak while recycling only after several full descents (#2654)");
  }

  [Test]
  public async Task EnableOpsRateSelfCheck_DefaultsToTrueAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.EnableOpsRateSelfCheck).IsTrue()
      .Because("the idle ops-rate failure mode is invisible to message metrics and logs nothing when healthy — the self-check must be on by default to be worth anything");
  }

  [Test]
  public async Task OpsRateWarningThreshold_DefaultsTo100Async() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.OpsRateWarningThresholdPerSecond).IsEqualTo(100d)
      .Because("an ASB Standard namespace shares ~1,000 ops/sec across the whole fleet; one instance projecting >100 ops/sec of idle churn burns over a tenth of it doing nothing");
  }

  [Test]
  public async Task PublishMaxConcurrency_DefaultsTo200Async() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.PublishMaxConcurrency).IsEqualTo(200)
      .Because("Matches MaxConcurrentSessions for producer/consumer parity. Fan-out of 7,894 unique StreamIds / 200 parallel batches = 40 sequential publish cycles (~10s at 250ms/cycle). The previous hardcoded 8 produced 987 cycles (~4 minutes) which was the dominant ASB cloud bottleneck.");
  }

  [Test]
  public async Task EnableReceiveLivenessWatchdog_DefaultsToTrueAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.EnableReceiveLivenessWatchdog).IsTrue()
      .Because("a silently-dropped receiver link strands messages with zero errors logged — detection must work out of the box");
  }

  [Test]
  public async Task ReceiveLivenessProbeInterval_DefaultsToSixtySecondsAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.ReceiveLivenessProbeInterval).IsEqualTo(TimeSpan.FromSeconds(60))
      .Because("one admin-plane sweep per minute is cheap and bounds detection latency to interval + threshold");
  }

  [Test]
  public async Task ReceiveLivenessSilenceThreshold_DefaultsToFiveMinutesAsync() {
    // Arrange & Act
    var options = new AzureServiceBusOptions();

    // Assert
    await Assert.That(options.ReceiveLivenessSilenceThreshold).IsEqualTo(TimeSpan.FromMinutes(5))
      .Because("long enough that slow-but-alive consumers never false-trigger, short enough that a stalled service recovers within minutes instead of waiting for a human to restart it");
  }

  [Test]
  public async Task ReceiveLivenessStallConfirmation_DefaultsToTheLongestHoldAsync() {
    var options = new AzureServiceBusOptions();

    await Assert.That(options.ReceiveLivenessStallConfirmation.HasValue).IsFalse()
      .Because("unset, it follows the lock settings, so raising those never makes a held message look stuck");
    await Assert.That(ReceiveLivenessWatchdog.StallConfirmation(options)).IsEqualTo(TimeSpan.FromMinutes(10))
      .Because("five minutes of renewal and the five minutes the last renewal lasts");
  }

  [Test]
  public async Task ReceiveLivenessBusyCheckInterval_DefaultsToFiveMinutesAsync() {
    var options = new AzureServiceBusOptions();

    await Assert.That(options.ReceiveLivenessBusyCheckInterval).IsEqualTo(TimeSpan.FromMinutes(5))
      .Because("a receiving subscription is then read as often as an idle one, and a stuck message on it is found as soon");
  }

  [Test]
  public async Task ReceiveLivenessMaxRecoveryDelay_DefaultsToOneHourAsync() {
    await Assert.That(new AzureServiceBusOptions().ReceiveLivenessMaxRecoveryDelay).IsEqualTo(TimeSpan.FromHours(1))
      .Because("a recovery that keeps not helping must not go on interrupting a working subscription");
  }

  [Test]
  public async Task ReceiveLivenessRecoverySpread_DefaultsToTwoMinutesAsync() {
    await Assert.That(new AzureServiceBusOptions().ReceiveLivenessRecoverySpread).IsEqualTo(TimeSpan.FromMinutes(2))
      .Because("two sweeps let one instance's recovery show before the next instance acts");
  }

  [Test]
  public async Task Capabilities_WithoutEnableSessions_ExcludesOrderedAsync() {
    // Arrange
    var options = new AzureServiceBusOptions { EnableSessions = false };
    var transport = _createTransport(options: options);

    // Act
    var capabilities = transport.Capabilities;

    // Assert
    await Assert.That((capabilities & TransportCapabilities.Ordered) != 0).IsFalse()
      .Because("Ordered should only be claimed when sessions are enabled — otherwise it's a lie");
    await Assert.That((capabilities & TransportCapabilities.PublishSubscribe) != 0).IsTrue();
    await Assert.That((capabilities & TransportCapabilities.Reliable) != 0).IsTrue();
    await Assert.That((capabilities & TransportCapabilities.BulkPublish) != 0).IsTrue();
  }

  [Test]
  public async Task Capabilities_WithEnableSessions_IncludesOrderedAsync() {
    // Arrange
    var options = new AzureServiceBusOptions { EnableSessions = true };
    var transport = _createTransport(options: options);

    // Act
    var capabilities = transport.Capabilities;

    // Assert
    await Assert.That((capabilities & TransportCapabilities.Ordered) != 0).IsTrue()
      .Because("Ordered should be claimed when sessions are enabled");
    await Assert.That((capabilities & TransportCapabilities.PublishSubscribe) != 0).IsTrue();
    await Assert.That((capabilities & TransportCapabilities.Reliable) != 0).IsTrue();
    await Assert.That((capabilities & TransportCapabilities.BulkPublish) != 0).IsTrue();
  }

  // ========================================
  // PUBLISH WITH STREAMID (FIFO) TESTS
  // ========================================

  /// <summary>
  /// PublishAsync with StreamId in destination metadata exercises the SessionId code path.
  /// The message is created with SessionId set from the metadata before the send (which fails
  /// because there's no real broker). Verifies the code path executes without error.
  /// </summary>
  [Test]
  public async Task PublishAsync_WithStreamIdInMetadata_SetsSessionIdWithoutErrorAsync() {
    var adminClient = new TestableAdminClient { ExistingTopics = { "fifo-topic" } };
    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = true,
      EnableSessions = true
    };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, options, client);
    await transport.InitializeAsync();

    var envelope = _createTestEnvelope();
    var streamId = Guid.NewGuid();
    var metadata = new Dictionary<string, System.Text.Json.JsonElement> {
      ["StreamId"] = System.Text.Json.JsonElement.Parse($"\"{streamId}\"")
    };
    var destination = new TransportDestination("fifo-topic") { Metadata = metadata };

    await transport.PublishAsync(envelope, destination);

    await Assert.That(adminClient.TopicExistsCalls).Contains("fifo-topic");
    await Assert.That(client.LastSender!.Sent.Single().SessionId).IsEqualTo(AsbSessionKey.For(streamId, envelope.MessageId.Value))
      .Because("the stream is the session, so the stream's messages are delivered in order");
  }

  /// <summary>
  /// PublishAsync with empty StreamId in metadata should not crash.
  /// </summary>
  [Test]
  public async Task PublishAsync_WithEmptyStreamIdInMetadata_HandlesGracefullyAsync() {
    var adminClient = new TestableAdminClient { ExistingTopics = { "fifo-topic" } };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var envelope = _createTestEnvelope();
    var metadata = new Dictionary<string, System.Text.Json.JsonElement> {
      ["StreamId"] = System.Text.Json.JsonElement.Parse("\"\"")
    };
    var destination = new TransportDestination("fifo-topic") { Metadata = metadata };

    await transport.PublishAsync(envelope, destination);

    await Assert.That(adminClient.TopicExistsCalls).Contains("fifo-topic");
    await Assert.That(client.LastSender!.Sent.Single().SessionId).IsEqualTo(AsbSessionKey.For(null, envelope.MessageId.Value))
      .Because("an empty stream id is no stream, so the message takes the streamless session key");
  }

  /// <summary>
  /// PublishAsync without StreamId metadata still works (non-FIFO path).
  /// </summary>
  [Test]
  public async Task PublishAsync_WithoutStreamIdMetadata_SkipsSessionIdAsync() {
    var adminClient = new TestableAdminClient { ExistingTopics = { "regular-topic" } };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var envelope = _createTestEnvelope();
    var destination = new TransportDestination("regular-topic") { Metadata = null };

    await transport.PublishAsync(envelope, destination);

    await Assert.That(adminClient.TopicExistsCalls).Contains("regular-topic");
    await Assert.That(client.LastSender!.Sent.Single().SessionId).IsEqualTo(AsbSessionKey.For(null, envelope.MessageId.Value));
  }

  // ========================================
  // PUBLISH BATCH WITH STREAMID TESTS
  // ========================================

  /// <summary>
  /// PublishBatchAsync with items having different StreamIds exercises the grouping code path.
  /// Each stream group gets its own batch. The send fails (no broker), but the batch creation
  /// and grouping logic is fully exercised.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_WithDifferentStreamIds_GroupsByStreamAsync() {
    var adminClient = new TestableAdminClient { ExistingTopics = { "batch-topic" } };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var stream1 = Guid.NewGuid();
    var stream2 = Guid.NewGuid();
    var items = new List<BulkPublishItem> {
      _createBulkPublishItem(streamId: stream1),
      _createBulkPublishItem(streamId: stream2),
      _createBulkPublishItem(streamId: stream1),
    };
    var destination = new TransportDestination("batch-topic");

    var results = await transport.PublishBatchAsync(items, destination);

    await Assert.That(adminClient.TopicExistsCalls).Contains("batch-topic");
    await Assert.That(results.Count(r => r.Success)).IsEqualTo(3);
    await Assert.That(client.LastSender!.SentBatchCounts.Order()).IsEquivalentTo([1, 2])
      .Because("each stream gets a batch of its own: stream1's two messages, stream2's one");
    await _assertEveryBatchIsOneSessionAsync(client);
  }

  /// <summary>
  /// PublishBatchAsync with null StreamIds groups them together (no session).
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_WithNullStreamIds_GroupsTogetherAsync() {
    var adminClient = new TestableAdminClient { ExistingTopics = { "batch-topic" } };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var items = new List<BulkPublishItem> {
      _createBulkPublishItem(streamId: null),
      _createBulkPublishItem(streamId: null),
    };
    var destination = new TransportDestination("batch-topic");

    var results = await transport.PublishBatchAsync(items, destination);

    await Assert.That(adminClient.TopicExistsCalls).Contains("batch-topic");
    await Assert.That(results.Count(r => r.Success)).IsEqualTo(2);
    await Assert.That(client.LastSender!.SentBatchCounts.Sum()).IsEqualTo(2);
    await _assertEveryBatchIsOneSessionAsync(client);
  }

  /// <summary>
  /// PublishBatchAsync with mixed null and non-null StreamIds exercises both paths.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_WithMixedStreamIds_HandlesCorrectlyAsync() {
    var adminClient = new TestableAdminClient { ExistingTopics = { "batch-topic" } };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE);
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var stream1 = Guid.NewGuid();
    var items = new List<BulkPublishItem> {
      _createBulkPublishItem(streamId: stream1),
      _createBulkPublishItem(streamId: null),
      _createBulkPublishItem(streamId: stream1),
    };
    var destination = new TransportDestination("batch-topic");

    var results = await transport.PublishBatchAsync(items, destination);

    await Assert.That(adminClient.TopicExistsCalls).Contains("batch-topic");
    await Assert.That(results.Count(r => r.Success)).IsEqualTo(3);
    await Assert.That(client.LastSender!.SentBatchCounts.Order()).IsEquivalentTo([1, 2])
      .Because("the stream's two messages share a batch; the streamless one has its own");
    await _assertEveryBatchIsOneSessionAsync(client);
  }

  /// <summary>
  /// PublishBatchAsync records failure results when the send fails (no broker).
  /// This exercises _sendAndRecordBatchAsync error path.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_WhenSendFails_RecordsFailureResultsAsync() {
    var adminClient = new TestableAdminClient { ExistingTopics = { "fail-topic" } };
    var client = new RaisableServiceBusClient(EMULATOR_NAMESPACE) {
      SendBatchException = new ServiceBusException("broker unreachable", ServiceBusFailureReason.ServiceCommunicationProblem)
    };
    var transport = _createTransport(adminClient, client: client);
    await transport.InitializeAsync();

    var items = new List<BulkPublishItem> {
      _createBulkPublishItem(streamId: null),
      _createBulkPublishItem(streamId: null),
    };
    var destination = new TransportDestination("fail-topic");

    var results = await transport.PublishBatchAsync(items, destination);

    await Assert.That(results).Count().IsEqualTo(2);
    await Assert.That(results.All(r => !r.Success)).IsTrue()
      .Because("a failed batch send fails every item in it, so the outbox retries them");
    await Assert.That(results.All(r => r.Error!.Contains("broker unreachable", StringComparison.Ordinal))).IsTrue();
    await Assert.That(results.Select(r => r.MessageId)).IsEquivalentTo(items.Select(i => i.MessageId));
  }

  /// <summary>Every sent batch carries one session id: the broker rejects a batch that mixes them.</summary>
  private static async Task _assertEveryBatchIsOneSessionAsync(RaisableServiceBusClient client) {
    foreach (var store in client.LastSender!.BatchStores.Where(store => store.Count > 0)) {
      await Assert.That(store.Select(message => message.SessionId).Distinct().Count()).IsEqualTo(1);
    }
  }

  // ========================================
  // SUBSCRIBE WITH SESSIONS TESTS
  // ========================================

  /// <summary>
  /// SubscribeAsync with EnableSessions=true takes the session branch. What this pins is the branch's one durable
  /// side effect on the management plane:
  /// the admin-plane migration that gives the session processor a subscription it can actually
  /// attach to.
  /// </summary>
  [Test]
  public async Task SubscribeAsync_WithEnableSessions_CreatesSessionProcessorAsync() {
    var adminClient = new TestableAdminClient {
      ExistingTopics = { "session-topic" }
    };
    // A subscription that already exists and does NOT require sessions — the shape left behind by
    // any deployment that ran before EnableSessions was turned on.
    adminClient.ExistingSubscriptions.Add(("session-topic", "test-sub"));

    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = true,
      EnableSessions = true,
      DefaultSubscriptionName = "test-sub",
      EnableAdaptiveAcceptors = false,
      EnableReceiveLivenessWatchdog = false,
    };
    await using var transport = _createTransport(adminClient, options);
    await transport.InitializeAsync();

    var destination = new TransportDestination("session-topic") { RoutingKey = "test-sub" };

    using var subscription = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, destination);

    // ASB will not toggle RequiresSession in place, so the only way to reach a session-capable
    // subscription is delete-and-recreate. Skip it and the session processor attaches to a
    // sessionless subscription: the receive side comes up looking healthy and takes delivery of
    // nothing, indefinitely, with no error anywhere to explain the silence.
    await Assert.That(adminClient.SessionShapeCreations.Any(
        c => c is { Topic: "session-topic", Subscription: "test-sub", RequiresSession: true })).IsTrue()
      .Because("a session processor on a sessionless subscription receives nothing and says nothing");
    await Assert.That(adminClient.DeletedSubscriptions).Contains(("session-topic", "test-sub"))
      .Because("the recreate is only reachable through the delete — RequiresSession is immutable");
  }

  /// <summary>
  /// SubscribeAsync without EnableSessions uses the standard processor path, whose observable
  /// obligation is the mirror image: leave the existing subscription's shape alone.
  /// </summary>
  [Test]
  public async Task SubscribeAsync_WithoutEnableSessions_CreatesStandardProcessorAsync() {
    var adminClient = new TestableAdminClient {
      ExistingTopics = { "standard-topic" }
    };
    adminClient.ExistingSubscriptions.Add(("standard-topic", "test-sub"));

    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = true,
      EnableSessions = false,
      DefaultSubscriptionName = "test-sub",
      EnableAdaptiveAcceptors = false,
      EnableReceiveLivenessWatchdog = false,
    };
    await using var transport = _createTransport(adminClient, options);
    await transport.InitializeAsync();

    var destination = new TransportDestination("standard-topic") { RoutingKey = "test-sub" };

    using var subscription = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, destination);

    // The standard path must not touch the entity. Deleting a live subscription discards every
    // message sitting in it and every message published while it is gone — a data-loss migration
    // performed on a subscriber that only ever asked for a plain processor.
    await Assert.That(adminClient.DeletedSubscriptions).IsEmpty()
      .Because("deleting a live subscription drops its backlog; nothing about a standard processor "
             + "justifies that");
    await Assert.That(adminClient.SessionShapeCreations).IsEmpty()
      .Because("an existing subscription needs no reshaping when sessions are off");
  }

  /// <summary>
  /// Creating a subscription without sessions passes MaxDeliveryAttempts as MaxDeliveryCount.
  /// </summary>
  [Test]
  public async Task SubscribeAsync_CreatesSubscription_WithMaxDeliveryCountFromOptionsAsync() {
    var adminClient = new TestableAdminClient {
      ExistingTopics = { "delivery-topic" }
    };

    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = true,
      EnableSessions = false,
      MaxDeliveryAttempts = 25,
      DefaultSubscriptionName = "test-sub",
      EnableAdaptiveAcceptors = false,
      EnableReceiveLivenessWatchdog = false,
    };
    await using var transport = _createTransport(adminClient, options);
    await transport.InitializeAsync();

    var destination = new TransportDestination("delivery-topic") { RoutingKey = "test-sub" };

    using var subscription = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, destination);

    await Assert.That(adminClient.LastMaxDeliveryCount).IsEqualTo(25);
  }

  /// <summary>
  /// Creating a session subscription passes MaxDeliveryAttempts as MaxDeliveryCount.
  /// </summary>
  [Test]
  public async Task SubscribeAsync_WithSessions_CreatesSubscription_WithMaxDeliveryCountFromOptionsAsync() {
    var adminClient = new TestableAdminClient {
      ExistingTopics = { "session-delivery-topic" }
    };

    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = true,
      EnableSessions = true,
      MaxDeliveryAttempts = 42,
      DefaultSubscriptionName = "test-sub",
      EnableAdaptiveAcceptors = false,
      EnableReceiveLivenessWatchdog = false,
    };
    await using var transport = _createTransport(adminClient, options);
    await transport.InitializeAsync();

    var destination = new TransportDestination("session-delivery-topic") { RoutingKey = "test-sub" };

    using var subscription = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, destination);

    await Assert.That(adminClient.LastMaxDeliveryCount).IsEqualTo(42);
  }

  /// <summary>
  /// Default MaxDeliveryAttempts (10) is passed to subscription creation.
  /// </summary>
  [Test]
  public async Task SubscribeAsync_DefaultOptions_PassesMaxDeliveryCount10Async() {
    var adminClient = new TestableAdminClient {
      ExistingTopics = { "default-delivery-topic" }
    };

    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = true,
      DefaultSubscriptionName = "test-sub",
      EnableAdaptiveAcceptors = false,
      EnableReceiveLivenessWatchdog = false,
    };
    await using var transport = _createTransport(adminClient, options);
    await transport.InitializeAsync();

    var destination = new TransportDestination("default-delivery-topic") { RoutingKey = "test-sub" };

    using var subscription = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, destination);

    await Assert.That(adminClient.LastMaxDeliveryCount).IsEqualTo(10);
  }

  // ========================================
  // HELPERS
  // ========================================

  private static BulkPublishItem _createBulkPublishItem(Guid? streamId = null) {
    var envelope = _createTestEnvelope();
    return new BulkPublishItem {
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<TestMessage>).AssemblyQualifiedName,
      MessageId = envelope.MessageId.Value,
      RoutingKey = null,
      StreamId = streamId
    };
  }

  // ========================================
  // TEST DOUBLES
  // ========================================

  /// <summary>
  /// Testable admin client that tracks calls for assertion and can simulate race conditions.
  /// </summary>
  private sealed class TestableAdminClient : IServiceBusAdminClient {
    public List<string> CreatedTopics { get; } = [];
    public List<string> TopicExistsCalls { get; } = [];
    public HashSet<string> ExistingTopics { get; } = [];
    public HashSet<(string Topic, string Subscription)> ExistingSubscriptions { get; } = [];
    public string? SimulateRaceConditionForTopic { get; init; }

    public Task<bool> TopicExistsAsync(string topicName, CancellationToken cancellationToken = default) {
      TopicExistsCalls.Add(topicName);
      return Task.FromResult(ExistingTopics.Contains(topicName));
    }

    public Task CreateTopicAsync(string topicName, CancellationToken cancellationToken = default) {
      if (topicName == SimulateRaceConditionForTopic) {
        throw new RequestFailedException(409, "Topic already exists", "Conflict", null);
      }

      CreatedTopics.Add(topicName);
      return Task.CompletedTask;
    }

    public Task<NamespaceProperties> GetNamespacePropertiesAsync(CancellationToken cancellationToken = default) {
      throw new NotImplementedException();
    }

    public Task<bool> SubscriptionExistsAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
      return Task.FromResult(ExistingSubscriptions.Contains((topicName, subscriptionName)));
    }

    public int? LastMaxDeliveryCount { get; private set; }

    public Task CreateSubscriptionAsync(string topicName, string subscriptionName, int maxDeliveryCount, TimeSpan lockDuration, CancellationToken cancellationToken = default) {
      ExistingSubscriptions.Add((topicName, subscriptionName));
      LastMaxDeliveryCount = maxDeliveryCount;
      return Task.CompletedTask;
    }

    public Task CreateSubscriptionAsync(string topicName, string subscriptionName, bool requiresSession, int maxDeliveryCount, TimeSpan lockDuration, CancellationToken cancellationToken = default) {
      ExistingSubscriptions.Add((topicName, subscriptionName));
      LastMaxDeliveryCount = maxDeliveryCount;
      SessionShapeCreations.Add((topicName, subscriptionName, requiresSession));
      return Task.CompletedTask;
    }

    /// <summary>Every session-aware create, with the RequiresSession flag it was asked for.</summary>
    public List<(string Topic, string Subscription, bool RequiresSession)> SessionShapeCreations { get; } = [];

    /// <summary>Subscriptions deleted — the destructive half of the session migration.</summary>
    public List<(string Topic, string Subscription)> DeletedSubscriptions { get; } = [];

    public Task UpdateSubscriptionLockDurationAsync(string topicName, string subscriptionName, TimeSpan lockDuration, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;



    public Task<SubscriptionProperties> GetSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
      // SubscriptionProperties has no public constructor — create via CreateSubscriptionOptions internal conversion
      var requiresSession = SessionRequiredSubscriptions.Contains((topicName, subscriptionName));
      var options = new CreateSubscriptionOptions(topicName, subscriptionName) { RequiresSession = requiresSession };
      // The SDK's model factory builds the properties a real namespace would return
      var props = ServiceBusModelFactory.SubscriptionProperties(
        topicName, subscriptionName,
        lockDuration: options.LockDuration,
        requiresSession: options.RequiresSession,
        defaultMessageTimeToLive: options.DefaultMessageTimeToLive,
        autoDeleteOnIdle: options.AutoDeleteOnIdle,
        deadLetteringOnMessageExpiration: options.DeadLetteringOnMessageExpiration,
        maxDeliveryCount: options.MaxDeliveryCount,
        enableBatchedOperations: options.EnableBatchedOperations,
        status: options.Status,
        userMetadata: options.UserMetadata ?? string.Empty);
      return Task.FromResult(props);
    }

    /// <summary>
    /// Set of subscriptions that have RequiresSession=true.
    /// </summary>
    public HashSet<(string Topic, string Subscription)> SessionRequiredSubscriptions { get; } = [];

    public Task DeleteSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
      ExistingSubscriptions.Remove((topicName, subscriptionName));
      DeletedSubscriptions.Add((topicName, subscriptionName));
      return Task.CompletedTask;
    }

    public Task<long> GetSubscriptionActiveMessageCountAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) =>
      Task.FromResult(0L);

    public IAsyncEnumerable<RuleProperties> GetRulesAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
      return AsyncEnumerable.Empty<RuleProperties>();
    }

    public Task DeleteRuleAsync(string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default) {
      return Task.CompletedTask;
    }

    public Task CreateRuleAsync(string topicName, string subscriptionName, CreateRuleOptions options, CancellationToken cancellationToken = default) {
      return Task.CompletedTask;
    }
  }
}
