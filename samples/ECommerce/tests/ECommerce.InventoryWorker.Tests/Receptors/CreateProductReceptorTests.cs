// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.InventoryWorker.Receptors;
using Microsoft.Extensions.Logging;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;

namespace ECommerce.InventoryWorker.Tests.Receptors;

/// <summary>
/// Tests for CreateProductReceptor
/// </summary>
public class CreateProductReceptorTests {
  [Test]
  public async Task HandleAsync_WithValidCommand_ReturnsProductCreatedEventAsync() {
    // Arrange
    var dispatcher = new TestDispatcher();
    var logger = new TestLogger<CreateProductReceptor>();
    var receptor = new CreateProductReceptor(dispatcher, logger);

    var productId = Guid.CreateVersion7();
    var command = new CreateProductCommand {

      ProductId = ProductId.From(productId),
      Name = "Test Widget",
      Description = "A test widget",
      Price = 29.99m,
      ImageUrl = "https://example.com/widget.jpg",
      InitialStock = 0
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result.ProductId).IsEqualTo(productId);
    await Assert.That(result.Name).IsEqualTo("Test Widget");
    await Assert.That(result.Description).IsEqualTo("A test widget");
    await Assert.That(result.Price).IsEqualTo(29.99m);
    await Assert.That(result.ImageUrl).IsEqualTo("https://example.com/widget.jpg");
  }

  [Test]
  public async Task HandleAsync_WithNullImageUrl_CreatesEventWithNullImageUrlAsync() {
    // Arrange
    var dispatcher = new TestDispatcher();
    var logger = new TestLogger<CreateProductReceptor>();
    var receptor = new CreateProductReceptor(dispatcher, logger);

    var productId = Guid.CreateVersion7();
    var command = new CreateProductCommand {

      ProductId = ProductId.From(productId),
      Name = "No Image Widget",
      Description = "Widget without image",
      Price = 14.99m,
      ImageUrl = null,
      InitialStock = 0
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result.ImageUrl).IsNull();
  }

  [Test]
  public async Task HandleAsync_SetsCreatedAtTimestampAsync() {
    // Arrange
    var dispatcher = new TestDispatcher();
    var logger = new TestLogger<CreateProductReceptor>();
    var receptor = new CreateProductReceptor(dispatcher, logger);

    var beforeCall = DateTime.UtcNow;

    var productId = Guid.CreateVersion7();
    var command = new CreateProductCommand {

      ProductId = ProductId.From(productId),
      Name = "Timestamp Widget",
      Description = "Test timestamp",
      Price = 99.99m,
      ImageUrl = null,
      InitialStock = 0
    };

    // Act
    var result = await receptor.HandleAsync(command);

    var afterCall = DateTime.UtcNow;

    // Assert - CreatedAt should be between before and after
    await Assert.That(result.CreatedAt).IsGreaterThanOrEqualTo(beforeCall);
    await Assert.That(result.CreatedAt).IsLessThanOrEqualTo(afterCall);
  }

  [Test]
  public async Task HandleAsync_WithCancellationToken_CompletesSuccessfullyAsync() {
    // Arrange
    var dispatcher = new TestDispatcher();
    var logger = new TestLogger<CreateProductReceptor>();
    var receptor = new CreateProductReceptor(dispatcher, logger);

    var productId = Guid.CreateVersion7();
    var command = new CreateProductCommand {

      ProductId = ProductId.From(productId),
      Name = "Cancel Widget",
      Description = "Test cancellation",
      Price = 1.99m,
      ImageUrl = null,
      InitialStock = 0
    };

    var cts = new CancellationTokenSource();

    // Act
    var result = await receptor.HandleAsync(command, cts.Token);

    // Assert
    await Assert.That(result).IsNotNull();
  }
}

/// <summary>
/// Test implementation of IDispatcher for testing
/// </summary>
internal class TestDispatcher : IDispatcher {
  public List<object> PublishedEvents { get; } = [];
  public List<object> SentMessages { get; } = [];

