// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The consumer's norm for every collective apply (#3028 addendum A.3): its coverage of records that are not plain live
/// records, and its execution policy, which bounds and chunks the single set-based UPDATE over the cohort. A collective apply touches every row in scope in one operation, so left unbounded it
/// holds locks across the whole cohort for the whole duration (a production lock convoy). These knobs keep
/// each statement short and server-bounded.
/// </summary>
/// <remarks>
/// Layer 2 of the options (#3028 addendum A.3): registered with TryAdd by the core registration, bound from
/// <c>Whizbang:Collectives</c>, and complete, so it never holds <c>Inherit</c>. A <c>[CollectiveApplyFor]</c> handler (the
/// generated <c>CollectiveApplyEntry</c> carries its overrides) and the spec's per-apply <see cref="CollectiveApplyOptions"/>
/// override it field by field; <see cref="Resolve"/> merges them once per apply. Values flow into the driver adapters, which
/// run each batch in its own transaction: <c>SET LOCAL statement_timeout</c> (the only form that survives
/// PgBouncer transaction pooling) + a keyset <c>LIMIT</c> chunk.
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveDispatcherEFCoreIntegrationTests.cs:DispatchAsync_TakesExclusiveAdvisoryLockPerBatchAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveDispatcherEFCoreIntegrationTests.cs:DispatchAsync_WithStatementTimeout_BoundsApplyServerSideAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveDispatcherEFCoreIntegrationTests.cs:DispatchAsync_CohortLargerThanBatchSize_UpdatesAllInMultipleBatchesAsync</tests>
[Whizbang.Core.Configuration.RemovedConfigurationKey("Whizbang:Postgres:CollectiveApplyBatchSize", "Whizbang:Collectives:BatchSize")]
[Whizbang.Core.Configuration.RemovedConfigurationKey(
  "Whizbang:Postgres:CollectiveApplyStatementTimeoutSeconds", "Whizbang:Collectives:StatementTimeoutSeconds")]
[Whizbang.Core.Configuration.RemovedConfigurationKey(
  "Whizbang:Postgres:CollectiveReplaySpecCacheCapacity", "Whizbang:Collectives:ReplaySpecCacheCapacity")]
[Whizbang.Core.Configuration.RemovedConfigurationKey("Whizbang:Postgres:*:CollectiveApplyBatchSize", "Whizbang:Collectives:BatchSize")]
[Whizbang.Core.Configuration.RemovedConfigurationKey(
  "Whizbang:Postgres:*:CollectiveApplyStatementTimeoutSeconds", "Whizbang:Collectives:StatementTimeoutSeconds")]
[Whizbang.Core.Configuration.RemovedConfigurationKey(
  "Whizbang:Postgres:*:CollectiveReplaySpecCacheCapacity", "Whizbang:Collectives:ReplaySpecCacheCapacity")]
public sealed record CollectiveDefaults {
  /// <summary>The configuration section the defaults bind from.</summary>
  public const string SECTION = "Whizbang:Collectives";

  /// <summary>What an apply does with a soft-deleted record. Default <see cref="SoftDeletedRowTreatment.Apply"/>.</summary>
  public SoftDeletedRowTreatment SoftDeletedRows { get; set; } = SoftDeletedRowTreatment.Apply;

  /// <summary>What an apply does with a record archived with its stream. Default <see cref="AbsentRowTreatment.Defer"/>.</summary>
  public AbsentRowTreatment ArchivedRows { get; set; } = AbsentRowTreatment.Defer;

  /// <summary>What an apply does with a record evicted by row retention. Default <see cref="AbsentRowTreatment.Defer"/>.</summary>
  public AbsentRowTreatment EvictedRows { get; set; } = AbsentRowTreatment.Defer;

  /// <summary>How many pending applies one catch-up rewind folds before it commits and continues. Default 512.</summary>
  public int MaxCatchUpAppliesPerRewind { get; set; } = 512;

  /// <summary>
  /// Rows mutated per batched UPDATE (keyset <c>LIMIT</c>). Each batch is a short transaction so lock hold
  /// stays brief. Default 1000. Must be positive.
  /// </summary>
  public int BatchSize { get; set; } = 1000;

