// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707, CS0067

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Deep coverage tests for ServiceBusConsumerWorker targeting uncovered paths:
/// - PauseAllSubscriptionsAsync / ResumeAllSubscriptionsAsync
/// - StartAsync with DestinationFilter metadata
/// - StartAsync with multiple subscriptions
/// - _handleMessageAsync full pipeline (dedup, lifecycle, flush)
/// - _handleMessageAsync error/exception path
/// - _handleMessageAsync duplicate detection (empty work)
/// - _startInboxActivity with valid TraceParent
/// - _startInboxActivity with null TraceParent
/// - _serializeToNewInboxMessage with JsonElement envelope
/// - _serializeToNewInboxMessage with strongly-typed envelope
/// - _serializeToNewInboxMessage null/empty envelopeType guard
/// - _serializeToNewInboxMessage JsonElement payload mismatch guard
/// - _extractMessageTypeFromEnvelopeType valid parsing
/// - _extractMessageTypeFromEnvelopeType invalid format
/// - _extractMessageTypeFromEnvelopeType empty extraction
/// - _extractStreamId with AggregateId metadata
/// - _extractStreamId without metadata (falls back to MessageId)
/// - _isEventWithoutPerspectives with null registry
/// - _isEventWithoutPerspectives with matching perspective
/// - _isEventWithoutPerspectives with non-matching perspectives
/// - _invokePreInboxLifecycleAsync with null receptorInvoker
/// - _invokePostInboxLifecycleAsync PostLifecycle for events without perspectives (coordinator path)
/// - _invokePostInboxLifecycleAsync PostLifecycle for events without perspectives (fallback path)
/// - _invokePostInboxLifecycleAsync skip PostLifecycle for events with perspectives
/// - _deserializeEvent with unresolvable type
/// - _deserializeEvent with exception
/// - StopAsync disposes subscriptions
/// </summary>
[Category("Workers")]
public class ServiceBusConsumerWorkerDeepCoverageTests {

  // ========================================
  // Constructor Null Guard Tests
  // ========================================

