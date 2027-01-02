// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// Message type deliberately NOT registered in <see cref="TestJsonContext"/> — used to drive
/// per-item serialization failures in PublishBatchAsync.
/// </summary>
internal sealed record UnregisteredBatchMessage(string Content);

/// <summary>
/// Shared builders for envelopes, broker messages, and SDK event args used by the
/// AzureServiceBusTransport path tests. Complements (does not replace) the private fakes in
/// the older per-file test classes.
/// </summary>
internal static class AsbTransportTestData {
  /// <summary>Combined JsonSerializerOptions from every registered test JsonSerializerContext.</summary>
  internal static JsonSerializerOptions CombinedOptions { get; } = JsonContextRegistry.CreateCombinedOptions();

  /// <summary>Builds a fully-populated envelope, optionally stamping correlation/causation on the first hop.</summary>
  internal static MessageEnvelope<TestMessage> CreateEnvelope(
    string content = "transport-path-test",
    CorrelationId? correlationId = null,
    MessageId? causationId = null) => new() {
      MessageId = MessageId.New(),
      Payload = new TestMessage(content),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          CausationId = causationId,
          CorrelationId = correlationId,
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Timestamp = DateTimeOffset.UtcNow,
          Topic = "transport-topic"
        }
      ]
    };

  /// <summary>Builds a broker message carrying a real serialized envelope.</summary>
  internal static ServiceBusReceivedMessage EnvelopeMessage(
      MessageEnvelope<TestMessage> envelope,
      int deliveryCount = 1,
      DateTimeOffset enqueuedTime = default,
      long sequenceNumber = -1) {
    var typeInfo = CombinedOptions.GetTypeInfo(typeof(MessageEnvelope<TestMessage>));
    var body = JsonSerializer.Serialize(envelope, typeInfo);
    return RawMessage(
      body, typeof(MessageEnvelope<TestMessage>).AssemblyQualifiedName, deliveryCount, enqueuedTime, sequenceNumber);
  }

  /// <summary>Builds a broker message with an arbitrary body and optional EnvelopeType property.</summary>
  internal static ServiceBusReceivedMessage RawMessage(
      string body,
      string? envelopeTypeName,
      int deliveryCount = 1,
      DateTimeOffset enqueuedTime = default,
      long sequenceNumber = -1) {
    var properties = new Dictionary<string, object>();
    if (envelopeTypeName is not null) {
      properties["EnvelopeType"] = envelopeTypeName;
    }
    return ServiceBusModelFactory.ServiceBusReceivedMessage(
      body: BinaryData.FromString(body),
      messageId: Guid.CreateVersion7().ToString(),
      properties: properties,
      deliveryCount: deliveryCount,
      sequenceNumber: sequenceNumber,
      enqueuedTime: enqueuedTime);
  }

  /// <summary>Parses raw JSON into a detached JsonElement for destination metadata.</summary>
  internal static JsonElement Json(string raw) {
    using var doc = JsonDocument.Parse(raw);
    return doc.RootElement.Clone();
  }

  internal static ProcessMessageEventArgs MessageArgs(ServiceBusReceivedMessage message, RecordingTransportReceiver receiver) =>
    new(message, receiver, CancellationToken.None);

  internal static ProcessSessionMessageEventArgs SessionArgs(ServiceBusReceivedMessage message, RecordingTransportSessionReceiver receiver) =>
    new(message, receiver, CancellationToken.None);
}

/// <summary>
/// ILogger with every level enabled — exercises the transport's IsEnabled-gated diagnostic
/// blocks that NullLogger-based tests skip. Records entries and raises
/// <see cref="MessageLogged"/> synchronously so tests can await specific log events without
/// polling.
/// </summary>
internal sealed class RecordingTransportLogger : ILogger<AzureServiceBusTransport> {
  private readonly Lock _sync = new();
  private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = [];

  /// <summary>Raised synchronously from Log — usable as a deterministic completion signal.</summary>
  public event Action<LogLevel, string>? MessageLogged;

  public bool Contains(LogLevel level, string fragment) {
    lock (_sync) {
      return _entries.Exists(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));
    }
  }

  /// <summary>Whether an entry at <paramref name="level"/> contains <paramref name="fragment"/> and carries an exception.</summary>
  public bool ContainsWithException(LogLevel level, string fragment) {
    lock (_sync) {
      return _entries.Exists(e => e.Level == level && e.Exception is not null
        && e.Message.Contains(fragment, StringComparison.Ordinal));
    }
  }

  /// <summary>Whether any entry is at <paramref name="level"/> or above.</summary>
  public bool AnyAtOrAbove(LogLevel level) {
    lock (_sync) {
      return _entries.Exists(e => e.Level >= level);
    }
  }

  /// <summary>How many entries at <paramref name="level"/> contain <paramref name="fragment"/>.</summary>
  public int Count(LogLevel level, string fragment) {
    lock (_sync) {
      return _entries.Count(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));
    }
  }

  IDisposable? ILogger.BeginScope<TState>(TState state) => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
    var message = formatter(state, exception);
    lock (_sync) {
      _entries.Add((logLevel, message, exception));
    }
    MessageLogged?.Invoke(logLevel, message);
  }
}

