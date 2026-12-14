// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The recapture's bounds and its pass (#3028 addendum A.6, bounds rows 15 and 16): one page in memory, a stored cursor it
/// resumes at, one rewind per record from its lowest cut, a dry run that writes nothing, and one open pass per model.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard13")]
public class CollectiveRecaptureTests {
  // Three records flagged High, then the release flags Low: each is dropped.
  private static async Task<(CollectiveHarness Harness, Guid[] Rows, Guid Flag)> _flaggedAsync(Action<CollectiveDefaults>? defaults = null) {
    var h = await CollectiveHarness.CreateAsync(s => {
      s.AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>();
      s.AddCollectiveDefaults(d => defaults?.Invoke(d));
    });
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    foreach (var row in rows) {
      await h.FoldAsync(row, await h.AppendAsync(row, new StampPrioritySet(row, "High")));
    }
    var flag = await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() });
    StampRelease.FlagPriority = "High";
    await h.ApplyAsync(flag);
    // The release that follows flags Low; each test sets it in its own flow, since an async helper's AsyncLocal does not flow back.
    return (h, rows, flag);
  }

  private static ICollectiveRecapture _recapture(CollectiveHarness h) => h.Services.GetRequiredService<ICollectiveRecapture>();

  [Test]
  public async Task TheDelta_HoldsOnePageAtATime_AndResumesAtItsCursorAsync() {
    var (h, rows, flag) = await _flaggedAsync(d => {
      d.RecaptureBatchSize = 1;
      d.MaxBatchesPerCycle = 1;
    });
    await using var owned = h;
    StampRelease.FlagPriority = "Low";
    using var pages = new RowsListener(h.Services.GetRequiredService<PerspectiveMetrics>().CollectiveRecaptureRows.Instrument);

    var first = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);

    await Assert.That(first.Dropped).IsEqualTo(3L);
    await Assert.That(pages.Observe().GetValueOrDefault("dropped")).IsEqualTo(3L).Because("each page's decisions are counted");
    await Assert.That(await h.ScalarAsync<Guid>("SELECT cursor_row_id FROM wh_collective_recaptures")).IsEqualTo(rows[^1]);

    // A crash after the first page: the cursor at the first record, its count kept, the later flags never written.
    await h.ExecuteAsync("UPDATE wh_collective_recaptures SET cursor_row_id = @r, delta_done_at = NULL, dropped = 1", ("r", rows[0]));
    await h.ExecuteAsync("UPDATE wh_perspective_cursors SET status = status & ~32, rewind_trigger_event_id = NULL WHERE stream_id <> @r", ("r", rows[0]));
    var resumed = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);

    await Assert.That(resumed.Dropped).IsEqualTo(3L).Because("the pass resumed after its cursor and counted each record once");
    await Assert.That(await h.DrainRewindsAsync()).IsEqualTo(3);
    foreach (var row in rows) {
      await Assert.That(await h.FieldAsync(row, "Flagged")).IsEqualTo("false");
    }
    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_collective_recaptures WHERE finished_at IS NULL"))
      .IsEqualTo(1L).Because("its rewinds ran after the request returned, so it closes on the next request");
    _ = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);
    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_collective_recaptures WHERE finished_at IS NULL")).IsEqualTo(0L);
  }

  [Test]
  public async Task SeveralAppliesOnOneRow_RewindItOnce_FromTheLowestCutAsync() {
    var (h, rows, _) = await _flaggedAsync();
    await using var owned = h;
    StampRelease.FlagPriority = "High";
    var credit = await h.AppendAsync(rows[0], new StampCredited(rows[0], 1m));
    await h.FoldAsync(rows[0], credit);
    var second = await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() });
    await h.ApplyAsync(second);
    StampRelease.FlagPriority = "Low";

    var result = await _recapture(h).RunAsync(typeof(StampAccount), null, dryRun: false);

    await Assert.That(result.Dropped).IsEqualTo(6L).Because("each apply reached the three records, and each record drops both");
    var trigger = await h.ScalarAsync<Guid>(
      "SELECT rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND (status & 32) <> 0", ("s", rows[0]));
    await Assert.That(trigger).IsNotEqualTo(credit).Because("the record is flagged once, from the first apply's cut, below the second's");
    await Assert.That(await h.DrainRewindsAsync()).IsEqualTo(3).Because("one rewind per record, whatever the applies on it");
    await Assert.That(await h.StampsAsync(rows[0])).IsEmpty();
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  [Test]
  public async Task ADryRun_OpensNoPass_AndADryRunOfNothing_CountsNothingAsync() {
    var (h, _, flag) = await _flaggedAsync();
    await using var owned = h;
    StampRelease.FlagPriority = "Low";

    var counted = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: true);
    var none = await _recapture(h).RunAsync(typeof(StampAccount), [Guid.CreateVersion7()], dryRun: true);

    await Assert.That(counted).IsEqualTo(new CollectiveRecaptureResult(0, 3, 0, 0));
    await Assert.That(none).IsEqualTo(new CollectiveRecaptureResult(0, 0, 0, 0));
    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_collective_recaptures")).IsEqualTo(0L);
  }

  [Test]
  public async Task AnOpenPass_RefusesARequestForOtherApplies_UntilItsRewindsRanAsync() {
    var (h, rows, flag) = await _flaggedAsync();
    await using var owned = h;
    StampRelease.FlagPriority = "High";
    var other = await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() });
    await h.ApplyAsync(other);
    StampRelease.FlagPriority = "Low";
    _ = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);

    await Assert.That(async () => await _recapture(h).RunAsync(typeof(StampAccount), [other], dryRun: false))
      .Throws<InvalidOperationException>().Because("the first pass's rewinds have not run, so it is still open");
    _ = await h.DrainRewindsAsync();
    var second = await _recapture(h).RunAsync(typeof(StampAccount), [other], dryRun: false);

    await Assert.That(second.Dropped).IsEqualTo(3L);
    await Assert.That(rows.Length).IsEqualTo(3);
  }

  [Test]
  public async Task ARowWhoseHistoryIsGone_IsFrozen_AndNotRewoundAsync() {
    var (h, rows, flag) = await _flaggedAsync();
    await using var owned = h;
    StampRelease.FlagPriority = "Low";
    await h.ArchivePrefixAsync(rows[0], 1);
    await h.Archive().DeleteAsync(rows[0]);

    var result = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);

    await Assert.That(result).IsEqualTo(new CollectiveRecaptureResult(0, 2, 0, 1));
    await Assert.That(await h.ScalarAsync<long>(
      "SELECT count(*) FROM wh_perspective_cursors WHERE stream_id = @s AND (status & 32) <> 0", ("s", rows[0]))).IsEqualTo(0L);
  }

  [Test]
  public async Task AModelNoPerspectiveKeeps_IsRefusedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();

    await Assert.That(async () => await _recapture(h).RunAsync(typeof(string), null, dryRun: true))
      .Throws<InvalidOperationException>();
  }

  [Test]
  public async Task AnApplyWhoseHandlerIsGone_IsDroppedEverywhere_AndKeepsItsRecordedOptionsAsync() {
    var (h, rows, flag) = await _flaggedAsync();
    await using var owned = h;
    StampRelease.FlagPriority = "Low";
    var options = await h.ApplyRecordAsync(flag, "options");
    await h.ExecuteAsync("UPDATE wh_collective_apply_progress SET entry_key = 'Gone.Handler:Gone' WHERE event_id = @e", ("e", flag));

    var result = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);
    _ = await h.DrainRewindsAsync();

    await Assert.That(result.Dropped).IsEqualTo(3L).Because("a handler this release no longer has reaches nothing");
    await Assert.That(await h.ApplyRecordAsync(flag, "options")).IsEqualTo(options);
    await Assert.That(await h.FieldAsync(rows[0], "Flagged")).IsEqualTo("false");
  }

  [Test]
  public async Task TheDriverRegistration_ServesTheRecapture_AndTheDriftReportAsync() {
    await using var h = await CollectiveHarness.CreateAsync();

    await Assert.That(h.Services.GetService<ICollectiveRecapture>()).IsTypeOf<CollectiveRecapture>();
    await Assert.That(h.Services.GetService<CollectiveFingerprintChecks>()).IsNotNull();
    await using var scope = h.Services.CreateAsyncScope();
    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().Select(s => s.Name)).Contains("collective-drift-report");
  }

  /// <summary>Reads one <c>whizbang.collective.recapture.rows</c> counter's totals by result, as a collector would.</summary>
  private sealed class RowsListener : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, long> _totals = [];

    public RowsListener(Instrument counter) {
      _listener.InstrumentPublished = (instrument, listener) => {
        if (ReferenceEquals(instrument, counter)) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        foreach (var tag in tags) {
          if (tag.Key == "result" && tag.Value is string result) {
            _totals[result] = value;
          }
        }
      });
      _listener.Start();
    }

    public Dictionary<string, long> Observe() {
      _listener.RecordObservableInstruments();
      return new Dictionary<string, long>(_totals);
    }

    public void Dispose() => _listener.Dispose();
  }
}
