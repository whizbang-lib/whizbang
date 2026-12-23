// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// An <see cref="IDispatcher"/> that records each event published without options, with the type it was published as;
/// every other method throws, so a publish through the wrong surface fails loudly.
/// </summary>
internal sealed class StorageEventRecordingDispatcher : IDispatcher {
  public List<(Type PublishedAs, object? Event)> Published { get; } = [];

  /// <summary>The caller each event was published as; null for none.</summary>
  public List<Security.IScopeContext?> Callers { get; } = [];

  public Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData) {
    Callers.Add(Security.ScopeContextAccessor.CurrentContext);
    Published.Add((typeof(TEvent), eventData));
    return Task.FromResult<IDeliveryReceipt>(DeliveryReceipt.Accepted(Whizbang.Core.ValueObjects.MessageId.New(), destination: "test"));
  }

  public Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData, DispatchOptions options) => _ns();
  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken = default) => _ns<bool>();
  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, Guid claimedById, CancellationToken cancellationToken = default) => _ns<bool>();

  // Everything else throws if exercised.
  public Task<IDeliveryReceipt> SendAsync<TMessage>(TMessage message) where TMessage : notnull => _ns();
  public Task<IDeliveryReceipt> SendAsync(object message) => _ns();
  public Task<IDeliveryReceipt> SendAsync(object message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) => _ns();
  public Task<IDeliveryReceipt> SendAsync<TMessage>(TMessage message, DispatchOptions options) where TMessage : notnull => _ns();
  public Task<IDeliveryReceipt> SendAsync(object message, DispatchOptions options) => _ns();
  public Task<IDeliveryReceipt> SendAsync(object message, IMessageContext context, DispatchOptions options, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) => _ns();
  public ValueTask<TResult> LocalInvokeAsync<TMessage, TResult>(TMessage message) where TMessage : notnull => _nsVt<TResult>();
  public ValueTask<TResult> LocalInvokeAsync<TResult>(object message) => _nsVt<TResult>();
  public ValueTask<TResult> LocalInvokeAsync<TMessage, TResult>(TMessage message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) where TMessage : notnull => _nsVt<TResult>();
  public ValueTask<TResult> LocalInvokeAsync<TResult>(object message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) => _nsVt<TResult>();
  public ValueTask LocalInvokeAsync<TMessage>(TMessage message) where TMessage : notnull => _nsVtVoid();
  public ValueTask LocalInvokeAsync(object message) => _nsVtVoid();
  public ValueTask LocalInvokeAsync<TMessage>(TMessage message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) where TMessage : notnull => _nsVtVoid();
  public ValueTask LocalInvokeAsync(object message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) => _nsVtVoid();
  public ValueTask<TResult> LocalInvokeAsync<TResult>(object message, DispatchOptions options) => _nsVt<TResult>();
  public ValueTask LocalInvokeAsync(object message, DispatchOptions options) => _nsVtVoid();
  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TMessage, TResult>(TMessage message) where TMessage : notnull => _nsVt<InvokeResult<TResult>>();
  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TResult>(object message) => _nsVt<InvokeResult<TResult>>();
  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TMessage, TResult>(TMessage message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) where TMessage : notnull => _nsVt<InvokeResult<TResult>>();
  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TResult>(object message, IMessageContext context, [CallerMemberName] string callerMemberName = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0) => _nsVt<InvokeResult<TResult>>();
  public ValueTask<InvokeResult<TResult>> LocalInvokeWithReceiptAsync<TResult>(object message, DispatchOptions options) => _nsVt<InvokeResult<TResult>>();
  public Task CascadeMessageAsync(IMessage message, IMessageEnvelope? sourceEnvelope, DispatchModes mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  public Task<IEnumerable<IDeliveryReceipt>> SendManyAsync<TMessage>(IEnumerable<TMessage> messages) where TMessage : notnull => _ns<IEnumerable<IDeliveryReceipt>>();
  public Task<IEnumerable<IDeliveryReceipt>> SendManyAsync(IEnumerable<object> messages) => _ns<IEnumerable<IDeliveryReceipt>>();
  public ValueTask<IEnumerable<IDeliveryReceipt>> LocalSendManyAsync<TMessage>(IEnumerable<TMessage> messages) where TMessage : notnull => _nsVt<IEnumerable<IDeliveryReceipt>>();
  public ValueTask<IEnumerable<IDeliveryReceipt>> LocalSendManyAsync(IEnumerable<object> messages) => _nsVt<IEnumerable<IDeliveryReceipt>>();
  public Task<IEnumerable<IDeliveryReceipt>> PublishManyAsync<TEvent>(IEnumerable<TEvent> events) where TEvent : notnull => _ns<IEnumerable<IDeliveryReceipt>>();
  public Task<IEnumerable<IDeliveryReceipt>> PublishManyAsync(IEnumerable<object> events) => _ns<IEnumerable<IDeliveryReceipt>>();
  public ValueTask<IEnumerable<TResult>> LocalInvokeManyAsync<TResult>(IEnumerable<object> messages) => _nsVt<IEnumerable<TResult>>();

  private static Task<IDeliveryReceipt> _ns() => throw new NotSupportedException("Method not exercised by these tests.");
  private static Task<T> _ns<T>() => throw new NotSupportedException("Method not exercised by these tests.");
  private static ValueTask<T> _nsVt<T>() => throw new NotSupportedException("Method not exercised by these tests.");
  private static ValueTask _nsVtVoid() => throw new NotSupportedException("Method not exercised by these tests.");
}