/// <summary>
/// Mockable ServiceBusClient that hands out raisable fake processors and recording senders
/// (with full message-batch support) without opening any connection.
/// </summary>
internal sealed class RaisableServiceBusClient(string fullyQualifiedNamespace = "unit-test.servicebus.windows.net") : ServiceBusClient {
  public RaisableProcessor? LastProcessor { get; private set; }
  public RaisableSessionProcessor? LastSessionProcessor { get; private set; }
  public ServiceBusSessionProcessorOptions? LastSessionProcessorOptions { get; private set; }
  public RecordingBatchSender? LastSender { get; private set; }

  /// <summary>Every topic a sender was created for, in order — one entry per broker
  /// sender-link. The O(3N) throughput lock asserts a burst reuses ONE sender.</summary>
  public List<string> CreatedSenderTopics { get; } = [];

  /// <summary>Every (topic, subscription) a NON-session processor was created for, in order,
  /// paired with its processor — the phase-7 retirement lock asserts the legacy shared topic
  /// gets ZERO receive-side operations, and delivers per-entity through the matching
  /// processor. <see cref="LastProcessor"/> stays the last entry for existing tests.</summary>
  public List<(string Topic, string Subscription, RaisableProcessor Processor)> CreatedProcessors { get; } = [];

  /// <summary>Injected into every created sender's single-message send path.</summary>
  public Exception? SendException { get; set; }

  /// <summary>Injected into every created sender's batch send path.</summary>
  public Exception? SendBatchException { get; set; }

  /// <summary>When true, single-message sends never complete (they only observe cancellation).</summary>
  public bool HangOnSend { get; set; }

  /// <summary>When set, every single-message send waits on this task: the test decides when the send completes.</summary>
  public Task? HeldSend { get; set; }

  /// <summary>Optional TryAddMessage policy for created message batches (default: always accept).</summary>
  public Func<ServiceBusMessage, bool>? TryAddCallback { get; set; }

  public override string FullyQualifiedNamespace => fullyQualifiedNamespace;
  public override bool IsClosed => false;

  public override ServiceBusProcessor CreateProcessor(
    string topicName, string subscriptionName, ServiceBusProcessorOptions options) {
    LastProcessor = new RaisableProcessor();
    CreatedProcessors.Add((topicName, subscriptionName, LastProcessor));
    return LastProcessor;
  }

  /// <summary>Every session processor created, in order; a recycle adds one (#2654).</summary>
  public List<RaisableSessionProcessor> CreatedSessionProcessors { get; } = [];

  /// <summary>Called with each session processor as it is created, before it is returned; a throw
  /// here fails the creation. Lets a test act at the moment a replacement is being made.</summary>
  public Action<RaisableSessionProcessor>? SessionProcessorCreated { get; set; }

  public override ServiceBusSessionProcessor CreateSessionProcessor(
    string topicName, string subscriptionName, ServiceBusSessionProcessorOptions options = default!) {
    var processor = new RaisableSessionProcessor { CreatedWithMaxConcurrentSessions = options.MaxConcurrentSessions };
    // The mock-constructed processor reports the SDK's default concurrency until it is resized;
    // start it at the size it was created with, as a real processor does.
    processor.UpdateConcurrency(options.MaxConcurrentSessions, options.MaxConcurrentCallsPerSession);
    SessionProcessorCreated?.Invoke(processor);
    LastSessionProcessor = processor;
    LastSessionProcessorOptions = options;
    CreatedSessionProcessors.Add(processor);
    return processor;
  }

  /// <summary>The messages a peek of any subscription finds, in sequence order, whether or not a receiver holds them.</summary>
  public List<ServiceBusReceivedMessage> PeekableMessages { get; } = [];

  public override ServiceBusReceiver CreateReceiver(string topicName, string subscriptionName) =>
    new PeekingReceiver(PeekableMessages);

