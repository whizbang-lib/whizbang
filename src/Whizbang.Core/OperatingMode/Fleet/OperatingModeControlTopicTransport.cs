// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>
/// Publishes on the operating-mode control topic (#2713): a fleet request at once, and every event this instance emits
/// in the order it emitted them, from a queue of its own. Events are queued because one is emitted while the state is
/// being resolved, and a publish waits for that resolution; a request is sent by a caller who wants to know it went.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/Fleet/OperatingModeControlChannelTests.cs</tests>
public sealed partial class OperatingModeControlTopicChannel : IOperatingModeControlChannel, IOperatingModeEventSink, IAsyncDisposable {
  private readonly ITransport _transport;
  private readonly IEnvelopeSerializer _serializer;
  private readonly Func<OperatingModeIdentity> _identity;
  private readonly IServiceInstanceProvider _instance;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly Channel<IOperatingModeEvent> _events = Channel.CreateUnbounded<IOperatingModeEvent>(
    new UnboundedChannelOptions { SingleReader = true });
  private readonly Lock _gate = new();
  private Task? _pump;

  /// <summary>Creates the channel.</summary>
  /// <param name="transport">The guarded transport.</param>
  /// <param name="serializer">Serializes each envelope, so its payload type travels by name.</param>
  /// <param name="identity">The service and instance publishing.</param>
  /// <param name="instance">The instance, for the message's hop.</param>
  /// <param name="timeProvider">The clock.</param>
  /// <param name="logger">The logger.</param>
  public OperatingModeControlTopicChannel(
      ITransport transport, IEnvelopeSerializer serializer, Func<OperatingModeIdentity> identity,
      IServiceInstanceProvider instance, TimeProvider timeProvider, ILogger<OperatingModeControlTopicChannel> logger) {
    ArgumentNullException.ThrowIfNull(transport);
    ArgumentNullException.ThrowIfNull(instance);
    ArgumentNullException.ThrowIfNull(serializer);
    ArgumentNullException.ThrowIfNull(identity);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(logger);
    _transport = transport;
    _serializer = serializer;
    _identity = identity;
    _instance = instance;
    _time = timeProvider;
    _logger = logger;
  }

  /// <summary>Raised after each queued event is published or dropped: the signal a test waits on.</summary>
  public event Action<IOperatingModeEvent, Exception?>? EventHandled;

  /// <inheritdoc />
  public Task PublishAsync(RequestOperatingModeChange request, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(request);
    return _publishAsync(request, cancellationToken);
  }

