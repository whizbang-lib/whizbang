// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

#pragma warning disable CS0067 // Event is never used (test doubles)
#pragma warning disable CA1822 // Member does not access instance data (test doubles)
#pragma warning disable CA1852 // Type can be sealed (test doubles)

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// Test doubles for RabbitMQ interfaces.
/// Simple manual mocks since Rocks isn't working yet.
/// Only implements members actually used by RabbitMQChannelPool tests.
/// </summary>
internal sealed class FakeConnection(Func<Task<IChannel>> channelFactory, bool isOpen = true) : IConnection {
  private readonly Func<Task<IChannel>> _channelFactory = channelFactory;

  /// <summary>The options each channel was opened with, in order; null where the caller gave none.</summary>
  public List<CreateChannelOptions?> ChannelOptions { get; } = [];

  public Task<IChannel> CreateChannelAsync(CreateChannelOptions? options = null, CancellationToken cancellationToken = default) {
    lock (ChannelOptions) {
      ChannelOptions.Add(options);
    }
    return _channelFactory();
  }

  // Required interface members (not used in tests) - minimal implementation
  public ushort ChannelMax => 0;
  public IDictionary<string, object?> ClientProperties => new Dictionary<string, object?>();
  public ShutdownEventArgs? CloseReason => null;
  public AmqpTcpEndpoint Endpoint => throw new NotImplementedException();
  public uint FrameMax => 0;
  public TimeSpan Heartbeat => TimeSpan.Zero;

  // Settable (not just constructor-fixed) so a test can simulate a connection transitioning
  // from closed to open (or back) between two readiness checks — RabbitMQReadinessCheck's
  // recovery-logging branch only fires on that transition.
  public bool IsOpen { get; set; } = isOpen;
  public static AmqpTcpEndpoint[] KnownHosts => [];
  public IProtocol Protocol => throw new NotImplementedException();
  public IDictionary<string, object?>? ServerProperties => null;
  public IEnumerable<ShutdownReportEntry> ShutdownReport => [];
  public string? ClientProvidedName => null;
  public int LocalPort => 0;
  public int RemotePort => 0;

  public event AsyncEventHandler<CallbackExceptionEventArgs>? CallbackExceptionAsync;
  public event AsyncEventHandler<ConnectionBlockedEventArgs>? ConnectionBlockedAsync;
  public event AsyncEventHandler<ShutdownEventArgs>? ConnectionShutdownAsync;
  public event AsyncEventHandler<AsyncEventArgs>? ConnectionUnblockedAsync;
  public event AsyncEventHandler<ConsumerTagChangedAfterRecoveryEventArgs>? ConsumerTagChangeAfterRecoveryAsync;
  public event AsyncEventHandler<QueueNameChangedAfterRecoveryEventArgs>? QueueNameChangedAfterRecoveryAsync;
  private AsyncEventHandler<AsyncEventArgs>? _recoverySucceededAsync;
  public event AsyncEventHandler<AsyncEventArgs>? RecoverySucceededAsync {
    add => _recoverySucceededAsync += value;
    remove => _recoverySucceededAsync -= value;
  }

  /// <summary>
  /// Simulates connection recovery for testing.
  /// </summary>
  public async Task SimulateRecoverySucceededAsync() {
    if (_recoverySucceededAsync != null) {
      await _recoverySucceededAsync.Invoke(this, new AsyncEventArgs());
    }
  }
  public event AsyncEventHandler<ConnectionRecoveryErrorEventArgs>? ConnectionRecoveryErrorAsync;
  public event AsyncEventHandler<RecoveringConsumerEventArgs>? RecoveringConsumerAsync;

