// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Addressing;

/// <summary>Whether a publisher trusts its consumer directory enough to address what it publishes (#2847, C3).</summary>
/// <docs>messaging/addressed-delivery#when-a-publisher-trusts-its-directory</docs>
public enum ConsumerDirectoryState {
  /// <summary>Addressed delivery is turned off: nothing is stamped.</summary>
  Disabled,

  /// <summary>Not loaded from the store yet (first boot, a restored database): every publish is broadcast.</summary>
  Cold,

  /// <summary>Started recently, and not yet heard from every entry live at start: every publish is broadcast.</summary>
  WarmingUp,

  /// <summary>No advertisement heard within the freshness window (the control subscription may be stalled): every
  /// publish is broadcast.</summary>
  Stalled,

  /// <summary>Publishes are addressed to the services the directory names.</summary>
  Settled,
}

/// <summary>Why a published message was stamped as it was.</summary>
/// <docs>messaging/addressed-delivery#what-a-publisher-stamps</docs>
public enum AddressedStampReason {
  /// <summary>Addressed to the recipients a settled directory names (possibly none).</summary>
  Addressed,

  /// <summary>Broadcast: the directory was cold.</summary>
  Cold,

  /// <summary>Broadcast: the directory was warming up.</summary>
  WarmingUp,

  /// <summary>Broadcast: the directory was stalled.</summary>
  Stalled,

  /// <summary>Broadcast: framework traffic reaches every service.</summary>
  Framework,

  /// <summary>Broadcast: the message's type could not be read (no type, or a body-offload claim).</summary>
  UnknownType,

  /// <summary>Not stamped: addressed delivery is turned off.</summary>
  Disabled,
}

/// <summary>The stamps for one message: the properties to add (null when nothing is stamped) and why.</summary>
/// <param name="Properties">The properties, each a boolean true.</param>
/// <param name="Reason">Why.</param>
internal readonly record struct AddressedStamp(IReadOnlyDictionary<string, JsonElement>? Properties, AddressedStampReason Reason);

/// <summary>The "who would receive each type" report (#2847).</summary>
/// <param name="State">Whether the directory is settled.</param>
/// <param name="Services">Every entry the directory holds.</param>
/// <param name="Types">Every type the directory or this service's catalog names, with the services Addressed delivery
/// would deliver it to.</param>
/// <docs>messaging/addressed-delivery#who-would-receive-each-type</docs>
public sealed record AddressedDeliveryReport(
  ConsumerDirectoryState State,
  IReadOnlyList<AddressedDeliveryReportService> Services,
  IReadOnlyList<AddressedDeliveryReportType> Types);

/// <summary>One directory entry in the report.</summary>
/// <param name="ServiceName">The service.</param>
/// <param name="Generation">The generation held.</param>
/// <param name="ProtocolLevel">Its protocol level.</param>
/// <param name="Complete">Whether its type list is complete.</param>
/// <param name="TypeCount">How many types it keeps.</param>
/// <param name="Namespaces">The namespaces it keeps whole.</param>
/// <param name="HeardAgo">How long ago it was last heard.</param>
/// <docs>messaging/addressed-delivery#who-would-receive-each-type</docs>
public sealed record AddressedDeliveryReportService(
  string ServiceName, long Generation, int ProtocolLevel, bool Complete, int TypeCount, IReadOnlyList<string> Namespaces, TimeSpan HeardAgo);

/// <summary>One type in the report.</summary>
/// <param name="TypeName">The type, wire form.</param>
/// <param name="Recipients">The services it would be addressed to, in ordinal order.</param>
/// <docs>messaging/addressed-delivery#who-would-receive-each-type</docs>
public sealed record AddressedDeliveryReportType(string TypeName, IReadOnlyList<string> Recipients);

