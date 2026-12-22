// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>A history-table column's classification: the era rows without it belong to, or why it opens none.</summary>
/// <param name="Era">The era of rows written before the column was.</param>
/// <param name="NotAnEraBecause">Why rows without it are no integrity era.</param>
internal sealed record ColumnEra(IntegrityEra? Era, string? NotAnEraBecause);

/// <summary>
/// How the era list is derived by machine (#3010): an era begins wherever a later migration added a fact to a history
/// table that earlier rows lack. Every column of the history tables below is classified, read against the migrated schema
/// by <see cref="IntegrityEraFixtureTests"/>, so a migration that adds a column to one of them fails until the column names
/// the era its absence opens or says why it opens none. The maintenance steps that settle old data are the other source
/// (<see cref="IntegrityEntryPoints"/>: the steps that name an era, which the cycle runs).
/// </summary>
internal static class IntegrityEraDerivation {
  private static readonly ColumnEra _original = new(null, "in the table since integrity first read it: no release integrity runs against wrote the table without it");

  private static ColumnEra _era(IntegrityEra era) => new(era, null);

  private static ColumnEra _not(string why) => new(null, why);

  private static readonly ColumnEra _receiveOrder = _not("receive-order waits (#1627, migration 850); integrity reads no predecessor");
  private static readonly ColumnEra _stamping = _not("the stamper's own bookkeeping (migration 205); integrity reads the stamped position");
  private static readonly ColumnEra _derivation = _not("the derived-id collision check at the outbox (migration 927); integrity reads ids, not how they were derived");
  private static readonly ColumnEra _protection = _not("data protection's subject lookup (migration 932)");
  private static readonly ColumnEra _lifecycle = _not("lifecycle bookkeeping; the table's own era is StreamsBeforeLifecycleRows");
  private static readonly ColumnEra _archive = _not("archive bookkeeping that integrity reads through the manifest's position flags");
  private static readonly ColumnEra _resequenceGuard = _not("the received-stream re-sequence's convergence guard (#3133, migrations 1395 and 1570); integrity reads no part of it");

