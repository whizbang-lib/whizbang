// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Archival;

/// <summary>
/// One more location an archive is written to, as a replica of the primary store (#2870): every archived object is
/// copied to it, and reads, restores and deletes work across every configured location.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="Required"/> replica (the default) is part of the quorum: a stream's live rows are deleted only once the
/// primary and every Required replica that is in sync hold a verified copy of its objects, so a Required replica that is
/// down leaves the stream live and archiving retries it. An optional replica never holds an archive up: the repair step
/// copies the objects onto it afterwards.
/// </para>
/// <para>
/// A replica added after archiving has run starts as backfilling: the repair step fills it from a verified copy elsewhere,
/// and until it holds every object it is never counted toward the quorum and never read from. The primary store is
/// always required and always read first.
/// </para>
/// </remarks>
/// <param name="Store">The object store that reaches the replica's location.</param>
/// <param name="Required">Whether the replica is part of the quorum; <see langword="true"/> by default.</param>
/// <docs>fundamentals/events/archive-store#archive-replicas</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/ArchiveReplicaContractTests.cs:Replica_IsRequiredByDefault_AndNamesItsStoresLocationAsync</tests>
public sealed record ArchiveReplica(IArchiveObjectStore Store, bool Required = true) {
  /// <summary>The location the replica's store reaches (<see cref="IArchiveObjectStore.Location"/>).</summary>
  public ArchiveLocation Location => Store.Location;

  /// <summary>
  /// Why an archive cannot be written to <paramref name="primary"/> with <paramref name="replicas"/>, or
  /// <see langword="null"/> when it can: every replica names an endpoint and a logical connection name, and no two
  /// configured locations are the same place in normalized form (<see cref="ArchiveLocation.Normalize"/>).
  /// </summary>
  /// <param name="primary">The primary store's location.</param>
  /// <param name="replicas">The replicas.</param>
  /// <returns>The first refusal, or <see langword="null"/>.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/ArchiveReplicaContractTests.cs:RefusalFor_EveryLocationIsAnotherPlace_WithAnEndpointAndALogicalNameAsync</tests>
  public static string? RefusalFor(ArchiveLocation primary, IReadOnlyList<ArchiveReplica> replicas) {
    ArgumentNullException.ThrowIfNull(primary);
    ArgumentNullException.ThrowIfNull(replicas);
    var home = primary.Normalize();
    var seen = new HashSet<ArchiveLocation> { home };
    foreach (var location in replicas.Select(replica => replica.Location)) {
      if (string.IsNullOrWhiteSpace(location.Endpoint)) {
        return $"The archive replica in container '{location.Container}' names no endpoint, so its records could not be checked.";
      }
      if (string.IsNullOrWhiteSpace(location.ConnectionName) || location.ConnectionName.IndexOfAny([';', '=']) >= 0) {
        // Never echoed: a value that looks like a connection string may be one.
        return $"The archive replica in container '{location.Container}' has a ConnectionName that is not a logical name: not empty, and without ';' or '='.";
      }
      var normalized = location.Normalize();
      if (!seen.Add(normalized)) {
        return normalized == home
          ? $"The archive replica {location} is the primary location: a replica is another place."
          : $"The archive replica {location} is configured more than once.";
      }
    }
    return null;
  }
}
