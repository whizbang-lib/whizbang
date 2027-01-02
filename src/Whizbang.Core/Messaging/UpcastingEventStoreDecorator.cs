// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Decorator for <see cref="IEventStore"/> that applies the <see cref="MessageUpcasterPipeline"/>
/// to every event materialized through a <b>polymorphic</b> read path — immediately after
/// deserialization, before routing / perspective <c>Apply</c>. This is the single unified
/// materialization seam: the drain path (<see cref="DeserializeStreamEvents"/>), the
/// replay/snapshot path (<see cref="ReadPolymorphicAsync"/>), and the lifecycle path
/// (<see cref="GetEventsBetweenPolymorphicAsync"/>) all run the identical pipeline, so projected
/// state never depends on how an event was read.
/// </summary>
/// <remarks>
/// <para>
/// Sits innermost in the decorator stack (wrapping the concrete store) so every outer decorator
/// and consumer observes upcasted events:
/// <code>
/// IEventStore
/// └─ AppendAndWaitEventStoreDecorator
///    └─ SecurityContextEventStoreDecorator
///       └─ SyncTrackingEventStoreDecorator
///          └─ UpcastingEventStoreDecorator   (this — transforms on read)
///             └─ Base IEventStore (e.g. EFCoreEventStore)
/// </code>
/// </para>
/// <para>
/// Typed reads (<c>ReadAsync&lt;TMessage&gt;</c>, <c>GetEventsBetweenAsync&lt;TMessage&gt;</c>)
/// delegate unchanged: a type-changing upcast can't be expressed when the caller asked for a
/// concrete <c>TMessage</c>, and those paths are not the projection-rebuild paths. Type-change
/// and re-key upcasts apply on the polymorphic paths, which are exactly the rebuild paths.
/// </para>
/// <para>
/// Registered only when at least one upcaster exists (<see cref="MessageUpcasterPipeline.HasAny"/>),
/// so non-upcasting consumers pay nothing. <see cref="MessageEnvelope{TMessage}.Payload"/> is
/// settable, so a changed payload is written back in place — no envelope re-allocation.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/event-upcasting</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/UpcastingEventStoreDecoratorTests.cs</tests>
/// <remarks>Initializes the decorator.</remarks>
/// <param name="inner">The underlying event store.</param>
/// <param name="pipeline">The upcaster pipeline applied to polymorphic reads.</param>
/// <param name="streamIds">Reads an event's <c>[StreamId]</c> before and after the pipeline; the generated registry's when null.</param>
public sealed class UpcastingEventStoreDecorator(IEventStore inner, MessageUpcasterPipeline pipeline, IStreamIdExtractor? streamIds) : ForwardingEventStoreDecorator(inner) {
  /// <summary>Initializes the decorator with the generated stream-id registry.</summary>
  /// <param name="inner">The underlying event store.</param>
  /// <param name="pipeline">The upcaster pipeline applied to polymorphic reads.</param>
  public UpcastingEventStoreDecorator(IEventStore inner, MessageUpcasterPipeline pipeline)
    : this(inner, pipeline, streamIds: null) {
  }

  // Reads an event's [StreamId] before and after the pipeline, to tell a re-key from an event that names another stream (#1798).
  private readonly IStreamIdExtractor _streamIds = streamIds ?? Registry.StreamIdExtractorRegistry.GetComposite();
  private readonly MessageUpcasterPipeline _pipeline = ArgumentGuard.NotNull(pipeline);

  private MessageEnvelope<IEvent> _upcast(MessageEnvelope<IEvent> envelope) {
    var stored = envelope.Payload;
    // Read before the pipeline runs: a re-key upcaster may move the stream in place, on the same instance.
    var storedStream = _streamIds.ExtractStreamId(stored, stored.GetType());
    var upcasted = _pipeline.Apply(stored, envelope.Contract);
    if (!ReferenceEquals(upcasted, stored)) {
      envelope.Payload = upcasted;
      envelope.Contract = ConvertedOriginals.ContractOf(upcasted, envelope.Contract);
    }
    if (_streamIds.ExtractStreamId(upcasted, upcasted.GetType()) is { } moved && moved != Guid.Empty && moved != storedStream) {
      EventRekeys.Record(upcasted, moved);
    }
    return envelope;
  }

  // ── transformed: polymorphic read paths ──

  /// <inheritdoc />
  public override IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
      Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
    _upcastReadAsync(types => Inner.ReadPolymorphicAsync(streamId, fromEventId, types, cancellationToken), eventTypes, cancellationToken);

