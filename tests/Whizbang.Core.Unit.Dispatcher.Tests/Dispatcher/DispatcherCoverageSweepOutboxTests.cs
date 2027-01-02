// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Validation;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)
#pragma warning disable RCS1163 // Unused parameter — fake receptor/handler delegates intentionally match interface signatures.

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// Registered in the test assembly's generated JsonSerializerContext so the
/// PublishToOutboxDynamicAsync serialization path (JsonContextRegistry lookup) succeeds.
/// </summary>
public sealed record SweepDynamicRegisteredEvent([property: StreamId] Guid Id, string Name) : IEvent;

/// <summary>
/// Opts out of the event and message id time-ordering check (#2528), so a cascade may carry a non-v7 id for it.
/// </summary>
[SuppressGuidOrderingValidation]
public sealed record SweepSuppressedOrderingEvent([property: StreamId] Guid Id, string Name) : IEvent;

/// <summary>
/// Registered variant carrying a settable StreamId so the dynamic-path IHasStreamId
/// inheritance branch can be observed.
/// </summary>
#pragma warning disable WHIZ009 // Intentionally no [StreamId]: these events exercise SetStreamId/auto-generation fallbacks
public sealed record SweepDynamicStreamEvent : IEvent, IHasStreamId {
#pragma warning restore WHIZ009
  /// <summary>Settable stream id for inheritance assertions.</summary>
  public Guid StreamId { get; set; }
}

/// <summary>
/// Coverage sweep for Dispatcher.cs outbox and publish paths:
/// - PublishAsync(options) publisher-throw observation + metrics
/// - CascadeMessageAsync envelope wrapping, stream-id resolution, sync tracking
/// - PublishToOutboxAsync no-rebroadcast log, disposed-provider guard, sync scope dispose,
///   no-strategy fallbacks (deferred channel / warning), stream-id inheritance
/// - _serializeQueueAndFlushAsync collector diversion + strategy-disposed guard
/// - PublishToOutboxDynamicAsync full serialization path + helpers
/// - Command/event convention destinations, outbox dispatch activity tags
/// - SendManyAsync/PublishManyAsync outbox + local branches
/// - _serializeToNewOutboxMessage defensive guards
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
[Category("Dispatcher")]
[Category("Coverage")]
public class DispatcherCoverageSweepOutboxTests {

  // ========================================
  // TEST MESSAGE TYPES
  // ========================================

#pragma warning disable WHIZ009 // Settable StreamId via IHasStreamId; inheritance is the behavior under test
  public record SweepPubEvent : IEvent, IHasStreamId {
    public Guid StreamId { get; set; }
  }
#pragma warning restore WHIZ009

  public record SweepPlainOutboxEvent([property: StreamId] Guid Id) : IEvent;

  public record SweepSourceCommand(string Data);
  public record SweepPolicyCommand(Guid Id) : ICommand;

  public record InventorySweepCommand(string Data);

  public record SweepManyCommand(string Data);

  public record SweepManyEvent([property: StreamId] Guid Id) : IEvent;

  // ========================================
  // TEST DISPATCHER
  // ========================================

  private sealed class SweepOutboxDispatcher(
    IServiceProvider sp,
    IEnvelopeSerializer? envelopeSerializer = null,
    IStreamIdExtractor? streamIdExtractor = null,
    ReceptorInvoker<object>? invoker = null,
    Func<object, IMessageEnvelope?, CancellationToken, Task>? untypedPublisher = null,
    Type? handleMessageType = null,
    bool publisherThrows = false,
    Func<object, Task>? publisherAction = null
    ) : Core.Dispatcher(sp, new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      envelopeSerializer: envelopeSerializer,
      streamIdExtractor: streamIdExtractor) {
    private readonly ReceptorInvoker<object>? _invoker = invoker;
    private readonly Func<object, IMessageEnvelope?, CancellationToken, Task>? _untypedPublisher = untypedPublisher;
    private readonly Type? _handleMessageType = handleMessageType;
    private readonly bool _publisherThrows = publisherThrows;
    private readonly Func<object, Task>? _publisherAction = publisherAction;

    public List<(IMessage Message, Guid? EventId)> OutboxCascades { get; } = [];
    public List<(IMessage Message, Guid? EventId)> EventStoreCascades { get; } = [];

    public Task CallPublishToOutboxAsync<TEvent>(TEvent eventData, Type eventType, MessageId messageId, IMessageEnvelope? sourceEnvelope = null, bool eventStoreOnly = false) =>
      PublishToOutboxAsync(eventData, eventType, messageId, sourceEnvelope, eventStoreOnly);

    public Task<Whizbang.Core.Perspectives.Sync.SyncContext?> CallAwaitPerspectiveSyncForReceptorAsync(object message, Type messageType, string receptorId) =>
      AwaitPerspectiveSyncForReceptorAsync(message, messageType, receptorId, CancellationToken.None);

    public Task CallCascadeByRuntimeTypeAsync(IMessage message, Guid? eventId) =>
      CascadeByRuntimeTypeAsync(message, message.GetType(), sourceEnvelope: null, eventId, eventStoreOnly: false);

    public MessageId CallCascadeMessageIdFor(IMessage message, IMessageEnvelope? sourceEnvelope, Guid? eventId) =>
      CascadeMessageIdFor(message, sourceEnvelope, eventId);

    public Task CallPublishToOutboxDynamicAsync(IMessage eventData, Type eventType, MessageId messageId, IMessageEnvelope? sourceEnvelope = null, bool eventStoreOnly = false) =>
      PublishToOutboxDynamicAsync(eventData, eventType, messageId, sourceEnvelope, eventStoreOnly);

    protected override ReceptorInvoker<TResult>? GetReceptorInvoker<TResult>(object message, Type messageType) {
      if (_invoker is null || messageType != _handleMessageType) {
        return null;
      }
      return async msg => (TResult)await _invoker(msg);
    }

    protected override VoidReceptorInvoker? GetVoidReceptorInvoker(object message, Type messageType) => null;

    protected override ReceptorPublisher<TEvent> GetReceptorPublisher<TEvent>(TEvent eventData, Type eventType) {
      if (_publisherThrows) {
        return _ => throw new InvalidOperationException("publisher-failed");
      }
      return evt => _publisherAction?.Invoke(evt!) ?? Task.CompletedTask;
    }

    // As generated code: an untyped publisher exists exactly when the message has a local receptor, which
    // is how the dispatcher knows a publish has a handler here
    protected override Func<object, IMessageEnvelope?, CancellationToken, Task>? GetUntypedReceptorPublisher(Type eventType) =>
      _untypedPublisher ?? (_publisherThrows || _publisherAction is not null || (_invoker is not null && eventType == _handleMessageType) ? static (_, _, _) => Task.CompletedTask : null);

    protected override SyncReceptorInvoker<TResult>? GetSyncReceptorInvoker<TResult>(object message, Type messageType) => null;

    protected override VoidSyncReceptorInvoker? GetVoidSyncReceptorInvoker(object message, Type messageType) => null;

    protected override Func<object, ValueTask<object?>>? GetReceptorInvokerAny(object message, Type messageType) => null;

    protected override DispatchModes? GetReceptorDefaultRouting(Type messageType) => null;

    protected override Task CascadeToOutboxAsync(IMessage message, Type messageType, IMessageEnvelope? sourceEnvelope = null, Guid? eventId = null) {
      OutboxCascades.Add((message, eventId));
      return Task.CompletedTask;
    }

    protected override Task CascadeToEventStoreOnlyAsync(IMessage message, Type messageType, IMessageEnvelope? sourceEnvelope = null, Guid? eventId = null) {
      EventStoreCascades.Add((message, eventId));
      return Task.CompletedTask;
    }
  }

  // ========================================
  // STUBS
  // ========================================

  private sealed class SweepStreamIdExtractor : IStreamIdExtractor {
    private readonly Dictionary<object, Guid> _assigned = new(ReferenceEqualityComparer.Instance);

    public Func<object, Guid?>? OnExtract { get; init; }
    public Func<object, (bool ShouldGenerate, bool OnlyIfEmpty)>? OnPolicy { get; init; }
    public List<(object Message, Guid StreamId)> SetCalls { get; } = [];

