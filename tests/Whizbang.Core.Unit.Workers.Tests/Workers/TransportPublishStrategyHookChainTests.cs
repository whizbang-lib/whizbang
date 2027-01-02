// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Offloads;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Locks the TransportPublishStrategy's post-serialize hook chain integration:
/// the strategy serializes once, runs the chain, stamps whizbang.body-size on
/// destination metadata, validates against the transport ceiling, and hands
/// the result to the transport via the preSerializedBytes hint — no
/// double-serialize, size known pre-flight, oversized messages fail with a
/// clear reason code.
/// </summary>
/// <docs>fundamentals/work-coordinator/transport-publish-strategy</docs>
public class TransportPublishStrategyHookChainTests {

  [Test]
  public async Task PublishAsync_NoHookChain_SkipsPreSerializeFastPathAsync() {
    var transport = new CaptureTransport(maxMessageSizeBytes: null);
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new AlwaysReadyReadinessCheck(),
      inboxTopic: "test-inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: NullCommandInboxAddressResolver.Instance,
      postSerializeHookChain: null,
      // no chain
      jsonOptions: null);

    var result = await strategy.PublishAsync(_buildWork(), CancellationToken.None);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPreSerializedBytes).IsNull()
      .Because("No chain + no jsonOptions → strategy skips serialization entirely; transport publishes from the live envelope object. Preserves the existing fast path.");
  }

  [Test]
  public async Task PublishAsync_EmptyChainAndNoTransportCeiling_SkipsPreSerializeAsync() {
    var transport = new CaptureTransport(maxMessageSizeBytes: null);
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new AlwaysReadyReadinessCheck(),
      inboxTopic: "test-inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: NullCommandInboxAddressResolver.Instance,
      postSerializeHookChain: new PostSerializeHookChain([]),
      // empty
      jsonOptions: _buildJsonOptions());

    var result = await strategy.PublishAsync(_buildWork(), CancellationToken.None);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPreSerializedBytes).IsNull()
      .Because("Empty chain + null transport ceiling → nothing needs the size; strategy skips the serialize-for-measurement step.");
  }

  [Test]
  public async Task PublishAsync_TransportHasCeiling_AlwaysSerializesAndStampsBodySizeAsync() {
    var transport = new CaptureTransport(maxMessageSizeBytes: 256 * 1024);
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new AlwaysReadyReadinessCheck(),
      inboxTopic: "test-inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: NullCommandInboxAddressResolver.Instance,
      postSerializeHookChain: new PostSerializeHookChain([]),
      jsonOptions: _buildJsonOptions());

    var result = await strategy.PublishAsync(_buildWork(), CancellationToken.None);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPreSerializedBytes.HasValue).IsTrue()
      .Because("Transport reports a ceiling — strategy MUST serialize to know the size and validate pre-flight.");
    await Assert.That(transport.LastDestination!.Metadata).IsNotNull();
    await Assert.That(transport.LastDestination!.Metadata!.ContainsKey(TransportPublishStrategy.BODY_SIZE_METADATA_KEY)).IsTrue();
    var size = transport.LastDestination.Metadata[TransportPublishStrategy.BODY_SIZE_METADATA_KEY].GetInt32();
    await Assert.That(size).IsEqualTo(transport.LastPreSerializedBytes!.Value.Length)
      .Because("whizbang.body-size MUST match the actual bytes the transport receives — observability tools and future hooks rely on this invariant.");
  }

  [Test]
  public async Task PublishAsync_OversizedAndNoOffload_FailsWithMessageBodyTooLargeAsync() {
    // Set the transport ceiling tiny so the envelope's serialized form exceeds it.
    var transport = new CaptureTransport(maxMessageSizeBytes: 10);
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new AlwaysReadyReadinessCheck(),
      inboxTopic: "test-inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: NullCommandInboxAddressResolver.Instance,
      postSerializeHookChain: new PostSerializeHookChain([]),
      jsonOptions: _buildJsonOptions());

    var result = await strategy.PublishAsync(_buildWork(), CancellationToken.None);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.Reason).IsEqualTo(MessageFailureReason.MessageBodyTooLarge)
      .Because("Pre-flight: size > ceiling AND no hook substituted the body — fail with a typed reason code so dashboards distinguish 'too big' from generic transport failures.");
    await Assert.That(result.Error).IsNotNull();
    await Assert.That(result.Error).Contains("AddWhizbangBodyOffload")
      .Because("Error message points operators at the remediation knob (register offload, raise tier, or trim payload).");
    await Assert.That(transport.PublishCallCount).IsEqualTo(0)
      .Because("Strategy MUST NOT hand oversized payloads to the transport — that's what we're protecting against.");
  }

  // ============================================================
  // PublishBatchAsync (bulk path)
  // ============================================================

  [Test]
  public async Task PublishBatchAsync_PerItemChainRunsAndStampsPerItemBodySizeAsync() {
    var transport = new CaptureTransport(maxMessageSizeBytes: 256 * 1024);
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new AlwaysReadyReadinessCheck(),
      inboxTopic: "test-inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: NullCommandInboxAddressResolver.Instance,
      postSerializeHookChain: new PostSerializeHookChain([]),
      jsonOptions: _buildJsonOptions());

    var work1 = _buildWork();
    var work2 = _buildWork();

    var results = await strategy.PublishBatchAsync([work1, work2], CancellationToken.None);

    await Assert.That(results.Count).IsEqualTo(2);
    await Assert.That(results.All(r => r.Success)).IsTrue();
    await Assert.That(transport.LastBulkItems).IsNotNull();
    await Assert.That(transport.LastBulkItems!.Count).IsEqualTo(2);
    await Assert.That(transport.LastBulkItems.All(i => i.PreSerializedBytes is not null)).IsTrue()
      .Because("Every item in the batch MUST carry its own pre-serialized bytes — the bulk path is JIT-after-serialize per item, identical contract to single-publish.");
    await Assert.That(transport.LastBulkItems.All(i => i.PerItemMetadata?.ContainsKey(TransportPublishStrategy.BODY_SIZE_METADATA_KEY) == true)).IsTrue()
      .Because("Per-item whizbang.body-size is the load-bearing observability signal — bulk path MUST stamp it just like single publish.");
  }

  [Test]
  public async Task PublishBatchAsync_OversizedItem_FailsOnlyThatItemAsync() {
    // Set a tiny ceiling and feed two items — both will exceed.
    var transport = new CaptureTransport(maxMessageSizeBytes: 10);
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new AlwaysReadyReadinessCheck(),
      inboxTopic: "test-inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: NullCommandInboxAddressResolver.Instance,
      postSerializeHookChain: new PostSerializeHookChain([]),
      jsonOptions: _buildJsonOptions());

    var works = new[] { _buildWork(), _buildWork() };
    var results = await strategy.PublishBatchAsync(works, CancellationToken.None);

    await Assert.That(results.Count).IsEqualTo(2);
    await Assert.That(results.All(r => r.Reason == MessageFailureReason.MessageBodyTooLarge)).IsTrue();
    await Assert.That(transport.LastBulkItems).IsNull()
      .Because("Every item failed pre-flight; bulk-path MUST skip the transport call entirely when no items remain — preserves the invariant 'oversized payloads NEVER reach the wire'.");
  }

  /// <summary>
  /// A message that cannot be prepared fails alone (#3369). Its exception left the whole call, so messages the broker had
  /// already confirmed were reported as failed with it, and sent again.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_AHookThatFailsForOneItem_FailsOnlyThatItemAsync() {
    var transport = new CaptureTransport(maxMessageSizeBytes: null);
    OutboxWork[] works = [_buildWork(), _buildWork() with { Destination = "other-topic" }, _buildWork() with { Destination = "other-topic" }];
    var strategy = _strategy(transport, new FailingHook(works[1].Envelope));

    var results = (await strategy.PublishBatchAsync(works, CancellationToken.None)).ToDictionary(r => r.MessageId);

    await Assert.That(results).Count().IsEqualTo(3);
    await Assert.That(results[works[0].MessageId].Success).IsTrue().Because("the broker has it");
    await Assert.That(results[works[2].MessageId].Success).IsTrue();
    await Assert.That(results[works[1].MessageId].Success).IsFalse();
    await Assert.That(results[works[1].MessageId].Error).Contains("offload store is down");
    await Assert.That(results[works[1].MessageId].CompletedStatus).IsEqualTo(works[1].Status);
  }

  /// <summary>
  /// The messages behind a failed one on its stream wait for its retry, as they do behind a failed publish (#3469), on
  /// every destination of the call. They get no result: a failure would cost each an attempt. What is ahead of the failed
  /// one, another stream, and a message with no stream go out.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task PublishBatchAsync_AnItemThatCannotBePrepared_HoldsWhatIsBehindItOnItsStreamAsync(bool severalStreamsPerCall) {
    var stream = new Guid(1, 0, 0, new byte[8]);
    var otherStream = new Guid(2, 0, 0, new byte[8]);
    var transport = new CaptureTransport(maxMessageSizeBytes: null) { SeveralStreamsPerCall = severalStreamsPerCall };
    var ahead = _buildWork() with { StreamId = stream };
    var aheadElsewhere = _buildWork() with { StreamId = stream, Destination = "other-topic" };
    var failed = _buildWork() with { StreamId = stream };
    var behind = _buildWork() with { StreamId = stream };
    var behindElsewhere = _buildWork() with { StreamId = stream, Destination = "other-topic" };
    var unrelated = _buildWork() with { StreamId = otherStream };
    var noStream = _buildWork();
    var emptyStream = _buildWork() with { StreamId = Guid.Empty };
    var strategy = _strategy(transport, new FailingHook(failed.Envelope));

    var results = await strategy.PublishBatchAsync(
      [ahead, aheadElsewhere, failed, behind, behindElsewhere, unrelated, noStream, emptyStream], CancellationToken.None);

    Guid[] sent = [ahead.MessageId, aheadElsewhere.MessageId, unrelated.MessageId, noStream.MessageId, emptyStream.MessageId];
    await Assert.That(transport.SentMessageIds).IsEquivalentTo(sent);
    await Assert.That(results.Where(r => r.Success).Select(r => r.MessageId)).IsEquivalentTo(sent);
    await Assert.That(results.Where(r => !r.Success).Select(r => r.MessageId)).IsEquivalentTo([failed.MessageId]);
  }

  /// <summary>
  /// A second failure on the stream, earlier in it but on a later destination, moves the point everything waits behind (#3469).
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_AnEarlierItemAlsoFailsOnALaterDestination_HoldsWhatIsBehindTheEarlierOneAsync() {
    var stream = new Guid(1, 0, 0, new byte[8]);
    var transport = new CaptureTransport(maxMessageSizeBytes: null) { SeveralStreamsPerCall = true };
    var unrelated = _buildWork();
    var earlierFailure = _buildWork() with { StreamId = stream, Destination = "b-topic" };
    var between = _buildWork() with { StreamId = stream, Destination = "b-topic" };
    var laterFailure = _buildWork() with { StreamId = stream };
    var strategy = _strategy(transport, new FailingHook(earlierFailure.Envelope, laterFailure.Envelope));

    var results = await strategy.PublishBatchAsync([unrelated, earlierFailure, between, laterFailure], CancellationToken.None);

    await Assert.That(transport.SentMessageIds).IsEquivalentTo([unrelated.MessageId]);
    await Assert.That(results.Where(r => !r.Success).Select(r => r.MessageId))
      .IsEquivalentTo([earlierFailure.MessageId, laterFailure.MessageId]);
  }

  [Test]
  public async Task PublishBatchAsync_CanceledWhilePreparingAnItem_IsCanceledAsync() {
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();
    var strategy = _strategy(new CaptureTransport(maxMessageSizeBytes: null), new FailingHook());

    await Assert.That(async () => await strategy.PublishBatchAsync([_buildWork()], canceled.Token)).Throws<OperationCanceledException>();
  }

  /// <summary>An item that already failed in preparation is not failed again with its group: each report costs an attempt.</summary>
  [Test]
  public async Task PublishBatchAsync_AFailedItemInAGroupThatFails_IsReportedOnceAsync() {
    var transport = new CaptureTransport(maxMessageSizeBytes: null) { BulkFailure = new InvalidOperationException("broker gone") };
    OutboxWork[] works = [_buildWork(), _buildWork()];
    var strategy = _strategy(transport, new FailingHook(works[0].Envelope));

    var results = await strategy.PublishBatchAsync(works, CancellationToken.None);

    await Assert.That(results.Select(r => r.MessageId).SequenceEqual(works.Select(w => w.MessageId))).IsTrue();
    await Assert.That(results[0].Error).Contains("offload store is down");
    await Assert.That(results[1].Error).Contains("broker gone");
  }

  [Test]
  public async Task PublishAsync_HookReplacesBody_TransportReceivesReplacementAndUpdatedSizeAsync() {
    var transport = new CaptureTransport(maxMessageSizeBytes: null);
    var replacementBytes = "REPLACED_BY_HOOK"u8.ToArray();
    var chain = new PostSerializeHookChain([
      new SubstituteHook(order: 1000, replacement: replacementBytes)
    ]);
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new AlwaysReadyReadinessCheck(),
      inboxTopic: "test-inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: NullCommandInboxAddressResolver.Instance,
      postSerializeHookChain: chain,
      jsonOptions: _buildJsonOptions());

    var result = await strategy.PublishAsync(_buildWork(), CancellationToken.None);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPreSerializedBytes!.Value.ToArray()).IsEquivalentTo(replacementBytes)
      .Because("Hook chain replacement MUST flow through to the transport's preSerializedBytes — this is the whole point of the chain (e.g., body-offload claim envelope substitution).");
    await Assert.That(transport.LastDestination!.Metadata![TransportPublishStrategy.BODY_SIZE_METADATA_KEY].GetInt32()).IsEqualTo(replacementBytes.Length)
      .Because("whizbang.body-size reflects the FINAL on-wire bytes (post-substitution), not the original — observability stays accurate.");
  }

  // ============================================================
  // Helpers
  // ============================================================

  private static TransportPublishStrategy _strategy(ITransport transport, IPostSerializeHook hook) => new(
    transport: transport,
    readinessCheck: new AlwaysReadyReadinessCheck(),
    inboxTopic: "test-inbox",
    loggerFactory: NullLoggerFactory.Instance,
    namespaceRouting: NullCommandInboxAddressResolver.Instance,
    postSerializeHookChain: new PostSerializeHookChain([hook]),
    jsonOptions: _buildJsonOptions());

  private static System.Text.Json.JsonSerializerOptions _buildJsonOptions() =>
    new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

  private static OutboxWork _buildWork() {
    var envelope = new MessageEnvelope<JsonElement> {
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{\"x\":\"hello\"}"),
      Hops = [
        new MessageHop { Type = HopType.Current, Timestamp = DateTimeOffset.UtcNow, ServiceInstance = ServiceInstanceInfo.Unknown }
      ]
    };
    return new OutboxWork {
      MessageId = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
      MessageType = "MyApp.Events.SomeEvent, MyApp",
      Destination = "test-topic",
      EnvelopeType = envelope.GetType().AssemblyQualifiedName!,
      Envelope = envelope,
      Status = MessageProcessingStatus.Stored,
      Attempts = 0,
    };
  }

  private sealed class CaptureTransport(long? maxMessageSizeBytes) : ITransport {
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe | TransportCapabilities.BulkPublish
      | (SeveralStreamsPerCall ? TransportCapabilities.MultiStreamBatch : TransportCapabilities.None);

    /// <summary>Whether one bulk call may carry several streams.</summary>
    public bool SeveralStreamsPerCall { get; init; }

    public long? MaxMessageSizeBytes { get; } = maxMessageSizeBytes;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public int PublishCallCount { get; private set; }
    public ReadOnlyMemory<byte>? LastPreSerializedBytes { get; private set; }
    public TransportDestination? LastDestination { get; private set; }
    public IMessageEnvelope? LastEnvelope { get; private set; }
    public IReadOnlyList<BulkPublishItem>? LastBulkItems { get; private set; }

    /// <summary>Every message handed to a bulk publish, in order.</summary>
    public List<Guid> SentMessageIds { get; } = [];

    /// <summary>What a bulk publish fails with as a whole; null lets it succeed.</summary>
    public Exception? BulkFailure { get; init; }

    public Task PublishAsync(
        IMessageEnvelope envelope, TransportDestination destination,
        string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null,
        CancellationToken cancellationToken = default) {
      PublishCallCount++;
      LastEnvelope = envelope;
      LastDestination = destination;
      LastPreSerializedBytes = preSerializedBytes;
      return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(
        IReadOnlyList<BulkPublishItem> items, TransportDestination destination,
        CancellationToken cancellationToken = default) {
      LastBulkItems = items;
      SentMessageIds.AddRange(items.Select(i => i.MessageId));
      LastDestination = destination;
      if (BulkFailure is not null) {
        return Task.FromException<IReadOnlyList<BulkPublishItemResult>>(BulkFailure);
      }
      IReadOnlyList<BulkPublishItemResult> results =
        [.. items.Select(i => new BulkPublishItemResult { MessageId = i.MessageId, Success = true })];
      return Task.FromResult(results);
    }

    public Task<ISubscription> SubscribeBatchAsync(
        Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions,
        CancellationToken cancellationToken = default)
          => throw new NotImplementedException();

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
        IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default)
        where TRequest : notnull where TResponse : notnull
          => throw new NotImplementedException();
  }

  private sealed class AlwaysReadyReadinessCheck : ITransportReadinessCheck {
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
  }

  /// <summary>Fails for one envelope, as an offload store that is down does, and leaves every other body as it is.</summary>
  private sealed class FailingHook(params IMessageEnvelope?[] failing) : IPostSerializeHook {
    private readonly IMessageEnvelope?[] _failing = failing;

    public int Order => 1000;

    public Task<PostSerializeResult> RunAsync(PostSerializeContext context, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      return _failing.Contains(context.Envelope, ReferenceEqualityComparer.Instance)
        ? Task.FromException<PostSerializeResult>(new IOException("offload store is down"))
        : Task.FromResult(new PostSerializeResult());
    }
  }

  private sealed class SubstituteHook(int order, byte[] replacement) : IPostSerializeHook {
    private readonly byte[] _replacement = replacement;

    public int Order { get; } = order;
    public Task<PostSerializeResult> RunAsync(PostSerializeContext context, CancellationToken cancellationToken) {
      return Task.FromResult(new PostSerializeResult {
        NewSerializedBytes = _replacement,
      });
    }
  }
}
