// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #2970: the events an origin wrote and has since archived, as a redelivery answer reads them through. Repair used to
/// select from the live event store only, so history the origin had archived could never be sent again, and a consumer
/// that never received it was never healed: its seal against the origin stayed below that history for good.
/// </summary>
/// <remarks>
/// <para>
/// Two calls, so an answer decides what it reads before it reads it. <see cref="SelectAsync"/> returns positions only,
/// from the index the archive keeps of the events it holds (no body, no object read): it is bounded like a live selection,
/// by <see cref="RedeliveryRequest.MaxEvents"/>, and reads through an index range per named event, stream or type.
/// <see cref="ReadAsync"/> then reads the bodies of the positions the answer chose, within the answer's
/// <see cref="ArchivedRedeliveryBudget"/> of archive objects and bytes.
/// </para>
/// <para>
/// Only events the answering service wrote are served (<see cref="RedeliveryRequest.AuthoredBy"/> is required): a received
/// event is refused by every receiver, as on the live path (#2032). A request that names no event, stream or type is not
/// read through, because no index bounds it.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.cs</tests>
public interface IArchivedRedeliverySource {
  /// <summary>
  /// The positions of the archived events matching <paramref name="request"/>, in commit-sequence order after
  /// <see cref="RedeliveryRequest.FromCommitSequence"/> (exclusive) through <see cref="RedeliveryRequest.ToCommitSequence"/>,
  /// at most <see cref="RedeliveryRequest.MaxEvents"/>.
  /// </summary>
  /// <param name="request">The selection; <see cref="RedeliveryRequest.AuthoredBy"/> must be set.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The positions, and the named streams whose archive still awaits the read-back of its positions.</returns>
  Task<ArchivedRedeliverySelection> SelectAsync(RedeliveryRequest request, CancellationToken cancellationToken = default);

  /// <summary>
  /// Reads the events at <paramref name="positions"/>, in the order given, as long as <paramref name="budget"/> lasts.
  /// The live selection's rules apply to what is read: an at-most-once event, an event without a body and one whose first
  /// hop names another service are not returned.
  /// </summary>
  /// <param name="positions">The positions to read, in the order the answer takes them.</param>
  /// <param name="request">The selection the positions came from (its <see cref="RedeliveryRequest.AuthoredBy"/>).</param>
  /// <param name="budget">What the answer may still read; spent by this call.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The events read, the positions the budget left for a later answer, and those that could not be read.</returns>
  Task<ArchivedRedeliveryRead> ReadAsync(
    IReadOnlyList<ArchivedRedeliveryPosition> positions, RedeliveryRequest request, ArchivedRedeliveryBudget budget,
    CancellationToken cancellationToken = default);
}

/// <summary>
/// #2970: one archived event an origin wrote, as its archive's index holds it: its id, stream and commit sequence, and
/// where its body is (a row of the archive table, or the archive object starting at <see cref="ObjectFirstVersion"/>).
/// </summary>
/// <param name="EventId">The event.</param>
/// <param name="StreamId">Its stream.</param>
/// <param name="CommitSequence">Its commit sequence here.</param>
/// <param name="ObjectFirstVersion">The first version of the archive object that holds it; null for a row of the archive
/// table, whose body is read with SQL.</param>
/// <param name="Version">Its stream version, when the index holds it (an archive table row); null otherwise.</param>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
public sealed record ArchivedRedeliveryPosition(
  Guid EventId, Guid StreamId, long CommitSequence, long? ObjectFirstVersion = null, long? Version = null) {
  /// <summary>The key of the place that holds the body: one object, or the archive table.</summary>
  public (Guid Stream, long FirstVersion)? ObjectKey => ObjectFirstVersion is { } first ? (StreamId, first) : null;
}

