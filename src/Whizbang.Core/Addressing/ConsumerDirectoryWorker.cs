// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Async;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Signals;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Addressing;

/// <summary>Tells the instances of a service that its consumer directory changed in the database, so each reloads.</summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
[WireName("consumer-directory-changed")]
public readonly record struct ConsumerDirectoryChangedSignal : ISignal {
  /// <inheritdoc />
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;

  /// <inheritdoc />
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;
}

/// <summary>What one advertisement cycle did.</summary>
/// <param name="KeepSetChanged">Whether this instance's keep set changed and was registered again.</param>
/// <param name="Published">The entry this instance advertised for its service, or null when another instance holds
/// the window.</param>
/// <param name="Retired">The entries automatic retirement removed.</param>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
public sealed record ConsumerDirectoryCycle(bool KeepSetChanged, ConsumerDirectoryAdvertisement? Published, IReadOnlyList<string> Retired);

/// <summary>
/// Each instance's side of the consumer directory (#2847): it registers what it keeps (at start and whenever a runtime
/// registration changes it), reloads the directory every interval and when a peer signals, and, when it wins the
/// service's window, builds the service's entry and advertises it on the control topic.
/// </summary>
/// <remarks>
/// <para>
/// A change is advertised after <see cref="AddressedDeliveryOptions.ChangeDebounce"/>, otherwise once per
/// <see cref="AddressedDeliveryOptions.AdvertiseInterval"/>. One instance per service wins each window, by the store's
/// claim; the others only register and reload.
/// </para>
/// <para>
/// An advertisement over <see cref="AddressedDeliveryOptions.MaxAdvertisementBytes"/> advertises its largest namespaces
/// whole instead of type by type and is marked incomplete: coarser is over-delivery, truncated would be loss (C10).
/// </para>
/// </remarks>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Addressing/ConsumerDirectoryWorkerTests.cs</tests>
public sealed partial class ConsumerDirectoryWorker : BackgroundService {
  // Bytes an advertisement carries besides its lists: the envelope, the hop, the field names.
  private const int ADVERTISEMENT_OVERHEAD_BYTES = 1024;
  private const int BYTES_PER_LIST_ITEM = 4;
  private const int BYTES_PER_ACK = 32;

  private readonly ConsumerDirectory _directory;
  private readonly IConsumerDirectoryStore _store;
  private readonly ITransport _transport;
  private readonly IEnvelopeSerializer _serializer;
  private readonly IServiceInstanceProvider _instance;
  private readonly AddressedDeliveryOptions _options;
  private readonly Func<KeepSet> _keepSet;
  private readonly IReceptorRegistry _runtimeRegistry;
  private readonly ISignalBus _signals;
  private readonly TimeProvider _time;
  private readonly AddressedDeliveryMetrics _metrics;
  private readonly ILogger _logger;
  private readonly Lock _gate = new();
  private readonly WakeSignal _change = new();
  private bool _changePending;
  private string? _registered;

  /// <summary>Creates the worker.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A dependency-injection constructor: each parameter is a separate registered service the container supplies.")]
  internal ConsumerDirectoryWorker(
      ConsumerDirectory directory, IConsumerDirectoryStore store, ITransport transport, IEnvelopeSerializer serializer,
      IServiceInstanceProvider instance, IOptions<AddressedDeliveryOptions> options, Func<KeepSet> keepSet,
      IReceptorRegistry runtimeRegistry, ISignalBus signals, TimeProvider timeProvider, AddressedDeliveryMetrics metrics,
      ILogger<ConsumerDirectoryWorker> logger, Whizbang.Core.RunControl.WhizbangRunPermit runPermit) {
    _directory = directory ?? throw new ArgumentNullException(nameof(directory));
    _store = store ?? throw new ArgumentNullException(nameof(store));
    _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
    _instance = instance ?? throw new ArgumentNullException(nameof(instance));
    _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    _keepSet = keepSet ?? throw new ArgumentNullException(nameof(keepSet));
    _runtimeRegistry = runtimeRegistry ?? throw new ArgumentNullException(nameof(runtimeRegistry));
    _signals = signals ?? throw new ArgumentNullException(nameof(signals));
    _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    RunPermit = runPermit ?? throw new ArgumentNullException(nameof(runPermit));
  }

