// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The legacy settling pass (#3028 D5, bounds row 5): a dry run that counts and writes nothing, a pass bounded per page and
/// per cycle that resumes at its stored cursor, applies recorded stamped at the end, and records' real life ids written back
/// with their stamps moved to them.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#settling-legacy-applies</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard13")]
public class CollectiveLegacySettlingTests {
  // Three records, a reset applied before stamping (no stamps, no model, tenant or options on its record), each record
  // credited after the reset was committed: live holds 0 on each, the commit-order rule 5.
  private static async Task<(CollectiveHarness Harness, Guid[] Rows, Guid Reset)> _legacyAsync(Action<CollectiveDefaults>? defaults = null) {
    var h = await CollectiveHarness.CreateAsync(s => {
      s.AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>();
      s.AddCollectiveDefaults(d => defaults?.Invoke(d));
    });
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    foreach (var row in rows) {
      await h.FoldAsync(row, await h.AppendAsync(row, new StampCredited(row, 5m)));
    }
    await h.ApplyAsync(reset);
    await CollectivePhases.MakeLegacyAsync(h);
    return (h, rows, reset);
  }

  private static ICollectiveLegacySettling _settling(CollectiveHarness h) => h.Services.GetRequiredService<ICollectiveLegacySettling>();

  // One cycle of the maintenance step that carries open passes forward, as the maintenance worker runs it.
  private static async Task _cycleAsync(CollectiveHarness h) {
    await using var scope = h.Services.CreateAsyncScope();
    var step = scope.ServiceProvider.GetServices<IMaintenanceStep>().Single(s => s.Name == "collective-open-passes");
    await step.RunAsync(new MaintenanceRunContext {
      Services = scope.ServiceProvider,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = DateTimeOffset.UnixEpoch,
    });
  }

  [Test]
  public async Task ADryRun_CountsTheRecordsThatDiffer_AndWritesNothingAsync() {
    var (h, rows, _) = await _legacyAsync(d => d.RecaptureBatchSize = 1);
    await using var owned = h;
    var before = await h.LivesAsync(rows[0]);

    var counted = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: true);

