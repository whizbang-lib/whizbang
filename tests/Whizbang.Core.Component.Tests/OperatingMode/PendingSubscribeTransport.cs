// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>A transport whose subscribe does not end until its token does, as the guard's while the datastore is unreachable.</summary>
internal sealed class PendingSubscribeTransport : ITransport {
  private readonly TaskCompletionSource _attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>Completes once a subscribe is waiting.</summary>
  public Task Attempted => _attempted.Task;
  public bool IsInitialized => true;
  public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
  public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
  public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
    ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

  public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
    var pending = new TaskCompletionSource<ISubscription>(TaskCreationOptions.RunContinuationsAsynchronously);
    _ = cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
    _attempted.TrySetResult();
    return pending.Task;
  }

  public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
    CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
}