  /// <summary>
  /// Server-side <c>statement_timeout</c> (via <c>SET LOCAL</c>) applied to each batch transaction, in
  /// seconds. Null leaves the server/role default in place. When set, a runaway batch is canceled by
  /// Postgres itself — so a client timeout can never leave a zombie query running through PgBouncer.
  /// </summary>
  public int? StatementTimeoutSeconds { get; set; }

  /// <summary>
  /// When true (default), each apply batch takes an <em>exclusive</em> <c>pg_advisory_xact_lock</c> keyed on
  /// (table, scope), serializing collective applies that target the same table+scope — across all pods —
  /// instead of letting up to <c>MaxConcurrentPerspectives</c> of them convoy on the same rows. Disjoint
  /// scopes (e.g. different tenants) hash to different keys and still run concurrently.
  /// </summary>
  public bool SerializeApplies { get; set; } = true;

  // NOTE (§7): the btree expression index the apply's WHERE needs — the universal `((scope->>'t'))` tenant
  // envelope — is created at SERVICE STARTUP by the schema generator, not at apply time. An earlier design
  // had an `EnsureIndexes` knob that ran `CREATE INDEX IF NOT EXISTS` inside the apply hot path (taking a
  // SHARE lock on first apply per process); that was removed because index creation must never happen in a
  // live path. Cohort filters correlate by PK so need no extra index.

  /// <summary>
  /// How long a batch waits for the per-scope apply lock before giving up, in seconds.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The lock is held for one batch and released at its commit, so a wait is normally short. Without
  /// a bound the only limit was <see cref="StatementTimeoutSeconds"/>: a contended wait sat for the
  /// full statement timeout, the execution strategy then retried the batch, and the retry joined the
  /// back of the lock queue -- while the work lease, which is renewed only after progress, expired
  /// underneath it. The work was leased again and the wait counted toward dead-lettering, so
  /// contention turned into a reshuffling queue and apply latency of many minutes.
  /// </para>
  /// <para>
  /// Bounded, the wait fails in seconds with a named outcome instead, which a caller can tell apart
  /// from a broken apply. Null restores the old unbounded wait.
  /// </para>
  /// </remarks>
  public int? LockWaitSeconds { get; set; } = 30;

  /// <summary>
  /// How many more times a batch waits for its apply lock after a wait of <see cref="LockWaitSeconds"/> ends
  /// without it, renewing its work lease before each (#964). Zero gives up after the first wait.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A batch waiting behind another keeps its work: after each bounded wait it reports progress through the same
  /// per-batch callback the worker renews the lease from, so the lease outlives the wait and the work is not leased
  /// again underneath it, and the attempt count does not rise. With the default (five more waits of thirty
  /// seconds) a batch waits up to three minutes, about what the unbounded wait used to allow before its statement
  /// timeout, but holding its lease throughout. When every wait is used up the batch gives up with a
  /// <see cref="CollectiveApplyLockBusyException"/> that reports the total wait, which the worker treats as busy,
  /// not failed.
  /// </para>
  /// <para>
  /// An advisory lock has no queue: PostgreSQL wakes its waiters in no guaranteed order, so a waiting batch has no
  /// place in line to keep. Collectives that must apply in order carry an ordering key
  /// (<c>ICollectiveEvent.OrderingKey</c>); those wait in their key's queue, which a busy lock does not reorder.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveApplierIntegrationTests.cs:LockHeldElsewhere_RenewsTheLeaseWhileItWaits_ThenAppliesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveDispatcherEFCoreIntegrationTests.cs:DispatchAsync_WhileAnotherBatchHoldsTheLock_RenewsTheLeaseAndThenAppliesAsync</tests>
  public int LockWaitRenewals { get; set; } = 5;