  /// <summary>A receiver that only peeks: the first message at or after the asked sequence number.</summary>
  private sealed class PeekingReceiver(List<ServiceBusReceivedMessage> messages) : ServiceBusReceiver {
    public override Task<ServiceBusReceivedMessage> PeekMessageAsync(
        long? fromSequenceNumber = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(messages.Find(m => m.SequenceNumber >= (fromSequenceNumber ?? 0))!);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Base ServiceBusReceiver.DisposeAsync() calls CloseAsync which fails on mocking-constructor instances; this fake holds nothing")]
    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  public override ServiceBusSender CreateSender(string queueOrTopicName) {
    CreatedSenderTopics.Add(queueOrTopicName);
    LastSender = new RecordingBatchSender {
      SendException = SendException,
      SendBatchException = SendBatchException,
      HangOnSend = HangOnSend,
      HeldSend = HeldSend,
      TryAddCallback = TryAddCallback
    };
    return LastSender;
  }
}

/// <summary>
/// ServiceBusProcessor whose event pipeline can be pumped synchronously via the SDK's
/// OnProcessMessageAsync / OnProcessErrorAsync mocking hooks.
/// </summary>
internal sealed class RaisableProcessor : ServiceBusProcessor {
  /// <summary>Total StartProcessingAsync invocations; the initial subscribe start counts as 1.</summary>
  public int StartProcessingAsyncCallCount { get; private set; }

  /// <summary>Total StopProcessingAsync invocations.</summary>
  public int StopProcessingAsyncCallCount { get; private set; }

  /// <summary>When set, StopProcessingAsync returns a faulted task with this exception.</summary>
  public Exception? StopProcessingException { get; set; }

  /// <summary>When set, StartProcessingAsync returns a faulted task with this exception. Null by default.</summary>
  public Exception? StartProcessingException { get; set; }

  public override Task StartProcessingAsync(CancellationToken cancellationToken = default) {
    StartProcessingAsyncCallCount++;
    return StartProcessingException is null ? Task.CompletedTask : Task.FromException(StartProcessingException);
  }

  public override Task StopProcessingAsync(CancellationToken cancellationToken = default) {
    StopProcessingAsyncCallCount++;
    return StopProcessingException is null ? Task.CompletedTask : Task.FromException(StopProcessingException);
  }

  public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  public Task RaiseMessageAsync(ProcessMessageEventArgs args) => OnProcessMessageAsync(args);

  public Task RaiseErrorAsync(ProcessErrorEventArgs args) => OnProcessErrorAsync(args);
}

/// <summary>
/// ServiceBusSessionProcessor with a real inner processor (the SDK's session processor
/// delegates event storage to the virtual InnerProcessor property), pumpable via the
/// OnProcessSessionMessageAsync / OnProcessErrorAsync mocking hooks.
/// </summary>
internal sealed class RaisableSessionProcessor : ServiceBusSessionProcessor {
  private readonly InnerRaisableProcessor _inner = new();

  /// <summary>
  /// When set, accessing <see cref="InnerProcessor"/> throws this instead of returning the
  /// live inner processor. The real SDK's <c>UpdateConcurrency</c> and <c>IsClosed</c> both
  /// resolve through <c>InnerProcessor</c> before doing anything else, so this is the seam that
  /// lets a test simulate "the concurrency-apply/closed-check call fails" (e.g. a disposed or
  /// closed processor) without a live broker. Null by default — no existing test's behavior
  /// changes.
  /// </summary>
  public Exception? ThrowFromInnerProcessor { get; set; }

  protected override ServiceBusProcessor InnerProcessor =>
    ThrowFromInnerProcessor is null ? _inner : throw ThrowFromInnerProcessor;

  /// <summary>
  /// When set, IsClosed throws this instead of returning its normal (always-false) value.
  /// IsClosed is overridden directly here — rather than left to fall through to
  /// InnerProcessor.IsClosed like the real SDK does — specifically so it is INDEPENDENT of
  /// <see cref="ThrowFromInnerProcessor"/>: the adaptive sweep's RemoveAll checks IsClosed for
  /// every registration before evaluating any of them, while UpdateConcurrency (gated by
  /// ThrowFromInnerProcessor) is only ever reached for the registration actually being resized.
  /// Conflating the two would make a resize-only failure abort the whole sweep. Null by
  /// default — no existing test's behavior changes.
  /// </summary>
  public Exception? IsClosedException { get; set; }

  public override bool IsClosed => IsClosedException is null ? false : throw IsClosedException;

  /// <summary>Total StartProcessingAsync invocations. The initial subscribe start counts as 1;
  /// a later increment is the ONLY proof that a detached resume (e.g. the throttle-pause
  /// Task.Run) actually ran — it completes on the thread pool after the method that started it
  /// returns, so nothing else observes it.</summary>
  public int StartProcessingAsyncCallCount { get; private set; }

