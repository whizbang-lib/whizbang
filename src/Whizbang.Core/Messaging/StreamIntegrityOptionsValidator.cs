// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Rejects a <see cref="StreamIntegrityOptions.MaxRepairDrainBacklog"/> or a
/// <see cref="StreamIntegrityOptions.MaxRepairDrainAdmissionsPerComparison"/> (#2931) below one, and a
/// <see cref="StreamIntegrityOptions.RepairAnswerTimeoutMinutes"/> below one, and a re-attribution interval, batch size
/// or batches-per-pass bound below one (#2008), a paced backfill setting below one (#2092), an audit window cap below one
/// sequence or an audit window budget below one (#2107), an idle ledger re-check bound below one (#2115), a given-up re-arm wait below one minute or a cap below that wait (#2742), a negative outstanding repair-answer cap (#2184), and an unowned-type origin silence below one day (#2185), and a sealing or seal re-check limit below its floor (#2353), a coverage walk page below one stream (#3087), a coverage walk limit below its floor (#3349, #3382), where the options are read,
/// naming the configuration key.
/// </summary>
/// <remarks>
/// A bound of zero or less admits no deficit to the paced repair drain, so with auto-repair on nothing
/// is ever repaired and every comparison logs a deferral: a broken setting that reads as an unlucky
/// backlog. An answer timeout below one minute makes every requested bucket claimable again at once, which is the
/// re-asking storm the timeout exists to stop (#2029). Registered by <c>AddWhizbangWorkers</c> and checked at host start.
/// </remarks>
/// <docs>resilience/stream-integrity#repair-caps</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
public sealed class StreamIntegrityOptionsValidator : IValidateOptions<StreamIntegrityOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, StreamIntegrityOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    List<string> failures = [];
    if (options.MaxRepairDrainBacklog < 1) {
      failures.Add(
        $"Whizbang:StreamIntegrity:MaxRepairDrainBacklog must be at least 1 (was {options.MaxRepairDrainBacklog}); " +
        "it bounds the paced repair drain's backlog, and a bound below one would admit nothing to repair.");
    }
    if (options.RepairAnswerTimeoutMinutes < 1) {
      failures.Add(
        $"Whizbang:StreamIntegrity:RepairAnswerTimeoutMinutes must be at least 1 (was {options.RepairAnswerTimeoutMinutes}); " +
        "a requested bucket waits that long for its answer, and a timeout below one minute asks again at once.");
    }
    _atLeastOne(failures, "MaxRepairDrainAdmissionsPerComparison", options.MaxRepairDrainAdmissionsPerComparison,
      "it bounds the new deficit buckets one comparison adds to the paced repair drain, and a bound below one admits nothing to repair (#2931)");
    _atLeastOne(failures, "MaxCoverageWalkStreamsPerQuery", options.MaxCoverageWalkStreamsPerQuery,
      "it is the streams one query of the coverage walk visits, and a page below one stream walks nothing (#3087)");
    _atLeastOne(failures, "MaxCoverageWalkEventsPerQuery", options.MaxCoverageWalkEventsPerQuery,
      "it is the events one query of the coverage walk reads, and a page below one event reads nothing (#3349)");
    _atLeastOne(failures, "MaxConcurrentCoverageWalks", options.MaxConcurrentCoverageWalks,
      "it is the coverage walks the service runs at once, and a bound below one never lets one run (#3349)");
    _atLeastOne(failures, "CoverageWalkQueriesPerTurn", options.CoverageWalkQueriesPerTurn,
      "it is the queries a coverage walk runs before it rests, and a turn below one query reads nothing (#3349)");
    _positive(failures, "CoverageWalkTurnWait", options.CoverageWalkTurnWait,
      "it is how long a coverage walk that waits for its turn waits before it asks again, and an empty wait spins (#3349)");
    _positive(failures, "CoverageWalkBudgetPerAudit", options.CoverageWalkBudgetPerAudit,
      "it is how long one audit walks the store for coverage gaps, and an empty budget lets no walk get anywhere (#3382)");
    _positive(failures, "CoverageFullPassPeriod", options.CoverageFullPassPeriod,
      "it is how long after one full coverage pass began the next is due, and an empty period reads the whole store at every audit (#3496)");
    _atLeastOne(failures, "CoverageCatchUpBatchStreams", options.CoverageCatchUpBatchStreams,
      "it is the gaps one batch of a bulk coverage catch-up reads, and a batch below one repairs nothing (#3294)");
    _atLeastOne(failures, "ControlMessageTimeToLiveMinutes", options.ControlMessageTimeToLiveMinutes,
      "it is how long a directed integrity request lives at the broker, and below a minute it expires before its addressee reads it (#2078)");
    _notNegative(failures, "ControlMessageHeadroomBytes", options.ControlMessageHeadroomBytes,
      "it is the room kept under the transport's message size limit for the broker's headers (#3215)");
    _atLeastOne(failures, "ReattributionIntervalSeconds", options.ReattributionIntervalSeconds,
      "it is the wait between re-attribution passes, and a wait below one second spins the loop");
    _atLeastOne(failures, "ReattributionBatchSize", options.ReattributionBatchSize,
      "it is the rows one re-attribution batch scans, and a batch below one walks nothing");
    _atLeastOne(failures, "MaxReattributionBatchesPerPass", options.MaxReattributionBatchesPerPass,
      "it bounds one re-attribution pass, and a bound below one runs no batch");
    _atLeastOne(failures, "BackfillWindowSize", options.BackfillWindowSize,
      "it is the events one backfill window asks for, and a window below one asks for nothing (#2092)");
    _atLeastOne(failures, "BackfillEventsPerMinute", options.BackfillEventsPerMinute,
      "it is the backfill's pace, and a pace below one never affords a window (#2092)");
    _atLeastOne(failures, "BackfillMaxConcurrentWindows", options.BackfillMaxConcurrentWindows,
      "it bounds the backfill windows awaiting an answer, and a bound below one requests none (#2092)");
    _atLeastOne(failures, "BackfillMaxWindowAttempts", options.BackfillMaxWindowAttempts,
      "it is how often an unanswered window is asked, and below one no window is ever asked (#2092)");
    _atLeastOne(failures, "MaxAuditWindowSequences", options.MaxAuditWindowSequences,
      "it is the widest window one audit answer covers, and a window below one sequence covers nothing, so no seal could ever advance (#2107)");
    _atLeastOne(failures, "MaxAuditWindowsPerAudit", options.MaxAuditWindowsPerAudit,
      "it is the windows one audit walks against an origin, and an audit is at least its first window (#2107)");
    _atLeastOne(failures, "LedgerRecheckIntervalSeconds", options.LedgerRecheckIntervalSeconds,
      "it is the wait between idle ledger re-check ticks, and a wait below one second spins the loop (#2115)");
    _atLeastOne(failures, "LedgerRecheckRowsPerTick", options.LedgerRecheckRowsPerTick,
      "it bounds the ledger rows one re-check tick claims, and a bound below one re-checks nothing (#2115)");
    _atLeastOne(failures, "LedgerRecheckAfterMinutes", options.LedgerRecheckAfterMinutes,
      "it is how stale a row's report must be before it is re-checked, and below one minute a row just reported is asked again (#2115)");
    _atLeastOne(failures, "LedgerRecheckAnswerWaitMinutes", options.LedgerRecheckAnswerWaitMinutes,
      "it is how long an answered row's re-check ask waits for its answer to be compared before the row is asked again, and "
      + "below one minute it is asked again on every tick (#2903)");
    _atLeastOne(failures, "GivenUpRearmAfterMinutes", options.GivenUpRearmAfterMinutes,
      "it is how long a row repair gave up on waits before it is asked again, and below one minute it is asked again at once (#2742)");
    if (options.GivenUpRearmMaxMinutes < options.GivenUpRearmAfterMinutes) {
      failures.Add(
        $"Whizbang:StreamIntegrity:GivenUpRearmMaxMinutes must be at least GivenUpRearmAfterMinutes ({options.GivenUpRearmAfterMinutes}; " +
        $"was {options.GivenUpRearmMaxMinutes}); it caps a back-off that starts at GivenUpRearmAfterMinutes, and a lower cap would never let it grow (#2742).");
    }
    _atLeastOne(failures, "UnownedTypeOriginSilenceDays", options.UnownedTypeOriginSilenceDays,
      "it is how long an origin may be silent before its ledger rows for a type no service owns are forgotten, and below a "
      + "day an origin between two checkpoints would read as silent (#2185)");
    _atLeastOne(failures, "CompletionWindowMinutes", options.CompletionWindowMinutes,
      "it is the window the close ratio and the backlog ETA are computed over, and an empty window divides by nothing (#2261, #2317)");
    _atLeastOne(failures, "Sealing:EpochWidth", options.Sealing.EpochWidth,
      "it is how many sequence positions one sealed epoch covers, and an epoch below one position covers nothing (#2353)");
    _atLeastOne(failures, "Sealing:MaxClosuresPerCycle", options.Sealing.MaxClosuresPerCycle,
      "it bounds the epochs one maintenance cycle seals, and a bound below one seals nothing, so every audit keeps paying the full-history cost (#2353)");
    _atLeastOne(failures, "SealRecheck:MaxEpochsPerRun", options.SealRecheck.MaxEpochsPerRun,
      "it bounds the epochs one re-check run recomputes, and a bound below one re-checks nothing (#2353)");
    _positive(failures, "SealRecheck:Lookback", options.SealRecheck.Lookback,
      "it is how far back, by seal time, the re-check reaches, and an empty lookback reaches no epoch (#2353)");
    _positive(failures, "SealRecheck:RecheckEvery", options.SealRecheck.RecheckEvery,
      "it is how often one epoch may be re-checked, and an empty interval re-checks the same epochs on every run (#2353)");
    _positive(failures, "FullHistoryCompare:Lookback", options.FullHistoryCompare.Lookback,
      "it is how far back the full-history compare reaches, and an empty lookback compares nothing (#2361)");
    _positive(failures, "HealthLog:Interval", options.HealthLog.Interval,
      "it is how often the integrity health report is logged in full, and an empty interval logs it on every maintenance tick (#3164)");
    if (options.HealthLog.DegradedAfter < TimeSpan.Zero) {
      failures.Add(
        $"Whizbang:StreamIntegrity:HealthLog:DegradedAfter must not be negative (was {options.HealthLog.DegradedAfter}); " +
        "it is how long an integrity pair may stay pinned before health reports Degraded, and zero turns the check off (#3190).");
    }
    _positive(failures, "PairGuard:HaltedAlertAfter", options.PairGuard.HaltedAlertAfter,
      "it is how long a service pair may stay halted before the guard alerts, and an empty threshold alerts on every halt, "
      + "including the brief ones every rollout makes (#2362)");
    _atLeastOne(failures, "FullHistoryCompare:MaxPerRun", options.FullHistoryCompare.MaxPerRun,
      "it bounds the streams one compare run heals, and a bound below one heals nothing, so the pass never ends (#2361)");
    _atLeastOne(failures, "OriginPositionFill:BatchSize", options.OriginPositionFill.BatchSize,
      "it is the events one position request names, and a batch below one asks for nothing (#2544)");
    _atLeastOne(failures, "OriginPositionFill:MaxBatchesPerCycle", options.OriginPositionFill.MaxBatchesPerCycle,
      "it bounds the position requests one maintenance cycle sends, and a bound below one sends none (#2544)");
    _positive(failures, "OriginPositionFill:LapPause", options.OriginPositionFill.LapPause,
      "it is the pause before a finished walk asks again, and an empty pause re-asks every cycle (#2544)");
    _positive(failures, "OriginPositionFill:UnknownRecheckAfter", options.OriginPositionFill.UnknownRecheckAfter,
      "it is how long an unknown answer stands before the event is asked again, and an empty wait re-asks it every lap (#2701)");
    _atLeastOne(failures, "OriginPositionFill:UnknownAnswersBeforeResolution", options.OriginPositionFill.UnknownAnswersBeforeResolution,
      "it is how many unknown answers resolve an event, and a bound below one would resolve an event no origin was asked about (#2818)");
    _atLeastOne(failures, "OriginPositionFill:UnknownAnswersBeforePlacement", options.OriginPositionFill.UnknownAnswersBeforePlacement,
      "it is how many unknown answers let a digest place an event, and a bound below one would place an event its origin may be about to position (#3343)");
    if (!(options.OriginPositionFill.UnknownRecheckBackoffFactor > 1.0) || double.IsInfinity(options.OriginPositionFill.UnknownRecheckBackoffFactor)) {
      failures.Add(
        "Whizbang:StreamIntegrity:OriginPositionFill:UnknownRecheckBackoffFactor must be a finite number greater than 1 " +
        $"(was {options.OriginPositionFill.UnknownRecheckBackoffFactor.ToString(System.Globalization.CultureInfo.InvariantCulture)}); " +
        "it is how fast the wait grows between asks about an event its origin keeps answering unknown, and a factor of 1 or " +
        "less asks it again every recheck interval without end (#3015).");
    }
    _atLeastOne(failures, "OriginPositionFill:CatchUpBacklog", options.OriginPositionFill.CatchUpBacklog,
      "it is the backlog of one origin at which a cycle catches up, and a mark below one catches up on every cycle (#2817)");
    _atLeastOne(failures, "OriginPositionFill:CatchUpMaxBatchesPerCycle", options.OriginPositionFill.CatchUpMaxBatchesPerCycle,
      "it bounds the position requests one catching-up cycle sends, and a bound below one sends none (#2817)");
    _positive(failures, "OriginPositionFill:CatchUpTarget", options.OriginPositionFill.CatchUpTarget,
      "it is the time a catching-up backlog is sized to drain in, and an empty target cannot size a cycle (#2862)");
    _atLeastOne(failures, "OriginPositionFill:CatchUpMaxPendingRewinds", options.OriginPositionFill.CatchUpMaxPendingRewinds,
      "it is how many perspective rewinds may wait before a catching-up cycle keeps to the base budget, and a ceiling below one never catches up (#3008)");
    _atLeastOne(failures, "OriginPositionFill:MaxRowsReadPerBatch", options.OriginPositionFill.MaxRowsReadPerBatch,
      "it bounds the held rows one position request's batch reads, and a bound below one reads none (#2862)");
    _atLeastOne(failures, "OriginPositionFill:MaxPlacementAsksPerCycle", options.OriginPositionFill.MaxPlacementAsksPerCycle,
      "it bounds the verified-placement asks one maintenance cycle sends, and a bound below one sends none (#2979)");
    _atLeastOne(failures, "OriginPositionFill:PlacedChildReaskMaxRowsRead", options.OriginPositionFill.PlacedChildReaskMaxRowsRead,
      "it bounds the held events one placed-child re-ask reads, and a bound below one reads none, so no child is asked again (#3067)");
    _positive(failures, "OriginPositionFill:UnannouncedOriginWarnAfter", options.OriginPositionFill.UnannouncedOriginWarnAfter,
      "it is how long an origin that never announced it names ids may hold unresolved rows before it is named, and an empty age names it at once (#3070)");
    _atLeastOne(failures, "OriginPositionFill:HeldSubsetMaxCandidates", options.OriginPositionFill.HeldSubsetMaxCandidates,
      "it bounds the held events a held-subset search considers, and a bound below one searches none (#3071, #3075)");
    _atLeastOne(failures, "OriginPositionFill:HeldSubsetMaxCombinations", options.OriginPositionFill.HeldSubsetMaxCombinations,
      "it bounds the combinations a held-subset search evaluates, and a bound below one evaluates none (#3071, #3075)");
    _atLeastOne(failures, "OriginPositionFill:HeldSubsetMaxPairs", options.OriginPositionFill.HeldSubsetMaxPairs,
      "it bounds the pairs of held events a held-subset search by digest reads, and a bound below one reads none, so no epoch short by three or four is placed (#3243)");
    _atLeastOne(failures, "OriginPositionFill:SurplusAskMaxEventsPerBucket", options.OriginPositionFill.SurplusAskMaxEventsPerBucket,
      "it bounds the events of a sealed epoch's surplus bucket the origin is asked about, and a bound below one asks about none (#3266)");
    _positive(failures, "OriginPositionFill:PurgeEvidenceMargin", options.OriginPositionFill.PurgeEvidenceMargin,
      "it is how long before a purge a later event must have been stored to prove what the purge covered, and an empty margin proves it across an open transaction or two clocks (#3345)");
    if (!(options.OriginPositionFill.UnknownHeavyRatio > 0 && options.OriginPositionFill.UnknownHeavyRatio <= 1)) {
      failures.Add($"Whizbang:StreamIntegrity:OriginPositionFill:UnknownHeavyRatio must be greater than 0 and at most 1 (was {options.OriginPositionFill.UnknownHeavyRatio}); it is the share of unknown answers from which an origin is judged to answer unknown for nearly everything (#3086).");
    }
    _atLeastOne(failures, "OriginPositionFill:UnknownHeavyMinAnswers", options.OriginPositionFill.UnknownHeavyMinAnswers,
      "it is the fewest recent answers an origin's unknown share is judged over, and a sample below one judges on nothing (#3086)");
    _notNegative(failures, "OriginPositionFill:WalkBatchesPerTick", options.OriginPositionFill.WalkBatchesPerTick,
      "it is the position walk's requests on each maintenance tick, and 0 leaves the walk to the gated pass (#3217)");
    _atLeastOne(failures, "OriginPositionFill:MaxOutstandingWalkAsks", options.OriginPositionFill.MaxOutstandingWalkAsks,
      "it bounds the walk requests that wait for their answers to be filled, and a bound below one never lets a tick ask (#3217)");
    _positive(failures, "OriginPositionFill:OutstandingWalkAskExpiry", options.OriginPositionFill.OutstandingWalkAskExpiry,
      "it is how long a walk request whose answer never came holds the bound, and an empty expiry never holds it (#3217)");
    _atLeastOne(failures, "ArchivedPositionIndex:BatchSize", options.ArchivedPositionIndex.BatchSize,
      "it bounds the archived objects one maintenance cycle reads back, and a bound below one reads none, so their positions are never recorded (#2708)");
    _positive(failures, "ArchivedPositionIndex:MaxCycleDuration", options.ArchivedPositionIndex.MaxCycleDuration,
      "it is the time one maintenance cycle spends reading archived objects back, and an empty budget reads none (#2708)");
    _atLeastOne(failures, "DoubledDigestBucketRepair:ScanStreamsPerCycle", options.DoubledDigestBucketRepair.ScanStreamsPerCycle,
      "it bounds the streams one maintenance cycle walks to find buckets a restore before 1255 counted twice, and a bound below one walks none (#3072)");
    _atLeastOne(failures, "DoubledDigestBucketRepair:MaxRepairsPerCycle", options.DoubledDigestBucketRepair.MaxRepairsPerCycle,
      "it bounds the doubled buckets one maintenance cycle repairs, and a bound below one repairs none (#3072)");
    _atLeastOne(failures, "DoubledDigestBucketRepair:GroupsPerCycle", options.DoubledDigestBucketRepair.GroupsPerCycle,
      "it bounds the groups one maintenance cycle gives back and rebuilds removed rows for, and a bound below one takes none (#3074)");
    _atLeastOne(failures, "DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle", options.DoubledDigestBucketRepair.RemovedRowCheckRowsPerCycle,
      "it is the rows one maintenance cycle's removed-row walk checks, and a budget below one sets no pace (#3237)");
    _positive(failures, "DoubledDigestBucketRepair:RemovedRowCheckMaxDuration", options.DoubledDigestBucketRepair.RemovedRowCheckMaxDuration,
      "it is the time one maintenance cycle's removed-row walk runs for, and an empty bound sets no pace (#3312)");
    _atLeastOne(failures, "Exclusions:BatchSize", options.Exclusions.BatchSize,
      "it is the events one maintenance batch marks or unmarks, and a batch below one applies nothing (#2588)");
    _positive(failures, "Exclusions:LogRetention", options.Exclusions.LogRetention,
      "it is how long the exclusion audit log is kept, and an empty retention removes every entry as it is written (#2588)");
    _atLeastOne(failures, "LegacyCompositeChildren:MaxRowsRead", options.LegacyCompositeChildren.MaxRowsRead,
      "it is the rows one identification of legacy composite children reads of each source, and a bound below one reads none (#3184)");
    if (options.LegacyCompositeChildren.SampleSize is < 0 or > LegacyCompositeChildOptions.MAX_SAMPLE_SIZE) {
      failures.Add(
        $"Whizbang:StreamIntegrity:LegacyCompositeChildren:SampleSize must be from 0 to {LegacyCompositeChildOptions.MAX_SAMPLE_SIZE} " +
        $"(was {options.LegacyCompositeChildren.SampleSize}); it is the ids each group of legacy composite children names (#3184).");
    }
    if (options.Exclusions.InlineLimit < 0) {
      failures.Add(
        $"Whizbang:StreamIntegrity:Exclusions:InlineLimit must not be negative (was {options.Exclusions.InlineLimit}); " +
        "it is the most event ids a call marks at once, and 0 queues every call (#2588).");
    }
    if (options.MaxOutstandingRepairAnswers < 0) {
      failures.Add(
        $"Whizbang:StreamIntegrity:MaxOutstandingRepairAnswers must not be negative (was {options.MaxOutstandingRepairAnswers}); " +
        "it caps the repair answers awaited at once, and 0 turns the cap off (#2184).");
    }
    if (options.RepairReceptorLookback < TimeSpan.Zero) {
      failures.Add(
        $"Whizbang:StreamIntegrity:RepairReceptorLookback must not be negative (was {options.RepairReceptorLookback}); " +
        "it is how far back a repaired event can be proven never handled, and zero turns receptors on repair off (#2273).");
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static void _notNegative(List<string> failures, string key, long value, string reason) {
    if (value < 0) {
      failures.Add($"Whizbang:StreamIntegrity:{key} must be 0 or more (was {value}); {reason}.");
    }
  }

  private static void _atLeastOne(List<string> failures, string key, long value, string reason) {
    if (value < 1) {
      failures.Add($"Whizbang:StreamIntegrity:{key} must be at least 1 (was {value}); {reason}.");
    }
  }

  private static void _positive(List<string> failures, string key, TimeSpan value, string reason) {
    if (value <= TimeSpan.Zero) {
      failures.Add($"Whizbang:StreamIntegrity:{key} must be positive (was {value}); {reason}.");
    }
  }
}
