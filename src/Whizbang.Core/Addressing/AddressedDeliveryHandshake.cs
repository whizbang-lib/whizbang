// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Async;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Signals;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Addressing;

/// <summary>The protocol versions of addressed delivery's handshake (#2847), negotiated as #2615 negotiates rule versions.</summary>
/// <docs>messaging/addressed-delivery#mixed-releases</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs:Protocol_NegotiatesTheHighestCommonVersion_AndAMissingRangeReadsAsOneAsync</tests>
public static class AddressedDeliveryProtocol {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The oldest version this release speaks.</summary>
  public const int MIN = 1;

  /// <summary>The newest version this release speaks.</summary>
  public const int MAX = 2;

  /// <summary>From this level on, an instance says which version of a message it reads (#3375).</summary>
  internal const int SAYS_VERSIONS = 2;
#pragma warning restore CA1707

  /// <summary>The highest version both this release and a sender speaking <paramref name="min"/> to <paramref name="max"/>
  /// speak, or 0 when the ranges do not overlap. A missing range (both 0) reads as 1 to 1.</summary>
  /// <param name="min">The sender's oldest version.</param>
  /// <param name="max">The sender's newest version.</param>
  /// <returns>The version, or 0.</returns>
  public static int Negotiate(int min, int max) {
    if (min == 0 && max == 0) {
      (min, max) = (1, 1);
    }
    var high = Math.Min(max, MAX);
    return min > max || high < Math.Max(min, MIN) ? 0 : high;
  }
}

/// <summary>
/// The dedicated topic addressed delivery's handshake travels on (#2847, 2026-12-06): every service subscribes to it once,
/// with two fixed correlation rules (addressed to it, and broadcast), and no inbox rows or receptors are involved.
/// </summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedStampingTransportTests.cs:TheSubscription_IsTheServicesOwn_AndNamesItsRecipientForTheBrokerRulesAsync</tests>
public static class AddressedDeliveryControlTopic {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The topic's name.</summary>
  public const string NAME = "whizbang.addressed-delivery";
#pragma warning restore CA1707

  private static readonly Guid _streamNamespace = Guid.Parse("4b7e1d09-6f2a-4c83-a5d1-0e9f3b62c714");
  private static readonly JsonElement _true = JsonElement.Parse("true");

  /// <summary>The stream a service's handshake messages are published on: one per service, the session the broker orders
  /// them in.</summary>
  /// <param name="serviceName">The service.</param>
  /// <returns>Its stream id.</returns>
  public static Guid StreamFor(string serviceName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    return NameBasedGuid.V5(_streamNamespace, CommandInboxNaming.NormalizeServiceName(serviceName));
  }

  /// <summary>
  /// Where <paramref name="serviceName"/> subscribes: the topic, under the service's own subscription, naming the
  /// recipient its broker rules admit (<see cref="TransportSubscriptionBuilder.AddressedRecipientMetadataKey"/>).
  /// </summary>
  /// <param name="serviceName">The subscribing service.</param>
  /// <returns>The destination.</returns>
  public static TransportDestination SubscribeDestination(string serviceName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    return new TransportDestination(NAME, "#", new Dictionary<string, JsonElement> {
      ["SubscriberName"] = JsonElementHelper.FromString(serviceName),
      [TransportSubscriptionBuilder.AddressedRecipientMetadataKey] = JsonElementHelper.FromString(CommandInboxNaming.NormalizeServiceName(serviceName)),
    });
  }

