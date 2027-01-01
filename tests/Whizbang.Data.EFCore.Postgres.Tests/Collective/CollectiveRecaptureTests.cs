// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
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
  private const string SIBLING_KEY =
    "Whizbang.Data.EFCore.Postgres.Tests.Collective.StampSiblingHandler.FlagWithLedger:Whizbang.Data.EFCore.Postgres.Tests.Convergence.StampAccount";

  private static async Task<(CollectiveHarness Harness, Guid[] Rows, Guid Flag)> _flaggedAsync(
      Action<CollectiveDefaults>? defaults = null, bool registerSibling = false) {
    var h = await CollectiveHarness.CreateAsync(s => {
      s.AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>();
      s.AddCollectiveDefaults(d => defaults?.Invoke(d));
      if (registerSibling) {
        s.AddScoped<StampSiblingHandler>();
      }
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
    var (h, _, flag) = await _flaggedAsync(d => d.RecaptureBatchSize = 1);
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
  public async Task AnInterruptedPass_IsResumedAndClosedByTheMaintenanceStep_ACycleAtATimeAsync() {
    var (h, rows, flag) = await _flaggedAsync(d => {
      d.RecaptureBatchSize = 1;
      d.MaxBatchesPerCycle = 1;
    });
    await using var owned = h;
    StampRelease.FlagPriority = "Low";
    _ = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);
    // A crash after the first record: the cursor at the first record, its count kept, the later flags never written.
    await h.ExecuteAsync("UPDATE wh_collective_recaptures SET cursor_row_id = @r, delta_done_at = NULL, dropped = 1", ("r", rows[0]));
    await h.ExecuteAsync("UPDATE wh_perspective_cursors SET status = status & ~32, rewind_trigger_event_id = NULL WHERE stream_id <> @r", ("r", rows[0]));

    await _cycleAsync(h);
    var afterOne = await h.ScalarAsync<Guid>("SELECT cursor_row_id FROM wh_collective_recaptures");
    await _cycleAsync(h);
    await _cycleAsync(h);
    var deltaDone = await h.ScalarAsync<bool>("SELECT delta_done_at IS NOT NULL AND finished_at IS NULL FROM wh_collective_recaptures");
    _ = await h.DrainRewindsAsync();
    await _cycleAsync(h);

    await Assert.That(afterOne).IsEqualTo(rows[1]).Because("one cycle moves the pass one page, the budget of one");
    await Assert.That(deltaDone).IsTrue().Because("the delta is done, and the pass stays open while its rewinds are pending");
    await Assert.That(await h.ScalarAsync<long>("SELECT dropped FROM wh_collective_recaptures WHERE finished_at IS NOT NULL")).IsEqualTo(3L)
      .Because("the step closed the pass once its rewinds ran, each record counted once");
    foreach (var row in rows) {
      await Assert.That(await h.FieldAsync(row, "Flagged")).IsEqualTo("false");
    }
  }

  [Test]
  public async Task AnApplyWhosePredicateReadsASibling_IsRefused_NamingWhy_AndTheOthersAreDecidedAgainAsync() {
    var (h, rows, flag) = await _flaggedAsync(registerSibling: true);
    await using var owned = h;
    var sibling = await h.AppendCollectiveAsync(new StampFlagWithLedger { Scope = CollectiveHarness.Scope() });
    await h.ApplyAsync(sibling);
    StampRelease.FlagPriority = "Low";

    var counted = await _recapture(h).RunAsync(typeof(StampAccount), [sibling], dryRun: true);
    var result = await _recapture(h).RunAsync(typeof(StampAccount), [flag, sibling], dryRun: false);

    CollectiveRecaptureRefusal[] refusal = [new CollectiveRecaptureRefusal(sibling, SIBLING_KEY, CollectiveSiblingReads.IN_PREDICATE)];
    await Assert.That(counted).IsEqualTo(new CollectiveRecaptureResult(0, 0, 0, 0) { Refused = refusal })
      .Because("a refused apply is not counted, and is named");
    await Assert.That(counted).IsNotEqualTo(new CollectiveRecaptureResult(0, 0, 0, 0)).Because("the refusal is part of the result");
    await Assert.That(counted.GetHashCode()).IsEqualTo(new CollectiveRecaptureResult(0, 0, 0, 0) { Refused = refusal }.GetHashCode());
    await Assert.That(counted.Refused).IsEquivalentTo(refusal);
    await Assert.That(counted.Equals(null)).IsFalse();
    await Assert.That(result.Refused).IsEquivalentTo(refusal).Because("the sibling's state when it ran cannot be reconstructed");
    await Assert.That(result.Dropped).IsEqualTo(3L).Because("the other apply is decided again as asked");
    await Assert.That(rows.Length).IsEqualTo(3);
  }

  [Test]
  public async Task ARecordWhoseAnchorIsArchived_IsFlaggedFromItsFirstHotEvent_AndRewoundThroughTheArchiveAsync() {
    // One record a page, so the page of the record archived whole flags nothing at all.
    var (h, rows, flag) = await _flaggedAsync(d => d.RecaptureBatchSize = 1);
    await using var owned = h;
    StampRelease.FlagPriority = "Low";
    // The collective's own stream archived whole too: the recapture reads it through the archive (D12).
    await h.ArchiveWholeAsync(await h.ScalarAsync<Guid>("SELECT stream_id FROM wh_event_store WHERE event_id = @e", ("e", flag)));
    var later = await h.AppendAsync(rows[0], new StampCredited(rows[0], 1m));
    await h.FoldAsync(rows[0], later);
    await h.ArchivePrefixAsync(rows[0], 3);
    await h.ArchiveWholeAsync(rows[1]);

    var result = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);

    await Assert.That(result).IsEqualTo(new CollectiveRecaptureResult(0, 2, 0, 0))
      .Because("the record archived whole is absent, so phase 4 decides it at its return (#3028 P4 extension point)");
    await Assert.That(await h.ScalarAsync<Guid>(
        "SELECT rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND (status & 32) <> 0", ("s", rows[0])))
      .IsEqualTo(later).Because("the anchor is archived, so the stream's first hot event triggers a rewind that reads below it");
    await Assert.That(await h.ScalarAsync<long>(
        "SELECT count(*) FROM wh_perspective_snapshots WHERE stream_id = @s AND snapshot_version >= 3", ("s", rows[0])))
      .IsEqualTo(0L).Because("no snapshot at or above the archived anchor survives to start the rewind above it");
    await Assert.That(await h.ScalarAsync<long>(
        "SELECT count(*) FROM wh_perspective_cursors WHERE stream_id = @s AND (status & 32) <> 0", ("s", rows[1])))
      .IsEqualTo(0L).Because("a stream archived whole has no hot event: its record is absent, left to phase 4's return");
    _ = await h.DrainRewindsAsync();
    await Assert.That(await h.FieldAsync(rows[0], "Flagged")).IsEqualTo("false");
    var verdict = await h.VerdictAsync(rows[0], rows[2]);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  [Test]
  public async Task TheSiblingProbe_RefusesASpecBuiltFromASibling_AndPassesOneWithNoSiblingAsync() {
    var collective = new StampFlagWithLedger { Scope = CollectiveHarness.Scope() };
    CollectiveApplyEntry entry(Func<object, ICollectiveEvent, ICollectiveQuery, object> invoker) => new(
      typeof(StampAccount), typeof(StampFlagWithLedger), typeof(StampSiblingHandler), "Probe", CollectiveScopeHandling.Framework,
      CollectiveSpecKind.Linq, invoker);

    var (eagerOptions, eagerReason) = CollectiveSiblingReads.Inspect(entry(static (_, _, q) => {
      var ledgers = q.Of<StampLedger>();
      return new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Flagged, true)) { Where = r => ledgers.Any(l => l.Id == r.Id) };
    }), new StampSiblingHandler(), collective);
    var (_, noWhereReason) = CollectiveSiblingReads.Inspect(entry(static (_, _, _) =>
      new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Flagged, true))), new StampSiblingHandler(), collective);
    var (ownWhereOptions, ownWhereReason) = CollectiveSiblingReads.Inspect(entry(static (_, _, _) =>
      new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Flagged, true)) { Where = r => r.Data.Priority == "High" }),
      new StampSiblingHandler(), collective);
    var (notASpecOptions, notASpecReason) = CollectiveSiblingReads.Inspect(entry(static (_, _, _) => "not a spec"), new StampSiblingHandler(), collective);

    await Assert.That(eagerReason).IsEqualTo(CollectiveSiblingReads.WHILE_BUILDING);
    await Assert.That(eagerOptions).IsNull();
    await Assert.That(ownWhereOptions).IsSameReferenceAs(CollectiveApplyOptions.Inherit);
    await Assert.That(notASpecOptions).IsNull().Because("what the handler built is no spec, so it carries no options");
    await Assert.That(CollectiveCoverageBits.SoftDeletedRows(null)).IsEqualTo(SoftDeletedRowTreatment.Apply)
      .Because("an apply that recorded no coverage is payload version 0, whose behavior was Apply");
    await Assert.That(CollectiveCoverageBits.SoftDeletedRows(0)).IsEqualTo(SoftDeletedRowTreatment.Apply);
    await Assert.That(CollectiveCoverageBits.SoftDeletedRows(2 | (3 << 2))).IsEqualTo(SoftDeletedRowTreatment.Defer);
    await Assert.That(noWhereReason).IsNull();
    await Assert.That(ownWhereReason).IsNull().Because("a predicate that reads only its own row is decided again");
    await Assert.That(notASpecReason).IsNull();
    await Assert.That(() => CollectiveSiblingReads.Inspect(
        entry(static (_, _, _) => throw new NotSupportedException("the handler's own failure")), new StampSiblingHandler(), collective))
      .Throws<NotSupportedException>().Because("a handler's own failure is not a sibling read, and is not swallowed");
  }

  [Test]
  public async Task WithNoDispatcherOrSession_NothingIsRendered_AndTheRecaptureStillDecidesAsync() {
    var (h, rows, flag) = await _flaggedAsync();
    await using var owned = h;
    StampRelease.FlagPriority = "Low";
    // No session: the dispatcher is there, but nothing to render with. The defaults also changed, and no metrics are
    // registered, so the options mismatch is logged and counted nowhere.
    await h.ReconfigureAsync(s => {
      s.RemoveAll<ICollectiveSessionAccessor>();
      s.AddCollectiveDefaults(d => d.ArchivedRows = AbsentRowTreatment.Skip);
    });
    var withoutSession = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: true);
    await h.RebuildAsync(rows[0]);
    // No dispatcher.
    await h.ReconfigureAsync(s => s.RemoveAll<ICollectiveDispatcher>());
    var withoutDispatcher = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: true);
    await h.RebuildAsync(rows[1]);

    await Assert.That(withoutSession.Dropped).IsEqualTo(3L).Because("the decisions need no rendering; only the fingerprints do");
    await Assert.That(withoutDispatcher.Dropped).IsEqualTo(3L);
    await Assert.That(await h.FieldAsync(rows[0], "Flagged")).IsEqualTo("true").Because("the rebuild folds the recorded stamp");
    await Assert.That(await h.FieldAsync(rows[1], "Flagged")).IsEqualTo("true");
  }

  [Test]
  public async Task AnApplyWhoseHandlerIsGone_AndRecordedNoOptions_IsDecidedUnderNoneAsync() {
    var (h, _, flag) = await _flaggedAsync();
    await using var owned = h;
    StampRelease.FlagPriority = "Low";
    await h.ExecuteAsync(
      "UPDATE wh_collective_apply_progress SET entry_key = 'Gone.Handler:Gone', options = NULL, coverage = NULL WHERE event_id = @e", ("e", flag));

    var result = await _recapture(h).RunAsync(typeof(StampAccount), [flag], dryRun: false);

    await Assert.That(result.Dropped).IsEqualTo(3L);
    await Assert.That(await h.ApplyRecordAsync(flag, "options")).IsEqualTo("{}").Because("no options were recorded, and none are resolved");
  }

  [Test]
  public async Task ACycleOfAPassThatDoesNotExist_IsRefused_AndPartsBuiltWithNoDefaultsOrLogging_TakeTheBuiltInOnesAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var connectionString = h.ConnectionString;
    await using var bare = new ServiceCollection()
      .AddSingleton(new Whizbang.Data.Postgres.PostgresArchiveConnection(async ct => {
        var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, Schema: null))
      .BuildServiceProvider();
    var database = bare.GetRequiredService<Whizbang.Data.Postgres.PostgresArchiveConnection>();
    var recapture = new CollectiveRecapture(bare, database, []);

    await Assert.That(async () => await ((CollectiveRecapture)_recapture(h)).RunCycleAsync(long.MaxValue))
      .Throws<InvalidOperationException>().Because("a pass that does not exist cannot be moved on");
    await Assert.That(await recapture.ContinueOpenPassesAsync()).IsEqualTo(0);
    await Assert.That(await new CollectiveLegacySettling(bare, database).ContinueOpenPassesAsync()).IsEqualTo(0);
  }

  [Test]
  public async Task AHistoryChange_DecidesAStampAgain_AndARecaptureOfAnotherApply_KeepsItAsRecordedAsync() {
    var (h, rows, flag) = await _flaggedAsync();
    await using var owned = h;
    var events = await h.StreamOrderAsync(rows[0]);
    StampRelease.FlagPriority = "High";
    var other = await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() });
    await h.ApplyAsync(other);
    var before = (await h.StampsAsync(rows[0], flag)).Single();

    // A history change at the stream's first event decides the flag's stamp again, on the same history: it still reaches.
    await CollectivePhases.HistoryChangedAsync(h, rows[0], events[0]);
    // A recapture of the other apply only: the flag's stamp is not its to decide, and folds as recorded.
    StampRelease.FlagPriority = "Low";
    _ = await _recapture(h).RunAsync(typeof(StampAccount), [other], dryRun: false);
    _ = await h.DrainRewindsAsync();

    await Assert.That((await h.StampsAsync(rows[0], flag)).Single().Anchor).IsEqualTo(before.Anchor);
    await Assert.That(await h.StampsAsync(rows[0], other)).IsEmpty().Because("the other apply was decided again, and dropped");
    await Assert.That(await h.FieldAsync(rows[0], "Flagged")).IsEqualTo("true").Because("the flag's recorded stamp still folds");
  }

  [Test]
  public async Task TheDriverRegistration_ServesTheRecapture_AndTheDriftReportAsync() {
    await using var h = await CollectiveHarness.CreateAsync();

    await Assert.That(h.Services.GetService<ICollectiveRecapture>()).IsTypeOf<CollectiveRecapture>();
    await Assert.That(h.Services.GetService<CollectiveFingerprintChecks>()).IsNotNull();
    await using var scope = h.Services.CreateAsyncScope();
    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().Select(s => s.Name)).Contains("collective-drift-report");
    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().Select(s => s.Name)).Contains("collective-open-passes");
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

/// <summary>Flags every account the ledger holds a row for: a predicate that reads a sibling model.</summary>
public sealed record StampFlagWithLedger : CollectiveEventBase;

/// <summary>A handler whose predicate reads a sibling model: the shape a recapture refuses (#3028 addendum A.6, E23).</summary>
public sealed class StampSiblingHandler {
  /// <summary>Flags every account with a ledger row.</summary>
#pragma warning disable WHIZ106 // The cross-perspective read is the point: a recapture must refuse it.
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> FlagWithLedger(StampFlagWithLedger e, ICollectiveQuery q) =>
    new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Flagged, true)) { Where = r => q.Of<StampLedger>().Any(l => l.Id == r.Id) };
#pragma warning restore WHIZ106
}
