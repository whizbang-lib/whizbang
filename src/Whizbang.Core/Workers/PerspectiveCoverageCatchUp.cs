// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// #3294: the bulk catch-up of one perspective's coverage gaps, run by the rebuild queue for a
/// <see cref="RebuildMode.CoverageCatchUp"/> operation. It walks the store's coverage gaps from the start in batches of
/// <see cref="StreamIntegrityOptions.CoverageCatchUpBatchStreams"/>, and hands the perspective's gap streams of each batch
/// to the rebuild handling as one rebuild of selected streams, so each batch is recorded in the operations ledger and runs
/// where a rebuild of those streams runs (their owners, with a multi-stream store). It ends at the end of the store.
/// </summary>
/// <remarks>
/// <para>
/// It does not starve live work: each batch is admitted as heavy work (<see cref="HEAVY_WORK_KIND"/>), and a busy server
/// ends the catch-up early, recorded with what it rebuilt, the gaps found before the server refused it included; the audit
/// queues another on a later lap if the perspective is still past the threshold. Cancellation, a stopping host, ends it between or inside batches like any rebuild, and the
/// rebuild queue hands the operation back, so the next start runs it again from the start of the store, where the streams
/// already repaired are no longer gaps.
/// </para>
/// <para>
/// The walk is one of the service's coverage walks (<see cref="PerspectiveCoverageWalk"/>, #3349): its statements are bounded by
/// events, one walk of the service runs at a time unless configured otherwise, and it holds no connection while it waits.
/// </para>
/// <para>
/// The walk resumes after each batch's last gap, so a gap no rebuild repairs is visited once per catch-up, never in a loop.
/// The rebuilder still refuses a state-based stream, and the batch's own ledger row records the refusal.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#a-large-backlog-is-caught-up-in-bulk</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageCatchUpTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.AuditRepair.cs:ABacklogPastTheCatchUpThreshold_IsRepairedInBulk_ThroughTheRebuildQueueAsync</tests>
internal static partial class PerspectiveCoverageCatchUp {
  /// <summary>The heavy-work kind each batch of a catch-up is admitted under.</summary>
  internal const string HEAVY_WORK_KIND = "coverage-catch-up";

  /// <summary>Runs the catch-up of <paramref name="perspectiveName"/> to the end of the store.</summary>
  /// <param name="services">The scope the operation runs in.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="origin">Who asked, under which request, and what each batch's rebuild may read of the archive.</param>
  /// <param name="cancellationToken">Stops the catch-up.</param>
  /// <returns>The streams handed to the batches' rebuilds; a failure when the host has no walk or no rebuild handling.</returns>
  internal static async Task<RebuildResult> RunAsync(
      IServiceProvider services, string perspectiveName, RebuildOrigin origin, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(perspectiveName);
    ArgumentNullException.ThrowIfNull(origin);
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var started = clock.GetTimestamp();
    var logger = services.GetService<ILogger<IntegrityAuditWorker>>() ?? NullLogger<IntegrityAuditWorker>.Instance;
    var coordinator = services.GetService<IWorkCoordinator>();
    var handler = services.GetService<IPerspectiveRebuildRequestHandler>();
    if (coordinator is null || handler is null) {
      LogCannotRun(logger, perspectiveName);
      return new RebuildResult(perspectiveName, 0, 0, clock.GetElapsedTime(started), false,
        "this host has no work coordinator or no rebuild handling, so no coverage gap can be found or rebuilt");
    }
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    var settle = TimeSpan.FromMinutes(options.AuditSettleWindowMinutes);
    var batchStreams = Math.Max(1, options.CoverageCatchUpBatchStreams);
    var limits = CoverageWalkLimits.From(options);
    var admission = services.GetService<IHeavyWorkAdmission>();
    var metrics = services.GetService<StreamIntegrityMetrics>();
    var progress = new Progress();
    PerspectiveCoverageGap? after = null;
    while (true) {
      cancellationToken.ThrowIfCancellationRequested();
      // #3349: the walk takes its turn among the service's walks and holds no connection while it waits; the lease it ends
      // with is held through the batch's rebuild.
      await using var walk = new PerspectiveCoverageWalk(coordinator, limits, HEAVY_WORK_KIND, admission, clock);
      var found = await walk.RunAsync(settle, batchStreams, after, from: null, cancellationToken).ConfigureAwait(false);
      var page = found.Gaps;
      await _rebuildBatchAsync(new Batch(handler, metrics, logger, perspectiveName, origin), page, progress, cancellationToken)
        .ConfigureAwait(false);
      if (found.Deferred) {
        LogDeferred(logger, perspectiveName, progress.Batches, progress.Streams, origin.RequestId);
        break;
      }
      if (page.Count < batchStreams) {
        LogFinished(logger, perspectiveName, progress.Batches, progress.Streams, origin.RequestId);
        break;
      }
      after = page[^1];
    }
    return new RebuildResult(perspectiveName, progress.Streams, 0, clock.GetElapsedTime(started), true, null) {
      StreamsRequested = progress.Streams,
    };
  }

