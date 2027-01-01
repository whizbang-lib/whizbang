// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// What one cycle of <see cref="DoubledDigestBucketRepair"/> did, and what is left.
/// </summary>
/// <param name="Visited">The streams the walk visited this cycle; 0 once it is done, -1 when another instance held its cursor.</param>
/// <param name="Marked">The buckets the walk marked this cycle.</param>
/// <param name="Repaired">The buckets this cycle rewrote.</param>
/// <param name="Refused">The buckets this cycle refused to write.</param>
/// <param name="Pending">The marked buckets still waiting for a repair.</param>
/// <param name="RefusedInAll">The marked buckets refused, by this cycle or an earlier one.</param>
/// <param name="WalkDone">Whether the walk has visited every stream.</param>
/// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs:TheStep_RepairsMarkedBuckets_ReportsEachAndGaugesWhatIsLeftAsync</tests>
public readonly record struct DoubledDigestBucketRepairCycle(
  int Visited, int Marked, int Repaired, int Refused, long Pending, long RefusedInAll, bool WalkDone) {
  /// <summary>
  /// #3223: the rolled-off buckets the walk has still to visit (0 once it is done); null while the framework has not built
  /// the index of rolled-off buckets, when the walk reads every stream and counting them would read the whole store.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketWalk.cs:TheStep_ReportsHowFarTheWalkHasGot_AndGaugesWhatIsLeft_UntilItReachesTheDoubledBucketAsync</tests>
  public long? Unwalked { get; init; }
}

/// <summary>
/// Drives the repair of digest buckets a restore before migration 1255 counted twice (#3072): one slice of the walk that
/// marks them (<c>wh_mark_doubled_digest_buckets</c>, which the upgrade started), then at most a bounded number of marked
/// buckets recomputed from their streams' events and verified before they are written
/// (<c>wh_repair_doubled_digest_buckets</c>), each call its own transaction (migration 1312).
/// </summary>
/// <remarks>
/// <para>
/// Every bucket rewritten is reported at Information with its stored and repaired values, every one refused at Warning
/// with the reason; each outcome is counted on <see cref="StreamIntegrityMetrics.DoubledDigestBucketRepairs"/>, and what is
/// left on the <c>doubled_digest_buckets</c> gauge. Nothing is corrected silently, and a refused bucket is never written.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs</tests>
public static partial class DoubledDigestBucketRepair {
  private const string REPAIRED = "repaired";