/// <summary>
/// The consumer directory as this service sees it (#2847): who consumes what, whether that view can be trusted, and
/// the operator's retirement of a service gone for good.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/ConsumerDirectoryTests.cs</tests>
public interface IConsumerDirectory {
  /// <summary>Whether publishes are addressed now, or broadcast and why.</summary>
  ConsumerDirectoryState State { get; }

  /// <summary>The services a message of <paramref name="payloadTypeName"/> would be addressed to, whatever the state.</summary>
  /// <param name="payloadTypeName">The payload type, wire form (an envelope-wrapped name is unwrapped).</param>
  /// <returns>The services, in ordinal order.</returns>
  IReadOnlyList<string> RecipientsOf(string payloadTypeName);

  /// <summary>The "who would receive each type" report.</summary>
  /// <returns>The report.</returns>
  AddressedDeliveryReport Report();

  /// <summary>Retires a service's entry in this service's directory (D3: an operator decides a service is gone).</summary>
  /// <param name="serviceName">The service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when there was an entry.</returns>
  Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken);

  /// <summary>Raised after the directory's contents change: a newer generation heard, a reload, a retirement.</summary>
  event Action? Changed;
}

/// <summary>
/// The publisher's in-memory consumer directory (#2847): one immutable snapshot of type and namespace recipients,
/// swapped whole on every change, so a publish reads it with no lock and no database call; stamps are cached per wire
/// type name in the snapshot, so a repeated type costs one dictionary lookup.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/ConsumerDirectoryTests.cs</tests>
internal sealed partial class ConsumerDirectory : IConsumerDirectory {
  // Bounded for the reason the discard throttle is: a pathological type string must not turn the cache into a leak.
  private const int MAX_CACHED_TYPES = 4096;

  private static readonly JsonElement _true = JsonElement.Parse("true");
  private static readonly FrozenDictionary<string, JsonElement> _broadcast = new Dictionary<string, JsonElement> {
    [AddressedDeliveryHeaders.MARKER] = _true,
    [AddressedDeliveryHeaders.BROADCAST] = _true,
  }.ToFrozenDictionary(StringComparer.Ordinal);

  private readonly IConsumerDirectoryStore _store;
  private readonly AddressedDeliveryOptions _options;
  private readonly TimeProvider _time;
  private readonly IMessageTypeCatalog _catalog;
  private readonly AddressedDeliveryMetrics _metrics;
  private readonly ILogger _logger;
  private readonly Whizbang.Core.Signals.ISignalBus _signals;
  private readonly DateTimeOffset _startedAt;
  private readonly Lock _gate = new();
  private readonly Dictionary<string, DateTimeOffset> _heardAt = new(StringComparer.Ordinal);
  private HashSet<string>? _liveAtStart;
  private Snapshot _snapshot = Snapshot.Empty;
  private bool _loaded;
  private bool _warm;
  private long _latestHeardTicks;

