// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Addressing;

/// <summary>Whether a publisher trusts its consumer directory enough to address what it publishes (#2847, C3).</summary>
/// <docs>messaging/addressed-delivery#when-a-publisher-trusts-its-directory</docs>
public enum ConsumerDirectoryState {
  /// <summary>Addressed delivery is turned off: nothing is stamped.</summary>
  Disabled,

  /// <summary>Not loaded from the store yet (first boot, a restored database): every publish is broadcast.</summary>
  Cold,

  /// <summary>Started recently, and not yet heard from every entry held at start (the replies to its hello): every
  /// publish is broadcast until they come or the handshake timeout passes.</summary>
  WarmingUp,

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
/// <param name="KeepSetHash">The hash of the set held.</param>
/// <param name="ProtocolLevel">The protocol version agreed with it.</param>
/// <param name="Complete">Whether its type list is complete.</param>
/// <param name="TypeCount">How many types it keeps.</param>
/// <param name="Namespaces">The namespaces it keeps whole.</param>
/// <param name="HeardAgo">How long ago it was last heard.</param>
/// <docs>messaging/addressed-delivery#who-would-receive-each-type</docs>
public sealed record AddressedDeliveryReportService(
  string ServiceName, long Generation, string KeepSetHash, int ProtocolLevel, bool Complete, int TypeCount, IReadOnlyList<string> Namespaces, TimeSpan HeardAgo);

/// <summary>One type in the report.</summary>
/// <param name="TypeName">The type, wire form.</param>
/// <param name="Recipients">The services it would be addressed to, in ordinal order.</param>
/// <docs>messaging/addressed-delivery#who-would-receive-each-type</docs>
public sealed record AddressedDeliveryReportType(string TypeName, IReadOnlyList<string> Recipients);

/// <summary>
/// The consumer directory as this service sees it (#2847): who consumes what, and whether that view can be trusted.
/// Retirement is fleet-wide (<see cref="IAddressedDeliveryFleet.RetireAsync"/>).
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

  /// <summary>Raised after the directory's contents change: a reload after a set was stored, an entry heard, a
  /// retirement.</summary>
  event Action? Changed;
}

/// <summary>
/// The publisher's in-memory consumer directory (#2847): one immutable snapshot of type and namespace recipients,
/// swapped whole on every change, so a publish reads it with no lock and no database call; stamps are cached per wire
/// type name in the snapshot, so a repeated type costs one dictionary lookup.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/ConsumerDirectoryTests.cs</tests>
internal sealed class ConsumerDirectory : IConsumerDirectory {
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
  private readonly IReadOnlyList<RenamedMessageType> _formerNames;
  private readonly AddressedDeliveryMetrics _metrics;
  private readonly DateTimeOffset _startedAt;
  private readonly Lock _gate = new();
  private readonly Dictionary<string, DateTimeOffset> _heardAt = new(StringComparer.Ordinal);
  private HashSet<string>? _heldAtStart;
  private Snapshot _snapshot = Snapshot.Empty;
  private bool _loaded;
  private bool _warm;

  /// <summary>Creates the directory.</summary>
  public ConsumerDirectory(
      IConsumerDirectoryStore store, IOptions<AddressedDeliveryOptions> options, TimeProvider timeProvider,
      IMessageTypeCatalog catalog, AddressedDeliveryMetrics metrics, ILogger<ConsumerDirectory> logger) {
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
    // Of this build's own messages alone: what it reads of others' under another name, it doesn't send.
    _formerNames = RenamedTypeAssociations.From(catalog, new MessageRepresentations());
    _metrics = metrics;
    _startedAt = timeProvider.GetUtcNow();
    FormerNameWriting.Follow(this);
    metrics.Observe(() => (Volatile.Read(ref _snapshot).Entries.Count, State));
  }

  /// <inheritdoc />
  public event Action? Changed;

  /// <inheritdoc />
  /// <remarks>Read on every publish, so it takes no lock once warm: warm-up, once over, stays over.</remarks>
  public ConsumerDirectoryState State {
    get {
      if (!_options.Enabled) {
        return ConsumerDirectoryState.Disabled;
      }
      if (!Volatile.Read(ref _loaded)) {
        return ConsumerDirectoryState.Cold;
      }
      return Volatile.Read(ref _warm) || _warmUpEnded(_time.GetUtcNow()) ? ConsumerDirectoryState.Settled : ConsumerDirectoryState.WarmingUp;
    }
  }

  /// <summary>Whether warm-up is over: the handshake timeout has passed since start, or every entry held at start (and
  /// still held) was heard since.</summary>
  /// <summary>
  /// Whether a service that reads what this one sends may be on an earlier version (#3375). True until the directory knows
  /// every one of them.
  /// </summary>
  internal bool MayAReaderBeBehind => State != ConsumerDirectoryState.Settled || Volatile.Read(ref _snapshot).IsAnyBehind;

  private bool _warmUpEnded(DateTimeOffset now) {
    lock (_gate) {
      var ended = now - _startedAt >= _options.HandshakeTimeout
        || _heldAtStart!.All(service => !_heardAt.TryGetValue(service, out var heard) || heard >= _startedAt);
      if (ended) {
        Volatile.Write(ref _warm, true);
      }
      return ended;
    }
  }

