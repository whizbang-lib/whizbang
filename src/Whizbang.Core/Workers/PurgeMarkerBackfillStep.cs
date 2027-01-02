// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Workers;

/// <summary>
/// Writes the purge markers that rows purged before markers existed never got (#2314), so the companion cleanup (#2294)
/// can remove their cursor and snapshots.
/// </summary>
/// <remarks>
/// <para>
/// A missing row is marked only when the generator proves it was purged: its cursor's last event is a type whose Apply
/// on that perspective can only purge (<see cref="PerspectiveRegistrationInfo.UnconditionalPurgeEventTypes"/>). A row can
/// also be missing because it was never created, because an older build evicted it, or because its stream still has work
/// to apply; a marker on any of those makes the runner skip the stream's later events. So a conditional purge from before
/// markers existed is never backfilled, and those rows keep their cursor and snapshots, as before.
/// </para>
/// <para>
/// A cycle reads pages of <see cref="BATCH_SIZE"/> cursors until nothing is left or it has run for 30 seconds (#3396). The
/// store keeps its place, so the next cycle goes on from there, in this process or another. The cycle that finishes the
/// backfill reports how many missing rows it left unmarked. The store then reads no cursor again until the purging types
/// change.
/// </para>
/// </remarks>
/// <param name="logger">The step's logger.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PurgeMarkerBackfillStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.cs</tests>
public sealed partial class PurgeMarkerBackfillStep(ILogger<PurgeMarkerBackfillStep> logger) : IMaintenanceStep {
  /// <summary>The most cursors one statement reads (#3396).</summary>
  public const int BATCH_SIZE = 5000;

  /// <summary>The most missing rows a store that keeps no place counts for the report.</summary>
  public const int COUNT_CAP = 10000;

  // How long a cycle goes on starting pages: it holds one of the cycle's slots for heavy work.
  private static readonly TimeSpan _cycleBudget = TimeSpan.FromSeconds(30);

  private readonly ILogger<PurgeMarkerBackfillStep> _logger = ArgumentGuard.NotNull(logger);
  private volatile bool _done;

  /// <inheritdoc />
  public string Name => "purge-marker-backfill";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    if (_done
        || services.GetService<IPerspectiveRunnerRegistry>() is not { } registry
        || services.GetService<IPerspectivePurgeMarkerStore>() is not { } store) {
      return;
    }
    (string PerspectiveName, string EventType)[] purging = [.. registry.GetRegisteredPerspectives()
      .SelectMany(p => p.UnconditionalPurgeEventTypes.Select(t => (p.ClrTypeName, t)))];
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var started = clock.GetTimestamp();
    var marked = 0;
    PurgeMarkerBackfillPage page;
    try {
      do {
        page = await store.BackfillPageAsync(purging, BATCH_SIZE, cancellationToken).ConfigureAwait(false);
        marked += page.Marked;
      } while (!page.Finished && clock.GetElapsedTime(started) < _cycleBudget);
    } finally {
      // A page that fails loses nothing the pages before it wrote.
      if (marked > 0) {
        LogMarked(_logger, marked);
      }
    }
    _done = page.Finished;
    if (page.LeftUnmarked > 0) {
      LogLeftUnmarked(_logger, page.LeftUnmarked);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Purge-marker backfill: {Marked} purge marker(s) written for rows purged before markers existed; the maintenance cycle now removes their cursors and snapshots")]
  static partial void LogMarked(ILogger logger, int marked);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Purge-marker backfill done: {Unmarked} missing row(s) keep their cursor and snapshots, because their last event can leave a row in place (a conditional purge, or a row never created), so a marker could skip later events")]
  static partial void LogLeftUnmarked(ILogger logger, long unmarked);
}
