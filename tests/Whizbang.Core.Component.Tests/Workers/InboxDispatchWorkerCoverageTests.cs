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
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Coverage-round-23 tests for <see cref="InboxDispatchWorker"/>. Targets: the schema-gate
/// cancellation return in <c>ExecuteAsync</c>; the Debug-gated PERF diagnostic in
/// <c>_processOneAsync</c>'s <c>finally</c> (crossed deterministically via an injected
/// <see cref="Microsoft.Extensions.Time.Testing.FakeTimeProvider"/>, not a real delay); the
/// "row already gone" idempotent no-op in both composite dead-letter call sites
/// (<c>_fanoutCompositeAsync</c> and <c>_deadLetterCompositeAsync</c>); the pre-fanout hook's
/// no-receptor early return and its PreInboxInline invocation branch in
/// <c>_invokePreFanoutHookAsync</c>; and the "perspective registry is non-empty but nothing
/// matches this event" fallthrough in <c>_hasNoPerspectives</c>.
/// </summary>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class InboxDispatchWorkerCoverageTests {

  // ============================================================
  // Test fakes
  // ============================================================

  private sealed class FakeInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "test-svc";
    public string HostName => "test-host";
    public int ProcessId => 42;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  private sealed class FakeInboxChannelWriter : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    public ConcurrentBag<Guid> RemovedInFlight { get; } = [];
    // Fires with the FIRST message id ever released via RemoveInFlight — a deterministic signal
    // for tests asserting a terminal no-op path released its in-flight guard.
    public TaskCompletionSource<Guid> RemovedInFlightFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) {
      RemovedInFlight.Add(messageId);
      RemovedInFlightFirst.TrySetResult(messageId);
    }
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class FakeHandlerCommitChannel : IInboxHandlerCommitChannel {
    public TaskCompletionSource<HandlerCommitRequest> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentBag<HandlerCommitRequest> All { get; } = [];
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      All.Add(request);
      First.TrySetResult(request);
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>Handler-commit channel that advances an injected <see cref="Microsoft.Extensions.Time.Testing.FakeTimeProvider"/>
  /// by a fixed, comfortably-over-threshold amount on every enqueue — simulates real dispatch cost
  /// deterministically, without a real delay, so the &gt;100ms PERF log gate can be crossed.</summary>
  private sealed class TimeAdvancingHandlerCommitChannel(Microsoft.Extensions.Time.Testing.FakeTimeProvider timeProvider) : IInboxHandlerCommitChannel {
    public TaskCompletionSource<HandlerCommitRequest> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentBag<HandlerCommitRequest> All { get; } = [];
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      All.Add(request);
      timeProvider.Advance(TimeSpan.FromMilliseconds(150));
      First.TrySetResult(request);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class FakeFailureChannel : IFailureChannel {
    public TaskCompletionSource<MessageFailure> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentBag<(WorkCategory cat, MessageFailure f)> All { get; } = [];
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Add((category, failure));
      First.TrySetResult(failure);
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>Thread-safe recording logger, IsEnabled=true for all levels so Debug-gated
  /// branches execute (mirrors InboxDispatchWorkerGapTests' RecordingLogger).</summary>
  private sealed class RecordingLogger<T> : ILogger<T> {
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      Entries.Enqueue((logLevel, formatter(state, exception)));
    }
  }

  private sealed class NullScope : IDisposable {
    public static readonly NullScope Instance = new();
    public void Dispose() { }
  }

  // Minimal serializer for composite fan-out plumbing (mirrors InboxDispatchWorkerTests).
  private sealed class FakeEnvelopeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var aqn = envelope.Payload!.GetType().AssemblyQualifiedName!;
      var jsonEnv = new MessageEnvelope<JsonElement> {
        DispatchContext = envelope.DispatchContext,
        MessageId = envelope.MessageId,
        Payload = JsonElement.Parse("{}"),
        Hops = envelope.Hops?.ToList() ?? [],
      };
      return new SerializedEnvelope(jsonEnv, $"Whizbang.Core.Observability.MessageEnvelope`1[[{aqn}]], Whizbang.Core", aqn);
    }
    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) =>
      throw new NotSupportedException();
  }

  // Returns a fixed composite from DeserializeFromJsonElement so _resolveTypedEnvelope yields a
  // typed ICompositeEvent payload at the dispatch seam (mirrors InboxDispatchWorkerTests).
  private sealed class FakeCompositeDeserializer(ICompositeEvent composite) : ILifecycleMessageDeserializer {
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => composite;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => composite;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => composite;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => composite;
  }

  /// <summary>Returns the given composite ONLY for the one message type that opts in — every
  /// other message type gets its raw JsonElement payload back unchanged and takes the ordinary
  /// (non-composite) dispatch path. Lets a single worker/partition carry both a
  /// swallowed-already-gone composite row AND a normal row, proving the swallow doesn't stall
  /// the partition consumer's loop for the row queued behind it.</summary>
  private sealed class SelectiveDeserializer(string compositeMessageType, ICompositeEvent composite) : ILifecycleMessageDeserializer {
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) =>
      messageTypeName == compositeMessageType ? composite : jsonElement;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) =>
      DeserializeFromJsonElement(envelope.Payload, envelopeTypeName);
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => envelope.Payload;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => JsonElement.Parse(jsonBytes);
  }

  /// <summary>Pass-through deserializer for the (non-composite) perspective-gating test: the
  /// lifecycle path only needs a non-null typed envelope, not a specific payload type.</summary>
  private sealed class PassThroughLifecycleDeserializer : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => envelope.Payload;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => envelope.Payload;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => JsonElement.Parse(jsonBytes);
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => jsonElement;
  }

  private sealed record InnerImportEvent(string Id) : IEvent;

  private sealed class BulkComposite(params InnerImportEvent[] inner) : ICompositeEvent {
    public int MaxInnerEventsAllowed => 10_000;
    public IEnumerable<IMessage> InnerEvents => inner;
  }

  private sealed class OverCapComposite(int count) : ICompositeEvent {
    public int MaxInnerEventsAllowed => 1;
    public IEnumerable<IMessage> InnerEvents => Enumerable.Range(0, count).Select(i => (IMessage)new InnerImportEvent($"J-{i}"));
  }

  /// <summary>DLQ store whose MoveAsync reports the source row already gone (the documented
  /// null no-op) — drives the #571 already-terminal branch at both composite call sites.</summary>
  private sealed class NullMoveDeadLetterStore : IDeadLetterStore {
    public Task<Guid?> MoveAsync(Guid deadLetterId, string sourceTable, Guid sourceId,
        MessageFailureReason failureReason, string? errorText, Guid instanceId, string generation, CancellationToken ct = default)
      => Task.FromResult<Guid?>(null);
  }

  private sealed class FakeGenerationProvider : IGenerationProvider {
    public string GetGeneration() => "test-generation";
  }

  /// <summary>Records every (envelope, stage) invocation; never throws. All call sites in this
  /// file invoke it via a directly-awaited <c>ProcessOneInnerAsync</c> call, so by the time that
  /// await returns every synchronous-inline invocation has already been recorded — no separate
  /// completion signal is needed.</summary>
  private sealed class RecordingInvoker : IReceptorInvoker {
    public ConcurrentBag<LifecycleStage> Invoked { get; } = [];
    public ConcurrentBag<LifecycleStage> InvokedAsRepair { get; } = [];
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage,
        ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      Invoked.Add(stage);
      if (context?.IsRepair == true) {
        InvokedAsRepair.Add(stage);
      }
      return ValueTask.CompletedTask;
    }
  }

  // Registry that reports a receptor for PreInboxInline only — drives the pre-fanout hook's
  // "hasPre" branch in _invokePreFanoutHookAsync without opening the PostInboxInline branch
  // (already covered elsewhere).
  private sealed class PreInboxInlineOnlyRegistry : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => stage == LifecycleStage.PreInboxInline;
    public bool HasInboxHandler(string messageType) => true;
    public bool HasAnyConsumer(string messageType) => true;
  }

  /// <summary>Registry that reports a controllable list of perspectives (mirrors
  /// InboxDispatchWorkerLifecycleIntegrationTests' StubPerspectiveRunnerRegistry).</summary>
  private sealed class StubPerspectiveRunnerRegistry(
      IReadOnlyList<PerspectiveRegistrationInfo> perspectives) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => perspectives;
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private static InboxWork _makeWork(int attempts = 0, MessageProcessingStatus status = MessageProcessingStatus.Stored, Guid? id = null, string? messageType = null) {
    var msgId = id ?? (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    return new InboxWork {
      MessageId = msgId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(msgId),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox }
      },
      MessageType = messageType ?? "System.Text.Json.JsonElement, System.Text.Json",
      StreamId = streamId,
      PartitionNumber = 1,
      Attempts = attempts,
      Status = status,
      Flags = WorkBatchOptions.None,
    };
  }

  // ============================================================
  // Tests
  // ============================================================

  [Test]
  public async Task SlowDispatch_DebugLoggingEnabled_EmitsPerfDiagnosticLineAsync() {
    // This is the only per-message dispatch-latency signal broken down by message type available
    // to an operator without standing up metrics infrastructure. If this branch regressed to
    // never firing (or fired unconditionally, burying operators in noise on every fast message),
    // the "why is inbox slow" investigation loses its one per-event diagnostic trail.
    var instance = new FakeInstanceProvider();
    var inbox = new FakeInboxChannelWriter();
    var failure = new FakeFailureChannel();
    var fakeTime = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var handlerCommit = new TimeAdvancingHandlerCommitChannel(fakeTime);
    var logger = new RecordingLogger<InboxDispatchWorker>();

    var sp = new ServiceCollection().BuildServiceProvider();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: instance,
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: logger,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()),
      timeProvider: fakeTime);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    var work = _makeWork();
    await inbox.WriteAsync(work, cts.Token);

    // The clock advance happens synchronously inside EnqueueAsync (mid-dispatch); the finally
    // block's totalMs computation runs shortly after dispatch returns. Wait for the commit first,
    // then a short bounded poll for the log line to land (matches this file family's established
    // Stopwatch+Task.Yield idiom for post-completion continuations).
    await handlerCommit.First.Task.WaitAsync(TimeSpan.FromSeconds(5));

    (LogLevel Level, string Message)? perf = null;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (sw.Elapsed < TimeSpan.FromSeconds(5)) {
      var match = logger.Entries.FirstOrDefault(e => e.Message.StartsWith("PERF InboxDispatch", StringComparison.Ordinal));
      if (match.Message is not null) {
        perf = match;
        break;
      }
      await Task.Yield();
    }

    await Assert.That(perf.HasValue).IsTrue()
      .Because("crossing the >100ms threshold with Debug enabled must emit the PERF diagnostic line");
    await Assert.That(perf!.Value.Message).Contains(work.MessageId.ToString())
      .Because("the diagnostic must identify WHICH message was slow");
    await Assert.That(perf!.Value.Message).Contains(work.MessageType)
      .Because("per-type breakdown is the entire point of this line over the aggregate histogram");
    await Assert.That(handlerCommit.All.Any(r => r.InboxCompletion.MessageId == work.MessageId)).IsTrue()
      .Because("the perf diagnostic must not block or replace the actual dispatch commit");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task CompositeOverCap_DeadLetterRowAlreadyGone_ReleasesInFlightAndPartitionContinuesAsync() {
    // If the DLQ move's idempotent "already gone" result stopped being treated as terminal here,
    // a composite row deleted by a concurrent recovery pass would wedge in the in-flight guard
    // forever — and because this branch lives INSIDE the per-partition consumer's foreach loop,
    // every row queued behind it on that same partition would never get dispatched either.
    var instance = new FakeInstanceProvider();
    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    var failure = new FakeFailureChannel();
    var store = new NullMoveDeadLetterStore();

    const string compositeType = "Test.CompositeOverCap, Test";
    var composite = new OverCapComposite(5); // cap = 1 -> CapExceeded outcome
    var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new FakeEnvelopeSerializer())
      .BuildServiceProvider();

    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: instance,
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions { MaxConcurrentDispatch = 1 }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new SelectiveDeserializer(compositeType, composite),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: store,
      generationProvider: new FakeGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    var overCapWork = _makeWork(messageType: compositeType);
    await inbox.WriteAsync(overCapWork, cts.Token);

    var removedId = await inbox.RemovedInFlightFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await Assert.That(removedId).IsEqualTo(overCapWork.MessageId)
      .Because("already-gone is a terminal no-op — the in-flight guard must release even though no commit followed");
    await Assert.That(handlerCommit.All.Any(r => r.InboxCompletion.MessageId == overCapWork.MessageId)).IsFalse()
      .Because("already-gone bypasses the legacy mark-Published fallback entirely — it is neither a fresh dead-letter nor a normal completion");

    // The stream-affinity partition consumer's foreach loop must move on: a distinct, ordinary
    // row dispatched right after must still complete normally.
    var plainWork = _makeWork();
    await inbox.WriteAsync(plainWork, cts.Token);
    var routed = await handlerCommit.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await Assert.That(routed.InboxCompletion.MessageId).IsEqualTo(plainWork.MessageId)
      .Because("the swallow of an already-gone composite must not stall this partition's consumer loop for later work");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task CompositeOverConsumerBudget_DeadLetterRowAlreadyGone_ReleasesInFlightAndPartitionContinuesAsync() {
    // Same idempotent-no-op contract as the composite-cap path, but through the consumer-budget
    // refusal's OWN dead-letter call site (_deadLetterCompositeAsync): if this branch stopped
    // releasing the in-flight guard, a composite whose row a concurrent recovery pass already
    // deleted would wedge, stalling the rest of this partition exactly as the cap-path regression
    // would.
    var instance = new FakeInstanceProvider();
    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    var failure = new FakeFailureChannel();
    var store = new NullMoveDeadLetterStore();

    const string compositeType = "Test.CompositeOverBudget, Test";
    var composite = new BulkComposite(
      new InnerImportEvent("J-1"), new InnerImportEvent("J-2"), new InnerImportEvent("J-3"),
      new InnerImportEvent("J-4"), new InnerImportEvent("J-5")); // 5 children, own cap 10_000 -> Expanded
    var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new FakeEnvelopeSerializer())
      .BuildServiceProvider();

    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: instance,
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions {
        MaxConcurrentDispatch = 1,
        MaxCompositeChildrenPerExpansion = 2, // 5 children > 2 -> over budget
        EnforceCompositeExpansionBudget = true, // over budget + enforce -> refuse -> _deadLetterCompositeAsync
      }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new SelectiveDeserializer(compositeType, composite),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: store,
      generationProvider: new FakeGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    var overBudgetWork = _makeWork(messageType: compositeType);
    await inbox.WriteAsync(overBudgetWork, cts.Token);

    var removedId = await inbox.RemovedInFlightFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await Assert.That(removedId).IsEqualTo(overBudgetWork.MessageId)
      .Because("already-gone is terminal here too — the in-flight guard must release without a legacy fallback commit");
    await Assert.That(handlerCommit.All.Any(r => r.InboxCompletion.MessageId == overBudgetWork.MessageId)).IsFalse()
      .Because("no children and no legacy mark-Published — the row is already gone");

    var plainWork = _makeWork();
    await inbox.WriteAsync(plainWork, cts.Token);
    var routed = await handlerCommit.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await Assert.That(routed.InboxCompletion.MessageId).IsEqualTo(plainWork.MessageId)
      .Because("the swallow must not stall this partition's consumer loop for later work");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task CompositePreFanoutHook_NoReceptorRegisteredForEitherStage_SkipsHookAndStillFansOutAsync() {
    // If this early return regressed to always resolving/invoking the receptor for pre-fanout,
    // every composite on a service with no pre-fanout receptor would pay for opening the ambient
    // outbox collector and fan-out control for nothing — and a bug in that unconditional path
    // could smuggle a stray emitted event into commits that no receptor asked to produce.
    var invoker = new RecordingInvoker();
    var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new FakeEnvelopeSerializer())
      .AddSingleton<IReceptorInvoker>(invoker)
      .BuildServiceProvider();

    var composite = new BulkComposite(new InnerImportEvent("J-1"), new InnerImportEvent("J-2"));
    var handlerCommit = new FakeHandlerCommitChannel();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeInstanceProvider(),
      inboxChannelWriter: new FakeInboxChannelWriter(),
      handlerCommitChannel: handlerCommit,
      failureChannel: new FakeFailureChannel(),
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new FakeCompositeDeserializer(composite),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));
    // No receptorRegistry / runtimeReceptorRegistry supplied -> HasReceptors is never true for
    // either Pre/PostInboxInline, so the gate must close before touching the invoker at all.

    var work = _makeWork();
    await worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(invoker.Invoked.IsEmpty).IsTrue()
      .Because("with no receptor registered for Pre/PostInboxInline, the pre-fanout hook must never call the invoker");
    var routed = handlerCommit.All.Single();
    await Assert.That(routed.NewInboxMessages!.Count).IsEqualTo(2)
      .Because("skipping the hook must not skip the fan-out itself — children still commit");
    await Assert.That(routed.NewOutboxMessages is null || routed.NewOutboxMessages.Count == 0).IsTrue()
      .Because("no pre-fanout receptor ran, so nothing should ride along as an emitted outbox message");
  }

  [Test]
  public async Task CompositePreFanoutHook_PreInboxInlineReceptorRegistered_InvokesBeforeFanoutAsync() {
    // The pre-fanout hook exists so a receptor can validate/stamp a batch (or emit a durable
    // event) BEFORE any child row exists. If this invocation stopped firing when only
    // PreInboxInline (not PostInboxInline) is registered, a receptor written to run at
    // PreInboxInline would silently never see composite batches at all.
    var invoker = new RecordingInvoker();
    var registry = new PreInboxInlineOnlyRegistry();
    var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new FakeEnvelopeSerializer())
      .AddSingleton<IReceptorInvoker>(invoker)
      .BuildServiceProvider();

    var composite = new BulkComposite(new InnerImportEvent("J-1"), new InnerImportEvent("J-2"), new InnerImportEvent("J-3"));
    var handlerCommit = new FakeHandlerCommitChannel();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeInstanceProvider(),
      inboxChannelWriter: new FakeInboxChannelWriter(),
      handlerCommitChannel: handlerCommit,
      failureChannel: new FakeFailureChannel(),
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new FakeCompositeDeserializer(composite),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: registry,
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));

    var work = _makeWork();
    await worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(invoker.Invoked.Count(s => s == LifecycleStage.PreInboxInline)).IsEqualTo(1)
      .Because("PreInboxInline must fire exactly once when a receptor is registered for it");
    await Assert.That(invoker.Invoked.Contains(LifecycleStage.PostInboxInline)).IsFalse()
      .Because("only PreInboxInline is registered here — PostInboxInline must not fire");
    var routed = handlerCommit.All.Single();
    await Assert.That(routed.NewInboxMessages!.Count).IsEqualTo(3)
      .Because("firing the pre-fanout hook must not short-circuit the fan-out that follows it");
  }

  private static (InboxDispatchWorker Worker, RecordingInvoker Invoker) _workerWithRecordingInvoker() {
    var invoker = new RecordingInvoker();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IReceptorInvoker>(invoker);
    var sp = services.BuildServiceProvider();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeInstanceProvider(),
      inboxChannelWriter: new FakeInboxChannelWriter(),
      handlerCommitChannel: new FakeHandlerCommitChannel(),
      failureChannel: new FakeFailureChannel(),
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new PassThroughLifecycleDeserializer(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));
    return (worker, invoker);
  }

  private static readonly LifecycleStage[] _triggerStages = [
    LifecycleStage.PreInboxInline, LifecycleStage.PreInboxDetached, LifecycleStage.PostInboxInline, LifecycleStage.PostInboxDetached,
  ];

  /// <summary>
  /// Owner decision (#1843): an event repair restores past deduplication is stored state only, so its trigger
  /// receptors (the Pre/PostInbox stages) do not run a second time. Paired with the test below, which proves the same
  /// harness does run them for an ordinary delivery, so this one fails if state-only stopped skipping them.
  /// </summary>
  /// <docs>resilience/stream-integrity#remembered-but-missing</docs>
  [Test]
  public async Task StateOnlyDelivery_IsStored_ButRunsNoTriggerReceptorAsync() {
    var (worker, invoker) = _workerWithRecordingInvoker();
    var work = _makeWork(messageType: "Some.Restored.Event, Test");
    ((MessageEnvelope<JsonElement>)work.Envelope).StateOnly = true;

    await worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(invoker.Invoked.Any(s => _triggerStages.Contains(s))).IsFalse()
      .Because("a restored event's reactions had their chance when deduplication first saw it");
  }

  /// <summary>The control for the test above: the same delivery without state-only runs its trigger receptors.</summary>
  /// <docs>resilience/stream-integrity#remembered-but-missing</docs>
  [Test]
  public async Task OrdinaryDelivery_RunsItsTriggerReceptorsAsync() {
    var (worker, invoker) = _workerWithRecordingInvoker();
    var work = _makeWork(messageType: "Some.Restored.Event, Test");

    await worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(invoker.Invoked.Contains(LifecycleStage.PreInboxInline)).IsTrue();
    await Assert.That(invoker.Invoked.Contains(LifecycleStage.PostInboxInline)).IsTrue();
  }

  /// <summary>
  /// #2273: a repaired child the fan-out proved never handled runs its stages, as a repair: the invoker then runs only
  /// the receptors declared to run on repair. The ordinary delivery above is the control (no stage is a repair).
  /// </summary>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  [Test]
  public async Task RepairedDelivery_RunsItsStagesAsARepairAsync() {
    var (worker, invoker) = _workerWithRecordingInvoker();
    var work = _makeWork(messageType: "Some.Repaired.Event, Test");
    ((MessageEnvelope<JsonElement>)work.Envelope).Repaired = true;

    await worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(invoker.InvokedAsRepair.Contains(LifecycleStage.PreInboxInline)).IsTrue();
    await Assert.That(invoker.InvokedAsRepair.Contains(LifecycleStage.PostInboxInline)).IsTrue()
      .Because("the handling stage is where a trigger receptor runs, so it is where the restriction must reach");
  }

  [Test]
  public async Task OrdinaryDelivery_RunsNoStageAsARepairAsync() {
    var (worker, invoker) = _workerWithRecordingInvoker();

    await worker.ProcessOneInnerAsync(_makeWork(messageType: "Some.Restored.Event, Test"), CancellationToken.None);

    await Assert.That(invoker.InvokedAsRepair).IsEmpty();
  }

  [Test]
  public async Task NoMatchingLocalPerspective_StillFiresPostAllPerspectivesInlineAsync() {
    // A perspective registered for OTHER events must not suppress tag-notification stages for
    // events it doesn't own. If the "no match found after scanning every registered perspective"
    // fallthrough regressed to answering false (treating "some perspective exists somewhere" as
    // "this event has one locally"), PostAllPerspectives would silently stop firing for every
    // cross-service event on any host that also happens to run one unrelated local perspective —
    // exactly the tag-hook stall this worker exists to prevent.
    var invoker = new RecordingInvoker();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IReceptorInvoker>(invoker);
    services.AddSingleton<IPerspectiveRunnerRegistry>(new StubPerspectiveRunnerRegistry([
      new PerspectiveRegistrationInfo(
        ClrTypeName: "Test.UnrelatedPerspective",
        FullyQualifiedName: "global::Test.UnrelatedPerspective",
        ModelType: "global::Test.UnrelatedModel",
        EventTypes: ["Some.Unrelated.Event, Test"])
    ]));
    var sp = services.BuildServiceProvider();

    var handlerCommit = new FakeHandlerCommitChannel();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeInstanceProvider(),
      inboxChannelWriter: new FakeInboxChannelWriter(),
      handlerCommitChannel: handlerCommit,
      failureChannel: new FakeFailureChannel(),
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new PassThroughLifecycleDeserializer(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));

    var work = _makeWork(messageType: "Some.Different.Event, Test");
    await worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(invoker.Invoked.Contains(LifecycleStage.PostAllPerspectivesInline)).IsTrue()
      .Because("the registered perspective's event types don't include this message's type, so this event has no LOCAL perspective and must still get PostAllPerspectives");
    await Assert.That(invoker.Invoked.Contains(LifecycleStage.PostLifecycleInline)).IsTrue()
      .Because("PostLifecycle rides the same no-local-perspective gate as PostAllPerspectives");
  }

  // A stop landing between the worker's start and its consumer spawn: the consumers are spawned with
  // a dead token and canceled before they ever run, and Task.WhenAll in the finally must absorb that
  // rather than fault the hosted service. The logger cancels the stopping token when the worker logs
  // that it started (the first thing ExecuteAsync does), so the spawn always sees a dead token.
  //
  // "Stopped" is the load-bearing assertion: it is logged AFTER the finally, so seeing it proves
  // the catch absorbed the cancellation instead of letting it escape.
  [Test]
  [Timeout(30000)]
  public async Task ShutdownBetweenTheStartAndTheConsumerSpawn_AbsorbsTheCanceledConsumersAsync(
      CancellationToken testToken) {
    var instance = new FakeInstanceProvider();
    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    var failure = new FakeFailureChannel();
    using var cts = new CancellationTokenSource();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var logger = new EventIdCapturingLogger {
      OnLog = id => {
        if (id == 1) {
          cts.Cancel();
          started.TrySetResult();
        }
      },
    };

    var sp = new ServiceCollection().BuildServiceProvider();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: instance,
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: logger,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));

    await worker.StartAsync(cts.Token);
    await started.Task.WaitAsync(testToken);

    await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(20), testToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(worker.ExecuteTask.IsCompleted).IsTrue();
    await Assert.That(worker.ExecuteTask.IsFaulted).IsFalse()
      .Because("consumer tasks canceled before they ever started are a shutdown detail, not a "
             + "failure - letting Task.WhenAll throw out of the finally faults the hosted service "
             + "on an ordinary stop, and from a finally nothing downstream can catch it");
    await Assert.That(logger.EventIds.Contains(2)).IsTrue()
      .Because("the 'stopped' line is logged after the finally block, so its presence is what "
             + "proves the cancellation was absorbed rather than having escaped past it");
    await Assert.That(handlerCommit.All).IsEmpty()
      .Because("nothing may be dispatched by a worker whose token died before its consumers ran");

    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>Records the event id of every log entry, so a test can assert which lines were reached.</summary>
  private sealed class EventIdCapturingLogger : ILogger<InboxDispatchWorker> {
    private readonly List<int> _eventIds = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<int> EventIds {
      get {
        lock (_gate) {
          return [.. _eventIds];
        }
      }
    }

    /// <summary>Called with each event id as it is logged, after it is recorded.</summary>
    public Action<int>? OnLog { get; init; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) {
      lock (_gate) {
        _eventIds.Add(eventId.Id);
      }
      OnLog?.Invoke(eventId.Id);
    }
  }

  // ============================================================
  // The runtime-receptor lookup and the discard gate's empty-type answer
  // ============================================================

  // The worker asks the runtime registry about a type it resolved from the wire type name, and
  // that resolution returns null whenever the producing assembly is not loaded here — an ordinary
  // situation for cross-service traffic. Without the null guard every such message would
  // ArgumentNullException inside the registry lookup instead of simply being treated as having no
  // runtime receptors, turning an unknown type into a dispatch-loop fault.
  [Test]
  public async Task RuntimeHasReceptors_UnresolvedMessageType_ReportsNoReceptorsWithoutAskingTheRegistryAsync() {
    var runtimeRegistry = new AlwaysReceptorRegistry();
    var worker = _buildWorkerWithRuntimeRegistry(runtimeRegistry);

    var forUnresolvedType = worker.RuntimeHasReceptors(null, LifecycleStage.PreInboxInline);

    await Assert.That(forUnresolvedType).IsFalse()
      .Because("a wire type name this service cannot resolve has no runtime receptors by definition");
    await Assert.That(runtimeRegistry.Questions).IsEmpty()
      .Because("the guard has to answer before the registry is asked; this registry throws on a null "
        + "type, which is exactly what the callers would hit without it");

    // Control: a type that DID resolve is passed through, so the false above is the guard's answer
    // and not this registry having nothing to say.
    var forResolvedType = worker.RuntimeHasReceptors(typeof(InboxDispatchWorkerCoverageTests), LifecycleStage.PreInboxInline);
    await Assert.That(forResolvedType).IsTrue()
      .Because("the registry reports a receptor for every type it is asked about");
    await Assert.That(runtimeRegistry.Questions.Count).IsEqualTo(1)
      .Because("exactly one lookup reached the registry — the resolved one");
  }

  // The discard gate turns "nobody consumes this type any more" into a terminal row instead of a
  // dispatch. An inbox row with no recorded type name cannot be classified, so discarding it would
  // be a guess; the gate has to fall through to ordinary dispatch and let the rest of the pipeline
  // decide, rather than ask a policy that can only answer about a named type.
  [Test]
  public async Task ShouldSkipInbox_RowWithNoMessageType_DoesNotDiscardAndDoesNotConsultThePolicyAsync() {
    var policy = new RecordingDiscardPolicy();

    var skipped = InboxDispatchWorker.ShouldSkipInbox(policy, "", Guid.CreateVersion7());

    await Assert.That(skipped).IsFalse()
      .Because("a row whose type name is missing must still be dispatched; discarding it would drop "
        + "work on the strength of a classification nobody could make");
    await Assert.That(policy.Evaluated).IsEmpty()
      .Because("the policy answers questions about a named type; asking it about an empty name is "
        + "what the guard exists to prevent");

    // Control: a named type does reach the policy.
    var namedSkipped = InboxDispatchWorker.ShouldSkipInbox(policy, "Coverage.Events.Gone, Coverage", Guid.CreateVersion7());
    await Assert.That(namedSkipped).IsFalse()
      .Because("this policy discards nothing, so the answer is false for a different reason than above");
    string[] expectedEvaluations = ["Coverage.Events.Gone, Coverage"];
    await Assert.That(policy.Evaluated).IsEquivalentTo(expectedEvaluations)
      .Because("a named type is the case the policy is for");
  }

  private static InboxDispatchWorker _buildWorkerWithRuntimeRegistry(IReceptorRegistry runtimeRegistry) {
    var sp = new ServiceCollection().BuildServiceProvider();
    return new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeInstanceProvider(),
      inboxChannelWriter: new FakeInboxChannelWriter(),
      handlerCommitChannel: new FakeHandlerCommitChannel(),
      failureChannel: new FakeFailureChannel(),
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(
        new PermissiveReceptorRegistryQuery(),
        NullLogger<MessageDiscardPolicy>.Instance,
        new System.Diagnostics.Metrics.Meter("test"),
        Options.Create(new RoutingOptions()),
        new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: runtimeRegistry,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));
  }

  /// <summary>A discard policy that records every type it is asked about and discards none.</summary>
  private sealed class RecordingDiscardPolicy : IMessageDiscardPolicy {
    private readonly List<string> _evaluated = [];
    public IReadOnlyList<string> Evaluated { get { lock (_evaluated) { return [.. _evaluated]; } } }

    public MessageDiscardDecision EvaluateInbox(string payloadClrType) {
      lock (_evaluated) { _evaluated.Add(payloadClrType); }
      return new MessageDiscardDecision(ShouldDiscard: false, MessageDiscardReason.None);
    }

    // The inbox gate is the only one this test drives; the other two would make the recording
    // ambiguous, so they refuse rather than quietly join the same list.
    public MessageDiscardDecision EvaluateReceive(string payloadClrType, string topic, string subscription)
      => throw new NotSupportedException("This policy records inbox evaluations only.");

    public MessageDiscardDecision EvaluateOutbox(string payloadClrType)
      => throw new NotSupportedException("This policy records inbox evaluations only.");

    public void RecordDiscard(
        MessageDiscardGate gate,
        MessageDiscardDecision decision,
        string payloadClrType,
        IReadOnlyDictionary<string, object?>? additionalTags = null) { }
  }
}
