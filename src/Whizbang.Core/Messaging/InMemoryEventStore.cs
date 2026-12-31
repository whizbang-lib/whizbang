// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Messaging;

/// <summary>
/// In-memory implementation of IEventStore for testing and single-process scenarios.
/// Thread-safe using ConcurrentDictionary and sorted event storage.
/// NOT suitable for production use across multiple processes.
/// Stream ID is inferred from event's [AggregateId] property.
/// </summary>
public class InMemoryEventStore : IEventStore {
  private readonly ConcurrentDictionary<Guid, StreamData> _streams = new();
  private readonly IEnvelopeRegistry? _envelopeRegistry;

  /// <summary>The time-ordering check every append runs before anything is stored (#2528); the default validator unless set.</summary>
  public Whizbang.Core.Validation.GuidOrderingValidator GuidOrdering { get; init; } = Whizbang.Core.Validation.GuidOrderingValidator.Default;

  /// <summary>
  /// Creates an InMemoryEventStore without envelope registry support.
  /// Messages passed to the raw AppendAsync overload will use minimal envelopes.
  /// </summary>
  public InMemoryEventStore() {
  }

  /// <summary>
  /// Creates an InMemoryEventStore with envelope registry support.
  /// Messages passed to the raw AppendAsync overload will have their envelopes
  /// looked up from the registry, preserving tracing context.
  /// </summary>
  /// <param name="envelopeRegistry">The envelope registry for looking up envelopes by message</param>
  public InMemoryEventStore(IEnvelopeRegistry envelopeRegistry) {
    _envelopeRegistry = envelopeRegistry;
  }

  /// <inheritdoc />
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ShouldStoreEventAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_WithNullEnvelope_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_DifferentStreams_ShouldBeIndependentAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync</tests>
  public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(envelope);
    GuidOrdering.ValidateAppend(streamId, envelope, "InMemoryEventStore.Append");

    var stream = _streams.GetOrAdd(streamId, _ => new StreamData());
    stream.Append(envelope);

    // NOTE: Inline perspective invocation removed - perspectives are now processed via PerspectiveWorker
    // using checkpoint-based processing for better reliability and scalability.
    // See: Stage 4 of perspective worker refactoring (2025-12-18)