  /// <summary>
  /// How many collectives' compiled specs one replay keeps for the rows after the first (#3048). Default 4096; zero keeps
  /// none, so every fold compiles its collective's predicate and setters again, as before the cache.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A rebuild or rewind folds each collective into every row it replays, and compiling a spec's expressions costs far
  /// more than running them. The replay compiles each collective once and keeps it, least recently used out, so a
  /// rebuild across many tenants holds no more than this many. A row folds its tenant's collectives in the same order on
  /// every row, so a tenant with more collectives for one model than this capacity evicts each before its next use and
  /// gains nothing: <c>whizbang.perspective.collective_replay.specs</c> shows it, its <c>compiled</c> count keeping pace
  /// with <c>reused</c>.
  /// </para>
  /// <para>
  /// The cache belongs to the scope's replay applier (one rebuild, or one drain group's rewinds), because a compiled spec
  /// holds the handler instance that scope resolved. A kept spec takes about 5.5 KB (4 KB on the interpreted path Native
  /// AOT takes), so the default bounds one replay's cache at about 22 MB.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#replay-compiles-each-collective-once</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:TheCache_KeepsTheMostRecentlyUsed_UpToItsCapacityAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACapacityOfZero_CompilesEveryFoldAsync</tests>
  public int ReplaySpecCacheCapacity { get; set; } = 4096;

  /// <summary>
  /// How many collective streams a replay reads the collectives of with one read. Default 1000. Must be at least 1.
  /// </summary>
  /// <remarks>
  /// A read makes its own copy of every collective it returns before the replay can take the copy another replay holds, so
  /// this bounds what one read holds of its own. A replay of a tenant with more collective streams reads them in several
  /// round trips.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayEventsTests.cs:AReplay_ReadsItsCollectiveStreams_ABatchAtATime_InTheSameOrderAsync</tests>
  public int ReplayCollectiveReadBatchSize { get; set; } = 1000;

  /// <summary>
  /// The most collectives a rebuild keeps while it folds one batch of rows, so the rows after the first fold them without
  /// reading them again, and the most compiled specs it keeps to fold them with. Default 25,000; past it, or at zero or
  /// less, each row reads the rest itself.
  /// </summary>
  /// <remarks>
  /// They are kept for one batch (<see cref="PerspectiveRebuildOptions.StreamReadBatchSize"/> streams), as the batch's own
  /// events are, and only while the store still lists them as it did when they were read. A kept collective weighs about
  /// 2 KB, most of it its hops, and its compiled spec about 5.5 KB (<see cref="ReplaySpecCacheCapacity"/>, which a
  /// rebuild raises to what its rows fold, up to this).
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayEventsTests.cs:TheRowsOfOneBatch_ReadEachCollectiveStreamOnceAsync</tests>
  public int MaxReplayCollectivesKept { get; set; } = 25_000;

  /// <summary>
  /// How many replays of one process read collectives at a time. Default 4; zero or less puts no bound on them.
  /// </summary>
  /// <remarks>
  /// Every rebuild and rewind of a model with collectives reads its tenant's collectives. Replays share one copy of each
  /// once it is read, so what is held twice is only what is being read: this many reads of
  /// <see cref="ReplayCollectiveReadBatchSize"/> streams. A replay waits for its turn holding no read of its own, and the
  /// bound covers the read alone, never the fold or the row's write.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayEventsTests.cs:ReplaysStartedTogether_ReadCollectives_AtMostTheBoundAtATimeAsync</tests>
  public int MaxConcurrentReplayCollectiveReads { get; set; } = 4;

  /// <summary>
  /// How many applies one rewind may decide again after a history change (#3028 I3) before it warns, naming the row.
  /// Default 1000. Every count is recorded in <c>whizbang.collective.redecisions_per_rewind</c>; the rewind decides them
  /// all either way, since it is one unit.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveStampedReplayTests.cs:ARewindThatDecidesAgain_RecordsHowMany_AndWarnsNamingTheRow_AboveTheThresholdAsync</tests>
  public int RedecisionWarnThreshold { get; set; } = 1000;

  /// <summary>
  /// The most stamps one batch of the stamp prune deletes, and the most stream ledger rows it reads (#3028 D4, bounds
  /// row 8). One batch is one transaction. Default 1000. Must be at least 1.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_RefusesAboveTheFloor_AndStopsAtItsBudgetAsync</tests>
  public int StampPruneBatchSize { get; set; } = 1000;

  /// <summary>
  /// The most batches one maintenance cycle of the stamp prune runs (#3028 D4, bounds row 8); the next cycle resumes at
  /// the prune's cursor. Default 50 (about 50,000 stamps a cycle at the default batch). Must be at least 1.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_RefusesAboveTheFloor_AndStopsAtItsBudgetAsync</tests>
  public int StampPruneMaxBatchesPerCycle { get; set; } = 50;

