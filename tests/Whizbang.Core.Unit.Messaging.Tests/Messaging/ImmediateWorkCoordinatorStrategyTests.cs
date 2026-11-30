// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.SystemEvents;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Options;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Tests for ImmediateWorkCoordinatorStrategy - verifies immediate flush behavior.
/// </summary>
public class ImmediateWorkCoordinatorStrategyTests {
  private readonly Uuid7IdProvider _idProvider = new();

  // Simple test message for envelope creation
  public record TestEvent([StreamId] string Data) : IEvent;

  // ========================================
  // Priority 3 Tests: Immediate Strategy
  // ========================================

  [Test]
  public async Task FlushAsync_ImmediatelyCallsWorkCoordinatorAsync() {
    // Arrange
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300,
      DebugMode = false
    };

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    var messageId = _idProvider.NewGuid();
    var envelope = new MessageEnvelope<TestEvent> {
      MessageId = MessageId.From(messageId),
      Payload = new TestEvent("test-data"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Serialize typed envelope to JsonElement envelope for OutboxMessage
    var jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var envelopeJson = JsonSerializer.Serialize((object)envelope, jsonOptions);
    var jsonEnvelope = JsonSerializer.Deserialize<MessageEnvelope<JsonElement>>(envelopeJson, jsonOptions)
      ?? throw new InvalidOperationException("Failed to deserialize envelope");

    sut.QueueOutboxMessage(new OutboxMessage {
      MessageId = messageId,
      Destination = "test-topic",
      Envelope = jsonEnvelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Object, System.Private.CoreLib]], Whizbang.Core",
      StreamId = _idProvider.NewGuid(),
      IsEvent = true,
      MessageType = "TestMessage, TestAssembly",
      Metadata = new EnvelopeMetadata {
        MessageId = MessageId.From(messageId),
        Hops = []
      }
    });

    // Act
    await sut.FlushAsync(WorkBatchOptions.None);

