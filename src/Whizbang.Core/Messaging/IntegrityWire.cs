// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3215: where a directed stream-integrity control message goes: the addressee's name (the envelope's Target; null for a
/// broadcast), the topic it reads, and the session key (null: each message's own id).
/// </summary>
/// <param name="Target">The addressee's logical name, or null for a broadcast.</param>
/// <param name="Address">The topic the addressee reads.</param>
/// <param name="SessionStreamId">The session key; null keys each message, and each part of a split one, by its own id.</param>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
public readonly record struct IntegrityWireAddress(string? Target, string Address, Guid? SessionStreamId);

/// <summary>#3215: what one send on the integrity wire did.</summary>
/// <param name="Parts">The messages handed to the transport: one, or more when the message was split to fit.</param>
/// <param name="Oversized">The parts that could not be made to fit and were not sent.</param>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
public readonly record struct IntegrityWireSent(int Parts, int Oversized);

/// <summary>
/// #3215: the one way the stream-integrity loop puts a directed control message on the transport (a manifest ask or
/// answer, an origin-position ask or answer, a redelivery request). Every message is measured serialized, as the transport
/// receives it, against the transport's limit (<see cref="ITransport.MaxMessageSizeBytes"/> less
/// <see cref="StreamIntegrityOptions.ControlMessageHeadroomBytes"/>). One that does not fit is split, as its type allows
/// (<see cref="IntegrityWireRules"/>), into parts that each fit and that the addressee reads correctly one by one, on any
/// release. A part that still cannot fit is not sent: it is logged, and the service's
/// <see cref="IntegrityHealthFacts.OVERSIZED_INTEGRITY_MESSAGES"/> health fact counts it until a later message of its
/// kind to the same addressee fits, instead of the transport refusing it, the integrity delivery drain retrying it and
/// dropping it.
/// </summary>
/// <remarks>
/// A transport with no limit (<see cref="ITransport.MaxMessageSizeBytes"/> null) is sent every message as it is, measured
/// never. The destination is built here, stamped with the integrity time to live
/// (<see cref="IntegrityControlDestination"/>); the analyzer bans building it anywhere else, so no integrity message can
/// bypass the bound.
/// The constructor creates the wire over a transport and serializer. Every parameter is required, so a wire built by hand
/// cannot silently lose this instance's identity or its log; a host resolves them all through <see cref="From"/>. The
/// health tracker and the store are the two that may be absent, and are passed as null explicitly: the store comes from a
/// storage driver, and a host without one has nowhere to record the fact.
/// </remarks>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityWireTests.cs</tests>
/// <param name="transport">The transport every part is published on.</param>
/// <param name="serializer">The envelope serializer the transport's input comes from.</param>
/// <param name="options">The stream-integrity options (time to live, headroom).</param>
/// <param name="instanceProvider">This instance, for the message's creation hop
/// (<see cref="UnknownServiceInstanceProvider.Instance"/> for a host with no identity).</param>
/// <param name="clock">The clock for the creation hop and the health fact.</param>
/// <param name="health">What counts the messages that could not be made to fit; null records no health fact.</param>
/// <param name="coordinator">The store the health fact is recorded in; null (a host with no storage driver) records none.</param>
/// <param name="logger">The log a part that cannot fit is reported on.</param>
[method: System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "The wire's collaborators, all required; hosts resolve them through From(services).")]
public sealed partial class IntegrityWire(ITransport transport, IEnvelopeSerializer serializer, StreamIntegrityOptions options,
    IServiceInstanceProvider instanceProvider, TimeProvider clock, IntegrityWireHealth? health, IWorkCoordinator? coordinator,
    ILogger logger) {
  private readonly ITransport _transport = ArgumentGuard.NotNull(transport);
  private readonly IEnvelopeSerializer _serializer = ArgumentGuard.NotNull(serializer);
  private readonly StreamIntegrityOptions _options = ArgumentGuard.NotNull(options);
  private readonly IServiceInstanceProvider _instanceProvider = ArgumentGuard.NotNull(instanceProvider);
  private readonly TimeProvider _clock = ArgumentGuard.NotNull(clock);
  private readonly IntegrityWireHealth? _health = health;
  private readonly IWorkCoordinator? _coordinator = coordinator;
  private readonly ILogger _logger = ArgumentGuard.NotNull(logger);
  private readonly JsonSerializerOptions _json = JsonContextRegistry.WithCompleteChain(null);

  /// <summary>
  /// The wire for a scope's services: the given transport and serializer, with this instance, the clock, the health
  /// tracker, the store and the log resolved from <paramref name="services"/>. AddWhizbang, the worker pipeline and the
  /// storage drivers register the instance identity, logging and the health tracker (TryAdd); a container without them
  /// gets <see cref="UnknownServiceInstanceProvider.Instance"/>, the system clock, a discarding log, and no health fact.
  /// </summary>
  /// <param name="services">The scope's services.</param>
  /// <param name="transport">The transport.</param>
  /// <param name="serializer">The envelope serializer.</param>
  /// <param name="options">The stream-integrity options.</param>
  /// <param name="clock">The sender's own clock, when it keeps one; null resolves it from <paramref name="services"/>.</param>
  /// <returns>The wire.</returns>
  public static IntegrityWire From(
      IServiceProvider services, ITransport transport, IEnvelopeSerializer serializer, StreamIntegrityOptions options,
      TimeProvider? clock = null) {
    ArgumentNullException.ThrowIfNull(services);
    return new IntegrityWire(transport, serializer, options,
      services.GetService<IServiceInstanceProvider>() ?? UnknownServiceInstanceProvider.Instance,
      clock ?? services.GetService<TimeProvider>() ?? TimeProvider.System,
      services.GetService<IntegrityWireHealth>(), services.GetService<IWorkCoordinator>(),
      services.GetLoggerOrNullLogger<IntegrityWire>());
  }

  /// <summary>
  /// The most bytes one message may serialize to: the transport's limit less
  /// <see cref="StreamIntegrityOptions.ControlMessageHeadroomBytes"/> for what the broker adds beside the body (its
  /// headers and the destination's properties). Null when the transport enforces no limit.
  /// </summary>
  public long? Limit => _transport.MaxMessageSizeBytes is long max ? max - Math.Max(0, _options.ControlMessageHeadroomBytes) : null;

  /// <summary>
  /// Whether <paramref name="payload"/> fits the transport whole: it serializes, as the transport receives it, within
  /// <see cref="Limit"/>. Always true when the transport has no limit.
  /// </summary>
  /// <typeparam name="TMessage">The message type.</typeparam>
  /// <param name="payload">The message.</param>
  /// <param name="target">The addressee's name, as the envelope carries it.</param>
  /// <returns>Whether it fits.</returns>
  public bool Fits<TMessage>(TMessage payload, string? target) where TMessage : class, IControlPlaneMessage {
    ArgumentNullException.ThrowIfNull(payload);
    return Limit is not long limit || _measure(_envelope(payload, target, null)) <= limit;
  }

  /// <summary>
  /// The most of something countable a message can carry and still fit: the largest count up to
  /// <paramref name="most"/> whose message, built by <paramref name="payloadWith"/>, serializes within <see cref="Limit"/>,
  /// found by measuring the real serialized message, never by estimating a field. <paramref name="most"/> when the
  /// transport has no limit or it fits; 0 when even none fits.
  /// </summary>
  /// <typeparam name="TMessage">The message type.</typeparam>
  /// <param name="most">The most the message would carry.</param>
  /// <param name="payloadWith">The message carrying a given count, from one to <paramref name="most"/>: zero is never built,
  /// since nothing is measured for it. The count must only add to its size.</param>
  /// <param name="target">The addressee's name, as the envelope carries it.</param>
  /// <returns>The largest count that fits.</returns>
  public int MostThatFit<TMessage>(int most, Func<int, TMessage> payloadWith, string? target) where TMessage : class, IControlPlaneMessage {
    ArgumentNullException.ThrowIfNull(payloadWith);
    if (Limit is not long limit || most <= 0 || _measure(_envelope(payloadWith(most), target, null)) <= limit) {
      return Math.Max(0, most);
    }
    int fits = 0, fails = most;   // invariant: fits fits (or is 0), fails does not
    while (fails - fits > 1) {
      var mid = fits + ((fails - fits) / 2);
      if (_measure(_envelope(payloadWith(mid), target, null)) <= limit) {
        fits = mid;
      } else {
        fails = mid;
      }
    }
    return fits;
  }

  /// <summary>
  /// Publishes <paramref name="payload"/> to <paramref name="to"/>, split into parts that each fit the transport when it
  /// does not fit whole (<see cref="IntegrityWireRules"/>). A part that cannot fit is not sent: it is logged and counted
  /// in the service's <see cref="IntegrityHealthFacts.OVERSIZED_INTEGRITY_MESSAGES"/> health fact.
  /// </summary>
  /// <typeparam name="TMessage">A message type the integrity loop sends (<see cref="IntegrityWireRules.Kinds"/>).</typeparam>
  /// <param name="payload">The message.</param>
  /// <param name="to">The addressee and its topic.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>How many parts were sent, and how many could not be.</returns>
  /// <exception cref="InvalidOperationException"><typeparamref name="TMessage"/> has no rule (a message type the loop does not send).</exception>
  public Task<IntegrityWireSent> PublishAsync<TMessage>(TMessage payload, IntegrityWireAddress to, CancellationToken cancellationToken = default)
      where TMessage : class, IControlPlaneMessage {
    ArgumentNullException.ThrowIfNull(payload);
    ArgumentException.ThrowIfNullOrEmpty(to.Address);
#pragma warning disable RS0030 // the one place an integrity destination is built: every message sent to it is bounded here (#3215)
    return _publishAsync(payload, to.Target, to.Target ?? to.Address,
      part => [IntegrityControlDestination.For(to.Address, to.SessionStreamId ?? part.JsonEnvelope.MessageId.Value, typeof(TMessage), _options)],
      cancellationToken);
#pragma warning restore RS0030
  }

  /// <summary>
  /// Publishes <paramref name="payload"/> to each of <paramref name="destinations"/>, which the caller built (a checkpoint
  /// rides every topic its consumers read), bounded as <see cref="PublishAsync{TMessage}(TMessage, IntegrityWireAddress, CancellationToken)"/>
  /// bounds a directed message: each part is measured once and sent to every destination.
  /// </summary>
  /// <typeparam name="TMessage">A message type the integrity loop sends (<see cref="IntegrityWireRules.Kinds"/>).</typeparam>
  /// <param name="payload">The message.</param>
  /// <param name="target">The addressee's name, or null for a broadcast.</param>
  /// <param name="destinations">Where it is sent; at least one.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>How many parts were sent (each to every destination), and how many could not be.</returns>
  public Task<IntegrityWireSent> PublishAsync<TMessage>(TMessage payload, string? target, IReadOnlyCollection<TransportDestination> destinations,
      CancellationToken cancellationToken = default) where TMessage : class, IControlPlaneMessage {
    ArgumentNullException.ThrowIfNull(payload);
    ArgumentNullException.ThrowIfNull(destinations);
    if (destinations.Count == 0) {
      throw new ArgumentException("An integrity message is sent to at least one destination.", nameof(destinations));
    }
    return _publishAsync(payload, target, target ?? destinations.First().Address, _ => destinations, cancellationToken);
  }

  private async Task<IntegrityWireSent> _publishAsync<TMessage>(TMessage payload, string? target, string peer,
      Func<SerializedEnvelope, IEnumerable<TransportDestination>> destinationsOf, CancellationToken cancellationToken)
      where TMessage : class, IControlPlaneMessage {
    if (!IntegrityWireRules.Kinds.TryGetValue(typeof(TMessage), out var kind)) {
      throw new InvalidOperationException(
        $"{TypeNameFormatter.DisplayName(typeof(TMessage))} has no rule on the integrity wire; add it to IntegrityWireRules (#3215).");
    }
    var parts = new List<SerializedEnvelope>();
    var oversized = new List<long>();
    _fit(payload, target, first: true, parts, oversized);
    foreach (var part in parts) {
      foreach (var destination in destinationsOf(part)) {
        await _transport.PublishAsync(part.JsonEnvelope, destination, part.EnvelopeType, cancellationToken: cancellationToken)
          .ConfigureAwait(false);
      }
    }
    foreach (var bytes in oversized) {
      LogOversized(_logger, kind, peer, bytes, Limit!.Value, _transport.MaxMessageSizeBytes!.Value);
    }
    if (_health is not null) {
      await _health.ObserveAsync(_coordinator, kind, peer, oversized.Count > 0, _clock.GetUtcNow(), _logger, cancellationToken)
        .ConfigureAwait(false);
    }
    return new IntegrityWireSent(parts.Count, oversized.Count);
  }

  // Serialized once: what is measured is what is sent. Split in order, so the first part keeps the message's place.
  private void _fit<TMessage>(TMessage payload, string? target, bool first, List<SerializedEnvelope> parts, List<long> oversized)
      where TMessage : class, IControlPlaneMessage {
    var serialized = _serializer.SerializeEnvelope(_envelope(payload, target, first ? null : TrackedGuid.New()));
    if (Limit is not long limit) {
      parts.Add(serialized);
      return;
    }
    var bytes = _bytes(serialized.JsonEnvelope);
    if (bytes <= limit) {
      parts.Add(serialized);
      return;
    }
    if (IntegrityWireRules.Split(payload) is not { } split) {
      oversized.Add(bytes);
      return;
    }
    for (var i = 0; i < split.Count; i++) {
      _fit(split[i], target, first && i == 0, parts, oversized);
    }
  }

  private MessageEnvelope<TMessage> _envelope<TMessage>(TMessage payload, string? target, Guid? messageId) => new() {
    Priority = Whizbang.Core.Priority.WorkPriority.BACKGROUND,
    MessageId = new MessageId(messageId ?? TrackedGuid.New()),
    Payload = payload,
    Hops = [ControlPlaneHop.Create(typeof(TMessage), _instanceProvider, _clock.GetUtcNow())],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    Target = target,
  };

  private long _measure<TMessage>(MessageEnvelope<TMessage> envelope) => _bytes(_serializer.SerializeEnvelope(envelope).JsonEnvelope);

  // The body exactly as a transport serializes it (WireEnvelopeSerializer, the one wire-serialization path).
  private long _bytes(MessageEnvelope<JsonElement> envelope) =>
    WireEnvelopeSerializer.Serialize(envelope, _json.GetTypeInfo(envelope.GetType()), SerializationOptions.Default).Data.Length;

  [LoggerMessage(EventId = 32150, Level = LogLevel.Warning,
    Message = "Integrity {Kind} to '{Peer}' was not sent: a part of it serializes to {Bytes} bytes, over the {Limit} bytes " +
              "the transport takes ({TransportLimit} less the configured headroom), and it cannot be split further. The " +
              "health fact oversized_integrity_messages counts it until a later {Kind} to '{Peer}' fits (#3215)")]
  private static partial void LogOversized(ILogger logger, string kind, string peer, long bytes, long limit, long transportLimit);
}