  [Test]
  public async Task Constructor_NullTransport_ThrowsArgumentNullExceptionAsync() {
    await Assert.ThrowsAsync<ArgumentNullException>(async () => {
      _ = new ServiceBusConsumerWorker(
        transport: null!,
        scopeFactory: _buildScopeFactory(),
        logger: new TestLogger<ServiceBusConsumerWorker>(),
        orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        envelopeSerializer: new EnvelopeSerializer(),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()));
      await Task.CompletedTask;
    });
  }

  [Test]
  public async Task Constructor_NullScopeFactory_ThrowsArgumentNullExceptionAsync() {
    await Assert.ThrowsAsync<ArgumentNullException>(async () => {
      _ = new ServiceBusConsumerWorker(
        transport: new DeepCoverageTransport(),
        scopeFactory: null!,
        logger: new TestLogger<ServiceBusConsumerWorker>(),
        orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        envelopeSerializer: new EnvelopeSerializer(),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()));
      await Task.CompletedTask;
    });
  }

  [Test]
  public async Task Constructor_NullRoutingOptions_ThrowsArgumentNullExceptionAsync() {
    // #3295: the routing decides the echo rules, so a worker built without it is refused, not run without them.
    await Assert.ThrowsAsync<ArgumentNullException>(async () => {
      _ = new ServiceBusConsumerWorker(
        transport: new DeepCoverageTransport(),
        scopeFactory: _buildScopeFactory(),
        logger: new TestLogger<ServiceBusConsumerWorker>(),
        orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        envelopeSerializer: new EnvelopeSerializer(),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        routingOptions: null!);
      await Task.CompletedTask;
    });
  }

  [Test]
  public async Task Constructor_NullLogger_ThrowsArgumentNullExceptionAsync() {
    await Assert.ThrowsAsync<ArgumentNullException>(async () => {
      _ = new ServiceBusConsumerWorker(
        transport: new DeepCoverageTransport(),
        scopeFactory: _buildScopeFactory(),
        logger: null!,
        orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        envelopeSerializer: new EnvelopeSerializer(),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()));
      await Task.CompletedTask;
    });
  }

  [Test]
  public async Task Constructor_NullOrderedProcessor_ThrowsArgumentNullExceptionAsync() {
    await Assert.ThrowsAsync<ArgumentNullException>(async () => {
      _ = new ServiceBusConsumerWorker(
        transport: new DeepCoverageTransport(),
        scopeFactory: _buildScopeFactory(),
        logger: new TestLogger<ServiceBusConsumerWorker>(),
        orderedProcessor: null!,
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        envelopeSerializer: new EnvelopeSerializer(),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()));
      await Task.CompletedTask;
    });
  }

  [Test]
  public async Task Constructor_NullOptions_DefaultsToEmptyOptionsAsync() {
    // options parameter is nullable with default null - should not throw
    var transport = new DeepCoverageTransport();
    var worker = new ServiceBusConsumerWorker(
      transport: transport,
      scopeFactory: _buildScopeFactory(),
      logger: new TestLogger<ServiceBusConsumerWorker>(),
      orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      envelopeSerializer: new EnvelopeSerializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()),
      options: null);

    // Should start successfully with no subscriptions
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));
    await worker.StopAsync(CancellationToken.None);

    // "Defaults to empty options" is a claim about what the worker subscribes to: nothing. A
    // default that invented a topic would have this host quietly consuming a destination no one
    // configured, which is worse than the startup failure the null was allowed to avoid.
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(0);
    await Assert.That(transport.CreatedSubscriptions.Count).IsEqualTo(0);
  }

  // ========================================
  // PauseAllSubscriptionsAsync / ResumeAllSubscriptionsAsync
  // ========================================

  [Test]
  public async Task PauseAllSubscriptionsAsync_PausesAllActiveSubscriptionsAsync() {
    // Arrange
    var transport = new DeepCoverageTransport();
    var options = new ServiceBusConsumerOptions {
      Subscriptions = [
        new TopicSubscription("topic-1", "sub-1"),
        new TopicSubscription("topic-2", "sub-2")
      ]
    };

    var worker = _createWorker(transport, options);
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Act
    await worker.PauseAllSubscriptionsAsync();

    // Assert - subscriptions were paused
    await Assert.That(transport.CreatedSubscriptions.Count).IsEqualTo(2);
    foreach (var sub in transport.CreatedSubscriptions) {
      await Assert.That(sub.IsActive).IsFalse();
    }

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ResumeAllSubscriptionsAsync_ResumesAllPausedSubscriptionsAsync() {
    // Arrange
    var transport = new DeepCoverageTransport();
    var options = new ServiceBusConsumerOptions {
      Subscriptions = [
        new TopicSubscription("topic-1", "sub-1")
      ]
    };

    var worker = _createWorker(transport, options);
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));
    await worker.PauseAllSubscriptionsAsync();

    // Act
    await worker.ResumeAllSubscriptionsAsync();

    // Assert - subscriptions were resumed
    await Assert.That(transport.CreatedSubscriptions[0].IsActive).IsTrue();

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task PauseAllSubscriptionsAsync_NoSubscriptions_DoesNotThrowAsync() {
    // Arrange - no subscriptions configured
    var transport = new DeepCoverageTransport();
    var worker = _createWorker(transport, new ServiceBusConsumerOptions());
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Act - should not throw
    await worker.PauseAllSubscriptionsAsync();
    await worker.StopAsync(CancellationToken.None);

    // Nothing to pause, and nothing conjured to pause: an options set with no subscriptions must
    // leave the transport untouched rather than subscribing to a default destination.
    await Assert.That(transport.CreatedSubscriptions.Count).IsEqualTo(0);
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(0);
  }

  [Test]
  public async Task ResumeAllSubscriptionsAsync_NoSubscriptions_DoesNotThrowAsync() {
    var transport = new DeepCoverageTransport();
    var worker = _createWorker(transport, new ServiceBusConsumerOptions());
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    await worker.ResumeAllSubscriptionsAsync();
    await worker.StopAsync(CancellationToken.None);

    // Nothing to resume, and nothing conjured to resume: an options set with no subscriptions
    // must leave the transport untouched rather than subscribing to a default destination.
    await Assert.That(transport.CreatedSubscriptions.Count).IsEqualTo(0);
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(0);
  }

  // ========================================
  // StartAsync Tests
  // ========================================

  [Test]
  public async Task StartAsync_WithDestinationFilter_PassesFilterMetadataToTransportAsync() {
    // Arrange
    var transport = new DeepCoverageTransport();
    var options = new ServiceBusConsumerOptions {
      Subscriptions = [
        new TopicSubscription("events", "inventory-sub", DestinationFilter: "inventory-service")
      ]
    };

    var worker = _createWorker(transport, options);

    // Act
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Assert
    await Assert.That(transport.LastDestination).IsNotNull();
    await Assert.That(transport.LastDestination!.Address).IsEqualTo("events");
    await Assert.That(transport.LastDestination!.RoutingKey).IsEqualTo("inventory-sub");
    await Assert.That(transport.LastDestination!.Metadata).IsNotNull();
    await Assert.That(transport.LastDestination!.Metadata!.ContainsKey("DestinationFilter")).IsTrue();

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task StartAsync_WithoutDestinationFilter_NoMetadataAsync() {
    // Arrange
    var transport = new DeepCoverageTransport();
    var options = new ServiceBusConsumerOptions {
      Subscriptions = [
        new TopicSubscription("events", "my-sub")
      ]
    };

    var worker = _createWorker(transport, options);

    // Act
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Assert - no metadata when no DestinationFilter
    await Assert.That(transport.LastDestination).IsNotNull();
    await Assert.That(transport.LastDestination!.Metadata).IsNull();

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task StartAsync_MultipleSubscriptions_CreatesAllAsync() {
    // Arrange
    var transport = new DeepCoverageTransport();
    var options = new ServiceBusConsumerOptions {
      Subscriptions = [
        new TopicSubscription("topic-a", "sub-a"),
        new TopicSubscription("topic-b", "sub-b"),
        new TopicSubscription("topic-c", "sub-c")
      ]
    };

    var worker = _createWorker(transport, options);

    // Act
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Assert
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(3);
    await Assert.That(transport.CreatedSubscriptions.Count).IsEqualTo(3);

    await worker.StopAsync(CancellationToken.None);
  }

  // ========================================
  // HandleMessage Pipeline Tests
  // ========================================

  [Test]
  public async Task HandleMessage_FullPipeline_ProcessesMessageEndToEndAsync() {
    // Arrange - set up transport that captures the handler and invokes it
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var inboxWork = new InboxWork {
      MessageId = messageId.Value,
      Envelope = _createJsonEnvelope(messageId, streamId),
      MessageType = "Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests",
      Status = MessageProcessingStatus.None,
      Attempts = 0
    };

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch {
        InboxWork = [inboxWork],
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Act - invoke the captured handler with a JsonElement envelope
    var envelope = _createJsonEnvelope(messageId, streamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);

    // Assert - strategy received flush calls
    await Assert.That(strategy.FlushCallCount).IsGreaterThanOrEqualTo(2);

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_DuplicateMessage_SkipsProcessingAsync() {
    // Arrange - FlushAsync returns empty InboxWork for this message (already processed)
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch {
        InboxWork = [], // No work - duplicate
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Act - handler should return without invoking further processing
    var envelope = _createJsonEnvelope(messageId, Guid.NewGuid());
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);

    // Assert - only one flush (the initial dedup flush), no second flush for completions
    await Assert.That(strategy.FlushCallCount).IsEqualTo(1);

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_WhenProcessingThrows_SetsErrorStatusAndRethrowsAsync() {
    // Arrange
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();

    var throwOnSecondFlush = new ThrowingWorkCoordinatorStrategy(
      firstFlush: new WorkBatch {
        InboxWork = [new InboxWork {
          MessageId = messageId.Value,
          Envelope = _createJsonEnvelope(messageId, Guid.NewGuid()),
          MessageType = "Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests",
          Status = MessageProcessingStatus.None,
          Attempts = 0
        }],
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(throwOnSecondFlush);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, Guid.NewGuid());
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    // Act & Assert - the exception from the final flush is propagated
    await Assert.That(async () =>
      await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None)
    ).Throws<InvalidOperationException>();

    await worker.StopAsync(CancellationToken.None);
  }

  // ========================================
  // Lifecycle Tests (PreInbox/PostInbox skip when no invoker)
  // ========================================

  [Test]
  public async Task HandleMessage_PreInboxGate_RuntimeReceptorRegistered_ButCompileTimeEmpty_FiresAsync() {
    // Regression lock for the same class of bug fixed in InboxDispatchWorker: the PreInbox
    // gate in _invokePreInboxLifecycleAsync consults only the compile-time
    // IReceptorRegistryQuery. When a consuming assembly's source-generated contribution
    // emits empty arrays for PreInboxDetached / PreInboxInline (BFF-style services that
    // have only perspective consumers, no compile-time lifecycle receptors), any
    // runtime-registered receptor at those stages — including integration-test completion
    // waits and any production dynamic registration — silently fails to fire because the
    // gate short-circuits before reaching the receptor invoker.
    //
    // ServiceBusConsumerWorker is no longer on the production hot path (TransportConsumerWorker
    // + InboxDispatchWorker replaced it), but the class is still constructed by ~10 test
    // files exercising the legacy code path. Locking the invariant here keeps the gate
    // story symmetric across both worker types.
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var inboxWork = new InboxWork {
      MessageId = messageId.Value,
      Envelope = _createJsonEnvelope(messageId, streamId),
      MessageType = "Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests",
      Status = MessageProcessingStatus.None,
      Attempts = 0
    };

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch {
        InboxWork = [inboxWork],
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    var invokedStages = new System.Collections.Concurrent.ConcurrentBag<LifecycleStage>();
    var runtimeRegistry = new DeepCoverageReceptorRegistry();
    runtimeRegistry.AddReceptor(LifecycleStage.PreInboxDetached, typeof(DeepCoverageTestEvent), new ReceptorInfo(
      MessageType: typeof(DeepCoverageTestEvent),
      ReceptorId: "test-runtime-pre-detached",
      InvokeAsync: (_, _, _, _, _) => {
        invokedStages.Add(LifecycleStage.PreInboxDetached);
        return ValueTask.FromResult<object?>(null);
      }
    ));

    // Compile-time query reports NO receptors at any stage — mimics a BFF service whose
    // generated WhizbangReceptorRegistryQueryRegistration emits empty stageTypes arrays
    // for the PreInbox lifecycle stages.
    var compileTimeRegistry = new FakeReceptorRegistryQuery(hasReceptors: (_, _) => false);

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity(options => options.AllowAnonymous = true);
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddSingleton<IReceptorRegistry>(runtimeRegistry);
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(runtimeRegistry, sp));

    var deserializer = new DeepCoverageLifecycleMessageDeserializer();

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services,
      lifecycleMessageDeserializer: deserializer,
      receptorRegistry: compileTimeRegistry,
      runtimeReceptorRegistry: runtimeRegistry
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, streamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);
    await worker.DrainDetachedAsync();

    await Assert.That(invokedStages).Contains(LifecycleStage.PreInboxDetached)
      .Because("PreInbox gate must consult the runtime registry too — without this, every runtime-registered receptor (integration test waits, dynamic registrations) silently fails to fire when the consuming assembly has no compile-time PreInbox receptors for the type.");

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_WithReceptorInvokerAndDeserializer_InvokesPreAndPostInboxDetachedAsync() {
    // Arrange
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var inboxWork = new InboxWork {
      MessageId = messageId.Value,
      Envelope = _createJsonEnvelope(messageId, streamId),
      MessageType = "Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests",
      Status = MessageProcessingStatus.None,
      Attempts = 0
    };

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch {
        InboxWork = [inboxWork],
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    // Detached stages add via Task.Run while the inline path adds on the calling thread —
    // use ConcurrentBag so concurrent Add() is safe.
    var invokedStages = new System.Collections.Concurrent.ConcurrentBag<LifecycleStage>();
    var registry = new DeepCoverageReceptorRegistry();
    foreach (var stage in new[] {
      LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline,
      LifecycleStage.ImmediateDetached,
      LifecycleStage.PostLifecycleDetached, LifecycleStage.PostLifecycleInline
    }) {
      var capturedStage = stage;
      registry.AddReceptor(stage, typeof(DeepCoverageTestEvent), new ReceptorInfo(
        MessageType: typeof(DeepCoverageTestEvent),
        ReceptorId: $"deep_cov_receptor_{stage}",
        InvokeAsync: (_, _, _, _, _) => {
          invokedStages.Add(capturedStage);
          return ValueTask.FromResult<object?>(null);
        }
      ));
    }

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity(options => options.AllowAnonymous = true);
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddSingleton<IReceptorRegistry>(registry);
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));

    var deserializer = new DeepCoverageLifecycleMessageDeserializer();

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services,
      lifecycleMessageDeserializer: deserializer
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, streamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    // Act
    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);
    await worker.DrainDetachedAsync();

    // Assert - PreInbox and PostInbox stages invoked
    await Assert.That(invokedStages).Contains(LifecycleStage.PreInboxDetached);
    await Assert.That(invokedStages).Contains(LifecycleStage.PreInboxInline);
    await Assert.That(invokedStages).Contains(LifecycleStage.PostInboxDetached);
    await Assert.That(invokedStages).Contains(LifecycleStage.PostInboxInline);

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_EventWithoutPerspectives_InvokesPostLifecycleViaCoordinatorAsync() {
    // Arrange
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var inboxWork = new InboxWork {
      MessageId = messageId.Value,
      Envelope = _createJsonEnvelope(messageId, streamId),
      MessageType = "Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests",
      Status = MessageProcessingStatus.None,
      Attempts = 0
    };

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch {
        InboxWork = [inboxWork],
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    var invokedStages = new System.Collections.Concurrent.ConcurrentBag<LifecycleStage>();
    var registry = new DeepCoverageReceptorRegistry();
    foreach (var stage in new[] {
      LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline,
      LifecycleStage.ImmediateDetached,
      LifecycleStage.PostAllPerspectivesDetached, LifecycleStage.PostAllPerspectivesInline,
      LifecycleStage.PostLifecycleDetached, LifecycleStage.PostLifecycleInline
    }) {
      var capturedStage = stage;
      registry.AddReceptor(stage, typeof(DeepCoverageTestEvent), new ReceptorInfo(
        MessageType: typeof(DeepCoverageTestEvent),
        ReceptorId: $"postlc_receptor_{stage}",
        InvokeAsync: (_, _, _, _, _) => {
          invokedStages.Add(capturedStage);
          return ValueTask.FromResult<object?>(null);
        }
      ));
    }

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity(options => options.AllowAnonymous = true);
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddSingleton<IReceptorRegistry>(registry);
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));
    services.AddSingleton<ILifecycleCoordinator, LifecycleCoordinator>();
    // No IPerspectiveRunnerRegistry => _isEventWithoutPerspectives returns true

    var deserializer = new DeepCoverageLifecycleMessageDeserializer();

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services,
      lifecycleMessageDeserializer: deserializer
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, streamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    // Act
    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);
    await worker.DrainDetachedAsync();

    // Assert - PostLifecycle stages invoked via coordinator
    await Assert.That(invokedStages).Contains(LifecycleStage.PostLifecycleDetached);
    await Assert.That(invokedStages).Contains(LifecycleStage.PostLifecycleInline);

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_EventWithoutPerspectives_NoCoordinator_InvokesPostLifecycleViaFallbackAsync() {
    // Arrange - no ILifecycleCoordinator registered, fallback to direct invocation
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var inboxWork = new InboxWork {
      MessageId = messageId.Value,
      Envelope = _createJsonEnvelope(messageId, streamId),
      MessageType = "Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests",
      Status = MessageProcessingStatus.None,
      Attempts = 0
    };

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch {
        InboxWork = [inboxWork],
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    var invokedStages = new System.Collections.Concurrent.ConcurrentBag<LifecycleStage>();
    var registry = new DeepCoverageReceptorRegistry();
    foreach (var stage in new[] {
      LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline,
      LifecycleStage.ImmediateDetached,
      LifecycleStage.PostLifecycleDetached, LifecycleStage.PostLifecycleInline
    }) {
      var capturedStage = stage;
      registry.AddReceptor(stage, typeof(DeepCoverageTestEvent), new ReceptorInfo(
        MessageType: typeof(DeepCoverageTestEvent),
        ReceptorId: $"fallback_receptor_{stage}",
        InvokeAsync: (_, _, _, _, _) => {
          invokedStages.Add(capturedStage);
          return ValueTask.FromResult<object?>(null);
        }
      ));
    }

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity(options => options.AllowAnonymous = true);
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddSingleton<IReceptorRegistry>(registry);
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));
    // NOTE: NO ILifecycleCoordinator - fallback path
    // NOTE: NO IPerspectiveRunnerRegistry - _isEventWithoutPerspectives returns true

    var deserializer = new DeepCoverageLifecycleMessageDeserializer();

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services,
      lifecycleMessageDeserializer: deserializer
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, streamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    // Act
    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);
    await worker.DrainDetachedAsync();

    // Assert - PostLifecycle stages invoked via fallback (direct invoker)
    await Assert.That(invokedStages).Contains(LifecycleStage.PostLifecycleDetached);
    await Assert.That(invokedStages).Contains(LifecycleStage.PostLifecycleInline);

    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// Issue #1676: a collective event is applied by the collective sink, which fires PostAllPerspectives and
  /// PostLifecycle once its apply completes. In a service running that sink the receive path leaves those stages to
  /// it; firing PostLifecycle here as well ran every PostLifecycle hook on the event twice.
  /// </summary>
  [Test]
  public async Task HandleMessage_CollectiveEvent_WithACollectiveSink_LeavesPostLifecycleToTheSinkAsync() {
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var inboxWork = new InboxWork {
      MessageId = messageId.Value,
      Envelope = _createJsonEnvelope(messageId, streamId),
      MessageType = TypeNameFormatter.Format(typeof(DeepCoverageCollectiveEvent)),
      Status = MessageProcessingStatus.None,
      Attempts = 0
    };
    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch { InboxWork = [inboxWork], OutboxWork = [], PerspectiveWork = [] });

    var invokedStages = new System.Collections.Concurrent.ConcurrentBag<LifecycleStage>();
    var registry = new DeepCoverageReceptorRegistry();
    foreach (var stage in new[] {
      LifecycleStage.PostInboxInline,
      LifecycleStage.PostLifecycleDetached, LifecycleStage.PostLifecycleInline
    }) {
      var capturedStage = stage;
      registry.AddReceptor(stage, typeof(DeepCoverageCollectiveEvent), new ReceptorInfo(
        MessageType: typeof(DeepCoverageCollectiveEvent),
        ReceptorId: $"collective_receptor_{stage}",
        InvokeAsync: (_, _, _, _, _) => {
          invokedStages.Add(capturedStage);
          return ValueTask.FromResult<object?>(null);
        }
      ));
    }

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity(options => options.AllowAnonymous = true);
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddSingleton<IReceptorRegistry>(registry);
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));
    // The collective sink runs in this service. No ILifecycleCoordinator: the direct path, whose detached stage
    // DrainDetachedAsync awaits, so a stage that fired is counted before the assertions read.
    services.AddSingleton<ICollectiveDispatcher>(new DeepCoverageCollectiveDispatcher());

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions { Subscriptions = [new TopicSubscription("t", "s")] },
      services,
      lifecycleMessageDeserializer: new DeepCoverageCollectiveDeserializer());

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, streamId);
    var envelopeType = $"MessageEnvelope`1[[{TypeNameFormatter.Format(typeof(DeepCoverageCollectiveEvent))}]], Whizbang.Core";

    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);
    await worker.DrainDetachedAsync();

    await Assert.That(invokedStages).Contains(LifecycleStage.PostInboxInline)
      .Because("the message was received and handled; only the stages after the perspectives move to the sink");
    await Assert.That(invokedStages).DoesNotContain(LifecycleStage.PostLifecycleInline)
      .Because("the collective sink fires PostLifecycle once its apply completes; firing it on receipt too runs it twice");
    await Assert.That(invokedStages).DoesNotContain(LifecycleStage.PostLifecycleDetached);

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_EventWithPerspectives_SkipsPostLifecycleDetachedAsync() {
    // Arrange - perspective registry has a matching perspective
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var inboxWork = new InboxWork {
      MessageId = messageId.Value,
      Envelope = _createJsonEnvelope(messageId, streamId),
      MessageType = "Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests",
      Status = MessageProcessingStatus.None,
      Attempts = 0
    };

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch {
        InboxWork = [inboxWork],
        OutboxWork = [],
        PerspectiveWork = []
      }
    );

    var invokedStages = new List<LifecycleStage>();
    var receptorRegistry = new DeepCoverageReceptorRegistry();
    foreach (var stage in new[] {
      LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline,
      LifecycleStage.ImmediateDetached,
      LifecycleStage.PostLifecycleDetached, LifecycleStage.PostLifecycleInline
    }) {
      var capturedStage = stage;
      receptorRegistry.AddReceptor(stage, typeof(DeepCoverageTestEvent), new ReceptorInfo(
        MessageType: typeof(DeepCoverageTestEvent),
        ReceptorId: $"skip_postlc_{stage}",
        InvokeAsync: (_, _, _, _, _) => {
          invokedStages.Add(capturedStage);
          return ValueTask.FromResult<object?>(null);
        }
      ));
    }

    // Register perspective that handles this event type
    var perspectiveRegistry = new DeepCoveragePerspectiveRunnerRegistry([
      new PerspectiveRegistrationInfo(
        ClrTypeName: "TestPerspective",
        FullyQualifiedName: "Test.TestPerspective",
        ModelType: "TestModel",
        EventTypes: ["Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests"]
      )
    ]);

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity(options => options.AllowAnonymous = true);
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddSingleton<IReceptorRegistry>(receptorRegistry);
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(receptorRegistry, sp));
    services.AddSingleton<IPerspectiveRunnerRegistry>(perspectiveRegistry);

    var deserializer = new DeepCoverageLifecycleMessageDeserializer();

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services,
      lifecycleMessageDeserializer: deserializer
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, streamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    // Act
    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);

    // Assert - PostLifecycle stages NOT invoked (perspective handles it)
    await Assert.That(invokedStages).DoesNotContain(LifecycleStage.PostLifecycleDetached);
    await Assert.That(invokedStages).DoesNotContain(LifecycleStage.PostLifecycleInline);

    await worker.StopAsync(CancellationToken.None);
  }

  // ========================================
  // _serializeToNewInboxMessage Tests
  // ========================================

  [Test]
  public async Task HandleMessage_NullEnvelopeType_ThrowsInvalidOperationExceptionAsync() {
    // Arrange
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, Guid.NewGuid());

    // Act & Assert - null envelopeType should throw
    await Assert.That(async () =>
      await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, null)], CancellationToken.None)
    ).Throws<InvalidOperationException>();

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_EmptyEnvelopeType_ThrowsInvalidOperationExceptionAsync() {
    // Arrange
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, Guid.NewGuid());

    // Act & Assert - empty envelopeType should throw
    await Assert.That(async () =>
      await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, "  ")], CancellationToken.None)
    ).Throws<InvalidOperationException>();

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_InvalidEnvelopeTypeFormat_ThrowsInvalidOperationExceptionAsync() {
    // Arrange - envelopeType without [[ ]] brackets
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelope(messageId, Guid.NewGuid());

    // Act & Assert - invalid format should throw
    await Assert.That(async () =>
      await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, "InvalidEnvelopeType")], CancellationToken.None)
    ).Throws<InvalidOperationException>();

    await worker.StopAsync(CancellationToken.None);
  }

  // ========================================
  // _extractStreamId Tests (via HandleMessage)
  // ========================================

  [Test]
  public async Task HandleMessage_EnvelopeWithAggregateIdMetadata_UsesAggregateIdAsStreamIdAsync() {
    // Arrange
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var expectedStreamId = Guid.NewGuid();

    InboxMessage? capturedInboxMessage = null;
    var strategy = new CapturingWorkCoordinatorStrategy(
      msg => capturedInboxMessage = msg,
      new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Create envelope with AggregateId in hop metadata
    var envelope = _createJsonEnvelopeWithAggregateId(messageId, expectedStreamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);

    // Assert - StreamId should be the AggregateId from metadata
    await Assert.That(capturedInboxMessage).IsNotNull();
    await Assert.That(capturedInboxMessage!.StreamId).IsEqualTo(expectedStreamId);

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_EnvelopeWithoutAggregateIdMetadata_FallsBackToMessageIdAsync() {
    // Arrange
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();

    InboxMessage? capturedInboxMessage = null;
    var strategy = new CapturingWorkCoordinatorStrategy(
      msg => capturedInboxMessage = msg,
      new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Create envelope WITHOUT AggregateId metadata
    var envelope = _createJsonEnvelopeWithoutMetadata(messageId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestCommand, Whizbang.Core.Component.Tests]], Whizbang.Core";

    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);

    // Assert - StreamId should fall back to MessageId
    await Assert.That(capturedInboxMessage).IsNotNull();
    await Assert.That(capturedInboxMessage!.StreamId).IsEqualTo(messageId.Value);

    await worker.StopAsync(CancellationToken.None);
  }

  // ========================================
  // StopAsync Tests
  // ========================================

  [Test]
  public async Task StopAsync_DisposesAllSubscriptionsAsync() {
    // Arrange
    var transport = new DeepCoverageTransport();
    var options = new ServiceBusConsumerOptions {
      Subscriptions = [
        new TopicSubscription("topic-1", "sub-1"),
        new TopicSubscription("topic-2", "sub-2")
      ]
    };

    var worker = _createWorker(transport, options);
    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Act
    await worker.StopAsync(CancellationToken.None);

    // Assert - all subscriptions disposed
    foreach (var sub in transport.CreatedSubscriptions) {
      await Assert.That(sub.IsActive).IsFalse();
    }
  }

  // ========================================
  // TopicSubscription / ServiceBusConsumerOptions Tests
  // ========================================

  [Test]
  public async Task TopicSubscription_DestinationFilter_DefaultsToNullAsync() {
    var sub = new TopicSubscription("topic", "sub");
    await Assert.That(sub.DestinationFilter).IsNull();
  }

  [Test]
  public async Task TopicSubscription_WithDestinationFilter_StoresValueAsync() {
    var sub = new TopicSubscription("topic", "sub", "my-filter");
    await Assert.That(sub.DestinationFilter).IsEqualTo("my-filter");
  }

  [Test]
  public async Task ServiceBusConsumerOptions_DefaultSubscriptions_IsEmptyAsync() {
    var options = new ServiceBusConsumerOptions();
    await Assert.That(options.Subscriptions.Count).IsEqualTo(0);
  }

  // ========================================
  // _startInboxActivity Tests (via HandleMessage with trace context)
  // ========================================

  [Test]
  [NotInParallel("WhizbangActivityListener")]
  public async Task HandleMessage_WithValidTraceParent_CreatesActivityAsync() {
    // Arrange - envelope with a valid TraceParent in hop.
    // Without a registered listener StartActivity returns null and the whole path this test is
    // named for never runs, so the listener is part of the arrangement, not just the observation.
    var stopped = new List<Activity>();
    using var listener = new ActivityListener {
      ShouldListenTo = source => source.Name == "Whizbang.Transport",
      Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
      ActivityStopped = activity => {
        lock (stopped) {
          stopped.Add(activity);
        }
      }
    };
    ActivitySource.AddActivityListener(listener);

    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();
    var streamId = Guid.NewGuid();

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    // Create envelope with TraceParent
    var envelope = _createJsonEnvelopeWithTraceParent(messageId, streamId);
    var envelopeType = "MessageEnvelope`1[[Whizbang.Core.Tests.Workers.DeepCoverageTestEvent, Whizbang.Core.Component.Tests]], Whizbang.Core";

    // Act
    await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, envelopeType)], CancellationToken.None);

    // Assert - the inbox span continues the PRODUCER's trace rather than starting a fresh root.
    // Creating an activity is not the point; adopting the traceparent is. A span that roots itself
    // here severs the request from everything the consumer does with it, which is exactly the gap
    // an operator is looking at when a trace ends at the queue.
    List<Activity> inboxActivities;
    lock (stopped) {
      inboxActivities = [
        .. stopped.Where(a => (a.GetTagItem("messaging.message_id") as string) == messageId.ToString())
      ];
    }
    await Assert.That(inboxActivities.Count).IsEqualTo(1);
    var inboxActivity = inboxActivities[0];
    await Assert.That(inboxActivity.OperationName).StartsWith("Inbox ");
    await Assert.That(inboxActivity.Kind).IsEqualTo(ActivityKind.Consumer);
    await Assert.That(inboxActivity.TraceId.ToHexString()).IsEqualTo("0af7651916cd43dd8448eb211c80319c")
      .Because("the hop's traceparent carries the producer's trace id and the inbox span must join it");
    await Assert.That(inboxActivity.ParentSpanId.ToHexString()).IsEqualTo("b7ad6b7169203331")
      .Because("the producer's span is this span's parent — losing it orphans the consumer half of the trace");
    await Assert.That(inboxActivity.GetTagItem("messaging.operation")).IsEqualTo("receive");

    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task HandleMessage_WithNullEnvelopeType_InActivity_ShowsUnknownAsync() {
    // This test exercises the envelopeType null path in _startInboxActivity
    // but since envelopeType null also throws in _serializeToNewInboxMessage,
    // the activity creation happens first with "Unknown" before the exception.
    // We verify the exception is still thrown.
    var handlerCapturingTransport = new HandlerCapturingTransport();
    var messageId = MessageId.New();

    var strategy = new DeepCoverageWorkCoordinatorStrategy(
      () => new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] }
    );

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);

    var worker = _createWorker(
      handlerCapturingTransport,
      new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("t", "s")]
      },
      services
    );

    await worker.StartAsync(CancellationToken.None);
    await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

    var envelope = _createJsonEnvelopeWithTraceParent(messageId, Guid.NewGuid());

    // Act & Assert - null envelopeType still throws, but _startInboxActivity ran first
    await Assert.That(async () =>
      await handlerCapturingTransport.CapturedBatchHandler!([new TransportMessage(envelope, null)], CancellationToken.None)
    ).Throws<InvalidOperationException>();

    await worker.StopAsync(CancellationToken.None);
  }

  // ========================================
  // Helper Methods
  // ========================================

  private static IServiceScopeFactory _buildScopeFactory(ServiceCollection? services = null) {
    services ??= new ServiceCollection();
    return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
  }

  private static ServiceBusConsumerWorker _createWorker(
    ITransport transport,
    ServiceBusConsumerOptions options,
    ServiceCollection? services = null,
    ILifecycleMessageDeserializer? lifecycleMessageDeserializer = null,
    IEnvelopeSerializer? envelopeSerializer = null,
    IReceptorRegistryQuery? receptorRegistry = null,
    IReceptorRegistry? runtimeReceptorRegistry = null) {
    services ??= new ServiceCollection();
    var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

    return new ServiceBusConsumerWorker(
      transport: transport,
      scopeFactory: scopeFactory,
      logger: new TestLogger<ServiceBusConsumerWorker>(),
      orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
      lifecycleMessageDeserializer: lifecycleMessageDeserializer ?? new JsonLifecycleMessageDeserializer(),
      envelopeSerializer: envelopeSerializer ?? new EnvelopeSerializer(),
      receptorRegistry: receptorRegistry ?? new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: runtimeReceptorRegistry ?? NullReceptorRegistry.Instance,
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()),
      options: options);
  }

  private static MessageEnvelope<JsonElement> _createJsonEnvelope(MessageId messageId, Guid streamId) {
    var payload = JsonElement.Parse("{\"Data\":\"test-data\"}");
    return new MessageEnvelope<JsonElement> {
      MessageId = messageId,
      Payload = payload,
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          ServiceInstance = new ServiceInstanceInfo {
            InstanceId = Guid.NewGuid(),
            ServiceName = "TestService",
            HostName = "test-host",
            ProcessId = 1234
          },
          Metadata = new Dictionary<string, JsonElement> {
            ["AggregateId"] = JsonElement.Parse($"\"{streamId}\"")
          }
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
  }

  private static MessageEnvelope<JsonElement> _createJsonEnvelopeWithAggregateId(MessageId messageId, Guid aggregateId) {
    var payload = JsonElement.Parse("{\"Data\":\"test-data\"}");
    return new MessageEnvelope<JsonElement> {
      MessageId = messageId,
      Payload = payload,
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          ServiceInstance = new ServiceInstanceInfo {
            InstanceId = Guid.NewGuid(),
            ServiceName = "TestService",
            HostName = "test-host",
            ProcessId = 1234
          },
          Metadata = new Dictionary<string, JsonElement> {
            ["AggregateId"] = JsonElement.Parse($"\"{aggregateId}\"")
          }
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
  }

  private static MessageEnvelope<JsonElement> _createJsonEnvelopeWithoutMetadata(MessageId messageId) {
    var payload = JsonElement.Parse("{\"Data\":\"test-data\"}");
    return new MessageEnvelope<JsonElement> {
      MessageId = messageId,
      Payload = payload,
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          ServiceInstance = new ServiceInstanceInfo {
            InstanceId = Guid.NewGuid(),
            ServiceName = "TestService",
            HostName = "test-host",
            ProcessId = 1234
          },
          Metadata = null
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
  }

  private static MessageEnvelope<JsonElement> _createJsonEnvelopeWithTraceParent(MessageId messageId, Guid streamId) {
    var payload = JsonElement.Parse("{\"Data\":\"test-data\"}");
    return new MessageEnvelope<JsonElement> {
      MessageId = messageId,
      Payload = payload,
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
          ServiceInstance = new ServiceInstanceInfo {
            InstanceId = Guid.NewGuid(),
            ServiceName = "TestService",
            HostName = "test-host",
            ProcessId = 1234
          },
          Metadata = new Dictionary<string, JsonElement> {
            ["AggregateId"] = JsonElement.Parse($"\"{streamId}\"")
          }
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
  }

  // ========================================
  // Test Doubles
  // ========================================

  /// <summary>
  /// Transport that tracks subscriptions and destinations.
  /// </summary>
  private sealed class DeepCoverageTransport : ITransport {
    public int SubscribeCallCount { get; private set; }
    public TransportDestination? LastDestination { get; private set; }
    public List<DeepCoverageSubscription> CreatedSubscriptions { get; } = [];
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1172:Unused method parameters should be removed", Justification = "The signature is the contract the fake implements; the parameter belongs to the interface.")]
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination,
      string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination,
      TransportBatchOptions batchOptions,
      CancellationToken cancellationToken = default) {
      SubscribeCallCount++;
      LastDestination = destination;
      var sub = new DeepCoverageSubscription();
      CreatedSubscriptions.Add(sub);
      return Task.FromResult<ISubscription>(sub);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope,
      TransportDestination destination, CancellationToken cancellationToken = default)
      where TRequest : notnull where TResponse : notnull =>
      throw new NotImplementedException();
  }

  private sealed class DeepCoverageSubscription : ISubscription {
    public bool IsActive { get; private set; } = true;
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
    public Task PauseAsync() { IsActive = false; return Task.CompletedTask; }
    public Task ResumeAsync() { IsActive = true; return Task.CompletedTask; }
    public void Dispose() { IsActive = false; }
  }

  /// <summary>
  /// Transport that captures the handler callback so tests can invoke it directly.
  /// </summary>
  private sealed class HandlerCapturingTransport : ITransport {
    public Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? CapturedBatchHandler { get; private set; }
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1172:Unused method parameters should be removed", Justification = "The signature is the contract the fake implements; the parameter belongs to the interface.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1172:Unused method parameters should be removed", Justification = "The signature is the contract the fake implements; the parameter belongs to the interface.")]
    public Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination,
      TransportBatchOptions batchOptions,
      CancellationToken cancellationToken = default) {
      CapturedBatchHandler = batchHandler;
      return Task.FromResult<ISubscription>(new DeepCoverageSubscription());
    }

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination,
      string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope,
      TransportDestination destination, CancellationToken cancellationToken = default)
      where TRequest : notnull where TResponse : notnull =>
      throw new NotImplementedException();
  }

  /// <summary>
  /// Work coordinator strategy with configurable flush result.
  /// </summary>
  private sealed class DeepCoverageWorkCoordinatorStrategy(Func<WorkBatch> flushFunc) : IWorkCoordinatorStrategy {
    public int FlushCallCount { get; private set; }

    public void QueueOutboxMessage(OutboxMessage message) { }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }

    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      return FlushAndGetBatchAsync(flags, ct);
    }

    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      FlushCallCount++;
      return Task.FromResult(flushFunc());
    }
  }

  /// <summary>
  /// Work coordinator strategy that captures queued inbox messages.
  /// </summary>
  private sealed class CapturingWorkCoordinatorStrategy(
    Action<InboxMessage> onQueueInbox, WorkBatch flushResult) : IWorkCoordinatorStrategy {
    public void QueueOutboxMessage(OutboxMessage message) { }

    public void QueueInboxMessage(InboxMessage message) {
      onQueueInbox(message);
    }

    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }

    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      return FlushAndGetBatchAsync(flags, ct);
    }

    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      return Task.FromResult(flushResult);
    }
  }

  /// <summary>
  /// Work coordinator strategy that throws on the second FlushAsync call.
  /// </summary>
  private sealed class ThrowingWorkCoordinatorStrategy(WorkBatch firstFlush) : IWorkCoordinatorStrategy {
    private int _flushCount;

    public void QueueOutboxMessage(OutboxMessage message) { }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }

    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      return FlushAndGetBatchAsync(flags, ct);
    }

    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      _flushCount++;
      if (_flushCount > 1) {
        throw new InvalidOperationException("Simulated flush failure");
      }
      return Task.FromResult(firstFlush);
    }
  }

  /// <summary>
  /// Lifecycle message deserializer that returns a test event.
  /// </summary>
  private sealed class DeepCoverageLifecycleMessageDeserializer : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) {
      return new DeepCoverageTestEvent { Data = "deserialized" };
    }

    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) {
      return new DeepCoverageTestEvent { Data = "deserialized" };
    }

    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) {
      return new DeepCoverageTestEvent { Data = "deserialized" };
    }

    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) {
      return new DeepCoverageTestEvent { Data = "deserialized" };
    }
  }

  /// <summary>A collective event: applied by the collective sink, never by a per-stream perspective.</summary>
  private sealed record DeepCoverageCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
  }

  private sealed class DeepCoverageCollectiveDeserializer : ILifecycleMessageDeserializer {
    private static readonly DeepCoverageCollectiveEvent _event = new() { Scope = new TenantCollectiveScope("t-1") };
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => _event;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => _event;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => _event;
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => _event;
  }

  private sealed class DeepCoverageCollectiveDispatcher : ICollectiveDispatcher {
    public Task<CollectiveDispatchResult> DispatchAsync(ICollectiveEvent evt, Guid collectiveEventId, object dbContextOrSession,
        Func<CancellationToken, ValueTask>? onBatchApplied = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException("the receive path never applies a collective event; the sink does");
  }

  /// <summary>
  /// Receptor registry for lifecycle tests.
  /// </summary>
  private sealed class DeepCoverageReceptorRegistry : IReceptorRegistry {
    private readonly Dictionary<(Type, LifecycleStage), List<ReceptorInfo>> _receptors = [];

    public void AddReceptor(LifecycleStage stage, Type messageType, ReceptorInfo receptor) {
      var key = (messageType, stage);
      if (!_receptors.TryGetValue(key, out var list)) {
        list = [];
        _receptors[key] = list;
      }
      list.Add(receptor);
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) {
      var key = (messageType, stage);
      return _receptors.TryGetValue(key, out var list) ? list : Array.Empty<ReceptorInfo>();
    }

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>
  /// Compile-time registry double — test-controllable HasReceptors. Mirrors the FakeReceptorRegistry
  /// used in InboxDispatchWorkerLifecycleGatingTests so the runtime-vs-compile-time gating story
  /// stays symmetric across both worker types.
  /// </summary>
  /// <remarks>
  /// HasAnyConsumer defaults to <c>true</c> so the receive-boundary drop-gate at the top of
  /// <c>_handleMessageAsync</c> (which also consults this query) doesn't drop the message
  /// before it reaches the PreInbox lifecycle gate we're trying to exercise. Tests that want
  /// to assert receive-boundary behavior pass an explicit <c>hasAnyConsumer</c> delegate.
  /// </remarks>
  private sealed class FakeReceptorRegistryQuery(
      Func<LifecycleStage, string, bool>? hasReceptors = null,
      Func<string, bool>? hasAnyConsumer = null) : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType)
      => hasReceptors?.Invoke(stage, messageType) ?? false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType)
      => hasAnyConsumer?.Invoke(messageType) ?? true;
  }

  /// <summary>
  /// Perspective runner registry that reports registered perspectives.
  /// </summary>
  private sealed class DeepCoveragePerspectiveRunnerRegistry(
    IReadOnlyList<PerspectiveRegistrationInfo> perspectives) : IPerspectiveRunnerRegistry {

    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => perspectives;
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }
}

/// <summary>
/// Test event for deep coverage tests.
/// </summary>
public record DeepCoverageTestEvent : IEvent {
  [StreamId]
  public string Data { get; init; } = string.Empty;
}

/// <summary>
/// Test command (not an event) for deep coverage tests.
/// </summary>
public record DeepCoverageTestCommand : ICommand {
  public string Data { get; init; } = string.Empty;
}
