// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Postgres.Tests.Shared;

/// <summary>
/// The closed-run reclaim's scenarios (#2695, decisions 7 and 15 of the saga closing-the-books plan), against a real
/// database: <c>wh_reclaim_closed_saga_run</c> through <see cref="PostgresClosedRunReclaimer"/>. Shared by the EF Core and
/// Dapper test projects, each running them on a database its own driver's runner migrated.
/// </summary>
/// <remarks>
/// The function is called directly, never behind an application check, so a gap between checking the bookkeeping and
/// removing the progress has nowhere to hide. The run is built from rows: a saga stream (lifecycle events, then the closing
/// event, then a late tick) and, for a run with per-item streams, two events per item stream.
/// </remarks>
internal static class ClosedRunReclaimScenarios {
  private const string SAGA_NAME = "ReclaimProbe";
  private const string CLOSING_TYPE = "Reclaim.Tests.RunClosed, Reclaim.Tests";
  private const string PROGRESS_TYPE = "Reclaim.Tests.Progress, Reclaim.Tests";
  private const string PERSPECTIVE = "Reclaim.Tests.ProgressPerspective";
  private static readonly TimeSpan _grace = TimeSpan.FromDays(7);

  /// <summary>A run in the store: its claim key, its stream, its closing event's version and its item streams.</summary>
  private sealed record Run(string ClosedKey, string FinalityKey, Guid SagaStream, long ClosingVersion, Guid[] ItemStreams);

  /// <summary>A run with no claim at all, open as far as its bookkeeping says, is never cleaned.</summary>
  public static async Task RunNotFinalized_IsNeverCleanedAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    var before = await _snapshotAsync(conn, run);

