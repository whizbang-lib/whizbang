// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Postgres;

/// <summary>How a framework table is kept (#2354).</summary>
/// <docs>operations/infrastructure/operational-retention#every-table-is-classified</docs>
public enum OperationalTableClass {
  /// <summary>
  /// Kept: correctness depends on it. Bounded by lanes, types, epochs, streams, instances, configuration or work in
  /// flight, never by events or by time running.
  /// </summary>
  State = 0,

  /// <summary>Operational record of work done: kept for a resting period so it can be investigated, then removed.</summary>
  Rolling = 1,
}

/// <summary>One framework table and how it is kept (#2354).</summary>
/// <param name="Name">The table name, without the schema.</param>
/// <param name="Class">State or Rolling.</param>
/// <param name="Bound">What bounds it: for State, the key set it grows with; for Rolling, what removes its rows.</param>
/// <param name="Category">The retention category of a Rolling table; null for State.</param>
/// <param name="SweptHere">
/// True when the operational retention sweep (<c>wh_sweep_operational_retention</c>) removes its rows by
/// <see cref="Category"/>. False for a Rolling table another mechanism already bounds with a setting of its own, which
/// keeps that setting.
/// </param>
/// <docs>operations/infrastructure/operational-retention#every-table-is-classified</docs>
public sealed record OperationalTable(
  string Name, OperationalTableClass Class, string Bound, OperationalCategory? Category = null, bool SweptHere = false);

/// <summary>
/// Every framework table, classified as <see cref="OperationalTableClass.State"/> or
/// <see cref="OperationalTableClass.Rolling"/> (#2354).
/// </summary>
/// <remarks>
/// <para>
/// Cleanup and integrity keep records about their own work: ledgers, logs, attempt and delivery records, reports,
/// finished queue rows. Those that are never removed grow with time, so the bookkeeping itself adds growth as the system
/// scales. This registry is where each table says which kind it is, and the guard test
/// (<c>OperationalTableRegistryGuardTests</c>) fails the build when a table in the migrated schema is missing here, or
/// when an entry names a table the schema no longer has. A new operational table therefore cannot ship without a
/// retention rule.
/// </para>
/// <para>
/// Perspective tables (<see cref="PERSPECTIVE_PREFIX"/>) are application read models and State by definition; their
/// names are chosen by the application, so they are matched by prefix. Partitions are classified through their parent.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/operational-retention#every-table-is-classified</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalTableRegistryGuardTests.cs</tests>
public static class OperationalTableRegistry {
  /// <summary>The prefix of perspective tables, which are State: application read models, named by the application.</summary>
  public const string PERSPECTIVE_PREFIX = "wh_per_";

  private const string WORK_IN_FLIGHT_REMOVED_ON_COMPLETION = "work in flight: removed on completion";

  private static OperationalTable _state(string name, string bound) => new(name, OperationalTableClass.State, bound);

  private static OperationalTable _rolling(string name, OperationalCategory category, string bound, bool sweptHere = false) =>
    new(name, OperationalTableClass.Rolling, bound, category, sweptHere);

