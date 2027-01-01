// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Async;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Addressing;

/// <summary>What one pass of the addressed-delivery worker did.</summary>
/// <param name="Set">The service's set as rebuilt, or null when the pass failed.</param>
/// <param name="Announced">Whether the pass said hello to every service.</param>
/// <param name="NextShrinkIn">When the worker rebuilds again for a pending shrink, or null when it waits for a change.</param>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
public sealed record AddressedDeliveryPass(ServiceKeepSet? Set, bool Announced, TimeSpan? NextShrinkIn);

/// <summary>
/// Addressed delivery's listener and trigger (#2847, 2026-12-06): subscribes this service to
/// <see cref="AddressedDeliveryControlTopic.NAME"/> and hands each message to the handshake (no inbox rows, no
/// receptors); rebuilds the service's set at start, on a runtime registration change (debounced) and when a pending
/// shrink comes due; and says hello at start when no role election decides who does (otherwise the maintainer's
/// acquisition does, <see cref="AddressedDeliveryHelloOnAcquisition"/>). It never polls.
/// </summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Addressing/AddressedDeliveryWorkerTests.cs</tests>
public sealed partial class AddressedDeliveryWorker : BackgroundService {
  private readonly AddressedDeliveryHandshake _handshake;
  private readonly ITransport _transport;
  private readonly IEnvelopeSerializer _serializer;
  private readonly IServiceInstanceProvider _instance;
  private readonly IReceptorRegistry _runtimeRegistry;
  private readonly AddressedDeliveryOptions _options;
  private readonly TimeProvider _time;
  private readonly AddressedDeliveryMetrics _metrics;
  private readonly Func<bool> _announcesAtStart;
  private readonly Func<bool> _holdsTheRole;
  private readonly ILogger _logger;
  private readonly WakeSignal _change = new();
  private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly SemaphoreSlim _gate = new(1, 1);
  private readonly IDisposable _obedience;
  private volatile ISubscription? _subscription;

  /// <summary>Creates the worker.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A dependency-injection constructor: each parameter is a separate registered service the container supplies.")]
  internal AddressedDeliveryWorker(
      AddressedDeliveryHandshake handshake, ITransport transport, IEnvelopeSerializer serializer, IServiceInstanceProvider instance,
      IReceptorRegistry runtimeRegistry, IOptions<AddressedDeliveryOptions> options, TimeProvider time, AddressedDeliveryMetrics metrics,
      Func<bool> announcesAtStart, Func<bool> holdsTheRole, ILogger<AddressedDeliveryWorker> logger,
      Whizbang.Core.RunControl.WhizbangRunPermit runPermit) {
    _handshake = handshake ?? throw new ArgumentNullException(nameof(handshake));
    _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
    _instance = instance ?? throw new ArgumentNullException(nameof(instance));
    _runtimeRegistry = runtimeRegistry ?? throw new ArgumentNullException(nameof(runtimeRegistry));
    _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    _time = time ?? throw new ArgumentNullException(nameof(time));
    _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
    _announcesAtStart = announcesAtStart ?? throw new ArgumentNullException(nameof(announcesAtStart));
    _holdsTheRole = holdsTheRole ?? throw new ArgumentNullException(nameof(holdsTheRole));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    RunPermit = runPermit ?? throw new ArgumentNullException(nameof(runPermit));
    _obedience = RunPermit.Obey((_, _) => ApplyAsync());
  }

  /// <summary>The instance's run permit, which the subscription obeys (#2045).</summary>
  public Whizbang.Core.RunControl.WhizbangRunPermit RunPermit { get; }

  /// <summary>Whether the subscription is open and receiving.</summary>
  public bool IsReceiving => _subscription is { IsActive: true };

  /// <summary>Completes once this service's subscription to the control topic is open: a hello is said only after it,
  /// so no reply arrives before the subscription that receives it exists.</summary>
  public Task Subscribed => _subscribed.Task;

  /// <summary>Raised after every pass, with what it did: the signal a monitor or a test waits on.</summary>
  public event Action<AddressedDeliveryPass> Passed = static _ => { };

  /// <summary>Raised when the worker has armed its wait (for a change, or a pending shrink): from here, time that passes
  /// counts against it.</summary>
  public event Action Waiting = static () => { };

  /// <summary>Raised when a change woke the worker and its debounce is armed.</summary>
  public event Action Debouncing = static () => { };