  /// <summary>Total StopProcessingAsync invocations — see <see cref="StartProcessingAsyncCallCount"/>.</summary>
  public int StopProcessingAsyncCallCount { get; private set; }

  /// <summary>Raised synchronously at the end of every StartProcessingAsync call — a
  /// deterministic signal tests can await instead of sleeping.</summary>
  public event Action? Started;

  /// <summary>Raised synchronously at the end of every StopProcessingAsync call.</summary>
  public event Action? Stopped;

  /// <summary>When set, StartProcessingAsync returns a faulted task with this exception instead
  /// of completing — simulates a failed resume so the throttle pause's catch/finally can be
  /// exercised. Null by default — no existing test's behavior changes.</summary>
  public Exception? StartProcessingException { get; set; }

  public override Task StartProcessingAsync(CancellationToken cancellationToken = default) {
    StartProcessingAsyncCallCount++;
    Started?.Invoke();
    return StartProcessingException is null ? Task.CompletedTask : Task.FromException(StartProcessingException);
  }

  /// <summary>When set, StopProcessingAsync returns a faulted task with this exception instead of completing. Null by
  /// default.</summary>
  public Exception? StopProcessingException { get; set; }

  public override Task StopProcessingAsync(CancellationToken cancellationToken = default) {
    StopProcessingAsyncCallCount++;
    Stopped?.Invoke();
    return StopProcessingException is null ? Task.CompletedTask : Task.FromException(StopProcessingException);
  }

  /// <summary>The MaxConcurrentSessions the processor was created with.</summary>
  public int CreatedWithMaxConcurrentSessions { get; init; }

  /// <summary>Total CloseAsync invocations (DisposeAsync closes).</summary>
  public int CloseCallCount { get; private set; }

  /// <summary>When set, CloseAsync (and so DisposeAsync) fails with this exception. Null by default.</summary>
  public Exception? CloseException { get; set; }

  public override Task CloseAsync(CancellationToken cancellationToken = default) {
    CloseCallCount++;
    return CloseException is null ? Task.CompletedTask : Task.FromException(CloseException);
  }

  public Task RaiseSessionMessageAsync(ProcessSessionMessageEventArgs args) => OnProcessSessionMessageAsync(args);

  public Task RaiseErrorAsync(ProcessErrorEventArgs args) => OnProcessErrorAsync(args);

  public Task RaiseSessionInitializingAsync(ProcessSessionEventArgs args) => OnSessionInitializingAsync(args);

  public Task RaiseSessionClosingAsync(ProcessSessionEventArgs args) => OnSessionClosingAsync(args);

  private sealed class InnerRaisableProcessor : ServiceBusProcessor;
}

/// <summary>
/// Recording ServiceBusSender with single-message and message-batch support, failure
/// injection, an optional never-completing send (for the SendTimeout branch), and dispose
/// tracking. Batches are created through <see cref="ServiceBusModelFactory.ServiceBusMessageBatch"/>
/// backed by per-batch stores so tests can inspect exactly which messages were accepted.
/// </summary>
internal sealed class RecordingBatchSender : ServiceBusSender {
  private const long BATCH_SIZE_BYTES = 256L * 1024L;
  private readonly Lock _sync = new();

  public List<ServiceBusMessage> Sent { get; } = [];
  public List<List<ServiceBusMessage>> BatchStores { get; } = [];
  public List<int> SentBatchCounts { get; } = [];
  public Exception? SendException { get; init; }
  public Exception? SendBatchException { get; init; }
  public bool HangOnSend { get; init; }
  public Task? HeldSend { get; init; }
  public Func<ServiceBusMessage, bool>? TryAddCallback { get; init; }
  public int DisposeCount { get; private set; }

  public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default) {
    if (HeldSend is not null) {
      return HeldSend;
    }
    if (HangOnSend) {
      var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      _ = cancellationToken.Register(() => hang.TrySetCanceled(cancellationToken));
      return hang.Task;
    }
    if (SendException is not null) {
      return Task.FromException(SendException);
    }
    lock (_sync) {
      Sent.Add(message);
    }
    return Task.CompletedTask;
  }

  public override ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(CancellationToken cancellationToken = default) {
    var store = new List<ServiceBusMessage>();
    lock (_sync) {
      BatchStores.Add(store);
    }
    var batch = ServiceBusModelFactory.ServiceBusMessageBatch(
      batchSizeBytes: BATCH_SIZE_BYTES,
      batchMessageStore: store,
      batchOptions: new CreateMessageBatchOptions(),
      tryAddCallback: TryAddCallback ?? (static _ => true));
    return ValueTask.FromResult(batch);
  }

