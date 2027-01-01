// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Archival;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Commands.System;

/// <summary>What <see cref="ArchiveReplicaBackfillCommand"/> does to the replicas it names (#2870).</summary>
/// <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
public enum ArchiveReplicaBackfillAction {
  /// <summary>
  /// Start (or resume) filling: the repair step works on the replica again; the instance holding the maintainer duty runs
  /// one repair at once.
  /// </summary>
  Start = 0,

  /// <summary>Pause filling: the repair step skips the replica until it is started again.</summary>
  Pause = 1,
}

/// <summary>
/// Asks a service to start or pause the filling of its archive replicas on demand (#2870): every configured location,
/// or the one <see cref="Container"/> (and <see cref="Endpoint"/>, when given) names. The paused state is kept in the
/// database, so it holds on every instance and across restarts. A started replica is repaired by the instance holding the
/// maintainer duty, at once when the command reaches it and then by the maintenance step, so two instances never repair
/// the same location at once.
/// </summary>
/// <remarks>
/// A durable system command, like <see cref="RewrapOffloadedBodyKeysCommand"/>: dispatched in process it runs on this
/// service; sent, it is broadcast, and each service whose archive has replicas acts on the ones it names. A service with
/// one location does nothing.
/// </remarks>
/// <param name="Action">Start or pause.</param>
/// <param name="Container">The replica's container, or <see langword="null"/> for every configured location.</param>
/// <param name="Endpoint">The replica's account endpoint, or <see langword="null"/> for any account.</param>
/// <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/ArchiveReplicaContractTests.cs:BackfillCommand_IsAControlPlaneSystemCommand_ThatStartsOrPausesEveryReplicaUnlessItNamesOneAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs</tests>
[PinnedId("5d0c8a52-1b47-4e2f-9a63-7c2e81f4b0d9")]
public sealed record ArchiveReplicaBackfillCommand(
    ArchiveReplicaBackfillAction Action,
    string? Container = null,
    string? Endpoint = null) : ICommand, IControlPlaneMessage {
  /// <summary>
  /// Whether this command names <paramref name="location"/>: every location when it names no container; otherwise the
  /// container, and the endpoint when it names one, compared in normalized form (<see cref="ArchiveLocation.Normalize"/>).
  /// </summary>
  /// <param name="location">A configured location.</param>
  /// <returns>Whether the command acts on it.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/ArchiveReplicaContractTests.cs:BackfillCommand_IsAControlPlaneSystemCommand_ThatStartsOrPausesEveryReplicaUnlessItNamesOneAsync</tests>
  public bool Matches(ArchiveLocation location) {
    ArgumentNullException.ThrowIfNull(location);
    if (Container is null) {
      return true;
    }
    var normalized = location.Normalize();
    return string.Equals(ArchiveLocation.NormalizeName(Container), normalized.Container, StringComparison.Ordinal)
      && (Endpoint is null || string.Equals(ArchiveLocation.NormalizeEndpoint(Endpoint), normalized.Endpoint, StringComparison.Ordinal));
  }
}