  /// <summary>
  /// How many records one page of a recapture's delta replays and compares (#3028 addendum A.6, bounds row 15). The pass
  /// holds one page at a time and commits its flags, counts and cursor with each page. Default 1000. Must be positive.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs:TheDelta_HoldsOnePageAtATime_AndResumesAtItsCursorAsync</tests>
  public int RecaptureBatchSize { get; set; } = 1000;

  /// <summary>
  /// How many pages of a recapture's delta, or of the legacy settling pass, one cycle runs before it returns (#3028
  /// addendum section B, rows 5 and 15). The pass resumes at its stored cursor on the next cycle. Default 50. Must be
  /// positive.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs:TheDelta_HoldsOnePageAtATime_AndResumesAtItsCursorAsync</tests>
  public int MaxBatchesPerCycle { get; set; } = 50;

  /// <summary>
  /// How many applies one process remembers having compared with today's code and defaults (#3028 addendum A.5, bounds
  /// row 13): each apply is compared once per process, the first time a replay folds it. Past this many the memory starts
  /// again, so an apply may be compared, and reported, once more. Default 65536; zero compares on every fold.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs:ARebuildOfManyRows_ComparesEachApplyOnceAsync</tests>
  public int FingerprintCheckCapacity { get; set; } = 65536;

  /// <summary>
  /// The most recorded applies the startup drift report counts under one changed handler or default (#3028 addendum A.5,
  /// bounds row 14): one capped count each, reported as "at least" this many when it reaches the cap. Default 10000. Must
  /// be positive.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs:AChangedHandler_IsReportedOnce_WithACappedCountAsync</tests>
  public int DriftReportCountCap { get; set; } = 10000;

  /// <summary>
  /// The framework default policy, a new instance on every call. A method, not a property: the configuration binder binds
  /// a type's properties, so a shared default reachable as one could be changed by a key under
  /// <c>Whizbang:Collectives:Default</c>, and the binder recursed into it.
  /// </summary>
  /// <returns>The built-in defaults.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDefaultsStartupValidationTests.cs:ADefaultSubsection_NeitherChangesTheBuiltInDefaults_NorIsBoundAsync</tests>
  public static CollectiveDefaults BuiltIn() => new();

  /// <summary>
  /// The policy for one handler's apply: this policy with the handler's <c>[CollectiveApplyFor]</c>
  /// overrides folded on. An override of <c>0</c> inherits this policy's value.
  /// </summary>
  /// <remarks>
  /// <see cref="SerializeApplies"/> and the lock-wait knobs stay global: exclusive serialization is not a
  /// per-handler choice.
  /// </remarks>
  /// <param name="entry">The handler's apply entry, carrying its overrides.</param>
  /// <returns>The effective policy for that handler's apply.</returns>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDefaultsTests.cs</tests>
  public CollectiveDefaults For(CollectiveApplyEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return this with {
      BatchSize = entry.BatchSizeOverride > 0 ? entry.BatchSizeOverride : BatchSize,
      StatementTimeoutSeconds = entry.StatementTimeoutSecondsOverride > 0
        ? entry.StatementTimeoutSecondsOverride
        : StatementTimeoutSeconds,
    };
  }

  /// <summary>
  /// The options one apply runs with (#3028 addendum A.3): every field taken from <paramref name="perApply"/> when it sets
  /// it, else from the handler's <paramref name="entry"/>, else from these defaults. Resolved once per apply, when the
  /// handler returns its spec, and recorded on the apply, so no replay ever resolves it again.
  /// </summary>
  /// <param name="entry">The handler's apply entry, carrying its attribute's overrides.</param>
  /// <param name="perApply">The spec's per-apply options; null inherits everything.</param>
  /// <returns>The resolved options, every field set.</returns>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveOptionsResolutionTests.cs</tests>
  public ResolvedCollectiveOptions Resolve(CollectiveApplyEntry entry, CollectiveApplyOptions? perApply) {
    ArgumentNullException.ThrowIfNull(entry);
    var apply = perApply ?? CollectiveApplyOptions.Inherit;
    return new ResolvedCollectiveOptions(
      ResolvedCollectiveOptions.CURRENT_VERSION,
      _first(apply.SoftDeletedRows, entry.SoftDeletedRowsOverride, SoftDeletedRows),
      _first(apply.ArchivedRows, entry.ArchivedRowsOverride, ArchivedRows),
      _first(apply.EvictedRows, entry.EvictedRowsOverride, EvictedRows),
      _firstPositive(apply.BatchSize, entry.BatchSizeOverride) ?? BatchSize,
      _firstPositive(apply.StatementTimeoutSeconds, entry.StatementTimeoutSecondsOverride) ?? StatementTimeoutSeconds);
  }

