// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>A framework index built concurrently after the migrations, never inside a migration's transaction.</summary>
/// <param name="Table">The table, unqualified.</param>
/// <param name="Name">The index name.</param>
/// <param name="Columns">The key, parenthesized, as <c>CREATE INDEX</c> takes it.</param>
/// <param name="Predicate">The partial-index predicate, or null.</param>
/// <param name="Comment">The index comment, or null.</param>
/// <param name="Replaces">An index this one supersedes (#2345), dropped concurrently once this one is valid; null for none.
/// A migration cannot rebuild an index on a large table, and a valid index under an existing name is never rebuilt, so a
/// changed index is built under a new name and the old one goes only after it can serve.</param>
/// <param name="Unique">Whether the index is unique (#3063: the perspective lives key a primary key is swapped onto).</param>
/// <docs>operations/infrastructure/migrations#indexes-built-after-the-migrations</docs>
public sealed record ConcurrentIndexDefinition(
  string Table, string Name, string Columns, string? Predicate, string? Comment = null, string? Replaces = null, bool Unique = false);

/// <summary>What one <see cref="ConcurrentIndexBuild.EnsureAsync"/> did.</summary>
/// <docs>operations/infrastructure/migrations#indexes-built-after-the-migrations</docs>
public enum ConcurrentIndexOutcome {
  /// <summary>The index was already there and valid.</summary>
  AlreadyValid,

  /// <summary>The index was built.</summary>
  Built,

  /// <summary>The table does not exist; nothing to index.</summary>
  TableAbsent,

  /// <summary>Another session holds the build; this one stepped aside.</summary>
  Busy,

  /// <summary>The build failed; no invalid index was left behind.</summary>
  Failed,
}

/// <summary>
/// Builds the framework indexes a migration must not build (#2092): an index on a large, write-heavy table, which a
/// <c>CREATE INDEX</c> inside the migration's transaction would hold every write to for the whole build. Each is built
/// with <c>CREATE INDEX CONCURRENTLY</c>, outside any transaction, so writes go on while it builds; reads that would use
/// it run without it until it is valid.
/// </summary>
/// <remarks>
/// <para>
/// Idempotent and restart-safe: a valid index is left alone, so once built each run is one catalog read. It runs on the
/// maintainer's turn (the maintenance step), so one instance builds; and while any index build is in progress on the
/// table (<c>pg_stat_progress_create_index</c>) it steps aside, because an invalid index under the name may then be that
/// build's work in progress. The view lists every database's builds and a relation id is unique only within its
/// database (two databases created from one template give a table the same id), so only this database's builds count. A build that races another for the name fails on the name and leaves that build alone: the
/// cleanup after a failure drops only an invalid index no build is working on.
/// </para>
/// <para>
/// A concurrent build that is interrupted (a crash, a cancellation, a failure reading the table) leaves an INVALID index
/// under the name, which every later <c>CREATE INDEX IF NOT EXISTS</c> would take for the index while no read could use
/// it. With no build in progress, an invalid index is a leftover: it is dropped concurrently and the index built again,
/// and a build that fails drops what it left before reporting.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/migrations#indexes-built-after-the-migrations</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ConcurrentIndexBuildTests.cs</tests>
public static partial class ConcurrentIndexBuild {
  // The predicate of the indexes over work rows still to be done.
  private const string PENDING_ROWS = "processed_at IS NULL";

  // The work tables several of the indexes below are built over.
  private const string INBOX_STATE_TABLE = "wh_inbox_state";
  private const string PERSPECTIVE_EVENTS_TABLE = "wh_perspective_events";