    var result = await _reclaimAsync(connectionString, run, TimeSpan.Zero);

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.NotEligible);
    await Assert.That(result.EligibleAt).IsNull().Because("an open run has no closed claim to say when it may be reclaimed");
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before).Because("nothing of an open run is removed, even with no grace");
  }

  /// <summary>A run whose ending is decided but whose books are not closed (only the finality claim) is never cleaned.</summary>
  public static async Task FinalButNotClosed_IsNeverCleanedAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.FinalityKey, TimeSpan.FromDays(30));
    var before = await _snapshotAsync(conn, run);

    var result = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.NotEligible);
    await Assert.That(result.EligibleAt).IsNull();
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before).Because("finality is not closure: the books are not closed");
  }

  /// <summary>
  /// A run closed inside the grace is never cleaned, and the answer says when the grace ends: what an early trigger is
  /// rescheduled for.
  /// </summary>
  public static async Task ClosedInsideTheGrace_IsNeverCleanedAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromHours(1));
    var claimedAt = await _claimedAtAsync(conn, run.ClosedKey);
    var before = await _snapshotAsync(conn, run);

    var result = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.NotEligible);
    await Assert.That(result.EligibleAt).IsEqualTo(claimedAt + _grace).Because("the trigger is rescheduled for the end of the grace");
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before);
  }

  /// <summary>
  /// The grace is measured on the database clock: the request carries no time, the claim's own <c>claimed_at</c> and the
  /// database's <c>now()</c> decide, and the same claim is eligible under a shorter grace and not under a longer one.
  /// </summary>
  public static async Task GraceMeasuredOnTheDatabaseClock_NotTheHostsAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 1);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromHours(2));
    var claimedAt = await _claimedAtAsync(conn, run.ClosedKey);

    var tooSoon = await _reclaimAsync(connectionString, run, TimeSpan.FromHours(3));
    var due = await _reclaimAsync(connectionString, run, TimeSpan.FromHours(1));

    await Assert.That(tooSoon.Status).IsEqualTo(ClosedRunReclaimStatus.NotEligible);
    await Assert.That(tooSoon.EligibleAt).IsEqualTo(claimedAt + TimeSpan.FromHours(3))
      .Because("the end of the grace is the database's claimed_at plus the grace");
    await Assert.That(due.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed)
      .Because("two hours old by the database's clock is past a one-hour grace, whatever the host's clock reads");
  }

  /// <summary>
  /// The closed claim's row is locked by the check: a session that tries to release it while the reclaim's transaction is
  /// open waits, and goes through only once the removal has committed. The reclaim is held open at a named point (after
  /// the function returned, before the commit) and the waiting is read from <c>pg_stat_activity</c>, never timed.
  /// </summary>
  public static async Task ClaimRowLockedByTheCheck_CannotBeRemovedBeforeTheDeleteCommitsAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 1);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));

    await using var reclaim = await _openAsync(connectionString);
    await using var tx = await reclaim.BeginTransactionAsync();
    await using (var call = new NpgsqlCommand(
        "SELECT reclaim_status FROM wh_reclaim_closed_saga_run($1, $2, $3, $4, $5, 'Delete', 0)", reclaim, tx)) {
      call.Parameters.AddWithValue(run.ClosedKey);
      call.Parameters.AddWithValue(_grace);
      call.Parameters.AddWithValue(run.SagaStream);
      call.Parameters.AddWithValue(CLOSING_TYPE);
      call.Parameters.AddWithValue(run.ItemStreams);
      await Assert.That((string)(await call.ExecuteScalarAsync())!).IsEqualTo("reclaimed");
    }

    await using var releaser = await _openAsync(connectionString);
    var releaserPid = releaser.ProcessID;
    var release = Task.Run(async () => {
      await using var delete = new NpgsqlCommand("DELETE FROM wh_unique_emission_claims WHERE claim_key = $1", releaser);
      delete.Parameters.AddWithValue(run.ClosedKey);
      return await delete.ExecuteNonQueryAsync();
    });
    await _waitUntilBlockedOnALockAsync(conn, releaserPid, release);

    await Assert.That(release.IsCompleted).IsFalse().Because("the release waits on the row the reclaim's check locked");
    await tx.CommitAsync();

    await Assert.That(await release).IsEqualTo(1).Because("once the removal commits, the release goes through");
    await Assert.That(await _eventCountAsync(conn, run.ItemStreams[0])).IsEqualTo(0L)
      .Because("the removal the lock guarded committed before the claim could go");
  }

  /// <summary>
  /// Topology A: every item stream is purged whole (and marked purged), and the saga stream keeps its closing event and
  /// what was appended after it; its prefix before the closing event is gone.
  /// </summary>
  public static async Task PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 3);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));

    var result = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed);
    await Assert.That(result.ItemStreams).IsEqualTo(3L);
    await Assert.That(result.EventsTruncated).IsEqualTo(run.ClosingVersion - 1);
    foreach (var item in run.ItemStreams) {
      await Assert.That(await _eventCountAsync(conn, item)).IsEqualTo(0L).Because("an item stream is purged whole");
      await Assert.That(await _scalarAsync<long>(conn,
        "SELECT count(*) FROM wh_stream_purge_markers WHERE stream_id = $1 AND perspective_name = '*'", item))
        .IsEqualTo(1L).Because("a purged item stream stays purged for every perspective");
    }
    await Assert.That(await _versionsAsync(conn, run.SagaStream)).IsEquivalentTo([run.ClosingVersion, run.ClosingVersion + 1])
      .Because("the closing event, and the late tick appended after it, remain");
  }

  /// <summary>Topology B: every event before the closing event is truncated from the one saga stream.</summary>
  public static async Task GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 0, progressOnTheSagaStream: 5);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));

    var result = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed);
    await Assert.That(result.ItemStreams).IsEqualTo(0L);
    await Assert.That(result.EventsTruncated).IsEqualTo(run.ClosingVersion - 1).Because("the lifecycle and the item progress before the closing event go");
    await Assert.That(await _versionsAsync(conn, run.SagaStream)).IsEquivalentTo([run.ClosingVersion, run.ClosingVersion + 1]);
  }

  /// <summary>Unprocessed perspective work on a progress event defers the reclaim with nothing removed; processed, it goes.</summary>
  public static async Task PendingPerspectiveWork_DefersAndRetriesAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));
    var owed = await _firstEventIdAsync(conn, run.ItemStreams[1]);
    await _executeAsync(conn, """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id)
      VALUES (gen_random_uuid(), $1, $2, $3)
      """, run.ItemStreams[1], PERSPECTIVE, owed);
    var before = await _snapshotAsync(conn, run);

    var deferred = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(deferred.Status).IsEqualTo(ClosedRunReclaimStatus.Blocked);
    await Assert.That(deferred.IsDeferred).IsTrue();
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before).Because("a deferral removes nothing, not even the other item streams");

    await _executeAsync(conn, "UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_id = $1", owed);
    var retried = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(retried.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed).Because("the retry finds the work done");
    await Assert.That(await _eventCountAsync(conn, run.ItemStreams[1])).IsEqualTo(0L);
  }

  /// <summary>An active destruction hold on a progress event defers the reclaim; once it lapses, the retry removes it.</summary>
  public static async Task DestructionHold_DefersAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));
    var held = await _firstEventIdAsync(conn, run.ItemStreams[0]);
    await _executeAsync(conn, "INSERT INTO wh_event_destruction_hold (event_id, hold_until) VALUES ($1, NOW() + INTERVAL '1 day')", held);
    var before = await _snapshotAsync(conn, run);

    var deferred = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(deferred.Status).IsEqualTo(ClosedRunReclaimStatus.Held);
    await Assert.That(deferred.IsDeferred).IsTrue();
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before);

    await _executeAsync(conn, "UPDATE wh_event_destruction_hold SET hold_until = NOW() - INTERVAL '1 second' WHERE event_id = $1", held);
    var retried = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(retried.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed);
  }

  /// <summary>
  /// #2802: an item stream restored for an append waiting on it is not purged while the append is due for replay; the
  /// reclaim defers, and goes ahead once the append has landed.
  /// </summary>
  public static async Task AnItemStreamWaitingForItsReplay_DefersAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));
    var waiting = Guid.CreateVersion7();
    await _executeAsync(conn, """
      INSERT INTO wh_dead_letters
        (dead_letter_id, source_table, source_id, stream_id, message_type, envelope, failure_reason, attempts_when_dlq,
         generation, recovery_status, next_recovery_at)
      VALUES ($1, 'wh_outbox', $2, $3, 'Reclaim.Tests.Progress', '{}'::jsonb, 27, 0, 'test/1', 0, NOW())
      """, waiting, Guid.CreateVersion7(), run.ItemStreams[1]);
    var before = await _snapshotAsync(conn, run);

    var deferred = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(deferred.Status).IsEqualTo(ClosedRunReclaimStatus.AwaitingReplay);
    await Assert.That(deferred.IsDeferred).IsTrue();
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before);

    await _executeAsync(conn, "UPDATE wh_dead_letters SET recovery_status = 3, recovered_at = NOW() WHERE dead_letter_id = $1", waiting);
    var retried = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(retried.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed)
      .Because("once the waiting append has landed, the run's progress is reclaimed as any other");
  }

  /// <summary>A redelivered trigger finds the run reclaimed and changes nothing: no row, no marker, no audit entry.</summary>
  public static async Task Redelivered_IsANoOpAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));
    await _reclaimAsync(connectionString, run, _grace);
    var markers = await _scalarAsync<string>(conn,
      "SELECT string_agg(stream_id::text || '@' || purged_at::text, ',' ORDER BY stream_id) FROM wh_stream_purge_markers WHERE stream_id = ANY($1)",
      run.ItemStreams);
    var audits = await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_stream_purge_audit");

    var again = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(again.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed);
    await Assert.That(again.ItemStreams).IsEqualTo(0L).Because("nothing is left to purge");
    await Assert.That(again.EventsTruncated).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<string>(conn,
      "SELECT string_agg(stream_id::text || '@' || purged_at::text, ',' ORDER BY stream_id) FROM wh_stream_purge_markers WHERE stream_id = ANY($1)",
      run.ItemStreams)).IsEqualTo(markers).Because("the purge markers are not written again");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_stream_purge_audit")).IsEqualTo(audits);
    await Assert.That(await _versionsAsync(conn, run.SagaStream)).IsEquivalentTo([run.ClosingVersion, run.ClosingVersion + 1]);
  }

  /// <summary>
  /// Archive: the item streams are sealed with their events kept (the scheduled disposition archives them later), and the
  /// saga stream's prefix is moved to the archive table rather than discarded.
  /// </summary>
  public static async Task Archive_SealsTheItemStreamsAndArchivesThePrefixAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));

    var result = await _reclaimAsync(connectionString, run, _grace, ClosedRunDisposition.Archive);

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed);
    await Assert.That(result.ItemStreams).IsEqualTo(2L);
    foreach (var item in run.ItemStreams) {
      await Assert.That(await _scalarAsync<string>(conn, "SELECT state FROM wh_stream_lifecycle WHERE stream_id = $1", item))
        .IsEqualTo("Sealed");
      await Assert.That(await _eventCountAsync(conn, item)).IsEqualTo(2L).Because("a sealed item stream keeps its events until its disposition");
    }
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_archive WHERE stream_id = $1", run.SagaStream))
      .IsEqualTo(run.ClosingVersion - 1).Because("the prefix is archived, readable through read-through");
    await Assert.That(await _versionsAsync(conn, run.SagaStream)).IsEquivalentTo([run.ClosingVersion, run.ClosingVersion + 1]);
  }

  /// <summary>
  /// A late item event on a purged item stream is skipped, not applied: the purge marker the reclaim left is what every
  /// perspective consults before it would recreate the item's row.
  /// </summary>
  public static async Task LateItemEventOnAPurgedStream_IsSkippedNotRecreatedAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 1);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));
    await using var dataSource = NpgsqlDataSource.Create(connectionString);
    var markers = new PostgresPerspectivePurgeMarkerStore(dataSource.OpenConnectionAsync);
    await Assert.That(await markers.IsPurgedAsync(run.ItemStreams[0], PERSPECTIVE)).IsFalse();

    await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(await markers.IsPurgedAsync(run.ItemStreams[0], PERSPECTIVE)).IsTrue()
      .Because("the perspective runner skips a late event on a stream marked purged instead of recreating its row");
  }

  /// <summary>debug_mode keeps every event for forensics: the reclaim removes nothing and defers.</summary>
  public static async Task DebugMode_RemovesNothingAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 1);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));
    await _executeAsync(conn, "UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'debug_mode'");
    var before = await _snapshotAsync(conn, run);

    var result = await _reclaimAsync(connectionString, run, _grace);

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.DebugSkipped);
    await Assert.That(result.IsDeferred).IsTrue();
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before);
  }

  /// <summary>A run stream with no closing event is not truncated, and nothing else of the batch is removed either.</summary>
  public static async Task NoClosingEvent_RemovesNothingAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 1);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));
    var before = await _snapshotAsync(conn, run);

    var result = await new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct)).ReclaimAsync(new ClosedRunReclaimRequest {
      ClosedClaimKey = run.ClosedKey,
      Grace = _grace,
      RunStreamId = run.SagaStream,
      ClosingEventType = "Reclaim.Tests.NeverWritten, Reclaim.Tests",
      ItemStreamIds = run.ItemStreams,
    });

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.NoClosingEvent);
    await Assert.That(result.IsDeferred).IsFalse();
    await Assert.That(await _snapshotAsync(conn, run)).IsEquivalentTo(before);
  }

  /// <summary>A batch of item streams alone (no run stream) purges them and truncates nothing.</summary>
  public static async Task ItemBatchWithoutTheRunStream_PurgesOnlyTheItemsAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = await _seedRunAsync(conn, items: 2);
    await _claimAsync(conn, run.ClosedKey, TimeSpan.FromDays(8));

    var result = await new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct)).ReclaimAsync(new ClosedRunReclaimRequest {
      ClosedClaimKey = run.ClosedKey,
      Grace = _grace,
      ItemStreamIds = [.. run.ItemStreams, Guid.Empty],
    });

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.Reclaimed);
    await Assert.That(result.ItemStreams).IsEqualTo(2L).Because("the empty stream id is ignored, never purged");
    await Assert.That(result.EventsTruncated).IsEqualTo(0L);
    await Assert.That(await _eventCountAsync(conn, run.SagaStream)).IsEqualTo(run.ClosingVersion + 1);
  }

  /// <summary>A disposition the function does not know is refused, not read as Delete.</summary>
  public static async Task UnknownDisposition_IsRefusedAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    await using var call = new NpgsqlCommand(
      "SELECT * FROM wh_reclaim_closed_saga_run('saga-closed:x:y', INTERVAL '1 day', NULL, NULL, ARRAY[]::uuid[], 'Keep', 0)", conn);

    var refused = await Assert.ThrowsAsync<PostgresException>(async () => await call.ExecuteNonQueryAsync());

    await Assert.That(refused!.SqlState).IsEqualTo("22023");
  }

  /// <summary>
  /// The scan reads closed runs straight from their closed claims (#2762): a closed claim with no reclaim claim beside it
  /// is named, with its closing event's tenant and entity and the claim's own time; one with a reclaim claim, a claim of
  /// another kind and a closed claim whose key does not end in a run id are not. A run whose closing event is not found
  /// has no tenant and the empty entity.
  /// </summary>
  public static async Task Scan_NamesTheClosedRunsWithNoReclaimClaim_WithTheirTenantAndEntityAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var unarmed = Guid.CreateVersion7();
    var entity = Guid.CreateVersion7();
    await _appendClosingEventAsync(conn, unarmed, """{"t":"tenant-a"}""", $$"""{"EntityId":"{{entity}}","SagaName":"{{SAGA_NAME}}"}""");
    await _claimAsync(conn, $"saga-closed:{SAGA_NAME}:{unarmed}", TimeSpan.FromDays(2));
    var unarmedClosedAt = await _claimedAtAsync(conn, $"saga-closed:{SAGA_NAME}:{unarmed}");
    var noClosingEvent = Guid.CreateVersion7();
    await _claimAsync(conn, $"saga-closed:Other:Name:{noClosingEvent}", TimeSpan.FromDays(1));
    var noClosingEventClosedAt = await _claimedAtAsync(conn, $"saga-closed:Other:Name:{noClosingEvent}");
    var armed = Guid.CreateVersion7();
    await _claimAsync(conn, $"saga-closed:{SAGA_NAME}:{armed}", TimeSpan.FromDays(3));
    await _claimAsync(conn, $"saga-reclaim:{SAGA_NAME}:{armed}", TimeSpan.FromDays(3));
    await _claimAsync(conn, $"saga-completed:{SAGA_NAME}:{Guid.CreateVersion7()}", TimeSpan.FromDays(3));
    await _claimAsync(conn, $"saga-closed:{SAGA_NAME}:not-a-run-id", TimeSpan.FromDays(3));

    var scan = await new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct)).ScanClosedRunsAsync(null, 100, CLOSING_TYPE);

    await Assert.That(scan).IsNotNull();
    await Assert.That(scan!.ResumeAfter).IsNull().Because("a window that reads fewer claims than it may has reached the end");
    UnarmedClosedRun[] expected = [
      new("Other:Name", noClosingEvent, noClosingEventClosedAt, null, Guid.Empty),
      new(SAGA_NAME, unarmed, unarmedClosedAt, "tenant-a", entity),
    ];
    await Assert.That(scan.Unarmed).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("closed claims are read in key order; a saga name may hold a colon, the run id is what follows the last one");
  }

  /// <summary>
  /// A run whose stream was archived whole has no closing event in the hot store, so the scan named it with no tenant and
  /// its trigger was published in no scope at all (#2864). It is named with its stream's tenant, which the stream ledger
  /// keeps for an archived stream; a run whose closing event is hot is still named with that event's tenant.
  /// </summary>
  public static async Task Scan_ARunWhoseStreamIsArchived_IsNamedWithItsStreamsTenantAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var archived = Guid.CreateVersion7();
    await _claimAsync(conn, $"saga-closed:{SAGA_NAME}:{archived}", TimeSpan.FromDays(2));
    var archivedClosedAt = await _claimedAtAsync(conn, $"saga-closed:{SAGA_NAME}:{archived}");
    await _executeAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, state)
      VALUES ($1, 'Reclaim.Tests', 'tenant-b', NOW() - INTERVAL '3 days', NOW() - INTERVAL '3 days', 4, 'Archived')
      """, archived);
    var hot = Guid.CreateVersion7();
    await _appendClosingEventAsync(conn, hot, """{"t":"tenant-a"}""", $$"""{"SagaName":"{{SAGA_NAME}}"}""");
    await _executeAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, state)
      VALUES ($1, 'Reclaim.Tests', 'tenant-z', NOW(), NOW(), 1, 'Active')
      """, hot);
    await _claimAsync(conn, $"saga-closed:{SAGA_NAME}:{hot}", TimeSpan.FromDays(2));

    var scan = await new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct)).ScanClosedRunsAsync(null, 100, CLOSING_TYPE);

    await Assert.That(scan!.Unarmed.Single(r => r.RunId == archived))
      .IsEqualTo(new UnarmedClosedRun(SAGA_NAME, archived, archivedClosedAt, "tenant-b", Guid.Empty))
      .Because("the trigger is published in the run's tenant, and the ledger keeps it for a stream archived whole");
    await Assert.That(scan.Unarmed.Single(r => r.RunId == hot).TenantId).IsEqualTo("tenant-a")
      .Because("a hot closing event names the tenant it was written in, ahead of the ledger");
  }

  private const string TRIGGER_TYPE = "Whizbang.Sagas.SagaReclaimDueEvent, Whizbang.Sagas";
  private const string REARM_ACTOR = "whizbang:saga-reclaim-rearm";

  /// <summary>
  /// #3077: a closed run whose reclaim trigger was armed and then dead-lettered for good kept its reclaim claim, which the
  /// scan reads as armed, so the run was never reclaimed. Its claim is released and its held dead letters settled as
  /// superseded, and it is named, with its tenant and entity, for the sweep to arm again; a run whose trigger is still
  /// coming, whose dead letter recovery is still trying, that was re-armed its limit of times, or of a saga this host
  /// does not run is left alone.
  /// </summary>
  public static async Task Release_AClosedRunWhoseTriggerDeadLettered_IsNamedToBeArmedAgainInItsTenantAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var entity = Guid.CreateVersion7();
    var stranded = await _closedArmedRunAsync(conn, SAGA_NAME, entity);
    await _triggerDeadLetterAsync(conn, stranded, status: 2);
    await _triggerDeadLetterAsync(conn, stranded, status: 2);
    var closedAt = await _claimedAtAsync(conn, $"saga-closed:{SAGA_NAME}:{stranded}");
    var coming = await _closedArmedRunAsync(conn, SAGA_NAME, entity);
    await _triggerDeadLetterAsync(conn, coming, status: 2);
    await _executeAsync(conn, """
      INSERT INTO wh_outbox (message_id, destination, message_type, envelope_type, event_data, metadata, scope, status, attempts,
                             partition_number, stream_id, is_event, flags, created_at)
      VALUES ($1, 'sagas', $2, 'env', '{}'::jsonb, '{}'::jsonb, NULL, 1, 0, 0, $3, true, 0, NOW())
      """, Guid.CreateVersion7(), TRIGGER_TYPE, coming);
    var retrying = await _closedArmedRunAsync(conn, SAGA_NAME, entity);
    await _triggerDeadLetterAsync(conn, retrying, status: 2);
    await _triggerDeadLetterAsync(conn, retrying, status: 0);
    var spent = await _closedArmedRunAsync(conn, SAGA_NAME, entity);
    await _triggerDeadLetterAsync(conn, spent, status: 2);
    for (var rearm = 0; rearm < 3; rearm++) {
      await _triggerDeadLetterAsync(conn, spent, status: 4, actor: REARM_ACTOR);
    }
    var foreign = await _closedArmedRunAsync(conn, "OtherSaga", entity);
    await _triggerDeadLetterAsync(conn, foreign, status: 2);

    var released = await new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct))
      .ReleaseDeadLetteredReclaimsAsync(TRIGGER_TYPE, [SAGA_NAME], CLOSING_TYPE, limit: 100, maxRearms: 3);

    await Assert.That(released).IsEquivalentTo([new UnarmedClosedRun(SAGA_NAME, stranded, closedAt, "tenant-a", entity)])
      .Because("only the run whose one trigger dead-lettered for good, of a saga this host runs, is armed again");
    await Assert.That(await _scalarAsync<long>(conn,
        "SELECT count(*) FROM wh_unique_emission_claims WHERE claim_key = $1", $"saga-reclaim:{SAGA_NAME}:{stranded}"))
      .IsEqualTo(0L).Because("the released claim lets the sweep publish the run's trigger again, once");
    await Assert.That(await _scalarAsync<long>(conn, """
        SELECT count(*) FROM wh_dead_letters
        WHERE stream_id = $1 AND recovery_status = 4 AND operator_actor = $2 AND operator_notes LIKE '%superseded%'
        """, stranded, REARM_ACTOR)).IsEqualTo(2L)
      .Because("its held dead letters are settled as superseded by the re-armed trigger, and count toward the limit");
    foreach (var kept in new[] { coming, retrying, spent }) {
      await Assert.That(await _scalarAsync<long>(conn,
          "SELECT count(*) FROM wh_unique_emission_claims WHERE claim_key = $1", $"saga-reclaim:{SAGA_NAME}:{kept}"))
        .IsEqualTo(1L);
    }
    await Assert.That(await _scalarAsync<long>(conn,
        "SELECT count(*) FROM wh_unique_emission_claims WHERE claim_key = $1", $"saga-reclaim:OtherSaga:{foreign}"))
      .IsEqualTo(1L).Because("a saga this host does not run is left for the host that does");
  }

  /// <summary>
  /// #3077: a stranded run whose closing event the hot store no longer holds, and whose stream the ledger does not keep,
  /// is still released and named to be armed again, with no tenant and the empty entity, as the scan names such a run; a
  /// reclaimer given the service's schema calls the function in that schema.
  /// </summary>
  public static async Task Release_ARunWithNoClosingEvent_IsNamedWithNoTenantAndTheEmptyEntity_ThroughTheSchemaAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var run = Guid.CreateVersion7();
    await _claimAsync(conn, $"saga-closed:{SAGA_NAME}:{run}", TimeSpan.FromDays(2));
    await _claimAsync(conn, $"saga-reclaim:{SAGA_NAME}:{run}", TimeSpan.FromDays(2));
    var closedAt = await _claimedAtAsync(conn, $"saga-closed:{SAGA_NAME}:{run}");
    await _triggerDeadLetterAsync(conn, run, status: 2);

    var released = await new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct), schema: "public")
      .ReleaseDeadLetteredReclaimsAsync(TRIGGER_TYPE, [SAGA_NAME], CLOSING_TYPE, limit: 100, maxRearms: 3);

    await Assert.That(released).IsEquivalentTo([new UnarmedClosedRun(SAGA_NAME, run, closedAt, null, Guid.Empty)])
      .Because("a run whose closing event and ledger entry are gone has no tenant to arm it in, and no entity");
  }

  // A closed run whose reclaim was armed: its closing event in tenant-a, its closed claim two days old, its reclaim claim.
  private static async Task<Guid> _closedArmedRunAsync(NpgsqlConnection conn, string saga, Guid entity) {
    var run = Guid.CreateVersion7();
    await _appendClosingEventAsync(conn, run, """{"t":"tenant-a"}""", $$"""{"EntityId":"{{entity}}","SagaName":"{{saga}}"}""");
    await _claimAsync(conn, $"saga-closed:{saga}:{run}", TimeSpan.FromDays(2));
    await _claimAsync(conn, $"saga-reclaim:{saga}:{run}", TimeSpan.FromDays(2));
    return run;
  }

  // A dead letter of the run's reclaim trigger at the receiver, in the given recovery status.
  private static Task _triggerDeadLetterAsync(NpgsqlConnection conn, Guid run, int status, string? actor = null) =>
    _executeAsync(conn, """
      INSERT INTO wh_dead_letters (dead_letter_id, source_table, source_id, stream_id, message_type, envelope, failure_reason,
                                   attempts_when_dlq, generation, recovery_status, operator_actor)
      VALUES ($1, 'wh_inbox', $2, $3, $4, '{}'::jsonb, 35, 1, 'gen/1', $5, $6)
      """, Guid.CreateVersion7(), Guid.CreateVersion7(), run, TRIGGER_TYPE, status, (object?)actor ?? DBNull.Value);

  /// <summary>
  /// One call reads at most its window of closed claims, armed or not, and says where it ended; the next call resumes
  /// after that key, and the call that reads the last of them says it reached the end.
  /// </summary>
  public static async Task Scan_ReadsOneWindowPerCall_AndResumesWhereItEndedAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    var keys = new List<string>();
    for (var i = 0; i < 3; i++) {
      var run = Guid.CreateVersion7();
      keys.Add($"saga-closed:{SAGA_NAME}:{run}");
      await _claimAsync(conn, keys[^1], TimeSpan.FromDays(1));
    }
    var armedKey = keys[0];
    await _claimAsync(conn, "saga-reclaim:" + armedKey["saga-closed:".Length..], TimeSpan.FromDays(1));
    keys.Sort(StringComparer.Ordinal);
    var reclaimer = new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct));

    var first = await reclaimer.ScanClosedRunsAsync(null, 2, CLOSING_TYPE);
    var second = await reclaimer.ScanClosedRunsAsync(first!.ResumeAfter, 2, CLOSING_TYPE);

    await Assert.That(first.ResumeAfter).IsEqualTo(keys[1]).Because("the first window read the first two closed claims");
    await Assert.That(second!.ResumeAfter).IsNull();
    await Assert.That(first.Unarmed.Concat(second.Unarmed).Select(r => $"saga-closed:{r.SagaName}:{r.RunId}"))
      .IsEquivalentTo(keys.Where(k => k != armedKey))
      .Because("every unarmed run is named once across the windows, and the armed one in none");
  }

  /// <summary>
  /// The scan reads the closed claims through their own index, never the whole claim table, so its cost per call is its
  /// window whatever else the table holds; the index holds only closed claims, so no other claim's insert writes to it.
  /// </summary>
  public static async Task Scan_ReadsTheClosedClaimIndex_NotTheClaimTableAsync(string connectionString) {
    await using var conn = await _openAsync(connectionString);
    await _executeAsync(conn, "SET enable_seqscan = off");
    await using var explain = new NpgsqlCommand("""
      EXPLAIN SELECT c.claim_key FROM wh_unique_emission_claims c
      WHERE starts_with(c.claim_key, 'saga-closed:') AND (c.claim_key COLLATE "C") > ''
      ORDER BY (c.claim_key COLLATE "C") LIMIT 10
      """, conn);
    var plan = new List<string>();
    await using (var reader = await explain.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        plan.Add(reader.GetString(0));
      }
    }
    await using var definition = new NpgsqlCommand(
      "SELECT indexdef FROM pg_indexes WHERE indexname = 'idx_wh_unique_emission_claims_saga_closed'", conn);
    var indexDef = (string?)await definition.ExecuteScalarAsync();

    await Assert.That(string.Join('\n', plan)).Contains("idx_wh_unique_emission_claims_saga_closed");
    await Assert.That(indexDef).IsNotNull();
    await Assert.That(indexDef!).Contains("WHERE starts_with(claim_key, 'saga-closed:'");
  }

  // -------------------------------------------------------------------------------------------

  private static Task<ClosedRunReclaimResult> _reclaimAsync(
      string connectionString, Run run, TimeSpan grace, ClosedRunDisposition disposition = ClosedRunDisposition.Delete) =>
    new PostgresClosedRunReclaimer(ct => _openAsync(connectionString, ct)).ReclaimAsync(new ClosedRunReclaimRequest {
      ClosedClaimKey = run.ClosedKey,
      Grace = grace,
      RunStreamId = run.SagaStream,
      ClosingEventType = CLOSING_TYPE,
      ItemStreamIds = run.ItemStreams,
      Disposition = disposition,
    });

  /// <summary>
  /// A run: the saga stream holds an initiated event, any progress written on it (topology B), a completed event, the
  /// closing event and a late tick after it; each item stream (topology A) holds a started and a completed event.
  /// </summary>
  private static async Task<Run> _seedRunAsync(NpgsqlConnection conn, int items, int progressOnTheSagaStream = 0) {
    var sagaId = Guid.CreateVersion7();
    long version = 0;
    await _appendAsync(conn, sagaId, ++version, "Reclaim.Tests.Initiated, Reclaim.Tests");
    for (var i = 0; i < progressOnTheSagaStream; i++) {
      await _appendAsync(conn, sagaId, ++version, PROGRESS_TYPE);
    }
    await _appendAsync(conn, sagaId, version + 1, "Reclaim.Tests.Completed, Reclaim.Tests");
    var closing = version + 2;
    await _appendAsync(conn, sagaId, closing, CLOSING_TYPE);
    await _appendAsync(conn, sagaId, closing + 1, "Reclaim.Tests.LateTick, Reclaim.Tests");

    var itemStreams = new Guid[items];
    for (var i = 0; i < items; i++) {
      itemStreams[i] = Guid.CreateVersion7();
      await _appendAsync(conn, itemStreams[i], 1, PROGRESS_TYPE);
      await _appendAsync(conn, itemStreams[i], 2, PROGRESS_TYPE);
    }
    return new Run($"saga-closed:{SAGA_NAME}:{sagaId}", $"saga-completed:{SAGA_NAME}:{sagaId}", sagaId, closing, itemStreams);
  }

  private static Task _appendAsync(NpgsqlConnection conn, Guid stream, long version, string type) =>
    _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at)
      VALUES ($1, $2, $2, 'Reclaim.Tests', $3, $4, NOW())
      """, Guid.CreateVersion7(), stream, type, (int)version);

  /// <summary>A run's closing event, on its stream, with its scope and its body.</summary>
  private static async Task _appendClosingEventAsync(NpgsqlConnection conn, Guid stream, string scope, string body) {
    var eventId = Guid.CreateVersion7();
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, scope)
      VALUES ($1, $2, $2, 'Reclaim.Tests', $3, 1, NOW(), $4::jsonb)
      """, eventId, stream, CLOSING_TYPE, scope);
    await _executeAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES ($1, $2::jsonb, '{}'::jsonb)", eventId, body);
  }

  /// <summary>Takes a claim aged by the database's own clock.</summary>
  private static Task _claimAsync(NpgsqlConnection conn, string key, TimeSpan age) =>
    _executeAsync(conn, """
      INSERT INTO wh_unique_emission_claims (claim_key, claimed_by_event_id, claimed_at, expires_at)
      VALUES ($1, gen_random_uuid(), NOW() - $2, NOW() - $2 + INTERVAL '30 minutes')
      """, key, age);

  /// <summary>The claim's time as the database holds it; Npgsql reads a scalar timestamptz as a UTC DateTime.</summary>
  private static async Task<DateTimeOffset> _claimedAtAsync(NpgsqlConnection conn, string key) =>
    new(DateTime.SpecifyKind(
      await _scalarAsync<DateTime>(conn, "SELECT claimed_at FROM wh_unique_emission_claims WHERE claim_key = $1", key),
      DateTimeKind.Utc));

  private static Task<Guid> _firstEventIdAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync<Guid>(conn, "SELECT event_id FROM wh_event_store WHERE stream_id = $1 ORDER BY version LIMIT 1", stream);

  private static Task<long> _eventCountAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store WHERE stream_id = $1", stream);

  private static async Task<long[]> _versionsAsync(NpgsqlConnection conn, Guid stream) {
    await using var read = new NpgsqlCommand("SELECT version FROM wh_event_store WHERE stream_id = $1 ORDER BY version", conn);
    read.Parameters.AddWithValue(stream);
    var versions = new List<long>();
    await using var reader = await read.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      versions.Add(Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
    }
    return [.. versions];
  }

  /// <summary>The run's events, per stream, and its purge markers: what a reclaim that did nothing must leave alone.</summary>
  private static async Task<string[]> _snapshotAsync(NpgsqlConnection conn, Run run) {
    var lines = new List<string>();
    foreach (var stream in run.ItemStreams.Prepend(run.SagaStream)) {
      lines.Add($"{stream}:{string.Join(',', await _versionsAsync(conn, stream))}");
      lines.Add($"{stream}:markers={await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_stream_purge_markers WHERE stream_id = $1", stream)}");
      lines.Add($"{stream}:archived={await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_archive WHERE stream_id = $1", stream)}");
      lines.Add($"{stream}:sealed={await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_stream_lifecycle WHERE stream_id = $1 AND sealed_at IS NOT NULL", stream)}");
    }
    return [.. lines];
  }

  /// <summary>
  /// Waits for the session to be waiting on a lock, as <c>pg_stat_activity</c> reports it: the transition the test
  /// depends on, read rather than timed. Fails at once if the session finished instead of waiting.
  /// </summary>
  private static async Task _waitUntilBlockedOnALockAsync(NpgsqlConnection observer, int pid, Task waiter) {
    using var giveUp = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    while (true) {
      if (waiter.IsCompleted) {
        await waiter;
        throw new InvalidOperationException("the release finished without waiting on the locked claim row");
      }
      var waiting = await _scalarAsync<bool>(observer,
        "SELECT COALESCE(bool_or(wait_event_type = 'Lock'), false) FROM pg_stat_activity WHERE pid = $1", pid);
      if (waiting) {
        return;
      }
      await Task.Delay(TimeSpan.FromMilliseconds(10), giveUp.Token); // review-checks:allow: Postgres has no notification for a lock wait starting; a bounded read of pg_stat_activity
    }
  }

  private static async Task<NpgsqlConnection> _openAsync(string connectionString) => await _openAsync(connectionString, CancellationToken.None);

  private static async ValueTask<NpgsqlConnection> _openAsync(string connectionString, CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.AddWithValue(arg);
    }
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.AddWithValue(arg);
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
