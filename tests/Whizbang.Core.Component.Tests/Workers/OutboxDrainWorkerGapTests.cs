// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Execution;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Coverage-gap tests for <see cref="OutboxDrainWorker"/> — branches not exercised by
/// <c>OutboxDrainWorkerTests</c>, <c>OutboxDrainWorkerLifecycleFailureTests</c>,
/// <c>DrainWorkerIdleSignalTests</c>, <c>PrePublishGateForensicPreservationTests</c>,
/// <c>PublishTimeoutTests</c>, <c>SecurityContextTimeoutTests</c>, or
/// <c>LifecycleExceptionInvariantTests</c>: the disabled/no-transport startup paths,
/// schema-gate cancellation, local-service-identity resolution + envelope injection,
/// deserialize-failure routing, PublishTimeoutSeconds=0 branches, DLQ move-failure
/// fallthrough + metrics tagging, per-stream drain-error isolation, Debug perf logging,
/// runtime-receptor-registry fallback, detached-lifecycle failure routing, constructor
/// guard clauses, and options defaults.
/// </summary>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class OutboxDrainWorkerGapTests {

  // --- fakes ---

  private sealed class GapDrainChannel : IOutboxDrainChannel {
    private readonly System.Threading.Channels.Channel<Guid> _channel =
      System.Threading.Channels.Channel.CreateUnbounded<Guid>();
    public System.Threading.Channels.ChannelReader<Guid> Reader => _channel.Reader;
    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      _channel.Writer.WriteAsync(streamId, cancellationToken);
    public bool TryWrite(Guid streamId) => _channel.Writer.TryWrite(streamId);

    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _drained = new();

    /// <summary>
    /// Completes when the worker releases <paramref name="streamId"/>'s in-flight marker, which it
    /// does in the <c>finally</c> of the batch that drained it: the batch has finished, fallback included.
    /// </summary>
    public Task WhenDrained(Guid streamId) => _drainedSignal(streamId).Task;

    public void MarkDrained(Guid streamId) => _drainedSignal(streamId).TrySetResult();

    private TaskCompletionSource _drainedSignal(Guid streamId) =>
      _drained.GetOrAdd(streamId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
  }

  private sealed class GapCompletionChannel : IOutboxCompletionChannel {
    public ConcurrentBag<Guid> AllIds { get; } = [];
    public ConcurrentBag<Guid> SentWithoutPosition { get; } = [];
    public int Target { get; set; } = 1;
    public TaskCompletionSource ReachedTarget { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default) {
      AllIds.Add(outboxMessageId);
      if (AllIds.Count >= Target) {
        ReachedTarget.TrySetResult();
      }
      return ValueTask.CompletedTask;
    }
    public ValueTask EnqueueAsync(Guid outboxMessageId, bool sentWithoutPosition, CancellationToken cancellationToken = default) {
      if (sentWithoutPosition) {
        SentWithoutPosition.Add(outboxMessageId);
      }
      return EnqueueAsync(outboxMessageId, cancellationToken);
    }
  }

  private sealed class GapFailureChannel : IFailureChannel {
    public ConcurrentBag<MessageFailure> All { get; } = [];
    public int Target { get; set; } = 1;
    public TaskCompletionSource ReachedTarget { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Add(failure);
      if (All.Count >= Target) {
        ReachedTarget.TrySetResult();
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class GapPublishStrategy : IMessagePublishStrategy {
    public ConcurrentQueue<OutboxWork> Published { get; } = new();
    public int TargetCount { get; set; } = 1;
    public TaskCompletionSource ReachedCount { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) {
      Published.Enqueue(work);
      if (Published.Count >= TargetCount) {
        ReachedCount.TrySetResult();
      }
      return Task.FromResult(new MessagePublishResult {
        MessageId = work.MessageId,
        Success = true,
        CompletedStatus = MessageProcessingStatus.Published,
      });
    }
  }

  /// <summary>Bulk-capable strategy that records batch calls; the singular path throws so a
  /// test fails loudly if the worker ever falls back to <c>PublishAsync</c>.</summary>
  private sealed class GapBulkPublishStrategy : IMessagePublishStrategy {
    public List<IReadOnlyList<OutboxWork>> BatchCalls { get; } = [];
    public bool SupportsBulkPublish => true;
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("PublishAsync must not be called on a bulk-capable strategy");
    public Task<IReadOnlyList<MessagePublishResult>> PublishBatchAsync(IReadOnlyList<OutboxWork> workItems, CancellationToken cancellationToken) {
      lock (BatchCalls) { BatchCalls.Add(workItems); }
      var results = workItems.Select(w => new MessagePublishResult {
        MessageId = w.MessageId,
        Success = true,
        CompletedStatus = MessageProcessingStatus.Published,
      }).ToList();
      return Task.FromResult<IReadOnlyList<MessagePublishResult>>(results);
    }
  }

  /// <summary>Signals when a publish call is in flight, then hangs until the worker's
  /// cancellation token fires — used to drive the graceful-shutdown OCE rethrow path.</summary>
  private sealed class GapCancellableHangingPublishStrategy : IMessagePublishStrategy {
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<MessagePublishResult> _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public async Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) {
      Started.TrySetResult();
      return await _never.Task.WaitAsync(cancellationToken);
    }
  }

  /// <summary>
  /// The bulk counterpart of <see cref="GapCancellableHangingPublishStrategy"/>. The two publish
  /// paths have separate cancellation handling — the bulk one awaits through
  /// <c>WaitAsync(timeout, ct)</c>, so it has to tell a publish timeout apart from a shutdown.
  /// </summary>
  private sealed class GapCancellableHangingBulkStrategy : IMessagePublishStrategy {
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<IReadOnlyList<MessagePublishResult>> _never =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool SupportsBulkPublish => true;
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("PublishAsync must not be called on a bulk-capable strategy");

    public async Task<IReadOnlyList<MessagePublishResult>> PublishBatchAsync(
        IReadOnlyList<OutboxWork> workItems, CancellationToken cancellationToken) {
      Started.TrySetResult();
      return await _never.Task.WaitAsync(cancellationToken);
    }
  }

  private sealed class GapServiceInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.NewGuid();
    public string ServiceName => "gap-test-svc";
    public string HostName => "gap-test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }

  /// <summary>
  /// Configurable coordinator: consumes rows on fetch (mimics post-completion DELETE),
  /// resolves a configurable local service id (or throws), and can throw the fetch for
  /// designated stream_ids to exercise the per-stream drain-error isolation branch.
  /// </summary>
  private sealed class GapWorkCoordinator : IWorkCoordinator {
    public Dictionary<Guid, List<OutboxBatchRow>> RowsByStream { get; } = [];
    public HashSet<Guid> ThrowOnFetchStreams { get; } = [];
    public Guid LocalServiceId { get; set; }
    public bool ThrowOnLocalServiceIdLookup { get; set; }
    public int FetchCalls;

    public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) =>
      ThrowOnLocalServiceIdLookup
        ? Task.FromException<Guid>(new InvalidOperationException("wh_service_config unavailable"))
        : Task.FromResult(LocalServiceId);

    public Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
      IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream = 100, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref FetchCalls);
      var result = new List<OutboxBatchRow>();
      lock (RowsByStream) {
        foreach (var sid in streamIds) {
          if (ThrowOnFetchStreams.Contains(sid)) {
            throw new InvalidOperationException("fetch_outbox_batch failed for stream");
          }
          if (RowsByStream.TryGetValue(sid, out var rows)) {
            var taken = rows.Take(maxPerStream).ToList();
            result.AddRange(taken);
            rows.RemoveRange(0, taken.Count);
          }
        }
      }
      return Task.FromResult<IReadOnlyList<OutboxBatchRow>>(result);
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class GapLifecycleDeserializer : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => envelope.Payload;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => envelope.Payload;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => jsonBytes;
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => jsonElement;
  }

  private sealed class GapCapturingReceptorInvoker : IReceptorInvoker {
    private readonly List<LifecycleStage> _stages = [];
    private readonly Lock _lock = new();
    public TaskCompletionSource PostInlineSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<LifecycleStage> Stages {
      get { lock (_lock) { return [.. _stages]; } }
    }

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      lock (_lock) {
        _stages.Add(stage);
      }
      if (stage == LifecycleStage.PostOutboxInline) {
        PostInlineSeen.TrySetResult();
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class GapThrowingReceptorInvoker(Exception toThrow) : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) =>
      throw toThrow;
  }

  private sealed class GapNeverHasReceptorsQuery : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType) => false;
  }

  /// <summary>Runtime registry that reports one receptor for every type/stage — drives the
  /// <c>_runtimeHasReceptors</c> fallback when the compile-time query registry says no.</summary>
  private sealed class GapRuntimeReceptorRegistry : IReceptorRegistry {
    private static readonly ReceptorInfo _info = new(
      typeof(object),
      "gap-runtime-receptor",
      (_, _, _, _, _) => ValueTask.FromResult<object?>(null));
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [_info];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  private sealed class GapGenerationProvider : IGenerationProvider {
    public string GetGeneration() => "gap-test-gen";
  }

  private sealed class GapCapturingDeadLetterStore : IDeadLetterStore {
    public ConcurrentBag<Guid> MovedSourceIds { get; } = [];
    public TaskCompletionSource FirstMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<Guid?> MoveAsync(
        Guid deadLetterId, string sourceTable, Guid sourceId,
        MessageFailureReason failureReason, string? errorText,
        Guid instanceId, string generation, CancellationToken ct = default) {
      MovedSourceIds.Add(sourceId);
      FirstMove.TrySetResult();
      return Task.FromResult<Guid?>(deadLetterId);
    }
  }

  private sealed class GapThrowingDeadLetterStore : IDeadLetterStore {
    public int Calls;
    public Task<Guid?> MoveAsync(
        Guid deadLetterId, string sourceTable, Guid sourceId,
        MessageFailureReason failureReason, string? errorText,
        Guid instanceId, string generation, CancellationToken ct = default) {
      Interlocked.Increment(ref Calls);
      return Task.FromException<Guid?>(new InvalidOperationException("wh_dead_letters unavailable"));
    }
  }

  /// <summary>Always-enabled logger that captures formatted messages — used to cover the
  /// <c>IsEnabled(LogLevel.Debug)</c>-guarded perf branch and the no-transport warning.</summary>
  private sealed class GapCapturingLogger : ILogger<OutboxDrainWorker> {
    private readonly ConcurrentQueue<string> _messages = new();
    public IReadOnlyList<string> Messages => [.. _messages];

    /// <summary>Completes once the no-transport warning has been captured, so tests can
    /// await the background ExecuteAsync reaching that branch instead of racing StopAsync.</summary>
    public TaskCompletionSource NoTransportWarningLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the killswitch's own log line has been captured — the same trick
    /// for the <c>Enabled=false</c> branch, which otherwise has no observable effect at all.</summary>
    public TaskCompletionSource DisabledLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      var message = formatter(state, exception);
      _messages.Enqueue(message);
      if (message.Contains("no IMessagePublishStrategy registered", StringComparison.Ordinal)) {
        NoTransportWarningLogged.TrySetResult();
      }
      if (eventId.Id == 3) {   // LogDisabled
        DisabledLogged.TrySetResult();
      }
    }
  }

  // --- helpers ---

  private static readonly JsonSerializerOptions _jsonOpts = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

  private static OutboxBatchRow _row(
      Guid messageId, Guid streamId, int attempts = 0,
      Guid? originServiceId = null, long? originCommitSequence = null, long? commitSequence = null,
      int priority = 0, int storedEnvelopePriority = 0, string? target = null, bool stateOnly = false,
      long? predecessorCommitSequence = null, string? predecessorEventType = null, long? originStreamVersion = null,
      MessageContractStamp? contract = null) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
      Priority = storedEnvelopePriority,
      Target = target,
      StateOnly = stateOnly,
      Contract = contract,
    };
    var typeInfo = _jsonOpts.GetTypeInfo(typeof(MessageEnvelope<JsonElement>))
      ?? throw new InvalidOperationException("Test setup: no JsonTypeInfo for MessageEnvelope<JsonElement>");
    var envelopeJson = JsonSerializer.Serialize(envelope, typeInfo);
    return new OutboxBatchRow {
      MessageId = messageId,
      StreamId = streamId,
      Destination = "gap-test-topic",
      MessageType = "TestMessage",
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName ?? "MessageEnvelope",
      EventData = envelopeJson,
      Metadata = "{}",
      Scope = null,
      Status = 1,
      Attempts = attempts,
      PartitionNumber = 0,
      IsEvent = false,
      CommitSequence = commitSequence,
      OriginServiceId = originServiceId,
      OriginCommitSequence = originCommitSequence,
      Priority = priority,
      PredecessorCommitSequence = predecessorCommitSequence,
      PredecessorEventType = predecessorEventType,
      OriginStreamVersion = originStreamVersion,
    };
  }

  private static async Task<MessageEnvelope<JsonElement>> _publishOneAsync(OutboxBatchRow row) =>
    (MessageEnvelope<JsonElement>)(await _publishWorkAsync(row)).Envelope;

  private static async Task<OutboxWork> _publishWorkAsync(OutboxBatchRow row) {
    var streamId = row.StreamId!.Value;
    var coord = new GapWorkCoordinator { LocalServiceId = (Guid)TrackedGuid.New() };
    coord.RowsByStream[streamId] = [row];
    var drainChannel = new GapDrainChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var worker = _worker(_sp(coord), drainChannel, new GapCompletionChannel(), new GapFailureChannel(),
      new OutboxDrainWorkerOptions { Enabled = true }, publish);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await publish.ReachedCount.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }
    _ = publish.Published.TryDequeue(out var work);
    return work!;
  }

  /// <summary>A row stored without an envelope type is published with an empty one, never a null.</summary>
  [Test]
  public async Task OutboxDrainWorker_RowWithoutEnvelopeType_PublishesEmptyAsync() {
    var row = _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()) with { EnvelopeType = null };

    var work = await _publishWorkAsync(row);

    await Assert.That(work.EnvelopeType).IsEqualTo(string.Empty);
  }

  /// <summary>
  /// Priority step 1 on the wire: the number the producer classified is stored on the outbox row, and the
  /// envelope this worker publishes must carry it, or every consumer sees the message undeclared and bulk
  /// work arrives standard. Observed on a deployment: a bulk import's fan-out stamped 250 on the producer's
  /// outbox arrived at every other service at 150.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_PublishesTheRowsPriorityOnTheWireAsync() {
    var envelope = await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), priority: 250));

    await Assert.That(envelope.Priority).IsEqualTo(250)
      .Because("the row's number is the producer's classification; the wire envelope is how the consumer learns it");
  }

  [Test]
  public async Task OutboxDrainWorker_WithoutARowNumber_KeepsTheStoredEnvelopesPriorityAsync() {
    var envelope = await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), storedEnvelopePriority: 50));

    await Assert.That(envelope.Priority).IsEqualTo(50)
      .Because("a fetch that predates the column leaves the row at 0; the number serialized into the stored envelope still counts");
  }

  /// <summary>
  /// The drain rebuilds the stored envelope to stamp the origin onto the wire (#1029 traced every rebuild).
  /// The rebuild named the origin, causality and priority but not the directed target or the state-only
  /// marker, so a directed envelope left the producer as a broadcast and a state-only one re-fired triggers.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_KeepsTargetAndStateOnly_AndStampsTheOriginAsync() {
    var origin = (Guid)TrackedGuid.New();
    var envelope = await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(),
      originServiceId: origin, originCommitSequence: 12, target: "deficient-consumer", stateOnly: true));

    await Assert.That(envelope.Target).IsEqualTo("deficient-consumer");
    await Assert.That(envelope.StateOnly).IsTrue();
    await Assert.That(envelope.SourceServiceId).IsEqualTo(origin);
    await Assert.That(envelope.SourceCommitSequence).IsEqualTo(12L);
  }

  /// <summary>
  /// #2825: each completion says whether the message left without its commit sequence, read from the row the drain
  /// published, never after the fact: an event written here and not stamped when fetched did; a stamped one, a received
  /// one carrying its origin's position, and a message that is not an event did not. On both publish paths.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task OutboxDrainWorker_CompletesEachRow_SayingWhetherItLeftWithoutItsPositionAsync(bool bulk) {
    var streamId = (Guid)TrackedGuid.New();
    var unstamped = (Guid)TrackedGuid.New();
    var stamped = (Guid)TrackedGuid.New();
    var received = (Guid)TrackedGuid.New();
    var command = (Guid)TrackedGuid.New();
    var coord = new GapWorkCoordinator { LocalServiceId = (Guid)TrackedGuid.New() };
    coord.RowsByStream[streamId] = [
      _row(unstamped, streamId) with { IsEvent = true },
      _row(stamped, streamId, commitSequence: 7) with { IsEvent = true },
      _row(received, streamId, originServiceId: (Guid)TrackedGuid.New(), originCommitSequence: 12) with { IsEvent = true },
      _row(command, streamId)];
    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel { Target = 4 };
    IMessagePublishStrategy publish = bulk ? new GapBulkPublishStrategy() : new GapPublishStrategy { TargetCount = 4 };
    var worker = _worker(_sp(coord), drainChannel, completion, new GapFailureChannel(),
      new OutboxDrainWorkerOptions { Enabled = true }, publish);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    await drainChannel.WriteAsync(streamId);
    await completion.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(completion.AllIds).IsEquivalentTo([unstamped, stamped, received, command]);
    await Assert.That(completion.SentWithoutPosition).IsEquivalentTo([unstamped]);
  }

  private static OutboxBatchRow _badRow(Guid messageId, Guid streamId, string eventData) =>
    new() {
      MessageId = messageId,
      StreamId = streamId,
      Destination = "gap-test-topic",
      MessageType = "TestMessage",
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName ?? "MessageEnvelope",
      EventData = eventData,
      Metadata = "{}",
      Scope = null,
      Status = 1,
      Attempts = 0,
      PartitionNumber = 0,
      IsEvent = false,
    };

  private static OutboxDrainWorker _worker(
      IServiceProvider sp,
      GapDrainChannel drainChannel,
      GapCompletionChannel completion,
      GapFailureChannel failure,
      OutboxDrainWorkerOptions options,
      IMessagePublishStrategy? publish,
      ILogger<OutboxDrainWorker>? logger = null,
      ILifecycleMessageDeserializer? deserializer = null,
      IReceptorRegistryQuery? registryQuery = null,
      IReceptorRegistry? runtimeRegistry = null,
      IDeadLetterStore? deadLetterStore = null,
      IGenerationProvider? generationProvider = null,
      DeadLetterMetrics? dlqMetrics = null) {
    return new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new GapServiceInstanceProvider(),
      drainChannel: drainChannel,
      completionChannel: completion,
      failureChannel: failure,
      options: Options.Create(options),
      jsonOptions: _jsonOpts,
      logger: logger ?? NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish ?? NullMessagePublishStrategy.Instance,
      lifecycleMessageDeserializer: deserializer ?? new JsonLifecycleMessageDeserializer(),
      receptorRegistry: registryQuery ?? new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: runtimeRegistry ?? NullReceptorRegistry.Instance,
      deadLetterStore: deadLetterStore ?? NullDeadLetterStore.Instance,
      generationProvider: generationProvider ?? new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor((Options.Create(options)).Value),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      dlqMetrics: dlqMetrics);
  }

  private static ServiceProvider _sp(GapWorkCoordinator coord, IReceptorInvoker? invoker = null) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    if (invoker is not null) {
      services.AddSingleton(invoker);
    }
    return services.BuildServiceProvider();
  }

  // --- tests ---

  /// <summary>
  /// Killswitch branch: Enabled=false with a transport wired. The worker must park on the
  /// infinite idle wait without ever consuming the drain channel or touching the coordinator,
  /// and exit cleanly (RanToCompletion) when stopped.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_Disabled_NeverFetches_StopsCleanlyAsync() {
    var coord = new GapWorkCoordinator();
    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy();
    var logger = new GapCapturingLogger();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = false }, publish, logger: logger);

    await drainChannel.WriteAsync((Guid)TrackedGuid.New());
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    // Wait for the killswitch branch to actually be reached. Since .NET 10 StartAsync only
    // queues ExecuteAsync onto the thread pool, and cancelling before the work item is dequeued
    // settles the task Canceled with the body never invoked — which satisfies every assertion
    // below, including "never fetched". The log line is the branch's only observable effect.
    await logger.DisabledLogged.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var execTask = worker.ExecuteTask;
    await Assert.That(execTask is not null).IsTrue();
    // Graceful shutdown is what matters, not the exact terminal status: depending on
    // scheduler timing the disabled branch's awaited Task.Delay(Infinite) may surface
    // cancellation as either RanToCompletion (OCE caught) or Canceled (observed before
    // the catch) — both are non-faulted clean exits. Asserting RanToCompletion exactly
    // is a scheduling-dependent flake (matches the SchemaGateCanceled sibling fix).
    await Assert.That(execTask!.IsCompleted).IsTrue()
      .Because("the disabled drainer must complete on shutdown");
    await Assert.That(execTask!.IsFaulted).IsFalse()
      .Because("the disabled branch must swallow the shutdown OperationCanceledException, never fault");
    await Assert.That(coord.FetchCalls).IsEqualTo(0)
      .Because("a disabled drainer must never call FetchOutboxBatchAsync even with stream_ids pending");
    await Assert.That(publish.Published).IsEmpty();
  }

  /// <summary>
  /// No-transport branch: when no <see cref="IMessagePublishStrategy"/> is registered the
  /// worker logs the LogNoTransportRegistered warning, degrades to the disabled idle wait,
  /// and never fetches.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_NoPublishStrategy_LogsWarning_NeverFetchesAsync() {
    var coord = new GapWorkCoordinator();
    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var logger = new GapCapturingLogger();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish: null, logger: logger);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    // Wait for ExecuteAsync to reach the no-transport branch before shutting down; otherwise
    // cancellation can race the background task before it logs the warning.
    await logger.NoTransportWarningLogged.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(coord.FetchCalls).IsEqualTo(0);
    var sawNoTransportWarning = logger.Messages.Any(m => m.Contains("no IMessagePublishStrategy registered"));
    await Assert.That(sawNoTransportWarning).IsTrue()
      .Because("the null-strategy branch must emit the LogNoTransportRegistered warning so operators can diagnose a silent drainer");
  }

  /// <summary>
  /// Slice 26.6b happy path: the coordinator resolves a local service id at startup, and a
  /// locally-originated row (OriginServiceId null) publishes with the envelope's
  /// SourceServiceId set to the local id and SourceCommitSequence taken from the JOINed
  /// wh_event_store.commit_sequence.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_LocalRow_InjectsLocalServiceIdAndCommitSequenceAsync() {
    var localServiceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator { LocalServiceId = localServiceId };
    coord.RowsByStream[streamId] = [_row(msgId, streamId, commitSequence: 42L)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await publish.ReachedCount.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(publish.Published.Count).IsEqualTo(1);
    _ = publish.Published.TryDequeue(out var work);
    var concrete = work!.Envelope as MessageEnvelope<JsonElement>;
    await Assert.That(concrete).IsNotNull()
      .Because("the publish path deserializes into the concrete MessageEnvelope<JsonElement> and re-stamps identity");
    await Assert.That(concrete!.SourceServiceId).IsEqualTo(localServiceId)
      .Because("locally-originated rows must COALESCE SourceServiceId to the local wh_service_config identity");
    await Assert.That(concrete.SourceCommitSequence).IsEqualTo(42L);
  }

  /// <summary>
  /// #2800: every event goes out with the version its origin appended it at, whatever its sequence integrity. The common
  /// case is an event of the default bounded hold that the drain publishes before the stamp reaches it: no commit
  /// sequence, and the version is then its only position on the wire.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_AnEventPublishedBeforeItsStamp_GoesOutWithItsOriginVersionAsync() {
    var unstamped = await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), commitSequence: null,
      originStreamVersion: 17L));
    var stamped = await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), commitSequence: 90L,
      originStreamVersion: 18L));
    var command = await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()));

    await Assert.That(unstamped.SourceCommitSequence).IsEqualTo(0L).Because("precondition: published before its stamp");
    await Assert.That(unstamped.SourceStreamVersion).IsEqualTo(17L)
      .Because("the version is the position a receiver places an unstamped event by");
    await Assert.That(stamped.SourceStreamVersion).IsEqualTo(18L);
    await Assert.That(command.SourceStreamVersion).IsNull().Because("a row with no stored event has no version to send");
  }

  /// <summary>
  /// #3372: the drain builds the envelope again just before it is published, and the version its payload was written as has to
  /// be on that one, or it never leaves this process.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_AMessageAboveVersionOne_GoesOutWithItsVersionAsync() {
    var stamp = new MessageContractStamp { Key = "sales/order", Version = 3 };

    await Assert.That((await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), contract: stamp))).Contract).IsEqualTo(stamp);
    await Assert.That((await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()))).Contract).IsNull();
  }

  /// <summary>
  /// #1627: an order-critical row carries its stream's previous published event, which the drain puts on the wire
  /// beside the event's own position; a row of the normal flow carries none, and the envelope then carries none.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_ARowWithAPredecessor_PutsItOnTheWire_AndARowWithoutPutsNothingAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var ordered = await _publishOneAsync(_row((Guid)TrackedGuid.New(), streamId, commitSequence: 42L,
      predecessorCommitSequence: 41L, predecessorEventType: "Orders.OrderCreated, Orders"));
    var normal = await _publishOneAsync(_row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), commitSequence: 43L));

    await Assert.That(ordered.PredecessorCommitSequence).IsEqualTo(41L)
      .Because("the receiver waits for the predecessor by the position it went out with");
    await Assert.That(ordered.PredecessorType).IsEqualTo("Orders.OrderCreated, Orders");
    await Assert.That(normal.PredecessorCommitSequence).IsNull();
    await Assert.That(normal.PredecessorType).IsNull();
  }

  /// <summary>
  /// Slice 26.6b forwarded path: a 1:1 forwarded row carries origin_service_id +
  /// origin_commit_sequence. The publisher must preserve the ORIGIN identity, not overwrite
  /// it with the local service id.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_ForwardedRow_PreservesOriginIdentityAsync() {
    var localServiceId = (Guid)TrackedGuid.New();
    var originServiceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator { LocalServiceId = localServiceId };
    coord.RowsByStream[streamId] =
      [_row(msgId, streamId, originServiceId: originServiceId, originCommitSequence: 7L, commitSequence: 99L)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await publish.ReachedCount.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    _ = publish.Published.TryDequeue(out var work);
    var concrete = work!.Envelope as MessageEnvelope<JsonElement>;
    await Assert.That(concrete is not null).IsTrue();
    await Assert.That(concrete!.SourceServiceId).IsEqualTo(originServiceId)
      .Because("forwarded rows must keep the origin service identity so downstream cursor comparison stays per-source");
    await Assert.That(concrete.SourceCommitSequence).IsEqualTo(7L)
      .Because("origin_commit_sequence wins over the local commit_sequence for forwarded rows");
  }

  /// <summary>
  /// Startup identity-lookup failure branch: GetLocalServiceIdAsync throwing must NOT kill
  /// the worker — it falls back to Guid.Empty (downstream SQL COALESCEs) and keeps draining.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_LocalServiceIdLookupThrows_FallsBackToGuidEmpty_StillPublishesAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator { ThrowOnLocalServiceIdLookup = true };
    coord.RowsByStream[streamId] = [_row(msgId, streamId)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await publish.ReachedCount.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    _ = publish.Published.TryDequeue(out var work);
    var concrete = work!.Envelope as MessageEnvelope<JsonElement>;
    await Assert.That(concrete is not null).IsTrue();
    await Assert.That(concrete!.SourceServiceId).IsEqualTo(Guid.Empty)
      .Because("identity lookup failure is best-effort — Guid.Empty lets the consumer-side SQL trigger COALESCE to its own local service");
    await Assert.That(concrete.SourceCommitSequence).IsEqualTo(0L)
      .Because("with no commit sequence on the row, the ?? 0L fallback applies");
    await Assert.That(completion.AllIds).Contains(msgId);
  }

  /// <summary>
  /// PublishTimeoutSeconds=0 singular branch: the legacy no-timeout path awaits the publish
  /// task directly (no WaitAsync wrapper). Publish + completion must still work.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_DroppedControlPlaneRow_CompletesSoTheRowTerminatesAsync() {
    // Observed live: 65 dropped control-plane rows re-fetched and re-"dropped" every drain
    // cycle FOREVER (attempts climbing past 470) — the drop logged and skipped but never
    // terminated the wh_outbox row, so the drop was a per-cycle log line, not a disposal.
    // A dropped row must complete like a published one so the completion flush removes it.
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [
      _row(msgId, streamId, attempts: 10) with {
        MessageType = typeof(RequestRedeliveryCommand).AssemblyQualifiedName!,
      },
    ];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 0 };
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true, MaxOutboxAttempts = 3 }, publish);

    var idled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnWorkProcessingIdle += () => idled.TrySetResult();

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await idled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(completion.AllIds).Contains(msgId)
      .Because("a DROPPED control-plane row is terminally handled — completing it lets the flush " +
               "remove the wh_outbox row; without this the same row re-drops every cycle forever");
    await Assert.That(publish.Published).IsEmpty()
      .Because("dropped means dropped — the row must still never reach the transport");
  }

  [Test]
  public async Task OutboxDrainWorker_PublishTimeoutZero_SingularPath_PublishesAndCompletesAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_row(msgId, streamId)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true, PublishTimeoutSeconds = 0 }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await completion.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(completion.AllIds).Contains(msgId)
      .Because("PublishTimeoutSeconds=0 disables the WaitAsync timeout wrapper but must not change the success path");
    await Assert.That(failure.All).IsEmpty();
  }

  /// <summary>
  /// PublishTimeoutSeconds=0 bulk branch: same no-timeout await on the PublishBatchAsync path.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_PublishTimeoutZero_BulkPath_PublishesAndCompletesAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_row(msgId, streamId)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapBulkPublishStrategy();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true, PublishTimeoutSeconds = 0 }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await completion.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(publish.BatchCalls.Count).IsEqualTo(1);
    await Assert.That(completion.AllIds).Contains(msgId);
    await Assert.That(failure.All).IsEmpty();
  }

  /// <summary>
  /// Singular-path envelope deserialize failure: rows whose event_data is "null" (valid JSON,
  /// null envelope → the ?? throw branch) or malformed JSON (JsonException branch) must both
  /// route to the failure channel without any publish or completion.
  /// </summary>
  /// <remarks>
  /// The two rows sit on two streams. On one stream the second would never be tried: a stream stops
  /// at its first failure, so the rows behind it wait for its retry (#917).
  /// </remarks>
  [Test]
  public async Task OutboxDrainWorker_UndeserializableRows_SingularPath_RouteToFailureChannelAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var otherStreamId = (Guid)TrackedGuid.New();
    var nullEnvelopeId = (Guid)TrackedGuid.New();
    var malformedId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_badRow(nullEnvelopeId, streamId, eventData: "null")];
    coord.RowsByStream[otherStreamId] = [_badRow(malformedId, otherStreamId, eventData: "{{{ not json")];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel { Target = 2 };
    var publish = new GapPublishStrategy();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await drainChannel.WriteAsync(otherStreamId);
    await failure.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(failure.All.Count).IsEqualTo(2)
      .Because("both the null-envelope and malformed-JSON deserialize failures must enqueue a MessageFailure");
    var failedIds = failure.All.Select(f => f.MessageId).ToList();
    await Assert.That(failedIds).Contains(nullEnvelopeId);
    await Assert.That(failedIds).Contains(malformedId);
    await Assert.That(publish.Published).IsEmpty()
      .Because("undeserializable rows must never reach the transport");
    await Assert.That(completion.AllIds).IsEmpty();
  }

  /// <summary>
  /// Bulk-path deserialize failure with survivors: the bad row routes to the failure channel
  /// and is EXCLUDED from the batch; the good row still ships in the (now smaller) batch and
  /// completes.
  /// </summary>
  /// <remarks>
  /// The good row is on another stream. Behind the bad row on its own stream it would be held for the
  /// bad row's retry instead (#917), which <c>OutboxDrainWorkerStreamRunTests</c> covers.
  /// </remarks>
  [Test]
  public async Task OutboxDrainWorker_BulkPath_BadRowExcluded_GoodRowStillPublishesAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var goodStreamId = (Guid)TrackedGuid.New();
    var badId = (Guid)TrackedGuid.New();
    var goodId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_badRow(badId, streamId, eventData: "null")];
    coord.RowsByStream[goodStreamId] = [_row(goodId, goodStreamId)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapBulkPublishStrategy();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);

    // Queued before the worker runs, so the two streams drain as one batch and share one bulk publish.
    drainChannel.TryWrite(streamId);
    drainChannel.TryWrite(goodStreamId);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await completion.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(publish.BatchCalls.Count).IsEqualTo(1);
    await Assert.That(publish.BatchCalls[0].Count).IsEqualTo(1)
      .Because("the undeserializable row must be excluded from the PublishBatchAsync payload");
    await Assert.That(publish.BatchCalls[0][0].MessageId).IsEqualTo(goodId);
    await Assert.That(failure.All.Single().MessageId).IsEqualTo(badId);
    await Assert.That(completion.AllIds).Contains(goodId);
  }

  /// <summary>
  /// Bulk-path "no eligible works" branch: when EVERY row fails deserialization the worker
  /// must return before calling PublishBatchAsync at all.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_BulkPath_AllRowsBad_SkipsPublishBatchEntirelyAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var badA = (Guid)TrackedGuid.New();
    var badB = (Guid)TrackedGuid.New();

    // One bad row per stream: a stream stops at its first failure (#917), so two on one stream would
    // leave the second untried.
    var otherStreamId = (Guid)TrackedGuid.New();
    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_badRow(badA, streamId, eventData: "null")];
    coord.RowsByStream[otherStreamId] = [_badRow(badB, otherStreamId, eventData: "not json at all")];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel { Target = 2 };
    var publish = new GapBulkPublishStrategy();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);
    var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnWorkProcessingIdle += () => idle.TrySetResult();

    // Queued before the worker runs, so both streams drain in the one batch the idle signal ends.
    drainChannel.TryWrite(streamId);
    drainChannel.TryWrite(otherStreamId);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await failure.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(publish.BatchCalls).IsEmpty()
      .Because("with zero surviving works the bulk path must short-circuit before PublishBatchAsync");
    await Assert.That(failure.All.Count).IsEqualTo(2);
    await Assert.That(completion.AllIds).IsEmpty();
  }

  /// <summary>
  /// DLQ gate success with metrics wired: attempts over the cap move the row via
  /// IDeadLetterStore.MoveAsync, tag the DeadLetterMetrics.Added counter (non-null-metrics
  /// branch), and skip publish + completion entirely.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_DlqGateFires_WithMetricsWired_SkipsPublishAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_row(msgId, streamId, attempts: 11)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy();
    var dlqStore = new GapCapturingDeadLetterStore();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true, MaxOutboxAttempts = 10 }, publish,
      deadLetterStore: dlqStore,
      generationProvider: new GapGenerationProvider(),
      dlqMetrics: new DeadLetterMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>())));
    var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnWorkProcessingIdle += () => idle.TrySetResult();

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await dlqStore.FirstMove.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(dlqStore.MovedSourceIds).Contains(msgId);
    await Assert.That(dlqStore.MovedSourceIds.Count).IsEqualTo(1);
    await Assert.That(publish.Published).IsEmpty()
      .Because("a dead-lettered row is deleted by the move and must never reach the publish path");
    await Assert.That(completion.AllIds).IsEmpty();
  }

  /// <summary>
  /// DLQ move-failure fallthrough: when MoveAsync throws (transient DB fault) the row must
  /// fall through to a normal publish attempt instead of getting stuck — the next failure
  /// cycle retries the DLQ move.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_DlqMoveThrows_FallsThroughToPublishAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_row(msgId, streamId, attempts: 11)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var dlqStore = new GapThrowingDeadLetterStore();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true, MaxOutboxAttempts = 10 }, publish,
      deadLetterStore: dlqStore,
      generationProvider: new GapGenerationProvider());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await publish.ReachedCount.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await completion.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(dlqStore.Calls).IsEqualTo(1)
      .Because("the gate must have attempted the DLQ move before falling through");
    await Assert.That(publish.Published.Count).IsEqualTo(1)
      .Because("a failed DLQ move must NOT strand the row — attempting delivery beats leaving it stuck in claim_orphaned_outbox");
    await Assert.That(completion.AllIds).Contains(msgId);
  }

  /// <summary>
  /// Per-stream drain-error isolation: a coordinator fetch that throws for one stream is
  /// caught + logged inside the Parallel.ForEachAsync body; other streams keep draining and
  /// the worker survives.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_FetchThrowsForOneStream_OtherStreamStillDrainsAsync() {
    var brokenStream = (Guid)TrackedGuid.New();
    var healthyStream = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.ThrowOnFetchStreams.Add(brokenStream);
    coord.RowsByStream[healthyStream] = [_row(msgId, healthyStream)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(brokenStream);
    await drainChannel.WriteAsync(healthyStream);
    // Wait for both batches to FINISH, not for the healthy publish. When the two streams share a
    // batch, the publish lands inside the per-stream fallback; canceling on it would unwind the
    // fallback with a cancellation before it returned (#1784). The markers are released in the
    // batch's finally, so seeing both released means the fallback ran to its end.
    await Task.WhenAll(
        drainChannel.WhenDrained(brokenStream), drainChannel.WhenDrained(healthyStream), completion.ReachedTarget.Task)
      .WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(completion.AllIds).Contains(msgId)
      .Because("a drain exception on one stream must be isolated — sibling streams in the batch still publish");
    var execTask = worker.ExecuteTask;
    await Assert.That(execTask is not null).IsTrue();
    await Assert.That(execTask!.IsCompleted).IsTrue()
      .Because("the drain error is logged, not propagated — the worker loop survives");
    await Assert.That(execTask!.IsFaulted).IsFalse()
      .Because("graceful shutdown must not fault (Canceled or RanToCompletion both clean)");
  }

  /// <summary>
  /// Debug perf-instrumentation branch: with a Debug-enabled logger and a drain that
  /// publishes ≥5 rows, the PERF summary line must be emitted on drain exit.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_DebugLoggerAndBigDrain_EmitsPerfSummaryLineAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgIds = Enumerable.Range(0, 6).Select(_ => (Guid)TrackedGuid.New()).ToArray();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [.. msgIds.Select(id => _row(id, streamId))];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel { Target = msgIds.Length };
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = msgIds.Length };
    var logger = new GapCapturingLogger();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish, logger: logger);
    var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnWorkProcessingIdle += () => idle.TrySetResult();

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await completion.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var sawPerfLine = logger.Messages.Any(m => m.Contains("PERF OutboxDrain"));
    await Assert.That(sawPerfLine).IsTrue()
      .Because("with Debug enabled and ≥5 published rows, _logPerfIfInteresting must emit the PERF summary for operators");
  }

  /// <summary>
  /// Runtime-registry fallback: the compile-time query registry reports NO receptors for the
  /// gated Outbox stages, but the runtime IReceptorRegistry has a dynamically-registered one.
  /// The _runtimeHasReceptors fallback must keep the lifecycle stages firing.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_QueryRegistrySaysNo_RuntimeRegistryFallback_FiresLifecycleAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_row(msgId, streamId)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapPublishStrategy { TargetCount = 1 };
    var invoker = new GapCapturingReceptorInvoker();
    var sp = _sp(coord, invoker);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish,
      deserializer: new GapLifecycleDeserializer(),
      registryQuery: new GapNeverHasReceptorsQuery(),
      runtimeRegistry: new GapRuntimeReceptorRegistry());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await invoker.PostInlineSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var stages = invoker.Stages;
    await Assert.That(stages).Contains(LifecycleStage.PreOutboxInline)
      .Because("runtime-registered receptors must fire PreOutboxInline even when the source-generated query registry has no entry");
    await Assert.That(stages).Contains(LifecycleStage.PostOutboxInline);
    await Assert.That(publish.Published.Count).IsEqualTo(1);
  }

  /// <summary>
  /// Detached-lifecycle failure routing: a receptor that throws on the DETACHED stage (the
  /// fire-and-forget Task.Run branch) must still enqueue a failure record with the full
  /// exception text — the production forensic invariant, detached-side.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_DetachedLifecycleThrows_EnqueuesFailureWithStageNameAsync() {
    var failure = new GapFailureChannel();
    var thrown = new InvalidOperationException("gap-test detached receptor fault");
    var coord = new GapWorkCoordinator();
    // Detached path resolves ITS OWN invoker from a fresh DI scope — register the thrower there.
    var sp = _sp(coord, new GapThrowingReceptorInvoker(thrown));
    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var inlineInvoker = new GapCapturingReceptorInvoker();

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, new GapPublishStrategy());

    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
    };
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "gap-test-topic",
      MessageType = "TestMessage",
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName ?? "MessageEnvelope",
      Envelope = envelope,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
    };

    await worker.InvokeOutboxLifecycleStageAsync(
      work, envelope, inlineInvoker,
      LifecycleStage.PreOutboxDetached, LifecycleStage.PreOutboxInline,
      "PreOutbox", CancellationToken.None);

    // The detached branch runs on a background Task.Run — wait on the failure enqueue signal.
    await failure.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var captured = failure.All.Single();
    await Assert.That(captured.MessageId).IsEqualTo(messageId);
    await Assert.That(captured.Error).Contains("PreOutboxDetached")
      .Because("the stage name must surface so operators can distinguish detached from inline faults in wh_outbox.error");
    await Assert.That(captured.Error).Contains("gap-test detached receptor fault")
      .Because("the full exception text must reach the failure record for fingerprinting");
    await Assert.That(inlineInvoker.Stages).Contains(LifecycleStage.PreOutboxInline)
      .Because("the inline stage uses the caller-provided invoker and must still run despite the detached fault");
  }

  /// <summary>
  /// The lifecycle-stage counterpart of the publish-path shutdown branch below. The stage
  /// invocation routes any throw to the failure channel so operators get a triage signal
  /// instead of a silent infinite retry — but a shutdown is not a fault to triage.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_LifecycleStageCanceledByShutdown_DoesNotEnqueueAFailureAsync() {
    // Recording this as a lifecycle failure stamps wh_outbox.error with a TaskCanceledException
    // and burns an attempt on a message nothing rejected. Deploy often enough and rows accumulate
    // failures they never earned; the row is still leased for the next claim cycle either way.
    var failure = new GapFailureChannel();
    var coord = new GapWorkCoordinator();
    var sp = _sp(coord);
    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, new GapPublishStrategy());

    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
    };
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "gap-test-topic",
      MessageType = "TestMessage",
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName ?? "MessageEnvelope",
      Envelope = envelope,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
    };

    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await worker.InvokeOutboxLifecycleStageAsync(
        work, envelope, new GapThrowingReceptorInvoker(new OperationCanceledException()),
        LifecycleStage.PreOutboxDetached, LifecycleStage.PreOutboxInline,
        "PreOutbox", stopping.Token))
      .Throws<OperationCanceledException>()
      .Because("shutdown reaches the drain loop's own cancellation handling rather than being "
             + "converted into a fault record on the way");
    await Assert.That(failure.All).IsEmpty()
      .Because("a stage interrupted by shutdown is not a message that failed — recording it burns "
             + "an attempt no receptor asked for");
  }

  /// <summary>
  /// Graceful-shutdown rethrow branch: cancellation firing while a publish is in flight must
  /// propagate as OperationCanceledException (NOT get converted into a failure record) and
  /// end the worker loop cleanly.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_CanceledDuringPublish_NoFailureRecord_StopsCleanlyAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_row(msgId, streamId)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapCancellableHangingPublishStrategy();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await publish.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var execTask = worker.ExecuteTask;
    await Assert.That(execTask is not null).IsTrue();
    await Assert.That(execTask!.IsCompleted).IsTrue()
      .Because("shutdown cancellation is caught by the outer OperationCanceledException handler, not surfaced as a fault");
    await Assert.That(execTask!.IsFaulted).IsFalse()
      .Because("graceful shutdown must not fault (Canceled or RanToCompletion both clean)");
    await Assert.That(failure.All).IsEmpty()
      .Because("graceful shutdown must NOT masquerade as a publish failure — the row stays leased for the next claim cycle");
    await Assert.That(completion.AllIds).IsEmpty();
  }

  /// <summary>
  /// The bulk path's shutdown behaviour, which the singular test above does not reach: the two
  /// paths handle cancellation separately, and only the singular one was held.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_CanceledDuringBulkPublish_NoFailureRecord_StopsCleanlyAsync() {
    // The bulk path awaits through WaitAsync(timeout, ct), so it has to separate a publish that
    // ran long from a host that is stopping. A timeout is a failure: the rows are recorded failed
    // and the abandoned publish is observed. Shutdown is not — recording these rows as failed
    // would burn an attempt on messages that were never actually rejected, and the rows are
    // already leased for the next claim cycle to pick up.
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    var coord = new GapWorkCoordinator();
    coord.RowsByStream[streamId] = [_row(msgId, streamId)];

    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var publish = new GapCancellableHangingBulkStrategy();
    var sp = _sp(coord);

    var worker = _worker(sp, drainChannel, completion, failure,
      new OutboxDrainWorkerOptions { Enabled = true, PublishTimeoutSeconds = 30 }, publish);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    await publish.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var execTask = worker.ExecuteTask;
    await Assert.That(execTask is not null).IsTrue();
    await Assert.That(execTask!.IsFaulted).IsFalse()
      .Because("graceful shutdown must not fault the worker on the bulk path either");
    await Assert.That(failure.All).IsEmpty()
      .Because("a batch interrupted by shutdown was not rejected — recording it failed burns an "
             + "attempt on every row in it, and they are still leased for the next claim cycle");
    await Assert.That(completion.AllIds).IsEmpty()
      .Because("nothing was published, so nothing may be marked complete");
  }

  /// <summary>
  /// Constructor guard clauses: every required dependency null-checks with the right
  /// parameter name.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorker_Constructor_NullRequiredDependency_ThrowsWithParamNameAsync() {
    var coord = new GapWorkCoordinator();
    var sp = _sp(coord);
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
    var instance = new GapServiceInstanceProvider();
    var drainChannel = new GapDrainChannel();
    var completion = new GapCompletionChannel();
    var failure = new GapFailureChannel();
    var options = Options.Create(new OutboxDrainWorkerOptions());
    var logger = NullLogger<OutboxDrainWorker>.Instance;

    var ex1 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: null!, instanceProvider: instance, drainChannel: drainChannel, completionChannel: completion, failureChannel: failure, options: options, jsonOptions: _jsonOpts, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex1!.ParamName).IsEqualTo("scopeFactory");

    var ex2 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: null!, drainChannel: drainChannel, completionChannel: completion, failureChannel: failure, options: options, jsonOptions: _jsonOpts, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex2!.ParamName).IsEqualTo("instanceProvider");

    var ex3 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: instance, drainChannel: null!, completionChannel: completion, failureChannel: failure, options: options, jsonOptions: _jsonOpts, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex3!.ParamName).IsEqualTo("drainChannel");

    var ex4 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: instance, drainChannel: drainChannel, completionChannel: null!, failureChannel: failure, options: options, jsonOptions: _jsonOpts, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex4!.ParamName).IsEqualTo("completionChannel");

    var ex5 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: instance, drainChannel: drainChannel, completionChannel: completion, failureChannel: null!, options: options, jsonOptions: _jsonOpts, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex5!.ParamName).IsEqualTo("failureChannel");


    var ex7 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: instance, drainChannel: drainChannel, completionChannel: completion, failureChannel: failure, options: null!, jsonOptions: _jsonOpts, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: new FixedWidthGovernor(1), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex7!.ParamName).IsEqualTo("options");

    var ex8 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: instance, drainChannel: drainChannel, completionChannel: completion, failureChannel: failure, options: options, jsonOptions: null!, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex8!.ParamName).IsEqualTo("jsonOptions");

    var ex9 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: instance, drainChannel: drainChannel, completionChannel: completion, failureChannel: failure, options: options, jsonOptions: _jsonOpts, logger: null!, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(ex9!.ParamName).IsEqualTo("logger");

    var ex10 = await Assert.That(() =>
      new OutboxDrainWorker(scopeFactory: scopeFactory, instanceProvider: instance, drainChannel: drainChannel, completionChannel: completion, failureChannel: failure, options: options, jsonOptions: _jsonOpts, logger: logger, publishStrategy: NullMessagePublishStrategy.Instance, lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(), receptorRegistry: new PermissiveReceptorRegistryQuery(), runtimeReceptorRegistry: NullReceptorRegistry.Instance, deadLetterStore: NullDeadLetterStore.Instance, generationProvider: new DefaultGenerationProvider(), governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value), leaseRenewalOptions: null!))
      .Throws<ArgumentNullException>();
    await Assert.That(ex10!.ParamName).IsEqualTo("leaseRenewalOptions");
  }

  /// <summary>
  /// Options defaults not already locked by V502DefaultsTests (which owns MaxOutboxAttempts):
  /// Enabled, MaxPerStream, MaxConcurrentStreams, SecurityContextTimeoutSeconds,
  /// PublishTimeoutSeconds, and a non-null Batcher policy.
  /// </summary>
  [Test]
  public async Task OutboxDrainWorkerOptions_Defaults_MatchDocumentedValuesAsync() {
    var options = new OutboxDrainWorkerOptions();

    await Assert.That(options.Enabled).IsTrue()
      .Because("Phase H step 4b made the drain worker the active outbox publish path by default");
    await Assert.That(options.MaxPerStream).IsEqualTo(100);
    await Assert.That(options.MaxConcurrentStreams).IsEqualTo(16);
    await Assert.That(options.SecurityContextTimeoutSeconds).IsEqualTo(10);
    await Assert.That(options.PublishTimeoutSeconds).IsEqualTo(60)
      .Because("the transport publish timeout defaults on (60s) so every consumer gets stuck-SDK protection out of the box");
    await Assert.That(options.Batcher).IsNotNull();
  }
}