  /// <inheritdoc />
  public ValueTask OnEventAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(operatingModeEvent);
    // An unbounded channel accepts every write until it is completed at disposal.
    if (_events.Writer.TryWrite(operatingModeEvent)) {
      lock (_gate) {
        _pump ??= Task.Run(_pumpAsync, CancellationToken.None);
      }
    }
    return ValueTask.CompletedTask;
  }

  /// <inheritdoc />
  /// <remarks>Publishes what is still queued, then stops.</remarks>
  public async ValueTask DisposeAsync() {
    _events.Writer.TryComplete();
    Task? pump;
    lock (_gate) {
      pump = _pump;
    }
    if (pump is not null) {
      await pump.ConfigureAwait(false);
    }
  }

  private async Task _pumpAsync() {
    await foreach (var operatingModeEvent in _events.Reader.ReadAllAsync().ConfigureAwait(false)) {
      Exception? failure = null;
      try {
        await _publishEventAsync(operatingModeEvent, CancellationToken.None).ConfigureAwait(false);
      } catch (Exception ex) {
        // An event is a report: one that cannot be published is logged with what it was, and the next is tried.
        failure = ex;
        LogEventNotPublished(_logger, ex, TypeNameFormatter.ForLog(operatingModeEvent.GetType()), operatingModeEvent.Service);
      }
      EventHandled?.Invoke(operatingModeEvent, failure);
    }
  }

  private Task _publishEventAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) =>
    operatingModeEvent switch {
      OperatingModeChanged changed => _publishAsync(changed, cancellationToken),
      OperatingModeChangeRequested requested => _publishAsync(requested, cancellationToken),
      OperatingModeChangeRejected rejected => _publishAsync(rejected, cancellationToken),
      EnvironmentRestoreDetected detected => _publishAsync(detected, cancellationToken),
      EnvironmentRebound rebound => _publishAsync(rebound, cancellationToken),
      _ => throw new NotSupportedException("Not an operating-mode event the control topic carries: " + TypeNameFormatter.ForLog(operatingModeEvent.GetType())),
    };

  private async Task _publishAsync<TMessage>(TMessage message, CancellationToken cancellationToken)
      where TMessage : IOperatingModeControlMessage {
    var envelope = new MessageEnvelope<TMessage> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = message,
      Hops = [ControlPlaneHop.Create(typeof(TMessage), _instance, _time.GetUtcNow())],
      DispatchContext = new MessageDispatchContext { Mode = Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    var serialized = _serializer.SerializeEnvelope(envelope);
    await _transport.PublishAsync(serialized.JsonEnvelope, OperatingModeControlTopic.PublishDestination(message, _identity().Service),
      serialized.EnvelopeType, cancellationToken: cancellationToken).ConfigureAwait(false);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Operating mode: the {EventType} event of service {Service} was not published on the control topic")]
  static partial void LogEventNotPublished(ILogger logger, Exception exception, string eventType, string service);
}

/// <summary>
/// Receives the operating-mode control topic (#2713): every service subscribes with no application wiring, under one
/// subscription per service. A fleet request is applied here (<see cref="OperatingStateEngine.ApplyFleetRequestAsync"/>);
/// every event is recorded in the fleet-state view. The subscription receives while the run permit is open (#2045) and
/// the control plane is allowed (<see cref="OperatingStateSnapshot.ControlPlaneAllowed"/>), which the messaging Hold does
/// not close and a broker that belongs to another environment does.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#control-topic-exemption</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/Fleet/OperatingModeControlTopicWorkerTests.cs</tests>
public sealed partial class OperatingModeControlTopicWorker : BackgroundService, IOperatingModeGate {
  private readonly ITransport _transport;
  private readonly OperatingStateEngine _state;
  private readonly IOperatingFleetStore _fleet;
  private readonly IEnvelopeSerializer _serializer;
  private readonly Func<OperatingModeIdentity> _identity;
  private readonly ILogger _logger;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private readonly IDisposable _obedience;
  private readonly System.Collections.Frozen.FrozenDictionary<string, IControlTopicMessageHandler> _handlers;
  private ISubscription? _subscription;

  /// <summary>Creates the worker.</summary>
  /// <param name="transport">The guarded transport.</param>
  /// <param name="state">The operating state, which applies a fleet request.</param>
  /// <param name="fleet">The fleet-state view's store.</param>
  /// <param name="serializer">Reads a payload carried as JSON.</param>
  /// <param name="identity">The service this subscription is for.</param>
  /// <param name="runPermit">The instance's run permit: nothing is received while it is closed.</param>
  /// <param name="logger">The logger.</param>
  public OperatingModeControlTopicWorker(
      ITransport transport, OperatingStateEngine state, IOperatingFleetStore fleet, IEnvelopeSerializer serializer,
      Func<OperatingModeIdentity> identity, Whizbang.Core.RunControl.WhizbangRunPermit runPermit, ILogger<OperatingModeControlTopicWorker> logger)
    : this(transport, state, fleet, serializer, identity, runPermit, logger, []) {
  }

  /// <summary>Creates the worker with the handlers of other control-topic messages (#2847: the consumer directory's
  /// advertisements).</summary>
  /// <param name="transport">The transport.</param>
  /// <param name="state">The operating state engine.</param>
  /// <param name="fleet">The fleet-state view.</param>
  /// <param name="serializer">The envelope serializer.</param>
  /// <param name="identity">This service's identity.</param>
  /// <param name="runPermit">The instance's run permit.</param>
  /// <param name="logger">The logger.</param>
  /// <param name="handlers">The handlers of the other messages the control topic carries.</param>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A dependency-injection constructor: each parameter is a separate registered service the container supplies.")]
  public OperatingModeControlTopicWorker(
      ITransport transport, OperatingStateEngine state, IOperatingFleetStore fleet, IEnvelopeSerializer serializer,
      Func<OperatingModeIdentity> identity, Whizbang.Core.RunControl.WhizbangRunPermit runPermit, ILogger<OperatingModeControlTopicWorker> logger,
      IEnumerable<IControlTopicMessageHandler> handlers) {
    ArgumentNullException.ThrowIfNull(handlers);
    _handlers = handlers.ToFrozenDictionary(
      h => EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.Format(h.MessageType)), StringComparer.Ordinal);
    ArgumentNullException.ThrowIfNull(transport);
    ArgumentNullException.ThrowIfNull(state);
    ArgumentNullException.ThrowIfNull(fleet);
    ArgumentNullException.ThrowIfNull(serializer);
    ArgumentNullException.ThrowIfNull(identity);
    ArgumentNullException.ThrowIfNull(runPermit);
    ArgumentNullException.ThrowIfNull(logger);
    RunPermit = runPermit;
    _transport = transport;
    _state = state;
    _fleet = fleet;
    _serializer = serializer;
    _identity = identity;
    _logger = logger;
    _obedience = RunPermit.Obey((_, ct) => ApplyAsync(_state.Current, ct));
  }

  /// <summary>The run permit this worker obeys (#2045).</summary>
  public Whizbang.Core.RunControl.WhizbangRunPermit RunPermit { get; }

  /// <summary>Whether the subscription is open and receiving.</summary>
  public bool IsReceiving => _subscription is { IsActive: true };

  /// <summary>Raised once the subscription is open: the signal a test waits on.</summary>
  public event Action Subscribed = static () => { };

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    var service = _identity().Service;
    await _whenAllowedAsync(service, stoppingToken).ConfigureAwait(false);
    await _gate.WaitAsync(stoppingToken).ConfigureAwait(false);
    try {
      _subscription = await _transport.SubscribeBatchAsync(
        HandleAsync, OperatingModeControlTopic.SubscribeDestination(service),
        new TransportBatchOptions { BatchSize = 10, SlideMs = 20, MaxWaitMs = 200 }, stoppingToken).ConfigureAwait(false);
    } finally {
      _gate.Release();
    }
    // The permit may have closed while it waited: the subscription receives only while it is open.
    await ApplyAsync(_state.Current, stoppingToken).ConfigureAwait(false);
    LogSubscribed(_logger, service);
    Subscribed();
  }

  /// <inheritdoc />
  /// <remarks>
  /// A transition that closes the control plane, or a closed run permit, pauses the subscription; otherwise it resumes.
  /// </remarks>
  public async Task ApplyAsync(OperatingStateSnapshot state, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(state);
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      if (_subscription is not { } subscription) {
        return;
      }
      if (state.ControlPlaneAllowed && RunPermit.IsRunning) {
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

  /// <summary>
  /// Handles one batch: applies each fleet request and records each event. A failure to apply a request (its database
  /// unreachable) fails the batch, so the broker delivers it again.
  /// </summary>
  /// <param name="batch">The messages.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when every message is handled.</returns>
  internal async Task HandleAsync(IReadOnlyList<TransportMessage> batch, CancellationToken cancellationToken) {
    foreach (var message in batch) {
      switch (_payloadOf(message)) {
        case RequestOperatingModeChange request:
          _ = await _state.ApplyFleetRequestAsync(request, cancellationToken).ConfigureAwait(false);
          break;
        case IOperatingModeEvent operatingModeEvent:
          await _fleet.RecordAsync(operatingModeEvent, cancellationToken).ConfigureAwait(false);
          break;
        case { } other when _handlerOf(other.GetType()) is { } handler:
          await handler.HandleAsync(other, cancellationToken).ConfigureAwait(false);
          break;
        default:
          LogIgnored(_logger, message.EnvelopeType ?? TypeNameFormatter.ForLog(message.Envelope.Payload.GetType()));
          break;
      }
    }
  }

  /// <summary>
  /// The payload as the control-plane type it is: an object as received, or JSON read as the type its envelope names;
  /// null for anything else, a body that does not read as that type included (a control message is never retried).
  /// </summary>
  private object? _payloadOf(TransportMessage message) {
    if (message.Envelope.Payload is not JsonElement json) {
      return message.Envelope.Payload;
    }
    if ((OperatingModeControlTopic.PayloadTypeOf(message.EnvelopeType) ?? _handledTypeOf(message.EnvelopeType)) is not { } type) {
      return null;
    }
    try {
      return _serializer.DeserializeMessage(
        new MessageEnvelope<JsonElement> {
          MessageId = message.Envelope.MessageId,
          Payload = json,
          Hops = [],
          DispatchContext = new MessageDispatchContext { Mode = Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
        }, TypeNameFormatter.Format(type));
    } catch (JsonException ex) {
      LogUnreadable(_logger, ex, TypeNameFormatter.ForLog(type));
      return null;
    }
  }

  private IControlTopicMessageHandler? _handlerOf(Type payloadType) =>
    _handlers.GetValueOrDefault(EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.Format(payloadType)));

  private Type? _handledTypeOf(string? envelopeType) =>
    string.IsNullOrWhiteSpace(envelopeType)
      ? null
      : _handlers.GetValueOrDefault(EventTypeMatchingHelper.NormalizeTypeName(EventTypeMatchingHelper.ExtractInnerPayloadTypeName(envelopeType)))?.MessageType;

  private async Task _whenAllowedAsync(string service, CancellationToken cancellationToken) {
    var allowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void onChanged(OperatingStateSnapshot state) {
      if (state.ControlPlaneAllowed) {
        allowed.TrySetResult();
      }
    }
    _state.Changed += onChanged;
    try {
      try {
        _ = await _state.EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // The startup resolution retries it; the wait below ends on the transition that resolves it.
        LogResolutionPending(_logger, ex);
      }
      if (!_state.Current.ControlPlaneAllowed) {
        // Logged only when it waits, and before the wait: the transition that opens the control plane may follow it.
        LogWaiting(_logger, service);
        await allowed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
      }
    } finally {
      _state.Changed -= onChanged;
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Operating mode: service {Service} waits for the control plane before subscribing to the control topic")]
  static partial void LogWaiting(ILogger logger, string service);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Operating mode: service {Service} subscribed to the control topic")]
  static partial void LogSubscribed(ILogger logger, string service);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Operating mode: a control-topic message of type {Type} is not an operating-mode message; it is ignored")]
  static partial void LogIgnored(ILogger logger, string type);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Operating mode: a control-topic message did not read as {Type}; it is dropped")]
  static partial void LogUnreadable(ILogger logger, Exception exception, string type);

  [LoggerMessage(EventId = 4, Level = LogLevel.Debug,
    Message = "Operating mode: the state is not resolved yet; the control topic waits")]
  static partial void LogResolutionPending(ILogger logger, Exception exception);
}
