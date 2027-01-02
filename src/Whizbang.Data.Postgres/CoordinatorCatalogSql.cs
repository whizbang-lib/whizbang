// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The catalog and cursor reads both Postgres work coordinators run: the type-definition fingerprints and their lineage,
/// the not-yet-ephemeral history of a type, the ephemeral pairs that still need a snapshot, the perspective cursors read
/// in a batch and those flagged for a rewind, and the local service id.
/// </summary>
/// <remarks>
/// <para>
/// One copy, so the drivers cannot drift. The Dapper coordinator used to inherit the interface's inert defaults for every
/// one of them, so on that driver the type-definition reconciler saw an empty catalog, an ephemeral reclassification
/// reported no drift, no ephemeral body was ever snapshotted ahead of its reap, the cursor cache was never warmed in a
/// batch, a cursor flagged for a rewind was never rewound, and the service read as having no id (#2051).
/// </para>
/// <para>
/// Each coordinator supplies a command on its own connection and the prefix it qualifies names with: the quoted schema
/// followed by a dot (<c>"svc".</c>), or empty where the caller resolves through <c>search_path</c>. It is always built
/// by <see cref="PgIdentifier"/>, never from input, and every value is a bound parameter.
/// </para>
/// </remarks>
/// <docs>data/drivers#dapper-coordinator-parity</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Identifiers cannot be parameterized: the schema prefix is built by PgIdentifier and the object names are constants. Every value is a bound parameter.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3265:Non-flags enums should not be used in bitwise operations", Justification = "NpgsqlDbType composes Array with the element type by design.")]
internal static class CoordinatorCatalogSql {
  /// <summary>The <c>wh_settings</c> watermark the type-definition reconcile is claimed through.</summary>
  internal const string TYPE_DEFINITION_RECONCILE_KEY = "type_definition_reconcile_last_run";

  /// <summary>The description written with <see cref="TYPE_DEFINITION_RECONCILE_KEY"/>.</summary>
  internal const string TYPE_DEFINITION_RECONCILE_DESCRIPTION =
    "Last claimed type-definition reconcile: the first instance to CAS this watermark walks the catalog; siblings skip.";

