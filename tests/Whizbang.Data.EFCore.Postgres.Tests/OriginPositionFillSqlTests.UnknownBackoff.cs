// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3015: past <c>UnknownAnswersBeforeResolution</c> unknown answers, an event is asked again on an exponential backoff
/// (<c>UnknownRecheckAfter</c> × <c>UnknownRecheckBackoffFactor</c>^(answers − bound + 1)) instead of every recheck
/// interval, and the answer that leaves it for an operator escalates it once (migration 1210).
/// </summary>
/// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
public partial class OriginPositionFillSqlTests {
  [Test]
  public async Task Backoff_IsOneBelowTheBound_TheFactorToThePowerPastIt_AndCappedAsync() {
    await using var conn = await _openAsync();

    async Task<double> backoff(int answers, int? bound, double? factor) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT _wh_unknown_backoff(@a, @b, @f)";
      cmd.Parameters.AddWithValue("a", answers);
      cmd.Parameters.Add(new NpgsqlParameter("b", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)bound ?? DBNull.Value });
      cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlTypes.NpgsqlDbType.Double) { Value = (object?)factor ?? DBNull.Value });
      return (double)(await cmd.ExecuteScalarAsync())!;
    }

    await Assert.That(await backoff(2, 3, 2.0)).IsEqualTo(1.0).Because("below the bound the wait is the recheck interval");
    await Assert.That(await backoff(3, 3, 2.0)).IsEqualTo(2.0).Because("the answer that reaches the bound doubles the wait");
    await Assert.That(await backoff(5, 3, 2.0)).IsEqualTo(8.0).Because("and each answer past it doubles it again");
    await Assert.That(await backoff(4, 3, 3.0)).IsEqualTo(9.0).Because("by the configured factor");
    await Assert.That(await backoff(9, null, 2.0)).IsEqualTo(1.0).Because("without a bound, the previous release's call, there is no backoff");
    await Assert.That(await backoff(9, 3, null)).IsEqualTo(1.0).Because("nor without a factor");
    await Assert.That(await backoff(1_000_000, 3, 2.0)).IsEqualTo(100_000.0).Because("the wait is capped, so no answer count overflows it");
    await Assert.That(await backoff(1, 0, 2.0)).IsEqualTo(2.0).Because("a bound below one counts as one");
    await Assert.That(await backoff(4, 3, 0.5)).IsEqualTo(1.0).Because("a factor below one never shortens the wait");
  }

  /// <summary>
  /// An event answered unknown three times (the bound) was last asked a day and a half ago: the previous release's call (no
  /// bound) asks it again after the recheck interval, the backoff waits twice the interval, and each further answer doubles
  /// it.
  /// </summary>
  [Test]
  public async Task Ask_PastTheBound_WaitsTheRecheckTimesTheFactorToThePowerOfTheAnswersPastIt_AndWithoutTheBoundAsBeforeAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var held = await _seedAsync(conn, origin, null, minutesAgo: 50);
    await _fillAsync(conn, origin, [], [], unknown: [held]);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = 3, recorded_at = '{_t0.AddHours(-36):O}' WHERE event_id = '{held}'");
    var store = _store();
    var recheck = TimeSpan.FromDays(1);

    var backedOff = await store.AskAsync(10, 10, TimeSpan.FromMinutes(30), recheck, 3, 2.0, _t0, CancellationToken.None);
    // The lap asked nothing, so the walk parked (#3029); unparked here, so the next call reads the rule it is given.
    await _execAsync(conn, "UPDATE wh_origin_position_walk SET next_lap_at = NULL, parked_count = NULL");
    var previousRelease = await store.AskAsync(10, 10, TimeSpan.FromMinutes(30), recheck, _t0.AddMinutes(30), CancellationToken.None);

    await Assert.That(backedOff!.EventIds).IsEmpty()
      .Because("at the bound the event waits two recheck intervals, and only a day and a half has passed");
    await Assert.That(previousRelease!.EventIds).IsEquivalentTo([held])
      .Because("an instance of the previous release passes no bound, and asks after one interval as before");

    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = 4, recorded_at = '{_t0.AddDays(-3.5):O}' WHERE event_id = '{held}'");
    await _execAsync(conn, "UPDATE wh_origin_position_walk SET next_lap_at = NULL, parked_count = NULL");
    var notYet = await store.AskAsync(10, 10, TimeSpan.FromMinutes(30), recheck, 3, 2.0, _t0, CancellationToken.None);
    await _execAsync(conn, "UPDATE wh_origin_position_walk SET next_lap_at = NULL, parked_count = NULL");
    var due = await store.AskAsync(10, 10, TimeSpan.FromMinutes(30), recheck, 3, 2.0, _t0.AddDays(0.5), CancellationToken.None);

    await Assert.That(notYet!.EventIds).IsEmpty().Because("one answer past the bound waits four intervals, not three and a half");
    await Assert.That(due!.EventIds).IsEquivalentTo([held]).Because("and is asked once the four have passed");
  }

  [Test]
  public async Task Resolve_EscalatesAnEventLeftForAnOperatorOnce_AndAgainOnlyOnceItsRowIsGoneAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (phantom, _) = await _phantomAsync(conn, origin);
    var store = _store();

    var second = await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0, CancellationToken.None);
    var third = await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0.AddDays(1), CancellationToken.None);
    var fourth = await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0.AddDays(3), CancellationToken.None);

    await Assert.That(second).IsEmpty();
    await Assert.That(third).IsEquivalentTo([new OriginPositionUnknownResolution(phantom, Excluded: false) { Escalated = true }])
      .Because("the answer that reaches the bound leaves the event for an operator, and escalates it");
    await Assert.That(fourth).IsEquivalentTo([new OriginPositionUnknownResolution(phantom, Excluded: false)])
      .Because("a later answer still reports it unresolved, but never escalates it again");
    await Assert.That(await _scalarAsync(conn,
      $"SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = '{phantom}' AND escalated_at = '{_t0.AddDays(1):O}'"))
      .IsEqualTo(1L).Because("the escalation is kept in the store, so a restart does not escalate it again");

    // Its row goes with an exclusion an operator reverses: the event is then resolved from scratch, and escalated afresh.
    await _execAsync(conn, $"DELETE FROM wh_origin_position_unknown WHERE event_id = '{phantom}'");
    await _fillAsync(conn, origin, [], [], unknown: [phantom]);
    await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0.AddDays(5), CancellationToken.None);
    var again = await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0.AddDays(6), CancellationToken.None);
    await Assert.That(again).IsEquivalentTo([new OriginPositionUnknownResolution(phantom, Excluded: false) { Escalated = true }]);
  }

  [Test]
  public async Task AwaitingOperator_CountsTheEscalatedEventsStillUnsettled_PerOriginAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    var (escalated, _) = await _phantomAsync(conn, origin);
    var (notYet, _) = await _phantomAsync(conn, origin);
    var (placed, _) = await _phantomAsync(conn, origin);
    var (positioned, _) = await _phantomAsync(conn, origin);
    var (elsewhere, _) = await _phantomAsync(conn, other);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET escalated_at = '{_t0:O}' WHERE event_id <> '{notYet}'");
    await _execAsync(conn, $"""
      INSERT INTO wh_verified_placements (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width,
                                          received_at, reason, verified_at)
      SELECT es.event_id, es.origin_service_id, es.stream_id, '', es.event_type, 0, 10, es.created_at, 'test', '{_t0:O}'
      FROM wh_event_store es WHERE es.event_id = '{placed}'
      """);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET escalated_at = '{_t0:O}' WHERE event_id = '{positioned}'");
    await _execAsync(conn, $"UPDATE wh_event_store SET origin_commit_sequence = 4242 WHERE event_id = '{positioned}'");
    // A cut carried one away without its position (801): it is held in the carried rows, not the store.
    var carried = TrackedGuid.New().Value;
    var carriedPlaced = TrackedGuid.New().Value;
    await _execAsync(conn, $"""
      INSERT INTO wh_unplaced_carried_events (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at, placed_position)
      VALUES ('{carried}', '{carried}', '{origin}', '', '{TYPE}', '{TrackedGuid.New().Value}', '{_t0:O}', '{_t0:O}', NULL),
             ('{carriedPlaced}', '{carriedPlaced}', '{origin}', '', '{TYPE}', '{TrackedGuid.New().Value}', '{_t0:O}', '{_t0:O}', 77);
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES ('{carried}', '{origin}', '{_t0:O}', 3, '{_t0:O}'), ('{carriedPlaced}', '{origin}', '{_t0:O}', 3, '{_t0:O}');
      """);

    var awaiting = await _store().AwaitingOperatorAsync(CancellationToken.None);

    await Assert.That(awaiting.Where(a => a.OriginServiceId == origin || a.OriginServiceId == other).OrderBy(a => a.OriginServiceId))
      .IsEquivalentTo(new[] { (origin, 2L), (other, 1L) }.OrderBy(a => a.Item1))
      .Because($"only {escalated} and the carried {carried} of the origin's events are escalated, unplaced and still held " +
               $"without a position; {elsewhere} is the other origin's");
  }

  [Test]
  public async Task Step_PublishesTheEventsAwaitingAnOperator_PerOriginAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (escalated, _) = await _phantomAsync(conn, origin);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET escalated_at = '{_t0:O}' WHERE event_id = '{escalated}'");
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var awaiting = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.origin_positions_awaiting_operator", awaiting));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    await using var services = _services(new StreamIntegrityOptions(), new IntegrityWireTransport(), new IntegrityGapTracker(), metrics);

    _ = await new OriginPositionFillStep(new ListLogger()).FillAsync(services, CancellationToken.None);

    listener.RecordObservableInstruments();
    await Assert.That(awaiting).Contains(1L).Because("each cycle publishes, per origin, the escalated events still unsettled");
    metrics.UpdateOriginPositionsAwaitingOperator(null);
    awaiting.Clear();
    listener.RecordObservableInstruments();
    await Assert.That(awaiting).IsEmpty().Because("a reset publishes no origin");
  }

  /// <summary>
  /// #3087 (folding #3076 and #2867 into one rule): a composite child answered unknown by an instance below the level that
  /// names composite children is not evidence. However often that answer comes, it counts toward neither the unknown bound
  /// nor an escalation, it is counted once per answer in <c>incompatible_answers{kind=composite_child_unknown}</c>, and the
  /// question stays open; the same answer from an instance at that level counts as before.
  /// </summary>
  [Test]
  public async Task AnswerReceptor_ACompositeChildsUnknownBelowTheLevel_IsNotEvidence_AndIsCountedAsIncompatibleAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (child, _) = await _phantomAsync(conn, origin);
    await _execAsync(conn, $"UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 4 WHERE event_id = '{child}'");
    await _execAsync(conn, $"DELETE FROM wh_origin_position_unknown WHERE event_id = '{child}'");
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var (incompatible, escalated) = (new List<long>(), new List<long>());
    using var listener = _listen(meters, ("whizbang.stream_integrity.incompatible_answers", incompatible),
      ("whizbang.stream_integrity.origin_positions_escalated", escalated));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics);
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), new AnswerLogger());
    var answer = new OriginPositionsAnswer {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      Unknown = [child],
      AnswersStreamVersions = true,
    };

    for (var i = 0; i < 5; i++) {
      await receptor.HandleAsync(answer);
    }
    var belowTheLevel = await _scalarAsync(conn, $"SELECT COALESCE(sum(answers), 0) FROM wh_origin_position_unknown WHERE event_id = '{child}'");
    await receptor.HandleAsync(answer with { IntegrityLevel = Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS });

    listener.RecordObservableInstruments();
    await Assert.That(incompatible.Sum()).IsEqualTo(5L).Because("each answer below the level is counted as incompatible");
    await Assert.That(escalated.Sum()).IsEqualTo(0L).Because("an answer that is not evidence escalates nothing");
    await Assert.That(belowTheLevel).IsEqualTo(0L).Because("nor does it count toward the unknown bound, even with stream versions");
    await Assert.That(await _scalarAsync(conn, $"SELECT answers FROM wh_origin_position_unknown WHERE event_id = '{child}'"))
      .IsEqualTo(1L).Because("an answer at the level counts as before");
  }

  [Test]
  public async Task AnswerReceptor_EscalatesAnEventOnce_WithOneWarningAndOneCount_HoweverOftenItIsAnsweredAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (lonely, _) = await _phantomAsync(conn, origin);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var escalated = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.origin_positions_escalated", escalated));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics);
    var logger = new AnswerLogger();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);
    var answer = new OriginPositionsAnswer { OriginServiceId = origin, OriginServiceName = "origin-svc", Unknown = [lonely] };

    for (var i = 0; i < 5; i++) {
      await receptor.HandleAsync(answer);
    }

    listener.RecordObservableInstruments();
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("until an operator", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("the answer that reaches the bound escalates the event; the four after it do not");
    await Assert.That(escalated.Sum()).IsEqualTo(1L).Because("the escalation counter counts the event once");
  }

  [Test]
  public async Task AnswerReceptor_AnOriginThatSendsNoName_IsCountedUnderItsIdAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (lonely, _) = await _phantomAsync(conn, origin);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<IMeterFactory>();
    var counted = new List<(long Value, object? Origin)>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name == "whizbang.stream_integrity.origin_positions_escalated") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      object? named = null;
      foreach (var tag in tags) {
        named = tag.Key == "origin" ? tag.Value : named;
      }
      if (value > 0) {
        counted.Add((value, named));
      }
    });
    listener.Start();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics);
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), new AnswerLogger());

    for (var i = 0; i < 3; i++) {
      await receptor.HandleAsync(new OriginPositionsAnswer { OriginServiceId = origin, Unknown = [lonely] });
    }
    listener.RecordObservableInstruments();

    await Assert.That(counted).IsEquivalentTo([(1L, (object?)origin.ToString())])
      .Because("an origin that sends no name is told apart by its id, so its escalation is counted under that, once");
  }

  [Test]
  public async Task AnswerReceptor_WithoutMetrics_StillEscalatesOnceAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (lonely, _) = await _phantomAsync(conn, origin);
    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics: null);
    var logger = new AnswerLogger();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);

    await receptor.HandleAsync(new OriginPositionsAnswer { OriginServiceId = origin, Unknown = [lonely] });
    await receptor.HandleAsync(new OriginPositionsAnswer { OriginServiceId = origin, Unknown = [lonely] });

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1)
      .Because("a host with no metrics registered escalates by the log line alone, named by the origin's id");
  }

  /// <summary>
  /// The backfill (migration 1210): a row the previous release counted past the default bound is counted as three, once,
  /// so it enters the backoff at its start and is escalated once; a re-run of the file leaves the counts made since.
  /// </summary>
  [Test]
  public async Task Migration1210_CountsARowPastTheDefaultBoundAsThreeOnce_AndARerunLeavesLaterCountsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (often, _) = await _phantomAsync(conn, origin);
    var (twice, _) = await _phantomAsync(conn, origin);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = 20 WHERE event_id = '{often}'");
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = 2 WHERE event_id = '{twice}'");
    await _execAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'origin_position_unknown_backoff_backfilled'");
    var migration = new PostgresMigrationProvider().GetMigrations().Single(m => m.Name.StartsWith("1210_", StringComparison.Ordinal));

    await _execAsync(conn, migration.Sql);

    await Assert.That(await _scalarAsync(conn, $"SELECT answers FROM wh_origin_position_unknown WHERE event_id = '{often}'")).IsEqualTo(3L);
    await Assert.That(await _scalarAsync(conn, $"SELECT answers FROM wh_origin_position_unknown WHERE event_id = '{twice}'")).IsEqualTo(2L)
      .Because("a row below the bound keeps its count");

    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = 9 WHERE event_id = '{often}'");
    await _execAsync(conn, migration.Sql);

    await Assert.That(await _scalarAsync(conn, $"SELECT answers FROM wh_origin_position_unknown WHERE event_id = '{often}'")).IsEqualTo(9L)
      .Because("the marker keeps a re-run of the file from lowering what the new rule counted since");
  }
}
