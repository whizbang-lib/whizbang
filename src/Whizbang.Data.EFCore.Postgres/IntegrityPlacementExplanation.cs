// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// #3035: how a comparison of an origin's whole-history answer (a table-level manifest, at the type or the stream level)
/// recognizes a known difference. A composite child placed by correspondence (#2991) keeps the legacy id it is held under,
/// and this service's stored digest folds that id, while the origin folds its own copy's id: the stored digest of a stream
/// holding such a child never equals the origin's, and is never rewritten. A bucket whose digest equals the origin's once
/// each recorded child is read under the origin's id (<see cref="PlacedChildCorrectionStore"/>), with the same count,
/// differs only by the placements. It is known, explained by placement: never reported, never repaired, and its ledger row
/// is healed. The explanation is exact; a bucket that differs by anything more is compared as before.
/// </summary>
/// <remarks>
/// A windowed comparison needs none: the windowed folds already read each placed child under the origin's id (#2991). The
/// correction is read once per comparison, and only when a bucket differs, for the types (and, at the stream level, the
/// streams) that differ.
/// </remarks>
/// <docs>resilience/stream-integrity#a-stored-digest-differing-only-by-placed-children-is-known</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPlacementExplanationTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyChildPlacementE2ETests.cs:TheNullGapShape_WithAnExcludedDuplicateChild_FoldsTheOriginsIds_AndTheSealPassesThemAsync</tests>
internal sealed partial class IntegrityPlacementExplanation {
  private readonly IReadOnlyDictionary<IntegrityBucket, StreamDigest> _corrections;

  /// <summary>An explanation by the given corrections, each keyed by its bucket.</summary>
  /// <param name="corrections">The stored-digest correction of each bucket holding placed children.</param>
  internal IntegrityPlacementExplanation(IReadOnlyDictionary<IntegrityBucket, StreamDigest> corrections) {
    _corrections = corrections;
  }

  /// <summary>The buckets this comparison found known, explained by placement.</summary>
  internal int Known { get; private set; }

  /// <summary>
  /// Reads the corrections of the buckets of <paramref name="message"/> whose local digest differs, when it is a
  /// whole-history answer; otherwise one that explains nothing (a windowed answer, nothing that differs, or no store).
  /// </summary>
  /// <param name="services">The comparison's services; without a store connection nothing is explained.</param>
  /// <param name="message">The origin's answer, as the comparison reads it.</param>
  /// <param name="local">This service's digests, by bucket.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The explanation for this comparison.</returns>
  internal static async Task<IntegrityPlacementExplanation> ForAsync(
      IServiceProvider services, IntegrityManifest message,
      IReadOnlyDictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest> local,
      CancellationToken cancellationToken) {
    var differing = message.ComputedThrough is null
      ? message.Digests.Where(o => !local.TryGetValue((o.TenantScope, o.EventType, o.StreamId), out var mine) || !_equal(o, mine)).ToList()
      : [];
    var database = services.GetService<PostgresArchiveConnection>();
    if (differing.Count == 0 || database is null) {
      return new IntegrityPlacementExplanation(new Dictionary<IntegrityBucket, StreamDigest>());
    }
    var byStream = message.Level == ManifestLevel.Streams;
    var rows = await new PlacedChildCorrectionStore(database).StoredCorrectionsAsync(
        message.OriginServiceId, [.. differing.Select(d => d.EventType).Distinct(StringComparer.Ordinal)],
        byStream ? [.. differing.Select(d => d.StreamId).Distinct()] : null, byStream, cancellationToken)
      .ConfigureAwait(false);
    return new IntegrityPlacementExplanation(rows.ToDictionary(r => new IntegrityBucket(r.TenantScope, r.EventType, r.StreamId)));
  }

  /// <summary>
  /// Whether <paramref name="mine"/> differs from <paramref name="origin"/> only by the bucket's placed children: equal to
  /// it once each is read under the origin's id, with the same count. Counts each bucket it explains in <see cref="Known"/>.
  /// </summary>
  /// <param name="origin">The origin's digest of the bucket.</param>
  /// <param name="mine">This service's digest of it, or null when it holds none.</param>
  /// <returns>True when the difference is known, explained by placement.</returns>
  internal bool Explains(StreamDigest origin, StreamDigest? mine) {
    if (mine is null || !_corrections.TryGetValue(new IntegrityBucket(origin.TenantScope, origin.EventType, origin.StreamId), out var correction)) {
      return false;
    }
    var explained = mine.EventCount == origin.EventCount
      && (mine.DigestLo ^ correction.DigestLo) == origin.DigestLo
      && (mine.DigestHi ^ correction.DigestHi) == origin.DigestHi;
    Known += explained ? 1 : 0;
    return explained;
  }

  /// <summary>
  /// Names the buckets the comparison found known, explained by placement: logged and counted
  /// (<see cref="StreamIntegrityMetrics.PlacementExplainedBuckets"/>), never reported. Nothing when it found none.
  /// </summary>
  /// <param name="services">The comparison's services.</param>
  /// <param name="logger">The comparison's logger.</param>
  /// <param name="message">The origin's answer.</param>
  internal void Record(IServiceProvider services, ILogger logger, IntegrityManifest message) {
    if (Known == 0) {
      return;
    }
    services.GetService<StreamIntegrityMetrics>()?.PlacementExplainedBuckets.Add(Known,
      new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName),
      new KeyValuePair<string, object?>("level", message.Level.ToString()));
    LogKnownByPlacement(logger, Known, message.Level, message.OriginServiceName);
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': {Count} {Level}-level bucket(s) differ only by composite children " +
              "placed by correspondence, whose stored digest still folds the ids they are held under: known, explained by " +
              "their recorded placements, and not reported (#3035)")]
  private static partial void LogKnownByPlacement(ILogger logger, int count, ManifestLevel level, string originServiceName);

  private static bool _equal(StreamDigest origin, StreamDigest mine) =>
    origin.DigestLo == mine.DigestLo && origin.DigestHi == mine.DigestHi && origin.EventCount == mine.EventCount;
}