  /// <summary>Every registered type definition with its fingerprints in hex.</summary>
  internal static async Task<IReadOnlyList<TypeDefinitionInfo>> TypeDefinitionsAsync(DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText =
      $"SELECT definition_id, event_type, encode(settings_hash, 'hex'), encode(schema_hash, 'hex'), schema_version FROM {prefix}wh_type_definitions";
    var list = new List<TypeDefinitionInfo>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      list.Add(new TypeDefinitionInfo(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4)));
    }
    return list;
  }

  /// <summary>Registers a definition (<c>register_type_definition</c>): its id, whether it is new, and the one it supersedes.</summary>
  internal static async Task<TypeDefinitionRegistration> RegisterTypeDefinitionAsync(
      DbCommand cmd, string prefix, string eventTypeName, string settingsHashHex, string schemaHashHex, int schemaVersion,
      CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT definition_id, is_new, previous_definition_id FROM {prefix}register_type_definition(@t, @sh, @sch, @v)";
    cmd.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Text) { Value = eventTypeName });
    cmd.Parameters.Add(new NpgsqlParameter("sh", NpgsqlDbType.Bytea) { Value = Convert.FromHexString(settingsHashHex) });
    cmd.Parameters.Add(new NpgsqlParameter("sch", NpgsqlDbType.Bytea) { Value = Convert.FromHexString(schemaHashHex) });
    cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Integer) { Value = schemaVersion });
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return TypeDefinitionRegistration.None;
    }
    var previous = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? (int?)null : reader.GetInt32(2);
    return new TypeDefinitionRegistration(reader.GetInt32(0), reader.GetBoolean(1), previous);
  }

  /// <summary>Records how one definition relates to the one it replaced (<c>record_definition_lineage</c>).</summary>
  internal static async Task RecordDefinitionLineageAsync(
      DbCommand cmd, string prefix, int fromDefinitionId, int toDefinitionId, DefinitionRelationship relationship, string? migrationRef,
      CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}record_definition_lineage(@from, @to, @rel, @ref)";
    cmd.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.Integer) { Value = fromDefinitionId });
    cmd.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Integer) { Value = toDefinitionId });
    cmd.Parameters.Add(new NpgsqlParameter("rel", NpgsqlDbType.Smallint) { Value = (short)relationship });
    cmd.Parameters.Add(new NpgsqlParameter("ref", NpgsqlDbType.Text) { Value = (object?)migrationRef ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The stored events of the named types not yet stamped ephemeral (flag 8), matched through
  /// <c>normalize_event_type</c>. The caller returns before opening a connection for an empty set.
  /// </summary>
  internal static async Task<long> CountSourcedEventsForTypesAsync(
      DbCommand cmd, string prefix, IReadOnlyList<string> eventTypeNames, CancellationToken cancellationToken) {
    cmd.CommandText =
      $"SELECT count(*) FROM {prefix}wh_event_store es WHERE (es.flags & 8) = 0 " +
      $"AND es.event_type IN (SELECT {prefix}normalize_event_type(t) FROM unnest(@p_names) AS t)";
    cmd.Parameters.Add(new NpgsqlParameter("p_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = eventTypeNames.ToArray() });
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// The (stream, perspective) pairs with an ephemeral body past its rewind grace, consumed, that no snapshot covers by
  /// version and whose row the perspective has not purged (#2294), for perspectives that keep a rewind floor (#2295): the
  /// snapshots to take before the body is reaped. Each names its reap boundary, the eligible body with the highest version,
  /// which the snapshot is taken through (#2296).
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:PairsNeedingSnapshot_NameTheReapBoundary_TheLastBodyAboutToBeReaped_NotTheCursorAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapBoundaryFloorSqlTests.cs:PairsNeedingSnapshot_APairCoveredOnlyByASnapshotStillInItsGrace_IsATarget_AtTheReapBoundaryAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:PairsNeedingSnapshot_APurgedPair_IsNotATarget_AndItsBodyIsOfferedForDestructionAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:EphemeralPairsNeedingSnapshot_APairWhoseRowThePerspectivePurged_IsNotATargetAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralOnlyReadModelReapSqlTests.cs:PairsNeedingSnapshot_AReadModelThatKeepsNoFloor_IsNotATarget_AndItsBodyIsOfferedForDestructionAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:EphemeralPairsNeedingSnapshot_AReadModelThatKeepsNoRewindFloor_IsNotATargetAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralReapScanFloorSqlTests.cs:Scans_ACycleAfterTheFirst_ReadOnlyThePointersAboveTheFloorAsync</tests>
  internal static async Task<IReadOnlyList<EphemeralSnapshotTarget>> EphemeralPairsNeedingSnapshotAsync(
      DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText =
      // #2916: one keyset batch of ephemeral pointers at or above the scan floor (597, #2574), from this scan's cursor.
      EphemeralReapScanBatchSql.With(prefix, EphemeralReapScanBatchSql.SNAPSHOT) +
      // #2296: one target per pair, naming its reap boundary, the eligible body with the highest version.
      "SELECT es.stream_id, ma.target_name, c.last_event_id, (array_agg(es.event_id ORDER BY es.version DESC))[1] " +
      "FROM batch es " +
      $"JOIN {prefix}wh_event_body eb ON eb.event_id = es.event_id " +
      $"LEFT JOIN {prefix}wh_ephemeral_type_grace g ON g.event_type = es.event_type " +
      $"JOIN {prefix}wh_message_associations ma ON ma.normalized_message_type = es.event_type AND ma.association_type = 'perspective' " +
      // 403 (#2295): a perspective that keeps no rewind floor takes no snapshot, so it is never a target.
      $"  AND NOT EXISTS (SELECT 1 FROM {prefix}wh_message_associations nf WHERE nf.association_type = '{EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE}' " +
      "    AND nf.target_name = ma.target_name) " +
      $"JOIN {prefix}wh_perspective_cursors c ON c.stream_id = es.stream_id AND c.perspective_name = ma.target_name " +
      // #13b4 safety gate: only EPHEMERAL events (the batch reads those alone); consumed sourced bodies are never
      // snapshot targets.
      "WHERE es.created_at < NOW() - (COALESCE(g.grace_seconds, " +
      $"    (SELECT setting_value::int FROM {prefix}wh_settings WHERE setting_key = 'ephemeral_rewind_grace_seconds'), 300) " +
      "  * INTERVAL '1 second') " +
      "AND c.last_event_id IS NOT NULL " +
      $"AND NOT EXISTS (SELECT 1 FROM {prefix}wh_perspective_events pe WHERE pe.event_id = eb.event_id AND pe.processed_at IS NULL) " +
      // 209: coverage is read by version, the stream's own counter, never by commit sequence.
      $"AND NOT EXISTS (SELECT 1 FROM {prefix}wh_perspective_snapshots s WHERE s.stream_id = es.stream_id " +
      "  AND s.perspective_name = ma.target_name AND s.snapshot_version >= es.version " +
      // 534 (#2456): as in the reap, a snapshot whose own event is still inside its grace window covers nothing, so the
      // bodies below a tip snapshot are a target and the bootstrap writes the floor at the reap boundary.
      $"  AND {EphemeralSnapshotFloorSql.CoversAsAFloor(prefix)}) " +
      // 403 (#2294): a body at or before the perspective's purge event is covered by the purge (a purged row has nothing
      // to snapshot, and selecting it again every cycle only repeated a bootstrap that found no row). A body after it
      // stays a target: a stale marker can stand on a resurrected, live row. As in the reap.
      $"AND NOT EXISTS (SELECT 1 FROM {prefix}wh_stream_purge_markers pm JOIN {prefix}wh_event_store pv " +
      "  ON pv.event_id = pm.purge_event_id AND pv.stream_id = pm.stream_id " +
      "  WHERE pm.stream_id = es.stream_id AND pm.perspective_name = ma.target_name AND es.version <= pv.version) " +
      "GROUP BY es.stream_id, ma.target_name, c.last_event_id";
    var list = new List<EphemeralSnapshotTarget>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      list.Add(new EphemeralSnapshotTarget(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetGuid(3)));
    }
    return list;
  }

  /// <summary>
  /// The resume cursors of the streams (<c>wh_perspective_resume_cursors</c>: the live cursor, else the one a
  /// whole-stream archive parked, #1734) with the commit sequence of each cursor's last event, which the cursor cache's
  /// inversion check reads. The caller returns before opening a connection for an empty set.
  /// </summary>
  internal static async Task<List<PerspectiveCursorInfo>> PerspectiveCursorsBatchAsync(
      DbCommand cmd, string prefix, Guid[] streamIds, CancellationToken cancellationToken) {
    cmd.CommandText =
        "SELECT c.stream_id, c.perspective_name, c.last_event_id, c.status, c.rewind_trigger_event_id, e.commit_sequence, "
      // #2366: the frontier a completed replay read through, from the live cursor (a parked one resumes without it).
      + "lc.replayed_through_commit_sequence, "
      // #2788: the live cursor's generation, which the drain compares with the one each fetched row names.
      + "COALESCE(lc.generation, 0) AS generation, "
      // #2788: whether a rebuild of a strict perspective holds the cursor now (906).
      + "(lc.stream_lock_reason = 'rebuild' AND lc.stream_lock_expiry > now()) IS TRUE AS held_by_rebuild "
      + $"FROM {prefix}wh_perspective_resume_cursors(@p_stream_ids, NULL) c "
      + $"LEFT JOIN {prefix}wh_event_store e ON e.event_id = c.last_event_id "
      + $"LEFT JOIN {prefix}wh_perspective_cursors lc ON lc.stream_id = c.stream_id AND lc.perspective_name = c.perspective_name";
    cmd.Parameters.Add(new NpgsqlParameter("p_stream_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = streamIds });
    var results = new List<PerspectiveCursorInfo>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      results.Add(new PerspectiveCursorInfo {
        StreamId = reader.GetGuid(0),
        PerspectiveName = reader.GetString(1),
        LastEventId = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(2),
        Status = (PerspectiveProcessingStatus)reader.GetInt32(3),
        RewindTriggerEventId = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(4),
        LastCommitSequence = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(5),
        ReplayedThroughCommitSequence = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(6),
        // The select coalesces a missing live cursor to generation 0, so the column is never null.
        Generation = reader.GetInt64(7),
        HeldByRebuild = reader.GetBoolean(8)
      });
    }
    return results;
  }

  /// <summary>The cursors flagged RewindRequired (status bit 32), in stream and perspective order.</summary>
  internal static async Task<IReadOnlyList<RewindCursorInfo>> CursorsRequiringRewindAsync(
      DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText = $@"
      SELECT stream_id, perspective_name, last_event_id, rewind_trigger_event_id
      FROM {prefix}wh_perspective_cursors
      WHERE (status & 32) = 32
      ORDER BY stream_id, perspective_name";
    var results = new List<RewindCursorInfo>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      results.Add(new RewindCursorInfo(
        reader.GetGuid(0),
        reader.GetString(1),
        await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(3)));
    }
    return results;
  }

  /// <summary>
  /// Carries at most <paramref name="maxCursors"/> rewind flags no queued work carries (<c>wh_carry_flagged_rewinds</c>,
  /// migration 916, #2811): each flagged cursor with no pending row has its trigger queued, or its flag cleared when nothing
  /// at or after the trigger can be replayed.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorLifecycleAndJanitorTests.cs:CarryFlaggedRewindsAsync_AFlagWithNoQueuedWork_QueuesItsTriggerAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:AFlagWithNoQueuedWork_IsCarried_ByQueueingItsTriggerAsync</tests>
  internal static async Task<FlaggedRewindCarry> CarryFlaggedRewindsAsync(
      DbCommand cmd, string prefix, int maxCursors, TimeSpan retryAfter, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT carried, cleared FROM {prefix}wh_carry_flagged_rewinds(@max_cursors, @retry_after)";
    cmd.Parameters.Add(new NpgsqlParameter("max_cursors", NpgsqlDbType.Integer) { Value = maxCursors });
    cmd.Parameters.Add(new NpgsqlParameter("retry_after", NpgsqlDbType.Interval) { Value = retryAfter });
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    // The function returns exactly one row.
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new FlaggedRewindCarry(reader.GetInt32(0), reader.GetInt32(1));
  }

  /// <summary>
  /// Finishes a flagged rewind whose replay found nothing to apply (<c>wh_settle_empty_rewind</c>, migrations 1881 and 2003, #3464):
  /// its flag cleared and its rows completed together. False when the store holds something for the perspective after all,
  /// or a newer flag, and then nothing is written.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorLifecycleAndJanitorTests.cs:SettleEmptyRewindAsync_ClearsTheFlagAndCompletesTheRow_UnlessTheGenerationMovedOnAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:AnEmptyRewind_IsSettledWithItsRow_AndNotTwiceUnderAnOldGenerationAsync</tests>
  internal static async Task<bool> SettleEmptyRewindAsync(
      DbCommand cmd, string prefix, EmptyRewind rewind, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}wh_settle_empty_rewind(@stream_id, @perspective_name, @trigger_event_id, @event_work_ids, @generation, @read_as_another, @read_through)";
    cmd.Parameters.Add(new NpgsqlParameter("stream_id", NpgsqlDbType.Uuid) { Value = rewind.StreamId });
    cmd.Parameters.Add(new NpgsqlParameter("perspective_name", NpgsqlDbType.Text) { Value = rewind.PerspectiveName });
    cmd.Parameters.Add(new NpgsqlParameter("trigger_event_id", NpgsqlDbType.Uuid) { Value = rewind.TriggerEventId });
    cmd.Parameters.Add(new NpgsqlParameter("event_work_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rewind.EventWorkIds.ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("generation", NpgsqlDbType.Bigint) { Value = (object?)rewind.Generation ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("read_as_another", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rewind.ReadAsAnother.ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("read_through", NpgsqlDbType.Bigint) { Value = (object?)rewind.ReadThroughVersion ?? DBNull.Value });
    // The function returns exactly one boolean.
    return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>Keeps names other services gave messages of this one (<c>wh_keep_learned_message_names</c>, migration 2004, #3375).</summary>
  /// <docs>fundamentals/events/message-contract-versions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LearnedMessageNamesSqlTests.cs</tests>
  internal static async Task<int> KeepLearnedMessageNamesAsync(
      DbCommand cmd, string prefix, IReadOnlyCollection<LearnedMessageName> names, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}wh_keep_learned_message_names(@names, @keys, @current_names)";
    cmd.Parameters.Add(new NpgsqlParameter(nameof(names), NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names.Select(static n => n.Name).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names.Select(static n => n.Key).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("current_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names.Select(static n => n.CurrentName).ToArray() });
    return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The names <see cref="KeepLearnedMessageNamesAsync"/> kept, in order.</summary>
  /// <docs>fundamentals/events/message-contract-versions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LearnedMessageNamesSqlTests.cs</tests>
  internal static async Task<IReadOnlyList<LearnedMessageName>> LearnedMessageNamesAsync(DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT name, message_key, current_name FROM {prefix}wh_learned_message_names ORDER BY name";
    var names = new List<LearnedMessageName>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      names.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
    }
    return names;
  }

  /// <summary>Records which message contracts an instance has (<c>wh_record_message_contracts</c>, migration 2005, #3375).</summary>
  /// <docs>operations/startup/rolling-upgrades#the-same-message-contracts</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UpgradeStandDownE2ETests.cs</tests>
  internal static async Task<bool> RecordMessageContractsAsync(
      DbCommand cmd, string prefix, Guid instanceId, string? fingerprint, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}wh_record_message_contracts(@instance_id, @message_contracts)";
    cmd.Parameters.Add(new NpgsqlParameter("instance_id", NpgsqlDbType.Uuid) { Value = instanceId });
    cmd.Parameters.Add(new NpgsqlParameter("message_contracts", NpgsqlDbType.Text) { Value = (object?)fingerprint ?? DBNull.Value });
    // The function returns exactly one boolean.
    return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>The service id in <c>wh_service_config</c>, or <see cref="Guid.Empty"/> when there is none.</summary>
  internal static async Task<Guid> LocalServiceIdAsync(DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT service_id FROM {prefix}wh_service_config LIMIT 1";
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid id ? id : Guid.Empty;
  }
}