  /// <summary>Runs one cycle: a slice of the walk, a bounded repair, and the reading of what is left.</summary>
  /// <param name="connection">An open connection, not in a transaction: each call commits on its own.</param>
  /// <param name="quotedSchema">The schema the digests live in, quoted as an identifier.</param>
  /// <param name="scanStreams">The most streams the walk visits this cycle.</param>
  /// <param name="maxRepairs">The most buckets this cycle repairs.</param>
  /// <param name="logger">Optional logger.</param>
  /// <param name="metrics">Optional metrics.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the cycle did and what is left.</returns>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The connection, the schema, the two bounds and the two reporting sinks are one call of the driver; the id-lane backfill's driver takes the same shape.")]
  public static async Task<DoubledDigestBucketRepairCycle> RunAsync(
      NpgsqlConnection connection, string quotedSchema, int scanStreams, int maxRepairs, ILogger? logger,
      StreamIntegrityMetrics? metrics, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(quotedSchema);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scanStreams);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRepairs);
    var log = logger ?? NullLogger.Instance;

    int visited;
    int marked;
    await using (var walk = new WhizbangNpgsqlCommand(
      $"SELECT visited, marked FROM {quotedSchema}.wh_mark_doubled_digest_buckets($1)", connection)) {
      walk.Parameters.AddWithValue(scanStreams);
      await using var reader = await walk.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      visited = reader.GetInt32(0);
      marked = reader.GetInt32(1);
    }

    var repaired = 0;
    var refused = 0;
    await using (var repair = new WhizbangNpgsqlCommand(
      "SELECT outcome, origin_service_id, scope_tenant, event_type, stream_id, stored_lo, stored_hi, stored_count, " +
      $"repaired_lo, repaired_hi, repaired_count FROM {quotedSchema}.wh_repair_doubled_digest_buckets($1, NOW())", connection)) {
      repair.Parameters.AddWithValue(maxRepairs);
      await using var reader = await repair.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var row = new TakenBucket(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetGuid(4),
          reader.GetInt64(5), reader.GetInt64(6), reader.GetInt32(7),
          reader.GetInt64(8), reader.GetInt64(9), reader.GetInt32(10));
        metrics?.DoubledDigestBucketRepairs.Add(1, new KeyValuePair<string, object?>("outcome", row.Outcome));
        if (row.Outcome == REPAIRED) {
          repaired++;
          LogRepaired(log, row.Origin, row.Tenant, row.Type, row.Stream, row.StoredLo, row.StoredHi, row.StoredCount,
            row.RepairedLo, row.RepairedHi, row.RepairedCount);
        } else if (StreamIntegrityMetrics.DoubledDigestBucketRefusals.Contains(row.Outcome)) {
          refused++;
          LogRefused(log, row.Outcome, row.Origin, row.Tenant, row.Type, row.Stream, row.StoredLo, row.StoredHi, row.StoredCount);
        }
      }
    }

    long pending;
    long refusedInAll;
    bool done;
    long? unwalked;
    await using (var counts = new WhizbangNpgsqlCommand(
      $"SELECT pending, refused, scan_done, unwalked FROM {quotedSchema}.wh_doubled_digest_bucket_counts()", connection)) {
      await using var reader = await counts.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      pending = reader.GetInt64(0);
      refusedInAll = reader.GetInt64(1);
      done = reader.GetBoolean(2);
      unwalked = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(3);
    }
    // #3223: every cycle the walk moved says how far it has got, so a walk that cannot finish is seen, not silent.
    if (visited > 0) {
      if (unwalked is long left) {
        LogWalked(log, visited, marked, left);
      } else {
        LogWalkedEveryStream(log, visited, marked);
      }
    }
    metrics?.UpdateDoubledDigestBuckets(pending, refusedInAll);
    metrics?.UpdateDoubledDigestBucketWalk(unwalked);
    return new DoubledDigestBucketRepairCycle(visited, marked, repaired, refused, pending, refusedInAll, done) { Unwalked = unwalked };
  }

  /// <summary>One bucket the repair took, as its row reads.</summary>
  private readonly record struct TakenBucket(string Outcome, Guid Origin, string Tenant, string Type, Guid Stream,
    long StoredLo, long StoredHi, int StoredCount, long RepairedLo, long RepairedHi, int RepairedCount);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Doubled digest buckets: the walk visited {Visited} stream(s) holding a rolled-off bucket and marked {Marked}, each a " +
              "rolled-off bucket on a wholly live stream whose digest is not its events' fold, as a restore before migration 1255 " +
              "left it; {Unwalked} rolled-off bucket(s) left to visit. The repair recomputes the marked ones in the background.")]
  private static partial void LogWalked(ILogger logger, int visited, int marked, long unwalked);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Doubled digest buckets: the walk visited {Visited} stream(s) and marked {Marked}, each a rolled-off bucket on a " +
              "wholly live stream whose digest is not its events' fold, as a restore before migration 1255 left it. It reads every " +
              "stream in turn until the framework index step has built the index of rolled-off buckets (#3223), then only those. " +
              "The repair recomputes the marked ones in the background.")]
  private static partial void LogWalkedEveryStream(ILogger logger, int visited, int marked);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property (bucket identity, stored and repaired lanes and counts).")]
  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Doubled digest bucket repaired: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}, stream {StreamId}. " +
              "Stored lanes {StoredLo}/{StoredHi} over {StoredCount} event(s), its oldest events counted twice by a restore before " +
              "migration 1255; its events fold to {RepairedLo}/{RepairedHi} over {RepairedCount}. The events folded out stay counted as " +
              "removed until their group's give-back takes them out where their cut put them.")]
  private static partial void LogRepaired(ILogger logger, Guid originServiceId, string tenantScope, string eventType, Guid streamId,
    long storedLo, long storedHi, int storedCount, long repairedLo, long repairedHi, int repairedCount);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property (reason, bucket identity, stored lanes and count).")]
  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Doubled digest bucket not repaired ({Reason}): origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}, " +
              "stream {StreamId}, stored lanes {StoredLo}/{StoredHi} over {StoredCount} event(s). Its difference from its events' " +
              "fold could not be verified as a double count, so nothing was written; it stays marked in wh_doubled_digest_buckets.")]
  private static partial void LogRefused(ILogger logger, string reason, Guid originServiceId, string tenantScope, string eventType,
    Guid streamId, long storedLo, long storedHi, int storedCount);
}