    await Assert.That(counted).IsEqualTo(new CollectiveLegacySettleResult(1, 3, 0));
    await Assert.That(await h.LivesAsync(rows[0])).IsEquivalentTo(before);
    await Assert.That(await h.StampsAsync(rows[0])).IsEmpty();
    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_collective_legacy_settles")).IsEqualTo(0L);
  }

  [Test]
  public async Task ThePass_StopsAtItsBudget_AndResumesAtItsCursorAsync() {
    var (h, rows, reset) = await _legacyAsync(d => {
      d.RecaptureBatchSize = 1;
      d.MaxBatchesPerCycle = 1;
    });
    await using var owned = h;
    var settled = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: false);

    await Assert.That(settled).IsEqualTo(new CollectiveLegacySettleResult(1, 0, 3));
    await Assert.That(await h.ApplyRecordAsync(reset, "stamped")).IsEqualTo("true");
    foreach (var row in rows) {
      await Assert.That(await h.FieldAsync(row, "Balance")).IsEqualTo("5");
      await Assert.That((await h.StampsAsync(row, reset)).Count).IsEqualTo(1);
    }
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());

    // A crash after the first record: the pass reopened at its cursor, its applies legacy again.
    await h.ExecuteAsync("UPDATE wh_collective_legacy_settles SET cursor_row_id = @r, settled_rows = 1, finished_at = NULL", ("r", rows[0]));
    await h.ExecuteAsync("UPDATE wh_collective_apply_progress SET stamped = FALSE");
    var resumed = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: false);

    await Assert.That(resumed.SettledRows).IsEqualTo(3L).Because("the pass resumed after its cursor and counted each record once");
    await Assert.That((await h.StampsAsync(rows[1], reset)).Count).IsEqualTo(1).Because("a record settled again keeps one stamp");
  }

  [Test]
  public async Task ARecordWrittenBeforeLifeIds_GetsItsRealLife_AndItsStampsMoveToItAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Keep);
    var (rows, events) = await h.OpenRowsInIdOrderAsync(1);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 3m });
    await h.ApplyAsync(bonus);
    // Written before life ids: no life in the metadata, the stamp under the placeholder life.
    await h.ExecuteAsync($"UPDATE {h.AccountTable} SET metadata = metadata - 'LifeId'");
    await h.ExecuteAsync(
      "UPDATE wh_collective_stamps s SET life_id = '00000000-0000-0000-0000-000000000000' FROM wh_collective_models m "
      + "WHERE m.model_key = s.model_key AND m.model_name = @m", ("m", Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(StampAccount))));

    _ = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: false);

    await Assert.That(await h.ScalarAsync<string>($"SELECT metadata->>'LifeId' FROM {h.AccountTable} WHERE id = @s", ("s", rows[0])))
      .IsEqualTo(events[0][0].ToString("D")).Because("the life began with the record's first event");
    await Assert.That((await h.StampsAsync(rows[0], bonus)).Single(s => s.EntryKey == StampEntryKeys.BONUS).LifeId).IsEqualTo(events[0][0]);
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // #3028 D4 with D5: a placeholder stamp kept beside the archive is the record's too, so it moves to the real life where it
  // is kept, and the record keeps one stamp of the apply across both tables (a replay reads both, so two would fold twice).
  [Test]
  public async Task ARecordWrittenBeforeLifeIds_ItsArchivedStampsMoveToItsRealLife_WhereTheyAreKeptAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Keep);
    var (rows, events) = await h.OpenRowsInIdOrderAsync(1);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 3m });
    await h.ApplyAsync(bonus);
    await h.ExecuteAsync($"UPDATE {h.AccountTable} SET metadata = metadata - 'LifeId'");
    // Written before life ids, and kept beside the archive with its anchor's history.
    await h.ExecuteAsync(
      "WITH moved AS (DELETE FROM wh_collective_stamps s USING wh_collective_models m WHERE m.model_key = s.model_key AND m.model_name = @m "
      + "RETURNING s.*) INSERT INTO wh_collective_stamps_archive (model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence) "
      + "SELECT model_key, row_id, '00000000-0000-0000-0000-000000000000', apply_id, seq, anchor_event_id, anchor_commit_sequence FROM moved",
      ("m", Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(StampAccount))));

    _ = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: false);

    await Assert.That(await h.ScalarAsync<string>(
        "SELECT string_agg(k.kept || ':' || (k.life_id = @life), ',' ORDER BY k.kept) FROM ("
        + "SELECT 'hot' AS kept, life_id FROM wh_collective_stamps WHERE row_id = @r "
        + "UNION ALL SELECT 'archived', life_id FROM wh_collective_stamps_archive WHERE row_id = @r) k",
        ("life", events[0][0]), ("r", rows[0])))
      .IsEqualTo("archived:true").Because("the archived stamp moved to the real life where it is kept, with no second copy");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  [Test]
  public async Task ARecordWithNoEvents_AndOneWhoseHistoryIsGone_AreLeftAsTheyAreAsync() {
    var (h, rows, reset) = await _legacyAsync();
    await using var owned = h;
    await h.ExecuteAsync(
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status, processed_at) VALUES (@s, @p, 0, NOW())",
      ("s", Guid.CreateVersion7()), ("p", CollectiveHarness.ACCOUNTS));
    await h.ArchivePrefixAsync(rows[0], 1);
    await h.Archive().DeleteAsync(rows[0]);

    var counted = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: true);
    var settled = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: false);

    await Assert.That(counted.Differing).IsEqualTo(2L).Because("the record whose history is gone is not counted");
    await Assert.That(settled.SettledRows).IsEqualTo(4L).Because("every record the pass walked over is counted, the empty one too");
    await Assert.That(await h.ApplyRecordAsync(reset, "stamped")).IsEqualTo("true");
  }

  [Test]
  public async Task AnInterruptedPass_IsResumedByTheMaintenanceStep_ACycleAtATimeAsync() {
    var (h, rows, reset) = await _legacyAsync(d => {
      d.RecaptureBatchSize = 1;
      d.MaxBatchesPerCycle = 1;
    });
    await using var owned = h;
    _ = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: false);
    // A crash after the first record: the pass reopened at its cursor, its applies legacy again.
    await h.ExecuteAsync("UPDATE wh_collective_legacy_settles SET cursor_row_id = @r, settled_rows = 1, finished_at = NULL", ("r", rows[0]));
    await h.ExecuteAsync("UPDATE wh_collective_apply_progress SET stamped = FALSE");

    await _cycleAsync(h);
    var afterOne = await h.ScalarAsync<Guid>("SELECT cursor_row_id FROM wh_collective_legacy_settles");
    await _cycleAsync(h);
    var stillOpen = await h.ScalarAsync<bool>("SELECT finished_at IS NULL FROM wh_collective_legacy_settles");
    await _cycleAsync(h);
    await _cycleAsync(h);

    await Assert.That(afterOne).IsEqualTo(rows[1]).Because("one cycle settles one page, the budget of one");
    await Assert.That(stillOpen).IsTrue();
    await Assert.That(await h.ScalarAsync<long>("SELECT settled_rows FROM wh_collective_legacy_settles WHERE finished_at IS NOT NULL"))
      .IsEqualTo(3L).Because("the step finished the pass, each record counted once");
    await Assert.That(await h.ApplyRecordAsync(reset, "stamped")).IsEqualTo("true");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  [Test]
  public async Task ALegacyApplyWhoseCollectiveIsArchived_GetsItsTenantThroughTheArchive_AndSettlesAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(1);
    var reset = new StampReset { Scope = CollectiveHarness.Scope(), To = 0m };
    var resetId = await h.AppendCollectiveAsync(reset);
    await h.FoldAsync(rows[0], await h.AppendAsync(rows[0], new StampCredited(rows[0], 5m)));
    await h.ApplyAsync(resetId);
    await CollectivePhases.MakeLegacyAsync(h);
    await h.ArchiveWholeAsync(reset.StreamId);

    var settled = await _settling(h).SettleAsync(typeof(StampAccount), dryRun: false);

    await Assert.That(await h.ApplyRecordAsync(resetId, "tenant")).IsEqualTo(CollectiveHarness.TENANT)
      .Because("the collective's scope is read through the archive");
    await Assert.That(settled.Applies).IsEqualTo(1L);
    await Assert.That(await h.FieldAsync(rows[0], "Balance")).IsEqualTo("5");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  [Test]
  public async Task AModelNoPerspectiveKeeps_IsRefused_AndTheDriverServesThePassAsync() {
    await using var h = await CollectiveHarness.CreateAsync();

    await Assert.That(_settling(h)).IsTypeOf<CollectiveLegacySettling>();
    await Assert.That(async () => await _settling(h).SettleAsync(typeof(string), dryRun: true)).Throws<InvalidOperationException>();
  }
}