  public Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent @event) {
    PublishedEvents.Add(@event!);
    return Task.FromResult<IDeliveryReceipt>(DeliveryReceipt.Delivered(Whizbang.Core.ValueObjects.MessageId.New(), "test"));
  }

  // Minimal stub implementations for other IDispatcher methods
  public Task<IDeliveryReceipt> SendAsync<TMessage>(TMessage message) where TMessage : notnull {
    SentMessages.Add(message);
    return Task.FromResult<IDeliveryReceipt>(DeliveryReceipt.Accepted(Whizbang.Core.ValueObjects.MessageId.New(), "test"));
  }

  public Task<IDeliveryReceipt> SendAsync(object message) =>
    throw new NotImplementedException();

  public Task<IDeliveryReceipt> SendAsync(
    object message,
    IMessageContext context,
    string callerMemberName = "",
    string callerFilePath = "",
    int callerLineNumber = 0) =>
    throw new NotImplementedException();

  public ValueTask<TResult> LocalInvokeAsync<TMessage, TResult>(TMessage message) where TMessage : notnull =>
    throw new NotImplementedException();

  public ValueTask<TResult> LocalInvokeAsync<TResult>(object message) =>
    throw new NotImplementedException();

  public ValueTask<TResult> LocalInvokeAsync<TMessage, TResult>(
    TMessage message,
    IMessageContext context,
    string callerMemberName = "",
    string callerFilePath = "",
    int callerLineNumber = 0) where TMessage : notnull =>
    throw new NotImplementedException();

  public ValueTask<TResult> LocalInvokeAsync<TResult>(
    object message,
    IMessageContext context,
    string callerMemberName = "",
    string callerFilePath = "",
    int callerLineNumber = 0) =>
    throw new NotImplementedException();

  public ValueTask LocalInvokeAsync<TMessage>(TMessage message) where TMessage : notnull =>
    throw new NotImplementedException();

  public ValueTask LocalInvokeAsync(object message) =>
    throw new NotImplementedException();

  public ValueTask LocalInvokeAsync<TMessage>(
    TMessage message,
    IMessageContext context,
    string callerMemberName = "",
    string callerFilePath = "",
    int callerLineNumber = 0) where TMessage : notnull =>
    throw new NotImplementedException();

  public ValueTask LocalInvokeAsync(
    object message,
    IMessageContext context,
    string callerMemberName = "",
    string callerFilePath = "",
    int callerLineNumber = 0) =>
    throw new NotImplementedException();

  public Task<IEnumerable<IDeliveryReceipt>> SendManyAsync<TMessage>(IEnumerable<TMessage> messages) where TMessage : notnull =>
    throw new NotImplementedException();

  public Task<IEnumerable<IDeliveryReceipt>> SendManyAsync(IEnumerable<object> messages) =>
    throw new NotImplementedException();

  public ValueTask<IEnumerable<TResult>> LocalInvokeManyAsync<TResult>(IEnumerable<object> messages) =>
    throw new NotImplementedException();

  public ValueTask<IEnumerable<IDeliveryReceipt>> LocalSendManyAsync<TMessage>(IEnumerable<TMessage> messages) where TMessage : notnull => throw new NotImplementedException();
  public ValueTask<IEnumerable<IDeliveryReceipt>> LocalSendManyAsync(IEnumerable<object> messages) => throw new NotImplementedException();
  public Task<IEnumerable<IDeliveryReceipt>> PublishManyAsync<TEvent>(IEnumerable<TEvent> events) where TEvent : notnull => throw new NotImplementedException();
  public Task<IEnumerable<IDeliveryReceipt>> PublishManyAsync(IEnumerable<object> events) => throw new NotImplementedException();

  // DispatchOptions overloads
  public Task<IDeliveryReceipt> SendAsync<TMessage>(TMessage message, DispatchOptions options) where TMessage : notnull =>
    throw new NotImplementedException();
  public Task<IDeliveryReceipt> SendAsync(object message, DispatchOptions options) =>
    throw new NotImplementedException();
  public Task<IDeliveryReceipt> SendAsync(object message, IMessageContext context, DispatchOptions options, string callerMemberName = "", string callerFilePath = "", int callerLineNumber = 0) =>
    throw new NotImplementedException();
  public ValueTask<TResult> LocalInvokeAsync<TResult>(object message, DispatchOptions options) =>
    throw new NotImplementedException();
  public ValueTask LocalInvokeAsync(object message, DispatchOptions options) =>
    throw new NotImplementedException();
  public Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData, DispatchOptions options) =>
    throw new NotImplementedException();
  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();
  public Task CascadeMessageAsync(IMessage message, IMessageEnvelope? sourceEnvelope, DispatchModes mode, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TMessage, TResult>(TMessage message) where TMessage : notnull {
    throw new NotImplementedException();
  }

  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TResult>(object message) {
    throw new NotImplementedException();
  }

  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TMessage, TResult>(TMessage message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) where TMessage : notnull {
    throw new NotImplementedException();
  }

  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TResult>(object message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) {
    throw new NotImplementedException();
  }

  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TResult>(object message, DispatchOptions options) {
    throw new NotImplementedException();
  }
}

/// <summary>
/// Test implementation of ILogger for testing
/// </summary>
internal class TestLogger<T> : ILogger<T> {
  public List<string> LoggedMessages { get; } = [];

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
    var message = formatter(state, exception);
    LoggedMessages.Add(message);
  }
}