  public override Task SendMessagesAsync(ServiceBusMessageBatch messageBatch, CancellationToken cancellationToken = default) {
    if (SendBatchException is not null) {
      return Task.FromException(SendBatchException);
    }
    lock (_sync) {
      SentBatchCounts.Add(messageBatch.Count);
    }
    return Task.CompletedTask;
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Base ServiceBusSender.DisposeAsync() calls CloseAsync which NREs on mocking-constructor instances; this fake only records the call")]
  public override ValueTask DisposeAsync() {
    DisposeCount++;
    return ValueTask.CompletedTask;
  }
}

/// <summary>
/// Recording ServiceBusReceiver — captures Complete/Abandon/DeadLetter settlement calls,
/// injects settlement failures, and signals <see cref="CompletedSignal"/> so tests of the
/// Task.Run-based batch collector flush can await completion deterministically.
/// Attempts are recorded before any injected exception is thrown.
/// </summary>
internal sealed class RecordingTransportReceiver : ServiceBusReceiver {
  public List<string> Completed { get; } = [];
  public List<string> Abandoned { get; } = [];
  public List<(string MessageId, string Reason, string? Description)> DeadLettered { get; } = [];
  public Exception? CompleteException { get; init; }
  public Exception? AbandonException { get; init; }
  public Exception? DeadLetterException { get; init; }

  /// <summary>Completes when the first CompleteMessageAsync call is observed.</summary>
  public TaskCompletionSource CompletedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>Completes when the first settlement that is NOT a completion (abandon or dead-letter) is observed.</summary>
  public TaskCompletionSource NotCompletedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public override Task CompleteMessageAsync(
    ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) {
    Completed.Add(message.MessageId);
    CompletedSignal.TrySetResult();
    return CompleteException is null ? Task.CompletedTask : Task.FromException(CompleteException);
  }

  public override Task AbandonMessageAsync(
    ServiceBusReceivedMessage message,
    IDictionary<string, object>? propertiesToModify = null,
    CancellationToken cancellationToken = default) {
    Abandoned.Add(message.MessageId);
    NotCompletedSignal.TrySetResult();
    return AbandonException is null ? Task.CompletedTask : Task.FromException(AbandonException);
  }

  public override Task DeadLetterMessageAsync(
    ServiceBusReceivedMessage message,
    string deadLetterReason,
    string? deadLetterErrorDescription = null,
    CancellationToken cancellationToken = default) {
    DeadLettered.Add((message.MessageId, deadLetterReason, deadLetterErrorDescription));
    NotCompletedSignal.TrySetResult();
    return DeadLetterException is null ? Task.CompletedTask : Task.FromException(DeadLetterException);
  }
}

/// <summary>Session-receiver counterpart of <see cref="RecordingTransportReceiver"/>.</summary>
internal sealed class RecordingTransportSessionReceiver : ServiceBusSessionReceiver {
  public List<string> Completed { get; } = [];
  public List<string> Abandoned { get; } = [];
  public List<(string MessageId, string Reason, string? Description)> DeadLettered { get; } = [];
  public Exception? CompleteException { get; init; }
  public Exception? AbandonException { get; init; }
  public Exception? DeadLetterException { get; init; }

  /// <summary>The session this receiver holds.</summary>
  public string HeldSessionId { get; init; } = "unit-test-session";

  public override string SessionId => HeldSessionId;

  public override Task CompleteMessageAsync(
    ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) {
    Completed.Add(message.MessageId);
    return CompleteException is null ? Task.CompletedTask : Task.FromException(CompleteException);
  }

  public override Task AbandonMessageAsync(
    ServiceBusReceivedMessage message,
    IDictionary<string, object>? propertiesToModify = null,
    CancellationToken cancellationToken = default) {
    Abandoned.Add(message.MessageId);
    return AbandonException is null ? Task.CompletedTask : Task.FromException(AbandonException);
  }

  public override Task DeadLetterMessageAsync(
    ServiceBusReceivedMessage message,
    string deadLetterReason,
    string? deadLetterErrorDescription = null,
    CancellationToken cancellationToken = default) {
    DeadLettered.Add((message.MessageId, deadLetterReason, deadLetterErrorDescription));
    return DeadLetterException is null ? Task.CompletedTask : Task.FromException(DeadLetterException);
  }
}

/// <summary>
/// IReceptorRegistry stub that reports a single receptor for the configured message type at
/// every lifecycle stage (or none, when constructed with null). Drives the slice-2
/// _buildIsHandledLocally predicate without a source-generated registry.
/// </summary>
internal sealed class StubReceptorRegistry(Type? handledMessageType) : IReceptorRegistry {
  private static readonly ReceptorInfo _receptorInfo = new(
    typeof(TestMessage),
    "stub-receptor",
    static (_, _, _, _, _) => ValueTask.FromResult<object?>(null));