  /// <inheritdoc />
  /// <remarks>A rewind's read through the archive (#1738) is upcast exactly as the ordinary read is.</remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/UpcastingEventStoreDecoratorTests.cs:ReadPolymorphicThroughArchive_UpcastsLikeTheOrdinaryReadAsync</tests>
  public override IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicThroughArchiveAsync(
      Guid streamId, Guid? fromEventId, long afterVersion, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
    _upcastReadAsync(types => Inner.ReadPolymorphicThroughArchiveAsync(streamId, fromEventId, afterVersion, types, cancellationToken),
      eventTypes, cancellationToken);

  private async IAsyncEnumerable<MessageEnvelope<IEvent>> _upcastReadAsync(
      Func<IReadOnlyList<Type>, IAsyncEnumerable<MessageEnvelope<IEvent>>> read, IReadOnlyList<Type> eventTypes,
      [EnumeratorCancellation] CancellationToken cancellationToken) {
    // Type-change upcasters consume foreign inputs (LegacyA → GenericB) that the caller's
    // requested type set excludes — so the inner store would skip them before the upcaster runs.
    // Include those source types in the read, then drop any upcast result that isn't one of the
    // originally-requested types (a foreign input whose target wasn't asked for). Re-key / backfill
    // upcasters declare no source types, so this is a no-op for them (the common case).
    var extra = _pipeline.ExtraInputTypesFor(eventTypes);
    if (extra.Count == 0) {
      await foreach (var envelope in read(eventTypes).WithCancellation(cancellationToken)) {
        yield return _upcast(envelope);
      }
      yield break;
    }

    var requested = new HashSet<Type>(eventTypes);
    await foreach (var envelope in read(_widened(eventTypes, extra)).WithCancellation(cancellationToken)) {
      var upcasted = _upcast(envelope);
      if (requested.Contains(upcasted.Payload.GetType())) {
        yield return upcasted;
      }
    }
  }

  /// <inheritdoc />
  /// <remarks>
  /// A set-based batch's one read of its pairs' streams (#2246) is upcast as the per-stream read is. A type change widens
  /// each read by its source types and filters the result back to the types asked for; that is the per-stream read's, so
  /// when one applies, null is returned and each pair reads its own events.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/UpcastingEventStoreDecoratorTests.cs:ReadPolymorphicManyAsync_UpcastsEveryStreamsEventsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/UpcastingEventStoreDecoratorTests.cs:ReadPolymorphicManyAsync_WhenATypeChangeWidensTheRead_LeavesEachPairToItsOwnReadAsync</tests>
  public override async Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?> ReadPolymorphicManyAsync(
      IReadOnlyList<(Guid StreamId, Guid? FromEventId)> streams, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {
    if (_pipeline.ExtraInputTypesFor(eventTypes).Count > 0) {
      return null;
    }
    var read = await Inner.ReadPolymorphicManyAsync(streams, eventTypes, cancellationToken).ConfigureAwait(false);
    return read?.ToDictionary(r => r.Key, r => (IReadOnlyList<MessageEnvelope<IEvent>>)[.. r.Value.Select(_upcast)]);
  }

  /// <inheritdoc />
  public override async Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
      Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {
    var extra = _pipeline.ExtraInputTypesFor(eventTypes);
    return _upcastRead(await Inner.GetEventsBetweenPolymorphicAsync(
      streamId, afterEventId, upToEventId, _widened(eventTypes, extra), cancellationToken), eventTypes, extra);
  }

  /// <inheritdoc />
  public override List<MessageEnvelope<IEvent>> DeserializeStreamEvents(
      IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) {
    var extra = _pipeline.ExtraInputTypesFor(eventTypes);
    return _upcastRead(Inner.DeserializeStreamEvents(streamEvents, _widened(eventTypes, extra)), eventTypes, extra);
  }

  private static IReadOnlyList<Type> _widened(IReadOnlyList<Type> eventTypes, IReadOnlyList<Type> extra) =>
    extra.Count == 0 ? eventTypes : [.. eventTypes, .. extra];

  /// <summary>
  /// A list read, upcast in place, without what only a widened read brought in and no upcaster made into a requested type
  /// (#2837): the live drain reads through here, and a read model applies an old event the day it arrives, as a rebuild does.
  /// </summary>
  private List<MessageEnvelope<IEvent>> _upcastRead(List<MessageEnvelope<IEvent>> events, IReadOnlyList<Type> eventTypes, IReadOnlyList<Type> extra) {
    for (var i = 0; i < events.Count; i++) {
      events[i] = _upcast(events[i]);
    }
    if (extra.Count > 0) {
      var requested = new HashSet<Type>(eventTypes);
      events.RemoveAll(e => !requested.Contains(e.Payload.GetType()));
    }
    return events;
  }

}
