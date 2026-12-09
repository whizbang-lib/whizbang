// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// #2979: the consumer's two hooks for verified placement in the manifest compare. A table-level stream compare records
/// each bucket the origin's stored bucket matches as proven; and the answer to a single-epoch verification ask, recognized
/// by the request id the ask recorded, is settled here instead of being compared as an audit window.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs</tests>
internal static partial class VerifiedPlacementSettlement {
  /// <summary>
  /// Settles <paramref name="message"/> when it answers a verification ask: places the asked events when the epoch's fold
  /// here with them placed equals the origin's digest exactly, and otherwise places nothing and reports the epoch.
  /// </summary>
  /// <param name="services">The comparison's services; without a store connection nothing is settled.</param>
  /// <param name="options">The integrity options (the settle window).</param>
  /// <param name="message">The origin's answer.</param>
  /// <param name="logger">The receptor's logger.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>True when the answer is a verification answer, settled here (or dropped when it answers no outstanding ask:
  /// only verified placement asks a windowed type-level re-check); false to compare it as any answer.</returns>
  internal static async Task<bool> TrySettleAsync(IServiceProvider services, StreamIntegrityOptions options,
      IntegrityManifest message, ILogger logger, CancellationToken cancellationToken) {
    // Only a windowed type-level re-check with a request id can answer a verification ask; nothing else reads the store.
    if (!message.Recheck || message.Level != ManifestLevel.Types || message.ComputedThrough is not long until
        || message.RequestId is not Guid requestId || services.GetService<PostgresArchiveConnection>() is not { } database) {
      return false;
    }
    var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    var answer = new VerifiedPlacementAnswer(requestId, message.OriginServiceId, message.SinceSequence ?? 0, until, message.Digests,
      Whole: message.ChunkCount <= 1);
    var outcome = await new VerifiedPlacementStore(database).SettleAsync(answer,
      (int)TimeSpan.FromMinutes(options.AuditSettleWindowMinutes).TotalSeconds, now, cancellationToken).ConfigureAwait(false);
    if (outcome is null) {
      // Answered twice, or after a newer ask replaced its own: there is nothing left for it to settle.
      LogNoOutstandingAsk(logger, message.OriginServiceName, requestId);
      return true;
    }
    var origin = new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName);
    var metrics = services.GetService<StreamIntegrityMetrics>();
    metrics?.PlacementVerifications.Add(1, origin, new KeyValuePair<string, object?>("outcome", outcome.Outcome));
    if (outcome.Outcome == VerifiedPlacementStore.PLACED) {
      metrics?.EventsPlacedByVerification.Add(outcome.Placed, origin);
      LogPlaced(logger, outcome.Placed, message.OriginServiceName, outcome.Epoch, outcome.EventType, outcome.TenantScope);
    } else if (outcome.Outcome == VerifiedPlacementStore.NOT_VERIFIED) {
      LogNotVerified(logger, message.OriginServiceName, outcome.Epoch, outcome.EventType, outcome.TenantScope);
    }
    return true;
  }

  /// <summary>
  /// Records as proven each bucket a table-level stream compare found equal to the origin's stored bucket, where this
  /// service holds an event of it the origin answered unknown (the store decides which).
  /// </summary>
  /// <param name="services">The comparison's services; without a store connection nothing is recorded.</param>
  /// <param name="message">The origin's table-level stream answer.</param>
  /// <param name="matched">The origin's digests of the buckets that matched.</param>
  /// <param name="logger">The receptor's logger.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes once recorded.</returns>
  internal static async Task RecordProofsAsync(IServiceProvider services, IntegrityManifest message, List<StreamDigest> matched,
      ILogger logger, CancellationToken cancellationToken) {
    if (matched.Count == 0 || services.GetService<PostgresArchiveConnection>() is not { } database) {
      return;
    }
    var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    var proven = await new VerifiedPlacementStore(database).RecordProofsAsync(message.OriginServiceId, matched, now, cancellationToken)
      .ConfigureAwait(false);
    if (proven > 0) {
      LogProven(logger, proven, message.OriginServiceName);
    }
  }

  [LoggerMessage(EventId = 92, Level = LogLevel.Information,
    Message = "Placed {Count} event(s) held from '{OriginServiceName}' without a position it can give in epoch {Epoch} " +
              "({EventType}, tenant '{TenantScope}'): their stream matched the origin's digest, each lies between positioned " +
              "neighbours of the epoch, and the epoch's fold with them placed equals the origin's (#2979)")]
  private static partial void LogPlaced(ILogger logger, int count, string originServiceName, long epoch, string eventType, string tenantScope);

  [LoggerMessage(EventId = 93, Level = LogLevel.Warning,
    Message = "Did not place the events held from '{OriginServiceName}' in epoch {Epoch} ({EventType}, tenant '{TenantScope}'): " +
              "the origin's answer did not verify the epoch, so nothing was placed and the epoch stays unsettled; the reason " +
              "is recorded in wh_verified_placement_asks (#2979)")]
  private static partial void LogNotVerified(ILogger logger, string originServiceName, long epoch, string eventType, string tenantScope);

  [LoggerMessage(EventId = 95, Level = LogLevel.Debug,
    Message = "Integrity vs origin '{OriginServiceName}': a verification answer to request {RequestId} names no outstanding " +
              "placement ask (settled already, or replaced by a newer ask), so it is dropped (#2979)")]
  private static partial void LogNoOutstandingAsk(ILogger logger, string originServiceName, Guid requestId);

  [LoggerMessage(EventId = 94, Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': {Count} stream bucket(s) holding events it answered unknown match its " +
              "stored bucket, and are proven for verified placement (#2979)")]
  private static partial void LogProven(ILogger logger, int count, string originServiceName);
}