  /// <summary>The handshake message types, by the name the wire carries.</summary>
  private static readonly FrozenDictionary<string, Type> _types = new[] {
    typeof(AddressedDeliveryHello), typeof(AddressedDeliveryHere), typeof(AddressedDeliveryKeepSet),
    typeof(AddressedDeliveryRetired), typeof(AddressedDeliveryRetirementApplied),
  }.ToFrozenDictionary(t => EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.Format(t)), StringComparer.Ordinal);

  /// <summary>The handshake type <paramref name="envelopeType"/> carries, or null when it names none.</summary>
  /// <param name="envelopeType">An envelope type name or a payload type name.</param>
  /// <returns>The payload type, or null.</returns>
  public static Type? PayloadTypeOf(string? envelopeType) =>
    string.IsNullOrWhiteSpace(envelopeType)
      ? null
      : _types.GetValueOrDefault(EventTypeMatchingHelper.NormalizeTypeName(EventTypeMatchingHelper.ExtractInnerPayloadTypeName(envelopeType)));

  /// <summary>Where <paramref name="message"/> is published: the topic, in its sender's session, addressed to its
  /// recipient (<c>whizbang.to.&lt;service&gt;</c>) or to every service (<c>whizbang.broadcast</c>).</summary>
  /// <param name="message">The message.</param>
  /// <returns>The destination.</returns>
  internal static TransportDestination PublishDestination(IAddressedDeliveryMessage message) {
    var destination = ControlPlaneDestination.For(NAME, StreamFor(message.Sender), message.GetType());
    var metadata = new Dictionary<string, JsonElement>(destination.Metadata!, StringComparer.Ordinal) {
      [AddressedDeliveryHeaders.MARKER] = _true,
      [message.Recipient is { } to ? AddressedDeliveryHeaders.RecipientFor(to) : AddressedDeliveryHeaders.BROADCAST] = _true,
    };
    return destination with { Metadata = metadata };
  }
}

/// <summary>What one fleet-wide retirement reached (#2847, D3).</summary>
/// <param name="ServiceName">The retired service.</param>
/// <param name="RetiredHere">Whether this service held an entry for it and removed it.</param>
/// <param name="Notified">How many other services this service's directory holds: the confirmations expected.</param>
/// <param name="Confirmed">The services that confirmed within the handshake timeout, in ordinal order.</param>
/// <docs>messaging/addressed-delivery#retiring-an-entry</docs>
public sealed record AddressedDeliveryRetirement(string ServiceName, bool RetiredHere, int Notified, IReadOnlyList<string> Confirmed);

/// <summary>The fleet side of addressed delivery (#2847): this service's keep-set hash, the drift net and retirement.</summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs</tests>
public interface IAddressedDeliveryFleet {
  /// <summary>This service's keep-set hash, once its set has been built; what its integrity checkpoints carry.</summary>
  string? OwnKeepSetHash { get; }

  /// <summary>
  /// Retires <paramref name="serviceName"/> everywhere: removes it here, tells every service, and waits up to the
  /// handshake timeout for each to confirm. Silence never removes an entry; this does.
  /// </summary>
  /// <param name="serviceName">The service gone for good.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it reached.</returns>
  Task<AddressedDeliveryRetirement> RetireAsync(string serviceName, CancellationToken cancellationToken);

  /// <summary>
  /// The drift net (C18): a peer's checkpoint carried <paramref name="keepSetHash"/>; when this service holds a different
  /// one (or none), it redoes the exchange with that peer, at most once per handshake timeout.
  /// </summary>
  /// <param name="serviceName">The peer.</param>
  /// <param name="keepSetHash">The hash its checkpoint carried; null from a release without it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task ObservePeerHashAsync(string serviceName, string? keepSetHash, CancellationToken cancellationToken);
}

/// <summary>Sends a handshake message.</summary>
internal interface IAddressedDeliverySender {
  /// <summary>Sends <paramref name="message"/> to its addressee, or to every service.</summary>
  Task SendAsync(IAddressedDeliveryMessage message, CancellationToken cancellationToken);
}

/// <summary>Publishes handshake messages on <see cref="AddressedDeliveryControlTopic.NAME"/> through the transport.</summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedStampingTransportTests.cs:TheSender_AddressesEachMessage_OnTheControlTopic_InItsSendersSessionAsync</tests>
internal sealed class AddressedDeliveryTransportSender(
    ITransport transport, IEnvelopeSerializer serializer, IServiceInstanceProvider instance, TimeProvider time) : IAddressedDeliverySender {
  public async Task SendAsync(IAddressedDeliveryMessage message, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(message);
    var envelope = new MessageEnvelope<IAddressedDeliveryMessage> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = message,
      Hops = [ControlPlaneHop.Create(message.GetType(), instance, time.GetUtcNow())],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    var serialized = serializer.SerializeEnvelope(envelope);
    // No lifetime: a hello waits in a stopped service's subscription and is answered when it returns.
    await transport.PublishAsync(serialized.JsonEnvelope, AddressedDeliveryControlTopic.PublishDestination(message), serialized.EnvelopeType,
      cancellationToken: cancellationToken).ConfigureAwait(false);
  }
}

/// <summary>Tells the instances of a service that its consumer directory changed in the database, so each reloads.</summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
[WireName("consumer-directory-changed")]
public readonly record struct ConsumerDirectoryChangedSignal : ISignal {
  /// <inheritdoc />
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;

  /// <inheritdoc />
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;
}

