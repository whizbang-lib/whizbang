// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3216: the position an event this service wrote holds in its own store: the facts a stored event goes out with.
/// </summary>
/// <param name="CommitSequence">Its commit sequence; zero while the commit-order stamper has not reached it.</param>
/// <param name="StreamVersion">The version it was appended at in its stream.</param>
/// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
public readonly record struct CompositeChildPosition(long CommitSequence, long StreamVersion);

/// <summary>
/// #3216: reads the positions of an ordinary composite's children from this service's own store, so the drain sends the
/// composite with each child's origin position. A composite has no row in its origin's event store, but the publishing
/// service's own fan-out stored each child under the id every receiver derives from the composite, the child's ordinal
/// and its type (<see cref="CompositeChildIdentity"/>); those are the ids asked for. Registered by both Postgres drivers.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CompositeChildPositionsSqlTests.cs</tests>
public interface ICompositeChildPositions {
  /// <summary>
  /// The position of each of <paramref name="childIds"/> this service wrote and still holds in its event store. An id it
  /// does not hold, or holds only as a received event (another service's), is left out.
  /// </summary>
  /// <param name="childIds">The ids to look up.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Each id found, with its position.</returns>
  Task<IReadOnlyDictionary<Guid, CompositeChildPosition>> PositionsOfAsync(IReadOnlyList<Guid> childIds,
    CancellationToken cancellationToken = default);
}
