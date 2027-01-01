// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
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
using Whizbang.Core.Security;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Coverage for <see cref="OutboxDrainWorker"/> paths the primary suites (<see
/// cref="OutboxDrainWorkerTests"/>, <see cref="OutboxDrainWorkerGapTests"/>, <see
/// cref="OutboxDrainWorkerLifecycleFailureTests"/>, <see cref="SecurityContextTimeoutTests"/>,
/// <see cref="PublishTimeoutTests"/>) don't reach: cancellation observed during the startup
/// local-service-id lookup, the loop-until-empty inner path's own zero-row confirmation exit and
/// duplicate-refetch skip, cancellation landing exactly at the inner loop's own iteration
/// boundary, the bulk publish path's security-context SUCCESS branch (receptor invoker
/// resolution), the singular publish path's security-context TIMEOUT branch, the abandoned-
/// publish-task observe-only continuations on both publish paths actually running, and the
/// lifecycle-stage helper's event-store-only (null destination) skip.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
[NotInParallel("WhizbangBackgroundServiceTests")]
public partial class OutboxDrainWorkerCoverageTests {

  // --- fakes: channels / instance provider ---

  private sealed class DrainChannel : IOutboxDrainChannel {
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _drained = new();
    public ChannelReader<Guid> Reader => _channel.Reader;
    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) => _channel.Writer.WriteAsync(streamId, cancellationToken);
    public bool TryWrite(Guid streamId) => _channel.Writer.TryWrite(streamId);

    /// <summary>
    /// Completes when the worker releases <paramref name="streamId"/>'s draining marker: the
    /// worker does that only after the stream's drain has returned, so every fetch and publish
    /// the drain was going to make has already happened. A test that asserts on fetch or publish
    /// counts waits on this, not on a count, because a count can still move after it is reached.
    /// </summary>
    public Task Drained(Guid streamId) => _drainedSignal(streamId).Task;

    public void MarkDrained(Guid streamId) => _drainedSignal(streamId).TrySetResult();

    private TaskCompletionSource _drainedSignal(Guid streamId) =>
      _drained.GetOrAdd(streamId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
  }

  private sealed class CompletionChannel : IOutboxCompletionChannel {
    public ConcurrentBag<Guid> AllIds { get; } = [];
    public ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default) {
      AllIds.Add(outboxMessageId);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class FailureChannel : IFailureChannel {
    public ConcurrentBag<MessageFailure> All { get; } = [];
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Add(failure);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class ServiceInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "coverage-test-svc";
    public string HostName => "coverage-test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }

  // --- fakes: coordinators ---

  /// <summary>
  /// Base coordinator relying on <see cref="IWorkCoordinator"/>'s own default bodies for every
  /// member <see cref="OutboxDrainWorker"/> doesn't call — it only ever calls
  /// <see cref="IWorkCoordinator.GetLocalServiceIdAsync"/> and the byte-budgeted
  /// <see cref="IWorkCoordinator.FetchOutboxBatchAsync(IReadOnlyList{Guid},Guid,int,long?,CancellationToken)"/>
  /// overload, so only those two need overriding per scenario.
  /// </summary>
  // Extends the shared NoOpWorkCoordinator rather than reimplementing IWorkCoordinator: the
  // interface has many members this test does not care about, and re-declaring them here would
  // break every time one is added.
  private class CoordinatorBase : NoOpWorkCoordinator, IWorkCoordinator {
    public virtual Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream, long? maxBytes, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<OutboxBatchRow>>([]);

    // Declared virtual here (rather than left to IWorkCoordinator's own default body) so a
    // derived fake can actually override it: a same-named method added only on a subclass does
    // NOT participate in interface dispatch unless the base class's own implementation is
    // virtual — calls through the IWorkCoordinator-typed reference DI hands to the worker would
    // otherwise still resolve to the interface's default and silently skip the override.
    public virtual Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(Guid.Empty);
  }

  /// <summary>Consumes returned rows on each fetch — mimics post-completion DELETE, so a
  /// backlog that is an exact multiple of the per-stream cap eventually returns zero rows.</summary>
  private sealed class ConsumingCoordinator : CoordinatorBase {
    public Dictionary<Guid, List<OutboxBatchRow>> RowsByStream { get; } = [];
    public int FetchCalls;
    public override Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream, long? maxBytes, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref FetchCalls);
      var result = new List<OutboxBatchRow>();
      lock (RowsByStream) {
        foreach (var sid in streamIds) {
          if (RowsByStream.TryGetValue(sid, out var rows)) {
            var taken = rows.Take(maxPerStream).ToList();
            result.AddRange(taken);
            rows.RemoveRange(0, taken.Count);
          }
        }
      }
      return Task.FromResult<IReadOnlyList<OutboxBatchRow>>(result);
    }
  }

  /// <summary>Returns the SAME fixed row set on every call — never consumes — so a refetch at
  /// the exact per-stream cap always looks identical to the previous fetch.</summary>
  private sealed class StaticRowsCoordinator : CoordinatorBase {
    public List<OutboxBatchRow> Rows { get; } = [];
    public int FetchCalls;
    public override Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream, long? maxBytes, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref FetchCalls);
      return Task.FromResult<IReadOnlyList<OutboxBatchRow>>([.. Rows.Take(maxPerStream)]);
    }
  }

  /// <summary>
  /// A coordinator whose successive fetch responses are individually scripted, with an optional
  /// <see cref="AfterCall"/> hook that runs once a call's response is computed but before it's
  /// returned — lets a test cancel the worker's token at the exact point a real host would still
  /// be racing the next fetch.
  /// </summary>
  private sealed class ScriptedCoordinator : CoordinatorBase {
    private readonly List<Func<IReadOnlyList<Guid>, IReadOnlyList<OutboxBatchRow>>> _responses = [];
    public int FetchCalls;
    public Action<int>? AfterCall { get; set; }
    public void Enqueue(Func<IReadOnlyList<Guid>, IReadOnlyList<OutboxBatchRow>> respond) => _responses.Add(respond);
    public override Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream, long? maxBytes, CancellationToken cancellationToken = default) {
      var n = Interlocked.Increment(ref FetchCalls);
      IReadOnlyList<OutboxBatchRow> response = n <= _responses.Count ? _responses[n - 1](streamIds) : [];
      AfterCall?.Invoke(n);
      return Task.FromResult(response);
    }
  }

  /// <summary>Simulates the local-service-identity lookup itself observing a stopping-token
  /// driven cancellation before the worker ever reaches its main drain loop.</summary>
  private sealed class CoordinatorCancelsIdentityLookup(Action? onLookup = null) : CoordinatorBase {
    public int FetchCalls;
    public TaskCompletionSource Fetched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream, long? maxBytes, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref FetchCalls);
      Fetched.TrySetResult();
      return Task.FromResult<IReadOnlyList<OutboxBatchRow>>([]);
    }
    public override Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) {
      onLookup?.Invoke();
      return Task.FromException<Guid>(new OperationCanceledException("canceled during the identity lookup"));
    }
  }

  // --- fakes: publish strategies ---

  private sealed class PublishStrategy : IMessagePublishStrategy {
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

  /// <summary>Fails the test loudly (via a propagated exception) if publish is ever reached —
  /// used to prove an early-return branch truly short-circuits before publishing.</summary>
  private sealed class ThrowIfCalledPublishStrategy : IMessagePublishStrategy {
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("PublishAsync must not be called in this scenario");
  }

  private sealed class BulkSuccessStrategy : IMessagePublishStrategy {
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

  /// <summary>Bulk strategy whose <see cref="PublishBatchAsync"/> returns a task the test faults
  /// manually, on its own schedule, after the worker has already abandoned it via timeout.</summary>
  private sealed class HangingBulkStrategyManualFault(TaskCompletionSource<IReadOnlyList<MessagePublishResult>> tcs) : IMessagePublishStrategy {
    public bool SupportsBulkPublish => true;
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("PublishAsync must not be called on a bulk-capable strategy");
    public Task<IReadOnlyList<MessagePublishResult>> PublishBatchAsync(IReadOnlyList<OutboxWork> workItems, CancellationToken cancellationToken) => tcs.Task;
  }

  /// <summary>Singular counterpart of <see cref="HangingBulkStrategyManualFault"/>.</summary>
  private sealed class HangingSingleStrategyManualFault(TaskCompletionSource<MessagePublishResult> tcs) : IMessagePublishStrategy {
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) => tcs.Task;
  }

  // --- fakes: lifecycle / security context ---

  private sealed class PassthroughDeserializer : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => envelope.Payload;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => envelope.Payload;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => jsonBytes;
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => jsonElement;
  }

  /// <summary>Simulates a consumer's hung provider — blocks until its own cancellation token
  /// fires. Slice 5a's per-call timeout must trigger that cancellation; without it, this hangs
  /// forever and the test times out.</summary>
  private sealed class HangingSecurityContextProvider : IMessageSecurityContextProvider {
    public async ValueTask<IScopeContext?> EstablishContextAsync(
        IMessageEnvelope envelope, IServiceProvider scopedProvider, CancellationToken cancellationToken = default) {
      await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
      return null;
    }
  }

  private sealed class CapturingReceptorInvoker : IReceptorInvoker {
    private readonly List<LifecycleStage> _stages = [];
    private readonly Lock _lock = new();
    public List<LifecycleStage> Stages {
      get { lock (_lock) { return [.. _stages]; } }
    }
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      lock (_lock) { _stages.Add(stage); }
      return ValueTask.CompletedTask;
    }
  }

  // --- helpers ---

  /// <summary>
  /// The work a drained row publishes says whether the row is an event, so the transport routes an event by the
  /// topic the dispatcher chose rather than by what its type name looks like.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task DrainedWork_CarriesWhetherTheRowIsAnEventAsync(bool isEvent) {
    var streamId = (Guid)TrackedGuid.New();
    var coord = new ConsumingCoordinator();
    coord.RowsByStream[streamId] = [_row((Guid)TrackedGuid.New(), streamId) with { IsEvent = isEvent }];
    var drainChannel = new DrainChannel();
    var publish = new PublishStrategy { TargetCount = 1 };
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var options = Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 50 });
    var worker = new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: drainChannel,
      completionChannel: new CompletionChannel(),
      failureChannel: new FailureChannel(),
      options: options,
      jsonOptions: _jsonOpts,
      logger: NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish,
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor(options.Value),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);
    // The stream's drain having returned, not the first publish: nothing may still be in flight
    // when the published set is asserted on.
    await drainChannel.Drained(streamId).WaitAsync(TimeSpan.FromSeconds(30));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* teardown */ }

    await Assert.That(publish.Published.Single().IsEvent).IsEqualTo(isEvent)
      .Because("the transport needs the row's kind to route an event to its topic");
  }

  private static readonly JsonSerializerOptions _jsonOpts = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

  private static OutboxBatchRow _row(Guid messageId, Guid streamId, int attempts = 0) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
    };
    var typeInfo = _jsonOpts.GetTypeInfo(typeof(MessageEnvelope<JsonElement>))
      ?? throw new InvalidOperationException("Test setup: no JsonTypeInfo for MessageEnvelope<JsonElement>");
    var envelopeJson = JsonSerializer.Serialize(envelope, typeInfo);
    return new OutboxBatchRow {
      MessageId = messageId,
      StreamId = streamId,
      Destination = "coverage-test-topic",
      MessageType = "TestMessage",
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName ?? "MessageEnvelope",
      EventData = envelopeJson,
      Metadata = "{}",
      Scope = null,
      Status = 1,
      Attempts = attempts,
      PartitionNumber = 0,
      IsEvent = false,
    };
  }

  private static OutboxWork _work(Guid messageId, string? destination) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
    };
    return new OutboxWork {
      MessageId = messageId,
      Destination = destination,
      MessageType = "TestMessage",
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName ?? "MessageEnvelope",
      Envelope = envelope,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
    };
  }

  private static OutboxDrainWorker _buildDirectCallWorker(
      IFailureChannel failure,
      IOutboxCompletionChannel? completion = null,
      IMessagePublishStrategy? publish = null,
      OutboxDrainWorkerOptions? options = null,
      ILifecycleMessageDeserializer? deserializer = null,
      IServiceProvider? sp = null,
      IReceptorRegistry? runtimeReceptorRegistry = null,
      ILogger<OutboxDrainWorker>? logger = null) {
    sp ??= new ServiceCollection().BuildServiceProvider();
    return new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: new DrainChannel(),
      completionChannel: completion ?? new CompletionChannel(),
      failureChannel: failure,
      options: Options.Create(options ?? new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      jsonOptions: _jsonOpts,
      logger: logger ?? NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish ?? new ThrowIfCalledPublishStrategy(),
      lifecycleMessageDeserializer: deserializer ?? new JsonLifecycleMessageDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: runtimeReceptorRegistry ?? NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor((Options.Create(options ?? new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 })).Value),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()));
  }

  // --- tests ---

  /// <summary>
  /// If cancellation observed during the local-service-identity lookup regressed, a shutting-
  /// down worker would fall through into the main drain loop with an uninitialized
  /// _localServiceId instead of exiting cleanly — publishing could start using half-initialized
  /// worker state during shutdown rather than the worker simply stopping.
  /// </summary>
  [Test]
  public async Task ExecuteAsync_LocalServiceIdLookupObservesCancellation_ReturnsBeforeDrainingAsync() {
    using var cts = new CancellationTokenSource();
    var coord = new CoordinatorCancelsIdentityLookup(cts.Cancel);
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();

    var worker = _identityLookupWorker(sp, new DrainChannel());
    await worker.StartAsync(cts.Token);

    await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    await Assert.That(worker.ExecuteTask.IsCompleted).IsTrue()
      .Because("an OperationCanceledException from the identity lookup must end the worker, not hang");
    await Assert.That(worker.ExecuteTask.IsFaulted).IsFalse()
      .Because("the cancellation is caught and returned from cleanly, never surfaced as a fault");
    await Assert.That(coord.FetchCalls).IsEqualTo(0)
      .Because("returning before the main loop means FetchOutboxBatchAsync must never be reached");

    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }
  }

  /// <summary>
  /// #3445: a lookup that ends canceled with no stop (a command that timed out) is a failed lookup, which the worker
  /// already survives by publishing with an empty source id and asking again. Taken for the stop, it ended the worker
  /// before it drained anything, and nothing was published until a restart.
  /// </summary>
  [Test]
  public async Task ExecuteAsync_LocalServiceIdLookupCanceledWithoutAStop_StillDrainsAsync() {
    var coord = new CoordinatorCancelsIdentityLookup();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    await using var sp = services.BuildServiceProvider();
    var drain = new DrainChannel();
    using var worker = _identityLookupWorker(sp, drain);

    await worker.StartAsync(CancellationToken.None);
    await drain.WriteAsync((Guid)TrackedGuid.New());
    await Task.WhenAny(coord.Fetched.Task, worker.ExecuteTask!);
    var ended = worker.ExecuteTask!.IsCompleted;
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(ended).IsFalse();
    await Assert.That(coord.Fetched.Task.IsCompleted).IsTrue();
  }

  private static OutboxDrainWorker _identityLookupWorker(IServiceProvider sp, DrainChannel drain) =>
    new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: drain,
      completionChannel: new CompletionChannel(),
      failureChannel: new FailureChannel(),
      options: Options.Create(new OutboxDrainWorkerOptions { Enabled = true }),
      jsonOptions: _jsonOpts,
      logger: NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: new ThrowIfCalledPublishStrategy(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor((Options.Create(new OutboxDrainWorkerOptions { Enabled = true })).Value),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()));

  /// <summary>
  /// If this early exit regressed, a stream whose backlog is an exact multiple of MaxPerStream
  /// would mishandle the confirmation fetch that legitimately returns zero rows — either looping
  /// on wasted fetches or failing to recognize the stream as fully drained.
  /// </summary>
  [Test]
  public async Task DrainStreamInner_ConfirmationFetchReturnsZeroRows_ExitsCleanlyAsync() {
    var streamId = (Guid)TrackedGuid.New();
    const int maxPerStream = 50;
    var msgs = Enumerable.Range(0, maxPerStream * 2).Select(_ => (Guid)TrackedGuid.New()).ToArray();

    var coord = new ConsumingCoordinator();
    coord.RowsByStream[streamId] = [.. msgs.Select(m => _row(m, streamId))];

    var drainChannel = new DrainChannel();
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var publish = new PublishStrategy { TargetCount = msgs.Length };
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();

    var worker = new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: drainChannel,
      completionChannel: completion,
      failureChannel: failure,
      options: Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = maxPerStream }),
      jsonOptions: _jsonOpts,
      logger: NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish,
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor((Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = maxPerStream })).Value),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);

    // The last publish lands inside the second page, BEFORE the worker loops back for the
    // confirmation fetch this test is about. Waiting on the publish count and then canceling
    // let the worker see the cancellation at its loop boundary and skip that fetch (#2085).
    // The drain having returned is the transition that follows the confirmation fetch.
    await drainChannel.Drained(streamId).WaitAsync(TimeSpan.FromSeconds(30));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(publish.Published.Count).IsEqualTo(msgs.Length)
      .Because("every claimed row must publish exactly once even when the backlog is an exact multiple of the per-stream cap");
    await Assert.That(coord.FetchCalls).IsEqualTo(3)
      .Because("2 saturating fetches (100 rows / 50 cap) plus one confirmation fetch that returns zero rows — the exact branch under test");
  }

  /// <summary>
  /// If the seen-set dedup regressed, a stream whose completion-flush lags behind the drain
  /// would re-publish the same messages every time a refetch races ahead of the DELETE, turning
  /// a completion-flush lag into a duplicate-delivery storm.
  /// </summary>
  [Test]
  public async Task DrainStreamInner_RefetchAtExactCapReturnsSameRows_SkipsAlreadySeenAndExitsAsync() {
    var streamId = (Guid)TrackedGuid.New();
    const int maxPerStream = 5;
    var msgs = Enumerable.Range(0, maxPerStream).Select(_ => (Guid)TrackedGuid.New()).ToArray();

    var coord = new StaticRowsCoordinator();
    coord.Rows.AddRange(msgs.Select(m => _row(m, streamId)));

    var drainChannel = new DrainChannel();
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var publish = new PublishStrategy { TargetCount = maxPerStream };
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();

    var worker = new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: drainChannel,
      completionChannel: completion,
      failureChannel: failure,
      options: Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = maxPerStream }),
      jsonOptions: _jsonOpts,
      logger: NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish,
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor((Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = maxPerStream })).Value),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);

    // The drain having returned, which it does only after the re-fetch that finds nothing but
    // already-seen rows: a spurious re-publish would already have happened by then. A fixed delay
    // here only hoped the re-fetch had run (#2085).
    await drainChannel.Drained(streamId).WaitAsync(TimeSpan.FromSeconds(30));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(publish.Published.Count).IsEqualTo(maxPerStream)
      .Because("the same 5 rows returned again on refetch must never be re-published");
    await Assert.That(coord.FetchCalls).IsEqualTo(2)
      .Because("prefetch (5 rows, saturating) plus one inner re-fetch that finds only already-seen duplicates and exits");
  }

  /// <summary>
  /// If the inner loop only re-checked cancellation somewhere other than its own iteration
  /// boundary, a canceled shutdown mid-drain would keep issuing fetches for a stream with a long
  /// backlog instead of stopping at the next natural boundary — ignoring host shutdown.
  /// </summary>
  [Test]
  public async Task DrainStreamInner_CanceledBetweenInnerFetches_StopsAtNextIterationBoundaryAsync() {
    var streamId = (Guid)TrackedGuid.New();
    const int maxPerStream = 2;
    var firstPassMsgs = Enumerable.Range(0, maxPerStream).Select(_ => (Guid)TrackedGuid.New()).ToArray();
    var secondPassMsgs = Enumerable.Range(0, maxPerStream).Select(_ => (Guid)TrackedGuid.New()).ToArray();

    var coord = new ScriptedCoordinator();
    using var cts = new CancellationTokenSource();
    // Prefetch (the batch-level fetch): saturates the cap, handing the stream to the inner loop.
    coord.Enqueue(_ => [.. firstPassMsgs.Select(m => _row(m, streamId))]);
    // Inner loop's own first fetch: also saturates the cap — the loop would normally go around
    // again, except cancellation lands right after this call resolves.
    coord.Enqueue(_ => [.. secondPassMsgs.Select(m => _row(m, streamId))]);
    coord.AfterCall = call => {
      if (call == 2) {
        cts.Cancel();
      }
    };

    var drainChannel = new DrainChannel();
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var publish = new PublishStrategy { TargetCount = maxPerStream * 2 };
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();

    var worker = new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: drainChannel,
      completionChannel: completion,
      failureChannel: failure,
      options: Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = maxPerStream }),
      jsonOptions: _jsonOpts,
      logger: NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish,
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor((Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = maxPerStream })).Value),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()));

    await worker.StartAsync(cts.Token);
    await drainChannel.WriteAsync(streamId);

    // The worker's own completion is the signal — how much of the second page lands before
    // cancellation is observed is a scheduling detail, not something to assert an exact count on.
    await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    await Assert.That(worker.ExecuteTask.IsCompleted).IsTrue();
    await Assert.That(worker.ExecuteTask.IsFaulted).IsFalse()
      .Because("the inner loop ending via its own while-condition on cancellation must still shut the worker down cleanly");

    await Assert.That(coord.FetchCalls).IsEqualTo(2)
      .Because("once canceled, the loop must stop at the next iteration boundary rather than issuing a further fetch");
    await Assert.That(publish.Published.Count).IsGreaterThanOrEqualTo(maxPerStream)
      .Because("the first page was already in hand and fully published before cancellation could be observed");

    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }
  }

  /// <summary>
  /// If the bulk path's security-context SUCCESS branch regressed — e.g. failing to fetch the
  /// receptor invoker after establishing context — every row with both a resolvable typed
  /// envelope and a destination would silently skip its Pre/PostOutbox lifecycle stages even
  /// though nothing failed: an invisible feature regression with no error and no log line.
  /// </summary>
  [Test]
  public async Task PublishBulkAsync_SecurityContextSucceeds_ResolvesReceptorInvokerAndFiresLifecycleAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var invoker = new CapturingReceptorInvoker();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IReceptorInvoker>(invoker);
    var sp = services.BuildServiceProvider();

    var worker = _buildDirectCallWorker(
      failure,
      completion: completion,
      publish: new BulkSuccessStrategy(),
      deserializer: new PassthroughDeserializer(),
      sp: sp);

    var messageId = (Guid)TrackedGuid.New();
    var row = _row(messageId, (Guid)TrackedGuid.New());

    await worker.PublishBulkAsync([row], CancellationToken.None);

    await Assert.That(failure.All).IsEmpty()
      .Because("a fast-succeeding security context establishment must never be treated as a timeout");
    await Assert.That(invoker.Stages).Contains(LifecycleStage.PreOutboxInline)
      .Because("resolving the receptor invoker after a successful security-context establishment must let PreOutbox lifecycle fire");
    await Assert.That(completion.AllIds).Contains(messageId)
      .Because("the row must still complete normally once lifecycle and publish succeed");
  }

  /// <summary>
  /// If this early return regressed, a hung consumer-side IMessageSecurityContextProvider would
  /// let the singular publish path fall through to PublishAsync anyway — defeating the entire
  /// point of the timeout this branch enforces (the production incident this guarded against).
  /// </summary>
  [Test]
  public async Task PublishOneAsync_SecurityContextTimesOut_ReturnsWithoutPublishingAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IMessageSecurityContextProvider>(new HangingSecurityContextProvider());
    var sp = services.BuildServiceProvider();

    var worker = _buildDirectCallWorker(
      failure,
      completion: completion,
      publish: new ThrowIfCalledPublishStrategy(),
      options: new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, SecurityContextTimeoutSeconds = 1 },
      deserializer: new PassthroughDeserializer(),
      sp: sp);

    var row = _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());

    await worker.PublishOneAsync(row, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(failure.All.Count).IsEqualTo(1)
      .Because("a timed-out security-context establishment must enqueue exactly one failure for the row");
    await Assert.That(failure.All.Single().Reason).IsEqualTo(MessageFailureReason.SecurityContextEstablishmentFailure);
    await Assert.That(completion.AllIds).IsEmpty()
      .Because("a row that never reaches publish must never be marked complete");
  }

  /// <summary>
  /// If this observe-only continuation regressed, an abandoned PublishBatchAsync call that later
  /// faults after its own timeout already fired would surface as an UnobservedTaskException at
  /// GC time — turning an already-handled timeout into a process-level exception on a completely
  /// unrelated stack, long after anyone was watching for it.
  /// </summary>
  [Test]
  public async Task PublishBulkAsync_AbandonedPublishTaskLaterFaults_NoUnobservedTaskExceptionAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var tcs = new TaskCompletionSource<IReadOnlyList<MessagePublishResult>>();
    var strategy = new HangingBulkStrategyManualFault(tcs);

    var worker = _buildDirectCallWorker(
      failure,
      completion: completion,
      publish: strategy,
      options: new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, PublishTimeoutSeconds = 1 });

    var row = _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());

    var bulkTask = worker.PublishBulkAsync([row], CancellationToken.None);
    await bulkTask.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(failure.All.Count).IsEqualTo(1)
      .Because("sanity check: the timeout path must already have routed the row to the failure channel before we fault the abandoned task");

    var marker = $"outbox-bulk-abandon-{Guid.NewGuid():N}";
    var unobserved = new List<UnobservedTaskExceptionEventArgs>();
    void OnUnobserved(object? s, UnobservedTaskExceptionEventArgs e) {
      if (e.Exception?.Flatten().InnerExceptions.Any(x => x.Message == marker) == true) {
        unobserved.Add(e);
      }
    }
    TaskScheduler.UnobservedTaskException += OnUnobserved;
    try {
      tcs.SetException(new InvalidOperationException(marker));
      GC.Collect();
      GC.WaitForPendingFinalizers();
      GC.Collect();
    } finally {
      TaskScheduler.UnobservedTaskException -= OnUnobserved;
    }

    await Assert.That(unobserved).IsEmpty()
      .Because("the worker's observe-only continuation on the abandoned bulk publish task must mark its eventual exception observed");
  }

  /// <summary>
  /// Singular-path counterpart of the bulk abandoned-task test above — the two publish paths
  /// wrap their own separate abandoned-task continuations, so one regressing independently of
  /// the other would otherwise go unnoticed.
  /// </summary>
  [Test]
  public async Task PublishOneAsync_AbandonedPublishTaskLaterFaults_NoUnobservedTaskExceptionAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var tcs = new TaskCompletionSource<MessagePublishResult>();
    var strategy = new HangingSingleStrategyManualFault(tcs);

    var worker = _buildDirectCallWorker(
      failure,
      completion: completion,
      publish: strategy,
      options: new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, PublishTimeoutSeconds = 1 });

    var row = _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());

    var singularTask = worker.PublishOneAsync(row, CancellationToken.None);
    await singularTask.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(failure.All.Count).IsEqualTo(1)
      .Because("sanity check: the singular timeout path must already have routed the row to the failure channel before we fault the abandoned task");

    var marker = $"outbox-single-abandon-{Guid.NewGuid():N}";
    var unobserved = new List<UnobservedTaskExceptionEventArgs>();
    void OnUnobserved(object? s, UnobservedTaskExceptionEventArgs e) {
      if (e.Exception?.Flatten().InnerExceptions.Any(x => x.Message == marker) == true) {
        unobserved.Add(e);
      }
    }
    TaskScheduler.UnobservedTaskException += OnUnobserved;
    try {
      tcs.SetException(new InvalidOperationException(marker));
      GC.Collect();
      GC.WaitForPendingFinalizers();
      GC.Collect();
    } finally {
      TaskScheduler.UnobservedTaskException -= OnUnobserved;
    }

    await Assert.That(unobserved).IsEmpty()
      .Because("the worker's observe-only continuation on the abandoned singular publish task must mark its eventual exception observed");
  }

  /// <summary>
  /// If this early return regressed, an event-store-only row (no transport destination) would
  /// fire Pre/PostOutbox lifecycle stages meant only for messages that actually transit a
  /// transport — receptors would see phantom invocations for rows that never left the event
  /// store.
  /// </summary>
  [Test]
  public async Task InvokeOutboxLifecycleStageAsync_EventStoreOnlyDestination_SkipsStageAsync() {
    var failure = new FailureChannel();
    var worker = _buildDirectCallWorker(failure);
    var invoker = new CapturingReceptorInvoker();
    var messageId = (Guid)TrackedGuid.New();
    var work = _work(messageId, destination: null);

    await worker.InvokeOutboxLifecycleStageAsync(
      work, work.Envelope, invoker,
      LifecycleStage.PreOutboxDetached, LifecycleStage.PreOutboxInline,
      "PreOutbox", CancellationToken.None);

    await Assert.That(invoker.Stages).IsEmpty()
      .Because("an event-store-only message (null destination) must never invoke transport-side lifecycle stages");
    await Assert.That(failure.All).IsEmpty();
  }

  // ============================================================
  // The runtime-receptor lookup
  // ============================================================

  // The drain worker decides whether to fire outbox lifecycle stages by asking the runtime
  // registry about the type it resolved from the row's wire type name. That resolution returns
  // null for any type whose assembly is not loaded in this process — routine for a service that
  // relays another domain's events. Without the guard the lookup would throw inside the registry
  // and fault the drain of an otherwise perfectly publishable row.
  [Test]
  public async Task RuntimeHasReceptors_UnresolvedMessageType_ReportsNoReceptorsWithoutAskingTheRegistryAsync() {
    var runtimeRegistry = new AlwaysReceptorRegistry();
    var worker = _buildDirectCallWorker(
      failure: new FailureChannel(),
      runtimeReceptorRegistry: runtimeRegistry);

    var forUnresolvedType = worker.RuntimeHasReceptors(null, LifecycleStage.PostOutboxDetached);

    await Assert.That(forUnresolvedType).IsFalse()
      .Because("a wire type name this service cannot resolve has no runtime receptors by definition");
    await Assert.That(runtimeRegistry.Questions).IsEmpty()
      .Because("the guard has to answer before the registry is asked; this registry throws on a null "
        + "type, which is exactly what the callers would hit without it");

    var forResolvedType = worker.RuntimeHasReceptors(typeof(OutboxDrainWorkerCoverageTests), LifecycleStage.PostOutboxDetached);
    await Assert.That(forResolvedType).IsTrue()
      .Because("the registry reports a receptor for every type it is asked about, so the false above "
        + "is the guard's answer rather than an empty registry's");
    await Assert.That(runtimeRegistry.Questions.Count).IsEqualTo(1)
      .Because("exactly one lookup reached the registry — the resolved one");
  }
}
