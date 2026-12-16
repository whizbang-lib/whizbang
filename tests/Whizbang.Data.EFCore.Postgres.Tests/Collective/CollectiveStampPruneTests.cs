// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The stamp prune by floor (#3028 D4, E10, E11, bounds rows 8 and 9): a stamp is deleted only once its record's replay
/// floor has passed it, so no replay that can still start ever needs it, and never one above the floor. The floor exists
/// only once the stream's history below it is gone (its archive deleted); it is the lowest stamp mark of the snapshots a
/// replay can still start from. The step runs in bounded batches (stamps and streams per batch, batches per cycle) and
/// resumes at its cursor.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1360_ACollectiveStreamKeepsItsHistoryWhileStampsNeedIt.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStampPruneStep.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard4")]
public class CollectiveStampPruneTests : EFCoreTestBase {
  [Test]
  public async Task ThePrune_RefusesAboveTheFloor_AndStopsAtItsBudgetAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var row = Guid.CreateVersion7();
    await sql.LifecycleAsync(row);
    var below = new List<long>();
    for (var i = 0; i < 3; i++) {
      below.Add(await sql.StampAsync(model, row, await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1)));
    }
    await sql.SnapshotAsync(row, version: 5, stampMark: below[^1]);
    var above = await sql.StampAsync(model, row, await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1));
    var step = _step();
    var budget = new CollectiveDefaults { StampPruneBatchSize = 2, StampPruneMaxBatchesPerCycle = 1 };

    var first = await step.PruneAsync(sql.Database(), budget, metrics: null, CancellationToken.None);
    var afterFirst = await sql.StampsOfAsync(row);
    var second = await step.PruneAsync(sql.Database(), budget, metrics: null, CancellationToken.None);
    var third = await step.PruneAsync(sql.Database(), budget, metrics: null, CancellationToken.None);

    await Assert.That((first.Batches, first.Pruned, first.Prunable, first.Status)).IsEqualTo((1, 2L, 3L, "budget"))
      .Because("the batch stops at two stamps, with one more below the floor left in the stream");
    await Assert.That(afterFirst).IsEquivalentTo([below[2], above], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That((second.Pruned, second.Status)).IsEqualTo((1L, "ok")).Because("the next cycle resumes in the same stream");
    await Assert.That(third.Pruned).IsEqualTo(0L);
    await Assert.That(await sql.StampsOfAsync(row)).IsEquivalentTo([above])
      .Because("a stamp above the floor is never pruned: a replay from the floor snapshot folds it");
  }

  // #3028 D4: a stamp archived with its anchor's history is pruned by the same floor, and never one above it.
  [Test]
  public async Task ThePrune_TakesArchivedStampsBelowTheFloor_AndRefusesThoseAboveAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var row = Guid.CreateVersion7();
    await sql.LifecycleAsync(row);
    var below = await sql.ArchivedStampAsync(model, row, await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1));
    await sql.SnapshotAsync(row, version: 5, stampMark: below);
    var above = await sql.ArchivedStampAsync(model, row, await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1));

    var result = await _step().PruneAsync(sql.Database(), new CollectiveDefaults(), metrics: null, CancellationToken.None);

    await Assert.That(result.Pruned).IsEqualTo(1L);
    await Assert.That(await sql.ArchivedStampsOfAsync(row)).IsEquivalentTo([above]);
  }

  [Test]
  public async Task ThePrune_ExaminesAtMostItsBudgetOfStreams_AndResumesAfterThemAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    Guid[] streams = [
      Guid.Parse("00000000-0000-7000-8000-00000000000a"),
      Guid.Parse("00000000-0000-7000-8000-00000000000b"),
      Guid.Parse("00000000-0000-7000-8000-00000000000c"),
    ];
    foreach (var stream in streams) {
      await sql.LifecycleAsync(stream);
    }
    var last = await sql.StampAsync(model, streams[2], await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1));
    var budget = new CollectiveDefaults { StampPruneBatchSize = 2, StampPruneMaxBatchesPerCycle = 1 };

    var first = await _step().PruneAsync(sql.Database(), budget, metrics: null, CancellationToken.None);
    var keptByFirst = await sql.StampsOfAsync(streams[2]);
    var second = await _step().PruneAsync(sql.Database(), budget, metrics: null, CancellationToken.None);

    await Assert.That((first.Pruned, first.Status)).IsEqualTo((0L, "budget"))
      .Because("the batch examines two streams, holding no stamp, and stops");
    await Assert.That(keptByFirst).IsEquivalentTo([last]);
    await Assert.That((second.Pruned, second.Status)).IsEqualTo((1L, "ok")).Because("the next cycle resumes after them");
    await Assert.That(await sql.ScalarAsync<string>(
        "SELECT setting_value FROM wh_settings WHERE setting_key = 'collective_stamp_prune_cursor'")).IsEqualTo("")
      .Because("the pass reached its end, so the next one starts from the first stream again");
  }

  // The absence records phase 4 adds are pruned in the same bounded step (#3028 addendum A.7): the batch asks the extension
  // point for each stream it examines, with the budget its stamps left, and counts what it pruned.
  [Test]
  public async Task ThePrune_AsksTheAbsencesExtensionPoint_WithTheBudgetItsStampsLeftAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var row = Guid.CreateVersion7();
    await sql.LifecycleAsync(row);
    _ = await sql.StampAsync(model, row, await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1));
    await sql.ExecuteAsync("""
      CREATE TABLE asked (stream_id UUID, budget INTEGER);
      CREATE OR REPLACE FUNCTION _wh_prune_collective_absences_of_stream(p_stream_id UUID, p_limit INTEGER) RETURNS BIGINT AS $$
        INSERT INTO asked VALUES (p_stream_id, p_limit) RETURNING 2::BIGINT
      $$ LANGUAGE sql
      """);

    var result = await _step().PruneAsync(sql.Database(), new CollectiveDefaults { StampPruneBatchSize = 5 }, metrics: null,
      CancellationToken.None);

    await Assert.That((result.Pruned, result.AbsencesPruned)).IsEqualTo((1L, 2L));
    await Assert.That(await sql.ScalarAsync<string>("SELECT stream_id || ':' || budget FROM asked")).IsEqualTo($"{row}:4")
      .Because("asked once, for the stream, with the four of five the stamps left");
  }

  // #3028 A.7 with D4: once a stream's history below its floor is gone, the absence records of its records that are closed
  // and caught up, and whose return the floor (as a commit position) has passed, tell nothing more; the prune takes them,
  // within its budget. An open absence, one still catching up, one the floor has not passed, and any absence of a stream
  // that keeps its history stay.
  [Test]
  public async Task ThePrune_TakesTheClosedCaughtUpAbsencesTheFloorPassed_WithinItsBudgetAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var (row, kept) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await sql.LifecycleAsync(row);
    await sql.LifecycleAsync(kept, archiveDeleted: false);
    await sql.ExecuteAsync(
      "INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, "
      + "snapshot_version, stamp_mark, snapshot_commit_sequence) VALUES (@s, @p, gen_random_uuid(), '{}'::jsonb, 5, 5, 0, 50)",
      ("s", row), ("p", CollectiveRetentionSql.PERSPECTIVE));
    var passed = new[] { await _absenceAsync(sql, row, returned: 40, caughtUp: true), await _absenceAsync(sql, row, returned: 50, caughtUp: true) };
    var stays = new[] {
      await _absenceAsync(sql, row, returned: 60, caughtUp: true),
      await _absenceAsync(sql, row, returned: 30, caughtUp: false),
      await _absenceAsync(sql, row, returned: null, caughtUp: false),
      await _absenceAsync(sql, kept, returned: 10, caughtUp: true),
    };

    var first = await sql.ScalarAsync<long>("SELECT _wh_prune_collective_absences_of_stream(@s, 1)", ("s", row));
    var rest = await sql.ScalarAsync<long>("SELECT _wh_prune_collective_absences_of_stream(@s, 10)", ("s", row));
    var ofKept = await sql.ScalarAsync<long>("SELECT _wh_prune_collective_absences_of_stream(@s, 10)", ("s", kept));

    await Assert.That((first, rest, ofKept)).IsEqualTo((1L, 1L, 0L))
      .Because("one within the budget of one, then the other the floor passed; a stream keeping its history has no floor");
    await Assert.That(await sql.ScalarAsync<long[]>("SELECT array_agg(absence_id ORDER BY absence_id) FROM wh_collective_absences WHERE absence_id = ANY(@ids)",
        ("ids", passed.Concat(stays).ToArray()))).IsEquivalentTo(stays);
  }

  private static Task<long> _absenceAsync(CollectiveRetentionSql sql, Guid row, long? returned, bool caughtUp) =>
    sql.ScalarAsync<long>(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, left_mark, returned_mark, caught_up_at) "
      + "VALUES ('Tests.StampedModel', @r, gen_random_uuid(), 1, 0, @ret, CASE WHEN @cu THEN NOW() END) RETURNING absence_id",
      ("r", row), ("ret", (object?)returned ?? DBNull.Value), ("cu", caughtUp));

  [Test]
  public async Task AStreamThatKeepsItsHistory_HasNoFloor_SoNoStampIsPrunedAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (kept, untracked) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await sql.LifecycleAsync(kept, archiveDeleted: false);
    foreach (var row in new[] { kept, untracked }) {
      _ = await sql.StampAsync(model, row, await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1));
      await sql.SnapshotAsync(row, version: 3, stampMark: long.MaxValue);
    }

    var result = await _step().PruneAsync(sql.Database(), new CollectiveDefaults(), metrics: null, CancellationToken.None);

    await Assert.That(await _floorAsync(sql, kept)).IsNull().Because("a replay can still start from the stream's first event");
    await Assert.That(await _floorAsync(sql, untracked)).IsNull();
    await Assert.That(result.Pruned).IsEqualTo(0L);
    await Assert.That((await sql.StampsOfAsync(kept)).Count + (await sql.StampsOfAsync(untracked)).Count).IsEqualTo(2);
  }

  [Test]
  public async Task ACoveredSnapshot_IsAFloorOnlyWhenItsPerspectiveHasNoUncoveredOneAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var (both, coveredOnly, twoPerspectives) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { both, coveredOnly, twoPerspectives }) {
      await sql.LifecycleAsync(stream);
    }
    // Covered at the archive's cut (a rebuild could start there), and one no archive covers: a rewind refuses the
    // covered one once its archive is gone, and a rebuild starts from the newest.
    await sql.SnapshotAsync(both, version: 2, stampMark: 1, archivedThrough: 2);
    await sql.SnapshotAsync(both, version: 3, stampMark: 5);
    // Only covered: inside the archive (nothing can start there) and at its cut.
    await sql.SnapshotAsync(coveredOnly, version: 1, stampMark: 0, archivedThrough: 2);
    await sql.SnapshotAsync(coveredOnly, version: 2, stampMark: 4, archivedThrough: 2);
    // Two perspectives: the lower floor holds, and one that records no stamp mark starts no replay of stamps.
    await sql.SnapshotAsync(twoPerspectives, version: 3, stampMark: 7);
    await sql.SnapshotAsync(twoPerspectives, version: 3, stampMark: 6, perspective: "Tests.Second");
    await sql.SnapshotAsync(twoPerspectives, version: 2, stampMark: null, perspective: "Tests.NoCollectives");

    await Assert.That(await _floorAsync(sql, both)).IsEqualTo(5L);
    await Assert.That(await _floorAsync(sql, coveredOnly)).IsEqualTo(4L);
    await Assert.That(await _floorAsync(sql, twoPerspectives)).IsEqualTo(6L);
  }

  [Test]
  public async Task WithNoSnapshotAReplayCanStartFrom_EveryStampOfTheStreamIsBelowTheFloorAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var row = Guid.CreateVersion7();
    await sql.LifecycleAsync(row);
    await sql.SnapshotAsync(row, version: 1, stampMark: 0, archivedThrough: 4);
    await sql.SnapshotAsync(row, version: 4, stampMark: null, archivedThrough: 4);
    _ = await sql.StampAsync(model, row, await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1));
    using var meters = new CollectiveRetentionMeters();

    var result = await _step().PruneAsync(sql.Database(), new CollectiveDefaults(), meters.Metrics, CancellationToken.None);

    await Assert.That(await _floorAsync(sql, row)).IsEqualTo(long.MaxValue)
      .Because("no replay can start: not from the first event (its archive is gone), nor from any snapshot");
    await Assert.That(result.Pruned).IsEqualTo(1L);
    await Assert.That((result.OldestHeldAge, meters.Read("whizbang.collective.stamps.oldest_above_floor_age")))
      .IsEqualTo(((TimeSpan?)null, 0L)).Because("no apply holds a stamp any more");
  }

  [Test]
  public async Task TheStep_RecordsTheStampsTotal_ThePrunableAndPruned_AndTheOldestHeldAgeAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var (pruned, held) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await sql.LifecycleAsync(pruned);
    var oldest = await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 1);
    var newer = await sql.ApplyAsync(Guid.CreateVersion7(), model, stamps: 2);
    await sql.ExecuteAsync("UPDATE wh_collective_apply_progress SET applied_at = '2026-01-01T00:00:00Z' WHERE apply_id = @a", ("a", oldest));
    await sql.ExecuteAsync("UPDATE wh_collective_apply_progress SET applied_at = '2026-01-20T00:00:00Z' WHERE apply_id = @a", ("a", newer));
    _ = await sql.StampAsync(model, pruned, oldest);
    _ = await sql.StampAsync(model, pruned, newer);
    _ = await sql.StampAsync(model, held, newer);
    await sql.ExecuteAsync("ANALYZE wh_collective_stamps");
    using var meters = new CollectiveRetentionMeters();
    await using var services = new ServiceCollection()
      .AddLogging()
      .AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero)))
      .AddSingleton(sql.Database())
      .AddSingleton(new CollectiveDefaults())
      .AddSingleton(meters.Metrics)
      .BuildServiceProvider();
    var step = CollectiveStampPruneStep.FromServices(services);

    await step.RunAsync(new MaintenanceRunContext {
      Services = services,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = DateTimeOffset.UnixEpoch,
    });

    await Assert.That(step.Name).IsEqualTo("collective-stamp-prune");
    await Assert.That(meters.Read("whizbang.collective.stamps.pruned")).IsEqualTo(2L);
    await Assert.That(meters.Read("whizbang.collective.stamps.prunable")).IsEqualTo(2L);
    await Assert.That(meters.Read("whizbang.collective.stamps.total")).IsEqualTo(3L)
      .Because("the planner's estimate, as the last ANALYZE left it");
    await Assert.That(meters.Read("whizbang.collective.stamps.oldest_above_floor_age")).IsEqualTo((long)TimeSpan.FromDays(11).TotalSeconds)
      .Because("the oldest apply still holding a stamp was applied on the 20th; the one applied on the 1st holds none now");
  }

  [Test]
  public async Task TheStep_IsMadeFromAHostWithNoLogging_UsesTheDefaults_AndRefusesNoServicesOrNoPassAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    await using var bare = new ServiceCollection().AddSingleton(sql.Database()).BuildServiceProvider();
    var step = CollectiveStampPruneStep.FromServices(bare);

    var result = await step.PruneAsync(bare, CancellationToken.None);

    await Assert.That((result.Batches, result.Pruned, result.Status)).IsEqualTo((1, 0L, "ok"))
      .Because("with no defaults registered the framework's apply, and with no metrics nothing is recorded");
    await Assert.That(result.OldestHeldAge).IsNull().Because("no apply holds a stamp");
    await Assert.That(() => CollectiveStampPruneStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.RunAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.PruneAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => new CollectiveStampPruneStep(null!)).Throws<ArgumentNullException>();
  }

  // A fixed clock: these prunes read no age, and the age test sets its own.
  private static CollectiveStampPruneStep _step() =>
    new(NullLogger.Instance, new FakeTimeProvider(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero)));

  private static async Task<long?> _floorAsync(CollectiveRetentionSql sql, Guid stream) {
    var floor = await sql.ScalarAsync<object>("SELECT _wh_collective_stamp_floor(@s)", ("s", stream));
    return floor is long mark ? mark : null;
  }
}