  /// <summary>Creates the directory.</summary>
  public ConsumerDirectory(
      IConsumerDirectoryStore store, IOptions<AddressedDeliveryOptions> options, TimeProvider timeProvider,
      IMessageTypeCatalog catalog, AddressedDeliveryMetrics metrics, ILogger<ConsumerDirectory> logger,
      Whizbang.Core.Signals.ISignalBus? signals = null) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(catalog);
    ArgumentNullException.ThrowIfNull(metrics);
    ArgumentNullException.ThrowIfNull(logger);
    _store = store;
    _options = options.Value;
    _time = timeProvider;
    _catalog = catalog;
    _metrics = metrics;
    _logger = logger;
    _signals = signals ?? Whizbang.Core.Signals.NullSignalBus.Instance;
    _startedAt = timeProvider.GetUtcNow();
    metrics.Observe(() => (Volatile.Read(ref _snapshot).Entries.Count, State));
  }

  /// <inheritdoc />
  public event Action? Changed;

  /// <inheritdoc />
  /// <remarks>Read on every publish, so it takes no lock once warm: the latest heard time is one field, and warm-up,
  /// once over, stays over.</remarks>
  public ConsumerDirectoryState State {
    get {
      if (!_options.Enabled) {
        return ConsumerDirectoryState.Disabled;
      }
      if (!Volatile.Read(ref _loaded)) {
        return ConsumerDirectoryState.Cold;
      }
      var now = _time.GetUtcNow();
      var latest = Interlocked.Read(ref _latestHeardTicks);
      if (latest == 0 || now.UtcTicks - latest >= _options.Freshness.Ticks) {
        return ConsumerDirectoryState.Stalled;
      }
      return Volatile.Read(ref _warm) || _warmUpEnded(now) ? ConsumerDirectoryState.Settled : ConsumerDirectoryState.WarmingUp;
    }
  }

  /// <summary>Whether warm-up is over: Freshness has passed since start, or every entry live at start was heard since.</summary>
  private bool _warmUpEnded(DateTimeOffset now) {
    lock (_gate) {
      var ended = now - _startedAt >= _options.Freshness
        || _liveAtStart!.All(service => _heardAt.TryGetValue(service, out var heard) && heard >= _startedAt);
      if (ended) {
        Volatile.Write(ref _warm, true);
      }
      return ended;
    }
  }

  /// <summary>Notes that <paramref name="service"/> was heard at <paramref name="heard"/>; the caller holds the gate.</summary>
  private void _noteHeard(string service, DateTimeOffset heard) {
    if (!_heardAt.TryGetValue(service, out var known) || heard > known) {
      _heardAt[service] = heard;
    }
    if (heard.UtcTicks > Interlocked.Read(ref _latestHeardTicks)) {
      Interlocked.Exchange(ref _latestHeardTicks, heard.UtcTicks);
    }
  }

  /// <summary>Reloads every entry from the store (startup, a peer's signal, the periodic refresh).</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async Task ReloadAsync(CancellationToken cancellationToken) {
    var entries = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
    var now = _time.GetUtcNow();
    lock (_gate) {
      _liveAtStart ??= [.. entries.Where(e => e.HeardAgo < _options.Freshness).Select(e => e.ServiceName)];
      foreach (var entry in entries) {
        _noteHeard(entry.ServiceName, now - entry.HeardAgo);
      }
      foreach (var gone in _heardAt.Keys.Except(entries.Select(e => e.ServiceName), StringComparer.Ordinal).ToList()) {
        _heardAt.Remove(gone);
      }
      Volatile.Write(ref _snapshot, Snapshot.Build(entries));
      Volatile.Write(ref _loaded, true);
    }
    Changed?.Invoke();
  }

  /// <summary>
  /// Records a heard advertisement: stores it when its generation is newer than the one held (the store decides, so
  /// a late duplicate or an older generation never replaces a newer one, C11) and notes that the service was heard.
  /// </summary>
  /// <param name="advertisement">The advertisement.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when it was stored as a newer generation.</returns>
  public async Task<bool> ReceiveAsync(ConsumerDirectoryAdvertisement advertisement, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(advertisement);
    var stored = await _store.RecordAdvertisementAsync(advertisement, cancellationToken).ConfigureAwait(false);
    lock (_gate) {
      _noteHeard(advertisement.ServiceName, _time.GetUtcNow());
    }
    _metrics.AdvertisementsReceived.Add(1, new KeyValuePair<string, object?>(AddressedDeliveryMetrics.OUTCOME_TAG, stored ? "applied" : "stale"));
    if (stored) {
      LogApplied(_logger, advertisement.ServiceName, advertisement.Generation, advertisement.Types.Count, advertisement.Namespaces.Count);
      await ReloadAsync(cancellationToken).ConfigureAwait(false);
    }
    return stored;
  }

  /// <inheritdoc />
  public async Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    var retired = await _store.RetireAsync(serviceName, cancellationToken).ConfigureAwait(false);
    if (retired) {
      _metrics.EntriesRetired.Add(1);
      LogRetired(_logger, serviceName);
      await ReloadAsync(cancellationToken).ConfigureAwait(false);
      // The entry is gone from the database: every instance of this service reloads.
      await _signals.PublishAsync(new ConsumerDirectoryChangedSignal(), cancellationToken: cancellationToken).ConfigureAwait(false);
    }
    return retired;
  }

  /// <summary>Every entry's generation as held: the acknowledgments this service's next advertisement carries.</summary>
  /// <returns>The acknowledgments, in service order.</returns>
  public IReadOnlyList<ConsumerDirectoryAck> Applied() =>
    [.. Volatile.Read(ref _snapshot).Entries.Select(e => new ConsumerDirectoryAck(e.ServiceName, e.Generation)).OrderBy(a => a.Service, StringComparer.Ordinal)];

  /// <inheritdoc />
  public IReadOnlyList<string> RecipientsOf(string payloadTypeName) {
    ArgumentNullException.ThrowIfNull(payloadTypeName);
    return Volatile.Read(ref _snapshot).Recipients(_payloadName(payloadTypeName));
  }

  /// <summary>
  /// The stamps for one message: the recipients when the directory is settled; the broadcast flag when it is not, or
  /// the message is framework traffic, or its type cannot be read. The hot path: an in-memory lookup, cached per wire
  /// type name.
  /// </summary>
  /// <param name="envelopeType">The envelope type the transport carries, when the caller has it.</param>
  /// <param name="envelope">The envelope, whose payload names the type when no envelope type is given.</param>
  /// <returns>The stamps.</returns>
  internal AddressedStamp Stamp(string? envelopeType, IMessageEnvelope? envelope) {
    var state = State;
    var stamp = state switch {
      ConsumerDirectoryState.Disabled => new AddressedStamp(null, AddressedStampReason.Disabled),
      ConsumerDirectoryState.Cold => new AddressedStamp(_broadcast, AddressedStampReason.Cold),
      ConsumerDirectoryState.WarmingUp => new AddressedStamp(_broadcast, AddressedStampReason.WarmingUp),
      ConsumerDirectoryState.Stalled => new AddressedStamp(_broadcast, AddressedStampReason.Stalled),
      _ => _settledStamp(envelopeType ?? _payloadTypeOf(envelope)),
    };
    _metrics.CountStamped(stamp.Reason);
    return stamp;
  }

  private AddressedStamp _settledStamp(string? typeName) {
    if (string.IsNullOrWhiteSpace(typeName) || EnvelopeTypeNameHelper.IsBodyClaimEnvelope(typeName)
        || typeName.Contains(nameof(Whizbang.Core.Offloads.BodyClaimEnvelopePayload), StringComparison.Ordinal)) {
      return new AddressedStamp(_broadcast, AddressedStampReason.UnknownType);
    }
    var snapshot = Volatile.Read(ref _snapshot);
    if (snapshot.Cache.TryGetValue(typeName, out var cached)) {
      return cached;
    }
    var payload = _payloadName(typeName);
    var stamp = ReceiveConsumerGate.IsFrameworkMessage(EnvelopeTypeNameHelper.Format(payload))
      ? new AddressedStamp(_broadcast, AddressedStampReason.Framework)
      : new AddressedStamp(_addressed(snapshot.Recipients(payload)), AddressedStampReason.Addressed);
    if (snapshot.Cache.Count < MAX_CACHED_TYPES) {
      snapshot.Cache[typeName] = stamp;
    }
    return stamp;
  }

  private static FrozenDictionary<string, JsonElement> _addressed(IReadOnlyList<string> recipients) {
    var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [AddressedDeliveryHeaders.MARKER] = _true };
    foreach (var recipient in recipients) {
      properties[AddressedDeliveryHeaders.RecipientFor(recipient)] = _true;
    }
    return properties.ToFrozenDictionary(StringComparer.Ordinal);
  }

  private static string? _payloadTypeOf(IMessageEnvelope? envelope) =>
    envelope?.Payload is { } payload and not JsonElement ? TypeNameFormatter.Format(payload.GetType()) : null;

  private static string _payloadName(string typeName) =>
    EventTypeMatchingHelper.NormalizeTypeName(EnvelopeTypeNameHelper.ExtractInnerTypeName(typeName) ?? typeName);

  /// <inheritdoc />
  public AddressedDeliveryReport Report() {
    var snapshot = Volatile.Read(ref _snapshot);
    var types = new SortedSet<string>(snapshot.TypeRecipients.Keys, StringComparer.Ordinal);
    foreach (var entry in _catalog.GetAll()) {
      types.Add(TypeNameFormatter.Format(entry.Type));
    }
    return new AddressedDeliveryReport(
      State,
      [.. snapshot.Entries.OrderBy(e => e.ServiceName, StringComparer.Ordinal).Select(e => new AddressedDeliveryReportService(
        e.ServiceName, e.Generation, e.ProtocolLevel, e.Complete, e.Types.Count, e.Namespaces, e.HeardAgo))],
      [.. types.Select(t => new AddressedDeliveryReportType(t, snapshot.Recipients(t)))]);
  }

  /// <summary>One immutable view of the entries: recipients by type and by namespace, and the per-type stamp cache.</summary>
  private sealed class Snapshot {
    public static readonly Snapshot Empty = Build([]);

    private Snapshot(
        IReadOnlyList<ConsumerDirectoryEntry> entries, Dictionary<string, SortedSet<string>> typeRecipients,
        Dictionary<string, SortedSet<string>> namespaceRecipients) {
      Entries = entries;
      TypeRecipients = typeRecipients;
      _namespaceRecipients = namespaceRecipients;
    }

    private readonly Dictionary<string, SortedSet<string>> _namespaceRecipients;

    public IReadOnlyList<ConsumerDirectoryEntry> Entries { get; }

    public Dictionary<string, SortedSet<string>> TypeRecipients { get; }

    public ConcurrentDictionary<string, AddressedStamp> Cache { get; } = new(StringComparer.Ordinal);

    public static Snapshot Build(IReadOnlyList<ConsumerDirectoryEntry> entries) {
      var byType = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
      var byNamespace = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
      foreach (var entry in entries) {
        foreach (var type in entry.Types) {
          _add(byType, EventTypeMatchingHelper.NormalizeTypeName(type), entry.ServiceName);
        }
        foreach (var ns in entry.Namespaces) {
          _add(byNamespace, ns.ToLowerInvariant(), entry.ServiceName);
        }
      }
      return new Snapshot(entries, byType, byNamespace);
    }

    public IReadOnlyList<string> Recipients(string payloadTypeName) {
      var recipients = new SortedSet<string>(StringComparer.Ordinal);
      if (TypeRecipients.TryGetValue(payloadTypeName, out var byType)) {
        recipients.UnionWith(byType);
      }
      if (KeepSetEnumerator.NamespaceOf(payloadTypeName) is { } ns && _namespaceRecipients.TryGetValue(ns, out var byNamespace)) {
        recipients.UnionWith(byNamespace);
      }
      return [.. recipients];
    }

    private static void _add(Dictionary<string, SortedSet<string>> map, string key, string service) {
      if (!map.TryGetValue(key, out var services)) {
        services = new SortedSet<string>(StringComparer.Ordinal);
        map[key] = services;
      }
      services.Add(service);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Addressed delivery: applied generation {Generation} of service {Service}'s directory entry ({TypeCount} types, {NamespaceCount} namespaces)")]
  static partial void LogApplied(ILogger logger, string service, long generation, int typeCount, int namespaceCount);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Addressed delivery: service {Service}'s directory entry was retired; it is no longer addressed until it advertises again")]
  static partial void LogRetired(ILogger logger, string service);
}