  public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
    handledMessageType is not null && messageType == handledMessageType ? [_receptorInfo] : [];

  public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage {
    // Not needed — this stub only serves GetReceptorsFor lookups.
  }

  public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage {
    // Not needed — this stub only serves GetReceptorsFor lookups.
  }

  public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;

  public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
}

/// <summary>
/// IPerspectiveRunnerRegistry stub exposing a fixed set of Apply'd event types for the
/// slice-2 receive filter. Runner lookups are unused by the transport.
/// </summary>
internal sealed class StubPerspectiveRegistry(params Type[] eventTypes) : IPerspectiveRunnerRegistry {
  private static readonly HashSet<LifecycleStage> _noStages = [];

  public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;

  public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => [];

  public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors => _noStages;

  public IReadOnlyList<Type> GetEventTypes() => eventTypes;
}

/// <summary>IMessageTypeBinder that always misses — forces the raw-receptor fallback path.</summary>
internal sealed class MissTypeBinder : IMessageTypeBinder {
  public Type? Bind(string assemblyQualifiedName) => null;

  public (Type? Type, MessageTypeBinderPass Pass) BindWithDiagnostics(string assemblyQualifiedName) => (null, MessageTypeBinderPass.Miss);
}

/// <summary>Recording IRawReceptor for the slice-5 raw receptor, which runs once the message is stored (#1720).</summary>
internal sealed class RecordingRawReceptor(string targetMessageTypeName) : IRawReceptor {
  public List<JsonElement> Handled { get; } = [];

  public string TargetMessageTypeName => targetMessageTypeName;

  public Task HandleAsync(JsonElement payload, CancellationToken cancellationToken) {
    Handled.Add(payload);
    return Task.CompletedTask;
  }
}

/// <summary>Single-entry IRawReceptorRegistry keyed on the receptor's target type name.</summary>
internal sealed class SingleRawReceptorRegistry(IRawReceptor receptor) : IRawReceptorRegistry {
  public IRawReceptor? FindByTypeName(string messageTypeName) =>
    string.Equals(messageTypeName, receptor.TargetMessageTypeName, StringComparison.Ordinal) ? receptor : null;

  public IReadOnlyCollection<string> RegisteredTypeNames => [receptor.TargetMessageTypeName];
}

/// <summary>
/// Recording IMessageDiscardPolicy: captures RecordDiscard calls, so a test can assert the transport records no
/// receive-time discard now that it stores every message and the consumer decides any skip (#1720).
/// </summary>
internal sealed class RecordingDiscardPolicy : IMessageDiscardPolicy {
  public List<(MessageDiscardGate Gate, MessageDiscardDecision Decision, string PayloadClrType)> Recorded { get; } = [];

  public MessageDiscardDecision EvaluateReceive(string payloadClrType, string topic, string subscription) =>
    new(ShouldDiscard: false, Reason: MessageDiscardReason.None);

  public MessageDiscardDecision EvaluateInbox(string payloadClrType) =>
    new(ShouldDiscard: false, Reason: MessageDiscardReason.None);

  public MessageDiscardDecision EvaluateOutbox(string payloadClrType) =>
    new(ShouldDiscard: false, Reason: MessageDiscardReason.None);

  public void RecordDiscard(
    MessageDiscardGate gate,
    MessageDiscardDecision decision,
    string payloadClrType,
    IReadOnlyDictionary<string, object?>? additionalTags = null) {
    Recorded.Add((gate, decision, payloadClrType));
  }
}

/// <summary>
/// Recording IServiceBusAdminClient for the provisioning-logging tests: tracks topics,
/// subscriptions, migration probes, and rules, with per-operation failure injection.
/// </summary>
internal sealed class RecordingProvisioningAdminClient : IServiceBusAdminClient {
  public HashSet<string> ExistingTopics { get; init; } = [];
  public List<string> CreatedTopics { get; } = [];
  public HashSet<(string Topic, string Subscription)> ExistingSubscriptions { get; init; } = [];
  public HashSet<(string Topic, string Subscription)> SessionRequiredSubscriptions { get; init; } = [];
  public List<(string Topic, string Subscription, bool? RequiresSession, int MaxDeliveryCount)> CreatedSubscriptions { get; } = [];
  public List<(string Topic, string Subscription)> DeletedSubscriptions { get; } = [];
  public List<RuleProperties> ExistingRules { get; init; } = [];
  /// <summary>Rules of one named subscription; a subscription named here answers with these instead of
  /// <see cref="ExistingRules"/> (#2089 drift classification reads a foreign subscription's rules).</summary>
  public Dictionary<(string Topic, string Subscription), List<RuleProperties>> RulesBySubscription { get; init; } = [];
  public List<(string Topic, string Subscription, string RuleName)> DeletedRules { get; } = [];
  public List<(string Topic, string Subscription, CreateRuleOptions Options)> CreatedRules { get; } = [];