  /// <summary>
  /// The framework indexes built this way: the paced backfill's read of one type in commit order (#2092), the
  /// paced repair drain's count of the answers it is waiting for (#2184), and the claim's held-lanes walk over the inbox,
  /// rebuilt to cover chain_emitted_at in place of 167's index (#2345), the inbox leases by expiry in place of 162's
  /// priority-led index, so the claim reads only the leases that ran out (#2345), and the perspective claim's three
  /// indexes rebuilt with each queued row's stream version (#2800): the per-stream walk in the stream's version order in
  /// place of 161's index by id, the ordering probe per perspective in that order in place of 009's (which duplicated the
  /// unique key), and the window covering the version in place of 157's; and each of the inbox's three event intake lanes
  /// split in two (#2958): the rows with an intake owner by owner then arrival, so a claimer reads its own partitions' rows
  /// as one range, and the rows with none by arrival, in place of the arrival-ordered lanes of 150 and 167. Each row is in
  /// one of the two, so a write adds no index entry; PostgreSQL does not treat intake_owner IS NULL as fixing an owner-led
  /// index's leading key for ordering, which is why the rows with no owner have an index of their own. The first one's predicate also names
  /// <c>event_type IS NOT NULL</c>, which every row satisfies (the column is NOT NULL) but only a query filtering on the
  /// type implies, so the planner never offers it to a commit-sequence probe that names no type. Last, the inbox and outbox
  /// rows that carry a named-lock grant, by arrival and emission position, which the lock reaper's carried check walks from
  /// the position a grant recorded (#3185); a row that carries no grant has no entry in them.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PacedBackfillIndexTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerPendingCountSqlTests.cs:Count_OnceTheIndexIsBuilt_IsAnsweredFromItAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkPlanShapeTests.HeldInbox.cs:ClaimWork_ReofferingHeldInbox_WalksTheCoveringIndex_IndexOnlyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ConcurrentIndexBuildTests.Replaces.cs:TheHeldLanesIndex_IsRebuiltCovering_AndTheInboxStateKeepsItsIndexCountAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkPlanShapeTests.ExpiredLeases.cs:ClaimWork_RenewingExpiredLeases_ReadsThemThroughTheLeaseOrderIndexAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ConcurrentIndexBuildTests.PerspectiveStreamOrder.cs:ThePerspectiveClaimsIndexes_AreRebuiltWithTheStreamVersion_AndTheQueueKeepsItsIndexCountAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs:OnceTheIndexesAreBuilt_TheWalkAndItsProbesReadTheStreamOrderIndexesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockCarrierIndexTests.cs:TheCarrierIndexes_HoldOnlyRowsThatCarryAGrant_SoAnOrdinaryWriteAddsNoEntryAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockCarrierIndexTests.cs:TheInboxAndOutboxProbes_ReadOnlyTheCarriersWrittenSinceTheGrantAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyPickCostSqlTests.cs:APick_ReadsWhatItReturns_NotTheLedger_HoweverItIsPlannedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamLifecycleLedgerSqlTests.cs:WithTheOpenStreamIndexBuilt_AnAppendIsStillHeapOnly_InTheHourAndInTheNextAsync</tests>
  public static IReadOnlyList<ConcurrentIndexDefinition> FrameworkIndexes { get; } = [
    new ConcurrentIndexDefinition(
      "wh_event_store",
      "idx_event_store_type_commit_sequence",
      "(event_type, commit_sequence)",
      "commit_sequence IS NOT NULL AND event_type IS NOT NULL",
      "One type's stamped events in commit order (#2092): a paced backfill window reads from a commit sequence onward under a limit, and a window answer reads the type's head. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_integrity_ledger",
      "idx_integrity_ledger_answer_pending",
      "(answer_pending_until)",
      "answer_pending_until IS NOT NULL",
      "The repair-ledger buckets a request was sent for (#2184): the paced drain counts those still awaiting their answer, up to its cap, on every tick it has tokens to spend. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_held_lanes_covering",
      "(instance_id, (CASE WHEN priority <= 99 THEN 0 WHEN priority <= 199 THEN 1 WHEN priority <= 399 THEN 2 ELSE 3 END), "
        + "is_event, ((attempts = 0)), stream_id, received_at, message_id) "
        + "INCLUDE (priority, attempts, partition_number, status, lease_expiry, chain_emitted_at)",
      PENDING_ROWS,
      "Pending inbox rows by holder, priority bucket, kind, class, stream and arrival (#2345): claim_work's held-lanes walk reads every column it tests from here, chain_emitted_at included, so each probe is index-only and a held row it passes over costs no heap page. Replaces idx_inbox_state_held_lanes (167). Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_held_lanes"),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_lease_order",
      "(lease_expiry, received_at, message_id) INCLUDE (instance_id, priority, is_event, stream_id, partition_number, scheduled_for)",
      "processed_at IS NULL AND instance_id IS NOT NULL",
      "Leased pending inbox rows by lease expiry (#2345): the claim reaches only the leases that ran out, in the order it takes them, for the owner's renewal of its own, acquisition's two expired lanes and the expired guard. Replaces idx_inbox_state_expired (162), whose leading priority key made each of those reads walk every held row of the band. Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_expired"),
    new ConcurrentIndexDefinition(
      PERSPECTIVE_EVENTS_TABLE,
      "idx_perspective_stream_order",
      "(stream_id, (COALESCE(stream_version, -1)), event_id)",
      PENDING_ROWS,
      "Pending perspective work by stream in the stream's order (#2800): the claim walks a stream by (stream version, id), a row an older instance queued without a version first (versions start at 0). Every read by stream that used idx_perspective_stream_pending (161) is served from here. Replaces it. Built concurrently after the migrations.",
      Replaces: "idx_perspective_stream_pending"),
    new ConcurrentIndexDefinition(
      PERSPECTIVE_EVENTS_TABLE,
      "idx_perspective_stream_probe",
      "(stream_id, perspective_name, (COALESCE(stream_version, -1)), event_id)",
      PENDING_ROWS,
      "One perspective's pending work on a stream in the stream's order (#2800): the claim's ordering probe reads the rows of the perspective before one, by (stream version, id), as one range. Replaces idx_perspective_event_order (009), which duplicated the unique key uq_perspective_event, so every read that used it is served by that key. Built concurrently after the migrations.",
      Replaces: "idx_perspective_event_order"),
    new ConcurrentIndexDefinition(
      PERSPECTIVE_EVENTS_TABLE,
      "idx_perspective_event_urgency_versioned",
      "(priority, event_id) INCLUDE (event_work_id, stream_id, perspective_name, instance_id, lease_expiry, scheduled_for, partition_number, stream_version)",
      PENDING_ROWS,
      "Pending perspective work by urgency (157), covering each row's stream version (#2800): the claim's window reads the version its ordering probe compares without a heap fetch, so the window stays index-only. Replaces idx_perspective_event_urgency. Built concurrently after the migrations.",
      Replaces: "idx_perspective_event_urgency"),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_owner_intake_standard",
      "(intake_owner, received_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND is_event = TRUE AND priority >= 100 AND priority <= 199 AND intake_owner IS NOT NULL",
      "Pending standard-band inbox events with an intake owner, by owner then arrival (#2958): a claimer reads its own partitions' rows as one range (intake_owner = it). Rows with no intake owner are in idx_inbox_state_no_intake_standard, so each row is in one of the two. Replaces the single owner-led index idx_inbox_state_intake_standard where it was built. Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_intake_standard"),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_no_intake_standard",
      "(received_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND is_event = TRUE AND priority >= 100 AND priority <= 199 AND intake_owner IS NULL",
      "Pending standard-band inbox events with no intake owner (legacy mode, older writers, renumbered rows), by arrival (#2958): every claimer reads them as one range, and the oldest is one descent. PostgreSQL does not treat intake_owner IS NULL as fixing an owner-led index's leading key for ordering, so these rows have an index of their own. Replaces idx_inbox_state_pending_arrival_standard (150) with the same band predicate. Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_pending_arrival_standard"),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_owner_intake_background",
      "(intake_owner, received_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND is_event = true AND priority > 199 AND priority <= 399 AND intake_owner IS NOT NULL",
      "Pending background-band inbox events with an intake owner, by owner then arrival (#2958): a claimer reads its own partitions' rows as one range (intake_owner = it). Rows with no intake owner are in idx_inbox_state_no_intake_background, so each row is in one of the two. Replaces the single owner-led index idx_inbox_state_intake_background where it was built. Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_intake_background"),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_no_intake_background",
      "(received_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND is_event = true AND priority > 199 AND priority <= 399 AND intake_owner IS NULL",
      "Pending background-band inbox events with no intake owner (legacy mode, older writers, renumbered rows), by arrival (#2958): every claimer reads them as one range, and the oldest is one descent. PostgreSQL does not treat intake_owner IS NULL as fixing an owner-led index's leading key for ordering, so these rows have an index of their own. Replaces idx_inbox_state_pending_arrival_background (167) with the same band predicate. Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_pending_arrival_background"),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_owner_intake_idle",
      "(intake_owner, received_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND is_event = true AND priority > 399 AND intake_owner IS NOT NULL",
      "Pending idle-band inbox events with an intake owner, by owner then arrival (#2958): a claimer reads its own partitions' rows as one range (intake_owner = it). Rows with no intake owner are in idx_inbox_state_no_intake_idle, so each row is in one of the two. Replaces the single owner-led index idx_inbox_state_intake_idle where it was built. Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_intake_idle"),
    new ConcurrentIndexDefinition(
      INBOX_STATE_TABLE,
      "idx_inbox_state_no_intake_idle",
      "(received_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND is_event = true AND priority > 399 AND intake_owner IS NULL",
      "Pending idle-band inbox events with no intake owner (legacy mode, older writers, renumbered rows), by arrival (#2958): every claimer reads them as one range, and the oldest is one descent. PostgreSQL does not treat intake_owner IS NULL as fixing an owner-led index's leading key for ordering, so these rows have an index of their own. Replaces idx_inbox_state_pending_arrival_idle (167) with the same band predicate. Built concurrently after the migrations.",
      Replaces: "idx_inbox_state_pending_arrival_idle"),
    new ConcurrentIndexDefinition(
      "wh_outbox",
      "idx_outbox_owner_intake",
      "(intake_owner, created_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND coalesce_group IS NULL AND intake_owner IS NOT NULL",
      "Pending outbox rows with an intake owner, by owner then arrival (#2958): a claimer's outbox intake reads its own partitions' rows as one range. Rows with no intake owner are in idx_outbox_no_intake. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_outbox",
      "idx_outbox_no_intake",
      "(created_at, message_id) INCLUDE (stream_id, instance_id, lease_expiry, scheduled_for, partition_number)",
      "processed_at IS NULL AND coalesce_group IS NULL AND intake_owner IS NULL",
      "Pending outbox rows with no intake owner (legacy mode, older writers, renumbered rows, dead-letter recoveries), by arrival (#2958): every claimer reads them as one range. Replaces idx_outbox_pending_arrival (157), whose only reader is the claim's outbox intake window (OutboxArrivalIndexReadersTests). Built concurrently after the migrations.",
      Replaces: "idx_outbox_pending_arrival"),
    new ConcurrentIndexDefinition(
      PERSPECTIVE_EVENTS_TABLE,
      "idx_perspective_event_owner_intake",
      "(intake_owner, priority, event_id) INCLUDE (event_work_id, stream_id, perspective_name, instance_id, lease_expiry, scheduled_for, partition_number, stream_version)",
      "processed_at IS NULL AND intake_owner IS NOT NULL",
      "Pending perspective work with an intake owner, by owner then urgency (#2958): a claimer's perspective intake reads its own partitions' work as one range. Work with no intake owner is in idx_perspective_event_no_intake. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      PERSPECTIVE_EVENTS_TABLE,
      "idx_perspective_event_no_intake",
      "(priority, event_id) INCLUDE (event_work_id, stream_id, perspective_name, instance_id, lease_expiry, scheduled_for, partition_number, stream_version)",
      "processed_at IS NULL AND intake_owner IS NULL",
      "Pending perspective work with no intake owner (legacy mode, older writers, work a rewind or resequence queued again), by urgency (#2958), covering the stream version as idx_perspective_event_urgency_versioned did. Replaces it. Built concurrently after the migrations.",
      Replaces: "idx_perspective_event_urgency_versioned"),
    // #2970: a redelivery answer reads the origin's archive through, by position, one index range per named type or
    // stream in commit order under its limit, from the archive table and from the index of events archived into objects.
    new ConcurrentIndexDefinition(
      "wh_event_archive",
      "idx_event_archive_written_type_commit",
      "(event_type, commit_sequence)",
      ARCHIVED_HERE_WITH_A_POSITION,
      "The archived events this service wrote, one type in commit order (#2970): a redelivery answer reads a type's archived history through it under a limit. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_event_archive",
      "idx_event_archive_written_stream_commit",
      "(stream_id, commit_sequence)",
      ARCHIVED_HERE_WITH_A_POSITION,
      "The archived events this service wrote, one stream in commit order (#2970): a redelivery answer reads a named stream's archived history through it under a limit. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_archived_event_positions",
      "idx_archived_event_positions_type_commit",
      "(event_type, commit_sequence)",
      null,
      "The events archived into objects, one type in commit order (#2970): a redelivery answer finds a type's archived events through it under a limit, then reads only the objects holding them. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_archived_event_positions",
      "idx_archived_event_positions_stream_commit",
      "(stream_id, commit_sequence)",
      null,
      "The events archived into objects, one stream in commit order (#2970): a redelivery answer finds a named stream's archived events through it under a limit. Built concurrently after the migrations."),
    // #3185: passive renewal finds a pending row carrying a grant by the position the database gave it, from the position
    // the grant recorded, never by the time the row records (the writing host's clock). Only rows that carry a grant are
    // entries: any other write evaluates the predicate and adds nothing.
    new ConcurrentIndexDefinition(
      "wh_outbox",
      "idx_outbox_lock_carriers",
      "(emission_position)",
      CARRIES_A_LOCK_GRANT,
      "Outbox rows that carry a named-lock grant, by emission position (#3185): the lock reaper's carried check walks the rows emitted since a grant. A row that carries no grant has no entry. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_inbox",
      "idx_inbox_lock_carriers",
      "(arrival_position)",
      CARRIES_A_LOCK_GRANT,
      "Inbox rows that carry a named-lock grant, by arrival position (#3185): the lock reaper's carried check walks the rows that arrived since a grant. A row that carries no grant has no entry. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_stream_digests",
      "idx_stream_digests_rolled_off",
      "(stream_id)",
      "carried_at IS NOT NULL AND carried_lo IS NULL",
      "Digest buckets whose cut's carried detail rolled off, by stream (#3223): the walk that finds the buckets a restore before 1255 counted twice visits these alone (1520), so a pass is set by how many buckets rolled off, not by the size of the store. Built concurrently after the migrations."),
    new ConcurrentIndexDefinition(
      "wh_stream_digests",
      "idx_stream_digests_carried",
      "(origin_service_id, scope_tenant, event_type, stream_id)",
      "carried_at IS NOT NULL",
      "Digest buckets a cut ever carried into, by lane, tenant, type and stream (#3312): the check of one group's removed rows (1662) and the group's sums behind it (1319) read these alone, not every bucket of the group. Built concurrently after the migrations."),
    // #3383: the open streams by type and first append, never by their newest append: the ledger is written by every append,
    // which stays a heap-only update only while no index names a column it changes, in its key or in its predicate.
    new ConcurrentIndexDefinition(
      "wh_stream_lifecycle",
      "idx_stream_lifecycle_open_type",
      "(stream_type, first_appended_at)",
      "state = 'Active' AND sealed_at IS NULL AND disposition_due_at IS NULL",
      "The open streams with no disposition scheduled, by type and first append (#3383): the end-of-life pick and the count of what waits read each policy's streams from it (1835, 1830), and the streams recorded as another event of a run are looked up by it. No append changes a column it names, so an append's ledger update stays heap-only. Built concurrently after the migrations."),
  ];

  // #3185: the rows whose metadata carries any named-lock grant (some hop names whizbang.locks). The carried check in
  // _wh_lock_carried (1415) writes this text verbatim, so the planner can prove its walk is covered by the indexes.
  private const string CARRIES_A_LOCK_GRANT = """metadata @> '{"Hops":[{"md":{"whizbang.locks":[]}}]}'::jsonb""";

  // #2970: the archive table's rows this service wrote with a commit sequence: the only rows a redelivery answer serves.
  private const string ARCHIVED_HERE_WITH_A_POSITION = "origin_service_id IS NULL AND commit_sequence IS NOT NULL";

  /// <summary>Ensures <paramref name="index"/> exists in <paramref name="schema"/> and is valid, building it concurrently.</summary>
  /// <param name="connection">An open connection, outside any transaction, that the caller owns.</param>
  /// <param name="schema">The schema, unquoted.</param>
  /// <param name="index">The index.</param>
  /// <param name="commandTimeoutSeconds">The timeout for the build (0 waits as long as it takes); a concurrent build
  /// waits for every transaction older than it, then reads the table twice.</param>
  /// <param name="logger">Optional logger.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it did.</returns>
  public static async Task<ConcurrentIndexOutcome> EnsureAsync(
      NpgsqlConnection connection, string schema, ConcurrentIndexDefinition index, int commandTimeoutSeconds,
      ILogger? logger = null, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(schema);
    ArgumentNullException.ThrowIfNull(index);
    var log = logger ?? NullLogger.Instance;
    var state = await _stateAsync(connection, schema, index, cancellationToken).ConfigureAwait(false);
    if (state == IndexState.Valid) {
      await _dropReplacedAsync(connection, schema, index, commandTimeoutSeconds, log, cancellationToken).ConfigureAwait(false);
      return ConcurrentIndexOutcome.AlreadyValid;
    }
    if (state == IndexState.TableAbsent) {
      return ConcurrentIndexOutcome.TableAbsent;
    }
    if (state == IndexState.Building) {
      LogBusy(log, index.Name, schema);
      return ConcurrentIndexOutcome.Busy;
    }
    var outcome = await _buildAsync(connection, schema, index, state, commandTimeoutSeconds, log, cancellationToken).ConfigureAwait(false);
    if (outcome == ConcurrentIndexOutcome.Built) {
      await _dropReplacedAsync(connection, schema, index, commandTimeoutSeconds, log, cancellationToken).ConfigureAwait(false);
    }
    return outcome;
  }

  /// <summary>
  /// #2345: once <paramref name="index"/> is valid, drops the index it replaces, concurrently, when that one is still
  /// there. Never before: until the new index can serve, the reads that used the old one still need it. A run after the
  /// drop finds nothing to drop, one catalog read.
  /// </summary>
  private static async Task _dropReplacedAsync(
      NpgsqlConnection connection, string schema, ConcurrentIndexDefinition index, int commandTimeoutSeconds, ILogger log,
      CancellationToken cancellationToken) {
    if (index.Replaces is not { } replaced) {
      return;
    }
    await using (var exists = new WhizbangNpgsqlCommand("""
      SELECT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                     WHERE n.nspname = $1 AND c.relname = $2 AND c.relkind = 'i')
      """, connection)) {
      exists.Parameters.Add(new NpgsqlParameter { Value = schema });
      exists.Parameters.Add(new NpgsqlParameter { Value = replaced });
      if (!(bool)(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!) {
        return;
      }
    }
    await _executeAsync(connection, $"DROP INDEX CONCURRENTLY IF EXISTS {PgIdentifier.Quote(schema)}.{PgIdentifier.Quote(replaced)}",
      commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
    LogDroppedReplaced(log, replaced, schema, index.Name);
  }

  private static async Task<ConcurrentIndexOutcome> _buildAsync(
      NpgsqlConnection connection, string schema, ConcurrentIndexDefinition index, IndexState state,
      int commandTimeoutSeconds, ILogger log, CancellationToken cancellationToken) {
    var qualifiedIndex = $"{PgIdentifier.Quote(schema)}.{PgIdentifier.Quote(index.Name)}";
    try {
      if (state == IndexState.Invalid) {
        await _executeAsync(connection, $"DROP INDEX CONCURRENTLY IF EXISTS {qualifiedIndex}", commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        LogDroppedLeftover(log, index.Name, schema);
      }
      var where = index.Predicate is null ? string.Empty : $" WHERE {index.Predicate}";
      await _executeAsync(connection,
        $"CREATE {(index.Unique ? "UNIQUE " : "")}INDEX CONCURRENTLY {PgIdentifier.Quote(index.Name)} ON {PgIdentifier.Quote(schema)}.{PgIdentifier.Quote(index.Table)} {index.Columns}{where}",
        commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
      if (index.Comment is not null) {
        await _executeAsync(connection,
          $"COMMENT ON INDEX {qualifiedIndex} IS '{index.Comment.Replace("'", "''", StringComparison.Ordinal)}'",
          commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
      }
      LogBuilt(log, index.Name, schema, index.Table);
      return ConcurrentIndexOutcome.Built;
    } catch (PostgresException ex) {
      // Only an invalid index no build is working on is this build's leftover; another session's build in progress is
      // left alone.
      LogFailed(log, ex, index.Name, schema, index.Table);
      if (await _stateAsync(connection, schema, index, CancellationToken.None).ConfigureAwait(false) == IndexState.Invalid) {
        await _executeAsync(connection, $"DROP INDEX CONCURRENTLY IF EXISTS {qualifiedIndex}", commandTimeoutSeconds, CancellationToken.None).ConfigureAwait(false);
      }
      return ConcurrentIndexOutcome.Failed;
    }
  }

  private enum IndexState { Absent, Valid, Invalid, TableAbsent, Building }

  private static async Task<IndexState> _stateAsync(
      NpgsqlConnection connection, string schema, ConcurrentIndexDefinition index, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand("""
      SELECT CASE
        WHEN to_regclass(format('%I.%I', $1, $2)) IS NULL THEN 'table-absent'
        WHEN EXISTS (SELECT 1 FROM pg_stat_progress_create_index p
                     WHERE p.datid = (SELECT d.oid FROM pg_database d WHERE d.datname = current_database())
                       AND p.relid = to_regclass(format('%I.%I', $1, $2))) THEN 'building'
        ELSE COALESCE((SELECT CASE WHEN i.indisvalid THEN 'valid' ELSE 'invalid' END
                       FROM pg_class c
                       JOIN pg_namespace n ON n.oid = c.relnamespace
                       JOIN pg_index i ON i.indexrelid = c.oid
                       WHERE n.nspname = $1 AND c.relname = $3), 'absent')
      END
      """, connection);
    command.Parameters.Add(new NpgsqlParameter { Value = schema });
    command.Parameters.Add(new NpgsqlParameter { Value = index.Table });
    command.Parameters.Add(new NpgsqlParameter { Value = index.Name });
    var state = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    return state switch {
      "valid" => IndexState.Valid,
      "invalid" => IndexState.Invalid,
      "table-absent" => IndexState.TableAbsent,
      "building" => IndexState.Building,
      _ => IndexState.Absent,
    };
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
    Justification = "Identifiers are quoted by PgIdentifier from the framework's own definitions; the columns and predicate are framework constants.")]
  private static async Task _executeAsync(NpgsqlConnection connection, string sql, int commandTimeoutSeconds, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(sql, connection) { CommandTimeout = commandTimeoutSeconds };
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Index {Index} in {Schema} built concurrently on {Table}")]
  private static partial void LogBuilt(ILogger logger, string index, string schema, string table);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Index {Index} in {Schema}: dropped the invalid leftover of an interrupted concurrent build before building it again")]
  private static partial void LogDroppedLeftover(ILogger logger, string index, string schema);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Index {Replaced} in {Schema} dropped concurrently: {Index}, which replaces it, is valid")]
  private static partial void LogDroppedReplaced(ILogger logger, string replaced, string schema, string index);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Index {Index} in {Schema}: an index build is in progress on its table; this run steps aside")]
  private static partial void LogBusy(ILogger logger, string index, string schema);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Index {Index} in {Schema} on {Table} could not be built concurrently; reads that would use it run without it, and the next maintenance run tries again")]
  private static partial void LogFailed(ILogger logger, Exception exception, string index, string schema, string table);
}
