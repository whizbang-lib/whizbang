// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core.Transports;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// A subscription that receives only while its owner wants it to and the instance reaches its datastore (#2988). The
/// transport guard wraps every subscription in one, so a consumer's own pause and a lost datastore combine: neither
/// resumes what the other paused.
/// </summary>
/// <docs>operations/operating-mode/disconnected#pulling-stops-first</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/DatastoreGatedSubscriptionTests.cs</tests>
internal sealed partial class DatastoreGatedSubscription : ISubscription {
  private readonly ISubscription _inner;
  private readonly DatastoreConnection _datastore;
  private readonly string _address;
  private readonly ILogger _logger;
  // Serializes pausing and resuming. Not disposed: a change may still be waiting on it when the owner disposes the
  // subscription, and a SemaphoreSlim that never allocated a wait handle holds nothing to release.
  private readonly SemaphoreSlim _gate = new(1, 1);
  private volatile bool _wanted = true;
  private volatile bool _disposed;

  internal DatastoreGatedSubscription(ISubscription inner, DatastoreConnection datastore, string address, ILogger logger) {
    _inner = inner;
    _datastore = datastore;
    _address = address;
    _logger = logger;
    _datastore.Changed += _onChanged;
    if (!_datastore.IsReachable) {
      // Lost between the subscribe and here: nothing else would pause it before the next failed probe.
      _onChanged();
    }
  }

  /// <inheritdoc />
  public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected {
    add => _inner.OnDisconnected += value;
    remove => _inner.OnDisconnected -= value;
  }

  /// <inheritdoc />
  public SubscriptionDisconnectedEventArgs? Disconnection => _inner.Disconnection;

  /// <inheritdoc />
  public bool IsActive => _inner.IsActive;

  /// <inheritdoc />
  public Task PauseAsync() {
    _wanted = false;
    return _applyAsync();
  }

  /// <inheritdoc />
  /// <remarks>While the datastore is unreachable it stays paused, and resumes by itself when the datastore is back.</remarks>
  public Task ResumeAsync() {
    _wanted = true;
    return _applyAsync();
  }

  /// <inheritdoc />
  public void Dispose() {
    _disposed = true;
    _datastore.Changed -= _onChanged;
    _inner.Dispose();
  }

  private void _onChanged() => _ = _followAsync();

  private async Task _followAsync() {
    try {
      await _applyAsync().ConfigureAwait(false);
    } catch (Exception ex) {
      // A pause that failed is tried again by the next failed probe.
      LogNotApplied(_logger, ex, _address);
    }
  }

  /// <summary>Level-triggered: reads what is wanted now, so a change that lands while another is applied is not lost.</summary>
  private async Task _applyAsync() {
    await _gate.WaitAsync().ConfigureAwait(false);
    try {
      if (_disposed) {
        return;
      }
      await (_wanted && _datastore.IsReachable ? _inner.ResumeAsync() : _inner.PauseAsync()).ConfigureAwait(false);
    } finally {
      _gate.Release();
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "The subscription to {Address} could not be paused or resumed after the datastore's connection changed")]
  static partial void LogNotApplied(ILogger logger, Exception exception, string address);
}
