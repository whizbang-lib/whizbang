// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Priority;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The claim, for both PostgreSQL drivers (#3399): the one <c>claim_work</c> statement, its parameters, the notices it
/// raises, and the reading of its answer into a <see cref="WorkBatch"/>. A claim returns identity only: the streams it
/// leased or re-offers (outbox, inbox and perspective), the inbox streams folded for the batch hooks, each stream's
/// partition tenure, and, when asked, the outstanding counts as a second result set of the same round trip. It returns
/// no bodies; the drain workers fetch each stream's rows through the coordinator's fetch calls.
/// </summary>
/// <remarks>
/// The EF Core and Dapper coordinators each acquire their connection and schema prefix their own way and call this, so
/// the statement, its parameters and the batch it yields cannot differ between the drivers. The statement is the claim
/// loop's hot path: one command, one round trip, and no write of its own.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreClaimWorkTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunCoordinatorTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClaimOutboxAndInboxTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DriverDataPlaneParityTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimCoordinatorTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTransportlessClaimTests.cs</tests>
internal static class ClaimWorkCall {
  private static object _toUuidArrayOrDbNull(IReadOnlyList<Guid>? streams) =>
    streams is { Count: > 0 } ? (streams as Guid[] ?? [.. streams]) : DBNull.Value;