  public Exception? CreateTopicException { get; init; }
  public Exception? CreateSubscriptionException { get; init; }

  /// <summary>
  /// Opt-in failure hook for <see cref="GetSubscriptionsAsync"/> — thrown during enumeration
  /// (not before the async-enumerable is returned) so tests can drive the ownership-drift
  /// check's best-effort catch path. Defaults to null so no existing test changes behavior.
  /// </summary>
  public Exception? GetSubscriptionsException { get; init; }

  /// <summary>
  /// Total management-plane operations issued against this double — the phase-5 boot budget
  /// counter ("management-op count per boot bounded and asserted"). Every interface member
  /// increments it once per call (rule enumeration counts once, not per rule).
  /// </summary>
  public int ManagementOpCount { get; private set; }

  /// <summary>Active-message count reported for every subscription (liveness backlog probe).</summary>
  public long ActiveMessageCountResult { get; set; }

  /// <summary>Failure injection for the liveness backlog probe.</summary>
  public Exception? ActiveMessageCountException { get; set; }

  public Task<long> GetSubscriptionActiveMessageCountAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    return ActiveMessageCountException is null
      ? Task.FromResult(ActiveMessageCountResult)
      : Task.FromException<long>(ActiveMessageCountException);
  }

  public Task<NamespaceProperties> GetNamespacePropertiesAsync(CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    // NamespaceProperties has no public constructor; the transport ignores the value.
    return Task.FromResult<NamespaceProperties>(null!);
  }

  /// <summary>Every topic name an existence check was issued for — the phase-7 retirement
  /// lock asserts the legacy shared inbox receives ZERO management operations, existence
  /// probes included.</summary>
  public List<string> TopicExistenceChecks { get; } = [];

  /// <summary>
  /// Optional gate awaited inside <see cref="TopicExistsAsync"/>, after recording the call but
  /// before returning — lets a test force two concurrent _getOrCreateSenderAsync callers to
  /// interleave at the exact point needed to exercise the double-checked-lock's second
  /// TryGetValue (the caller that loses the race must observe the sender the winner created).
  /// Null by default, so no existing test's timing changes.
  /// </summary>
  public Func<Task>? TopicExistsGate { get; set; }

  public async Task<bool> TopicExistsAsync(string topicName, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    TopicExistenceChecks.Add(topicName);
    if (TopicExistsGate is not null) {
      await TopicExistsGate();
    }
    return ExistingTopics.Contains(topicName);
  }

  public Task CreateTopicAsync(string topicName, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    if (CreateTopicException is not null) {
      return Task.FromException(CreateTopicException);
    }
    CreatedTopics.Add(topicName);
    ExistingTopics.Add(topicName);
    return Task.CompletedTask;
  }

  public Task<bool> SubscriptionExistsAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    return Task.FromResult(ExistingSubscriptions.Contains((topicName, subscriptionName)));
  }

  public Task CreateSubscriptionAsync(string topicName, string subscriptionName, int maxDeliveryCount, TimeSpan lockDuration, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    if (CreateSubscriptionException is not null) {
      return Task.FromException(CreateSubscriptionException);
    }
    CreatedSubscriptions.Add((topicName, subscriptionName, null, maxDeliveryCount));
    ExistingSubscriptions.Add((topicName, subscriptionName));
    return Task.CompletedTask;
  }

  public Task CreateSubscriptionAsync(string topicName, string subscriptionName, bool requiresSession, int maxDeliveryCount, TimeSpan lockDuration, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    if (CreateSubscriptionException is not null) {
      return Task.FromException(CreateSubscriptionException);
    }
    CreatedSubscriptions.Add((topicName, subscriptionName, requiresSession, maxDeliveryCount));
    ExistingSubscriptions.Add((topicName, subscriptionName));
    if (requiresSession) {
      SessionRequiredSubscriptions.Add((topicName, subscriptionName));
    }
    return Task.CompletedTask;
  }

  public Task UpdateSubscriptionLockDurationAsync(string topicName, string subscriptionName, TimeSpan lockDuration, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    return Task.CompletedTask;
  }