/// <summary>
/// #3215: counts the addressees whose last integrity message of a kind could not be made to fit the transport, and keeps
/// the service's <see cref="IntegrityHealthFacts.OVERSIZED_INTEGRITY_MESSAGES"/> health fact equal to that count. The fact
/// is recorded when the count changes, and on the first send after the process starts, so a count a previous process
/// left is replaced. One per host.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityWireTests.cs</tests>
public sealed partial class IntegrityWireHealth {
  private readonly Lock _gate = new();
  private readonly HashSet<(string Kind, string Peer)> _failing = [];
  private long _recorded = -1;

  /// <summary>The addressees whose last message of a kind could not be made to fit, as this process last saw them.</summary>
  public long Failing {
    get {
      lock (_gate) {
        return _failing.Count;
      }
    }
  }

  /// <summary>Notes one send's outcome and records the fact when the count it keeps changed.</summary>
  /// <param name="coordinator">The store; null records nothing.</param>
  /// <param name="kind">The message kind.</param>
  /// <param name="peer">The addressee.</param>
  /// <param name="oversized">Whether a part of the send could not be made to fit.</param>
  /// <param name="at">When.</param>
  /// <param name="logger">Where a failed record is logged.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  internal async Task ObserveAsync(IWorkCoordinator? coordinator, string kind, string peer, bool oversized, DateTimeOffset at,
      ILogger logger, CancellationToken cancellationToken) {
    long count;
    lock (_gate) {
      if (oversized) {
        _failing.Add((kind, peer));
      } else {
        _failing.Remove((kind, peer));
      }
      count = _failing.Count;
      if (count == _recorded || coordinator is null) {
        return;
      }
      _recorded = count;
    }
    try {
      await coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, IntegrityHealthFacts.OVERSIZED_INTEGRITY_MESSAGES, count, at,
        cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      _forget(count);
      throw;
    } catch (Exception ex) {
      // The next send records it again: the count is not taken as recorded.
      _forget(count);
      LogNotRecorded(logger, count, ex);
    }
  }

  private void _forget(long count) {
    lock (_gate) {
      if (_recorded == count) {
        _recorded = -1;
      }
    }
  }

  [LoggerMessage(EventId = 32151, Level = LogLevel.Warning,
    Message = "Could not record the oversized_integrity_messages health fact ({Count}); the next integrity send records it again (#3215)")]
  private static partial void LogNotRecorded(ILogger logger, long count, Exception exception);
}