  public Task CloseAsync(ushort reasonCode, string reasonText, TimeSpan timeout, bool abort, CancellationToken cancellationToken = default) => Task.CompletedTask;
  public static Task CloseAsync(ShutdownEventArgs reason, bool abort, CancellationToken cancellationToken = default) => Task.CompletedTask;
  public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  public void Dispose() { }
  public Task UpdateSecretAsync(string newSecret, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal class FakeChannel : IChannel {
  public bool IsDisposed { get; private set; }

  // Track method calls for PublishAsync tests
  public bool ExchangeDeclareAsyncCalled { get; private set; }
  public bool BasicPublishAsyncCalled { get; private set; }

  // Track exchange declarations with parameters for provisioning tests
  public List<(string Exchange, string Type, bool Durable, bool AutoDelete)> DeclaredExchanges { get; } = [];

  // Declare-counters (phase 5): boot management-op budget assertions for the manifest
  // provisioning path — every declare/bind/passive-probe increments its counter.
  public int ExchangeDeclareCount { get; private set; }
  public int QueueDeclareCount { get; private set; }
  public int QueueBindCount { get; private set; }
  public int PassiveExchangeDeclareCount { get; private set; }
  public int PassiveQueueDeclareCount { get; private set; }
  public int TotalDeclareOpCount =>
    ExchangeDeclareCount + QueueDeclareCount + QueueBindCount
    + PassiveExchangeDeclareCount + PassiveQueueDeclareCount;

  // Broker-state simulation for passive declares (phase-5 ownership drift probe): passive
  // declares succeed only for entities in these sets; a missing entity throws
  // OperationInterruptedException, exactly like a real broker (which also closes the channel).
  public HashSet<string> ExistingExchanges { get; init; } = [];
  public HashSet<string> ExistingQueues { get; init; } = [];

  // Track method calls for SubscribeAsync tests
  public bool QueueDeclareAsyncCalled { get; private set; }
  public bool QueueBindAsyncCalled { get; private set; }
  public bool BasicConsumeAsyncCalled { get; private set; }
  public bool BasicCancelAsyncCalled { get; private set; }
  public string? LastConsumerTag { get; private set; }
  public string? LastDeclaredQueueName { get; private set; }

  // Members actually used by RabbitMQChannelPool
  public bool IsOpen => !IsDisposed;

  /// <summary>Optional: makes <see cref="Dispose"/> throw instead of completing normally.</summary>
  public Exception? ExceptionToThrowOnDispose { get; set; }

  public void Dispose() {
    Dispose(true);
    GC.SuppressFinalize(this);
  }

  protected virtual void Dispose(bool disposing) {
    if (ExceptionToThrowOnDispose != null) {
      throw ExceptionToThrowOnDispose;
    }
    IsDisposed = true;
  }

  public ValueTask DisposeAsync() {
    IsDisposed = true;
    return ValueTask.CompletedTask;
  }

  // Required interface members (not used in pooling tests) - minimal implementation
  public int ChannelNumber => 1;
  public ShutdownEventArgs? CloseReason => null;
  public IAsyncBasicConsumer? DefaultConsumer { get; set; }
  public bool IsClosed => IsDisposed;
  public static ulong NextPublishSeqNo => 0;
  public string? CurrentQueue => null;
  public TimeSpan ContinuationTimeout { get; set; } = TimeSpan.FromSeconds(10);

  // Events - use Async suffix for RabbitMQ 7.0
  public event AsyncEventHandler<BasicAckEventArgs>? BasicAcksAsync;
  public event AsyncEventHandler<BasicNackEventArgs>? BasicNacksAsync;
  public event AsyncEventHandler<BasicReturnEventArgs>? BasicReturnAsync;
  public event AsyncEventHandler<CallbackExceptionEventArgs>? CallbackExceptionAsync;
  public event AsyncEventHandler<FlowControlEventArgs>? FlowControlAsync;

  /// <summary>
  /// When true, the <c>remove</c> accessor below silently ignores unsubscription. Lets a test
  /// reproduce the narrow production race where a shutdown event is already in flight when
  /// <c>Dispose()</c> unsubscribes — the handler must still see it fire and honor its own
  /// disposed-guard, rather than the fake's real unsubscription masking that guard entirely.
  /// </summary>
  public bool SuppressChannelShutdownUnsubscribe { get; set; }

  private AsyncEventHandler<ShutdownEventArgs>? _channelShutdownAsync;
  public event AsyncEventHandler<ShutdownEventArgs>? ChannelShutdownAsync {
    add => _channelShutdownAsync += value;
    remove {
      if (!SuppressChannelShutdownUnsubscribe) {
        _channelShutdownAsync -= value;
      }
    }
  }

  /// <summary>
  /// Simulates channel shutdown for testing.
  /// </summary>
  public async Task SimulateShutdownAsync(ShutdownInitiator initiator, string reason, Exception? exception = null) {
    ShutdownEventArgs args;
    if (exception != null) {
      args = new ShutdownEventArgs(initiator, 320, reason, exception: exception);
    } else {
      args = new ShutdownEventArgs(initiator, 320, reason);
    }
    if (_channelShutdownAsync != null) {
      await _channelShutdownAsync.Invoke(this, args);
    }
  }

  // Implement methods used by PublishAsync
  public Task ExchangeDeclareAsync(string exchange, string type, bool durable, bool autoDelete, IDictionary<string, object?>? arguments = null, bool passive = false, bool noWait = false, CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();
    ExchangeDeclareAsyncCalled = true;
    ExchangeDeclareCount++;
    DeclaredExchanges.Add((exchange, type, durable, autoDelete));
    ExistingExchanges.Add(exchange);
    return Task.CompletedTask;
  }

  public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey, bool mandatory, TProperties basicProperties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader {
    if (ExceptionToThrowOnPublish != null) {
      throw ExceptionToThrowOnPublish;
    }
    BasicPublishAsyncCalled = true;
    PublishedMessages.Add((exchange, routingKey, body));
    LastPublishedProperties = basicProperties;
    return ValueTask.CompletedTask;
  }

  public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey, bool mandatory, TProperties basicProperties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader {
    if (ExceptionToThrowOnPublish != null) {
      throw ExceptionToThrowOnPublish;
    }
    BasicPublishAsyncCalled = true;
    return ValueTask.CompletedTask;
  }

  // Implement subscription methods for SubscribeAsync tests
  public Task<QueueDeclareOk> QueueDeclareAsync(string queue, bool durable, bool exclusive, bool autoDelete, IDictionary<string, object?>? arguments = null, bool passive = false, bool noWait = false, CancellationToken cancellationToken = default) {
    QueueDeclareAsyncCalled = true;
    QueueDeclareCount++;
    LastDeclaredQueueName = queue;
    LastQueueDeclareArguments = arguments;
    QueueDeclareArgumentsByQueue[queue] = arguments;
    ExistingQueues.Add(queue);
    // Return a fake QueueDeclareOk
    return Task.FromResult(new QueueDeclareOk(queue, 0, 0));
  }

  public virtual Task QueueBindAsync(string queue, string exchange, string routingKey, IDictionary<string, object?>? arguments = null, bool noWait = false, CancellationToken cancellationToken = default) {
    QueueBindAsyncCalled = true;
    QueueBindCount++;
    QueueBindings.Add((queue, exchange, routingKey));
    return Task.CompletedTask;
  }

  public Task<string> BasicConsumeAsync(string queue, bool autoAck, string consumerTag, bool noLocal, bool exclusive, IDictionary<string, object?>? arguments, IAsyncBasicConsumer consumer, CancellationToken cancellationToken = default) {
    BasicConsumeAsyncCalled = true;
    LastConsumerTag = consumerTag;
    LastRegisteredConsumer = consumer;
    return Task.FromResult(consumerTag);
  }

  public Task BasicCancelAsync(string consumerTag, bool noWait = false, CancellationToken cancellationToken = default) {
    BasicCancelAsyncCalled = true;
    return Task.CompletedTask;
  }

  // Track ack/nack calls for message processing tests
  public bool BasicAckAsyncCalled { get; private set; }
  public ulong LastAckedDeliveryTag { get; private set; }
  public bool BasicNackAsyncCalled { get; private set; }
  public ulong LastNackedDeliveryTag { get; private set; }
  public bool LastNackRequeue { get; private set; }

  // Settle-op counters (phase 6): the O(3N) broker-op throughput lock counts every
  // successful ack/nack, not just the last one — deliveries × settles must scale 1:1.
  public int BasicAckCount { get; private set; }
  public int BasicNackCount { get; private set; }
  public IAsyncBasicConsumer? LastRegisteredConsumer { get; private set; }

  // Track published messages for verification
  public List<(string Exchange, string RoutingKey, ReadOnlyMemory<byte> Body)> PublishedMessages { get; } = [];
  public IReadOnlyBasicProperties? LastPublishedProperties { get; private set; }

  // Track queue bindings
  public List<(string Queue, string Exchange, string RoutingKey)> QueueBindings { get; } = [];

  // Track queue arguments for dead letter exchange verification
  public IDictionary<string, object?>? LastQueueDeclareArguments { get; private set; }

  // Per-queue declare arguments (phase 5): the manifest provisioner declares several queues in
  // one pass — args parity with the transport must be assertable per queue, not just "last".
  public Dictionary<string, IDictionary<string, object?>?> QueueDeclareArgumentsByQueue { get; } = [];

  // Optional: throw specific exceptions from methods
  public Exception? ExceptionToThrowOnPublish { get; set; }
  public Exception? ExceptionToThrowOnAck { get; set; }
  public Exception? ExceptionToThrowOnNack { get; set; }

  // All other methods throw NotImplementedException
  public ValueTask<ulong> GetNextPublishSequenceNumberAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public static Task AbortAsync(ushort replyCode, string replyText, CancellationToken cancellationToken = default) => throw new NotImplementedException();

  public ValueTask BasicAckAsync(ulong deliveryTag, bool multiple, CancellationToken cancellationToken = default) {
    if (ExceptionToThrowOnAck != null) {
      throw ExceptionToThrowOnAck;
    }
    BasicAckAsyncCalled = true;
    BasicAckCount++;
    LastAckedDeliveryTag = deliveryTag;
    return ValueTask.CompletedTask;
  }

  public Task<BasicGetResult?> BasicGetAsync(string queue, bool autoAck, CancellationToken cancellationToken = default) => throw new NotImplementedException();

  public ValueTask BasicNackAsync(ulong deliveryTag, bool multiple, bool requeue, CancellationToken cancellationToken = default) {
    if (ExceptionToThrowOnNack != null) {
      throw ExceptionToThrowOnNack;
    }
    BasicNackAsyncCalled = true;
    BasicNackCount++;
    LastNackedDeliveryTag = deliveryTag;
    LastNackRequeue = requeue;
    return ValueTask.CompletedTask;
  }

  // Implement BasicQosAsync for SubscribeAsync tests
  public Task BasicQosAsync(uint prefetchSize, ushort prefetchCount, bool global, CancellationToken cancellationToken = default) {
    return Task.CompletedTask;
  }

  public ValueTask BasicRejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task CloseAsync(ushort replyCode, string replyText, bool abort, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task CloseAsync(ShutdownEventArgs reason, bool abort, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task CloseAsync(ShutdownEventArgs reason, bool abort) => Task.CompletedTask;
  public static ValueTask ConfirmSelectAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task<uint> ConsumerCountAsync(string queue, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task ExchangeBindAsync(string destination, string source, string routingKey, IDictionary<string, object?>? arguments = null, bool noWait = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();

  public Task ExchangeDeclarePassiveAsync(string exchange, CancellationToken cancellationToken = default) {
    PassiveExchangeDeclareCount++;
    if (!ExistingExchanges.Contains(exchange)) {
      throw new OperationInterruptedException(
        new ShutdownEventArgs(ShutdownInitiator.Peer, 404, $"NOT_FOUND - no exchange '{exchange}'"));
    }
    return Task.CompletedTask;
  }

  public Task ExchangeDeleteAsync(string exchange, bool ifUnused = false, bool noWait = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task ExchangeUnbindAsync(string destination, string source, string routingKey, IDictionary<string, object?>? arguments = null, bool noWait = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task<uint> MessageCountAsync(string queue, CancellationToken cancellationToken = default) => throw new NotImplementedException();

  /// <summary>
  /// Message count a passive declare reports per queue (phase 10 backlog peek). Unset queues
  /// report 0, exactly as before — existing callers are unaffected.
  /// </summary>
  public Dictionary<string, uint> PassiveQueueDepths { get; } = [];

  public Task<QueueDeclareOk> QueueDeclarePassiveAsync(string queue, CancellationToken cancellationToken = default) {
    PassiveQueueDeclareCount++;
    if (!ExistingQueues.Contains(queue)) {
      throw new OperationInterruptedException(
        new ShutdownEventArgs(ShutdownInitiator.Peer, 404, $"NOT_FOUND - no queue '{queue}'"));
    }
    var depth = PassiveQueueDepths.TryGetValue(queue, out var mapped) ? mapped : 0u;
    return Task.FromResult(new QueueDeclareOk(queue, depth, 0));
  }
  public Task<uint> QueueDeleteAsync(string queue, bool ifUnused, bool ifEmpty, bool noWait = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task<uint> QueuePurgeAsync(string queue, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  /// <summary>Every (queue, exchange, routing key) unbound, in order (#2089).</summary>
  public List<(string Queue, string Exchange, string RoutingKey)> QueueUnbindings { get; } = [];

  public Task QueueUnbindAsync(string queue, string exchange, string routingKey, IDictionary<string, object?>? arguments = null, CancellationToken cancellationToken = default) {
    QueueUnbindings.Add((queue, exchange, routingKey));
    return Task.CompletedTask;
  }
  public Task TxCommitAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task TxRollbackAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public Task TxSelectAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public static Task<bool> WaitForConfirmsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
  public static Task WaitForConfirmsOrDieAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
}