/// <summary>A service confirmed a retirement to whichever instance of this service the broker handed the confirmation;
/// the instance waiting on the retire call counts it.</summary>
/// <param name="RetirementId">The retirement.</param>
/// <param name="Service">The confirming service.</param>
/// <docs>messaging/addressed-delivery#retiring-an-entry</docs>
[WireName("addressed-retirement-confirmed")]
public readonly record struct AddressedRetirementConfirmedSignal(Guid RetirementId, string Service) : IPayloadSignal<AddressedRetirementConfirmedSignal> {
  /// <inheritdoc />
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;

  /// <inheritdoc />
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;

  /// <inheritdoc />
  public string Payload => RetirementId.ToString("N") + " " + Service;

  /// <inheritdoc />
  public static AddressedRetirementConfirmedSignal FromPayload(string payload) {
    ArgumentNullException.ThrowIfNull(payload);
    var space = payload.IndexOf(' ', StringComparison.Ordinal);
    return new AddressedRetirementConfirmedSignal(Guid.ParseExact(payload[..space], "N"), payload[(space + 1)..]);
  }
}

/// <summary>
/// One service's side of addressed delivery's handshake (#2847, 2026-12-06): builds and records the service's own set,
/// says hello, answers every message on the control topic, redoes an exchange the drift net asks for, and retires an
/// entry fleet-wide. Holds no timer of its own: <see cref="AddressedDeliveryWorker"/> drives it.
/// </summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs</tests>
internal sealed partial class AddressedDeliveryHandshake : IAddressedDeliveryFleet, IDisposable {
  // Bytes a set carries besides its lists: the envelope, the hop, the field names.
  private const int OVERHEAD_BYTES = 1024;
  private const int BYTES_PER_LIST_ITEM = 4;

  private readonly ConsumerDirectory _directory;
  private readonly IConsumerDirectoryStore _store;
  private readonly IAddressedDeliverySender _sender;
  private readonly IServiceInstanceProvider _instance;
  private readonly Func<KeepSet> _keepSet;
  private readonly ISignalBus _signals;
  private readonly AddressedDeliveryOptions _options;
  private readonly TimeProvider _time;
  private readonly AddressedDeliveryMetrics _metrics;
  private readonly ILogger _logger;
  private readonly string _self;
  private readonly int _integrityLevel;
  private readonly SemaphoreSlim _refreshGate = new(1, 1);
  private readonly ConcurrentDictionary<string, DateTimeOffset> _redoneAt = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<Guid, Retirement> _retirements = new();
  private readonly IDisposable _reloads;
  private readonly IDisposable _confirmations;
  private ServiceKeepSet? _own;
  private string? _registered;

  /// <summary>Creates the handshake.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A dependency-injection constructor: each parameter is a separate registered service the container supplies.")]
  public AddressedDeliveryHandshake(
      ConsumerDirectory directory, IConsumerDirectoryStore store, IAddressedDeliverySender sender, IServiceInstanceProvider instance,
      Func<KeepSet> keepSet, ISignalBus signals, IOptions<AddressedDeliveryOptions> options, TimeProvider time,
      AddressedDeliveryMetrics metrics, ILogger<AddressedDeliveryHandshake> logger, IntegrityCapabilityAnnouncement? integrity = null) {
    _directory = directory ?? throw new ArgumentNullException(nameof(directory));
    _store = store ?? throw new ArgumentNullException(nameof(store));
    _sender = sender ?? throw new ArgumentNullException(nameof(sender));
    _instance = instance ?? throw new ArgumentNullException(nameof(instance));
    _keepSet = keepSet ?? throw new ArgumentNullException(nameof(keepSet));
    _signals = signals ?? throw new ArgumentNullException(nameof(signals));
    _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    _time = time ?? throw new ArgumentNullException(nameof(time));
    _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    _self = CommandInboxNaming.NormalizeServiceName(instance.ServiceName);
    // #3067: what this service's driver can answer, announced in its hello and its replies.
    _integrityLevel = IntegrityCapability.LevelOf(integrity);
    _reloads = signals.Subscribe<ConsumerDirectoryChangedSignal>(_ => new ValueTask(_reloadAsync()));
    _confirmations = signals.Subscribe<AddressedRetirementConfirmedSignal>(signal => {
      _confirm(signal.RetirementId, signal.Service);
      return ValueTask.CompletedTask;
    });
  }