  /// <summary>Every framework table, in name order.</summary>
  public static IReadOnlyList<OperationalTable> Tables { get; } = [
    _state("wh_active_streams", "live streams; an owner gone or idle past abandoned_stream_hours is released"),
    _rolling("wh_advisory_ledger", OperationalCategory.Reports,
      "a finding no scan touched for the Reports retention is removed (#2359); one still detected is touched every scan", sweptHere: true),
    _state("wh_apply_fold_watermarks", "streams; removed with the stream"),
    _state("wh_apply_paths", "distinct apply-path signatures, bounded by the code's shape"),
    _state("wh_archive_locations", "configuration: one row per archive location"),
    _state("wh_archive_manifest", "archived streams; removed on restore or delete"),
    _state("wh_archive_object_copies", "archived objects: one row per object per location holding a copy, removed with its manifest row (#2870)"),
    _state("wh_archive_object_deletions", "work in flight: blob deletions owed, removed once storage confirms"),
    _rolling("wh_archive_restore_requests", OperationalCategory.Queues,
      "Restored requests are removed after the Queues retention; Pending, Restoring and Failed are work and back-pressure, and stay",
      sweptHere: true),
    _state("wh_archived_carried_candidates",
      "archived events: received events read from a stream's objects, removed once the stream's last object is read or with its object's manifest row (#2727)"),
    _state("wh_archived_event_positions", "archived events: one row per event archived to an object store, removed with its object's manifest row (#2701)"),
    _state("wh_bootstrap_closure", "configuration: the migration bootstrap marker"),
    _state("wh_carried_slots", "per lane, each superseding key a cut carried: one row per key and lane, removed when the carried copy is restored (#2865)"),
    _state(CollectiveTables.ABSENCES,
      "records away from the covered set: one row per departure, open until the record returns and catches up (#3028)"),
    _rolling(CollectiveTables.APPLY_PROGRESS, OperationalCategory.Deliveries, "own retention: collective_apply_progress_retention_days (7)"),
    _state(CollectiveTables.HANDLER_FINGERPRINTS,
      "configuration: one row per collective handler, and one for the defaults, as the startup drift report last saw them (#3028)"),
    _state(CollectiveTables.LEGACY_SETTLES, "one row per legacy settling pass of a model; at most one open per model (#3028 D5)"),
    _state(CollectiveTables.MODELS, "configuration: one row per perspective model a collective has stamped (#3028)"),
    _state("wh_collective_ordering_heads", "ordering keys in use; idle keys go after collective_ordering_head_retention_days"),
    _state(CollectiveTables.RECAPTURE_APPLIES,
      "one row per apply a recapture pass decides again, deleted with its pass (#3028)"),
    _state(CollectiveTables.RECAPTURES, "one row per recapture pass of a model; at most one open per model (#3028)"),
    _state(CollectiveTables.RETENTION_LOSSES,
      "operator decisions: one row per apply a forced purge of a collective's stream took (#3028 D8); rare, kept as the loss report"),
    _state(CollectiveTables.STAMPS,
      "records and collective applies: one row per record an apply reached, kept to the record's replay floor (#3028)"),
    _state(CollectiveTables.STAMPS_ARCHIVE,
      "archived history: the stamps anchored in it, moved there by the archive write; kept to the record's replay floor, and deleted with the archive once the floor has passed them (#3028 D4)"),
    _state("wh_consumed_types", "consumed types"),
    _state("wh_consumer_directory",
      "one row per service and kind (consumed; authored unused until #2059) in the fleet, replaced in place by a newer generation; only a retirement removes a row, never silence (#2847)"),
    _rolling("wh_dead_letter_summary", OperationalCategory.Reports,
      "a cluster past the Reports retention with no dead letter left is removed (#2359)", sweptHere: true),
    _rolling("wh_dead_letters", OperationalCategory.Deliveries,
      "own retention: recovered rows go after dead_letter_retention_days (7); unresolved rows are work"),
    _state("wh_definition_lineage", "type definitions"),
    _state("wh_digest_epoch_frontiers", "lanes"),
    _state("wh_digest_epoch_heal_queue",
      "sealed received epochs queued once on upgrade for a one-off re-check, removed as each is checked (#2572)"),
    _state("wh_digest_epoch_removed", "epochs per lane, tenant and type a cut removed events from (#2363)"),
    _state("wh_digest_epoch_seals", "sealed epochs: when each was sealed and last re-checked (#2353)"),
    _state("wh_digest_epochs", "sealed epochs per lane, tenant and type"),
    _rolling("wh_dlq_probe_campaigns", OperationalCategory.Reports,
      "a finished campaign past the Reports retention whose fingerprint has no dead letter left is removed (#2359); running ones are work",
      sweptHere: true),
    _state("wh_doorbell_queue", "work in flight: notifications rung then removed"),
    _state("wh_doubled_digest_buckets",
      "digest buckets a restore before 1255 counted twice: one row each until repaired, a refused one kept for the report (#3072, 1312)"),
    _state("wh_environment_binding",
      "configuration: the environment binding and a restored copy's provisional bindings; a rebind replaces them all (#2712)"),
    _rolling("wh_ephemeral_blockers", OperationalCategory.Reports, "replaced on every history walk; bounded by type pairs"),
    _state("wh_ephemeral_reap_scan_cursors", "scans: one row per ephemeral reap scan (#2916)"),
    _state("wh_ephemeral_type_grace", "configuration: one row per ephemeral type"),
    _state("wh_event_archive", "archived event data; removed on restore or delete"),
    _state("wh_event_archive_cursors", "archived streams"),
    _state("wh_event_archive_rows", "archived perspective rows"),
    _state("wh_event_body", "event data; consumed ephemeral bodies are reaped"),
    _state("wh_event_destruction_hold", "holds on bodies about to be destroyed; removed once the body is gone"),
    _rolling("wh_event_metadata_staging", OperationalCategory.Queues, "own retention: metadata_staging_days (2), daily partitions dropped"),
    _state("wh_event_store", "event data"),
    _state("wh_event_vector_paths", "configuration: each event type's vector paths, one row per type, replaced by its service (#2625)"),
    _state("wh_fillfactor_rewrite_requests", "work in flight: rewrites owed, removed when done"),
    _state("wh_housekeeping_deferrals", "deferral budgets; removed when a pass completes"),
    _state("wh_inbox", WORK_IN_FLIGHT_REMOVED_ON_COMPLETION),
    _state("wh_inbox_state", "work in flight: removed with its inbox row"),
    _state("wh_index_checks", "indexes: one row per rewritten index that reads a default PostgreSQL never wrote (#3442)"),
    _state("wh_index_equivalents", "configuration: declared index names"),
    _state("wh_index_statistics_pending", "work in flight: statistics owed, drained"),
    _state("wh_instance_capabilities", "instances"),
    _rolling("wh_instance_evictions", OperationalCategory.PairHistory, "own retention: instance_eviction_retention_hours (24)"),
    _rolling("wh_instance_exits", OperationalCategory.PairHistory, "own retention: instance_exit_retention_days (30)"),
    _state("wh_instance_keep_sets",
      "one row per instance of this service; an instance gone from wh_service_instances loses its row at the next rebuild of the service's set (#2847)"),
    _state("wh_integrity_answer_chunks",
      "work in flight: removed when its answer's last chunk matches, or a day after its first chunk (#3293)"),
    _state("wh_integrity_answer_progress",
      "work in flight: removed when its answer's last bundle commits, or a day after an answer's bundles stop coming (#2340)"),
    _state("wh_integrity_consumer_seals", "consumer services that report their seal (#2363)"),
    _state("wh_integrity_cuts_awaiting_seal", "streams whose cut the seal gate holds now: removed when the cut answers otherwise (#2365)"),
    _state("wh_integrity_deliveries", "work in flight: removed when handled or dropped"),
    _state("wh_integrity_domain_claims", "domain owners"),
    _state("wh_integrity_drill_cursors", "origins and windows: one resume point each, taken once"),
    _state("wh_integrity_drill_type_cursors", "origins, windows and types: one resume point each, taken once"),
    _rolling("wh_integrity_exclusion_log", OperationalCategory.Reports,
      "own retention: rows older than StreamIntegrity:Exclusions:LogRetention (365 days) are removed by the exclusion step (#2588)"),
    _state("wh_integrity_exclusion_origins", "origins with an exclusion: one row each, removed with its last mark (#2588)"),
    _rolling("wh_integrity_exclusion_requests", OperationalCategory.Queues,
      "own retention: Done and Failed requests older than StreamIntegrity:Exclusions:LogRetention are removed by the exclusion step; Pending ones are work and stay (#2588)"),
    _state("wh_integrity_exclusions", "an operator's exclusions: one row per excluded received event, removed when unexcluded (#2588)"),
    _state("wh_integrity_health_facts",
      "origins and fact names: one count each, replaced when recorded again; the service's own under the empty id (#3164)"),
    _state("wh_integrity_known_origins", "origins"),
    _rolling("wh_integrity_ledger", OperationalCategory.RepairLedger,
      "own bound: a bucket is removed when it heals or is forgotten; settled rows past integrity_ledger_max_entries are trimmed, and open rows are bounded by backpressure at that cap, never deleted (#3083)"),
    _state("wh_integrity_ledger_backpressure",
      "origins whose open ledger stream rows reached the cap: one row each, lifted by the trim once they drop below it (#3083, 1315)"),
    _rolling("wh_integrity_ledger_tally", OperationalCategory.MaintenanceRuns, "own retention: two progress windows"),
    _state("wh_integrity_operator_settlements",
      "audit: one row per operator settlement of an origin's identity-unresolved rows (#3070, 1342); bounded by operator calls"),
    _state("wh_integrity_origin_correction", "one cursor per correction walk"),
    _rolling("wh_integrity_origin_rewrites", OperationalCategory.RewriteLog,
      "removed after the RewriteLog retention, oldest generation first, and capped at integrity_origin_rewrite_log_rows; the log start moves with it",
      sweptHere: true),
    _rolling("wh_integrity_pair_halts", OperationalCategory.PairHistory,
      "a halt that resumed longer ago than the PairHistory retention is removed (#2377); an open halt is the alert clock of a pair still halted, and stays",
      sweptHere: true),
    _state("wh_integrity_pending_gaps", "origins: replaced per origin"),
    _state("wh_integrity_reattribution", "one cursor per re-attribution walk"),
    _state("wh_integrity_seal_narrowing_pins", "origins: one pin each, replaced per origin and forgotten with an origin no longer audited (#2865)"),
    _state("wh_integrity_seal_stops", "origins: one stop each, replaced when recorded again (#3164)"),
    _state("wh_integrity_seals", "origins"),
    _state("wh_integrity_uncarried_cuts",
      "streams this service cut before cuts carried their digest: written once by 1033's backfill, never by a later cut (#2927)"),
    _state("wh_integrity_uncomparable_windows",
      "one row per (origin, tenant, type, window) whose type-level difference streams the origin cannot compare explain; removed when the difference changes or no such stream is left (#3054)"),
    _state("wh_keep_set_members",
      "the service's own keep set: its payload types and namespaces; a member no live instance keeps is removed by the rebuild once the shrink dwell passed (#2847)"),
    _state("wh_keep_sets",
      "one row per distinct keep set an instance holds (instances of one release share one); a set no instance holds is removed at every rebuild (#2847)"),
    _state("wh_kept_perspective_tables", "tables a blue-green rebuild kept (#3358); each row goes with its table"),
    _state("wh_legacy_child_id_boundary", "one row: when the pre-#2266 child id lookup began, the bound it reads below (#2868)"),
    _rolling("wh_lifecycle_completions", OperationalCategory.Deliveries, "own retention: LifecycleCompletionRetentionDays (7), daily partitions"),
    _state("wh_lock_history",
      "evidence: one row per vacated holding (who, when, why); kept for Whizbang:Locks:HistoryRetention (7 days) by the lock maintenance step's purge (#1390)"),
    _state("wh_lock_holdings",
      "one row per holding; an operating-mode holding lasts while its capability is held, and is released when it is not (#2714)"),
    _state("wh_lock_store_epoch", "one row: the database timeline the lock store last saw, for failover detection (#1390)"),
    _state("wh_lock_waiters",
      "one row per waiter; a parked message waits until its key is handed off and is then returned to the inbox, never expiring (#2714)"),
    _state("wh_locks", "one row per locked key; a key with no holding and no waiter is removed by the lock maintenance step's purge (#1390)"),
    _rolling("wh_log", OperationalCategory.MaintenanceRuns, "own retention: log_retention_days (14), weekly partitions"),
    _state("wh_managed_object_declarations", "instances: removed when the instance is gone"),
    _state("wh_managed_objects", "managed database objects; retired ones are marked, not removed"),
    _state("wh_message_associations", "configuration: reconciled per service"),
    _rolling("wh_message_deduplication", OperationalCategory.Deliveries,
      "own retention: dedup_retention_days (30), which is also how long a redelivery is recognized"),
    _state("wh_message_type_registry", "configuration: message types"),
    _state("wh_metadata_history_conversion", "one row: the conversion's progress"),
    _state("wh_mixed_stream_allowances", "configuration: replaced at startup"),
    _rolling("wh_multi_stream_run_streams", OperationalCategory.Queues, "removed with its run"),
    _rolling("wh_multi_stream_runs", OperationalCategory.Queues, "own retention: MultiStreamCommandOptions.CompletedRunRetention (7 days)"),
    _state("wh_notify_state", "instances and notification keys"),
    _state("wh_offload_claims", "offloaded bodies; expire after MessageBodyOffloadOptions.PassiveExpiry"),
    _state("wh_operating_dry_run_ledger",
      "evidence: one row per external effect the operating state suppressed; grows only while a mode suppresses, kept as the drill's record until an operator removes it (#2714)"),
    _state("wh_operating_fleet_answers", "evidence: one row per instance answer to a fleet request; requests are rare and operator-issued (#2713)"),
    _state("wh_operating_fleet_instances", "the fleet-state view: one row per service instance that has reported (#2713)"),
    _state("wh_operating_fleet_requests", "evidence: one row per fleet operating-mode request; rare and operator-issued (#2713)"),
    _state("wh_operating_state", "configuration: one row, the runtime operating-mode request in force (#2712)"),
    _state("wh_operating_state_history",
      "evidence: one row per runtime operating-mode request, release, isolating fence verdict and rebind; rare, kept as the audit (#2712)"),
    _rolling("wh_operations", OperationalCategory.Queues,
      "own retention: OperationLedgerOptions.FinishedRetention (7 days) for finished operations; an unfinished one stays until it finishes (#2724)"),
    _state("wh_origin_answers_ids", "origins: one row per origin that answered as a release naming placed children's ids does (#3010)"),
    _state("wh_origin_position_answer_stats",
      "origins: one row each, the recent answered and unknown counts of its positions answers (#3086, 1316)"),
    _state("wh_origin_position_unknown",
      "received events held without a position that their origin cannot place: a row leaves with its event (#2544)"),
    _state("wh_origin_position_walk", "origins: one position-fill cursor each (#2544)"),
    _state("wh_origin_purge_exclusions",
      "received events excluded by rule because their origin purged their stream: one row each, kept so the rule never excludes an event an operator put back (#3345)"),
    _state("wh_origin_surplus_buckets",
      "(origin, tenant, type, sealed epoch) whose surplus was asked about: one row each, let go once the seal passes the epoch (#3266)"),
    _state("wh_origin_surplus_checks",
      "positioned events of a sealed epoch's surplus asked of their origin: one row each, bounded per bucket, let go once the seal passes the epoch or the event is excluded or gone (#3266)"),
    _state("wh_origin_version_walk", "origins: one stream-version-fill cursor each (#2994)"),
    _state("wh_outbox", WORK_IN_FLIGHT_REMOVED_ON_COMPLETION),
    _state("wh_packed_vector_paths", "configuration: each vector path stored bodies may hold packed, one row per path (#2625)"),
    _state("wh_partition_flips",
      "instances: one row per instance that lost a partition, removed a day after its last flip by the lapsed-lease sweep (#2958), once its rows are re-stamped (#3440)"),
    _state("wh_partition_ownership", "partitions: one row per partition (10,000)"),
    _rolling("wh_perspective_applied", OperationalCategory.Deliveries, "own retention: one hour"),
    _state("wh_perspective_archived_lives",
      "deleted perspective records archived apart from their stream; removed by an undelete or a purge (#3063)"),
    _state("wh_perspective_coverage_listed",
      "open coverage pairs: a pair leaves once an audit finds it covered; nothing is listed before the first audit (#3496)"),
    _state("wh_perspective_coverage_requests", "work in flight: asks for a full coverage pass, removed when a pass takes them (#3496)"),
    _state("wh_perspective_coverage_state", "one row: what the perspective coverage audit has verified (#3496)"),
    _state("wh_perspective_cursors", "streams and perspectives"),
    _state("wh_perspective_events", WORK_IN_FLIGHT_REMOVED_ON_COMPLETION),
    _state("wh_perspective_evictions",
      "streams and perspectives: one row per pair retention evicted, moved by a later eviction of the same pair (#2726)"),
    _state("wh_perspective_forms", "perspective tables"),
    _state("wh_perspective_life_keys", "perspective tables: each one's key migration to (id, deleted_id) (#3063)"),
    _state("wh_perspective_protected_form_declarations",
      "instances and protected members: each live instance's forms; an instance's rows are removed an hour after it is gone (#3186)"),
    _state("wh_perspective_protected_forms", "protected members of perspective tables: each one's stored form (#3186)"),
    _state("wh_perspective_registry", "configuration: perspectives"),
    _state("wh_perspective_row_hold", "holds on perspective rows; released or removed with the row"),
    _state("wh_perspective_snapshots", "streams and perspectives: the newest snapshots are kept"),
    _state("wh_physical_column_fills", "the model's physical fields"),
    _state("wh_place_checks", "received copies at an inherited place whose place was asked of their origin; forgotten when the copy is gone (#2865)"),
    _state("wh_placed_child_origin_ids",
      "received composite children placed by correspondence: one row each, the origin's id of each (#2991); bounded by the children derived before #2266"),
    _state("wh_placed_child_reask_streams",
      "streams recorded as a settled identity difference: one row each, how far the placed-child re-ask has read it (#3067, 1308); bounded by the streams holding children derived before #2266"),
    _state("wh_placed_child_reasks",
      "received composite children placed without the origin's id, asked for it again: one row each, removed once the id is recorded or the event is gone (#3010); bounded by the children derived before #2266"),
    _state("wh_published_partition_assignment", "one row"),
    _state("wh_purged_event_positions",
      "purged events written here: one row per event a stream purge removed, kept as the carried digest that still counts it is (#2967)"),
    _state("wh_queue_statistics_backoff", "queue tables: one row per queue table whose statistics refresh backed off (#2611)"),
    _state("wh_read_contract_window", "configuration: at most one row, written once every live instance reads read contracts (#2773)"),
    _state("wh_read_contracts", "configuration: one row per read model, its read contract view, its store and its deprecated alias (#2773)"),
    _rolling("wh_receptor_handled", OperationalCategory.Deliveries, "own retention: StreamIntegrity:RepairReceptorLookback (7 days), daily partitions"),
    _state("wh_receptor_handled_coverage", "one row: where the handled ledger starts"),
    // Transitional (#2810): remove before 1.0, with migration 917.
    _state("wh_removed_rebuild_lines",
      "archived events read back for a group whose removed rows are rebuilt: removed once the group is decided (#3074, 1320)"),
    _state("wh_removed_rebuild_streams",
      "the archived streams a group whose removed rows are rebuilt reads back: removed once the group is decided (#3074, 1320)"),
    _state("wh_removed_rebuilds",
      "groups queued for the rebuild of their removed rows: one row each until rebuilt, a refused one kept for the report (#3074, 1319)"),
    _state("wh_removed_row_findings",
      "groups whose removed counts have no event behind them: one row each until the group balances (#3074, 1319)"),
    _state("wh_replay_order_catch_up", "one row: the replay-order catch-up walk's progress (#2810, transitional)"),
    _rolling("wh_request_response", OperationalCategory.Queues,
      "own expiry: RequestResponseExpiryStep removes records past expires_at every maintenance cycle (#2359)"),
    _state("wh_role_assignments", "roles"),
    _state("wh_role_candidates", "instances"),
    _state("wh_role_pending_work", WORK_IN_FLIGHT_REMOVED_ON_COMPLETION),
    _rolling("wh_routes", OperationalCategory.Reports, "own retention: route_idle_days (365)"),
    _state("wh_row_eviction_journal",
      "work in flight: evictions awaiting their cascade, drained every maintenance cycle, with or without a stream group (#2726)"),
    _rolling("wh_run_requests", OperationalCategory.Queues,
      "Done, Failed and Refused requests are removed after the Queues retention; Pending and Running ones are work and stay (#3290)",
      sweptHere: true),
    _state("wh_run_stream_declarations",
      "configuration: the application's run stream types, their events and closed claim prefixes; only added to, so a retired type stays known (#3359)"),
    _rolling("wh_schedule_runs", OperationalCategory.MaintenanceRuns, "own retention: schedule_run_retention_days (30), newest run per schedule kept"),
    _state("wh_schedules", "configuration: schedules"),
    _state("wh_schema_migrations", "migrations"),
    _state("wh_schema_versions", "library releases applied"),
    _state("wh_sealed_epoch_refold_queue", "work in flight: sealed epochs touched under lock contention, drained once per epoch on every maintenance tick and removed (#3205, #3219)"),
    _state("wh_sealed_epoch_touches", "work in flight: the sealed epochs a transaction changed, removed at its commit (#2572)"),
    _state("wh_sequences", "sequence names"),
    _state("wh_service_config", "one row"),
    _state("wh_service_instances", "live instances"),
    _state("wh_service_integrity_capabilities",
      "services heard in the addressed-delivery handshake: one row each, the integrity capability it last announced (#3067, 1309)"),
    _state("wh_service_keep_sets", "one row per service whose keep set this database builds: its generation and fingerprint (#2847)"),
    _state("wh_settings", "configuration: settings"),
    _state("wh_shared_vector_fields", "configuration: one row per [VectorField(Shared = true)] field and its stored-form state; a field turned off loses its row once its objects are dropped (#2629, #2631)"),
    _rolling("wh_signal_cursors", OperationalCategory.Deliveries,
      "a cursor whose instance is no longer registered, unmoved for the Deliveries retention, is removed (#2360); a live pod's never is",
      sweptHere: true),
    _rolling("wh_signals", OperationalCategory.Deliveries, "own retention: SignalRetention (7 days) and the lowest live cursor"),
    _state("wh_soft_delete_backfills", "perspective tables: one row per table whose [SoftDeleteMarker] was backfilled (#3063)"),
    _state("wh_squeeze_stops", "framework tables: one row per table a pg_squeeze run damaged, until an operator deletes it (#3442)"),
    _rolling("wh_stack_daily", OperationalCategory.Reports, "own retention: StackHistoryRetentionDays (90)"),
    _rolling("wh_stack_frames", OperationalCategory.Reports,
      "a frame past the Reports retention that no link names is removed (#2359)", sweptHere: true),
    _rolling("wh_stack_links", OperationalCategory.Reports, "removed with their stack (#2359)", sweptHere: true),
    _rolling("wh_stacks", OperationalCategory.Reports,
      "a stack past the Reports retention that no dead letter and no daily history row names is removed (#2359)", sweptHere: true),
    _state("wh_standby_requests", "one row: the standby handshake"),
    _state("wh_startup_permits", "instances: one row per instance holding a heavy-start permit, freed when it is no longer live (#2596)"),
    _state("wh_startup_work", "one row per declared unit of shared startup work (#2596)"),
    _state("wh_stored_form_migrations", "configuration: declared stored-form migrations"),
    _state("wh_stream_digests", "streams and types"),
    _state("wh_stream_lifecycle", "streams: floors and the lifecycle of each stream"),
    _state("wh_stream_purge_audit",
      "evidence of deliberate destruction, kept by default (#2360); stream_purge_audit_retention_days can still set a period"),
    _state("wh_stream_purge_markers", "purged streams and perspectives; cleared on resurrect"),
    _state("wh_stream_starts",
      "streams an upgrade found held from above version 1 with no recorded cut, and the decision taken for each; grows only with an operator's decisions (#3044)"),
    _state("wh_stream_type_policies", "configuration: replaced each tick"),
    _state("wh_subject_erasure_cursor", "one row: the last erasure feed sequence this service cascaded (#2980)"),
    _state("wh_subject_erasure_tombstones",
      "erasures: one audit row per erasure this service cascaded, kept as its record that the erasure reached it (#2980)"),
    _state("wh_subject_key_reencryptions",
      "re-encryptions: one audit row per eager re-encryption this service ran, kept as its record that the data was re-sealed (#3089)"),
    _state("wh_subscription_backfills",
      "owners and types: one paced backfill each; a finished row is the already-done marker, never removed (#2360)"),
    _state("wh_superseded_events", "work in flight: removed when reaped"),
    _state("wh_superseding_history", "retired and kept empty"),
    _rolling("wh_table_rewrite_history", OperationalCategory.MaintenanceRuns, "own retention: 90 days and 1,000 rows"),
    _state("wh_table_rewrite_measurements", "work in flight: cleared with the queued rewrite"),
    _rolling("wh_traces", OperationalCategory.Reports, "own retention: trace_retention_days (30), daily partitions"),
    _state("wh_type_definitions", "types and their versions"),
    _state("wh_type_history_walks", "types: one walk each"),
    _rolling("wh_unique_emission_claims", OperationalCategory.Deliveries, "own retention: a claim's expiry plus one day"),
    _state("wh_unplaced_carried_events",
      "received events a cut removed without their origin position: one row each, removed when a restore brings it back (#2700)"),
    _state("wh_unreturned_removed_events",
      "events the doubled-bucket repair folded out, still counted as removed until their group gives them back (#3072, #3074, 1312)"),
    _state("wh_unsequenced_digest_changes",
      "work in flight: each change is deleted by the fold that takes it in, and the maintenance fold runs whoever asks (#2351)"),
    _state("wh_unsequenced_digest_totals", "origins, tenants and types: one row each (#2351)"),
    _state("wh_vector_unpack_request", "configuration: an operator's unpack request before a downgrade, at most one row (#2627)"),
    _state("wh_verified_placement_asks",
      "epochs: one verification ask per (origin, tenant, type, epoch) of the events placed by verification; removed once verified (#2979)"),
    _state("wh_verified_placement_proof_asks", "origins and types: when each was last asked to prove its streams (#2979)"),
    _state("wh_verified_placement_proofs",
      "stream buckets holding events their origin answered unknown, one row each, bounded by the events purged before positions were kept (#2979)"),
    _state("wh_verified_placement_subset_outcomes",
      "(origin, tenant, type, epoch) of a held-subset search: one row each, its latest outcome (#3071, #3075, 1311); bounded by the epochs searched"),
    _state("wh_verified_placements",
      "received events placed by verification: one row each, a row leaves with its event, bounded by the events purged before positions were kept (#2979)"),
    _state("wh_work_table_vacuums", "work tables: one row per work table the framework vacuums (#2914)"),
    _state("wh_written_here_restoration", "one cursor: the one-off return of events written here to the local lane (#2573)"),
  ];

  /// <summary>The entry for a table, or null when the table is not classified.</summary>
  /// <param name="name">The table name, without the schema.</param>
  /// <returns>The entry, a perspective table's State entry, or null.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalTableRegistryGuardTests.cs</tests>
  public static OperationalTable? Find(string name) {
    ArgumentNullException.ThrowIfNull(name);
    foreach (var table in Tables) {
      if (table.Name == name) {
        return table;
      }
    }
    return name.StartsWith(PERSPECTIVE_PREFIX, StringComparison.Ordinal)
      ? _state(name, "application read model (perspective table)")
      : null;
  }
}