  // One batch: the perspective's gap streams on the page, rebuilt as one rebuild of selected streams.
  private static async Task _rebuildBatchAsync(
      Batch batch, IReadOnlyList<PerspectiveCoverageGap> page, Progress progress, CancellationToken cancellationToken) {
    var (handler, metrics, logger, perspectiveName, origin) = batch;
    // The walk names each (stream, perspective) pair once, so the streams are distinct.
    Guid[] streams = [.. page.Where(g => string.Equals(g.PerspectiveName, perspectiveName, StringComparison.Ordinal)).Select(g => g.StreamId)];
    if (streams.Length == 0) {
      return;
    }
    await handler.HandleAsync(new RebuildPerspectiveCommand(
      PerspectiveNames: [perspectiveName],
      Mode: RebuildMode.SelectedStreams,
      IncludeStreamIds: streams,
      RequestId: TrackedGuid.New(),
      RequestedBy: origin.RequestedBy) { ArchivedData = origin.ArchivedData }, cancellationToken).ConfigureAwait(false);
    progress.Batches++;
    progress.Streams += streams.Length;
    metrics?.CoverageCatchUpStreams.Add(streams.Length, new KeyValuePair<string, object?>("perspective", perspectiveName));
    LogBatch(logger, perspectiveName, progress.Batches, streams.Length, progress.Streams, origin.RequestId);
  }

  /// <summary>What every batch of one catch-up shares.</summary>
  private sealed record Batch(
    IPerspectiveRebuildRequestHandler Handler, StreamIntegrityMetrics? Metrics, ILogger Logger, string PerspectiveName,
    RebuildOrigin Origin);

  private sealed class Progress {
    public int Batches { get; set; }
    public int Streams { get; set; }
  }

  [LoggerMessage(EventId = 107, Level = LogLevel.Information,
    Message = "Bulk coverage catch-up of perspective '{PerspectiveName}': batch {Batch} rebuilt {Streams} gap stream(s), " +
              "{TotalStreams} so far (request {RequestId}, #3294)")]
  private static partial void LogBatch(ILogger logger, string perspectiveName, int batch, int streams, int totalStreams, Guid? requestId);

  [LoggerMessage(EventId = 108, Level = LogLevel.Information,
    Message = "Bulk coverage catch-up of perspective '{PerspectiveName}' reached the end of the store: {Batches} batch(es), " +
              "{TotalStreams} gap stream(s) rebuilt (request {RequestId}, #3294)")]
  private static partial void LogFinished(ILogger logger, string perspectiveName, int batches, int totalStreams, Guid? requestId);

  [LoggerMessage(EventId = 109, Level = LogLevel.Warning,
    Message = "Bulk coverage catch-up of perspective '{PerspectiveName}' stopped early: the database server is too busy for " +
              "heavy work. It rebuilt {Batches} batch(es), {TotalStreams} gap stream(s); the audit queues another on a later " +
              "lap if the perspective is still past the threshold (request {RequestId}, #3294)")]
  private static partial void LogDeferred(ILogger logger, string perspectiveName, int batches, int totalStreams, Guid? requestId);

  [LoggerMessage(EventId = 110, Level = LogLevel.Error,
    Message = "Bulk coverage catch-up of perspective '{PerspectiveName}' cannot run: this host has no work coordinator or no " +
              "rebuild handling registered (#3294)")]
  private static partial void LogCannotRun(ILogger logger, string perspectiveName);
}
