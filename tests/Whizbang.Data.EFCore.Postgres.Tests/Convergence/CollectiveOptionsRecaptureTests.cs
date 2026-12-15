// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Collective options recorded per apply, and recapture (#3028 addendum E.1: H53 to H62). Options resolve once per apply,
/// field by field, most specific first (per apply, the handler, the consumer's defaults, the built-in ones), and the
/// resolved options and their fingerprints are recorded on the apply, so a later change to the defaults or the code never
/// changes how a past apply replays. A mismatch is always reported; re-deciding is explicit, bounded and dry-runnable, and
/// can add records and drop them. Written RED in phase 0.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard13")]
public class CollectiveOptionsRecaptureTests {
  // H53, A.10: the defaults change between releases (a rolling deploy); each apply replays with its recorded options.
  [Test]
  public async Task H53_DefaultsChangedBetweenReleases_EachApplyReplaysWithItsRecordedOptionsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var released = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(released);

    await h.ReconfigureAsync(s => s.AddCollectiveDefaults(d => d.ArchivedRows = AbsentRowTreatment.Skip));
    var nextRelease = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 1m });
    await h.ApplyAsync(nextRelease);
    await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);

    await Assert.That(await h.RecordedOptionAsync(released, "ArchivedRows", StampEntryKeys.BONUS) is "Defer" or "2").IsTrue();
    await Assert.That(await h.RecordedOptionAsync(nextRelease, "ArchivedRows", StampEntryKeys.BONUS) is "Skip" or "3").IsTrue();
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("10").Because("the record takes the first release's apply only");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H54, A.3: per apply over the handler over the consumer's code default over the built-in default, field by field; the
  // recorded value is the merge.
  [Test]
  public async Task H54_PerApplyOverHandlerOverConsumerDefault_FieldByField_TheRecordIsTheMergeAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => d.EvictedRows = AbsentRowTreatment.Skip));
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    var reset = await h.AppendCollectiveAsync(new StampResetWithOptions {
      Scope = CollectiveHarness.Scope(),
      To = 0m,
      SoftDeleted = SoftDeletedRowTreatment.Skip,
      Archived = AbsentRowTreatment.Inherit,
    });
    await h.ApplyAsync(reset);

    await Assert.That(await h.RecordedOptionAsync(reset, "SoftDeletedRows") is "Skip" or "3").IsTrue()
      .Because("the per-apply value wins over the handler's Defer");
    await Assert.That(await h.RecordedOptionAsync(reset, "ArchivedRows") is "Skip" or "3").IsTrue()
      .Because("the apply inherits; the handler's Skip wins over the built-in Defer");
    await Assert.That(await h.RecordedOptionAsync(reset, "EvictedRows") is "Skip" or "3").IsTrue()
      .Because("the apply and the handler inherit; the consumer's default wins over the built-in Defer");
    await Assert.That(await h.ApplyRecordAsync(reset, "options_fp")).IsNotNull().Because("the record carries the options' fingerprint");
  }

  // H55, A.5: the defaults changed and a rebuild runs without re-deciding: the recorded coverage holds, and the mismatch is
  // reported.
  [Test]
  public async Task H55_CoverageMismatchOnRebuild_ReDecideOff_TheRecordedCoverageHolds_AndIsReportedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);
    await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);

    // The host's metrics, as a host registers them, so the mismatch is counted where the listener reads it.
    await h.ReconfigureAsync(s => s.AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>()
      .AddCollectiveDefaults(d => d.ArchivedRows = AbsentRowTreatment.Skip));
    using var mismatches = new MismatchListener(h);
    await h.RebuildAsync(a);

    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("10").Because("the recorded Defer decided the catch-up, and stands");
    await Assert.That(mismatches.Kinds).Contains("options").Because("the changed default is reported, never silent");
  }

  // H56, A.6: the same mismatch with re-deciding requested: the record is re-decided and the apply takes the new options.
  [Test]
  public async Task H56_CoverageMismatch_ReDecideOn_RowsReDecided_AndTheRecordedOptionsReplacedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);
    await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);

    await h.ReconfigureAsync(s => s.AddCollectiveDefaults(d => d.ArchivedRows = AbsentRowTreatment.Skip));
    var result = await CollectivePhases.RecaptureAsync(h, [bonus], dryRun: false);
    await h.DrainRewindsAsync();

    await Assert.That(result.Dropped).IsEqualTo(1L);
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("0");
    await Assert.That(await h.RecordedOptionAsync(bonus, "ArchivedRows", StampEntryKeys.BONUS) is "Skip" or "3").IsTrue();
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }
  // H56, A.6 with A.7, evicted: an apply caught up at an evicted record's return is decided again at that return under the
  // target's evicted treatment; Skip drops it, and the record keeps no residue of its setters.
  [Test]
  public async Task H56_Evicted_ReDecideOn_TheCaughtUpApplyIsDropped_UnderTheTargetsSkipAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.EvictAsync(a);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.FoldAsync(a, credit5);
    await h.DrainRewindsAsync();

    await h.ReconfigureAsync(s => s.AddCollectiveDefaults(d => d.EvictedRows = AbsentRowTreatment.Skip));
    var result = await CollectivePhases.RecaptureAsync(h, [bonus], dryRun: false);
    await h.DrainRewindsAsync();

    await Assert.That(result.Dropped).IsEqualTo(1L).Because("the record was evicted when the bonus passed it, and Skip leaves it out");
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("0");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("105").Because("only the bonus is dropped");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }


  // H57, A.6: options widen coverage. A present soft-deleted record is added at its commit-order cut; a record that was
  // away is added at its absence's return point.
  [Test]
  public async Task H57_OptionsWidenCoverage_RowsAdded_AtTheCommitOrderCut_OrTheReturnPointAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => {
      d.SoftDeletedRows = SoftDeletedRowTreatment.Skip;
      d.ArchivedRows = AbsentRowTreatment.Skip;
    }));
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (rows, events) = await h.OpenRowsInIdOrderAsync(2);
    var closed = await h.AppendAsync(rows[0], new StampClosed(rows[0]));
    await h.FoldAsync(rows[0], closed);
    await h.ArchiveWholeAsync(rows[1]);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);
    await h.ReturnAsync(rows[1], ArchivedStreamRowPolicy.Archive);

    await h.ReconfigureAsync(_ => { });
    var result = await CollectivePhases.RecaptureAsync(h, [reset], dryRun: false);
    await h.DrainRewindsAsync();

    await Assert.That(result.Added).IsEqualTo(2L);
    await Assert.That((await h.LivesAsync(rows[0])).Single().Data).Contains("\"Balance\": 0");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(rows[0], reset))).IsEquivalentTo(new[] { closed })
      .Because("a present record is added at its commit-order cut: after the close, the last event before the reset");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(rows[1], reset))).IsEquivalentTo(new[] { events[1][^1] })
      .Because("a record that was away is added at the point it left");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H58, A.6: options narrow coverage; the dropped record keeps no residue of the setters. (Increment and append setters
  // cannot be written on the EF Core live path today, so this scenario uses sets.)
  [Test]
  public async Task H58_OptionsNarrowCoverage_RowsDropped_NoResidueOfTheSettersAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.FoldAsync(a, [.. events, closed]);
    var count = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope() });
    await h.ApplyAsync(count);

    await h.ReconfigureAsync(s => s.AddCollectiveDefaults(d => d.SoftDeletedRows = SoftDeletedRowTreatment.Skip));
    var result = await CollectivePhases.RecaptureAsync(h, [count], dryRun: false);
    await h.DrainRewindsAsync();

    await Assert.That(result.Dropped).IsEqualTo(1L);
    var deleted = (await h.LivesAsync(a)).Single().Data;
    await Assert.That(deleted).Contains("\"Counter\": 0");
    await Assert.That(deleted).Contains("\"Marks\": \"\"").Because("no residue of either setter");
    await Assert.That(await h.StampsAsync(a, count)).IsEmpty();
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H59, A.6: the handler's predicate changed between releases; a recapture adds one record and drops another.
  [Test]
  public async Task H59_APredicateChangeThatAddsAndDropsRows_CountsReported_RowsAgreeAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var high = await h.AppendAsync(rows[0], new StampPrioritySet(rows[0], "High"));
    await h.FoldAsync(rows[0], high);
    var flag = await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() });
    StampRelease.FlagPriority = "High";
    await h.ApplyAsync(flag);

    StampRelease.FlagPriority = "Low";
    var result = await CollectivePhases.RecaptureAsync(h, [flag], dryRun: false);
    await h.DrainRewindsAsync();

    await Assert.That((result.Added, result.Dropped)).IsEqualTo((1L, 1L));
    await Assert.That(await h.FieldAsync(rows[0], "Flagged")).IsEqualTo("false");
    await Assert.That(await h.FieldAsync(rows[1], "Flagged")).IsEqualTo("true");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H60, A.6: a recapture interrupted mid-way resumes from its cursor and its flags, and completes once with exact counts.
  [Test]
  public async Task H60_ACrashMidRecapture_ThenResume_CompletesOnce_WithExactCountsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    foreach (var row in rows) {
      await h.FoldAsync(row, await h.AppendAsync(row, new StampPrioritySet(row, "High")));
    }
    var flag = await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() });
    StampRelease.FlagPriority = "High";
    await h.ApplyAsync(flag);

    StampRelease.FlagPriority = "Low";
    using (var canceled = new CancellationTokenSource()) {
      await canceled.CancelAsync();
      await Assert.That(async () => await (h.Services.GetService(typeof(ICollectiveRecapture)) as ICollectiveRecapture
          ?? throw new NotImplementedException("#3028 P6: no ICollectiveRecapture is registered; recapture does not exist yet."))
        .RunAsync(typeof(StampAccount), [flag], dryRun: false, canceled.Token)).Throws<OperationCanceledException>();
    }
    var resumed = await CollectivePhases.RecaptureAsync(h, [flag], dryRun: false);
    await h.DrainRewindsAsync();

    await Assert.That(resumed.Dropped).IsEqualTo(3L).Because("every record is dropped once, across the interruption");
    foreach (var row in rows) {
      await Assert.That(await h.FieldAsync(row, "Flagged")).IsEqualTo("false");
    }
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H61, A.4: an apply resumed by a release with different defaults keeps the options it recorded at its first batch.
  [Test]
  public async Task H61_AnApplyResumedByAReleaseWithDifferentDefaults_KeepsItsRecordedOptionsAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var closed = await h.AppendAsync(rows[1], new StampClosed(rows[1]));
    await h.FoldAsync(rows[1], closed);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyPartwayAsync(reset, batches: 1);

    await h.ReconfigureAsync(s => {
      s.AddCollectiveBatchSize(1);
      s.AddCollectiveDefaults(d => d.SoftDeletedRows = SoftDeletedRowTreatment.Skip);
    });
    await h.ApplyAsync(reset);

    await Assert.That(await h.RecordedOptionAsync(reset, "SoftDeletedRows") is "Apply" or "1").IsTrue()
      .Because("the apply recorded Apply at its first batch, before the release changed the default");
    await Assert.That((await h.LivesAsync(rows[1])).Single().Data).Contains("\"Balance\": 0")
      .Because("the resumed apply still applies to the deleted record, as it was recorded to");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H62, A.6: a recapture dry run counts, and writes nothing.
  [Test]
  public async Task H62_RecaptureDryRun_CountsOnly_WritesNothingAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var high = await h.AppendAsync(rows[0], new StampPrioritySet(rows[0], "High"));
    await h.FoldAsync(rows[0], high);
    var flag = await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() });
    StampRelease.FlagPriority = "High";
    await h.ApplyAsync(flag);
    var before = (await h.LivesAsync(rows[0]), await h.LivesAsync(rows[1]), await h.StampsAsync(rows[0]));

    StampRelease.FlagPriority = "Low";
    var counted = await CollectivePhases.RecaptureAsync(h, [flag], dryRun: true);

    await Assert.That((counted.Added, counted.Dropped)).IsEqualTo((1L, 1L));
    await Assert.That(await h.LivesAsync(rows[0])).IsEquivalentTo(before.Item1);
    await Assert.That(await h.LivesAsync(rows[1])).IsEquivalentTo(before.Item2);
    await Assert.That(await h.StampsAsync(rows[0])).IsEquivalentTo(before.Item3);
    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_cursors WHERE (status & 32) <> 0"))
      .IsEqualTo(0L).Because("a dry run flags nothing");
  }

  /// <summary>
  /// One host's <c>whizbang.collective.apply.fingerprint_mismatch</c> kinds, read as a collector reads them: the counter is
  /// observable (PassiveCounter), so its totals are asked for when read, and only this host's instrument is listened to.
  /// </summary>
  private sealed class MismatchListener : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly HashSet<string> _kinds = [];

    public MismatchListener(CollectiveHarness h) {
      var counter = h.Services.GetRequiredService<PerspectiveMetrics>().CollectiveFingerprintMismatches.Instrument;
      _listener.InstrumentPublished = (instrument, listener) => {
        if (ReferenceEquals(instrument, counter)) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        foreach (var tag in tags) {
          if (tag.Key == "kind" && tag.Value is string kind && value > 0) {
            _kinds.Add(kind);
          }
        }
      });
      _listener.Start();
    }

    /// <summary>The kinds counted so far.</summary>
    public IReadOnlyCollection<string> Kinds {
      get {
        _kinds.Clear();
        _listener.RecordObservableInstruments();
        return [.. _kinds];
      }
    }

    public void Dispose() => _listener.Dispose();
  }
}