  /// <summary>Raised when a pass fails; the worker tries again after the handshake timeout.</summary>
  public event Action<Exception> PassFailed = static _ => { };

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (!_options.Enabled) {
      LogDisabled(_logger);
      return;
    }
    _runtimeRegistry.RuntimeRegistrationsChanged += _change.Set;
    using var wakes = new WakeSet(_time, stoppingToken);
    var changed = wakes.Add(_change);
    try {
      try {
        // Not under the gate (#2988): a subscribe waits while the datastore is unreachable, and a change of the run permit
        // (a stop included) waits for the gate.
        _subscription = await _transport.SubscribeBatchAsync(
          HandleBatchAsync, AddressedDeliveryControlTopic.SubscribeDestination(_instance.ServiceName),
          new TransportBatchOptions { BatchSize = 10, SlideMs = 20, MaxWaitMs = 200 }, stoppingToken).ConfigureAwait(false);
        // The permit may have closed while it subscribed: the subscription receives only while it is open.
        await ApplyAsync().ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // A hello waiting for the subscription must not wait forever.
        _subscribed.TrySetException(ex);
        throw;
      }
      _subscribed.TrySetResult();
      LogSubscribed(_logger, _instance.ServiceName);
      var announce = _announcesAtStart();
      while (true) {
        _change.Consume();
        TimeSpan timeout;
        try {
          var pass = await RunOnceAsync(announce, stoppingToken).ConfigureAwait(false);
          announce = false;
          timeout = pass.NextShrinkIn ?? Timeout.InfiniteTimeSpan;
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
          break;
        } catch (Exception ex) {
          LogPassFailed(_logger, ex, _instance.ServiceName);
          PassFailed(ex);
          timeout = _options.HandshakeTimeout;
        }
        wakes.StartTimeout(timeout);
        Waiting();
        var wake = await wakes.WaitAsync().ConfigureAwait(false);
        if (wake.IsStopped || (wake.Woke(changed) && !await _debounceAsync(stoppingToken).ConfigureAwait(false))) {
          break;
        }
      }
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      // stopping while subscribing is the normal way out
    } finally {
      _subscribed.TrySetCanceled(stoppingToken);
      _runtimeRegistry.RuntimeRegistrationsChanged -= _change.Set;
    }
  }

  /// <summary>One pass: rebuilds the service's set (which tells every service when it changed), says hello when asked,
  /// and, on the instance whose turn the maintainer's work is, says when a pending shrink is due.</summary>
  /// <param name="announce">Whether to say hello to every service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the pass did.</returns>
  public async Task<AddressedDeliveryPass> RunOnceAsync(bool announce, CancellationToken cancellationToken) {
    var set = await _handshake.RefreshOwnSetAsync(cancellationToken).ConfigureAwait(false);
    if (announce) {
      await _handshake.AnnounceAsync(to: null, cancellationToken).ConfigureAwait(false);
    }
    var pass = new AddressedDeliveryPass(set, announce, _holdsTheRole() ? set.ShrinkDueIn : null);
    Passed(pass);
    return pass;
  }

  /// <summary>Handles one batch from the control topic: each message read as the handshake type its envelope names and
  /// handed to the handshake. A message that does not read as one is counted and dropped (never retried); a failure to
  /// handle one fails the batch, so the broker delivers it again.</summary>
  /// <param name="batch">The messages.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  internal async Task HandleBatchAsync(IReadOnlyList<TransportMessage> batch, CancellationToken cancellationToken) {
    foreach (var message in batch) {
      if (_read(message) is { } payload) {
        await _handshake.HandleAsync(payload, cancellationToken).ConfigureAwait(false);
      } else {
        _metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_UNREADABLE);
        LogUnreadable(_logger, message.EnvelopeType ?? "(none)");
      }
    }
  }

  /// <summary>Pauses the subscription while the run permit is closed and resumes it when it reopens (#2045).</summary>
  /// <returns>A task.</returns>
  public async Task ApplyAsync() {
    await _gate.WaitAsync().ConfigureAwait(false);
    try {
      if (_subscription is not { } subscription) {
        return;
      }
      if (RunPermit.IsRunning) {
        await subscription.ResumeAsync().ConfigureAwait(false);
      } else {
        await subscription.PauseAsync().ConfigureAwait(false);
      }
    } finally {
      _gate.Release();
    }
  }

  /// <inheritdoc />
  public override void Dispose() {
    _obedience.Dispose();
    _subscription?.Dispose();
    _gate.Dispose();
    base.Dispose();
  }

  private IAddressedDeliveryMessage? _read(TransportMessage message) {
    if (message.Envelope.Payload is IAddressedDeliveryMessage typed) {
      return typed;
    }
    if (message.Envelope.Payload is not JsonElement json || AddressedDeliveryControlTopic.PayloadTypeOf(message.EnvelopeType) is not { } type) {
      return null;
    }
    try {
      return _serializer.DeserializeMessage(new MessageEnvelope<JsonElement> {
        MessageId = message.Envelope.MessageId,
        Payload = json,
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
      }, TypeNameFormatter.Format(type)) as IAddressedDeliveryMessage;
    } catch (JsonException) {
      return null;
    }
  }

  /// <summary>Waits out the change debounce. False when stopping.</summary>
  private async Task<bool> _debounceAsync(CancellationToken stoppingToken) {
    try {
      var debounce = Task.Delay(_options.ChangeDebounce, _time, stoppingToken);
      Debouncing();
      await debounce.ConfigureAwait(false);
      return true;
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      return false;
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Addressed delivery is turned off (Whizbang:AddressedDelivery:Enabled): this service neither shakes hands nor stamps")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Addressed delivery: {Service} is subscribed to the addressed-delivery control topic")]
  static partial void LogSubscribed(ILogger logger, string service);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Addressed delivery: a pass of {Service} failed; publishes stay on their current view and it is tried again after the handshake timeout")]
  static partial void LogPassFailed(ILogger logger, Exception exception, string service);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Addressed delivery: a control-topic message of type {EnvelopeType} is not a handshake message this release reads; it was dropped")]
  static partial void LogUnreadable(ILogger logger, string envelopeType);
}

/// <summary>
/// Says hello when this instance wins the maintainer role (#2847): the existing role election decides which instance of a
/// service speaks for it, so a deploy of many instances says hello once per new holder, not once per instance.
/// </summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Addressing/AddressedDeliveryWorkerTests.cs</tests>
internal sealed class AddressedDeliveryHelloOnAcquisition(AddressedDeliveryWorker worker, AddressedDeliveryHandshake handshake,
    IOptions<AddressedDeliveryOptions> options) : IDutyAcquisitionHandler {
  public string Role => StartupDuties.MAINTAINER;

  public async ValueTask OnAcquiredAsync(IDutyGrant grant, CancellationToken cancellationToken) {
    if (!options.Value.Enabled) {
      return;
    }
    // Replies arrive on the subscription, so the hello waits for it.
    await worker.Subscribed.WaitAsync(cancellationToken).ConfigureAwait(false);
    await handshake.AnnounceAsync(to: null, cancellationToken).ConfigureAwait(false);
  }
}
