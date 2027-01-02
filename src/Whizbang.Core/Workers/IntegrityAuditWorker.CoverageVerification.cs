// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Workers;

/// <summary>
/// #3496: the audit's coverage half over a store that keeps what it verified. It reads what changed since the last audit, a
/// part of the full pass, and the open list, and says what is verified, what is open and how far the full pass is.
/// </summary>
/// <docs>resilience/stream-integrity#the-coverage-mark</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageAuditTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.CoverageVerification.cs</tests>
public sealed partial class IntegrityAuditWorker {
  /// <summary>
  /// Runs the verification and reports its state; returns what the open list's pairs were judged to be, for the page the
  /// rest of the audit plans and reports, or null when this audit did not get to the list.
  /// </summary>
  private async Task<CoverageWalkResult?> _verifyCoverageAsync(
      IPerspectiveCoverageVerification kept, CoverageAudit audit, CancellationToken cancellationToken) {
    var (services, coordinator, metrics, settle, maxGapReports, fullPassNow) = audit;
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    CoverageVerificationRun run;
    await using (var walk = new PerspectiveCoverageWalk(
        coordinator, CoverageWalkLimits.From(_options), COVERAGE_AUDIT, services.GetService<IHeavyWorkAdmission>(), clock)) {
      run = await new PerspectiveCoverageVerifier(kept, walk, coordinator, _options, clock)
        .RunAsync(settle, maxGapReports, _gapLedger.ResumeAfter, _gapLedger.ResumeFrom, fullPassNow, cancellationToken).ConfigureAwait(false);
    }
    metrics?.CoverageWalkQueries.Add(run.Queries);
    if (run.PassCompletedFrom is { } began) {
      var took = clock.GetUtcNow() - began;
      metrics?.CoverageLapsCompleted.Add(1);
      metrics?.CoverageLapDuration.Record(took.TotalSeconds);
      LogCoverageFullPassCompleted(_logger, took, run.PassPairsFound);
    }
    if (run.Deferred) {
      LogCoverageAuditDeferred(_logger);
    }
    if (await kept.ReadStatusAsync(cancellationToken).ConfigureAwait(false) is { } status) {
      var overdue = status.PassOverdueBy(_options.CoverageFullPassPeriod, clock.GetUtcNow());
      if (overdue > TimeSpan.Zero) {
        LogCoverageFullPassOverdue(_logger, _options.CoverageFullPassPeriod, overdue, _options.CoverageWalkBudgetPerAudit);
      }
      LogCoverageVerification(_logger, status, run.NewEvents, run.Queries);
      await _recordCoverageFactsAsync(services, coordinator, status.GapStreams, atLeast: !status.WholeStoreRead,
        (long)Math.Ceiling(overdue.TotalHours), cancellationToken).ConfigureAwait(false);
    }
    return run.Listed;
  }
}