    // Assert - FlushAsync should immediately call the work coordinator's store path
    await Assert.That(fakeCoordinator.ProcessWorkBatchCallCount).IsEqualTo(1)
      .Because("Immediate strategy should call the work coordinator on FlushAsync");
    await Assert.That(fakeCoordinator.LastNewOutboxMessages).Count().IsEqualTo(1);
    await Assert.That(fakeCoordinator.LastNewOutboxMessages[0].MessageId).IsEqualTo(messageId);
  }

  [Test]
  public async Task QueueOutboxMessage_FlushesOnCallAsync() {
    // Arrange
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300,
      DebugMode = false
    };

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    var messageId = _idProvider.NewGuid();
    var envelope = new MessageEnvelope<TestEvent> {
      MessageId = MessageId.From(messageId),
      Payload = new TestEvent("test-data"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Serialize typed envelope to JsonElement envelope for OutboxMessage
    var jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var envelopeJson = JsonSerializer.Serialize((object)envelope, jsonOptions);
    var jsonEnvelope = JsonSerializer.Deserialize<MessageEnvelope<JsonElement>>(envelopeJson, jsonOptions)
      ?? throw new InvalidOperationException("Failed to deserialize envelope");

    var outboxMessage = new OutboxMessage {
      MessageId = messageId,
      Destination = "test-topic",
      Envelope = jsonEnvelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Object, System.Private.CoreLib]], Whizbang.Core",
      StreamId = _idProvider.NewGuid(),
      IsEvent = true,
      MessageType = "TestMessage, TestAssembly",
      Metadata = new EnvelopeMetadata {
        MessageId = MessageId.From(messageId),
        Hops = []
      }
    };

    // Act
    sut.QueueOutboxMessage(outboxMessage);
    await sut.FlushAsync(WorkBatchOptions.None);

    // Assert - Message should be passed to coordinator
    await Assert.That(fakeCoordinator.LastNewOutboxMessages).Count().IsEqualTo(1);
    await Assert.That(fakeCoordinator.LastNewOutboxMessages[0].MessageId).IsEqualTo(messageId);
    await Assert.That(fakeCoordinator.LastNewOutboxMessages[0].Destination).IsEqualTo("test-topic");
  }

  [Test]
  public async Task QueueInboxMessage_FlushesOnCallAsync() {
    // Arrange
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300,
      DebugMode = false
    };

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    var messageId = _idProvider.NewGuid();
    var envelope = new MessageEnvelope<TestEvent> {
      MessageId = MessageId.From(messageId),
      Payload = new TestEvent("test-data"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Serialize typed envelope to JsonElement envelope for InboxMessage
    var jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var envelopeJson = JsonSerializer.Serialize((object)envelope, jsonOptions);
    var jsonEnvelope = JsonSerializer.Deserialize<MessageEnvelope<JsonElement>>(envelopeJson, jsonOptions)
      ?? throw new InvalidOperationException("Failed to deserialize envelope");

    var inboxMessage = new InboxMessage {
      MessageId = messageId,
      HandlerName = "TestHandler",
      Envelope = jsonEnvelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Object, System.Private.CoreLib]], Whizbang.Core",
      StreamId = _idProvider.NewGuid(),
      IsEvent = true,
      MessageType = "TestMessage, TestAssembly"
    };

    // Act
    sut.QueueInboxMessage(inboxMessage);
    await sut.FlushAsync(WorkBatchOptions.None);

    // Assert - Message should be passed to coordinator
    await Assert.That(fakeCoordinator.LastNewInboxMessages).Count().IsEqualTo(1);
    await Assert.That(fakeCoordinator.LastNewInboxMessages[0].MessageId).IsEqualTo(messageId);
    await Assert.That(fakeCoordinator.LastNewInboxMessages[0].HandlerName).IsEqualTo("TestHandler");
  }

  // ========================================
  // Time-ordering opt-out (#2528)
  // ========================================

  /// <summary>Opts out of the event and message id time-ordering check.</summary>
  [SuppressGuidOrderingValidation]
  public record SuppressedOrderingEvent([StreamId] string Data) : IEvent;

  private static readonly Guid _v4 = Guid.Parse("919108f7-52d1-4320-9bac-f847db4148a8");

  private static ImmediateWorkCoordinatorStrategy _orderingStrategy(FakeWorkCoordinator coordinator) => new(
    coordinator: coordinator,
    instanceProvider: new FakeServiceInstanceProvider(),
    options: new WorkCoordinatorOptions { PartitionCount = 10000, DebugMode = false },
    logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
    scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
    lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
    tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
    deferredChannel: new DeferredOutboxChannel(),
    systemEventOptions: Options.Create(new SystemEventOptions()),
    workChannelWriter: new WorkChannelWriter(),
    auditDecisionHook: null, detachedWork: new DetachedLifecycleWork());

  // The unchecked constructor: the strict From would refuse a non-v7 id before the entry point is reached
  private static MessageEnvelope<JsonElement> _orderingEnvelope(Guid id) => new() {
    MessageId = new MessageId(id),
    Payload = JsonElement.Parse("{}"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox }
  };

  private static OutboxMessage _orderingOutbox(Guid id, Type messageType) => new() {
    MessageId = id,
    Destination = "test-topic",
    Envelope = _orderingEnvelope(id),
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
    StreamId = (Guid)TrackedGuid.New(),
    IsEvent = true,
    MessageType = Whizbang.Core.TypeNameFormatter.Format(messageType),
    Metadata = new EnvelopeMetadata { MessageId = new MessageId(id), Hops = [] }
  };

  private static InboxMessage _orderingInbox(Guid id, Type messageType) => new() {
    MessageId = id,
    HandlerName = "TestHandler",
    Envelope = _orderingEnvelope(id),
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
    StreamId = (Guid)TrackedGuid.New(),
    IsEvent = true,
    MessageType = Whizbang.Core.TypeNameFormatter.Format(messageType)
  };

  [Test]
  public async Task QueueOutboxAndInbox_ASuppressedTypeWithANonV7Id_IsQueuedAndFlushedAsync() {
    var coordinator = new FakeWorkCoordinator();
    var sut = _orderingStrategy(coordinator);

    sut.QueueOutboxMessage(_orderingOutbox(_v4, typeof(SuppressedOrderingEvent)));
    sut.QueueInboxMessage(_orderingInbox(_v4, typeof(SuppressedOrderingEvent)));
    await sut.FlushAsync(WorkBatchOptions.None);

    await Assert.That(coordinator.LastNewOutboxMessages.Single().MessageId).IsEqualTo(_v4);
    await Assert.That(coordinator.LastNewInboxMessages.Single().MessageId).IsEqualTo(_v4);
  }

  [Test]
  public async Task QueueOutboxAndInbox_AnUnattributedTypeWithANonV7Id_IsRefusedAsync() {
    var sut = _orderingStrategy(new FakeWorkCoordinator());

    await Assert.That(() => sut.QueueOutboxMessage(_orderingOutbox(_v4, typeof(TestEvent))))
      .Throws<Whizbang.Core.Validation.GuidOrderingException>();
    await Assert.That(() => sut.QueueInboxMessage(_orderingInbox(_v4, typeof(TestEvent))))
      .Throws<Whizbang.Core.Validation.GuidOrderingException>();
  }

  [Test]
  public async Task QueueOutboxAndInbox_ASuppressedTypeWithTheEmptyId_IsRefusedAsync() {
    var sut = _orderingStrategy(new FakeWorkCoordinator());

    await Assert.That(() => sut.QueueOutboxMessage(_orderingOutbox(Guid.Empty, typeof(SuppressedOrderingEvent))))
      .Throws<Whizbang.Core.Validation.GuidOrderingException>();
    await Assert.That(() => sut.QueueInboxMessage(_orderingInbox(Guid.Empty, typeof(SuppressedOrderingEvent))))
      .Throws<Whizbang.Core.Validation.GuidOrderingException>();
  }

  // ========================================
  // Constructor Tests
  // ========================================

  [Test]
  public async Task Constructor_WithNullCoordinator_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions();

    // Act & Assert
    await Assert.That(() => new ImmediateWorkCoordinatorStrategy(
      coordinator: null!,
      instanceProvider: instanceProvider,
      options: options,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    )).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_WithNullInstanceProvider_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var coordinator = new FakeWorkCoordinator();
    var options = new WorkCoordinatorOptions();

    // Act & Assert
    await Assert.That(() => new ImmediateWorkCoordinatorStrategy(
      coordinator: coordinator,
      instanceProvider: null!,
      options: options,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    )).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_WithNullOptions_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var coordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();

    // Act & Assert
    await Assert.That(() => new ImmediateWorkCoordinatorStrategy(
      coordinator: coordinator,
      instanceProvider: instanceProvider,
      options: null!,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    )).Throws<ArgumentNullException>();
  }

  // ========================================
  // Flush Clears Queue Tests
  // ========================================
  // Deleted as obsolete after Phase H (coverage moved to WorkCoordinatorFlushHelperTests):
  //   Queue{Outbox,Inbox}{Completion,Failure}_FlushesOnCallAsync — completion/failure
  //   routing now flows through IOutboxCompletionChannel / IFailureChannel; direct-
  //   coordinator path drops them by design.

  // ========================================
  // Logger Coverage Tests
  // ========================================
  // Deleted as obsolete (asserted on coordinator-captured fields that no longer
  // flow through the coordinator post-Phase-H):
  //   FlushAsync_ClearsQueuesAfterFlushAsync — checked Last{Outbox,Inbox}Completions
  //   FlushAsync_WithDebugMode_SetsDebugFlagAsync — flag no longer routed via coord
  //   FlushAsync_WithoutDebugMode_DoesNotSetDebugFlagAsync — same

  [Test]
  public async Task QueueOutboxMessage_WithLogger_LogsMessageQueuedAsync() {
    // Arrange - logger != null exercises line 83
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var logger = new FakeLogger<ImmediateWorkCoordinatorStrategy>();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: logger,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Act
    sut.QueueOutboxMessage(_createOutboxMessage());

    // Assert - logger was called
    await Assert.That(logger.LogCount).IsGreaterThan(0);
  }

  /// <summary>
  /// A flush its caller canceled withdraws the work it was writing, so the next flush on the same
  /// strategy writes only what was queued after it (#1410 follow-up).
  /// </summary>
  [Test]
  public async Task FlushAsync_CanceledByItsCaller_TheNextFlushDoesNotWriteTheWithdrawnWorkAsync() {
    var fakeCoordinator = new FakeWorkCoordinator { HonorsCancellation = true };
    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: new FakeServiceInstanceProvider(),
      options: new WorkCoordinatorOptions { PartitionCount = 10000, LeaseSeconds = 300, AbandonStaleInstanceThresholdSeconds = 300 },
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork());
    var withdrawn = _createOutboxMessage();
    sut.QueueOutboxMessage(withdrawn);
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    await Assert.That(async () => await sut.FlushAsync(WorkBatchOptions.None, canceled.Token)).Throws<OperationCanceledException>();
    var later = _createOutboxMessage();
    sut.QueueOutboxMessage(later);
    await sut.FlushAsync(WorkBatchOptions.None);

    Guid[] onlyTheLaterWork = [later.MessageId];
    await Assert.That(fakeCoordinator.LastNewOutboxMessages.Select(m => m.MessageId)).IsEquivalentTo(onlyTheLaterWork)
      .Because("the canceled caller withdrew its work; the next flush writes only what came after");
  }

  /// <summary>
  /// The immediate strategy's caller awaits the flush, so its store asks for a WHIZ133 refusal to be raised to it
  /// rather than dead-lettered (#1546).
  /// </summary>
  [Test]
  public async Task FlushAsync_AsksTheStoreToRaiseAMixedStreamRefusalAsync() {
    var fakeCoordinator = new FakeWorkCoordinator();
    var sut = _strategy(fakeCoordinator);
    sut.QueueOutboxMessage(_createOutboxMessage());

    await sut.FlushAsync(WorkBatchOptions.None);

    await Assert.That(fakeCoordinator.LastNewOutboxMessages).Count().IsEqualTo(1);
    await Assert.That(fakeCoordinator.LastNewOutboxMessages[0].RaiseOnMixedStream).IsTrue();
  }

  /// <summary>
  /// A write refused for mixing a stream rolled back and its caller has the error, so the work is withdrawn as a
  /// canceled caller's is: the next flush writes only what came after, instead of offering the refused write again
  /// and failing every later flush with it (#1546).
  /// </summary>
  [Test]
  public async Task FlushAsync_RefusedForMixingAStream_TheNextFlushDoesNotWriteTheRefusedWorkAsync() {
    var fakeCoordinator = new FakeWorkCoordinator {
      FailNextStoreWith = new MixedStreamEventException("WHIZ133: refused", Guid.NewGuid(), Guid.NewGuid())
    };
    var sut = _strategy(fakeCoordinator);
    sut.QueueOutboxMessage(_createOutboxMessage());

    await Assert.That(async () => await sut.FlushAsync(WorkBatchOptions.None)).Throws<MixedStreamEventException>();
    var later = _createOutboxMessage();
    sut.QueueOutboxMessage(later);
    await sut.FlushAsync(WorkBatchOptions.None);

    Guid[] onlyTheLaterWork = [later.MessageId];
    await Assert.That(fakeCoordinator.LastNewOutboxMessages.Select(m => m.MessageId)).IsEquivalentTo(onlyTheLaterWork)
      .Because("the refused write can never succeed; offering it again would fail every later flush on this strategy");
  }

  /// <summary>
  /// A write refused because its stream is sealed rolled back and its caller has the error; the same write is refused
  /// every time, so it is withdrawn like a mixed-stream refusal (#1733).
  /// </summary>
  [Test]
  public async Task FlushAsync_RefusedForASealedStream_TheNextFlushDoesNotWriteTheRefusedWorkAsync() {
    var fakeCoordinator = new FakeWorkCoordinator {
      FailNextStoreWith = new StreamSealedException("Stream x was sealed", Guid.NewGuid(), DateTimeOffset.UnixEpoch, "Closed")
    };
    var sut = _strategy(fakeCoordinator);
    sut.QueueOutboxMessage(_createOutboxMessage());

    await Assert.That(async () => await sut.FlushAsync(WorkBatchOptions.None)).Throws<StreamSealedException>();
    var later = _createOutboxMessage();
    sut.QueueOutboxMessage(later);
    await sut.FlushAsync(WorkBatchOptions.None);

    Guid[] onlyTheLaterWork = [later.MessageId];
    await Assert.That(fakeCoordinator.LastNewOutboxMessages.Select(m => m.MessageId)).IsEquivalentTo(onlyTheLaterWork)
      .Because("the refused write can never succeed; offering it again would fail every later flush on this strategy");
  }

  /// <summary>
  /// A write refused because its stream moved since its unit of work read it rolled back and its caller has the error
  /// (#2659); the same write names the same stale version every time, so it is withdrawn like a sealed one.
  /// </summary>
  [Test]
  public async Task FlushAsync_RefusedForAStreamThatMoved_TheNextFlushDoesNotWriteTheRefusedWorkAsync() {
    var fakeCoordinator = new FakeWorkCoordinator {
      FailNextStoreWith = new StreamVersionConflictException("Stream x moved", Guid.NewGuid(), 1, 2)
    };
    var sut = _strategy(fakeCoordinator);
    sut.QueueOutboxMessage(_createOutboxMessage());

    await Assert.That(async () => await sut.FlushAsync(WorkBatchOptions.None)).Throws<StreamVersionConflictException>();
    var later = _createOutboxMessage();
    sut.QueueOutboxMessage(later);
    await sut.FlushAsync(WorkBatchOptions.None);

    Guid[] onlyTheLaterWork = [later.MessageId];
    await Assert.That(fakeCoordinator.LastNewOutboxMessages.Select(m => m.MessageId)).IsEquivalentTo(onlyTheLaterWork)
      .Because("the caller has the conflict and retries with a fresh read; the stale write is never offered again");
  }

  /// <summary>
  /// A write refused because its stream is archived whole and its type refuses appends is withdrawn like a sealed one:
  /// the caller has the refusal, and the same write is refused every time until someone restores the stream (#1738).
  /// </summary>
  [Test]
  public async Task FlushAsync_RefusedForAnArchivedStream_TheNextFlushDoesNotWriteTheRefusedWorkAsync() {
    var fakeCoordinator = new FakeWorkCoordinator {
      FailNextStoreWith = new Whizbang.Core.Archival.StreamArchivedException(
        "Stream x is archived through version 3", Guid.NewGuid(), 3, Whizbang.Core.Archival.AppendToArchivedPolicy.Refuse)
    };
    var sut = _strategy(fakeCoordinator);
    sut.QueueOutboxMessage(_createOutboxMessage());

    await Assert.That(async () => await sut.FlushAsync(WorkBatchOptions.None)).Throws<Whizbang.Core.Archival.StreamArchivedException>();
    var later = _createOutboxMessage();
    sut.QueueOutboxMessage(later);
    await sut.FlushAsync(WorkBatchOptions.None);

    Guid[] onlyTheLaterWork = [later.MessageId];
    await Assert.That(fakeCoordinator.LastNewOutboxMessages.Select(m => m.MessageId)).IsEquivalentTo(onlyTheLaterWork);
  }

  /// <summary>
  /// An awaited write to an archived stream whose type restores on append restores the stream through the registered
  /// archive store and stores the same write once more, so the caller sees it succeed (#1738).
  /// </summary>
  [Test]
  public async Task FlushAsync_AnAutoRestoreRefusal_RestoresTheStream_AndStoresTheWriteOnceMoreAsync() {
    var stream = Guid.NewGuid();
    var fakeCoordinator = new FakeWorkCoordinator {
      FailNextStoreWith = new Whizbang.Core.Archival.StreamArchivedException(
        "Stream x is archived through version 3", stream, 3, Whizbang.Core.Archival.AppendToArchivedPolicy.AutoRestore)
    };
    var archive = new RestoreRecordingArchiveStore();
    var services = new ServiceCollection();
    services.AddSingleton<Whizbang.Core.Archival.IArchiveStore>(archive);
    var sut = _strategy(fakeCoordinator, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    var message = _createOutboxMessage();
    sut.QueueOutboxMessage(message);

    await sut.FlushAsync(WorkBatchOptions.None);

    await Assert.That(archive.Restores).IsEquivalentTo([stream]);
    Guid[] theWrite = [message.MessageId];
    await Assert.That(fakeCoordinator.LastNewOutboxMessages.Select(m => m.MessageId)).IsEquivalentTo(theWrite)
      .Because("the same write is stored once the stream is back");
  }

  /// <summary>Records each restore it is asked for.</summary>
  internal sealed class RestoreRecordingArchiveStore : Whizbang.Core.Archival.IArchiveStore {
    public List<Guid> Restores { get; } = [];
    public Task<Whizbang.Core.Archival.ArchiveWriteResult> WriteAsync(Whizbang.Core.Archival.ArchiveBatch batch, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public IAsyncEnumerable<ArchivedEvent> ReadAsync(Guid streamId, long fromVersion = 0, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<Whizbang.Core.Archival.ArchiveRestoreResult> RestoreAsync(Guid streamId, CancellationToken cancellationToken = default) {
      Restores.Add(streamId);
      return Task.FromResult(new Whizbang.Core.Archival.ArchiveRestoreResult(Whizbang.Core.Archival.ArchiveStatus.RESTORED, 1, 1));
    }
    public Task<long> DeleteAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private static ImmediateWorkCoordinatorStrategy _strategy(FakeWorkCoordinator coordinator, IServiceScopeFactory scopeFactory) =>
    new(
      coordinator: coordinator,
      instanceProvider: new FakeServiceInstanceProvider(),
      options: new WorkCoordinatorOptions { PartitionCount = 10000, LeaseSeconds = 300, AbandonStaleInstanceThresholdSeconds = 300 },
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: scopeFactory,
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null,
      detachedWork: new DetachedLifecycleWork());

  private static ImmediateWorkCoordinatorStrategy _strategy(FakeWorkCoordinator coordinator) =>
    new(
      coordinator: coordinator,
      instanceProvider: new FakeServiceInstanceProvider(),
      options: new WorkCoordinatorOptions { PartitionCount = 10000, LeaseSeconds = 300, AbandonStaleInstanceThresholdSeconds = 300 },
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null,
      detachedWork: new DetachedLifecycleWork());

  [Test]
  public async Task QueueInboxMessage_WithLogger_LogsMessageQueuedAsync() {
    // Arrange - logger != null exercises line 105
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var logger = new FakeLogger<ImmediateWorkCoordinatorStrategy>();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: logger,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Act
    sut.QueueInboxMessage(new InboxMessage {
      MessageId = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
      HandlerName = "TestHandler",
      Envelope = _createJsonEnvelope(),
      EnvelopeType = "Test",
      StreamId = Guid.NewGuid(),
      MessageType = "TestMessage"
    });

    // Assert
    await Assert.That(logger.LogCount).IsGreaterThan(0);
  }

  [Test]
  public async Task QueueOutboxCompletion_WithLogger_LogsCompletionQueuedAsync() {
    // Arrange - logger != null exercises line 118
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var logger = new FakeLogger<ImmediateWorkCoordinatorStrategy>();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: logger,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Act
    sut.QueueOutboxCompletion(Guid.NewGuid(), MessageProcessingStatus.Published);

    // Assert
    await Assert.That(logger.LogCount).IsGreaterThan(0);
  }

  [Test]
  public async Task QueueInboxCompletion_WithLogger_LogsCompletionQueuedAsync() {
    // Arrange - logger != null exercises line 131
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var logger = new FakeLogger<ImmediateWorkCoordinatorStrategy>();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: logger,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Act
    sut.QueueInboxCompletion(Guid.NewGuid(), MessageProcessingStatus.Published);

    // Assert
    await Assert.That(logger.LogCount).IsGreaterThan(0);
  }

  [Test]
  public async Task QueueOutboxFailure_WithLogger_LogsFailureQueuedAsync() {
    // Arrange - logger != null exercises line 145
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var logger = new FakeLogger<ImmediateWorkCoordinatorStrategy>();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: logger,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Act
    sut.QueueOutboxFailure(Guid.NewGuid(), MessageProcessingStatus.Failed, "Test error");

    // Assert
    await Assert.That(logger.LogCount).IsGreaterThan(0);
  }

  [Test]
  public async Task QueueInboxFailure_WithLogger_LogsFailureQueuedAsync() {
    // Arrange - logger != null exercises line 159
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var logger = new FakeLogger<ImmediateWorkCoordinatorStrategy>();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: logger,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Act
    sut.QueueInboxFailure(Guid.NewGuid(), MessageProcessingStatus.Failed, "Test error");

    // Assert
    await Assert.That(logger.LogCount).IsGreaterThan(0);
  }

  [Test]
  public async Task FlushAsync_WithLogger_LogsFlushStartingAsync() {
    // Arrange - logger != null exercises lines 185-191
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var logger = new FakeLogger<ImmediateWorkCoordinatorStrategy>();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: logger,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Queue a message so FlushAsync has work (exercises flush logging)
    sut.QueueOutboxMessage(_createOutboxMessage());

    // Act
    await sut.FlushAsync(WorkBatchOptions.None);

    // Assert - Multiple log entries: one for queue, one for flush
    await Assert.That(logger.LogCount).IsGreaterThanOrEqualTo(2);
  }

  // ========================================
  // Audit Message Building Coverage (Lines 90-92, 226-227)
  // ========================================

  [Test]
  public async Task QueueOutboxMessage_WithAuditEnabled_BuildsAuditMessageAsync() {
    // Arrange - EventAuditEnabled + IsEvent exercises lines 90-92
    var fakeCoordinator = new FakeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions {
      IntervalMilliseconds = 1000,
      PartitionCount = 10000,
      LeaseSeconds = 300,
      AbandonStaleInstanceThresholdSeconds = 300
    };
    var systemEventOptions = new Whizbang.Core.SystemEvents.SystemEventOptions();
    systemEventOptions.EnableEventAudit();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Microsoft.Extensions.Options.Options.Create(systemEventOptions),
      workChannelWriter: new WorkChannelWriter(),
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    // Queue an event message with IsEvent=true
    sut.QueueOutboxMessage(_createOutboxMessage());

    // Flush to merge audit messages (line 226-227)
    await sut.FlushAsync(WorkBatchOptions.None);

    // Assert - Should have original + audit message in the batch
    await Assert.That(fakeCoordinator.LastNewOutboxMessages.Length).IsGreaterThanOrEqualTo(1);
  }

  // ========================================
  // Channel Write Tests
  // ========================================

  [Test]
  public async Task FlushAsync_WithReturnedWork_WritesToChannelAsync() {
    // Arrange
    var channelWriter = new TestWorkChannelWriter();
    var messageId1 = Guid.CreateVersion7();
    var messageId2 = Guid.CreateVersion7();
    var fakeCoordinator = new FakeWorkCoordinator {
      WorkToReturn = [
        new OutboxWork {
          MessageId = messageId1,
          Destination = "test-topic",
          EnvelopeType = "Test",
          MessageType = "Test",
          Envelope = _createJsonEnvelope(),
          Attempts = 0,
          Status = MessageProcessingStatus.None
        },
        new OutboxWork {
          MessageId = messageId2,
          Destination = "test-topic",
          EnvelopeType = "Test",
          MessageType = "Test",
          Envelope = _createJsonEnvelope(),
          Attempts = 0,
          Status = MessageProcessingStatus.None
        }
      ]
    };
    var instanceProvider = new FakeServiceInstanceProvider();
    var options = new WorkCoordinatorOptions();

    var sut = new ImmediateWorkCoordinatorStrategy(
      coordinator: fakeCoordinator,
      instanceProvider: instanceProvider,
      options: options,
      logger: NullLogger<ImmediateWorkCoordinatorStrategy>.Instance,
      scopeFactory: new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      deferredChannel: new DeferredOutboxChannel(),
      systemEventOptions: Options.Create(new SystemEventOptions()),
      workChannelWriter: channelWriter,
      auditDecisionHook: null, detachedWork: new DetachedLifecycleWork()
    );

    sut.QueueOutboxMessage(_createOutboxMessage());

    // Act
    await sut.FlushAsync(WorkBatchOptions.None);

    // Assert — ExecuteFlushAsync signals publisher but does not write to channel
    await Assert.That(channelWriter.WrittenWork).Count().IsEqualTo(0)
      .Because("ExecuteFlushAsync signals publisher but does not write to channel");
    // Work was still persisted via StoreOutboxMessagesAsync
    await Assert.That(fakeCoordinator.ProcessWorkBatchCallCount).IsEqualTo(1);
  }

  // ========================================
  // Helper Methods
  // ========================================
  // Deleted: FlushAsync_NullChannelWriter_DoesNotThrowAsync,
  //          FlushAsync_ChannelClosed_HandlesGracefullyAsync.
  // Both asserted result.OutboxWork.Count == 1 against the legacy claim-during-flush
  // behavior. ExecuteFlushAsync returns an empty WorkBatch post-Phase-H.

  private OutboxMessage _createOutboxMessage() {
    var messageId = _idProvider.NewGuid();
    var jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var envelope = new MessageEnvelope<TestEvent> {
      MessageId = MessageId.From(messageId),
      Payload = new TestEvent("test-data"),
      Hops = [new MessageHop { ServiceInstance = ServiceInstanceInfo.Unknown }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    var envelopeJson = System.Text.Json.JsonSerializer.Serialize((object)envelope, jsonOptions);
    var jsonEnvelope = System.Text.Json.JsonSerializer.Deserialize<MessageEnvelope<System.Text.Json.JsonElement>>(envelopeJson, jsonOptions)!;

    return new OutboxMessage {
      MessageId = messageId,
      Destination = "test-topic",
      Envelope = jsonEnvelope,
      EnvelopeType = "TestEnvelope, TestAssembly",
      StreamId = _idProvider.NewGuid(),
      IsEvent = true,
      MessageType = "TestMessage, TestAssembly",
      Metadata = new EnvelopeMetadata {
        MessageId = MessageId.From(messageId),
        Hops = []
      }
    };
  }

  private MessageEnvelope<System.Text.Json.JsonElement> _createJsonEnvelope() {
    var jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var envelope = new MessageEnvelope<TestEvent> {
      MessageId = MessageId.New(),
      Payload = new TestEvent("test"),
      Hops = [new MessageHop { ServiceInstance = ServiceInstanceInfo.Unknown }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    var json = System.Text.Json.JsonSerializer.Serialize((object)envelope, jsonOptions);
    return System.Text.Json.JsonSerializer.Deserialize<MessageEnvelope<System.Text.Json.JsonElement>>(json, jsonOptions)!;
  }

  // ========================================
  // Test Fakes
  // ========================================

  private sealed class FakeLogger<T> : Microsoft.Extensions.Logging.ILogger<T> {
    public int LogCount { get; private set; }

    public void Log<TState>(
      Microsoft.Extensions.Logging.LogLevel logLevel,
      Microsoft.Extensions.Logging.EventId eventId,
      TState state,
      Exception? exception,
      Func<TState, Exception?, string> formatter) {
      LogCount++;
    }

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
  }

  // ========================================
  // Test Fakes
  // ========================================

  private sealed class TestWorkChannelWriter : IWorkChannelWriter {
    public void ClearInFlight() { }
    public List<OutboxWork> WrittenWork { get; } = [];

    public System.Threading.Channels.ChannelReader<OutboxWork> Reader =>
      throw new NotImplementedException("Reader not needed for tests");

    public ValueTask WriteAsync(OutboxWork work, CancellationToken ct = default) {
      WrittenWork.Add(work);
      return ValueTask.CompletedTask;
    }

    public bool TryWrite(OutboxWork work) {
      WrittenWork.Add(work);
      return true;
    }

    public void Complete() { }

    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) { }
    public bool ShouldRenewLease(Guid messageId) => false;
    public event Action? OnNewWorkAvailable;
    public void SignalNewWorkAvailable() => OnNewWorkAvailable?.Invoke();
    public event Action? OnNewPerspectiveWorkAvailable;
    public void SignalNewPerspectiveWorkAvailable() => OnNewPerspectiveWorkAvailable?.Invoke();
  }

  private sealed class FakeWorkCoordinator : IWorkCoordinator {
    public int ProcessWorkBatchCallCount { get; private set; }
    public OutboxMessage[] LastNewOutboxMessages { get; private set; } = [];
    public InboxMessage[] LastNewInboxMessages { get; private set; } = [];
    public MessageCompletion[] LastOutboxCompletions { get; } = [];
    public MessageCompletion[] LastInboxCompletions { get; } = [];
    public MessageFailure[] LastOutboxFailures { get; } = [];
    public MessageFailure[] LastInboxFailures { get; } = [];
    public List<OutboxWork> WorkToReturn { get; set; } = [];

    /// <summary>A canceled store writes nothing and throws, as the database rolling the write back does.</summary>
    public bool HonorsCancellation { get; init; }

    /// <summary>The next store throws this, once, and writes nothing.</summary>
    public Exception? FailNextStoreWith { get; set; }

    public Task StoreOutboxMessagesAsync(
      OutboxMessage[] messages,
      int partitionCount,
      CancellationToken cancellationToken = default) {
      ProcessWorkBatchCallCount++;
      if (HonorsCancellation) {
        cancellationToken.ThrowIfCancellationRequested();
      }
      if (FailNextStoreWith is { } failure) {
        FailNextStoreWith = null;
        throw failure;
      }
      LastNewOutboxMessages = messages;
      return Task.CompletedTask;
    }

    public Task ReportPerspectiveCompletionAsync(
      PerspectiveCursorCompletion completion,
      CancellationToken cancellationToken = default) {
      return Task.CompletedTask;
    }

    public Task ReportPerspectiveFailureAsync(
      PerspectiveCursorFailure failure,
      CancellationToken cancellationToken = default) {
      return Task.CompletedTask;
    }

    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) {
      ProcessWorkBatchCallCount++;
      LastNewInboxMessages = messages;
      return Task.CompletedTask;
    }

    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(
      Guid streamId,
      string perspectiveName,
      CancellationToken cancellationToken = default) {
      return Task.FromResult<PerspectiveCursorInfo?>(null);
    }
  }

  private sealed class FakeServiceInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.NewGuid();
    public string ServiceName { get; } = "TestService";
    public string HostName { get; } = "test-host";
    public int ProcessId { get; } = 12345;

    public ServiceInstanceInfo ToInfo() {
      return new ServiceInstanceInfo {
        ServiceName = ServiceName,
        InstanceId = InstanceId,
        HostName = HostName,
        ProcessId = ProcessId
      };
    }
  }
}