  public Task<SubscriptionProperties> GetSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    var properties = ServiceBusModelFactory.SubscriptionProperties(
      topicName: topicName,
      subscriptionName: subscriptionName,
      lockDuration: TimeSpan.FromMinutes(1),
      requiresSession: SessionRequiredSubscriptions.Contains((topicName, subscriptionName)),
      defaultMessageTimeToLive: TimeSpan.FromDays(14),
      autoDeleteOnIdle: TimeSpan.FromDays(30),
      maxDeliveryCount: 10,
      userMetadata: SubscriptionMetadata.GetValueOrDefault((topicName, subscriptionName), string.Empty));
    return GetSubscriptionException is null
      ? Task.FromResult(properties)
      : Task.FromException<SubscriptionProperties>(GetSubscriptionException);
  }

  /// <summary>The user metadata of each subscription that has any (#3539: the subscriber a subscription belongs to).</summary>
  public Dictionary<(string Topic, string Subscription), string> SubscriptionMetadata { get; init; } = [];

  /// <summary>How many times a subscription's metadata was written.</summary>
  public int SubscriptionMetadataWriteCount { get; private set; }

  /// <summary>Failure injection for reading a subscription. Null by default.</summary>
  public Exception? GetSubscriptionException { get; init; }

  /// <summary>Failure injection for writing a subscription's metadata. Null by default.</summary>
  public Exception? WriteSubscriptionMetadataException { get; init; }

  public Task WriteSubscriptionUserMetadataAsync(string topicName, string subscriptionName, string userMetadata, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    if (WriteSubscriptionMetadataException is not null) {
      return Task.FromException(WriteSubscriptionMetadataException);
    }
    SubscriptionMetadata[(topicName, subscriptionName)] = userMetadata;
    SubscriptionMetadataWriteCount++;
    return Task.CompletedTask;
  }

  public Task DeleteSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    DeletedSubscriptions.Add((topicName, subscriptionName));
    ExistingSubscriptions.Remove((topicName, subscriptionName));
    return Task.CompletedTask;
  }

  public async IAsyncEnumerable<RuleProperties> GetRulesAsync(
    string topicName,
    string subscriptionName,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    await Task.CompletedTask;
    var rules = RulesBySubscription.TryGetValue((topicName, subscriptionName), out var own) ? own : ExistingRules;
    foreach (var rule in rules.ToList()) {
      yield return rule;
    }
  }

  public Task DeleteRuleAsync(string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    DeletedRules.Add((topicName, subscriptionName, ruleName));
    ExistingRules.RemoveAll(r => r.Name == ruleName);
    return Task.CompletedTask;
  }

  /// <summary>When set, every rule creation fails with this exception (a throttled or refused management call). Null by
  /// default.</summary>
  public Exception? CreateRuleException { get; set; }

  public Task CreateRuleAsync(string topicName, string subscriptionName, CreateRuleOptions options, CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    if (CreateRuleException is not null) {
      return Task.FromException(CreateRuleException);
    }
    CreatedRules.Add((topicName, subscriptionName, options));
    return Task.CompletedTask;
  }

  public async IAsyncEnumerable<SubscriptionProperties> GetSubscriptionsAsync(
    string topicName,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {
    ManagementOpCount++;
    await Task.CompletedTask;
    if (GetSubscriptionsException is not null) {
      // Thrown here — inside the iterator body — so it fires only once the caller starts
      // enumerating (await foreach), not when GetSubscriptionsAsync is merely invoked.
      throw GetSubscriptionsException;
    }
    foreach (var (topic, subscription) in ExistingSubscriptions.ToList()) {
      if (!string.Equals(topic, topicName, StringComparison.OrdinalIgnoreCase)) {
        continue;
      }
      yield return ServiceBusModelFactory.SubscriptionProperties(
        topicName: topic,
        subscriptionName: subscription,
        lockDuration: TimeSpan.FromMinutes(1),
        requiresSession: SessionRequiredSubscriptions.Contains((topic, subscription)),
        defaultMessageTimeToLive: TimeSpan.FromDays(14),
        autoDeleteOnIdle: TimeSpan.FromDays(30),
        maxDeliveryCount: 10,
        userMetadata: string.Empty);
    }
  }
}

/// <summary>
/// A fake clock whose timers never fire, so a transport's periodic evaluation loop never runs
/// beside a test's own sweeps: every evaluation is one the test made, in the order it made them.
/// Delays and timers are created against a second fake clock that never advances.
/// </summary>
internal sealed class SweepOnlyClock : Microsoft.Extensions.Time.Testing.FakeTimeProvider {
  private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _frozen = new();

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
    _frozen.CreateTimer(callback, state, dueTime, period);
}