  /// <summary>Runs the claim on <paramref name="connection"/> and reads its answer.</summary>
  /// <param name="connection">The coordinator's open connection.</param>
  /// <param name="prefix">The schema prefix every object is qualified with (<c>"svc".</c>), or empty.</param>
  /// <param name="request">The claim's request.</param>
  /// <param name="tenures">Where the claimed streams' partition tenures are recorded, or null.</param>
  /// <param name="metrics">The coordinator's metrics, or null.</param>
  /// <param name="logger">The coordinator's logger, or null.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The claimed batch.</returns>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Reads the claim's result set column by column into a work batch and then, when outstanding counts were requested, the second result set as well. The column reads dominate the count.")]
  [SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "The schema prefix cannot be a bind parameter, so it is interpolated. It is built by PgIdentifier.Quote, which doubles any embedded quote, so it cannot terminate the identifier early. Every value is a bound parameter.")]
  internal static async Task<WorkBatch> ExecuteAsync(
      NpgsqlConnection connection, string prefix, ClaimWorkRequest request, PartitionTenures? tenures,
      WorkCoordinatorMetrics? metrics, ILogger? logger, CancellationToken cancellationToken) {
    // #2937: the call says in its own response whether it queued a doorbell; the ring below runs only when it did.
    using var doorbells = DoorbellRinger.Watch(connection);
    await using var cmd = connection.CreateCoordinatorCommand();
    cmd.CommandText = ClaimedTenures.ProjectEpochs(
      prefix,
      "c.source, c.work_id, c.work_stream_id, c.partition_number, c.destination, c.message_type, c.envelope_type, "
      + "c.message_data, c.metadata, c.status, c.attempts, c.is_newly_stored, c.is_orphaned, c.perspective_name, c.priority, "
      + "c.received_at",
      $"{prefix}claim_work(@p_id, @p_svc, @p_host, @p_pid, @p_max, @p_part, @p_lease, @p_fresh, @p_rows, @p_steal, @p_persp, @p_idle_settled, @p_idle_trickle_after, @p_idle_trickle_slice, @p_idle_force_after, @p_outbox_rows, @p_outbox_run, @p_assignment_epoch, @p_assignment_revision, @p_alive_lock_held, @p_lifecycle_phase, @p_acquire_inbox, @p_derivation_scheme, @p_drain_stores, @p_minimum_share, @p_outbox_head_overfetch, @p_in_flight_outbox, @p_in_flight_inbox, @p_in_flight_perspective, @p_has_transport)",
      "@p_id", "@p_part");
    if (request.IncludeOutstanding) {
      // #635: the outstanding-budget counts ride the claim's round trip as a second result set,
      // from the same snapshot, instead of a separate per-cycle call. Untruncated by design: they
      // come from count_outstanding_work, never from the claim's LIMITed CTEs.
      cmd.CommandText += $"; SELECT inbox_rows, outbox_rows, perspective_rows FROM {prefix}count_outstanding_work(@p_id)";
    }
    cmd.Parameters.Add(new NpgsqlParameter("p_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = request.InstanceId });
    cmd.Parameters.Add(new NpgsqlParameter("p_svc", NpgsqlTypes.NpgsqlDbType.Text) { Value = request.ServiceName });
    cmd.Parameters.Add(new NpgsqlParameter("p_host", NpgsqlTypes.NpgsqlDbType.Text) { Value = request.HostName });
    cmd.Parameters.Add(new NpgsqlParameter("p_pid", NpgsqlTypes.NpgsqlDbType.Integer) { Value = request.ProcessId });
    cmd.Parameters.Add(new NpgsqlParameter("p_max", NpgsqlTypes.NpgsqlDbType.Integer) { Value = request.MaxStreams });
    cmd.Parameters.Add(new NpgsqlParameter("p_part", NpgsqlTypes.NpgsqlDbType.Integer) { Value = request.PartitionCount });
    cmd.Parameters.Add(new NpgsqlParameter("p_lease", NpgsqlTypes.NpgsqlDbType.Integer) { Value = request.LeaseSeconds });
    cmd.Parameters.Add(new NpgsqlParameter("p_fresh", NpgsqlTypes.NpgsqlDbType.Double) { Value = request.FreshWorkShare });
    // 145: acquisition has its own ROW bound and a steal flag; null rows means "bounded by the stream count".
    cmd.Parameters.Add(new NpgsqlParameter("p_rows", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)request.MaxAcquireRows ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("p_steal", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = request.AllowSteal });
    cmd.Parameters.Add(new NpgsqlParameter("p_persp", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)request.MaxPerspectiveStreams ?? DBNull.Value });
    // 167: the idle band. Null here means "the store's documented default", so the bounds are
    // coalesced to the SAME values IdleBandOptions declares rather than passed as NULL -- a NULL
    // interval compares as unknown, which would leave the band withheld for ever instead of
    // draining on the schedule the defaults promise.
    cmd.Parameters.Add(new NpgsqlParameter("p_idle_settled", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = request.IdleSettled });
    cmd.Parameters.Add(new NpgsqlParameter("p_idle_trickle_after", NpgsqlTypes.NpgsqlDbType.Interval) {
      Value = request.IdleTrickleAfter ?? IdleBandOptions.DEFAULT_TRICKLE_AFTER
    });
    cmd.Parameters.Add(new NpgsqlParameter("p_idle_trickle_slice", NpgsqlTypes.NpgsqlDbType.Integer) {
      Value = request.IdleTrickleSlice ?? IdleBandOptions.DEFAULT_TRICKLE_SLICE
    });
    cmd.Parameters.Add(new NpgsqlParameter("p_idle_force_after", NpgsqlTypes.NpgsqlDbType.Interval) {
      Value = request.IdleForceAfter ?? IdleBandOptions.DEFAULT_FORCE_FULL_DRAIN_AFTER
    });
    // 171 (#917): the outbox's own acquisition row bound and its per-stream run. Null keeps the store's
    // previous behavior (bounded by p_max, one row per chosen head).
    cmd.Parameters.Add(new NpgsqlParameter("p_outbox_rows", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)request.MaxOutboxAcquireRows ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("p_outbox_run", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)request.OutboxRunLength ?? DBNull.Value });
    // 203 (#1254): the cached partition assignment's version, fenced in the claim. Null ranks as before.
    cmd.Parameters.Add(new NpgsqlParameter("p_assignment_epoch", NpgsqlTypes.NpgsqlDbType.Bigint) {
      Value = (object?)request.PartitionAssignment?.Epoch ?? DBNull.Value
    });
    cmd.Parameters.Add(new NpgsqlParameter("p_assignment_revision", NpgsqlTypes.NpgsqlDbType.Bigint) {
      Value = (object?)request.PartitionAssignment?.Revision ?? DBNull.Value
    });
    // 204 (#1286): a direct caller holding its alive-lock is not reported stale between slow beats.
    cmd.Parameters.Add(new NpgsqlParameter("p_alive_lock_held", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = request.AliveLockHeld });
    // 229 (#1638): a row recording another phase than the caller's is reported stale; null judges it by liveness alone.
    cmd.Parameters.Add(new NpgsqlParameter("p_lifecycle_phase", NpgsqlTypes.NpgsqlDbType.Text) {
      Value = (object?)request.LifecyclePhase ?? DBNull.Value
    });
    // 390 (#1853): no new inbox rows while the caller's inbox working set is at its byte budget.
    cmd.Parameters.Add(new NpgsqlParameter("p_acquire_inbox", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = request.AcquireInbox });
    // 740 (#2633): this build's derivation scheme, stamped on an inbox row's first claim.
    cmd.Parameters.Add(new NpgsqlParameter("p_derivation_scheme", NpgsqlTypes.NpgsqlDbType.Smallint) {
      Value = InboxDerivationSchemeSql.CurrentScheme,
    });
    // 1120 (#2958, D5): whether the caller's drain stores what it fetches; the claim then runs no store pass of its own.
    cmd.Parameters.Add(new NpgsqlParameter("p_drain_stores", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = request.DrainStores });
    // 1232 (#3007): the share of the inbox acquisition's bound fresh and re-taken rows are each guaranteed while both have rows.
    cmd.Parameters.Add(new NpgsqlParameter("p_minimum_share", NpgsqlTypes.NpgsqlDbType.Double) { Value = request.MinimumWorkShare });
    // 1340 (#2845): candidate outbox heads per head the acquisition may take.
    cmd.Parameters.Add(new NpgsqlParameter("p_outbox_head_overfetch", NpgsqlTypes.NpgsqlDbType.Integer) { Value = request.OutboxHeadOverfetch });
    // 1486 (#3194): leased streams whose drain/rewind/dispatch is actively in flight on this instance.
    cmd.Parameters.Add(new NpgsqlParameter("p_in_flight_outbox", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) {
      Value = _toUuidArrayOrDbNull(request.InFlightOutboxStreams)
    });
    cmd.Parameters.Add(new NpgsqlParameter("p_in_flight_inbox", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) {
      Value = _toUuidArrayOrDbNull(request.InFlightInboxStreams)
    });
    cmd.Parameters.Add(new NpgsqlParameter("p_in_flight_perspective", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) {
      Value = _toUuidArrayOrDbNull(request.InFlightPerspectiveStreams)
    });
    // 1840 (#3426): an instance with no transport leases only the outbox rows it can deliver, the ones with no destination.
    cmd.Parameters.Add(new NpgsqlParameter("p_has_transport", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = request.HasTransport });

    var rows = new List<ClaimedWorkRow>();
    OutstandingWork? outstanding = null;
    // 171: the claim says in-band, as a notice on this connection, when its outbox acquisition filled
    // its bound. Listened for only for the length of this command.
    var outboxAcquisitionFull = false;
    // 196 (#1226): the claim no longer writes this instance's registration row; it says when the row
    // is missing or stale, and the caller registers after the claim.
    var registrationStale = false;
    // 203 (#1254): the cached partition assignment was superseded or expired; the claim ranked itself.
    var assignmentStale = false;
    // #2554: in map mode the claim found no valid partition map, so it claimed nothing and the instance waits.
    var mapUnavailable = false;
    // #2958: the inbox rows the claim's acquisition leased; null when the claim does not say.
    int? inboxAcquired = null;
    void OnClaimNotice(object? sender, NpgsqlNoticeEventArgs e) {
      inboxAcquired = ClaimAcquisitionNotices.AddInboxAcquired(e.Notice.MessageText, inboxAcquired);
      mapUnavailable |= string.Equals(e.Notice.MessageText, CoordinatorOwnershipNotices.PARTITION_MAP_UNAVAILABLE, StringComparison.Ordinal);
      outboxAcquisitionFull |= string.Equals(e.Notice.MessageText, OutboxClaimNotices.ACQUISITION_FULL, StringComparison.Ordinal);
      registrationStale |= string.Equals(e.Notice.MessageText, OutboxClaimNotices.REGISTRATION_STALE, StringComparison.Ordinal);
      assignmentStale |= string.Equals(e.Notice.MessageText, OutboxClaimNotices.PARTITION_ASSIGNMENT_STALE, StringComparison.Ordinal);
    }
    connection.Notice += OnClaimNotice;
    // #2611: a stale queue table the claim's statistics refresh could not analyze is counted and warned, once per back-off.
    var statisticsSkips = QueueStatisticsRefreshNotices.Watch(connection, metrics, logger);
    // #3155: a perspective claim that ran without its stream-order indexes is counted, and warned the first time.
    var unindexedClaims = PerspectiveClaimIndexNotices.Watch(connection, metrics, logger);
    // #2832: the inbox's copy into the event store runs inside the claim; a collision it refuses is counted here.
    using var collisions = DerivedIdCollisionNotices.Watch(connection, metrics, logger);
    try {
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        rows.Add(new ClaimedWorkRow {
          Source = reader.GetString(0),
          WorkId = await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetGuid(1),
          StreamId = await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetGuid(2),
          PartitionNumber = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetInt32(3),
          // claim_work (migration 390) returns a NULL literal for destination, message type, envelope type, message
          // data, metadata and perspective name in every branch: it returns identity only, and the fetch functions return
          // the rows. Status and attempts are NOT NULL (or 0) in every branch, and the two flags are a false literal.
          Destination = null,
          MessageType = null,
          EnvelopeType = null,
          MessageData = null,
          Metadata = null,
          Status = reader.GetInt32(9),
          Attempts = reader.GetInt32(10),
          IsNewlyStored = reader.GetBoolean(11),
          IsOrphaned = reader.GetBoolean(12),
          PerspectiveName = null,
          // 150: the inbox row's priority and arrival, folded per stream below for the batch hooks.
          Priority = await reader.IsDBNullAsync(14, cancellationToken) ? null : reader.GetInt32(14),
          ReceivedAt = await reader.IsDBNullAsync(15, cancellationToken) ? null : await reader.GetFieldValueAsync<DateTimeOffset>(15, cancellationToken),
          // 570 (#2556): null unless the service owns by map.
          PartitionEpoch = await reader.IsDBNullAsync(16, cancellationToken) ? null : reader.GetInt64(16),
          TenurePartition = await reader.IsDBNullAsync(17, cancellationToken) ? null : reader.GetInt32(17)
        });
      }
      if (request.IncludeOutstanding && await reader.NextResultAsync(cancellationToken)
          && await reader.ReadAsync(cancellationToken)) {
        outstanding = new OutstandingWork {
          InboxRows = reader.GetInt64(0),
          OutboxRows = reader.GetInt64(1),
          PerspectiveRows = reader.GetInt64(2),
        };
      }
    } finally {
      connection.Notice -= OnClaimNotice;
      statisticsSkips.Dispose();
      unindexedClaims.Dispose();
    }
    // #2554: a claim that waited for a map is counted, and warned once per streak; one that had a map ends the streak.
    CoordinatorOwnershipNotices.ReportPartitionMap(mapUnavailable, metrics, logger);
    // #720: a claim that leased or re-emitted work may have queued ownership doorbells; ring them after its commit.
    // #2937: only when it did; a claim that queued nothing skips the round trip.
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, logger, cancellationToken);

    // Phase H step 5d: claim_work no longer projects outbox or inbox bodies: only
    // (work_id, stream_id). The batch carries no outbox rows, and InboxWork stays empty: OutboxDrainWorker
    // publishes what it fetches on demand, and InboxDrainWorker feeds InboxDispatchWorker's channel the same way.
    //
    // v0.657 slice 3: stream_id coalesce moved into StreamIdCoalescer.Coalesce so
    // Guid.Empty rows are recovered via WorkId fallback (with a Warning naming
    // the offending row) instead of being silently dropped. See
    // operations/configuration/empty-stream-id-policy for the production forensic investigation.
    var (perspectiveStreamIds, outboxStreamIds, inboxStreamIds) =
      StreamIdCoalescer.Coalesce(rows, logger);

    return TenureFill.RecordClaim(tenures, new WorkBatch {
      InboxWork = [],
      PerspectiveWork = [],
      PerspectiveStreamIds = perspectiveStreamIds,
      OutboxStreamIds = outboxStreamIds,
      InboxStreamIds = inboxStreamIds,
      InboxStreams = ClaimedInboxStreamFolder.Fold(rows),
      Outstanding = outstanding,
      OutboxAcquisitionFull = outboxAcquisitionFull,
      InboxRowsAcquired = inboxAcquired,
      InstanceRegistrationStale = registrationStale,
      PartitionAssignmentStale = assignmentStale,
      PartitionMapUnavailable = mapUnavailable,
      StreamEpochs = ClaimedTenures.Epochs(rows, r => r.StreamId, r => r.PartitionEpoch),
      StreamPartitions = ClaimedTenures.Partitions(rows, r => r.StreamId, r => r.PartitionEpoch is null ? null : r.TenurePartition)
    });
  }
}