    return Task.CompletedTask;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InMemoryEventStoreTests.cs:AppendAsync_WithMessage_ShouldStoreEventAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InMemoryEventStoreTests.cs:AppendAsync_WithMessage_WhenEnvelopeRegistered_ShouldUseEnvelopeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InMemoryEventStoreTests.cs:AppendAsync_WithMessage_WhenNoEnvelope_ShouldCreateMinimalEnvelopeAsync</tests>
  public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull {
    ArgumentNullException.ThrowIfNull(message);

    // Try to get the envelope from the registry (preserves tracing context)
    var envelope = _envelopeRegistry?.TryGetEnvelope(message);

    // No envelope registered - create a minimal envelope for backwards compatibility
    envelope ??= new MessageEnvelope<TMessage> {
      Priority = Whizbang.Core.Priority.PriorityContext.CurrentParent,   // priority step 1: declared from the handling in progress, undeclared outside one
      MessageId = MessageId.New(),
      Payload = message,
      Hops = [
        new MessageHop {
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Timestamp = DateTimeOffset.UtcNow,
          TraceParent = HopStamping.AmbientTraceParent,
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    return AppendAsync(streamId, envelope, cancellationToken);
  }

  /// <inheritdoc />
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ShouldStoreEventAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_DifferentStreams_ShouldBeIndependentAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync</tests>
  public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    long fromSequence,
    [EnumeratorCancellation] CancellationToken cancellationToken = default
  ) {
    if (!_streams.TryGetValue(streamId, out var stream)) {
      yield break;
    }

    foreach (var envelope in stream.Read(fromSequence)) {
      cancellationToken.ThrowIfCancellationRequested();
      // Cast to strongly-typed envelope
      if (envelope is MessageEnvelope<TMessage> typedEnvelope) {
        yield return typedEnvelope;
      }
    }

    await Task.CompletedTask;
  }

  /// <inheritdoc />
  public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    Guid? fromEventId,
    [EnumeratorCancellation] CancellationToken cancellationToken = default
  ) {
    if (!_streams.TryGetValue(streamId, out var stream)) {
      yield break;
    }

    foreach (var envelope in stream.ReadByEventId(fromEventId)) {
      cancellationToken.ThrowIfCancellationRequested();
      // Cast to strongly-typed envelope
      if (envelope is MessageEnvelope<TMessage> typedEnvelope) {
        yield return typedEnvelope;
      }
    }

    await Task.CompletedTask;
  }

  /// <inheritdoc />
  public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
    Guid streamId,
    Guid? fromEventId,
    IReadOnlyList<Type> eventTypes,
    [EnumeratorCancellation] CancellationToken cancellationToken = default
  ) {
    if (!_streams.TryGetValue(streamId, out var stream)) {
      yield break;
    }

    // Build type lookup for validation
    var typeSet = new HashSet<Type>(eventTypes);

    // The replay read, in the stream's own order with each event's version, as the SQL stores read it (#1352).
    foreach (var (version, isFirst, envelope) in stream.ReadInStreamOrder(fromEventId)) {
      cancellationToken.ThrowIfCancellationRequested();

      // Check if the payload is an IEvent
      if (envelope.Payload is IEvent eventPayload) {
        // Verify the payload type is in the allowed list
        var payloadType = eventPayload.GetType();
        if (!typeSet.Contains(payloadType)) {
          throw new InvalidOperationException(
            $"Event type '{TypeNameFormatter.DisplayName(payloadType)}' in stream {streamId} is not in the provided event types list. " +
            $"Available types: {string.Join(", ", eventTypes.Select(t => TypeNameFormatter.DisplayName(t)))}"
          );
        }

        // Create new envelope with IEvent payload
        var typedEnvelope = new MessageEnvelope<IEvent> {
          MessageId = envelope.MessageId,
          Payload = eventPayload,
          Contract = envelope.Contract,
          Hops = envelope.Hops,
          DispatchContext = new MessageDispatchContext { Mode = Dispatch.DispatchModes.Outbox, Source = MessageSource.Local },
          // Origin identity rides the replay read: the rewind's origin-order slotting keys on
          // it, and a reconstruction that drops it silently demotes every single-origin
          // stream to local-commit order.
          SourceServiceId = envelope.SourceServiceId,
          SourceCommitSequence = envelope.SourceCommitSequence,
          // #2800: and the version its origin appended it at, which places an event received before its stamp.
          SourceStreamVersion = envelope.SourceStreamVersion,
          LocalStreamVersion = version,
          // The stream's first appended event, whatever the read starts after (#1878).
          IsFirstInLocalStream = isFirst,
        };
        yield return typedEnvelope;
      }
    }

    await Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(
      Guid streamId,
      Guid? afterEventId,
      Guid upToEventId,
      CancellationToken cancellationToken = default) {

    if (!_streams.TryGetValue(streamId, out var stream)) {
      return Task.FromResult(new List<MessageEnvelope<TMessage>>());
    }

    var envelopes = stream.ReadBetween(afterEventId, upToEventId)
      .OfType<MessageEnvelope<TMessage>>()
      .ToList();

    return Task.FromResult(envelopes);
  }

  /// <inheritdoc />
  public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
      Guid streamId,
      Guid? afterEventId,
      Guid upToEventId,
      IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {

    ArgumentNullException.ThrowIfNull(eventTypes);

    if (!_streams.TryGetValue(streamId, out var stream)) {
      return Task.FromResult(new List<MessageEnvelope<IEvent>>());
    }

    // Get all envelopes in range, regardless of type
    var allEnvelopes = stream.ReadBetween(afterEventId, upToEventId);

    // Extract IEvent payloads from envelopes
    var eventEnvelopes = new List<MessageEnvelope<IEvent>>();

    foreach (var envelope in allEnvelopes) {
      // Re-wrap every stored envelope whose payload is an event, keeping its identity and hops. An
      // envelope stored without a hop list (Hops is required, but nothing stops a caller passing
      // null) reads back with an empty one, because consumers walk the list without a null check.
      if (envelope.Payload is IEvent eventPayload) {
        eventEnvelopes.Add(new MessageEnvelope<IEvent> {
          MessageId = envelope.MessageId,
          Payload = eventPayload,
          Contract = envelope.Contract,
          Hops = envelope.Hops ?? [],
          DispatchContext = new MessageDispatchContext { Mode = Dispatch.DispatchModes.Outbox, Source = MessageSource.Local }
        });
      }
    }

    return Task.FromResult(eventEnvelopes);
  }

  /// <inheritdoc />
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_EmptyStream_ShouldReturnMinusOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync</tests>
  public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (!_streams.TryGetValue(streamId, out var stream)) {
      return Task.FromResult(-1L);
    }

    return Task.FromResult(stream.GetLastSequence());
  }

