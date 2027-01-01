// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

public partial class OriginPositionFillSqlTests {
  /// <summary>
  /// #3010: children held already placed under their legacy ids without the origin's id, in a stream recorded as a settled
  /// identity difference, are asked for again with the held set of their own prefix, so the origin can place them by
  /// correspondence and name its ids. Under stream order rule 2 the cycle's stream-version asks leave them out: the re-ask's
  /// answer carries their versions, so no event is asked twice in one cycle.
  /// </summary>
  [Test]
  public async Task Step_AsksThePlacedChildrenOfAnIdentityStream_WithTheHeldSetOfTheirOwnPrefix_AndOnceAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var (first, second) = await _identityStreamAsync(conn, origin);
    var plain = await _seedAsync(conn, origin, 50, minutesAgo: 20);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    var cycle = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    var requests = transport.Published.ConvertAll(p => _request(p));
    await Assert.That(requests.Count).IsEqualTo(2);
    await Assert.That(requests[0].EventIds).IsEquivalentTo([first, second]);
    await Assert.That(requests[0].HeldUnderAskedPrefixes).IsEquivalentTo([new HeldEvent(first, TYPE), new HeldEvent(second, TYPE)])
      .Because("the held set of the asked ids' own prefix: none of them was ever answered unknown");
    await Assert.That(requests[1].EventIds).IsEquivalentTo([plain])
      .Because("the stream-version ask leaves out the children the re-ask just asked");
    await Assert.That(cycle.StreamVersionsRequested).IsEqualTo(1L);
  }

  [Test]
  public async Task Step_AStreamVersionAskOfOnlyReaskedChildren_IsNotSentAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var (first, second) = await _identityStreamAsync(conn, origin);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    var cycle = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(1);
    await Assert.That(_request(transport.Published[0]).EventIds).IsEquivalentTo([first, second]);
    await Assert.That(cycle.StreamVersionsRequested).IsEqualTo(0L);
  }

  /// <summary>
  /// Round 11: one ask source failing costs that source the cycle, not the cycle. The placed-child re-ask timed out every
  /// cycle on a consumer holding a large lane of its origin, and the exception left the fill before the position walk and
  /// the stream-version asks ran, so neither moved for as long as it kept failing. Now the failure is logged by source,
  /// counted, and the other sources and the version asks still run; the step then reports the failure, so the maintenance
  /// cycle counts a step that keeps failing.
  /// </summary>
  [Test]
  public async Task Step_APlacedChildAskThatFails_StillSendsTheWalksAndTheVersionAsks_AndCountsTheFailureAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    _ = await _identityStreamAsync(conn, origin);
    var unpositioned = await _seedAsync(conn, origin, null, minutesAgo: 20);
    var unversioned = await _seedAsync(conn, origin, 50, minutesAgo: 20);
    await _failThePlacedChildAskAsync(conn);
    var transport = new IntegrityWireTransport();
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var failures = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.origin_position_fill_source_failures", failures));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics);
    var logger = new ListLogger();

    var cycle = await new OriginPositionFillStep(logger).FillAsync(services, CancellationToken.None);

    var asked = transport.Published.SelectMany(p => _request(p).EventIds).ToList();
    await Assert.That(asked).Contains(unpositioned).Because("the position walk still ran after the placed-child ask failed");
    await Assert.That(asked).Contains(unversioned).Because("the stream-version asks still ran after the placed-child ask failed");
    await Assert.That(cycle.StreamVersionsRequested).IsGreaterThan(0L);
    listener.RecordObservableInstruments();
    await Assert.That(failures.Sum()).IsEqualTo(1L).Because("the failed source is counted once in the cycle");
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("placed-children", StringComparison.Ordinal)))
      .IsTrue().Because("what failed is logged by its source, never swallowed");
  }

  [Test]
  public async Task Step_ASourceThatFailed_FailsTheStepAfterTheCycleRan_SoTheMaintenanceCycleCountsItAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    _ = await _identityStreamAsync(conn, origin);
    var unpositioned = await _seedAsync(conn, origin, null, minutesAgo: 20);
    await _failThePlacedChildAskAsync(conn);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    Task run() => new OriginPositionFillStep(NullLogger.Instance).RunAsync(new MaintenanceRunContext {
      Services = services,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = _t0,
    });

    var thrown = await Assert.That(run).Throws<InvalidOperationException>();
    await Assert.That(thrown!.Message).Contains("placed-children");
    await Assert.That(transport.Published.SelectMany(p => _request(p).EventIds)).Contains(unpositioned)
      .Because("the step reports the failure only after its other sources ran");
  }

  /// <summary>
  /// Shutdown during an ask is not a source failure: the cancellation ends the cycle as it did before the sources were
  /// isolated, nothing is counted, and no later source is asked.
  /// </summary>
  [Test]
  public async Task Step_ShutdownDuringAnAsk_EndsTheCycle_AndIsNoSourceFailureAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _seedAsync(conn, origin, null, minutesAgo: 20);
    var transport = new IntegrityWireTransport();
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var failures = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.origin_position_fill_source_failures", failures));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    var clock = new StoppingClock();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics, clock: clock);

    Task<OriginPositionFillCycle> fill() => new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    await Assert.That(fill).Throws<OperationCanceledException>().Because("shutdown propagates out of the cycle");
    await Assert.That(clock.Reads).IsEqualTo(2)
      .Because("precondition: the cycle read the clock once before its sources, and the first source's ask was canceled");
    listener.RecordObservableInstruments();
    await Assert.That(failures.Sum()).IsEqualTo(0L).Because("a cancellation is no source failure");
    await Assert.That(transport.Published).IsEmpty().Because("no source after the first is asked once the host stops");
  }

  // A clock the host stops behind: the cycle's own read before its sources (the unannounced-origin check) answers, and the
  // next, which the first source's ask makes as it starts, is canceled.
  private sealed class StoppingClock : TimeProvider {
    public int Reads { get; private set; }

    public override DateTimeOffset GetUtcNow() =>
      ++Reads == 1 ? new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero) : throw new OperationCanceledException("the host is stopping");
  }

  /// <summary>
  /// #3070: rows an origin's children can still resolve are counted by origin and by whether it names ids. An origin that
  /// never announced it is never asked, so its rows stay unresolved and hold its seal for good: once they are older than
  /// OriginPositionFill:UnannouncedOriginWarnAfter (7 days by default), one warning names the origin and its row count,
  /// once, so an operator upgrades it. An origin that announced is not warned about.
  /// </summary>
  [Test]
  public async Task Step_CountsUnresolvedRowsByOrigin_AndWarnsOnceAboutAnOriginThatNeverAnnounced_PastTheAgeAsync() {
    await using var conn = await _openAsync();
    var (silent, announcing, young) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    // The services' clock reads 2026-11-23 12:00; the silent origin's rows are 8 days old, the announcing one's 30.
    await _execWithAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, is_deficit, deficit_events, given_up_rearms,
        unhealable_at, lost_at, lost_reason)
      SELECT o, '', 'Contracts.Probe, Contracts', gen_random_uuid(), 1, 2, 3, 4, NOW(), 0, NOW(), NOW(), false, 0, 0, at, at,
             'identity_unresolved'
      FROM (VALUES (@s, TIMESTAMPTZ '2026-11-15 12:00Z'), (@s, TIMESTAMPTZ '2026-11-20 12:00Z'),
                   (@a, TIMESTAMPTZ '2026-10-24 12:00Z'), (@y, TIMESTAMPTZ '2026-11-21 12:00Z')) v(o, at);
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@s, 'silent-svc', 's.requests', NOW()), (@a, 'announcing-svc', 'a.requests', NOW()), (@y, 'young-svc', 'y.requests', NOW());
      SELECT wh_record_service_integrity_level('announcing-svc', 1, NOW());
      """, ("s", silent), ("a", announcing), ("y", young));
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
    var gauge = new List<(long Value, string? Origin, string? Announced)>();
    using var listener = new System.Diagnostics.Metrics.MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name == "whizbang.stream_integrity.identity_unresolved_buckets") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      string? origin = null;
      string? announced = null;
      foreach (var t in tags) {
        if (t.Key == "origin_service_id") {
          origin = t.Value?.ToString();
        } else if (t.Key == "announced") {
          announced = t.Value?.ToString();
        }
      }
      gauge.Add((value, origin, announced));
    });
    listener.Start();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    await using var services = _services(new StreamIntegrityOptions(), new IntegrityWireTransport(), _tracker(silent), metrics);
    var logger = new ListLogger();
    var step = new OriginPositionFillStep(logger);

    _ = await step.FillAsync(services, CancellationToken.None);
    // The gauge as the first cycle read it: that cycle's re-ask then records the announcing origin's stream lost, since it
    // holds no child to ask, so the next cycle no longer counts it.
    listener.RecordObservableInstruments();
    _ = await step.FillAsync(services, CancellationToken.None);

    var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("never announced", StringComparison.Ordinal)).ToList();
    await Assert.That(warnings.Count).IsEqualTo(1).Because("one warning per origin, not one per cycle");
    await Assert.That(warnings[0].Message).Contains("silent-svc")
      .Because("the young origin's rows are 2 days old, under the age; the announcing one is asked, so neither is named");
    await Assert.That(warnings[0].Message).Contains("2 ");
    await Assert.That(gauge).Contains((2L, silent.ToString(), "false"));
    await Assert.That(gauge).Contains((1L, announcing.ToString(), "true"));
  }

  // The placed-child ask fails as a statement past the command timeout does: every call, whatever it is given.
  private static Task _failThePlacedChildAskAsync(NpgsqlConnection conn) => _execWithAsync(conn, """
    SELECT drop_all_overloads('wh_placed_child_reask_ask');
    CREATE FUNCTION wh_placed_child_reask_ask(p_batch INTEGER, p_recheck INTERVAL, p_now TIMESTAMPTZ, p_max_asks INTEGER DEFAULT 3,
        p_max_read INTEGER DEFAULT 2000, p_request_id UUID DEFAULT NULL)
      RETURNS TABLE(origin_service_id UUID, event_ids UUID[]) AS $$
      BEGIN
        RAISE EXCEPTION 'the placed-child ask ran past its command timeout';
      END
      $$ LANGUAGE plpgsql;
    """);

  private static IntegrityGapTracker _tracker(Guid origin) {
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _t0, "origin.requests");
    return tracker;
  }

  // Two composite children held placed from `origin` in one stream with no origin id or version, recorded as a settled
  // identity difference.
  private static async Task<(Guid First, Guid Second)> _identityStreamAsync(NpgsqlConnection conn, Guid origin) {
    var composite = TrackedGuid.New().Value;
    var first = await _seedAtAsync(conn, CompositeChildIdentity.ForChild(composite, 0, "a"), origin, 41, TYPE);
    var second = await _seedAtAsync(conn, CompositeChildIdentity.ForChild(composite, 1, "b"), origin, 42, TYPE);
    await _execWithAsync(conn, "UPDATE wh_event_store SET stream_id = @s, aggregate_id = @s, version = 2 WHERE event_id = @b", ("s", first), ("b", second));
    // EventFlags.NoRebroadcast: composite fan-out stamps every child it expands.
    await _execWithAsync(conn, "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 4 WHERE event_id = ANY(@ids)", ("ids", new[] { first, second }));
    await _execWithAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, is_deficit, deficit_events, given_up_rearms,
        window_from, window_until, unhealable_at, lost_at, lost_reason)
      VALUES (@o, '', @t, @s, 1, 2, 3, 4, NOW(), 0, NOW(), NOW(), false, 0, 0, 20, 30, NOW(), NOW(), 'identity_unresolved')
      """, ("o", origin), ("t", TYPE), ("s", first));
    await _execWithAsync(conn, "SELECT wh_record_origin_answers_ids(@o, NOW(), ARRAY[]::uuid[])", ("o", origin));
    return (first, second);
  }
}