    public Guid? ExtractStreamId(object message, Type messageType) =>
      _assigned.TryGetValue(message, out var assigned) ? assigned : OnExtract?.Invoke(message);

    public (bool ShouldGenerate, bool OnlyIfEmpty) GetGenerationPolicy(object message) =>
      OnPolicy?.Invoke(message) ?? (false, false);

    public bool SetStreamId(object message, Guid streamId) {
      SetCalls.Add((message, streamId));
      _assigned[message] = streamId;
      return true;
    }
  }

  /// <summary>Extractor that records every type it is asked for a stream id type about.</summary>
  private sealed class StreamIdTypeRecordingExtractor : IStreamIdExtractor {
    public List<Type> StreamIdTypeQueries { get; } = [];

    public Guid? ExtractStreamId(object message, Type messageType) => null;

    public Type? GetStreamIdType(Type messageType) {
      StreamIdTypeQueries.Add(messageType);
      return null;
    }
  }

  /// <summary>Extractor that yields a value for hop metadata, then null on later calls —
  /// models remote-origin envelopes where metadata exists but local extraction cannot.</summary>
  private sealed class OneShotStreamIdExtractor(Guid streamId) : IStreamIdExtractor {
    private readonly Guid _streamId = streamId;
    private int _calls;

    public Guid? ExtractStreamId(object message, Type messageType) =>
      Interlocked.Increment(ref _calls) == 1 ? _streamId : null;
  }