  /// <summary>Every column of every history table, classified.</summary>
  public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, ColumnEra>> Tables { get; } =
    new Dictionary<string, IReadOnlyDictionary<string, ColumnEra>>(StringComparer.Ordinal) {
      ["wh_event_store"] = _columns(
        ("event_id", _original), ("stream_id", _original), ("aggregate_id", _original), ("aggregate_type", _original),
        ("event_type", _original), ("scope", _original), ("version", _original), ("created_at", _original), ("flags", _original),
        ("commit_sequence", _original),
        ("origin_service_id", _era(IntegrityEra.ReceivedWithoutOrigin)),
        ("origin_commit_sequence", _era(IntegrityEra.ReceivedWithoutOriginPosition)),
        ("insert_order", _era(IntegrityEra.CommitSequencesBeforeMigration197)),
        ("insert_xid", _stamping),
        ("supersede_key", _era(IntegrityEra.SupersedingHistoryBeforeDeclaration)),
        ("supersede_group", _era(IntegrityEra.SupersedingHistoryBeforeDeclaration)),
        ("supersede_slot_at", _era(IntegrityEra.SupersedingPlacesBeforeMigration461)),
        ("supersede_slot_type", _era(IntegrityEra.SupersedingPlacesBeforeMigration461)),
        ("predecessor_commit_sequence", _receiveOrder), ("predecessor_event_type", _receiveOrder), ("published_with_sequence", _receiveOrder),
        ("origin_stream_version", _era(IntegrityEra.ReceivedWithoutOriginStreamVersion)),
        ("derivation_fingerprint", _derivation), ("subject_ids", _protection)),
      ["wh_event_archive"] = _columns(
        ("event_id", _original), ("stream_id", _original), ("aggregate_id", _original), ("aggregate_type", _original),
        ("event_type", _original), ("event_data", _original), ("metadata", _original), ("scope", _original), ("version", _original),
        ("created_at", _original), ("archived_at", _original), ("flags", _original), ("commit_sequence", _original),
        ("origin_service_id", _era(IntegrityEra.ReceivedWithoutOrigin)),
        ("origin_commit_sequence", _era(IntegrityEra.ReceivedWithoutOriginPosition)),
        ("insert_order", _era(IntegrityEra.CommitSequencesBeforeMigration197)),
        ("origin_stream_version", _era(IntegrityEra.ReceivedWithoutOriginStreamVersion)),
        ("derivation_fingerprint", _derivation)),
      ["wh_inbox"] = _columns(
        ("message_id", _original), ("handler_name", _original), ("message_type", _original), ("event_data", _original),
        ("metadata", _original), ("scope", _original), ("stream_id", _original), ("is_event", _original), ("received_at", _original),
        ("flags", _original), ("priority", _not("work priority; the priority of integrity traffic is deliverable 6 of #3010")),
        ("source_service_id", _era(IntegrityEra.ReceivedWithoutOrigin)),
        ("source_commit_sequence", _era(IntegrityEra.ReceivedWithoutOriginPosition)),
        ("arrival_position", _receiveOrder), ("source_predecessor_sequence", _receiveOrder), ("predecessor_wait_ms", _receiveOrder),
        ("source_stream_version", _era(IntegrityEra.ReceivedWithoutOriginStreamVersion))),
      ["wh_stream_digests"] = _columns(
        ("origin_service_id", _original), ("scope_tenant", _original), ("event_type", _original), ("stream_id", _original),
        ("digest_lo", _original), ("digest_hi", _original), ("event_count", _original), ("updated_at", _original),
        ("id_lo", _era(IntegrityEra.DigestsBeforeIdLanes)), ("id_hi", _era(IntegrityEra.DigestsBeforeIdLanes)),
        ("carried_lo", _era(IntegrityEra.ArchivedBeforeCutsCarriedDigest)), ("carried_hi", _era(IntegrityEra.ArchivedBeforeCutsCarriedDigest)),
        ("carried_count", _era(IntegrityEra.ArchivedBeforeCutsCarriedDigest)),
        ("carried_id_lo", _era(IntegrityEra.ArchivedBeforeCutsCarriedDigest)), ("carried_id_hi", _era(IntegrityEra.ArchivedBeforeCutsCarriedDigest)),
        ("carried_at", _era(IntegrityEra.ArchivedBeforeCutsCarriedDigest))),
      ["wh_stream_lifecycle"] = _columns(
        ("stream_id", _lifecycle), ("stream_type", _lifecycle), ("tenant", _lifecycle), ("first_appended_at", _lifecycle),
        ("last_appended_bucket", _lifecycle), ("last_version", _lifecycle), ("approx_bytes", _lifecycle), ("state", _lifecycle),
        ("sealed_at", _lifecycle), ("disposition_due_at", _lifecycle), ("archive_locator", _lifecycle), ("origin_generation", _lifecycle),
        ("sealed_reason", _lifecycle), ("archive_deleted_at", _lifecycle), ("truncated_through_version", _lifecycle),
        ("first_event_at", _lifecycle), ("restored_at", _lifecycle),
        ("resequenced_at", _resequenceGuard), ("resequence_moved", _resequenceGuard), ("resequence_received_events", _resequenceGuard),
        ("resequence_repeats", _resequenceGuard), ("resequence_held_at", _resequenceGuard),
        ("resequence_positions_digest", _resequenceGuard)),
      ["wh_archive_manifest"] = _columns(
        ("stream_id", _archive), ("first_version", _archive), ("last_version", _archive), ("event_count", _archive), ("locator", _archive),
        ("byte_length", _archive), ("sha256", _archive), ("origin_generation", _archive), ("archived_at", _archive),
        ("location_id", _archive), ("relative_path", _archive),
        ("positions_indexed", _era(IntegrityEra.ObjectArchivesBeforePositionsKept)),
        ("carried_indexed", _era(IntegrityEra.ObjectArchivesBeforePositionsKept)),
        ("removed_rebuild_owed", _era(IntegrityEra.ReceivedUnpositionedArchivedThenRestoredUnderTheLegacyUncarry))),
      ["wh_message_deduplication"] = _columns(
        ("message_id", _original), ("first_seen_at", _original), ("observation_count", _original), ("derivation_fingerprint", _derivation)),
      ["wh_stream_purge_markers"] = _columns(
        ("stream_id", _era(IntegrityEra.PurgedBeforeMarkersKept)), ("perspective_name", _original), ("purged_at", _original),
        ("purge_event_id", _original), ("purge_id", _original)),
    };

  private static Dictionary<string, ColumnEra> _columns(params (string Column, ColumnEra Era)[] columns) =>
    columns.ToDictionary(c => c.Column, c => c.Era, StringComparer.Ordinal);
}