  /// <inheritdoc />
  public string? OwnKeepSetHash => Volatile.Read(ref _own)?.KeepSet.Fingerprint;

  /// <summary>Raised when a retire call has sent its notice and waits for the confirmations: from here, time that passes
  /// counts against the handshake timeout.</summary>
  public event Action RetirementWaiting = static () => { };

  /// <summary>
  /// Records what this instance keeps (when it changed), rebuilds the service's own set and records it as the service's
  /// own entry. When this rebuild moved the generation of a set peers already had, the new set is broadcast ("my types
  /// changed"); a service's first set travels by its hello instead.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The service's set.</returns>
  public async Task<ServiceKeepSet> RefreshOwnSetAsync(CancellationToken cancellationToken) {
    await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    ServiceKeepSet built;
    try {
      var set = _keepSet();
      if (!string.Equals(set.Fingerprint, _registered, StringComparison.Ordinal)) {
        await _store.RegisterInstanceKeepSetAsync(
          new InstanceKeepSet(_instance.InstanceId, _instance.ServiceName, set, AddressedDeliveryProtocol.MAX), cancellationToken).ConfigureAwait(false);
        _registered = set.Fingerprint;
        LogKeepSetRegistered(_logger, _instance.ServiceName, set.Types.Count, set.Namespaces.Count, set.Fingerprint);
      }
      built = await _store.BuildServiceKeepSetAsync(_instance.ServiceName, _options.ShrinkDwell, cancellationToken).ConfigureAwait(false);
      Volatile.Write(ref _own, built);
      var own = FitToCap(built);
      if (await _store.RecordEntryAsync(_entryOf(_instance.ServiceName, own, AddressedDeliveryProtocol.MAX), cancellationToken).ConfigureAwait(false)) {
        await _changedAsync(cancellationToken).ConfigureAwait(false);
      } else {
        // Nothing new for the other instances, but this one loads what its database holds (a start, a restart).
        await _directory.ReloadAsync(cancellationToken).ConfigureAwait(false);
      }
    } finally {
      _refreshGate.Release();
    }
    if (built.Changed && built.Generation > 1) {
      LogTypesChanged(_logger, _instance.ServiceName, built.Generation, built.KeepSet.Types.Count, built.KeepSet.Namespaces.Count);
      await _sendAsync(new AddressedDeliveryKeepSet { StreamId = _stream, Sender = _instance.ServiceName, KeepSet = FitToCap(built) },
        cancellationToken).ConfigureAwait(false);
    }
    return built;
  }