  private sealed class SweepEnvelopeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var jsonEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = envelope.MessageId,
        Payload = JsonSerializer.SerializeToElement(new { }),
        Hops = envelope.Hops?.ToList() ?? [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      var messageType = typeof(TMessage).AssemblyQualifiedName ?? typeof(TMessage).Name;
      return new SerializedEnvelope(jsonEnvelope, $"Envelope[[{messageType}]]", messageType);
    }

    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => new();
  }

  private sealed class JsonElementMessageTypeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var jsonEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = envelope.MessageId,
        Payload = JsonSerializer.SerializeToElement(new { }),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      return new SerializedEnvelope(jsonEnvelope, "Envelope[[Broken]]", "System.Text.Json.JsonElement");
    }

    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => new();
  }

  private sealed class JsonElementEnvelopeTypeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var jsonEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = envelope.MessageId,
        Payload = JsonSerializer.SerializeToElement(new { }),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      return new SerializedEnvelope(jsonEnvelope, "MessageEnvelope`1[[System.Text.Json.JsonElement]]", "Some.Clean.Type");
    }

    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => new();
  }

  private sealed class SweepWorkStrategy : IWorkCoordinatorStrategy {
    public List<OutboxMessage> Queued { get; } = [];
    public int FlushCount { get; private set; }

    public void QueueOutboxMessage(OutboxMessage message) => Queued.Add(message);
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      FlushCount++;
      return Task.CompletedTask;
    }

    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
  }

  private sealed class DisposedThrowingStrategy : IWorkCoordinatorStrategy {
    public int FlushCount { get; private set; }

    public void QueueOutboxMessage(OutboxMessage message) => throw new ObjectDisposedException(nameof(DisposedThrowingStrategy));
    public Task QueueOutboxMessageAsync(OutboxMessage message, CancellationToken cancellationToken = default) =>
      throw new ObjectDisposedException(nameof(DisposedThrowingStrategy));
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      FlushCount++;
      return Task.CompletedTask;
    }

    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
  }

  private sealed class SweepDeferredChannel : IDeferredOutboxChannel {
    public List<OutboxMessage> Queued { get; } = [];

    public ValueTask QueueAsync(OutboxMessage message, CancellationToken ct = default) {
      Queued.Add(message);
      return ValueTask.CompletedTask;
    }

    public IReadOnlyList<OutboxMessage> DrainAll() {
      var drained = Queued.ToList();
      Queued.Clear();
      return drained;
    }

    public bool HasPending => Queued.Count > 0;
  }

  private sealed class SweepSyncEventTrackerLite : Whizbang.Core.Perspectives.Sync.ISyncEventTracker {
    public List<(Type EventType, Guid EventId, Guid StreamId, string Perspective)> Tracked { get; } = [];

    public void TrackEvent(Type eventType, Guid eventId, Guid streamId, string perspectiveName) =>
      Tracked.Add((eventType, eventId, streamId, perspectiveName));

    public IReadOnlyList<Whizbang.Core.Perspectives.Sync.TrackedSyncEvent> GetPendingEvents(Guid streamId, string perspectiveName, Type[]? eventTypes = null) => [];
    public void MarkProcessed(IEnumerable<Guid> eventIds) { }
    public IReadOnlyList<Guid> GetAllTrackedEventIds() => [];
    public Task<bool> WaitForEventsAsync(IReadOnlyList<Guid> eventIds, TimeSpan timeout, Guid? awaiterId = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(true);
    public void MarkProcessedByPerspective(IEnumerable<Guid> eventIds, string perspectiveName) { }
    public Task<bool> WaitForPerspectiveEventsAsync(IReadOnlyList<Guid> eventIds, string perspectiveName, TimeSpan timeout, Guid? awaiterId = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(true);
    public Task<bool> WaitForAllPerspectivesAsync(IReadOnlyList<Guid> eventIds, TimeSpan timeout, Guid? awaiterId = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(true);
    public void UnregisterAwaiter(Guid awaiterId) { }
    public int CleanupStaleEntries(TimeSpan maxAge) => 0;
    public void MarkPerspectiveStreamProcessed(string perspectiveName, Guid streamId) { }
  }

  private sealed class ListLoggerProvider(List<string> sink) : ILoggerProvider {
    private readonly List<string> _sink = sink;

    public ILogger CreateLogger(string categoryName) => new ListLogger(_sink);
    public void Dispose() {
      // Nothing to release — sink is owned by the test.
    }

    private sealed class ListLogger(List<string> sink) : ILogger {
      private readonly List<string> _sink = sink;

      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        lock (_sink) {
          _sink.Add(formatter(state, exception));
        }
      }
    }
  }

  private sealed class RecordingScope(IServiceProvider provider) : IServiceScope {
    public bool Disposed { get; private set; }
    public IServiceProvider ServiceProvider { get; } = provider;
    public void Dispose() => Disposed = true;
  }

  private sealed class RecordingScopeFactory(IServiceProvider provider, List<RecordingScope> scopes) : IServiceScopeFactory {
    private readonly IServiceProvider _provider = provider;
    private readonly List<RecordingScope> _scopes = scopes;

    public IServiceScope CreateScope() {
      var scope = new RecordingScope(_provider);
      lock (_scopes) {
        _scopes.Add(scope);
      }
      return scope;
    }
  }

  // ========================================
  // HELPERS
  // ========================================

  private static ServiceProvider _buildProvider(
    IWorkCoordinatorStrategy? strategy = null,
    IDeferredOutboxChannel? deferredChannel = null,
    Whizbang.Core.Perspectives.Sync.ISyncEventTracker? syncEventTracker = null,
    Whizbang.Core.Perspectives.Sync.ITrackedEventTypeRegistry? trackedEventTypeRegistry = null,
    DispatcherMetrics? metrics = null,
    List<string>? logs = null,
    List<RecordingScope>? scopes = null,
    IReceptorRegistry? receptorRegistry = null) {
    var services = new ServiceCollection();
    if (receptorRegistry is not null) {
      services.AddSingleton(receptorRegistry);
    }
    var scopeList = scopes ?? [];
    services.AddSingleton<IServiceScopeFactory>(sp => new RecordingScopeFactory(sp, scopeList));
    if (strategy is not null) {
      services.AddSingleton(strategy);
    }
    if (deferredChannel is not null) {
      services.AddSingleton(deferredChannel);
    }
    if (syncEventTracker is not null) {
      services.AddSingleton(syncEventTracker);
    }
    if (trackedEventTypeRegistry is not null) {
      services.AddSingleton(trackedEventTypeRegistry);
    }
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    if (logs is not null) {
      services.AddLogging(builder => {
        builder.SetMinimumLevel(LogLevel.Trace);
        builder.AddProvider(new ListLoggerProvider(logs));
      });
    }
    return services.BuildServiceProvider();
  }

  private static MessageEnvelope<object> _sourceEnvelope(object payload, EventFlags flags = EventFlags.None) => new() {
    MessageId = MessageId.New(),
    Payload = payload,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    Flags = flags
  };

  // ========================================
  // PublishAsync(options) — lines 3130-3159
  // ========================================

  [Test]
  public async Task PublishAsync_WithOptions_PublisherThrows_ObservesOutboxAndRethrowsAsync() {
    // Arrange - local receptor publisher throws; no strategy → outbox falls back to the
    // ILogger<Dispatcher> warning; the publisher failure must still surface
    var logs = new List<string>();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(metrics: new DispatcherMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>())), logs: logs),
      publisherThrows: true);

    // Act & Assert
    await Assert.That(async () =>
        await dispatcher.PublishAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), new DispatchOptions()))
      .ThrowsExactly<InvalidOperationException>()
      .WithMessageContaining("publisher-failed");
    await Assert.That(logs.Any(m => m.Contains("IWorkCoordinatorStrategy not registered", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task PublishAsync_WithOptions_Success_ReturnsDeliveredAndQueuesOutboxAsync() {
    // Arrange - full success path with metrics registered
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy, metrics: new DispatcherMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()))),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act
    var receipt = await dispatcher.PublishAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), new DispatchOptions());

    // Assert
    await Assert.That(receipt.Status).IsEqualTo(DeliveryStatus.Delivered);
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
  }

  /// <summary>
  /// A message serialized for the outbox is counted, and the time its envelope took to serialize is recorded (#3500).
  /// Neither carries a tag: the serialization of an outbox row is on the path of every stored message, and a tagged
  /// count builds a lookup key per add.
  /// </summary>
  [Test]
  public async Task PublishAsync_ToTheOutbox_CountsTheSerializedMessage_AndTimesItsSerializationAsync() {
    using var meters = new Whizbang.Core.Tests.Observability.TestMeterFactory();
    var instruments = new DispatcherMetrics(new WhizbangMetrics(meters));
    using var metrics = new Whizbang.Core.Tests.Observability.MetricAssertionHelper([.. meters.CreatedMeters]);
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy, metrics: instruments), envelopeSerializer: new SweepEnvelopeSerializer());

    await dispatcher.PublishAsync(new SweepPlainOutboxEvent(Guid.CreateVersion7()), new DispatchOptions());

    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    var serialized = metrics.GetByName("whizbang.dispatcher.messages_serialized");
    await Assert.That(serialized.Sum(static m => m.Value)).IsEqualTo(1d);
    await Assert.That(serialized.Where(static m => m.Value != 0).All(static m => m.Tags.Count == 0)).IsTrue();
    var durations = metrics.GetByName("whizbang.dispatcher.serialization.duration");
    await Assert.That(durations.Count).IsEqualTo(1);
    await Assert.That(durations[0].Value).IsGreaterThanOrEqualTo(0d);
    await Assert.That(durations[0].Tags).IsEmpty();
    await Assert.That(instruments.SerializationDuration.Unit).IsEqualTo("ms");
  }

  // ========================================
  // CascadeMessageAsync — lines 3229-3285, 3307-3367
  // ========================================

  [Test]
  public async Task CascadeMessageAsync_WithSourceEnvelope_WrapsEnvelopeAsDefaultDispatchAsync() {
    // Arrange - local dispatch with a source envelope must hand receptors a wrapper
    // marked IsDefaultDispatch=true, not the raw source envelope
    var logs = new List<string>();
    IMessageEnvelope? received = null;
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(logs: logs),
      untypedPublisher: (message, envelope, ct) => {
        received = envelope;
        return Task.CompletedTask;
      });
    var source = _sourceEnvelope(new SweepSourceCommand("origin"));

    // Act
    await dispatcher.CascadeMessageAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), source, DispatchModes.Local);

    // Assert
    var envelope = received;
    await Assert.That(envelope).IsNotNull();
    await Assert.That(ReferenceEquals(envelope, source)).IsFalse();
    await Assert.That(envelope!.DispatchContext.IsDefaultDispatch).IsTrue();
    await Assert.That(logs.Any(m => m.Contains("SINGLETON tracker DISABLED", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task CascadeMessageAsync_NoSourceEnvelopeAndNoAmbientContext_HandsThePublisherNoEnvelopeAsync() {
    // Arrange - null source and no ambient context: the handlers get no envelope and take the ambient
    // context, as a publish's do. A placeholder envelope carried no message, and message security
    // refused it as a null payload (#1410 follow-up)
    var called = false;
    IMessageEnvelope? received = null;
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(),
      untypedPublisher: (message, envelope, ct) => {
        called = true;
        received = envelope;
        return Task.CompletedTask;
      });
    ScopeContextAccessor.CurrentContext = null;
    ScopeContextAccessor.CurrentInitiatingContext = null;

    // Act
    await dispatcher.CascadeMessageAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), sourceEnvelope: null, DispatchModes.Local);

    // Assert
    await Assert.That(called).IsTrue();
    await Assert.That(received).IsNull();
  }

  // ── the per-receptor perspective sync the generated publisher awaits ────────────────────────

  [Test]
  public async Task AwaitPerspectiveSyncForReceptor_ACommand_HasNothingToAwaitAsync() {
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(receptorRegistry: new FixedReceptorRegistry([_syncReceptor("r")])));

    var sync = await dispatcher.CallAwaitPerspectiveSyncForReceptorAsync(new SweepSourceCommand("c"), typeof(SweepSourceCommand), "r");

    await Assert.That(sync).IsNull().Because("only an event is projected, so only an event's handler waits for a perspective");
  }

  [Test]
  public async Task AwaitPerspectiveSyncForReceptor_NoReceptorRegistry_HasNothingToAwaitAsync() {
    var dispatcher = new SweepOutboxDispatcher(_buildProvider());

    var sync = await dispatcher.CallAwaitPerspectiveSyncForReceptorAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), "r");

    await Assert.That(sync).IsNull();
  }

  /// <summary>
  /// Only the named receptor's own sync attributes count: another receptor's, none, or an empty list
  /// leave nothing to await; the named receptor with attributes reaches the wait, which needs a stream id.
  /// </summary>
  [Test]
  [Arguments("another receptor has them")]
  [Arguments("no attributes")]
  [Arguments("an empty list")]
  [Arguments("the receptor has them")]
  public async Task AwaitPerspectiveSyncForReceptor_ByTheNamedReceptorsAttributes_AwaitsOnlyItsOwnAsync(string registered) {
    var receptor = registered switch {
      "another receptor has them" => _syncReceptor("other"),
      "no attributes" => _syncReceptor("r") with { SyncAttributes = null },
      "an empty list" => _syncReceptor("r") with { SyncAttributes = [] },
      _ => _syncReceptor("r"),
    };
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(receptorRegistry: new FixedReceptorRegistry([receptor])));

    // No stream id extractor: even the receptor that has attributes finds no stream to wait on
    var sync = await dispatcher.CallAwaitPerspectiveSyncForReceptorAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), "r");

    await Assert.That(sync).IsNull();
  }

  private static ReceptorInfo _syncReceptor(string receptorId) => new(
    MessageType: typeof(SweepPlainOutboxEvent),
    ReceptorId: receptorId,
    InvokeAsync: static (_, _, _, _, _) => ValueTask.FromResult<object?>(null),
    SyncAttributes: [new ReceptorSyncAttributeInfo(typeof(object), null, 100, Whizbang.Core.Perspectives.Sync.SyncFireBehavior.FireOnSuccess)]);

  /// <summary>A registry that answers the same receptors at every stage.</summary>
  private sealed class FixedReceptorRegistry(IReadOnlyList<ReceptorInfo> receptors) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => receptors;
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  [Test]
  public async Task CascadeMessageAsync_EventStoreMode_WithDebugLogging_PassesTrackedEventIdAsync() {
    // Arrange - EventStore-only mode routes through CascadeToEventStoreOnlyAsync with the
    // SAME eventId used for sync tracking
    var logs = new List<string>();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(logs: logs));

    // Act
    await dispatcher.CascadeMessageAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), sourceEnvelope: null, DispatchModes.EventStore);

    // Assert
    await Assert.That(dispatcher.EventStoreCascades).Count().IsEqualTo(1);
    await Assert.That(dispatcher.EventStoreCascades[0].EventId.HasValue).IsTrue();
  }

  [Test]
  public async Task CascadeMessageAsync_OutboxMode_WithDebugLogging_PassesTrackedEventIdAsync() {
    // Arrange
    var logs = new List<string>();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(logs: logs));

    // Act
    await dispatcher.CascadeMessageAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), sourceEnvelope: null, DispatchModes.Outbox);

    // Assert
    await Assert.That(dispatcher.OutboxCascades).Count().IsEqualTo(1);
    await Assert.That(dispatcher.OutboxCascades[0].EventId.HasValue).IsTrue();
  }

  [Test]
  public async Task CascadeMessageAsync_EventWithIHasStreamId_InheritsStreamIdFromSourceAsync() {
    // Arrange - event stream id empty, source command carries one → IHasStreamId setter branch
    var sourceStreamId = Guid.NewGuid();
    var cascadedEvent = new SweepPubEvent();
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg switch {
        SweepPubEvent pubEvent => pubEvent.StreamId,
        SweepSourceCommand => sourceStreamId,
        _ => null
      }
    };
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(),
      streamIdExtractor: extractor);
    var source = _sourceEnvelope(new SweepSourceCommand("origin"));

    // Act
    await dispatcher.CascadeMessageAsync(cascadedEvent, source, DispatchModes.Outbox);

    // Assert
    await Assert.That(cascadedEvent.StreamId).IsEqualTo(sourceStreamId);
  }

  [Test]
  public async Task CascadeMessageAsync_EventWithoutIHasStreamId_InheritsViaSetStreamIdAsync() {
    // Arrange - event lacks IHasStreamId → generated-setter fallback branch
    var sourceStreamId = Guid.NewGuid();
    var cascadedEvent = new SweepPlainOutboxEvent(Guid.NewGuid());
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg switch {
        SweepPlainOutboxEvent => Guid.Empty,
        SweepSourceCommand => sourceStreamId,
        _ => null
      }
    };
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(),
      streamIdExtractor: extractor);
    var source = _sourceEnvelope(new SweepSourceCommand("origin"));

    // Act
    await dispatcher.CascadeMessageAsync(cascadedEvent, source, DispatchModes.Outbox);

    // Assert
    await Assert.That(extractor.SetCalls).Count().IsEqualTo(1);
    await Assert.That(extractor.SetCalls[0].StreamId).IsEqualTo(sourceStreamId);
  }

  [Test]
  public async Task CascadeMessageAsync_GenerateStreamIdPolicy_AutoGeneratesAsync() {
    // Arrange - no source; [GenerateStreamId]-style policy generates a fresh stream id
    var cascadedEvent = new SweepPubEvent();
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg is SweepPubEvent pubEvent ? pubEvent.StreamId : null,
      OnPolicy = msg => msg is SweepPubEvent ? (true, true) : (false, false)
    };
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(),
      streamIdExtractor: extractor);

    // Act
    await dispatcher.CascadeMessageAsync(cascadedEvent, sourceEnvelope: null, DispatchModes.Outbox);

    // Assert
    await Assert.That(cascadedEvent.StreamId).IsNotEqualTo(Guid.Empty);
  }

  [Test]
  public async Task CascadeMessageAsync_WithSingletonTracker_TracksPerPerspectiveAsync() {
    // Arrange - singleton tracker + type registry → per-perspective tracking loop
    var logs = new List<string>();
    var syncTracker = new SweepSyncEventTrackerLite();
    var registry = new Whizbang.Core.Perspectives.Sync.TrackedEventTypeRegistry(
      new Dictionary<Type, string> { { typeof(SweepPubEvent), "SweepOutboxPerspective" } });
    var streamId = Guid.NewGuid();
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg is SweepPubEvent pubEvent ? pubEvent.StreamId : null
    };
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(syncEventTracker: syncTracker, trackedEventTypeRegistry: registry, logs: logs),
      streamIdExtractor: extractor);

    // Act
    await dispatcher.CascadeMessageAsync(new SweepPubEvent { StreamId = streamId }, sourceEnvelope: null, DispatchModes.Outbox);

    // Assert
    await Assert.That(syncTracker.Tracked).Count().IsEqualTo(1);
    await Assert.That(syncTracker.Tracked[0].Perspective).IsEqualTo("SweepOutboxPerspective");
    await Assert.That(syncTracker.Tracked[0].StreamId).IsEqualTo(streamId);
  }

  /// <summary>
  /// A cascade that generates a stream id for a message the extractor cannot read back tracks the
  /// id it generated: the minted id stands when the message reports none.
  /// </summary>
  [Test]
  public async Task CascadeMessageAsync_GeneratedStreamIdTheExtractorCannotReadBack_TracksTheGeneratedIdAsync() {
    var syncTracker = new SweepSyncEventTrackerLite();
    var registry = new Whizbang.Core.Perspectives.Sync.TrackedEventTypeRegistry(
      new Dictionary<Type, string> { { typeof(SweepPubEvent), "SweepOutboxPerspective" } });
    var extractor = new SweepStreamIdExtractor { OnPolicy = static _ => (true, false), OnExtract = static _ => null };
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(syncEventTracker: syncTracker, trackedEventTypeRegistry: registry),
      streamIdExtractor: extractor);
    var evt = new SweepPubEvent();

    await dispatcher.CascadeMessageAsync(evt, sourceEnvelope: null, DispatchModes.Outbox);

    await Assert.That(evt.StreamId).IsNotEqualTo(Guid.Empty).Because("the cascade generated the stream id");
    await Assert.That(syncTracker.Tracked).Count().IsEqualTo(1);
    await Assert.That(syncTracker.Tracked[0].StreamId).IsEqualTo(evt.StreamId)
      .Because("the extractor reads nothing back, so the generated id is the one tracked");
  }

  // ========================================
  // PublishToOutboxAsync — lines 3412-3432, 3470, 3488-3546
  // ========================================

  [Test]
  public async Task PublishToOutbox_NoRebroadcastSource_WithDebugLogging_SuppressesAsync() {
    // Arrange - a NoRebroadcast source envelope suppresses re-broadcast at the enqueue boundary
    var logs = new List<string>();
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy, logs: logs),
      envelopeSerializer: new SweepEnvelopeSerializer());
    var source = _sourceEnvelope(new SweepSourceCommand("child"), EventFlags.NoRebroadcast);

    // Act
    await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New(), source);

    // Assert
    await Assert.That(strategy.Queued).Count().IsEqualTo(0);
    await Assert.That(logs.Any(m => m.Contains("Suppressed re-broadcast", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task PublishToOutbox_ProviderDisposed_DropsEventWithoutThrowingAsync() {
    // Arrange - build on a REAL scope factory so disposing the provider makes CreateScope throw
    var logs = new List<string>();
    var strategy = new SweepWorkStrategy();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddLogging(builder => {
      builder.SetMinimumLevel(LogLevel.Trace);
      builder.AddProvider(new ListLoggerProvider(logs));
    });
    var provider = services.BuildServiceProvider();
    var dispatcher = new SweepOutboxDispatcher(provider, envelopeSerializer: new SweepEnvelopeSerializer());

    // Warm-up publish: caches the cascade logger and proves the happy path works
    await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New());
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);

    await provider.DisposeAsync();

    // Act - dropping the event during shutdown must NOT throw
    await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New());

    // Assert - nothing new queued, warning logged
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(logs.Any(m => m.Contains("disposed", StringComparison.OrdinalIgnoreCase))).IsTrue();
  }

  [Test]
  public async Task PublishToOutbox_PlainScope_QueuesAndDisposesScopeSynchronouslyAsync() {
    // Arrange - exercise the synchronous outbox publish path
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act
    await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New());

    // Assert — the event was serialized and queued to the outbox strategy.
    // NOTE: the scope-creation/disposal branch cannot be observed through a RecordingScopeFactory
    // test double. The .NET DI container special-cases IServiceScopeFactory and always resolves its
    // own internal engine factory (ServiceProviderEngineScope) from GetRequiredService, ignoring any
    // explicit registration — so RecordingScopeFactory.CreateScope() is never invoked. Asserting on
    // the real engine scope's disposal would require reaching into production internals, so we assert
    // only the observable queue effect here.
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
  }

  [Test]
  public async Task PublishToOutbox_NoStrategy_WithDeferredChannel_QueuesToChannelAsync() {
    // Arrange - no strategy but a deferred channel → event is deferred, not dropped
    var logs = new List<string>();
    var channel = new SweepDeferredChannel();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(deferredChannel: channel, logs: logs),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act
    await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New());

    // Assert
    await Assert.That(channel.Queued).Count().IsEqualTo(1);
    await Assert.That(channel.Queued[0].IsEvent).IsTrue();
    await Assert.That(logs.Any(m => m.Contains("deferred channel", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task PublishToOutbox_SourceStreamId_PropagatesToIHasStreamIdEventAsync() {
    // Arrange - outbox path stream-id inheritance: IHasStreamId setter branch
    var sourceStreamId = Guid.NewGuid();
    var outboxEvent = new SweepPubEvent();
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg switch {
        SweepPubEvent pubEvent => pubEvent.StreamId,
        SweepSourceCommand => sourceStreamId,
        _ => null
      }
    };
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      streamIdExtractor: extractor);
    var source = _sourceEnvelope(new SweepSourceCommand("origin"));

    // Act
    await dispatcher.CallPublishToOutboxAsync(outboxEvent, typeof(SweepPubEvent), MessageId.New(), source);

    // Assert - event inherited the stream id and the queued row carries it
    await Assert.That(outboxEvent.StreamId).IsEqualTo(sourceStreamId);
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued[0].StreamId).IsEqualTo(sourceStreamId);
  }

  [Test]
  public async Task PublishToOutbox_SourceStreamId_PropagatesViaSetStreamIdFallbackAsync() {
    // Arrange - event without IHasStreamId uses the generated-setter fallback
    var sourceStreamId = Guid.NewGuid();
    var outboxEvent = new SweepPlainOutboxEvent(Guid.NewGuid());
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg switch {
        SweepPlainOutboxEvent => Guid.Empty,
        SweepSourceCommand => sourceStreamId,
        _ => null
      }
    };
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      streamIdExtractor: extractor);
    var source = _sourceEnvelope(new SweepSourceCommand("origin"));

    // Act
    await dispatcher.CallPublishToOutboxAsync(outboxEvent, typeof(SweepPlainOutboxEvent), MessageId.New(), source);

    // Assert
    await Assert.That(extractor.SetCalls).Count().IsEqualTo(1);
    await Assert.That(extractor.SetCalls[0].StreamId).IsEqualTo(sourceStreamId);
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
  }

  // ========================================
  // _serializeQueueAndFlushAsync — lines 3656-3674
  // ========================================

  [Test]
  public async Task PublishToOutbox_AmbientCollector_DivertsMessageFromStrategyAsync() {
    // Arrange - an open DispatchOutboxCollector diverts the outbox write
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());
    using var collecting = DispatchOutboxCollector.BeginCollecting();

    // Act
    await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New());

    // Assert - message landed in the collector, never in the strategy, and no flush happened
    await Assert.That(collecting.Collector.Collected).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued).Count().IsEqualTo(0);
    await Assert.That(strategy.FlushCount).IsEqualTo(0);
  }

  [Test]
  public async Task PublishToOutbox_StrategyDisposedOnQueue_DropsEventWithoutFlushAsync() {
    // Arrange - strategy throws ObjectDisposedException on queue (host shutdown race)
    var logs = new List<string>();
    var strategy = new DisposedThrowingStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy, logs: logs),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act - must not throw
    await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New());

    // Assert - flush skipped after the drop
    await Assert.That(strategy.FlushCount).IsEqualTo(0);
    await Assert.That(logs.Any(m => m.Contains("Strategy disposed", StringComparison.Ordinal))).IsTrue();
  }

  // ========================================
  // PublishToOutboxDynamicAsync — lines 3710, 3735-3887
  // ========================================

  [Test]
  public async Task PublishToOutboxDynamic_NoRebroadcastSource_WithDebugLogging_SuppressesAsync() {
    // Arrange
    var logs = new List<string>();
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(strategy: strategy, logs: logs));
    var source = _sourceEnvelope(new SweepSourceCommand("child"), EventFlags.NoRebroadcast);

    // Act
    await dispatcher.CallPublishToOutboxDynamicAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New(), source);

    // Assert
    await Assert.That(strategy.Queued).Count().IsEqualTo(0);
    await Assert.That(logs.Any(m => m.Contains("Suppressed re-broadcast", StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>
  /// A keyed collective cascaded by its runtime type marks its outbox row for a predecessor link, as one published by
  /// its static type does (#1003); an unkeyed one does not. The store makes the link.
  /// </summary>
  [Test]
  public async Task PublishToOutboxDynamic_KeyedCollective_MarksItsRowForALinkAsync() {
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(strategy: strategy));
    var keyed = new DispatcherKeyedCollectiveStreamTests.KeyedFlipCollectiveEvent { Scope = new Whizbang.Core.Messaging.TenantCollectiveScope("t-1"), OrderingKey = "family-7" };
    var unkeyed = new DispatcherKeyedCollectiveStreamTests.KeyedFlipCollectiveEvent {
      Scope = new Whizbang.Core.Messaging.TenantCollectiveScope("t-1"),
      StreamId = Guid.CreateVersion7()
    };

    await dispatcher.CallPublishToOutboxDynamicAsync(keyed, keyed.GetType(), MessageId.New());
    await dispatcher.CallPublishToOutboxDynamicAsync(unkeyed, unkeyed.GetType(), MessageId.New());

    await Assert.That(strategy.Queued[0].CollectiveLinkType).IsEqualTo(TypeNameFormatter.Format(typeof(DispatcherKeyedCollectiveStreamTests.KeyedFlipCollectiveEvent)));
    await Assert.That(strategy.Queued[1].CollectiveLinkType).IsNull();
  }

  /// <summary>
  /// The generated cascade's runtime-type fallthrough writes the copy under the id it was given, or a
  /// new one when it was given none (a cascaded command carries no tracked event id).
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task CascadeByRuntimeType_WritesTheCopyUnderTheGivenIdOrANewOneAsync(bool withEventId) {
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(strategy: strategy));
    Guid? eventId = withEventId ? Guid.CreateVersion7() : null;

    await dispatcher.CallCascadeByRuntimeTypeAsync(new SweepDynamicRegisteredEvent(Guid.NewGuid(), "fallthrough"), eventId);

    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    if (eventId is { } given) {
      await Assert.That(strategy.Queued[0].MessageId).IsEqualTo(given);
    } else {
      await Assert.That(strategy.Queued[0].MessageId).IsNotEqualTo(Guid.Empty);
    }
  }

  /// <summary>
  /// The cascade's preset id is checked by the message's type (#2528): a type carrying
  /// [SuppressGuidOrderingValidation] is written under a non-v7 id, an unattributed type is refused, and the empty
  /// id is refused even for the opted-out type.
  /// </summary>
  [Test]
  public async Task CascadeByRuntimeType_ASuppressedTypeTakesANonV7Id_OthersAndTheEmptyIdAreRefusedAsync() {
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(strategy: strategy));
    var v4 = Guid.Parse("919108f7-52d1-4320-9bac-f847db4148a8");

    await dispatcher.CallCascadeByRuntimeTypeAsync(new SweepSuppressedOrderingEvent(Guid.CreateVersion7(), "opted-out"), v4);

    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued[0].MessageId).IsEqualTo(v4);

    await Assert.That(async () => await dispatcher.CallCascadeByRuntimeTypeAsync(
        new SweepDynamicRegisteredEvent(Guid.CreateVersion7(), "not opted out"), v4))
      .Throws<GuidOrderingException>();
    await Assert.That(async () => await dispatcher.CallCascadeByRuntimeTypeAsync(
        new SweepSuppressedOrderingEvent(Guid.CreateVersion7(), "empty"), Guid.Empty))
      .Throws<GuidOrderingException>();
    await Assert.That(strategy.Queued).Count().IsEqualTo(1).Because("nothing refused was queued");
  }

  /// <summary>
  /// The id generated cascade code writes a copy under when the dispatcher gave it none (#2543): the given id when there
  /// is one; otherwise one derived from the cascade's source envelope, or from the receptor handling the cascade runs in,
  /// and minted only outside both.
  /// </summary>
  [Test]
  public async Task CascadeMessageIdFor_TakesTheGivenIdOrDerivesFromTheSourceOrTheHandlingAsync() {
    var dispatcher = new SweepOutboxDispatcher(_buildProvider());
    var serviceName = new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()).ServiceName;
    var message = new SweepDynamicRegisteredEvent(Guid.NewGuid(), "fallthrough");
    var type = TypeNameFormatter.Format(typeof(SweepDynamicRegisteredEvent));
    var given = (Guid)TrackedGuid.New();
    var source = (Guid)TrackedGuid.New();
    var handled = (Guid)TrackedGuid.New();

    var fromGiven = dispatcher.CallCascadeMessageIdFor(message, _sweepHandling(source), given);
    var fromSource = dispatcher.CallCascadeMessageIdFor(message, _sweepHandling(source), eventId: null);
    MessageId fromHandling;
    using (ReceptorHandling.Enter(_sweepHandling(handled))) {
      fromHandling = dispatcher.CallCascadeMessageIdFor(message, sourceEnvelope: null, eventId: null);
    }
    var outside = dispatcher.CallCascadeMessageIdFor(message, sourceEnvelope: null, eventId: null);

    await Assert.That(fromGiven.Value).IsEqualTo(given);
    await Assert.That(fromSource.Value).IsEqualTo(EmissionIdentity.Derive(source, serviceName, SWEEP_HANDLER, type, 0))
      .Because("a cascade with a source envelope derives its id from it, so a retried handling writes the same copy");
    await Assert.That(fromHandling.Value).IsEqualTo(EmissionIdentity.Derive(handled, serviceName, SWEEP_HANDLER, type, 0))
      .Because("with no source envelope, the handling the cascade runs in is its cause");
    await Assert.That(outside.Value.Version).IsEqualTo(7);
    await Assert.That(outside.Value).IsNotEqualTo(fromHandling.Value);
  }

  private const string SWEEP_HANDLER = "SweepHandler";

  private static MessageEnvelope<object> _sweepHandling(Guid id) => new() {
    MessageId = MessageId.From(id),
    Payload = "origin",
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local, HandlerName = SWEEP_HANDLER },
  };

  /// <summary>
  /// A typed local invoke under a selected policy that sends the message on writes its copy marked as
  /// handled here, with no stream id extractor registered as well (#1410 follow-up).
  /// </summary>
  [Test]
  public async Task LocalInvokeTypedUnderTheSendPolicy_NoStreamIdExtractor_WritesTheCopyMarkedHandledHereAsync() {
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      invoker: static _ => ValueTask.FromResult<object>("done"),
      handleMessageType: typeof(SweepPolicyCommand));

    var result = await dispatcher.LocalInvokeAsync<string>((object)new SweepPolicyCommand(Guid.NewGuid()),
      new DispatchOptions().WithPolicy(Whizbang.Core.Dispatch.Policy.DispatchPolicies.Send.Id));

    await Assert.That(result).IsEqualTo("done");
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued[0].Envelope.DispatchContext.Mode.HasFlag(DispatchModes.LocalDispatch)).IsTrue();
  }

  // ── a batch's held effects when the container cannot say whether an outbox is registered ────

  /// <summary>
  /// A container that cannot answer IsService leaves the dispatcher assuming an outbox, so a batch holds
  /// its handlers' writes behind its copies. With no strategy after all, a batch of events whose handlers
  /// wrote nothing still takes the no-outbox path for its events.
  /// </summary>
  [Test]
  public async Task PublishMany_NoOutboxAfterAll_HandlersWroteNothing_TakesTheNoOutboxPathAsync() {
    var logs = new List<string>();
    var dispatcher = new SweepOutboxDispatcher(new IsServiceUnknownProvider(_buildProvider(logs: logs)), publisherAction: static _ => Task.CompletedTask);

    var receipts = await dispatcher.PublishManyAsync(new object[] { new SweepPlainOutboxEvent(Guid.NewGuid()) });

    await Assert.That(receipts).IsNotEmpty();
    await Assert.That(logs.Any(m => m.Contains("IDeferredOutboxChannel not available", StringComparison.Ordinal))).IsTrue()
      .Because("the event took the no-outbox path: no strategy and no deferred channel, so it is logged");
  }

  /// <summary>
  /// The same batch whose handler sent a command: the command was held as a built outbox message with no
  /// other way out, so the batch fails loudly instead of dropping it behind a warning.
  /// </summary>
  [Test]
  public async Task PublishMany_NoOutboxAfterAll_HandlerSentACommand_FailsInsteadOfDroppingItAsync() {
    var logs = new List<string>();
    SweepOutboxDispatcher? dispatcher = null;
    dispatcher = new SweepOutboxDispatcher(new IsServiceUnknownProvider(_buildProvider(logs: logs)),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      publisherAction: _ => dispatcher!.SendAsync(new SweepPolicyCommand(Guid.NewGuid())));

    await Assert.That(async () => await dispatcher.PublishManyAsync(new object[] { new SweepPlainOutboxEvent(Guid.NewGuid()) }))
      .Throws<InvalidOperationException>();
  }

  /// <summary>
  /// A batch of commands all handled here, whose handlers wrote nothing, with no outbox after all: the
  /// handling here is the delivery, so the batch returns and logs that nothing went out, as before.
  /// </summary>
  [Test]
  public async Task SendMany_NoOutboxAfterAll_AllHandledHere_HandlersWroteNothing_ReturnsAndLogsAsync() {
    var logs = new List<string>();
    var dispatcher = new SweepOutboxDispatcher(new IsServiceUnknownProvider(_buildProvider(logs: logs)),
      invoker: static _ => ValueTask.FromResult<object>("done"),
      handleMessageType: typeof(SweepPolicyCommand));

    var receipts = await dispatcher.SendManyAsync(new object[] { new SweepPolicyCommand(Guid.NewGuid()) });

    await Assert.That(receipts).Count().IsEqualTo(1);
    await Assert.That(logs.Any(m => m.Contains("No IWorkCoordinatorStrategy registered", StringComparison.Ordinal))).IsTrue()
      .Because("the batch reached the no-outbox path and said nothing went out");
  }

  /// <summary>Answers everything its inner provider does except IsService, as a container without it would.</summary>
  private sealed class IsServiceUnknownProvider(IServiceProvider inner) : IServiceProvider {
    public object? GetService(Type serviceType) => serviceType == typeof(IServiceProviderIsService) ? null : inner.GetService(serviceType);
  }

  [Test]
  public async Task PublishToOutboxDynamic_RegisteredEvent_QueuesFullyBuiltOutboxMessageAsync() {
    // Arrange - the event type is registered in the generated JsonSerializerContext,
    // so the runtime-type serialization path completes end to end
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(strategy: strategy));
    var messageId = MessageId.New();
    var dynamicEvent = new SweepDynamicRegisteredEvent(Guid.NewGuid(), "dynamic");

    // Act
    await dispatcher.CallPublishToOutboxDynamicAsync(dynamicEvent, typeof(SweepDynamicRegisteredEvent), messageId);

    // Assert - convention destination, event flag, and messageId-fallback stream id
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    var queued = strategy.Queued[0];
    await Assert.That(queued.MessageId).IsEqualTo(messageId.Value);
    await Assert.That(queued.Destination).IsEqualTo("sweepdynamicregistered");
    await Assert.That(queued.IsEvent).IsTrue();
    await Assert.That(queued.StreamId).IsEqualTo(messageId.Value);
    await Assert.That(queued.MessageType).Contains("SweepDynamicRegisteredEvent");
  }

  [Test]
  public async Task PublishToOutboxDynamic_EventStoreOnly_UsesNullDestinationAsync() {
    // Arrange
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(strategy: strategy));

    // Act
    await dispatcher.CallPublishToOutboxDynamicAsync(
      new SweepDynamicRegisteredEvent(Guid.NewGuid(), "store-only"),
      typeof(SweepDynamicRegisteredEvent),
      MessageId.New(),
      sourceEnvelope: null,
      eventStoreOnly: true);

    // Assert - null destination bypasses transport
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued[0].Destination).IsNull();
  }

  [Test]
  public async Task PublishToOutboxDynamic_EventWithIHasStreamId_InheritsStreamIdFromSourceAsync() {
    // Arrange - dynamic-path stream propagation: IHasStreamId branch
    var sourceStreamId = Guid.NewGuid();
    var dynamicEvent = new SweepDynamicStreamEvent();
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg switch {
        SweepDynamicStreamEvent streamEvent => streamEvent.StreamId,
        SweepSourceCommand => sourceStreamId,
        _ => null
      }
    };
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      streamIdExtractor: extractor);
    var source = _sourceEnvelope(new SweepSourceCommand("origin"));

    // Act
    await dispatcher.CallPublishToOutboxDynamicAsync(dynamicEvent, typeof(SweepDynamicStreamEvent), MessageId.New(), source);

    // Assert
    await Assert.That(dynamicEvent.StreamId).IsEqualTo(sourceStreamId);
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued[0].StreamId).IsEqualTo(sourceStreamId);
  }

  /// <summary>
  /// #3375: an event a handler returns as an interface, or one from a bundle, is written by its run-time type. A service that is a
  /// version behind reads it under the old name too, as one returned as its own type (DispatcherCascadeFlushTests).
  /// </summary>
  [Test]
  public async Task PublishToOutboxDynamic_ARenamedMember_IsWrittenUnderItsOldNameTooAsync() {
    using var needed = Whizbang.Core.Serialization.FormerNameWriting.DecideForTesting(isNeeded: true);
    var strategy = new SweepWorkStrategy();
    var renamed = new DispatcherCascadeFlushTests.CascadeRenamedEvent(Guid.CreateVersion7()) { BuyerName = "Ada" };

    await new SweepOutboxDispatcher(_buildProvider(strategy: strategy)).CallPublishToOutboxDynamicAsync(renamed, renamed.GetType(), MessageId.New());

    var payload = strategy.Queued.Single().Envelope.Payload;
    await Assert.That(payload.GetProperty("BuyerName").GetString()).IsEqualTo("Ada");
    await Assert.That(payload.GetProperty("CustomerName").GetString()).IsEqualTo("Ada");
  }

  [Test]
  public async Task PublishToOutboxDynamic_EventAlreadyHasStreamId_SkipsPropagationAsync() {
    // Arrange - event already carries a stream id → early-return branch, no SetStreamId
    var existingStreamId = Guid.NewGuid();
    var dynamicEvent = new SweepDynamicStreamEvent { StreamId = existingStreamId };
    var extractor = new SweepStreamIdExtractor {
      OnExtract = msg => msg switch {
        SweepDynamicStreamEvent streamEvent => streamEvent.StreamId,
        SweepSourceCommand => Guid.NewGuid(),
        _ => null
      }
    };
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      streamIdExtractor: extractor);
    var source = _sourceEnvelope(new SweepSourceCommand("origin"));

    // Act
    await dispatcher.CallPublishToOutboxDynamicAsync(dynamicEvent, typeof(SweepDynamicStreamEvent), MessageId.New(), source);

    // Assert
    await Assert.That(extractor.SetCalls).Count().IsEqualTo(0);
    await Assert.That(dynamicEvent.StreamId).IsEqualTo(existingStreamId);
    await Assert.That(strategy.Queued[0].StreamId).IsEqualTo(existingStreamId);
  }

  [Test]
  public async Task PublishToOutboxDynamic_ExtractorGoesQuiet_FallsBackToHopMetadataStreamIdAsync() {
    // Arrange - extractor yields a value while hop metadata is built, then goes quiet.
    // The build step must recover the stream id from hop metadata (AggregateId) instead
    // of falling all the way back to the message id.
    var metadataStreamId = Guid.NewGuid();
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      streamIdExtractor: new OneShotStreamIdExtractor(metadataStreamId));
    var messageId = MessageId.New();

    // Act
    await dispatcher.CallPublishToOutboxDynamicAsync(
      new SweepDynamicRegisteredEvent(Guid.NewGuid(), "metadata"),
      typeof(SweepDynamicRegisteredEvent),
      messageId);

    // Assert - stream id came from hop metadata, not the message id fallback
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued[0].StreamId).IsEqualTo(metadataStreamId);
  }

  // ========================================
  // COMMAND CONVENTION DESTINATION — line 3964
  // ========================================

  [Test]
  public async Task SendAsync_InventoryPrefixedCommand_RoutesToInventoryDestinationAsync() {
    // Arrange - "Inventory*" convention branch of _resolveCommandDestination
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act
    var receipt = await dispatcher.SendAsync((object)new InventorySweepCommand("stock"), MessageContext.New());

    // Assert
    await Assert.That(receipt.Status).IsEqualTo(DeliveryStatus.Accepted);
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(strategy.Queued[0].Destination).IsEqualTo("inventory");
  }

  // ========================================
  // OUTBOX DISPATCH ACTIVITY TAGS — lines 4021-4054, 4106-4139
  // ========================================

  [Test]
  [NotInParallel]
  public async Task SendAsync_Generic_OutboxPath_WithActivityListener_TagsDestinationAsync() {
    // Arrange
    var stopped = new List<Activity>();
    using var listener = new ActivityListener {
      ShouldListenTo = source => source.Name == "Whizbang.Execution",
      Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
      ActivityStopped = activity => {
        lock (stopped) {
          stopped.Add(activity);
        }
      }
    };
    ActivitySource.AddActivityListener(listener);

    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act
    var receipt = await dispatcher.SendAsync<SweepManyCommand>(new SweepManyCommand("outbox-activity"));

    // Assert - outbox dispatch activity carries the resolved destination
    await Assert.That(receipt.Status).IsEqualTo(DeliveryStatus.Accepted);
    List<Activity> outboxActivities;
    lock (stopped) {
      outboxActivities = [.. stopped.Where(a => a.OperationName == "Dispatch SweepManyCommand (Outbox)")];
    }
    await Assert.That(outboxActivities.Count).IsGreaterThanOrEqualTo(1);
    await Assert.That(outboxActivities[0].GetTagItem("whizbang.dispatch.destination")).IsEqualTo(strategy.Queued[0].Destination);
  }

  [Test]
  [NotInParallel]
  public async Task SendAsync_NonGeneric_OutboxPath_WithActivityListener_TagsDestinationAsync() {
    // Arrange
    var stopped = new List<Activity>();
    using var listener = new ActivityListener {
      ShouldListenTo = source => source.Name == "Whizbang.Execution",
      Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
      ActivityStopped = activity => {
        lock (stopped) {
          stopped.Add(activity);
        }
      }
    };
    ActivitySource.AddActivityListener(listener);

    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act
    var receipt = await dispatcher.SendAsync((object)new SweepManyCommand("outbox-activity-nongeneric"), MessageContext.New());

    // Assert
    await Assert.That(receipt.Status).IsEqualTo(DeliveryStatus.Accepted);
    List<Activity> outboxActivities;
    lock (stopped) {
      outboxActivities = [.. stopped.Where(a => a.OperationName == "Dispatch SweepManyCommand (Outbox)")];
    }
    await Assert.That(outboxActivities.Count).IsGreaterThanOrEqualTo(1);
    await Assert.That(outboxActivities[0].GetTagItem("whizbang.dispatch.destination")).IsEqualTo(strategy.Queued[0].Destination);
  }

  // ========================================
  // SendManyAsync / PublishManyAsync — lines 4194, 4227, 4700-4705, 4755-4756
  // ========================================

  [Test]
  public async Task SendManyAsync_NonGeneric_NoLocalReceptor_QueuesOutboxAndDisposesScopesAsync() {
    // Arrange - batch outbox path
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());

    // Act
    var receipts = await dispatcher.SendManyAsync(new object[] { new SweepManyCommand("batch-1") });

    // Assert — the batch produced an accepted receipt and queued the message to the outbox.
    // NOTE: scope creation/disposal is not observable via a RecordingScopeFactory. The .NET DI
    // container special-cases IServiceScopeFactory and always resolves its own internal engine
    // factory from GetRequiredService, ignoring the explicit registration, so the test double's
    // CreateScope() is never invoked. We assert only the observable outbox effect.
    await Assert.That(receipts.Count()).IsEqualTo(1);
    await Assert.That(receipts.First().Status).IsEqualTo(DeliveryStatus.Accepted);
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
  }

  [Test]
  public async Task SendManyAsync_AllLocal_NoStrategy_SkipsOutboxWithWarningAsync() {
    // Arrange - every message handled locally + no strategy → outbox skip warning path
    var logs = new List<string>();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(logs: logs),
      invoker: _ => new ValueTask<object>("handled"),
      handleMessageType: typeof(SweepManyCommand));

    // Act
    var receipts = await dispatcher.SendManyAsync(new object[] { new SweepManyCommand("local-only") });

    // Assert - only the local Delivered receipt remains; skip warning logged
    await Assert.That(receipts.Count()).IsEqualTo(1);
    await Assert.That(receipts.First().Status).IsEqualTo(DeliveryStatus.Delivered);
    await Assert.That(logs.Any(m => m.Contains("outbox delivery skipped", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task PublishManyAsync_Generic_WithLocalReceptor_ReturnsDeliveredAndQueuesOutboxAsync() {
    // Arrange - events with a local receptor take the local-publish branch AND queue to outbox
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      invoker: _ => new ValueTask<object>("handled"),
      handleMessageType: typeof(SweepManyEvent));
    var events = new[] { new SweepManyEvent(Guid.NewGuid()), new SweepManyEvent(Guid.NewGuid()) };

    // Act
    var receipts = (await dispatcher.PublishManyAsync<SweepManyEvent>(events)).ToList();

    // Assert - one Delivered receipt per locally-handled event; both queued for outbox
    await Assert.That(receipts.Count).IsEqualTo(2);
    await Assert.That(receipts.All(r => r.Status == DeliveryStatus.Delivered)).IsTrue();
    await Assert.That(strategy.Queued).Count().IsEqualTo(2);
  }

  [Test]
  public async Task PublishManyAsync_NonGeneric_WithLocalReceptor_ReturnsDeliveredAndQueuesOutboxAsync() {
    // Arrange
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      invoker: _ => new ValueTask<object>("handled"),
      handleMessageType: typeof(SweepManyEvent));

    // Act
    var receipts = (await dispatcher.PublishManyAsync(new object[] { new SweepManyEvent(Guid.NewGuid()) })).ToList();

    // Assert
    await Assert.That(receipts.Count).IsEqualTo(1);
    await Assert.That(receipts[0].Status).IsEqualTo(DeliveryStatus.Delivered);
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
  }

  // ========================================
  // _serializeToNewOutboxMessage GUARDS — lines 4937-5006
  // ========================================

  [Test]
  public async Task PublishToOutbox_JsonElementPayload_ThrowsDispatcherBugGuardAsync() {
    // Arrange - passing a raw JsonElement envelope payload is a framework bug; the
    // serializer guard must fail fast with a diagnostic message
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());
    using var document = JsonDocument.Parse("{}");

    // Act & Assert
    await Assert.That(async () =>
        await dispatcher.CallPublishToOutboxAsync(document.RootElement, typeof(JsonElement), MessageId.New()))
      .ThrowsExactly<InvalidOperationException>()
      .WithMessageContaining("BUG IN DISPATCHER");
  }

  [Test]
  public async Task PublishToOutbox_NullPayload_ReportsTheStreamIdUnderTheDeclaredMessageTypeAsync() {
    // Arrange - with no payload there is no runtime type, so the stream id report (#2528) asks the extractor about
    // the declared message type
    var strategy = new SweepWorkStrategy();
    var extractor = new StreamIdTypeRecordingExtractor();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      streamIdExtractor: extractor);

    // Act
    await dispatcher.CallPublishToOutboxAsync<SweepSourceCommand>(null!, typeof(SweepSourceCommand), MessageId.New());

    // Assert
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(extractor.StreamIdTypeQueries).Contains(typeof(SweepSourceCommand));
  }

  [Test]
  public async Task PublishToOutbox_Payload_ReportsTheStreamIdUnderItsRuntimeTypeAsync() {
    // Arrange - a payload declared as object is reported under the type it actually is (#2528)
    var strategy = new SweepWorkStrategy();
    var extractor = new StreamIdTypeRecordingExtractor();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      streamIdExtractor: extractor);

    // Act
    await dispatcher.CallPublishToOutboxAsync<object>(new SweepSourceCommand("x"), typeof(SweepSourceCommand), MessageId.New());

    // Assert
    await Assert.That(strategy.Queued).Count().IsEqualTo(1);
    await Assert.That(extractor.StreamIdTypeQueries).Contains(typeof(SweepSourceCommand));
    await Assert.That(extractor.StreamIdTypeQueries).DoesNotContain(typeof(object));
  }

  [Test]
  public async Task PublishToOutbox_EventWithEmptyStreamIdMetadata_ThrowsInvalidStreamIdAsync() {
    // Arrange - extractor reports Guid.Empty → hop metadata poisons _extractStreamId → guard throws
    var strategy = new SweepWorkStrategy();
    var extractor = new SweepStreamIdExtractor { OnExtract = _ => Guid.Empty };
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer(),
      streamIdExtractor: extractor);

    // Act & Assert
    await Assert.That(async () =>
        await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New()))
      .ThrowsExactly<InvalidStreamIdException>();
  }

  [Test]
  public async Task PublishToOutbox_NoEnvelopeSerializer_ThrowsRequiredRegistrationAsync() {
    // Arrange - strategy exists but IEnvelopeSerializer was never registered
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(_buildProvider(strategy: strategy));

    // Act & Assert
    await Assert.That(async () =>
        await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New()))
      .ThrowsExactly<InvalidOperationException>()
      .WithMessageContaining("IEnvelopeSerializer is required");
  }

  [Test]
  public async Task PublishToOutbox_SerializerReportsJsonElementMessageType_ThrowsCriticalBugAsync() {
    // Arrange - serializer returning a JsonElement MessageType must be caught post-serialization
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new JsonElementMessageTypeSerializer());

    // Act & Assert
    await Assert.That(async () =>
        await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New()))
      .ThrowsExactly<InvalidOperationException>()
      .WithMessageContaining("CRITICAL BUG");
  }

  [Test]
  public async Task PublishToOutbox_SerializerReportsJsonElementEnvelopeType_ThrowsFinalCheckAsync() {
    // Arrange - clean MessageType but JsonElement EnvelopeType slips past the first check
    // and must be caught by the final outbox-message check
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new JsonElementEnvelopeTypeSerializer());

    // Act & Assert
    await Assert.That(async () =>
        await dispatcher.CallPublishToOutboxAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), typeof(SweepPlainOutboxEvent), MessageId.New()))
      .ThrowsExactly<InvalidOperationException>()
      .WithMessageContaining("FINAL CHECK FAILED");
  }

  [Test]
  public async Task PublishAsync_WithAnAmbientCollector_DivertsInsteadOfQueueingAsync() {
    // Composite dispatch opens an ambient collector so a whole fan-out lands as one unit. The
    // publish path checks for it before touching the strategy: with one open the message goes to
    // the collector and the method returns, so nothing reaches the outbox individually.
    //
    // Asserting only that the collector received it would miss the failure that matters. If the
    // early return were lost the message would be collected AND queued -- the composite would
    // publish it once as part of its batch and once on its own, and the duplicate would look
    // like an ordinary retry rather than a dispatch bug.
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());

    using var collecting = DispatchOutboxCollector.BeginCollecting();
    _ = await dispatcher.PublishAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), new DispatchOptions());

    await Assert.That(collecting.Collector.Collected).Count().IsEqualTo(1)
      .Because("an open collector is what composite dispatch uses to gather the fan-out");
    await Assert.That(strategy.Queued).IsEmpty()
      .Because("diverting means instead of, not as well as: queueing here too would publish the "
             + "message twice and the duplicate would read as a retry");
  }

  [Test]
  public async Task PublishAsync_WithNoCollector_QueuesToTheStrategyAsync() {
    // The other side of the same branch, so the assertion above cannot pass merely because this
    // fixture never queues anything.
    var strategy = new SweepWorkStrategy();
    var dispatcher = new SweepOutboxDispatcher(
      _buildProvider(strategy: strategy),
      envelopeSerializer: new SweepEnvelopeSerializer());

    _ = await dispatcher.PublishAsync(new SweepPlainOutboxEvent(Guid.NewGuid()), new DispatchOptions());

    await Assert.That(strategy.Queued).Count().IsEqualTo(1)
      .Because("with no collector open the ordinary outbox path has to run");
  }

}