/// <summary>#2970: what <see cref="IArchivedRedeliverySource.SelectAsync"/> found.</summary>
/// <param name="Positions">The archived positions, in commit-sequence order.</param>
/// <param name="StreamsAwaitingPositions">Of the streams the request named, those with an archive object whose positions
/// are still being read back (#2708): their events in such an object cannot be selected yet, so an answer carries those
/// streams only in part.</param>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
public sealed record ArchivedRedeliverySelection(
  IReadOnlyList<ArchivedRedeliveryPosition> Positions, IReadOnlyList<Guid> StreamsAwaitingPositions) {
  /// <summary>
  /// #2977: of the streams with a position selected, those this service also holds live events of that the request selects
  /// (its prefix is archived, its tail is not). Their live events ride other bundles of the answer, so the archived part
  /// alone is never the whole stream. Empty from a source that does not say.
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.cs:Select_NamesTheStreamsThatAlsoHoldLiveEventsOfTheSelectionAsync</tests>
  public IReadOnlyList<Guid> StreamsWithLiveEvents { get; init; } = [];

  /// <summary>
  /// #2977: the request named no stream, and some archive object still awaits the read-back of its positions (#2708): what
  /// it holds of the request, if anything, could not be selected.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-that-left-something-out</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.Objects.cs</tests>
  public bool PositionsStillAwaited { get; init; }

  /// <summary>Nothing selected.</summary>
  public static ArchivedRedeliverySelection None { get; } = new([], []);
}

/// <summary>#2970: what <see cref="IArchivedRedeliverySource.ReadAsync"/> read.</summary>
/// <param name="Events">The events read, in (stream, version) order.</param>
/// <param name="Deferred">The positions the budget left unread: a later answer reads them.</param>
/// <param name="Unreadable">The positions whose archive object is missing, unreadable or fails its check, or does not hold
/// the event its index names: never shipped, never sealed over, reported.</param>
/// <param name="FailedObjects">Each archive object that could not be read, once: its stream, first version and why.</param>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
public sealed record ArchivedRedeliveryRead(
  IReadOnlyList<RedeliveryEvent> Events,
  IReadOnlyList<ArchivedRedeliveryPosition> Deferred,
  IReadOnlyList<ArchivedRedeliveryPosition> Unreadable,
  IReadOnlyList<ArchivedObjectFailure> FailedObjects);

/// <summary>#2970: one archive object a redelivery answer could not read.</summary>
/// <param name="StreamId">The object's stream.</param>
/// <param name="FirstVersion">The object's first version.</param>
/// <param name="Reason">Why, as the failure said it.</param>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
public sealed record ArchivedObjectFailure(Guid StreamId, long FirstVersion, string Reason);

/// <summary>
/// #2970: how much of the archive one redelivery answer may read: <see cref="RedeliveryPumpOptions.MaxArchiveObjectsPerAnswer"/>
/// objects and <see cref="RedeliveryPumpOptions.MaxArchiveBytesPerAnswer"/> stored bytes. An object is read only when both
/// allow it, except that the answer's first object is always read when any object may be, so an answer always makes
/// progress. Rows of the archive table cost nothing here: they are read with SQL, bounded like the live selection.
/// </summary>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ArchivedRedeliveryBudgetTests.cs</tests>
/// <param name="maxObjects">The most objects the answer reads; 0 or less reads none.</param>
/// <param name="maxBytes">The most stored bytes the answer reads, past its first object.</param>
public sealed class ArchivedRedeliveryBudget(int maxObjects, long maxBytes) {
  private long _bytesLeft = maxBytes;

  /// <summary>Objects the answer may still read.</summary>
  public int ObjectsLeft { get; private set; } = Math.Max(0, maxObjects);

  /// <summary>Objects read so far.</summary>
  public int ObjectsRead { get; private set; }

  /// <summary>Stored bytes read so far.</summary>
  public long BytesRead { get; private set; }

  /// <summary>True once an object was turned away: the answer stopped at its budget.</summary>
  public bool Exhausted { get; private set; }

  /// <summary>
  /// Takes one object of <paramref name="bytes"/> stored bytes from the budget when it fits: an object left, and the bytes
  /// within what is left, or no object read yet. Once one is turned away, every later one is too, so an answer stops at
  /// one point of its order.
  /// </summary>
  /// <param name="bytes">The object's stored size.</param>
  /// <returns>True when the object may be read.</returns>
  public bool TryTake(long bytes) {
    if (Exhausted || ObjectsLeft == 0 || (ObjectsRead > 0 && bytes > _bytesLeft)) {
      Exhausted = true;
      return false;
    }
    ObjectsLeft--;
    ObjectsRead++;
    BytesRead += bytes;
    _bytesLeft -= bytes;
    return true;
  }
}