  /// <summary>Says hello: to every service (<paramref name="to"/> null, a start), or to one peer (redoing an exchange).
  /// Lists the hash held for each peer, so each sends its set only when that hash is stale.</summary>
  /// <param name="to">The peer, or null for every service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async Task AnnounceAsync(string? to, CancellationToken cancellationToken) {
    var own = await _ownAsync(cancellationToken).ConfigureAwait(false);
    await _sendAsync(new AddressedDeliveryHello {
      StreamId = _stream,
      Sender = _instance.ServiceName,
      Recipient = to,
      KeepSetHash = own.KeepSet.Fingerprint,
      Generation = own.Generation,
      Held = [.. _directory.Entries()
        .Where(e => e.Kind == ConsumerDirectoryKinds.CONSUMED && !_isSelf(e.ServiceName))
        .Select(e => new HeldKeepSetHash(e.ServiceName, e.KeepSetHash))],
    }, cancellationToken).ConfigureAwait(false);
    LogHello(_logger, _instance.ServiceName, to ?? "every service", own.KeepSet.Fingerprint);
  }

  /// <summary>Handles one message from the control topic: ignores one for another service, its own echo and one whose
  /// protocol range does not overlap; answers the rest.</summary>
  /// <param name="message">The message.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async Task HandleAsync(IAddressedDeliveryMessage message, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(message);
    if (_isSelf(message.Sender)) {
      _metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_OWN);
      return;
    }
    if (message.Recipient is { } to && !_isSelf(to)) {
      _metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_NOT_ADDRESSED);
      return;
    }
    var level = AddressedDeliveryProtocol.Negotiate(message.ProtocolMin, message.ProtocolMax);
    if (level == 0) {
      _metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_INCOMPATIBLE);
      LogIncompatible(_logger, message.Sender, message.ProtocolMin, message.ProtocolMax, AddressedDeliveryProtocol.MIN, AddressedDeliveryProtocol.MAX);
      return;
    }
    _metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_HANDLED);
    switch (message) {
      case AddressedDeliveryHello hello:
        await _onHelloAsync(hello, level, cancellationToken).ConfigureAwait(false);
        break;
      case AddressedDeliveryHere here:
        await _onHereAsync(here, level, cancellationToken).ConfigureAwait(false);
        break;
      case AddressedDeliveryKeepSet keepSet:
        await _onKeepSetAsync(keepSet, level, cancellationToken).ConfigureAwait(false);
        break;
      case AddressedDeliveryRetired retired:
        await _onRetiredAsync(retired, cancellationToken).ConfigureAwait(false);
        break;
      default:
        await _onRetirementAppliedAsync((AddressedDeliveryRetirementApplied)message, cancellationToken).ConfigureAwait(false);
        break;
    }
  }

  /// <inheritdoc />
  public async Task ObservePeerHashAsync(string serviceName, string? keepSetHash, CancellationToken cancellationToken) {
    if (string.IsNullOrEmpty(keepSetHash) || _isSelf(serviceName)
        || string.Equals(_directory.HashOf(serviceName), keepSetHash, StringComparison.Ordinal)) {
      return;
    }
    var held = _directory.HashOf(serviceName) ?? "none";
    try {
      if (await _redoAsync(serviceName, cancellationToken).ConfigureAwait(false)) {
        _metrics.CountDrift();
        LogDrift(_logger, serviceName, keepSetHash, held);
      }
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // The checkpoint that carried the hash goes on; the next one asks again once the throttle allows.
      LogRedoFailed(_logger, ex, serviceName);
    }
  }

  /// <inheritdoc />
  public async Task<AddressedDeliveryRetirement> RetireAsync(string serviceName, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    var retiredHere = await _store.RetireAsync(serviceName, cancellationToken).ConfigureAwait(false);
    if (retiredHere) {
      _metrics.EntriesRetired.Add(1);
      await _changedAsync(cancellationToken).ConfigureAwait(false);
    }
    var target = CommandInboxNaming.NormalizeServiceName(serviceName);
    var expected = _directory.Entries().Select(e => e.ServiceName)
      .Where(s => !_isSelf(s) && !string.Equals(CommandInboxNaming.NormalizeServiceName(s), target, StringComparison.Ordinal))
      .Distinct(StringComparer.Ordinal).Count();
    var retirement = new Retirement(expected);
    var id = (Guid)TrackedGuid.New();
    _retirements[id] = retirement;
    try {
      await _sendAsync(new AddressedDeliveryRetired { StreamId = _stream, Sender = _instance.ServiceName, RetirementId = id, ServiceName = serviceName },
        cancellationToken).ConfigureAwait(false);
      if (!retirement.All.Task.IsCompleted) {
        // Every confirmation, or the handshake timeout, whichever comes first.
        using var wakes = new WakeSet(_time, cancellationToken);
        _ = wakes.Add(retirement.All.Task);
        wakes.StartTimeout(_options.HandshakeTimeout);
        RetirementWaiting();
        if ((await wakes.WaitAsync().ConfigureAwait(false)).IsStopped) {
          cancellationToken.ThrowIfCancellationRequested();
        }
      }
    } finally {
      _ = _retirements.TryRemove(id, out _);
    }
    var confirmed = retirement.Confirmed();
    LogRetired(_logger, serviceName, retiredHere, confirmed.Count, expected);
    return new AddressedDeliveryRetirement(serviceName, retiredHere, expected, confirmed);
  }

  /// <summary>
  /// The set as it travels: while over <see cref="AddressedDeliveryOptions.MaxKeepSetBytes"/>, the namespace holding the
  /// most types is sent whole in their place and the set is marked incomplete (C10); its hash still names the set.
  /// </summary>
  internal AddressedKeepSet FitToCap(ServiceKeepSet set) {
    var types = set.KeepSet.Types.ToList();
    var namespaces = new SortedSet<string>(set.KeepSet.Namespaces, StringComparer.Ordinal);
    var complete = true;
    while (_estimate(types, namespaces) > _options.MaxKeepSetBytes) {
      var largest = types.Select(KeepSetEnumerator.NamespaceOf)
        .Where(ns => ns is not null)
        .GroupBy(ns => ns!, StringComparer.Ordinal)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
        .FirstOrDefault();
      if (largest is null) {
        break;   // nothing left to coarsen: the set goes as it is
      }
      namespaces.Add(largest.Key);
      types.RemoveAll(t => string.Equals(KeepSetEnumerator.NamespaceOf(t), largest.Key, StringComparison.Ordinal));
      complete = false;
    }
    if (!complete) {
      LogCoarsened(_logger, set.ServiceName, _options.MaxKeepSetBytes, namespaces.Count);
    }
    return new AddressedKeepSet {
      Hash = set.KeepSet.Fingerprint,
      Generation = set.Generation,
      Types = types,
      Namespaces = [.. namespaces],
      Complete = complete,
    };
  }

  /// <inheritdoc />
  public void Dispose() {
    _reloads.Dispose();
    _confirmations.Dispose();
    _refreshGate.Dispose();
  }

  private Guid _stream => AddressedDeliveryControlTopic.StreamFor(_instance.ServiceName);

  private async Task _onHelloAsync(AddressedDeliveryHello hello, int level, CancellationToken cancellationToken) {
    await _store.RecordIntegrityLevelAsync(hello.Sender, IntegrityCapability.Negotiate(hello.IntegrityLevel), cancellationToken).ConfigureAwait(false);
    var held = await _store.NoteHeardAsync(hello.Sender, ConsumerDirectoryKinds.CONSUMED, hello.KeepSetHash, level, cancellationToken).ConfigureAwait(false);
    if (held != HeldHashComparison.Unknown) {
      await _changedAsync(cancellationToken).ConfigureAwait(false);
    }
    var own = await _ownAsync(cancellationToken).ConfigureAwait(false);
    var heldForMe = hello.Held.FirstOrDefault(h => _isSelf(h.Service))?.Hash;
    await _sendAsync(new AddressedDeliveryHere {
      StreamId = _stream,
      Sender = _instance.ServiceName,
      Recipient = hello.Sender,
      KeepSetHash = own.KeepSet.Fingerprint,
      Generation = own.Generation,
      HeldHashOfYou = held == HeldHashComparison.Matches ? hello.KeepSetHash : null,
      KeepSet = string.Equals(heldForMe, own.KeepSet.Fingerprint, StringComparison.Ordinal) ? null : FitToCap(own),
      NeedsYourKeepSet = held != HeldHashComparison.Matches,
    }, cancellationToken).ConfigureAwait(false);
  }

  private async Task _onHereAsync(AddressedDeliveryHere here, int level, CancellationToken cancellationToken) {
    // #3067: a reply carries the sender's capability too, so a service that restarted learns it from the replies to its hello.
    await _store.RecordIntegrityLevelAsync(here.Sender, IntegrityCapability.Negotiate(here.IntegrityLevel), cancellationToken).ConfigureAwait(false);
    if (here.KeepSet is { } set) {
      await _recordAsync(here.Sender, set, level, cancellationToken).ConfigureAwait(false);
    } else {
      var held = await _store.NoteHeardAsync(here.Sender, ConsumerDirectoryKinds.CONSUMED, here.KeepSetHash, level, cancellationToken).ConfigureAwait(false);
      if (held == HeldHashComparison.Matches) {
        await _changedAsync(cancellationToken).ConfigureAwait(false);
      } else {
        _ = await _redoAsync(here.Sender, cancellationToken).ConfigureAwait(false);
      }
    }
    if (here.NeedsYourKeepSet) {
      var own = await _ownAsync(cancellationToken).ConfigureAwait(false);
      await _sendAsync(new AddressedDeliveryKeepSet { StreamId = _stream, Sender = _instance.ServiceName, Recipient = here.Sender, KeepSet = FitToCap(own) },
        cancellationToken).ConfigureAwait(false);
    }
  }

  private async Task _onKeepSetAsync(AddressedDeliveryKeepSet message, int level, CancellationToken cancellationToken) {
    await _recordAsync(message.Sender, message.KeepSet, level, cancellationToken).ConfigureAwait(false);
    var own = await _ownAsync(cancellationToken).ConfigureAwait(false);
    // The acknowledgment: the hash this service now holds for the sender.
    await _sendAsync(new AddressedDeliveryHere {
      StreamId = _stream,
      Sender = _instance.ServiceName,
      Recipient = message.Sender,
      KeepSetHash = own.KeepSet.Fingerprint,
      Generation = own.Generation,
      HeldHashOfYou = _directory.HashOf(message.Sender),
    }, cancellationToken).ConfigureAwait(false);
  }

  private async Task _onRetiredAsync(AddressedDeliveryRetired retired, CancellationToken cancellationToken) {
    var removed = !_isSelf(retired.ServiceName) && await _store.RetireAsync(retired.ServiceName, cancellationToken).ConfigureAwait(false);
    if (removed) {
      _metrics.EntriesRetired.Add(1);
      await _changedAsync(cancellationToken).ConfigureAwait(false);
      LogRetiredByPeer(_logger, retired.ServiceName, retired.Sender);
    }
    await _sendAsync(new AddressedDeliveryRetirementApplied {
      StreamId = _stream,
      Sender = _instance.ServiceName,
      Recipient = retired.Sender,
      RetirementId = retired.RetirementId,
      ServiceName = retired.ServiceName,
      Removed = removed,
    }, cancellationToken).ConfigureAwait(false);
  }

  private async Task _onRetirementAppliedAsync(AddressedDeliveryRetirementApplied applied, CancellationToken cancellationToken) {
    _confirm(applied.RetirementId, applied.Sender);
    // Another instance of this service may hold the retire call.
    await _signals.PublishAsync(new AddressedRetirementConfirmedSignal(applied.RetirementId, applied.Sender), cancellationToken: cancellationToken)
      .ConfigureAwait(false);
  }

  private void _confirm(Guid retirementId, string service) {
    if (_retirements.TryGetValue(retirementId, out var retirement)) {
      retirement.Add(service);
    }
  }

  private async Task _recordAsync(string service, AddressedKeepSet set, int level, CancellationToken cancellationToken) {
    var entry = new ConsumerDirectoryEntry(service, set.Kind, set.Generation, set.Hash, level, set.Types, set.Namespaces, set.Complete, TimeSpan.Zero);
    if (await _store.RecordEntryAsync(entry, cancellationToken).ConfigureAwait(false)) {
      LogStored(_logger, service, set.Generation, set.Types.Count, set.Namespaces.Count);
    }
    // Stored or refreshed: either way the entry was heard now.
    await _changedAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Asks <paramref name="service"/> to redo the exchange, unless this service asked within the timeout.</summary>
  private async Task<bool> _redoAsync(string service, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    var key = CommandInboxNaming.NormalizeServiceName(service);
    if (_redoneAt.TryGetValue(key, out var last) && now - last < _options.HandshakeTimeout) {
      return false;
    }
    _redoneAt[key] = now;
    await AnnounceAsync(service, cancellationToken).ConfigureAwait(false);
    return true;
  }

  private async Task<ServiceKeepSet> _ownAsync(CancellationToken cancellationToken) =>
    Volatile.Read(ref _own) ?? await RefreshOwnSetAsync(cancellationToken).ConfigureAwait(false);

  /// <summary>The database changed: this instance reloads, and every other instance is told to.</summary>
  private async Task _changedAsync(CancellationToken cancellationToken) {
    await _directory.ReloadAsync(cancellationToken).ConfigureAwait(false);
    await _signals.PublishAsync(new ConsumerDirectoryChangedSignal(), cancellationToken: cancellationToken).ConfigureAwait(false);
  }

  private async Task _reloadAsync() {
    try {
      await _directory.ReloadAsync(CancellationToken.None).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogReloadFailed(_logger, ex);
    }
  }

  private async Task _sendAsync(IAddressedDeliveryMessage message, CancellationToken cancellationToken) {
    var stamped = message switch {
      AddressedDeliveryHello m => (IAddressedDeliveryMessage)(m with { ProtocolMin = AddressedDeliveryProtocol.MIN, ProtocolMax = AddressedDeliveryProtocol.MAX, IntegrityLevel = _integrityLevel }),
      AddressedDeliveryHere m => m with { ProtocolMin = AddressedDeliveryProtocol.MIN, ProtocolMax = AddressedDeliveryProtocol.MAX, IntegrityLevel = _integrityLevel },
      AddressedDeliveryKeepSet m => m with { ProtocolMin = AddressedDeliveryProtocol.MIN, ProtocolMax = AddressedDeliveryProtocol.MAX },
      AddressedDeliveryRetired m => m with { ProtocolMin = AddressedDeliveryProtocol.MIN, ProtocolMax = AddressedDeliveryProtocol.MAX },
      _ => ((AddressedDeliveryRetirementApplied)message) with { ProtocolMin = AddressedDeliveryProtocol.MIN, ProtocolMax = AddressedDeliveryProtocol.MAX },
    };
    await _sender.SendAsync(stamped, cancellationToken).ConfigureAwait(false);
    _metrics.CountSent(stamped);
  }

  private bool _isSelf(string service) =>
    string.Equals(CommandInboxNaming.NormalizeServiceName(service), _self, StringComparison.Ordinal);

  private static ConsumerDirectoryEntry _entryOf(string service, AddressedKeepSet set, int level) =>
    new(service, set.Kind, set.Generation, set.Hash, level, set.Types, set.Namespaces, set.Complete, TimeSpan.Zero);

  private static int _estimate(List<string> types, SortedSet<string> namespaces) =>
    OVERHEAD_BYTES + types.Sum(t => t.Length + BYTES_PER_LIST_ITEM) + namespaces.Sum(n => n.Length + BYTES_PER_LIST_ITEM);

  /// <summary>One retire call's confirmations.</summary>
  private sealed class Retirement(int expected) {
    private readonly Lock _gate = new();
    private readonly SortedSet<string> _confirmed = new(StringComparer.Ordinal);

    public TaskCompletionSource All { get; } = _newAll(expected);

    public void Add(string service) {
      lock (_gate) {
        if (_confirmed.Add(service) && _confirmed.Count >= expected) {
          All.TrySetResult();
        }
      }
    }

    public IReadOnlyList<string> Confirmed() {
      lock (_gate) {
        return [.. _confirmed];
      }
    }

    private static TaskCompletionSource _newAll(int expected) {
      var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      if (expected == 0) {
        all.TrySetResult();
      }
      return all;
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Addressed delivery: this instance of {Service} keeps {TypeCount} types and {NamespaceCount} namespaces (keep set {Fingerprint})")]
  static partial void LogKeepSetRegistered(ILogger logger, string service, int typeCount, int namespaceCount, string fingerprint);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Addressed delivery: {Service} said hello to {To} with keep set {Hash}")]
  static partial void LogHello(ILogger logger, string service, string to, string hash);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Addressed delivery: {Service}'s types changed (generation {Generation}, {TypeCount} types, {NamespaceCount} namespaces); the new set goes to every service")]
  static partial void LogTypesChanged(ILogger logger, string service, long generation, int typeCount, int namespaceCount);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Addressed delivery: stored generation {Generation} of {Service}'s keep set ({TypeCount} types, {NamespaceCount} namespaces)")]
  static partial void LogStored(ILogger logger, string service, long generation, int typeCount, int namespaceCount);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Addressed delivery: ignored a handshake message from {Service}, which speaks protocol {Min} to {Max}; this release speaks {OwnMin} to {OwnMax}")]
  static partial void LogIncompatible(ILogger logger, string service, int min, int max, int ownMin, int ownMax);

  [LoggerMessage(EventId = 6, Level = LogLevel.Information,
    Message = "Addressed delivery: {Service}'s checkpoint carried keep set {Hash}, and this service holds {Held}; the exchange is redone")]
  static partial void LogDrift(ILogger logger, string service, string hash, string held);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Addressed delivery: the keep set of {Service} exceeded {MaxBytes} bytes; {NamespaceCount} namespaces are sent whole and the set is marked incomplete, which over-delivers")]
  static partial void LogCoarsened(ILogger logger, string service, int maxBytes, int namespaceCount);

  [LoggerMessage(EventId = 8, Level = LogLevel.Warning,
    Message = "Addressed delivery: retired {Service} (held here: {RetiredHere}); {Confirmed} of {Notified} services confirmed")]
  static partial void LogRetired(ILogger logger, string service, bool retiredHere, int confirmed, int notified);

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "Addressed delivery: {Service} was retired at {RetiredBy}'s request; it is no longer addressed until it says hello again")]
  static partial void LogRetiredByPeer(ILogger logger, string service, string retiredBy);

  [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
    Message = "Addressed delivery: redoing the exchange with {Service} failed; a later checkpoint asks again")]
  static partial void LogRedoFailed(ILogger logger, Exception exception, string service);

  [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
    Message = "Addressed delivery: reloading the consumer directory after a peer instance's signal failed; the next change reloads it")]
  static partial void LogReloadFailed(ILogger logger, Exception exception);
}
