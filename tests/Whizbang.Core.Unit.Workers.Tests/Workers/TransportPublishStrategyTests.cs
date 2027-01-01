// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

public class TransportPublishStrategyTests {
  // Simple test message type for envelope creation
  public record TestMessage([StreamId] string Id = "test-msg") : IEvent;

  // Helper to create a MessageEnvelope for testing
  private static MessageEnvelope<JsonElement> _createTestEnvelope(Guid messageId) {
    return new MessageEnvelope<JsonElement>(
      messageId: MessageId.From(messageId),
      payload: JsonElement.Parse("{}"),
      hops: []
    );
  }

  private sealed class TestTransport : ITransport {
    private bool _isInitialized;

    public bool IsInitialized => _isInitialized;
    public TransportCapabilities Capabilities => new();

    public Task InitializeAsync(CancellationToken cancellationToken = default) {
      _isInitialized = true;
      return Task.CompletedTask;
    }

    public Task<Exception?> PublishResult { get; set; } = Task.FromResult<Exception?>(null);

    public IMessageEnvelope? LastPublishedEnvelope { get; private set; }
    public TransportDestination? LastPublishedDestination { get; private set; }

    public async Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      LastPublishedEnvelope = envelope;
      LastPublishedDestination = destination;

      var exception = await PublishResult;
      if (exception != null) {
        throw exception;
      }
    }

