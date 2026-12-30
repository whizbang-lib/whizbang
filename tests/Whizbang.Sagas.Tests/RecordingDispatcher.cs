// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Hand-rolled IDispatcher fake. Only the two PublishAsync overloads + PublishOnceAsync are
/// real; every other dispatcher method throws NotSupportedException so any future regression
/// that accidentally routes through the wrong surface fails loudly. Records call counts and
/// captures the last DispatchOptions / claim key, and every claimed publish with the ambient
/// scope it was made in, for assertion.
/// </summary>
internal class RecordingDispatcher : IDispatcher {
  public int SimpleCallCount { get; private set; }
  public int OptionsCallCount { get; private set; }
  public int PublishOnceCallCount { get; private set; }
  public DispatchOptions? LastCapturedOptions { get; private set; }

  /// <summary>The ambient scope a publish with options was made in.</summary>
  public Whizbang.Core.Lenses.PerspectiveScope? LastOptionsScope { get; private set; }
  public string? LastPublishOnceClaimKey { get; private set; }
  public Whizbang.Core.Lenses.PerspectiveScope? LastPublishOnceScope { get; private set; }
  public List<(string ClaimKey, object? Event, Whizbang.Core.Lenses.PerspectiveScope? Scope)> PublishOnceCalls { get; } = [];

  /// <summary>The holder of each <c>PublishOnceAsync</c> that named one, by claim key.</summary>
  public Dictionary<string, Guid> PublishOnceHolders { get; } = new(StringComparer.Ordinal);

  /// <summary>When set, a publish with options fails with this exception.</summary>
  public Exception? FailOptionsPublish { get; set; }

  private static DeliveryReceipt _noopReceipt() =>
    DeliveryReceipt.Accepted(Whizbang.Core.ValueObjects.MessageId.New(), destination: "test");

  public Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData) {
    SimpleCallCount++;
    return Task.FromResult<IDeliveryReceipt>(_noopReceipt());
  }

  public Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData, DispatchOptions options) {
    OptionsCallCount++;
    LastCapturedOptions = options;
    LastOptionsScope = Whizbang.Core.Security.ScopeContextAccessor.CurrentContext?.Scope;
    if (FailOptionsPublish is { } failure) {
      return Task.FromException<IDeliveryReceipt>(failure);
    }
    return Task.FromResult<IDeliveryReceipt>(_noopReceipt());
  }

  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken = default) {
    PublishOnceCallCount++;
    LastPublishOnceClaimKey = claimKey;
    LastPublishOnceScope = Whizbang.Core.Security.ScopeContextAccessor.CurrentContext?.Scope;
    PublishOnceCalls.Add((claimKey, eventData, LastPublishOnceScope));
    return Task.FromResult(true);
  }

  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, Guid claimedById, CancellationToken cancellationToken = default) {
    PublishOnceHolders[claimKey] = claimedById;
    return PublishOnceAsync(claimKey, eventData, cancellationToken);
  }

  // Everything else — throws if exercised.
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

/// <summary>
/// A <see cref="RecordingDispatcher"/> that also answers how it addresses an event to its own service (#3412), as the
/// real dispatcher does; with no <see cref="Address"/> it is a service that cannot name itself.
/// </summary>
internal sealed class AddressingDispatcher : RecordingDispatcher, Whizbang.Core.Messaging.ISelfAddressResolver {
  public Whizbang.Core.Messaging.SelfAddress? Address { get; set; }

  public List<Type> Asked { get; } = [];

  public Whizbang.Core.Messaging.SelfAddress? ResolveSelfAddress(Type eventType) {
    Asked.Add(eventType);
    return Address;
  }
}