  // The first layer that sets the treatment; Inherit (the zero value) sets nothing.
  private static T _first<T>(T perApply, T handler, T defaults) where T : struct, Enum {
    if (!EqualityComparer<T>.Default.Equals(perApply, default)) {
      return perApply;
    }
    return !EqualityComparer<T>.Default.Equals(handler, default) ? handler : defaults;
  }

  // The first positive knob of the apply and the handler; a value below one inherits.
  private static int? _firstPositive(int? perApply, int handler) {
    if (perApply is > 0) {
      return perApply;
    }
    return handler > 0 ? handler : null;
  }

  /// <summary>
  /// Refuses defaults that are not complete: layer 2 never inherits, so <c>Inherit</c> in a treatment, or a batch size
  /// below one, is a configuration error; so is a stamp-prune bound below one.
  /// </summary>
  /// <exception cref="InvalidOperationException">A treatment is <c>Inherit</c>, or the batch size or a stamp-prune bound is
  /// below one.</exception>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveOptionsResolutionTests.cs</tests>
  public void Validate() {
    if (SoftDeletedRows == SoftDeletedRowTreatment.Inherit || ArchivedRows == AbsentRowTreatment.Inherit
        || EvictedRows == AbsentRowTreatment.Inherit) {
      throw new InvalidOperationException(
        $"{SECTION}: SoftDeletedRows, ArchivedRows and EvictedRows must each name a treatment; the consumer's defaults never inherit.");
    }
    if (BatchSize < 1) {
      throw new InvalidOperationException($"{SECTION}:BatchSize must be at least 1, was {BatchSize}.");
    }
    // #3028 D4: a bound of nothing prunes nothing, ever, and stamps grow without end.
    if (StampPruneBatchSize < 1) {
      throw new InvalidOperationException($"{SECTION}:StampPruneBatchSize must be at least 1, was {StampPruneBatchSize}.");
    }
    if (StampPruneMaxBatchesPerCycle < 1) {
      throw new InvalidOperationException(
        $"{SECTION}:StampPruneMaxBatchesPerCycle must be at least 1, was {StampPruneMaxBatchesPerCycle}.");
    }
    _requirePositive(RecaptureBatchSize, nameof(RecaptureBatchSize));
    _requirePositive(MaxBatchesPerCycle, nameof(MaxBatchesPerCycle));
    _requirePositive(DriftReportCountCap, nameof(DriftReportCountCap));
    _requirePositive(ReplayCollectiveReadBatchSize, nameof(ReplayCollectiveReadBatchSize));
  }

  // A bound of a background pass: zero or less would stall the pass or count nothing.
  private static void _requirePositive(int value, string name) {
    if (value < 1) {
      throw new InvalidOperationException($"{SECTION}:{name} must be at least 1, was {value}.");
    }
  }
}

/// <summary>
/// Validates <see cref="CollectiveDefaults"/> when the host starts (<see cref="CollectiveDefaults.Validate"/>), so a bad
/// <c>Whizbang:Collectives</c> fails fast instead of at the first collective apply.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDefaultsStartupValidationTests.cs</tests>
internal sealed class CollectiveDefaultsValidator : Microsoft.Extensions.Options.IValidateOptions<CollectiveDefaults> {
  /// <inheritdoc/>
  public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, CollectiveDefaults options) {
    try {
      options.Validate();
      return Microsoft.Extensions.Options.ValidateOptionsResult.Success;
    } catch (InvalidOperationException ex) {
      return Microsoft.Extensions.Options.ValidateOptionsResult.Fail(ex.Message);
    }
  }
}