    public Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination,
      TransportBatchOptions batchOptions,
      CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default)
      where TRequest : notnull
      where TResponse : notnull {
      throw new NotImplementedException();
    }
  }

  private sealed class BulkPublishCapableTestTransport : ITransport {
    private bool _isInitialized;

    public bool IsInitialized => _isInitialized;
    public TransportCapabilities Capabilities { get; init; } =
      TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable | TransportCapabilities.BulkPublish;

    public Task InitializeAsync(CancellationToken cancellationToken = default) {
      _isInitialized = true;
      return Task.CompletedTask;
    }

    public List<(IReadOnlyList<BulkPublishItem> Items, TransportDestination Destination)> PublishBatchCalls { get; } = [];
    public Func<IReadOnlyList<BulkPublishItem>, TransportDestination, Task<IReadOnlyList<BulkPublishItemResult>>>? PublishBatchHandler { get; set; }

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(IReadOnlyList<BulkPublishItem> items, TransportDestination destination, CancellationToken cancellationToken = default) {
      PublishBatchCalls.Add((items, destination));

      if (PublishBatchHandler is not null) {
        return await PublishBatchHandler(items, destination);
      }

      // Default: all succeed
      return [.. items.Select(i => new BulkPublishItemResult { MessageId = i.MessageId, Success = true })];
    }

    public Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination,
      TransportBatchOptions batchOptions,
      CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default)
      where TRequest : notnull
      where TResponse : notnull {
      throw new NotImplementedException();
    }
  }

  [Test]
  public async Task Constructor_NullTransport_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var readinessCheck = new DefaultTransportReadinessCheck();

    // Act & Assert
    await Assert.That(() => new TransportPublishStrategy(transport: null!, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance))
      .Throws<ArgumentNullException>()
      .Because("Transport cannot be null");
  }

  [Test]
  public async Task Constructor_NullReadinessCheck_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var transport = new TestTransport();
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

    // Act & Assert
    await Assert.That(() => new TransportPublishStrategy(transport: transport, readinessCheck: null!, loggerFactory: NullLoggerFactory.Instance))
      .Throws<ArgumentNullException>()
      .Because("ReadinessCheck cannot be null");
  }

  [Test]
  public async Task IsReadyAsync_DefaultReadinessCheck_ReturnsTrueAsync() {
    // Arrange
    var transport = new TestTransport();
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    // Act
    var result = await strategy.IsReadyAsync();

    // Assert
    await Assert.That(result).IsTrue()
      .Because("DefaultTransportReadinessCheck always returns true");
  }

  [Test]
  public async Task OutboxRelay_Held_LeavesRowsPending_AndReleasesThemOnceOnLooseningAsync() {
    // #2712: a held relay is "not ready", so the outbox keeps its rows pending, charges no attempt and sends nothing;
    // once the relay returns, the same strategy is ready again.
    var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager { ["Whizbang:OperatingMode"] = "ReadOnly" };
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(services, configuration);
    var inner = new TestTransport();
    Whizbang.Core.OperatingMode.TransportRegistration.AddWhizbangTransport(services, _ => inner);
    await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
    var transport = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ITransport>(provider);
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: new DefaultTransportReadinessCheck(), loggerFactory: NullLoggerFactory.Instance);
    var state = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Whizbang.Core.OperatingMode.IOperatingState>(provider);

    await Assert.That(await strategy.IsReadyAsync()).IsFalse();
    await Assert.That(inner.LastPublishedEnvelope).IsNull();

    var released = false;
    state.Changed += _ => released = true;
    configuration["Whizbang:OperatingMode"] = "Normal";
    ((Microsoft.Extensions.Configuration.IConfigurationRoot)configuration).Reload();
    // The reload is applied in the reload's own flow: nothing in it waits on I/O.
    await Assert.That(released).IsTrue();

    await Assert.That(await strategy.IsReadyAsync()).IsTrue();
  }

  [Test]
  public async Task PublishAsync_SuccessfulPublish_ShouldReturnSuccessResultAsync() {
    // Arrange
    var transport = new TestTransport();
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "test-topic",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
      MessageType = "System.Text.Json.JsonElement, System.Text.Json",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.MessageId).IsEqualTo(messageId);
    await Assert.That(result.CompletedStatus).IsEqualTo(MessageProcessingStatus.Published);
    await Assert.That(result.Error).IsNull();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("test-topic");
  }

  [Test]
  public async Task PublishAsync_TransportFailure_ShouldReturnFailureResultAsync() {
    // Arrange
    var transport = new TestTransport {
      PublishResult = Task.FromResult<Exception?>(new InvalidOperationException("Transport unavailable"))
    };
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "test-topic",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
      MessageType = "System.Text.Json.JsonElement, System.Text.Json",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.MessageId).IsEqualTo(messageId);
    await Assert.That(result.CompletedStatus).IsEqualTo(MessageProcessingStatus.Stored);
    await Assert.That(result.Error).IsNotNull();
    await Assert.That(result.Error).Contains("Transport unavailable");
  }

  [Test]
  public async Task PublishAsync_WithNullScope_ShouldPublishSuccessfullyAsync() {
    // Arrange
    var transport = new TestTransport();
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "test-topic",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
      MessageType = "System.Text.Json.JsonElement, System.Text.Json",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedEnvelope).IsNotNull();
  }

  [Test]
  public async Task PublishAsync_WithStreamId_ShouldIncludeInEnvelopeAsync() {
    // Arrange
    var transport = new TestTransport();
    _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var streamId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "test-topic",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
      MessageType = "System.Text.Json.JsonElement, System.Text.Json",
      StreamId = streamId,
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedEnvelope).IsNotNull();
    // StreamId should be used for message ordering/routing in envelope
  }

  [Test]
  public async Task PublishAsync_WithRoutingStrategy_CommandRoutedToInboxAsync() {
    // Arrange - This test verifies the CRITICAL routing behavior:
    // Commands (like CreateTenantCommand) must be routed to the shared inbox topic,
    // NOT to a topic named after the command type
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();

    // Routing is now AUTOMATIC - no explicit routing strategy needed
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    // Simulate a command being published - destination is the command type name,
    // but it should be routed to "inbox" instead
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "createtenantcommand", // This is WRONG - will be transformed
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Commands.CreateTenantCommand, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Commands.CreateTenantCommand, MyApp", // Namespace contains "Commands"
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    // CRITICAL: Commands MUST be routed to "inbox" (shared inbox), NOT "createtenantcommand"
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("inbox")
      .Because("Commands must be routed to the shared inbox topic, not individual command topics");
  }

  [Test]
  public async Task PublishAsync_WithRoutingStrategy_EventUsesDestinationDirectlyAsync() {
    // Arrange - Events should use the destination directly (already namespace topic)
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();

    // Routing is now AUTOMATIC - events detected and use destination directly
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    // Events have namespace ending in "Events"
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events", // Event namespace topic
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp", // Namespace contains "Events"
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    // Events use destination directly (already the namespace topic)
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("myapp.orders.events")
      .Because("Events should be published to their namespace topic");
  }

  [Test]
  public async Task PublishAsync_WithoutRoutingStrategy_CommandStillRoutedToInboxAsync() {
    // Arrange - Even without explicit routing, commands MUST go to inbox
    // This is critical for message delivery - commands to non-existent topics are lost!
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();

    // No routing strategy - using simple constructor
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "createtenantcommand", // This is WRONG - will be transformed to inbox
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Commands.CreateTenantCommand, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Commands.CreateTenantCommand, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    // CRITICAL: Commands MUST be routed to inbox even without explicit routing config
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("inbox")
      .Because("Commands must ALWAYS be routed to shared inbox to ensure delivery");
  }

  [Test]
  public async Task PublishAsync_WithCustomInboxTopic_CommandRoutedToCustomTopicAsync() {
    // Arrange - This test verifies that a custom inbox topic can be configured
    // For example, a consumer uses "whizbang" as their inbox exchange
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();

    // Use custom inbox topic "whizbang" instead of default "inbox"
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, inboxTopic: "whizbang", loggerFactory: NullLoggerFactory.Instance, namespaceRouting: NullCommandInboxAddressResolver.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "createtenantcommand",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Commands.CreateTenantCommand, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Commands.CreateTenantCommand, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    // Commands should be routed to the custom "whizbang" topic
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("whizbang")
      .Because("Commands should be routed to the configured custom inbox topic");
  }

  [Test]
  public async Task PublishAsync_NestedClassCommand_RoutedToInboxAsync() {
    // Arrange - This test verifies nested class types work correctly
    // A consumer uses nested types like AuthContracts+CreateTenantCommand
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "createtenant",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[App.Contracts.Auth.AuthContracts+CreateTenantCommand, App.Contracts]], Whizbang.Core",
      // Nested class uses '+' notation: Namespace.OuterClass+NestedClass
      MessageType = "App.Contracts.Auth.AuthContracts+CreateTenantCommand, App.Contracts",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    // Even though namespace doesn't contain "Commands", the type name ends with "Command"
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("inbox")
      .Because("Nested class commands ending with 'Command' must be routed to inbox");
  }

  // ========================================
  // EVENT-STORE-ONLY BYPASS TESTS
  // ========================================
  // These tests verify that messages with null/empty destination
  // (event-store-only mode) skip transport but return success.

  [Test]
  public async Task PublishAsync_WithNullDestination_SkipsTransportAndReturnsSuccessAsync() {
    // Arrange - Null destination indicates event-store-only mode
    // Event is stored in wh_event_store but should not be transported
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = null, // Event-store-only mode
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Events.OrderCreatedEvent, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue()
      .Because("Event-store-only messages should return success");
    await Assert.That(result.MessageId).IsEqualTo(messageId);
    await Assert.That(result.CompletedStatus).IsEqualTo(MessageProcessingStatus.Published)
      .Because("Message should be marked as published even though transport was skipped");
    await Assert.That(result.Error).IsNull();
  }

  [Test]
  public async Task PublishAsync_WithEmptyDestination_SkipsTransportAndReturnsSuccessAsync() {
    // Arrange - Empty string destination also indicates event-store-only mode
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "", // Empty destination = event-store-only mode
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Events.OrderUpdatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Events.OrderUpdatedEvent, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue()
      .Because("Event-store-only messages with empty destination should return success");
    await Assert.That(result.CompletedStatus).IsEqualTo(MessageProcessingStatus.Published);
  }

  [Test]
  public async Task PublishAsync_WithNullDestination_TransportNotCalledAsync() {
    // Arrange - Verify transport is never invoked for event-store-only messages
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = null, // Event-store-only mode
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Events.OrderDeletedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Events.OrderDeletedEvent, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    await strategy.PublishAsync(work, CancellationToken.None);

    // Assert - Transport should NOT have been called
    await Assert.That(transport.LastPublishedEnvelope).IsNull()
      .Because("Transport should not be called for event-store-only messages");
    await Assert.That(transport.LastPublishedDestination).IsNull()
      .Because("No destination should be set when transport is skipped");
  }

  [Test]
  public async Task PublishAsync_WithNullDestination_DoesNotThrowEvenIfTransportWouldFailAsync() {
    // Arrange - Even if transport would throw, event-store-only should succeed
    var transport = new TestTransport {
      PublishResult = Task.FromResult<Exception?>(new InvalidOperationException("Transport should not be called"))
    };
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = null, // Event-store-only mode
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Events.TestEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Events.TestEvent, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert - Should succeed without calling transport
    await Assert.That(result.Success).IsTrue()
      .Because("Event-store-only should bypass transport entirely");
    await Assert.That(transport.LastPublishedEnvelope).IsNull()
      .Because("Transport should not be called");
  }

  [Test]
  public async Task PublishAsync_WithValidDestination_StillCallsTransportAsync() {
    // Arrange - Messages with valid destination should still use transport
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events", // Valid destination = use transport
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderShippedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderShippedEvent, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert - Transport should be called for valid destinations
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedEnvelope).IsNotNull()
      .Because("Transport should be called for messages with valid destination");
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("myapp.orders.events");
  }

  // ========================================
  // ROUTING KEY TESTS (Subject for ASB)
  // ========================================
  // These tests verify that RoutingKey is correctly set for Azure Service Bus
  // The RoutingKey becomes the Subject property, used for SqlFilter matching

  [Test]
  public async Task PublishAsync_Command_RoutingKeySetToNamespaceAndTypeNameAsync() {
    // Arrange - Commands must have RoutingKey set for SqlFilter matching
    // RoutingKey format: namespace.typename (lowercase)
    // This becomes the Subject property in Azure Service Bus
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "createusercommand",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Commands.CreateUserCommand, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Commands.CreateUserCommand, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("inbox");
    // RoutingKey should be namespace.typename (lowercase) for SqlFilter matching
    // SqlFilter pattern: [Subject] LIKE 'myapp.commands.%' should match this
    await Assert.That(transport.LastPublishedDestination.RoutingKey)
      .IsEqualTo("myapp.commands.createusercommand")
      .Because("RoutingKey must be namespace.typename for SqlFilter matching");
  }

  [Test]
  public async Task PublishAsync_Event_RoutingKeySetToNamespaceAndTypeNameAsync() {
    // Arrange - Events must have RoutingKey set for SqlFilter matching
    // This is CRITICAL: Without RoutingKey, Subject defaults to "message"
    // and SqlFilter patterns like '[Subject] LIKE 'myapp.orders.%' won't match
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events", // Event namespace topic
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("myapp.orders.events");
    // RoutingKey must be set for events - this was the bug!
    // Without RoutingKey, Azure Service Bus sets Subject = "message"
    // and SqlFilter '[Subject] LIKE 'myapp.orders.%' won't match
    await Assert.That(transport.LastPublishedDestination.RoutingKey)
      .IsEqualTo("myapp.orders.events.ordercreatedevent")
      .Because("Events must have RoutingKey set for SqlFilter matching - Subject defaults to 'message' otherwise");
  }

  [Test]
  public async Task PublishAsync_NestedClassEvent_RoutingKeySetCorrectlyAsync() {
    // Arrange - Nested class types (OuterClass+InnerType) should work correctly
    // A consumer uses patterns like App.Contracts.Chat.ChatConversationsContracts+CreateCommand
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "app.contracts.chat.events", // Event namespace topic
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[App.Contracts.Chat.ChatEvents+ConversationCreatedEvent, App.Contracts]], Whizbang.Core",
      MessageType = "App.Contracts.Chat.ChatEvents+ConversationCreatedEvent, App.Contracts",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("app.contracts.chat.events");
    // RoutingKey should include the full nested type name (with +)
    await Assert.That(transport.LastPublishedDestination.RoutingKey)
      .IsEqualTo("app.contracts.chat.chatevents+conversationcreatedevent")
      .Because("Nested class event types should have RoutingKey with full type name including +");
  }

  [Test]
  public async Task PublishAsync_NestedClassCommand_RoutingKeySetCorrectlyAsync() {
    // Arrange - Nested class commands (like ChatConversationsContracts+CreateCommand)
    // should have RoutingKey set correctly for SqlFilter matching
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "createconversation",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[App.Contracts.Chat.ChatConversationsContracts+CreateCommand, App.Contracts]], Whizbang.Core",
      MessageType = "App.Contracts.Chat.ChatConversationsContracts+CreateCommand, App.Contracts",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("inbox");
    // RoutingKey for nested class should include the + character
    // SqlFilter pattern '[Subject] LIKE 'app.contracts.chat.%' should match this
    await Assert.That(transport.LastPublishedDestination.RoutingKey)
      .IsEqualTo("app.contracts.chat.chatconversationscontracts+createcommand")
      .Because("Nested command types should have RoutingKey matching SqlFilter pattern");
  }

  [Test]
  public async Task PublishAsync_Command_RoutingKeyMatchesSqlFilterPatternAsync() {
    // Arrange - This test verifies the RoutingKey will match SqlFilter patterns
    // SqlFilter: [Subject] LIKE 'app.contracts.chat.%'
    // RoutingKey: app.contracts.chat.activitytrackedcommand
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "activitytracked",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[App.Contracts.Chat.ActivityTrackedCommand, App.Contracts]], Whizbang.Core",
      MessageType = "App.Contracts.Chat.ActivityTrackedCommand, App.Contracts",
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    var routingKey = transport.LastPublishedDestination!.RoutingKey;

    // The RoutingKey MUST start with the pattern that SqlFilter expects
    // SqlFilter: [Subject] LIKE 'app.contracts.chat.%'
    await Assert.That(routingKey)
      .StartsWith("app.contracts.chat.")
      .Because("RoutingKey must match SqlFilter pattern '[Subject] LIKE 'app.contracts.chat.%'");
    await Assert.That(routingKey)
      .IsEqualTo("app.contracts.chat.activitytrackedcommand");
  }

  // ========================================
  // BULK PUBLISH TESTS
  // ========================================

  [Test]
  public async Task SupportsBulkPublish_WithBulkCapableTransport_ReturnsTrueAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    // Act & Assert
    await Assert.That(strategy.SupportsBulkPublish).IsTrue();
  }

  [Test]
  public async Task SupportsBulkPublish_WithoutBulkCapableTransport_ReturnsFalseAsync() {
    // Arrange
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    // Act & Assert
    await Assert.That(strategy.SupportsBulkPublish).IsFalse();
  }

  [Test]
  public async Task PublishBatchAsync_SingleDestination_CallsTransportOnceAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    // Same StreamId → same batch group (stream-aware grouping)
    var sharedStreamId = Guid.CreateVersion7();
    var work1 = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderCreatedEvent, MyApp", sharedStreamId);
    var work2 = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderUpdatedEvent, MyApp", sharedStreamId);

    // Act
    var results = await strategy.PublishBatchAsync([work1, work2], CancellationToken.None);

    // Assert
    await Assert.That(results.Count).IsEqualTo(2);
    await Assert.That(results[0].Success).IsTrue();
    await Assert.That(results[1].Success).IsTrue();
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(1);
    await Assert.That(transport.PublishBatchCalls[0].Destination.Address).IsEqualTo("myapp.orders.events");
  }

  [Test]
  public async Task PublishBatchAsync_MultipleDestinations_GroupsByAddressAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var eventWork1 = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderCreatedEvent, MyApp");
    var eventWork2 = _createEventOutboxWork("myapp.users.events", "MyApp.Users.Events.UserCreatedEvent, MyApp");
    var commandWork = _createCommandOutboxWork("MyApp.Commands.CreateTenantCommand, MyApp");

    // Act
    var results = await strategy.PublishBatchAsync([eventWork1, eventWork2, commandWork], CancellationToken.None);

    // Assert — 3 groups: myapp.orders.events, myapp.users.events, inbox
    await Assert.That(results.Count).IsEqualTo(3);
    await Assert.That(results.All(r => r.Success)).IsTrue();
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(3);

    var addresses = transport.PublishBatchCalls.Select(c => c.Destination.Address).Order().ToList();
    await Assert.That(addresses).Contains("inbox");
    await Assert.That(addresses).Contains("myapp.orders.events");
    await Assert.That(addresses).Contains("myapp.users.events");
  }

  [Test]
  public async Task PublishBatchAsync_EventStoreOnlyItems_ReturnSuccessWithoutCallingTransportAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var eventStoreOnly = _createEventOutboxWork(null, "MyApp.Events.LocalEvent, MyApp");
    var normalEvent = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderCreatedEvent, MyApp");

    // Act
    var results = await strategy.PublishBatchAsync([eventStoreOnly, normalEvent], CancellationToken.None);

    // Assert — event-store-only skipped, normal event published
    await Assert.That(results.Count).IsEqualTo(2);
    await Assert.That(results.All(r => r.Success)).IsTrue();
    // Only 1 transport call (for the normal event)
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(1);
  }

  [Test]
  public async Task PublishBatchAsync_TransportThrowsForGroup_FailsOnlyThatGroupAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    // Make transport throw for the orders topic
    transport.PublishBatchHandler = (items, destination) => {
      if (destination.Address == "myapp.orders.events") {
        throw new InvalidOperationException("Transport unavailable for orders");
      }
      return Task.FromResult<IReadOnlyList<BulkPublishItemResult>>(
        [.. items.Select(i => new BulkPublishItemResult { MessageId = i.MessageId, Success = true })]);
    };

    var ordersEvent = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderCreatedEvent, MyApp");
    var usersEvent = _createEventOutboxWork("myapp.users.events", "MyApp.Users.Events.UserCreatedEvent, MyApp");

    // Act
    var results = await strategy.PublishBatchAsync([ordersEvent, usersEvent], CancellationToken.None);

    // Assert — orders event fails, users event succeeds
    await Assert.That(results.Count).IsEqualTo(2);
    var ordersResult = results.First(r => r.MessageId == ordersEvent.MessageId);
    var usersResult = results.First(r => r.MessageId == usersEvent.MessageId);
    await Assert.That(ordersResult.Success).IsFalse();
    await Assert.That(ordersResult.Error).Contains("Transport unavailable");
    await Assert.That(usersResult.Success).IsTrue();
  }

  [Test]
  public async Task PublishBatchAsync_PerItemRoutingKeys_SetCorrectlyAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var sharedStreamId = Guid.CreateVersion7();
    var work1 = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderCreatedEvent, MyApp", sharedStreamId);
    var work2 = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderUpdatedEvent, MyApp", sharedStreamId);

    // Act
    await strategy.PublishBatchAsync([work1, work2], CancellationToken.None);

    // Assert — each item should have its own routing key
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(1);
    var items = transport.PublishBatchCalls[0].Items;
    await Assert.That(items).Count().IsEqualTo(2);
    await Assert.That(items[0].RoutingKey).IsEqualTo("myapp.orders.events.ordercreatedevent");
    await Assert.That(items[1].RoutingKey).IsEqualTo("myapp.orders.events.orderupdatedevent");
  }

  [Test]
  public async Task PublishBatchAsync_EmptyList_ReturnsEmptyResultsAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    // Act
    var results = await strategy.PublishBatchAsync([], CancellationToken.None);

    // Assert
    await Assert.That(results.Count).IsEqualTo(0);
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(0);
  }

  [Test]
  public async Task PublishBatchAsync_PartialItemResults_MapsCorrectlyAsync() {
    // Arrange — transport returns mixed per-item results
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var sharedStreamId = Guid.CreateVersion7();
    var work1 = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderCreatedEvent, MyApp", sharedStreamId);
    var work2 = _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderUpdatedEvent, MyApp", sharedStreamId);

    transport.PublishBatchHandler = (items, _) => {
      var results = new List<BulkPublishItemResult> {
        new() { MessageId = items[0].MessageId, Success = true },
        new() { MessageId = items[1].MessageId, Success = false, Error = "Message too large" }
      };
      return Task.FromResult<IReadOnlyList<BulkPublishItemResult>>(results);
    };

    // Act
    var results = await strategy.PublishBatchAsync([work1, work2], CancellationToken.None);

    // Assert
    await Assert.That(results.Count).IsEqualTo(2);
    var result1 = results.First(r => r.MessageId == work1.MessageId);
    var result2 = results.First(r => r.MessageId == work2.MessageId);
    await Assert.That(result1.Success).IsTrue();
    await Assert.That(result2.Success).IsFalse();
    await Assert.That(result2.Error).Contains("Message too large");
  }

  [Test]
  public async Task PublishBatchAsync_AllEventStoreOnly_NoTransportCallsAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var work1 = _createEventOutboxWork(null, "MyApp.Events.Event1, MyApp");
    var work2 = _createEventOutboxWork("", "MyApp.Events.Event2, MyApp");

    // Act
    var results = await strategy.PublishBatchAsync([work1, work2], CancellationToken.None);

    // Assert
    await Assert.That(results.Count).IsEqualTo(2);
    await Assert.That(results.All(r => r.Success)).IsTrue();
    await Assert.That(results.All(r => r.CompletedStatus == MessageProcessingStatus.Published)).IsTrue();
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(0);
  }

  // Helper to create event OutboxWork
  private static OutboxWork _createEventOutboxWork(string? destination, string messageType, Guid? streamId = null) {
    var messageId = Guid.CreateVersion7();
    return new OutboxWork {
      MessageId = messageId,
      Destination = destination,
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = $"Whizbang.Core.Observability.MessageEnvelope`1[[{messageType}]], Whizbang.Core",
      MessageType = messageType,
      StreamId = streamId ?? Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };
  }

  // ========================================
  // STREAMID FLOW TESTS (FIFO Ordering)
  // ========================================

  [Test]
  public async Task PublishAsync_WithStreamId_AddsStreamIdToDestinationMetadataAsync() {
    // Arrange
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var streamId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
      StreamId = streamId,
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    await Assert.That(transport.LastPublishedDestination!.Metadata).IsNotNull();
    await Assert.That(transport.LastPublishedDestination.Metadata!.ContainsKey("StreamId")).IsTrue()
      .Because("StreamId must be carried in destination metadata for transports to use for ordering");
    await Assert.That(transport.LastPublishedDestination.Metadata["StreamId"].GetString())
      .IsEqualTo(streamId.ToString());
  }

  [Test]
  public async Task PublishAsync_WithNullStreamId_DoesNotAddStreamIdToMetadataAsync() {
    // Arrange
    var transport = new TestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
      StreamId = null,
      PartitionNumber = null,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination).IsNotNull();
    // Metadata should either be null or not contain StreamId
    var hasStreamId = transport.LastPublishedDestination!.Metadata?.ContainsKey("StreamId") ?? false;
    await Assert.That(hasStreamId).IsFalse()
      .Because("Null StreamId should not add StreamId to metadata — no ordering requirement");
  }

  [Test]
  public async Task PublishBatchAsync_WithStreamId_PopulatesStreamIdOnBulkPublishItemAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var streamId = Guid.CreateVersion7();
    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
      StreamId = streamId,
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    await strategy.PublishBatchAsync([work], CancellationToken.None);

    // Assert
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(1);
    var bulkItem = transport.PublishBatchCalls[0].Items[0];
    await Assert.That(bulkItem.StreamId).IsEqualTo(streamId)
      .Because("StreamId must flow from OutboxWork to BulkPublishItem for transport-level FIFO");
  }

  [Test]
  public async Task PublishBatchAsync_WithNullStreamId_LeavesStreamIdNullAsync() {
    // Arrange
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
      StreamId = null,
      PartitionNumber = null,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    // Act
    await strategy.PublishBatchAsync([work], CancellationToken.None);

    // Assert
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(1);
    var bulkItem = transport.PublishBatchCalls[0].Items[0];
    await Assert.That(bulkItem.StreamId).IsNull()
      .Because("Null StreamId should remain null — no ordering requirement");
  }

  // ========================================
  // STREAM-AWARE BATCH GROUPING TESTS
  // ========================================

  [Test]
  public async Task PublishBatchAsync_SameAddressDifferentStreams_GroupsByStreamIdAsync() {
    // Arrange — 2 messages same address, different streams → 2 separate batch calls
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var streamA = Guid.CreateVersion7();
    var streamB = Guid.CreateVersion7();
    var msg1 = Guid.CreateVersion7();
    var msg2 = Guid.CreateVersion7();

    var workItems = new List<OutboxWork> {
      new() {
        MessageId = msg1, Destination = "myapp.orders.events",
        Envelope = _createTestEnvelope(msg1),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
        MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
        StreamId = streamA, PartitionNumber = 1, Attempts = 0,
        Status = MessageProcessingStatus.Stored, Flags = WorkBatchOptions.None
      },
      new() {
        MessageId = msg2, Destination = "myapp.orders.events",
        Envelope = _createTestEnvelope(msg2),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderUpdatedEvent, MyApp]], Whizbang.Core",
        MessageType = "MyApp.Orders.Events.OrderUpdatedEvent, MyApp",
        StreamId = streamB, PartitionNumber = 2, Attempts = 0,
        Status = MessageProcessingStatus.Stored, Flags = WorkBatchOptions.None
      }
    };

    // Act
    await strategy.PublishBatchAsync(workItems, CancellationToken.None);

    // Assert — 2 batch calls (one per stream)
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(2)
      .Because("Messages with different StreamIds should be in separate batch calls for FIFO correctness");
  }

  /// <summary>
  /// #3369: a RabbitMQ publish ends with the broker's confirm, so one call per stream made the outbox wait for a round trip
  /// per stream. A transport that keeps the given order takes every stream of an address in one call; another address is
  /// still a call of its own.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_TransportTakesSeveralStreams_SendsThemInOneBatchInOrderAsync() {
    var transport = new BulkPublishCapableTestTransport {
      Capabilities = TransportCapabilities.BulkPublish | TransportCapabilities.MultiStreamBatch,
    };
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: new DefaultTransportReadinessCheck(), loggerFactory: NullLoggerFactory.Instance);
    const string TYPE = "MyApp.Orders.Events.OrderCreatedEvent, MyApp";
    var streamA = Guid.CreateVersion7();
    var streamB = Guid.CreateVersion7();
    OutboxWork[] works = [
      _createEventOutboxWork("myapp.orders.events", TYPE, streamA),
      _createEventOutboxWork("myapp.orders.events", TYPE, streamB),
      _createEventOutboxWork("myapp.billing.events", TYPE, streamA),
      _createEventOutboxWork("myapp.orders.events", TYPE, streamA),
    ];

    var results = await strategy.PublishBatchAsync(works, CancellationToken.None);

    await Assert.That(transport.PublishBatchCalls.Select(call => call.Destination.Address).SequenceEqual(["myapp.orders.events", "myapp.billing.events"])).IsTrue();
    await Assert.That(transport.PublishBatchCalls[0].Items.Select(item => item.MessageId)
      .SequenceEqual([works[0].MessageId, works[1].MessageId, works[3].MessageId])).IsTrue();
    await Assert.That(transport.PublishBatchCalls[0].Items[1].StreamId).IsEqualTo(streamB);
    await Assert.That(results.Count(r => r.Success)).IsEqualTo(4);
  }

  /// <summary>One group now holds several streams, so each item must get its own outcome, not its group's (#3369).</summary>
  [Test]
  public async Task PublishBatchAsync_SeveralStreamsInOneBatch_EachItemGetsItsOwnOutcomeAsync() {
    var refused = Guid.Empty;
    var transport = new BulkPublishCapableTestTransport {
      Capabilities = TransportCapabilities.BulkPublish | TransportCapabilities.MultiStreamBatch,
      PublishBatchHandler = (items, _) => Task.FromResult<IReadOnlyList<BulkPublishItemResult>>([.. items.Reverse().Select(i =>
        new BulkPublishItemResult {
          MessageId = i.MessageId,
          Success = i.MessageId != refused,
          Error = i.MessageId != refused ? null : "refused",
          Reason = i.MessageId != refused ? null : MessageFailureReason.TransportException,
        })]),
    };
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: new DefaultTransportReadinessCheck(), loggerFactory: NullLoggerFactory.Instance);
    OutboxWork[] works = [.. Enumerable.Range(0, 4).Select(_ => _createEventOutboxWork("myapp.orders.events", "MyApp.Orders.Events.OrderCreatedEvent, MyApp"))];
    refused = works[1].MessageId;

    var results = (await strategy.PublishBatchAsync(works, CancellationToken.None)).ToDictionary(r => r.MessageId);

    await Assert.That(results).Count().IsEqualTo(4);
    await Assert.That(results.Values.Count(r => r.Success && r.CompletedStatus == MessageProcessingStatus.Published)).IsEqualTo(3);
    await Assert.That(results[refused].Success).IsFalse();
    await Assert.That(results[refused].CompletedStatus).IsEqualTo(works[1].Status);
    await Assert.That(results[refused].Reason).IsEqualTo(MessageFailureReason.TransportException);
  }

  [Test]
  public async Task PublishBatchAsync_SameAddressSameStream_KeepsInSingleBatchAsync() {
    // Arrange — 2 messages same address, same stream → 1 batch call
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var streamId = Guid.CreateVersion7();
    var msg1 = Guid.CreateVersion7();
    var msg2 = Guid.CreateVersion7();

    var workItems = new List<OutboxWork> {
      new() {
        MessageId = msg1, Destination = "myapp.orders.events",
        Envelope = _createTestEnvelope(msg1),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
        MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
        StreamId = streamId, PartitionNumber = 1, Attempts = 0,
        Status = MessageProcessingStatus.Stored, Flags = WorkBatchOptions.None
      },
      new() {
        MessageId = msg2, Destination = "myapp.orders.events",
        Envelope = _createTestEnvelope(msg2),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderUpdatedEvent, MyApp]], Whizbang.Core",
        MessageType = "MyApp.Orders.Events.OrderUpdatedEvent, MyApp",
        StreamId = streamId, PartitionNumber = 1, Attempts = 0,
        Status = MessageProcessingStatus.Stored, Flags = WorkBatchOptions.None
      }
    };

    // Act
    await strategy.PublishBatchAsync(workItems, CancellationToken.None);

    // Assert — 1 batch call (same stream)
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(1)
      .Because("Messages with the same StreamId should stay in the same batch call");
    await Assert.That(transport.PublishBatchCalls[0].Items).Count().IsEqualTo(2);
  }

  [Test]
  public async Task PublishBatchAsync_MixedNullAndNonNullStreamIds_GroupsCorrectlyAsync() {
    // Arrange — 3 messages: 1 with streamA, 1 with streamB, 1 with null → 3 groups
    var transport = new BulkPublishCapableTestTransport();
    var readinessCheck = new DefaultTransportReadinessCheck();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: readinessCheck, loggerFactory: NullLoggerFactory.Instance);

    var streamA = Guid.CreateVersion7();
    var streamB = Guid.CreateVersion7();
    var msg1 = Guid.CreateVersion7();
    var msg2 = Guid.CreateVersion7();
    var msg3 = Guid.CreateVersion7();

    var workItems = new List<OutboxWork> {
      new() {
        MessageId = msg1, Destination = "myapp.orders.events",
        Envelope = _createTestEnvelope(msg1),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
        MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
        StreamId = streamA, PartitionNumber = 1, Attempts = 0,
        Status = MessageProcessingStatus.Stored, Flags = WorkBatchOptions.None
      },
      new() {
        MessageId = msg2, Destination = "myapp.orders.events",
        Envelope = _createTestEnvelope(msg2),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderUpdatedEvent, MyApp]], Whizbang.Core",
        MessageType = "MyApp.Orders.Events.OrderUpdatedEvent, MyApp",
        StreamId = streamB, PartitionNumber = 2, Attempts = 0,
        Status = MessageProcessingStatus.Stored, Flags = WorkBatchOptions.None
      },
      new() {
        MessageId = msg3, Destination = "myapp.orders.events",
        Envelope = _createTestEnvelope(msg3),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderDeletedEvent, MyApp]], Whizbang.Core",
        MessageType = "MyApp.Orders.Events.OrderDeletedEvent, MyApp",
        StreamId = null, PartitionNumber = null, Attempts = 0,
        Status = MessageProcessingStatus.Stored, Flags = WorkBatchOptions.None
      }
    };

    // Act
    await strategy.PublishBatchAsync(workItems, CancellationToken.None);

    // Assert — 3 batch calls (streamA, streamB, null)
    await Assert.That(transport.PublishBatchCalls).Count().IsEqualTo(3)
      .Because("Each unique StreamId (including null) should result in a separate batch call");
  }

  // Helper to create command OutboxWork
  private static OutboxWork _createCommandOutboxWork(string messageType) {
    var messageId = Guid.CreateVersion7();
    return new OutboxWork {
      MessageId = messageId,
      Destination = "createtenantcommand", // Will be re-routed to inbox
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = $"Whizbang.Core.Observability.MessageEnvelope`1[[{messageType}]], Whizbang.Core",
      MessageType = messageType,
      StreamId = Guid.CreateVersion7(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };
  }

  #region Publisher flip seam (topology arc phase 6)

  // The publish-time authority for command destinations is THIS strategy, not the outbox
  // row (the Dispatcher stamps .Address, but _resolveDestination re-resolves). The flip
  // therefore rides an optional NamespaceOutboxStrategy seam: flipped namespaces route to
  // their per-namespace inbox entity at publish time; everything else keeps today's wire
  // shape byte-identical.

  private static NamespaceOutboxStrategy _namespaceRouting(params string[] flippedNamespaces) {
    var options = new Whizbang.Core.Routing.RoutingOptions();
    foreach (var ns in flippedNamespaces) {
      options.RouteCommandNamespaceToInbox(ns);
    }
    return new NamespaceOutboxStrategy(options);
  }

  [Test]
  public async Task PublishAsync_FlippedNamespace_CommandRoutedToPerNamespaceInboxAsync() {
    var transport = new TestTransport();
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new DefaultTransportReadinessCheck(),
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: _namespaceRouting("MyApp.Orders.Commands"));

    var work = _createCommandOutboxWork("MyApp.Orders.Commands.PlaceOrderCommand, MyApp");
    var result = await strategy.PublishAsync(work, CancellationToken.None);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(transport.LastPublishedDestination!.Address)
      .IsEqualTo("inbox.myapp.orders.commands");
    await Assert.That(transport.LastPublishedDestination!.RoutingKey)
      .IsEqualTo("myapp.orders.commands.placeordercommand")
      .Because("the routing key keeps the shared-inbox '{namespace}.{typename}' shape");
  }

  [Test]
  public async Task PublishAsync_FlippedNamespace_DestinationMarkedRequireProvisionedEntityAsync() {
    var transport = new TestTransport();
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new DefaultTransportReadinessCheck(),
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: _namespaceRouting("MyApp.Orders.Commands"));

    var work = _createCommandOutboxWork("MyApp.Orders.Commands.PlaceOrderCommand, MyApp");
    await strategy.PublishAsync(work, CancellationToken.None);

    await Assert.That(
      Whizbang.Core.Routing.CommandInboxNaming.RequiresProvisionedEntity(transport.LastPublishedDestination))
      .IsTrue()
      .Because("the transport must fail LOUDLY when no subscriber provisioned the entity — never silently drop");
  }

  [Test]
  public async Task PublishAsync_FlippedNamespaceWithStreamId_MarkerSurvivesStreamIdMetadataMergeAsync() {
    var transport = new TestTransport();
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new DefaultTransportReadinessCheck(),
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: _namespaceRouting("MyApp.Orders.Commands"));

    var work = _createCommandOutboxWork("MyApp.Orders.Commands.PlaceOrderCommand, MyApp");
    // _createCommandOutboxWork sets a StreamId, so _addStreamIdToMetadata runs.
    await strategy.PublishAsync(work, CancellationToken.None);

    var destination = transport.LastPublishedDestination!;
    await Assert.That(destination.Metadata!.ContainsKey("StreamId")).IsTrue();
    await Assert.That(
      Whizbang.Core.Routing.CommandInboxNaming.RequiresProvisionedEntity(destination)).IsTrue();
  }

  [Test]
  public async Task PublishAsync_UnflippedNamespace_KeepsTodaysWireShapeByteIdenticalAsync() {
    // Namespace routing is wired, but THIS namespace is not flipped — the wire shape must
    // be byte-identical to today's: shared inbox address, same routing key, NO metadata
    // beyond the StreamId the strategy always adds.
    var flipAware = new TestTransport();
    var legacy = new TestTransport();
    var readiness = new DefaultTransportReadinessCheck();
    var flipAwareStrategy = new TransportPublishStrategy(
      transport: flipAware,
      readinessCheck: readiness,
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: _namespaceRouting("MyApp.Billing.Commands"));
    var legacyStrategy = new TransportPublishStrategy(transport: legacy, readinessCheck: readiness, inboxTopic: "inbox", loggerFactory: NullLoggerFactory.Instance, namespaceRouting: NullCommandInboxAddressResolver.Instance);

    var messageType = "MyApp.Orders.Commands.PlaceOrderCommand, MyApp";
    var flipAwareWork = _createCommandOutboxWork(messageType);
    var legacyWork = _createCommandOutboxWork(messageType);
    await flipAwareStrategy.PublishAsync(flipAwareWork, CancellationToken.None);
    await legacyStrategy.PublishAsync(legacyWork, CancellationToken.None);

    var actual = flipAware.LastPublishedDestination!;
    var expected = legacy.LastPublishedDestination!;
    await Assert.That(actual.Address).IsEqualTo(expected.Address);
    await Assert.That(actual.RoutingKey).IsEqualTo(expected.RoutingKey);
    await Assert.That(actual.Metadata!.Count).IsEqualTo(expected.Metadata!.Count)
      .Because("unflipped commands must not grow new wire metadata — rollback means bit-for-bit today");
  }

  [Test]
  public async Task PublishAsync_SharedTopicStrategyOnTheResolverSeam_ByteIdenticalToNoSeamAsync() {
    // Phase 7 seam unification: the DI factories hand ANY ICommandInboxAddressResolver
    // through — including SharedTopicOutboxStrategy, whose resolver never flips. The wire
    // shape must be byte-identical to passing no seam at all.
    var viaSeam = new TestTransport();
    var noSeam = new TestTransport();
    var readiness = new DefaultTransportReadinessCheck();
    var viaSeamStrategy = new TransportPublishStrategy(
      transport: viaSeam,
      readinessCheck: readiness,
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: new Whizbang.Core.Routing.SharedTopicOutboxStrategy("inbox"));
    var noSeamStrategy = new TransportPublishStrategy(transport: noSeam, readinessCheck: readiness, inboxTopic: "inbox", loggerFactory: NullLoggerFactory.Instance, namespaceRouting: NullCommandInboxAddressResolver.Instance);

    var messageType = "MyApp.Orders.Commands.PlaceOrderCommand, MyApp";
    await viaSeamStrategy.PublishAsync(_createCommandOutboxWork(messageType), CancellationToken.None);
    await noSeamStrategy.PublishAsync(_createCommandOutboxWork(messageType), CancellationToken.None);

    var actual = viaSeam.LastPublishedDestination!;
    var expected = noSeam.LastPublishedDestination!;
    await Assert.That(actual.Address).IsEqualTo(expected.Address);
    await Assert.That(actual.RoutingKey).IsEqualTo(expected.RoutingKey);
    await Assert.That(actual.Metadata!.Count).IsEqualTo(expected.Metadata!.Count)
      .Because("the shared-topic strategy on the seam must not grow wire metadata — byte-identical wiring");
  }

  [Test]
  public async Task PublishAsync_WithoutNamespaceRouting_FlipNeverEngagesAsync() {
    // DEFAULT LOCK: no seam, no flip — commands to the shared inbox exactly as today.
    var transport = new TestTransport();
    var strategy = new TransportPublishStrategy(transport: transport, readinessCheck: new DefaultTransportReadinessCheck(), inboxTopic: "inbox", loggerFactory: NullLoggerFactory.Instance, namespaceRouting: NullCommandInboxAddressResolver.Instance);

    var work = _createCommandOutboxWork("MyApp.Orders.Commands.PlaceOrderCommand, MyApp");
    await strategy.PublishAsync(work, CancellationToken.None);

    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("inbox");
  }

  [Test]
  public async Task PublishAsync_FrameworkReservedCommand_FullFlip_RoutesToBroadcastInboxAsync() {
    var options = new Whizbang.Core.Routing.RoutingOptions().RouteAllCommandNamespacesToInbox();
    var transport = new TestTransport();
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new DefaultTransportReadinessCheck(),
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: new NamespaceOutboxStrategy(options));

    // Framework system commands ride the Command kind at every production call site,
    // the strategy-internal classification must send them to the broadcast inbox — a
    // per-namespace inbox for whizbang.core.* would have no subscriber, ever.
    var work = _createCommandOutboxWork(
      "Whizbang.Core.Commands.System.RebuildPerspectiveCommand, Whizbang.Core");
    await strategy.PublishAsync(work, CancellationToken.None);

    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("inbox.whizbang");
  }

  [Test]
  public async Task PublishAsync_EventWithNamespaceRouting_DestinationUnchangedAsync() {
    var transport = new TestTransport();
    var options = new Whizbang.Core.Routing.RoutingOptions().RouteAllCommandNamespacesToInbox();
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new DefaultTransportReadinessCheck(),
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: new NamespaceOutboxStrategy(options));

    var messageId = Guid.CreateVersion7();
    var work = new OutboxWork {
      MessageId = messageId,
      Destination = "myapp.orders.events",
      Envelope = _createTestEnvelope(messageId),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Orders.Events.OrderCreatedEvent, MyApp]], Whizbang.Core",
      MessageType = "MyApp.Orders.Events.OrderCreatedEvent, MyApp",
      StreamId = null,
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };
    await strategy.PublishAsync(work, CancellationToken.None);

    await Assert.That(transport.LastPublishedDestination!.Address).IsEqualTo("myapp.orders.events")
      .Because("the flip is command-only; events keep their stamped domain-topic destination");
  }

  [Test]
  public async Task PublishBatchAsync_MixedFlipStates_GroupsByResolvedAddressAsync() {
    // A batch containing a flipped-namespace command and an unflipped one must split into
    // two transport groups — one per resolved address.
    var transport = new BulkPublishCapableTestTransport();
    var strategy = new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new DefaultTransportReadinessCheck(),
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: _namespaceRouting("MyApp.Orders.Commands"));

    var streamId = Guid.CreateVersion7();
    var flippedWork = _createCommandOutboxWork("MyApp.Orders.Commands.PlaceOrderCommand, MyApp") with { StreamId = streamId };
    var legacyWork = _createCommandOutboxWork("MyApp.Billing.Commands.ChargeCardCommand, MyApp") with { StreamId = streamId };

    await strategy.PublishBatchAsync([flippedWork, legacyWork], CancellationToken.None);

    var addresses = transport.PublishBatchCalls.ConvertAll(c => c.Destination.Address);
    await Assert.That(addresses).Contains("inbox.myapp.orders.commands");
    await Assert.That(addresses).Contains("inbox");
  }

  #endregion
}