  /// <summary>Reloads every entry from the store (startup, and every change any instance of this service stored).</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async Task ReloadAsync(CancellationToken cancellationToken) {
    var entries = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
    var now = _time.GetUtcNow();
    lock (_gate) {
      var consumed = entries.Where(e => e.Kind == ConsumerDirectoryKinds.CONSUMED).ToList();
      _heldAtStart ??= [.. consumed.Select(e => e.ServiceName)];
      _heardAt.Clear();
      foreach (var entry in consumed) {
        _heardAt[entry.ServiceName] = now - entry.HeardAgo;
      }
      Volatile.Write(ref _snapshot, Snapshot.Build(entries, _formerNames));
      Volatile.Write(ref _loaded, true);
    }
    Changed?.Invoke();
  }

  /// <summary>Every entry held, as last loaded.</summary>
  /// <returns>The entries.</returns>
  public IReadOnlyList<ConsumerDirectoryEntry> Entries() => Volatile.Read(ref _snapshot).Entries;

  /// <summary>The hash of the set held for <paramref name="serviceName"/> (any form of its name), or null when none is
  /// held. An in-memory read: the drift net asks it for every checkpoint.</summary>
  /// <param name="serviceName">The service.</param>
  /// <returns>The hash, or null.</returns>
  public string? HashOf(string serviceName) =>
    Volatile.Read(ref _snapshot).Hashes.GetValueOrDefault(CommandInboxNaming.NormalizeServiceName(serviceName));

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
        e.ServiceName, e.Generation, e.KeepSetHash, e.ProtocolLevel, e.Complete, e.Types.Count, e.Namespaces, e.HeardAgo))],
      [.. types.Select(t => new AddressedDeliveryReportType(t, snapshot.Recipients(t)))]);
  }

  /// <summary>One immutable view of the entries: recipients by type and by namespace, and the per-type stamp cache.</summary>
  private sealed class Snapshot {
    public static readonly Snapshot Empty = Build([], []);

    private Snapshot(
        IReadOnlyList<ConsumerDirectoryEntry> entries, Dictionary<string, SortedSet<string>> typeRecipients,
        Dictionary<string, SortedSet<string>> namespaceRecipients) {
      Entries = entries;
      TypeRecipients = typeRecipients;
      _namespaceRecipients = namespaceRecipients;
    }

    private readonly Dictionary<string, SortedSet<string>> _namespaceRecipients;

    public IReadOnlyList<ConsumerDirectoryEntry> Entries { get; }

    /// <summary>Whether a service here may read an earlier version of something than this build sends.</summary>
    public bool IsAnyBehind { get; private init; }

    public Dictionary<string, string> Hashes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, SortedSet<string>> TypeRecipients { get; }

    public ConcurrentDictionary<string, AddressedStamp> Cache { get; } = new(StringComparer.Ordinal);

    public static Snapshot Build(IReadOnlyList<ConsumerDirectoryEntry> entries, IReadOnlyList<RenamedMessageType> formerNames) {
      var byType = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
      var byNamespace = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
      // Only what a service consumes addresses it; what it authors (#2059) never does.
      foreach (var entry in entries.Where(e => e.Kind == ConsumerDirectoryKinds.CONSUMED)) {
        foreach (var type in entry.Types) {
          _add(byType, EventTypeMatchingHelper.NormalizeTypeName(type), entry.ServiceName);
        }
        foreach (var ns in entry.Namespaces) {
          _add(byNamespace, ns.ToLowerInvariant(), entry.ServiceName);
        }
      }
      // #3375: a service not deployed since a message was renamed lists the name it had, and recognizes the new one by its key.
      foreach (var (service, type) in formerNames.SelectMany(type => type.FormerNames
          .SelectMany(former => _recipients(former, byType, byNamespace)).Select(service => (service, type.CurrentName))).ToList()) {
        _add(byType, type, service);
      }
      // Here and not per message: what a service reads changes when it is deployed.
      var snapshot = new Snapshot(entries, byType, byNamespace) {
        IsAnyBehind = ReaderVersions.IsAnyBehind(entries, MessageContracts.Registered.PastTheFirst, formerNames),
      };
      foreach (var entry in entries.Where(e => e.Kind == ConsumerDirectoryKinds.CONSUMED)) {
        snapshot.Hashes[CommandInboxNaming.NormalizeServiceName(entry.ServiceName)] = entry.KeepSetHash;
      }
      return snapshot;
    }

    public IReadOnlyList<string> Recipients(string payloadTypeName) => [.. _recipients(payloadTypeName, TypeRecipients, _namespaceRecipients)];

    private static SortedSet<string> _recipients(
        string payloadTypeName, Dictionary<string, SortedSet<string>> types, Dictionary<string, SortedSet<string>> namespaces) {
      var recipients = new SortedSet<string>(StringComparer.Ordinal);
      if (types.TryGetValue(payloadTypeName, out var byType)) {
        recipients.UnionWith(byType);
      }
      if (KeepSetEnumerator.NamespaceOf(payloadTypeName) is { } ns && namespaces.TryGetValue(ns, out var byNamespace)) {
        recipients.UnionWith(byNamespace);
      }
      return recipients;
    }

    private static void _add(Dictionary<string, SortedSet<string>> map, string key, string service) {
      if (!map.TryGetValue(key, out var services)) {
        services = new SortedSet<string>(StringComparer.Ordinal);
        map[key] = services;
      }
      services.Add(service);
    }
  }
}
