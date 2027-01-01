// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A replay that cannot read a collective reports the loss instead of succeeding (#3031). A row's stamp names the
/// collective that reached it live, so a replay that cannot read that collective fails, naming it, and leaves the row as it
/// was. A collective stream archived whole whose archive was deleted is left out of every replay and reported, since no
/// replay can say which rows its collectives reached. A stamped collective an operator forced away is left out and reported
/// the same way.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/ArchivedCollectiveStreams.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard7")]
public class CollectivePayloadLossTests {
  [Test]
  public async Task ARewindOfARowStampedByACollectiveWhoseArchiveWasDeleted_FailsNamingIt_AndTheLossIsLoggedAsync() {
    var log = new ErrorLog();
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddSingleton<ILoggerProvider>(log));
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var bonusId = await h.AppendCollectiveAsync(bonus);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonusId);
    var before = await h.RowAsync(a);

    await h.ArchiveWholeAsync(bonus.StreamId);
    // #3028 D8 (P5): the store refuses to delete the archive while the bonus's stamp needs it. The replay's defense is for
    // an archive removed anyway (by hand, or before the gate existed), so the archive is deleted around the gate.
    var refused = await h.Archive().DeleteAsync(bonus.StreamId);
    await h.DeleteArchiveAroundTheGateAsync(bonus.StreamId);
    var thrown = await Assert.That(async () => await h.RewindAsync(a, events[0])).Throws<InvalidOperationException>();

    await Assert.That(refused).IsEqualTo(0L).Because("the control: the gate keeps a collective's stream a stamp needs");
    await Assert.That(await _ledgerAsync(h, bonus.StreamId)).IsEqualTo("Archived, archive deleted")
      .Because("the control: the ledger records the deleted archive");
    await Assert.That(thrown!.Message).Contains(bonusId.ToString()).And.Contains("#3031");
    await Assert.That(await h.RowAsync(a)).IsEqualTo(before).Because("the row is left as it was rather than rebuilt without the bonus");
    await Assert.That(log.Lines.Any(l => l.Contains(bonus.StreamId.ToString(), StringComparison.Ordinal))).IsTrue()
      .Because("the deleted archive is reported by the stream it held");
  }

  // The owner's decision for a collective applied before stamping whose payload is gone (#3031, option b): the replay does
  // not fail; the loss is recorded once on the apply, naming it, alerted once per collective, counted, and a rebuild
  // reports it.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ACollectiveAppliedBeforeStamping_WhosePayloadIsGone_IsLeftOut_RecordedOnceNamingIt_AlertedAndCounted_AndTheRebuildReportsItAsync(
      bool archiveDeleted) {
    var log = new ErrorLog();
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddSingleton<ILoggerProvider>(log)
      .AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>());
    var lost = new List<long>();
    var counter = h.Services.GetRequiredService<PerspectiveMetrics>().CollectivesLost.Instrument;
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument, counter)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => lost.Add(value));
    listener.Start();
    await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var bonusId = await h.AppendCollectiveAsync(bonus);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonusId);
    var applyId = await h.ScalarAsync<long>("SELECT apply_id FROM wh_collective_apply_progress WHERE event_id = @e", ("e", bonusId));

    if (archiveDeleted) {
      await h.ArchiveWholeAsync(bonus.StreamId);
      await h.Archive().DeleteAsync(bonus.StreamId);
    } else {
      // An operator purge of the collective's stream: its events are gone from the hot store, and no archive holds them.
      await h.ExecuteAsync("DELETE FROM wh_event_store WHERE stream_id = @s", ("s", bonus.StreamId));
    }
    await h.RewindAsync(a, events[0]);
    await h.RewindAsync(a, events[0]);
    var rebuilt = await h.RebuildResultAsync(a);

    await Assert.That(await h.StampsAsync(a)).IsEmpty().Because("the control: applied before stamping, so no stamp names it");
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("0")
      .Because("no replay can read it, and nothing says which rows it reached: left out, and the replay runs");
    await Assert.That(await h.ScalarAsync<bool>(
        "SELECT payload_lost_at IS NOT NULL FROM wh_collective_apply_progress WHERE apply_id = @a", ("a", applyId)))
      .IsTrue().Because("the loss is recorded on the apply, once");
    var alerts = log.Lines.Where(l => l.Contains(bonusId.ToString(), StringComparison.Ordinal)).ToList();
    await Assert.That(alerts.Count).IsEqualTo(1).Because("one alert per collective, however many replays meet it");
    await Assert.That(alerts[0]).Contains(applyId.ToString(System.Globalization.CultureInfo.InvariantCulture))
      .And.Contains(CollectiveHarness.TENANT).And.Contains(nameof(StampAccount)).And.Contains("#3031");
    listener.RecordObservableInstruments();
    await Assert.That(lost.Sum()).IsEqualTo(1L).Because("counted once, when it is recorded");
    await Assert.That(rebuilt.Outcome).IsEqualTo(Whizbang.Core.Perspectives.RebuildOutcome.CompletedWithRecordedLosses)
      .Because("a rebuild that left a collective out never reports a plain success");
    await Assert.That(rebuilt.RecordedLosses.Single()).IsEqualTo(new Whizbang.Core.Perspectives.CollectiveLoss(
      applyId, bonusId, StampEntryKeys.BONUS, CollectiveHarness.TENANT,
      Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(StampAccount))));
  }

  // The owner's decision (2026-12-14, decision 2): a stamped collective whose stream an operator purged anyway
  // (StreamPurgeRequest.ForceCollectiveLoss, #3028 D8) is handled as a lost legacy collective is: the replay leaves it out,
  // records the loss naming the collective, its apply, tenant and model, alerts once per collective, counts it, and a
  // rebuild reports it. A stamp names the apply, so the rows it reached are known; they are rebuilt without it.
  [Test]
  public async Task AStampedCollectiveWhoseStreamWasForcedAway_IsLeftOut_RecordedOnceNamingIt_AlertedAndCounted_AndTheRebuildReportsItAsync() {
    var log = new ErrorLog();
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddSingleton<ILoggerProvider>(log)
      .AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>());
    var lost = new List<long>();
    var counter = h.Services.GetRequiredService<PerspectiveMetrics>().CollectivesLost.Instrument;
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument, counter)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => lost.Add(value));
    listener.Start();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var bonusId = await h.AppendCollectiveAsync(bonus);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonusId);
    var applyId = await h.ScalarAsync<long>("SELECT apply_id FROM wh_collective_apply_progress WHERE event_id = @e", ("e", bonusId));

    _ = await new Whizbang.Data.Postgres.PostgresStreamPurger(h.OpenConnectionAsync).PurgeAsync(new Whizbang.Core.Messaging.StreamPurgeRequest {
      StreamIds = [bonus.StreamId],
      RequestedBy = "operator",
      Reason = "forced past the gate",
      ForceCollectiveLoss = true,
    });
    await h.RewindAsync(a, events[0]);
    await h.RewindAsync(a, events[0]);
    var rebuilt = await h.RebuildResultAsync(a);

    await Assert.That((await h.StampsAsync(a)).Select(s => s.CollectiveId)).IsEquivalentTo([bonusId])
      .Because("the control: the stamp names the apply whose collective is gone");
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("0")
      .Because("no replay can read it: left out, and the replay runs instead of failing");
    var alerts = log.Lines.Where(l => l.Contains(bonusId.ToString(), StringComparison.Ordinal)).ToList();
    await Assert.That(alerts.Count).IsEqualTo(1).Because("one alert per collective, however many replays meet it");
    await Assert.That(alerts[0]).Contains(applyId.ToString(System.Globalization.CultureInfo.InvariantCulture))
      .And.Contains(CollectiveHarness.TENANT).And.Contains(nameof(StampAccount)).And.Contains("ForceCollectiveLoss");
    listener.RecordObservableInstruments();
    await Assert.That(lost.Sum()).IsEqualTo(1L).Because("counted once, by the first replay that meets it");
    await Assert.That(rebuilt.Outcome).IsEqualTo(Whizbang.Core.Perspectives.RebuildOutcome.CompletedWithRecordedLosses)
      .Because("a rebuild that left a collective out never reports a plain success");
    await Assert.That(rebuilt.RecordedLosses.Single()).IsEqualTo(new Whizbang.Core.Perspectives.CollectiveLoss(
      applyId, bonusId, StampEntryKeys.BONUS, CollectiveHarness.TENANT,
      Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(StampAccount))));
  }

  // The ledger row of a stream: its state, whether its archive was deleted, and its type, as the replay's listing reads them.
  private static async Task<string?> _ledgerAsync(CollectiveHarness h, Guid stream) =>
    await h.ScalarAsync<string>(
      "SELECT state || CASE WHEN archive_deleted_at IS NOT NULL THEN ', archive deleted' ELSE ', locator ' || COALESCE(archive_locator, 'none') "
      + "|| ', type ' || stream_type END FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream));

  /// <summary>Every line logged at Error or above.</summary>
  private sealed class ErrorLog : ILoggerProvider {
    private readonly Lock _lock = new();
    private readonly List<string> _lines = [];

    public List<string> Lines {
      get {
        lock (_lock) {
          return [.. _lines];
        }
      }
    }

    public ILogger CreateLogger(string categoryName) => new Writer(this);

    public void Dispose() { }

    private sealed class Writer(ErrorLog log) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
          Func<TState, Exception?, string> formatter) {
        if (!IsEnabled(logLevel)) {
          return;
        }
        lock (log._lock) {
          log._lines.Add(formatter(state, exception));
        }
      }
    }
  }
}