  /// <summary>The instance's run permit: a cycle claims the service's window only inside a hold of it, so a paused,
  /// stood-down or stopping instance neither claims nor advertises (#2045).</summary>
  public Whizbang.Core.RunControl.WhizbangRunPermit RunPermit { get; }

  /// <summary>Raised after every cycle, with what it did: the signal a monitor or a test waits on.</summary>
  public event Action<ConsumerDirectoryCycle>? Cycled;

  /// <summary>Raised when the worker has armed its interval and waits for it or for a change: from here, time that
  /// passes counts against the interval.</summary>
  public event Action? Waiting;

  /// <summary>Raised when a change woke the worker and its debounce is armed: from here, time that passes counts against
  /// the debounce.</summary>
  public event Action? Debouncing;

  /// <summary>Raised when a cycle fails; the next interval tries again.</summary>
  public event Action<Exception>? CycleFailed;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (!_options.Enabled) {
      LogDisabled(_logger);
      return;
    }
    using var subscription = _signals.Subscribe<ConsumerDirectoryChangedSignal>(_ => new ValueTask(_reloadAsync(stoppingToken)));
    _runtimeRegistry.RuntimeRegistrationsChanged += _onRegistrationsChanged;
    using var wakes = new WakeSet(_time, stoppingToken);
    var changed = wakes.Add(_change);
    try {
      // Every way out is a stop: canceled while entering the permit or cycling, a stopped wake, a canceled debounce.
      while (true) {
        bool force;
        lock (_gate) {
          _change.Consume();
          force = _changePending;
          _changePending = false;
        }
        try {
          using var hold = await RunPermit.EnterAsync(stoppingToken).ConfigureAwait(false);
          _ = await RunOnceAsync(force, stoppingToken).ConfigureAwait(false);
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
          break;
        } catch (Exception ex) {
          LogCycleFailed(_logger, ex, _instance.ServiceName);
          CycleFailed?.Invoke(ex);
        }
        // The next interval, or a change and then its debounce, so a burst of registrations is advertised once.
        wakes.StartTimeout(_options.AdvertiseInterval);
        Waiting?.Invoke();
        var wake = await wakes.WaitAsync().ConfigureAwait(false);
        if (wake.IsStopped) {
          break;
        }
        if (wake.Woke(changed) && !await _debounceAsync(stoppingToken).ConfigureAwait(false)) {
          break;
        }
      }
    } finally {
      _runtimeRegistry.RuntimeRegistrationsChanged -= _onRegistrationsChanged;
    }
  }

  /// <summary>
  /// One cycle: registers this instance's keep set when it changed, reloads the directory, and advertises the service's
  /// entry when this instance wins the window (or the set changed), then applies automatic retirement when it is on.
  /// </summary>
  /// <param name="force">Advertise now even inside the window: a change is pending.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the cycle did.</returns>
  public async Task<ConsumerDirectoryCycle> RunOnceAsync(bool force, CancellationToken cancellationToken) {
    var service = _instance.ServiceName;
    var set = _keepSet();
    var changed = !string.Equals(set.Fingerprint, _registered, StringComparison.Ordinal);
    if (changed) {
      await _store.RegisterInstanceKeepSetAsync(
        new InstanceKeepSet(_instance.InstanceId, service, set, ConsumerDirectoryAdvertisement.PROTOCOL_LEVEL), cancellationToken).ConfigureAwait(false);
      _registered = set.Fingerprint;
      LogKeepSetRegistered(_logger, service, set.Types.Count, set.Namespaces.Count, set.Fingerprint);
    }
    await _directory.ReloadAsync(cancellationToken).ConfigureAwait(false);

    var entry = await _store.ClaimAdvertisementAsync(service, _options.AdvertiseInterval, _options.ShrinkDwell, force || changed, cancellationToken)
      .ConfigureAwait(false);
    ConsumerDirectoryAdvertisement? published = null;
    if (entry is not null) {
      published = FitToCap(new ConsumerDirectoryAdvertisement {
        StreamId = ConsumerDirectoryAdvertisement.StreamFor(service),
        ServiceName = service,
        Generation = entry.Generation,
        ProtocolLevel = entry.ProtocolLevel,
        Types = entry.KeepSet.Types,
        Namespaces = entry.KeepSet.Namespaces,
        Applied = _directory.Applied(),
        Complete = true,
      });
      await _publishAsync(published, cancellationToken).ConfigureAwait(false);
    }

    IReadOnlyList<string> retired = [];
    if (_options.AutomaticRetirement) {
      retired = await _store.RetireSilentAsync(_options.RetireAfter, cancellationToken).ConfigureAwait(false);
      if (retired.Count > 0) {
        _metrics.EntriesRetired.Add(retired.Count);
        LogAutomaticallyRetired(_logger, string.Join(", ", retired), _options.RetireAfterDays);
        await _directory.ReloadAsync(cancellationToken).ConfigureAwait(false);
      }
    }

    var cycle = new ConsumerDirectoryCycle(changed, published, retired);
    Cycled?.Invoke(cycle);
    return cycle;
  }

  private async Task _publishAsync(ConsumerDirectoryAdvertisement advertisement, CancellationToken cancellationToken) {
    var envelope = new MessageEnvelope<ConsumerDirectoryAdvertisement> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = advertisement,
      Hops = [ControlPlaneHop.Create(typeof(ConsumerDirectoryAdvertisement), _instance, _time.GetUtcNow())],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    var serialized = _serializer.SerializeEnvelope(envelope);
    // Control class: its lifetime is the freshness window; a copy older than that is superseded by a later one.
    var destination = ControlMessageTtl.Stamp(
      ControlPlaneDestination.For(OperatingModeControlTopic.NAME, advertisement.StreamId, typeof(ConsumerDirectoryAdvertisement)),
      _options.Freshness);
    await _transport.PublishAsync(serialized.JsonEnvelope, destination, serialized.EnvelopeType, cancellationToken: cancellationToken)
      .ConfigureAwait(false);
    _metrics.AdvertisementsPublished.Add(1);
    LogPublished(_logger, advertisement.ServiceName, advertisement.Generation, advertisement.Types.Count, advertisement.Namespaces.Count,
      advertisement.Complete);
  }

  /// <summary>
  /// The advertisement within the size cap: while over it, the namespace holding the most advertised types is
  /// advertised whole in their place, and the advertisement is marked incomplete (C10).
  /// </summary>
  internal ConsumerDirectoryAdvertisement FitToCap(ConsumerDirectoryAdvertisement advertisement) {
    var types = advertisement.Types.ToList();
    var namespaces = new SortedSet<string>(advertisement.Namespaces, StringComparer.Ordinal);
    var complete = true;
    while (_estimate(types, namespaces, advertisement.Applied) > _options.MaxAdvertisementBytes) {
      var largest = types.Select(t => KeepSetEnumerator.NamespaceOf(t))
        .Where(ns => ns is not null)
        .GroupBy(ns => ns!, StringComparer.Ordinal)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
        .FirstOrDefault();
      if (largest is null) {
        break;   // nothing left to coarsen: the advertisement goes as it is
      }
      namespaces.Add(largest.Key);
      types.RemoveAll(t => string.Equals(KeepSetEnumerator.NamespaceOf(t), largest.Key, StringComparison.Ordinal));
      complete = false;
    }
    if (complete) {
      return advertisement;
    }
    LogCoarsened(_logger, advertisement.ServiceName, _options.MaxAdvertisementBytes, namespaces.Count);
    return advertisement with { Types = types, Namespaces = [.. namespaces], Complete = false };
  }

  private static int _estimate(List<string> types, SortedSet<string> namespaces, IReadOnlyList<ConsumerDirectoryAck> applied) =>
    ADVERTISEMENT_OVERHEAD_BYTES
    + types.Sum(t => t.Length + BYTES_PER_LIST_ITEM)
    + namespaces.Sum(n => n.Length + BYTES_PER_LIST_ITEM)
    + applied.Sum(a => a.Service.Length + BYTES_PER_ACK);

  private void _onRegistrationsChanged() {
    lock (_gate) {
      _changePending = true;
    }
    _change.Set();
  }

  /// <summary>Waits out the change debounce. False when stopping.</summary>
  private async Task<bool> _debounceAsync(CancellationToken stoppingToken) {
    try {
      var debounce = Task.Delay(_options.ChangeDebounce, _time, stoppingToken);
      Debouncing?.Invoke();
      await debounce.ConfigureAwait(false);
      return true;
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      return false;
    }
  }

  private async Task _reloadAsync(CancellationToken cancellationToken) {
    try {
      await _directory.ReloadAsync(cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogReloadFailed(_logger, ex);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Addressed delivery is turned off (Whizbang:AddressedDelivery:Enabled): this service neither advertises nor stamps")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Addressed delivery: this instance of {Service} keeps {TypeCount} types and {NamespaceCount} namespaces (keep set {Fingerprint})")]
  static partial void LogKeepSetRegistered(ILogger logger, string service, int typeCount, int namespaceCount, string fingerprint);

  [LoggerMessage(EventId = 3, Level = LogLevel.Debug,
    Message = "Addressed delivery: advertised generation {Generation} of {Service} ({TypeCount} types, {NamespaceCount} namespaces, complete {Complete})")]
  static partial void LogPublished(ILogger logger, string service, long generation, int typeCount, int namespaceCount, bool complete);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Addressed delivery: the advertisement of {Service} exceeded {MaxBytes} bytes; {NamespaceCount} namespaces are advertised whole and the entry is marked incomplete, which over-delivers")]
  static partial void LogCoarsened(ILogger logger, string service, int maxBytes, int namespaceCount);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Addressed delivery: the directory cycle of {Service} failed; publishes stay on their current view and the next interval tries again")]
  static partial void LogCycleFailed(ILogger logger, Exception exception, string service);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Addressed delivery: automatic retirement removed {Services}, silent for more than {Days} days")]
  static partial void LogAutomaticallyRetired(ILogger logger, string services, int days);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Addressed delivery: reloading the consumer directory after a peer's signal failed; the next interval reloads it")]
  static partial void LogReloadFailed(ILogger logger, Exception exception);
}

/// <summary>Hands advertisements heard on the control topic to the consumer directory.</summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Addressing/ConsumerDirectoryWorkerTests.cs</tests>
internal sealed class ConsumerDirectoryControlHandler(ConsumerDirectory directory, ISignalBus signals) : IControlTopicMessageHandler {
  private readonly ConsumerDirectory _directory = directory ?? throw new ArgumentNullException(nameof(directory));
  private readonly ISignalBus _signals = signals ?? throw new ArgumentNullException(nameof(signals));

  public Type MessageType => typeof(ConsumerDirectoryAdvertisement);

  public async Task HandleAsync(object message, CancellationToken cancellationToken) {
    // A newer generation is in the database now: every instance of this service reloads it.
    if (await _directory.ReceiveAsync((ConsumerDirectoryAdvertisement)message, cancellationToken).ConfigureAwait(false)) {
      await _signals.PublishAsync(new ConsumerDirectoryChangedSignal(), cancellationToken: cancellationToken).ConfigureAwait(false);
    }
  }
}
