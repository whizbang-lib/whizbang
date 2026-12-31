// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The collective streams the replays of one rebuild batch have read (<see cref="Whizbang.Core.Perspectives.CollectiveReplayBatch"/>), so
/// each is read once for the batch instead of once for each of its rows.
/// </summary>
/// <remarks>
/// A kept stream is used only while the store lists it exactly as it was listed when it was read: every row's replay reads
/// the positions afresh, and a collective stamped, moved, added or removed since makes the stream be read again. A stream is
/// kept only when the positions list all of it (from version 1, each event read), and when the payloads may be shared
/// between rows; and only up to a bound, past which each row reads the rest itself.
/// </remarks>
/// <param name="most">The most collectives kept.</param>
/// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayEventsTests.cs:TheRowsOfOneBatch_ReadEachCollectiveStreamOnceAsync</tests>
internal sealed class CollectiveReplayKept(int most) {
  private readonly Dictionary<(Type Model, Guid Stream), Stream> _streams = [];
  private int _collectives;

  /// <summary>The stream's collectives as they were read, in envelopes of the caller's own, or null when it must be read.</summary>
  /// <param name="model">The model being replayed.</param>
  /// <param name="stream">The collective stream.</param>
  /// <param name="listed">Where the store lists its collectives now, by version.</param>
  /// <returns>The collectives, or null.</returns>
  public List<MessageEnvelope<IEvent>>? Take(Type model, Guid stream, List<CollectiveReplayApplier.CollectivePosition> listed) =>
    _streams.TryGetValue((model, stream), out var kept) && kept.Listed.SequenceEqual(listed)
      ? kept.Collectives.ConvertAll(static read => _copyOf(read))
      : null;

  /// <summary>Keeps a stream's collectives for the batch's next rows, when the positions list the whole stream and the bound allows it.</summary>
  /// <param name="model">The model being replayed.</param>
  /// <param name="stream">The collective stream.</param>
  /// <param name="listed">Where the store listed its collectives before the read, by version.</param>
  /// <param name="read">The collectives read, whose payloads may be shared.</param>
  public void Keep(
      Type model, Guid stream, List<CollectiveReplayApplier.CollectivePosition> listed, List<MessageEnvelope<IEvent>> read) {
    // What an earlier row read of it is listed otherwise now, so it goes whether or not this read is kept.
    if (_streams.Remove((model, stream), out var replaced)) {
      _collectives -= replaced.Collectives.Count;
    }
    if (listed[0].Version != 1 || _collectives + read.Count > most
        || !read.Select(static e => (e.MessageId.Value, e.LocalCommitSequence)).SequenceEqual(listed.Select(static p => (p.EventId, p.CommitSequence)))) {
      return;
    }
    _streams[(model, stream)] = new Stream(listed, read.ConvertAll(_copyOf));
    _collectives += read.Count;
  }

  // An envelope of the same stored event, as a second read of it would build: nothing a replay adds to one reaches another.
  private static MessageEnvelope<IEvent> _copyOf(MessageEnvelope<IEvent> read) => new() {
    Version = read.Version,
    MessageId = read.MessageId,
    Payload = read.Payload,
    Contract = read.Contract,
    Hops = [.. read.Hops],
    DispatchContext = read.DispatchContext,
    SourceServiceId = read.SourceServiceId,
    SourceCommitSequence = read.SourceCommitSequence,
    SourceStreamVersion = read.SourceStreamVersion,
    DerivationFingerprint = read.DerivationFingerprint,
    CausedByServiceId = read.CausedByServiceId,
    CausedByCommitSequence = read.CausedByCommitSequence,
    PredecessorCommitSequence = read.PredecessorCommitSequence,
    PredecessorType = read.PredecessorType,
    LocalCommitSequence = read.LocalCommitSequence,
    LocalStreamVersion = read.LocalStreamVersion,
    IsFirstInLocalStream = read.IsFirstInLocalStream,
    Flags = read.Flags,
    Target = read.Target,
    StateOnly = read.StateOnly,
    Repaired = read.Repaired,
    Priority = read.Priority,
  };

  private sealed record Stream(List<CollectiveReplayApplier.CollectivePosition> Listed, List<MessageEnvelope<IEvent>> Collectives);
}
