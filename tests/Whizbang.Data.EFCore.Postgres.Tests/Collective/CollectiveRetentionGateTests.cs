// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Data.Dapper.Postgres.Tests;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The collective-stream retention gate (#3028 D8, #3031, bounds row 10): a collective's stream is never purged and its
/// archive never deleted while an apply of the collective still needs the payload: it holds a stamp (an index read by
/// the stamp's apply), an open absence awaits it (the extension point phase 4 fills), or it stamps and is unfinished. An
/// operator purge is refused naming the applies; forced, it records a loss report. A purged record's stamps go with it.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1360_ACollectiveStreamKeepsItsHistoryWhileStampsNeedIt.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamPurger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStreamRetention.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard4")]
public class CollectiveRetentionGateTests : EFCoreTestBase {
  [Test]
  public async Task AnApplyRecord_NamesItsCollectivesStream_HotOrArchivedAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (hotStream, archivedStream) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var hot = await sql.EventAsync(hotStream, 1);
    var archived = await sql.EventAsync(archivedStream, 1, archived: true);

    var hotApply = await sql.ApplyAsync(hot, model);
    var archivedApply = await sql.ApplyAsync(archived, model);
    var unknownApply = await sql.ApplyAsync(Guid.CreateVersion7(), model);

    await Assert.That(await _streamOfAsync(sql, hotApply)).IsEqualTo(hotStream);
    await Assert.That(await _streamOfAsync(sql, archivedApply)).IsEqualTo(archivedStream)
      .Because("a collective already archived is found in the archive table");
    await Assert.That(await _streamOfAsync(sql, unknownApply)).IsNull().Because("a collective stored nowhere names no stream");
  }

  // A stream's dependents are read with the tenant each apply recorded, or none.
  [Test]
  public async Task AStreamsDependents_AreReadWithTheirTenant_OrNoneAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stream, events) = await sql.SeedStreamAsync(2);
    var tenanted = await sql.ApplyAsync(events[0], model, stamps: 1);
    var untenanted = await sql.ApplyAsync(events[1], model, stamps: 1);
    await sql.ExecuteAsync("UPDATE wh_collective_apply_progress SET tenant = NULL WHERE apply_id = @a", ("a", untenanted));
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), tenanted);
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), untenanted);
    await using var connection = await sql.OpenAsync();

    var dependents = await Whizbang.Data.Postgres.Collective.CollectiveStreamRetention.DependentsAsync(
      connection, null, string.Empty, [stream], CancellationToken.None);

    await Assert.That(dependents.Select(static d => (d.ApplyId, d.Tenant)).OrderBy(static d => d.ApplyId).ToList())
      .IsEquivalentTo([(tenanted, (string?)"tenant-a"), (untenanted, (string?)null)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task APurge_WithLiveStampsOrOpenAbsences_IsRefusedAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stamped, stampedEvents) = await sql.SeedStreamAsync(1);
    var (awaited, awaitedEvents) = await sql.SeedStreamAsync(1);
    var stampedApply = await sql.ApplyAsync(stampedEvents[0], model, stamps: 1);
    var awaitedApply = await sql.ApplyAsync(awaitedEvents[0], model);
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), stampedApply);
    await sql.AwaitedAsync(awaitedApply);
    using var meters = new CollectiveRetentionMeters();
    var logger = new CollectiveRetentionLogger<PostgresStreamPurger>();
    var purger = new PostgresStreamPurger(_ => sql.OpenConnectionAsync(), logger: logger) { CollectiveMetrics = meters.Metrics };

    var refusedStamps = await _refusalAsync(purger, _request([stamped]));
    var refusedAbsence = await _refusalAsync(purger, _request([awaited]));
    var refusedDryRun = await _refusalAsync(purger, _request([stamped]) with { DryRun = true });

    await Assert.That(refusedStamps.Dependents.Select(d => (d.StreamId, d.ApplyId, d.CollectiveId, d.HoldsStamps)))
      .IsEquivalentTo([(stamped, stampedApply, stampedEvents[0], true)]);
    await Assert.That(refusedStamps.Message).Contains($"apply {stampedApply} of collective {stampedEvents[0]}")
      .Because("the refusal names the applies");
    await Assert.That(refusedAbsence.Dependents.Select(d => (d.ApplyId, d.Awaited, d.HoldsStamps)))
      .IsEquivalentTo([(awaitedApply, true, false)]).Because("an open absence may still need the apply at its record's return");
    await Assert.That(refusedDryRun.Dependents.Select(d => d.ApplyId)).IsEquivalentTo([stampedApply])
      .Because("a dry run is refused the same way, so the operator learns it before purging");
    await Assert.That(await sql.ScalarAsync<long>(
        "SELECT count(*) FROM wh_event_store WHERE stream_id = ANY(@s)", ("s", new[] { stamped, awaited })))
      .IsEqualTo(2L).Because("nothing was purged");
    await Assert.That(meters.Read("whizbang.collective.stream_purge_refused")).IsEqualTo(2L)
      .Because("each refused purge counts once; a dry run changes nothing and is not counted");
    await Assert.That(logger.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
        && e.Message.Contains($"apply {stampedApply}", StringComparison.Ordinal))).IsEqualTo(2)
      .Because("each refusal is logged naming the applies, the dry run's too");
  }

  // #3028 A.7 with D8: an absence awaits an apply while its record's return may still need it: open, with the collective
  // committed after the record left or in flight then; or returned and still catching up below the apply. Only an apply
  // that defers the absence's state (its recorded coverage) in the record's tenant, or one of no tenant, is caught up, so
  // only such an apply is awaited.
  [Test]
  public async Task AnAbsence_AwaitsAnApply_OnlyWhileTheRecordsReturnMayStillCatchItUpAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var stream = Guid.CreateVersion7();
    var (early, late, inFlight) = (await sql.EventAsync(stream, 1), await sql.EventAsync(stream, 2), await sql.EventAsync(stream, 3));
    await sql.ExecuteAsync(
      "UPDATE wh_event_store SET commit_sequence = CASE event_id WHEN @a THEN 5 WHEN @b THEN 20 ELSE 7 END WHERE stream_id = @s",
      ("a", early), ("b", late), ("s", stream));
    // Coverage: soft deleted in bits 0-1, archived in 2-3, evicted in 4-5; 2 defers, 3 skips.
    var handler = 0;
    // One handler each: an apply record is keyed by its collective and handler.
    async Task<long> applyAsync(Guid collective, short coverage, string? tenant = "tenant-a") {
      var apply = await sql.ApplyAsync(collective, model, entryKey: $"H.Bonus{++handler}:M");
      await sql.ExecuteAsync("UPDATE wh_collective_apply_progress SET coverage = @c, tenant = NULLIF(@t, '') WHERE apply_id = @a",
        ("c", coverage), ("t", tenant ?? ""), ("a", apply));
      return apply;
    }
    var deferred = await applyAsync(late, 2);
    var skipped = await applyAsync(late, 3);
    var before = await applyAsync(early, 2);
    var unfinished = await applyAsync(inFlight, 2);
    var otherTenant = await applyAsync(late, 2, "tenant-b");
    var noTenant = await applyAsync(late, 2, tenant: null);
    var archivedOnly = await applyAsync(late, 2 << 2);
    await sql.ExecuteAsync(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark, unfinished) "
      + "VALUES (@n, gen_random_uuid(), gen_random_uuid(), 1, 'tenant-a', 10, ARRAY[@u]::uuid[])",
      ("n", CollectiveRetentionSql.MODEL), ("u", inFlight));

    var awaitedWhileOpen = await _awaitedAsync(sql, model, deferred, skipped, before, unfinished, otherTenant, noTenant, archivedOnly);
    // The record came back at 30, and its catch-up reached the deferred apply.
    await sql.ExecuteAsync(
      "UPDATE wh_collective_absences SET returned_mark = 30, caught_up_through = @d WHERE model_name = @n",
      ("d", deferred), ("n", CollectiveRetentionSql.MODEL));
    var awaitedCatchingUp = await _awaitedAsync(sql, model, deferred, noTenant);
    await sql.ExecuteAsync("UPDATE wh_collective_absences SET caught_up_at = NOW() WHERE model_name = @n", ("n", CollectiveRetentionSql.MODEL));
    var awaitedCaughtUp = await _awaitedAsync(sql, model, noTenant);

    await Assert.That(awaitedWhileOpen).IsEquivalentTo([deferred, unfinished, noTenant])
      .Because("deferred after the record left, or in flight then, in its tenant or none; a skip, an earlier collective, "
        + "another tenant's apply and one deferring only archived records are not caught up");
    await Assert.That(awaitedCatchingUp).IsEquivalentTo([noTenant]).Because("the catch-up has passed the deferred apply");
    await Assert.That(awaitedCaughtUp).IsEmpty().Because("a caught-up absence awaits nothing");
  }

  // #3028 A.7: an absence awaits an apply whose collective the stamper has not reached yet, open or still catching up: the
  // collective can only be newer than the departure, so its return may still catch it up.
  [Test]
  public async Task AnAbsence_AwaitsAnApplyWhoseCollectiveTheStamperHasNotReachedAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var unstamped = await sql.EventAsync(Guid.CreateVersion7(), 1);
    var apply = await sql.ApplyAsync(unstamped, model);
    await sql.ExecuteAsync("UPDATE wh_collective_apply_progress SET coverage = 2 WHERE apply_id = @a", ("a", apply));
    await sql.ExecuteAsync(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark) "
      + "VALUES (@n, gen_random_uuid(), gen_random_uuid(), 1, 'tenant-a', 10)", ("n", CollectiveRetentionSql.MODEL));

    var whileOpen = await _awaitedAsync(sql, model, apply);
    await sql.ExecuteAsync("UPDATE wh_collective_absences SET returned_mark = 30 WHERE model_name = @n", ("n", CollectiveRetentionSql.MODEL));
    var whileCatchingUp = await _awaitedAsync(sql, model, apply);

    await Assert.That(whileOpen).IsEquivalentTo([apply]).Because("an unstamped collective counts as after the departure");
    await Assert.That(whileCatchingUp).IsEquivalentTo([apply]).Because("and still while the record is catching up");
  }

  private static Task<long[]> _awaitedAsync(CollectiveRetentionSql sql, int model, params long[] applies) =>
    sql.ScalarAsync<long[]>(
      "SELECT COALESCE(array_agg(p.apply_id ORDER BY p.apply_id) FILTER (WHERE _wh_collective_apply_awaits_return(p.apply_id, @m, p.event_id)), '{}') "
      + "FROM wh_collective_apply_progress p WHERE p.apply_id = ANY(@a)",
      ("m", model), ("a", applies));

  [Test]
  public async Task AStampedApplyStillRunning_HoldsItsStream_AndOneWhoseStampsAreGoneDoesNotAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stream, events) = await sql.SeedStreamAsync(3);
    var running = await sql.ApplyAsync(events[0], model, completed: false);
    _ = await sql.ApplyAsync(events[1], model, stamps: 3);
    _ = await sql.ApplyAsync(events[2], model, stamped: false, completed: false);

    var dependents = await sql.ScalarAsync<long[]>(
      "SELECT COALESCE(array_agg(apply_id ORDER BY apply_id) FILTER (WHERE unfinished AND NOT holds_stamps AND NOT awaited), '{}') "
      + "FROM wh_collective_stream_dependents(ARRAY[@s])",
      ("s", stream));

    await Assert.That(dependents).IsEquivalentTo([running])
      .Because("a stamped apply still running will stamp; one whose stamps were all pruned, and an unstamped one, hold nothing");
  }

  [Test]
  public async Task AForcedPurge_RecordsALossReport_AndPurgesAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stream, events) = await sql.SeedStreamAsync(1);
    var apply = await sql.ApplyAsync(events[0], model, stamps: 1);
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), apply);
    using var meters = new CollectiveRetentionMeters();
    var logger = new CollectiveRetentionLogger<PostgresStreamPurger>();
    var purger = new PostgresStreamPurger(_ => sql.OpenConnectionAsync(), logger: logger) { CollectiveMetrics = meters.Metrics };

    var report = await purger.PurgeAsync(_request([stream]) with { ForceCollectiveLoss = true });

    await Assert.That(report.Totals.GetValueOrDefault("wh_collective_retention_losses")).IsEqualTo(1L);
    await Assert.That(await sql.ScalarAsync<string>(
        "SELECT operation || '|' || requested_by || '|' || reason || '|' || stream_id || '|' || apply_id || '|' || collective_id "
        + "|| '|' || held_stamps FROM wh_collective_retention_losses"))
      .IsEqualTo($"stream_purge|operator|cleanup|{stream}|{apply}|{events[0]}|true");
    await Assert.That(await sql.ScalarAsync<bool>(
        "SELECT payload_lost_at IS NOT NULL FROM wh_collective_apply_progress WHERE apply_id = @a", ("a", apply))).IsTrue();
    await Assert.That(await sql.ScalarAsync<long>("SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because("forced, the purge goes ahead");
    await Assert.That(meters.Read("whizbang.collective.stream_purge_forced")).IsEqualTo(1L);
    await Assert.That(logger.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
        && e.Message.Contains("forced past 1 apply(ies)", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task AForcedDryRun_CountsTheLosses_AndRecordsNothingAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stream, events) = await sql.SeedStreamAsync(1);
    var apply = await sql.ApplyAsync(events[0], model, stamps: 1);
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), apply);
    using var meters = new CollectiveRetentionMeters();
    var purger = new PostgresStreamPurger(_ => sql.OpenConnectionAsync()) { CollectiveMetrics = meters.Metrics };

    var report = await purger.PurgeAsync(_request([stream]) with { ForceCollectiveLoss = true, DryRun = true });

    await Assert.That(report.Totals.GetValueOrDefault("wh_collective_retention_losses")).IsEqualTo(1L);
    await Assert.That(await sql.ScalarAsync<long>("SELECT count(*) FROM wh_collective_retention_losses")).IsEqualTo(0L);
    await Assert.That(await sql.ScalarAsync<long>("SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(1L);
    await Assert.That(meters.Read("whizbang.collective.stream_purge_forced")).IsEqualTo(0L);

    var unmetered = await new PostgresStreamPurger(_ => sql.OpenConnectionAsync())
      .PurgeAsync(_request([stream]) with { ForceCollectiveLoss = true });

    await Assert.That(unmetered.Totals.GetValueOrDefault("wh_collective_retention_losses")).IsEqualTo(1L)
      .Because("a purger with no metrics or logger records the loss report all the same");
  }

  [Test]
  public async Task APurgeOfAStampedRecord_TakesItsStampsWithItAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var (first, second) = (await sql.ModelAsync(), await sql.ModelAsync("Tests.OtherModel"));
    var (row, _) = await sql.SeedStreamAsync(1);
    var (other, _) = await sql.SeedStreamAsync(1);
    var apply = await sql.ApplyAsync(Guid.CreateVersion7(), first, stamps: 3);
    _ = await sql.StampAsync(first, row, apply);
    _ = await sql.StampAsync(second, row, apply);
    var kept = await sql.StampAsync(first, other, apply);
    var logger = new CollectiveRetentionLogger<PostgresStreamPurger>();
    var purger = new PostgresStreamPurger(_ => sql.OpenConnectionAsync(), logger: logger);

    var dryRun = await purger.PurgeAsync(_request([row]) with { DryRun = true });
    var stampsAfterDryRun = (await sql.StampsOfAsync(row)).Count;
    var purged = await purger.PurgeAsync(_request([row]) with { ForceCollectiveLoss = true });

    await Assert.That(dryRun.Totals.GetValueOrDefault("wh_collective_stamps")).IsEqualTo(2L);
    await Assert.That(stampsAfterDryRun).IsEqualTo(2);
    await Assert.That(purged.Totals.GetValueOrDefault("wh_collective_stamps")).IsEqualTo(2L)
      .Because("a purged record's stamps, of every model, go with its stream");
    await Assert.That(await sql.StampsOfAsync(row)).IsEmpty();
    await Assert.That(await sql.StampsOfAsync(other)).IsEquivalentTo([kept]);
    await Assert.That(purged.Totals.GetValueOrDefault("wh_collective_retention_losses", -1)).IsEqualTo(0L)
      .Because("forcing a purge of a record's stream that no collective is stored on loses nothing");
    await Assert.That(logger.Entries.Any(e => e.Message.Contains("forced past", StringComparison.Ordinal))).IsFalse();
  }

  [Test]
  public async Task AnArchiveDeletion_OfACollectiveStreamAnApplyNeeds_IsRefused_NamingTheAppliesAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stream, events) = await sql.SeedStreamAsync(2);
    var apply = await sql.ApplyAsync(events[0], model, stamps: 1);
    var stampedRow = Guid.CreateVersion7();
    _ = await sql.StampAsync(model, stampedRow, apply);
    await sql.ArchiveToTableAsync(stream);
    var logger = new CollectiveRetentionLogger<PostgresTableArchiveStore>();
    var store = new PostgresTableArchiveStore(_ => sql.OpenConnectionAsync(), schema: null, logger);

    var refused = await store.DeleteAsync(stream);
    var archivedAfterRefusal = await sql.ScalarAsync<long>("SELECT count(*) FROM wh_event_archive WHERE stream_id = @s", ("s", stream));
    await sql.ExecuteAsync("DELETE FROM wh_collective_stamps WHERE row_id = @r", ("r", stampedRow));
    var deleted = await store.DeleteAsync(stream);

    await Assert.That(refused).IsEqualTo(0L);
    await Assert.That(archivedAfterRefusal).IsEqualTo(2L).Because("a refused deletion deletes nothing");
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning
        && e.Message.Contains($"apply {apply} of collective {events[0]}", StringComparison.Ordinal))).IsTrue()
      .Because("the refusal names the applies");
    await Assert.That(deleted).IsEqualTo(2L).Because("once no apply needs the stream, its archive can be deleted");
  }

  [Test]
  public async Task AnObjectArchiveDeletion_OfACollectiveStreamAnApplyNeeds_IsRefused_AndKeepsItsObjectsAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stream, events) = await sql.SeedStreamAsync(2);
    var apply = await sql.ApplyAsync(events[0], model, stamps: 1);
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), apply);
    var objects = new InMemoryArchiveObjectStore(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
      new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 });
    var logger = new CollectiveRetentionLogger<PostgresObjectArchiveStore>();
    var store = new PostgresObjectArchiveStore(sql.Database(), objects, logger, new FakeTimeProvider(), metrics: null);
    _ = await store.WriteAsync(ArchiveBatch.WholeStream(stream));
    var paths = objects.Paths.Count;

    var refused = await store.DeleteAsync(stream);

    await Assert.That(paths).IsGreaterThan(0).Because("precondition: the stream is archived to objects");
    await Assert.That(refused).IsEqualTo(0L);
    await Assert.That(objects.Paths.Count).IsEqualTo(paths).Because("a refused deletion keeps every object");
    await Assert.That(await sql.ScalarAsync<long>("SELECT count(*) FROM wh_archive_manifest WHERE stream_id = @s", ("s", stream)))
      .IsGreaterThan(0L).Because("and the manifest that reads them");
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning
        && e.Message.Contains($"apply {apply}", StringComparison.Ordinal))).IsTrue();
  }

  // #3028 D4: a stamp archived with its anchor's history still needs its collective's payload, so it holds the stream; and
  // a purge of the stamped record takes its archived stamps with it.
  [Test]
  public async Task AnApplyWhoseStampsAreArchived_HoldsItsStream_AndAPurgeTakesARecordsArchivedStampsAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (collectiveStream, events) = await sql.SeedStreamAsync(1);
    var (row, _) = await sql.SeedStreamAsync(1);
    var apply = await sql.ApplyAsync(events[0], model, stamps: 1);
    _ = await sql.ArchivedStampAsync(model, row, apply);
    var purger = new PostgresStreamPurger(_ => sql.OpenConnectionAsync());

    var refused = await _refusalAsync(purger, _request([collectiveStream]));
    var purged = await purger.PurgeAsync(_request([row]));

    await Assert.That(refused.Dependents.Select(d => (d.ApplyId, d.HoldsStamps))).IsEquivalentTo([(apply, true)]);
    await Assert.That(purged.Totals.GetValueOrDefault("wh_collective_stamps")).IsEqualTo(1L)
      .Because("the purged record's stamps go, archived or hot");
    await Assert.That(await sql.ArchivedStampsOfAsync(row)).IsEmpty();
  }

  // #3028 D4 and D8: deleting a stream's archive takes the stamps archived with it that are below the stream's new floor,
  // but only when the gates let the deletion go ahead: never while an apply of a collective on the stream needs it.
  [Test]
  public async Task AnArchiveDeletion_RemovesItsArchivedStamps_OnlyWhenTheGatesAllowAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (stream, events) = await sql.SeedStreamAsync(2);
    var holding = await sql.ApplyAsync(events[0], model, stamps: 1);
    var elsewhere = Guid.CreateVersion7();
    _ = await sql.StampAsync(model, elsewhere, holding);
    await sql.ExecuteAsync(
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id) VALUES (@m, @s, @s, @a, @e)",
      ("m", model), ("s", stream), ("a", await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1)), ("e", events[1]));
    var store = new PostgresTableArchiveStore(_ => sql.OpenConnectionAsync());
    _ = await store.WriteAsync(ArchiveBatch.WholeStream(stream));
    var archivedBefore = (await sql.ArchivedStampsOfAsync(stream)).Count;

    var refused = await store.DeleteAsync(stream);
    var archivedAfterRefusal = (await sql.ArchivedStampsOfAsync(stream)).Count;
    await sql.ExecuteAsync("DELETE FROM wh_collective_stamps WHERE row_id = @r", ("r", elsewhere));
    var deleted = await store.DeleteAsync(stream);

    await Assert.That(archivedBefore).IsEqualTo(1).Because("precondition: the archive took the stream's stamp with its anchor");
    await Assert.That((refused, archivedAfterRefusal)).IsEqualTo((0L, 1)).Because("the gate refused, so nothing went");
    await Assert.That(deleted).IsEqualTo(2L);
    await Assert.That(await sql.ArchivedStampsOfAsync(stream)).IsEmpty()
      .Because("no replay of the stream can start any more, so its archived stamps go with the archive");
  }

  private static StreamPurgeRequest _request(Guid[] streams) =>
    new() { StreamIds = streams, RequestedBy = "operator", Reason = "cleanup" };

  private static async Task<CollectiveStreamRetainedException> _refusalAsync(PostgresStreamPurger purger, StreamPurgeRequest request) {
    try {
      _ = await purger.PurgeAsync(request);
    } catch (CollectiveStreamRetainedException refused) {
      return refused;
    }
    throw new InvalidOperationException("The purge was not refused.");
  }

  private static async Task<Guid?> _streamOfAsync(CollectiveRetentionSql sql, long apply) {
    var stream = await sql.ScalarAsync<object>(
      "SELECT collective_stream_id FROM wh_collective_apply_progress WHERE apply_id = @a", ("a", apply));
    return stream is Guid id ? id : null;
  }
}