  /// <summary>
  /// Thread-safe stream data container.
  /// </summary>
  private sealed class StreamData {
    private readonly Lock _lock = new();
    private readonly List<EventRecord> _events = [];
    // A new stream starts at version 1, as on every other write path (#1913): the first append takes 0 + 1.
    private long _currentSequence;

    [SuppressMessage("Performance", "CA1859:Use concrete types when possible for improved performance", Justification = "Interface required for polymorphic storage of envelopes with different TMessage types")]
    public void Append(IMessageEnvelope envelope) {
      lock (_lock) {
        _currentSequence++;
        _events.Add(new EventRecord(_currentSequence, envelope.MessageId.Value, envelope));
      }
    }

    public IEnumerable<IMessageEnvelope> Read(long fromSequence) {
      lock (_lock) {
        // #2551: in stream order, the version, as the Postgres stores read a stream. An id is time-ordered and never a
        // stream position.
        return [.. _events
          .Where(e => e.Version >= fromSequence)
          .OrderBy(e => e.Version)
          .Select(e => e.Envelope)];
      }
    }

    public IEnumerable<IMessageEnvelope> ReadByEventId(Guid? fromEventId) {
      lock (_lock) {
        // #2551: in stream order; after an anchor the stream holds, by its version. An anchor the stream does not hold
        // has no position in it and is compared by id, as the Postgres stores read it (#2379).
        var anchor = fromEventId is { } from ? _events.FirstOrDefault(e => e.EventId == from) : null;
        return [.. _events
          .Where(e => fromEventId == null
            || (anchor is not null ? e.Version > anchor.Version : e.EventId.CompareTo(fromEventId.Value) > 0))
          .OrderBy(e => e.Version)
          .Select(e => e.Envelope)];
      }
    }

    /// <summary>
    /// The events after <paramref name="fromEventId"/>'s position in the stream (its version, as the SQL stores filter;
    /// #2379), in the order they were appended, with each one's version and whether it is the stream's first: the replay
    /// read (#1352, #1878). An anchor the stream does not hold has no position, and the read is after its id.
    /// </summary>
    public IEnumerable<(long Version, bool IsFirst, IMessageEnvelope Envelope)> ReadInStreamOrder(Guid? fromEventId) {
      lock (_lock) {
        // Null only for a stream a reader reaches between its creation and its first append, which holds no event.
        var first = _events.FirstOrDefault();
        var anchor = fromEventId is { } from ? _events.FirstOrDefault(e => e.EventId == from) : null;
        return [.. _events
          .Where(e => fromEventId == null
            || (anchor is not null ? e.Version > anchor.Version : e.EventId.CompareTo(fromEventId.Value) > 0))
          .OrderBy(e => e.Version)
          .Select(e => (e.Version, ReferenceEquals(e, first), e.Envelope))];
      }
    }

    /// <summary>
    /// The events after <paramref name="afterEventId"/>'s position in the stream through <paramref name="upToEventId"/>'s,
    /// in stream order, as the SQL stores read them (#2381): the batch a perspective just processed, whose cursor moves by
    /// version. A checkpoint the stream does not hold has no position, and is compared by id; <see cref="Guid.Empty"/> as
    /// the upper checkpoint is no bound.
    /// </summary>
    public IEnumerable<IMessageEnvelope> ReadBetween(Guid? afterEventId, Guid upToEventId) {
      lock (_lock) {
        var after = afterEventId is { } a ? _events.FirstOrDefault(e => e.EventId == a) : null;
        var upTo = _events.FirstOrDefault(e => e.EventId == upToEventId);
        return [.. _events
          .Where(e => (afterEventId is null
              || (after is not null ? e.Version > after.Version : e.EventId.CompareTo(afterEventId.Value) > 0))
            && (upToEventId == Guid.Empty
              || (upTo is not null ? e.Version <= upTo.Version : e.EventId.CompareTo(upToEventId) <= 0)))
          .OrderBy(e => e.Version)
          .Select(e => e.Envelope)];
      }
    }

    public long GetLastSequence() {
      lock (_lock) {
        return _currentSequence;
      }
    }
  }

  private sealed record EventRecord(long Version, Guid EventId, IMessageEnvelope Envelope);

  /// <inheritdoc />
  public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) {
    return [];
  }
}
