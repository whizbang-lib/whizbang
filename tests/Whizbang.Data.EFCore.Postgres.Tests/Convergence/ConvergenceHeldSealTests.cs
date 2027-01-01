// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A seal stopping inside one of the origin's sealed epochs, held by events the consumer received without the origin's
/// position (#3169). While no answer reaches the consumer, the seal must stop before the first held event and never pass
/// it; once the held events are placed (the origin's answer fills their positions) or excluded (an operator takes them out
/// of integrity), the seal must reach the origin's sealable head within <see cref="CLEARS_WITHIN"/> cycle(s) of the cycle
/// that settles them.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public partial class ConvergenceHeldSealTests : EFCoreTestBase {
  private const long WIDTH = 10;

  /// <summary>
  /// N (#3169): the cycles after the one that settles its held events within which a seal held inside a sealed epoch
  /// clears. Measured at one for both settlements: a cycle runs its audit before its position fill and its exclusion step
  /// (<see cref="ConvergenceCycle.Steps"/>), so the cycle that settles the events audits the epoch as it was, and the next
  /// cycle's audit is the first to compare it settled.
  /// </summary>
  private const int CLEARS_WITHIN = 1;

  /// <summary>The cycles the position asks are lost for, so the seal stands held long enough to be seen standing.</summary>
  private const int HELD_FOR = 3;

  private const int ORIGIN_HEAD = 45;

  /// <summary>Where the held events sit: inside the origin's third epoch, [20, 30).</summary>
  private static readonly long[] _heldAt = [24, 27];

  [Test]
  [Arguments("placed")]
  [Arguments("excluded")]
  public async Task ASealHeldInsideASealedEpoch_ClearsWithinTheNamedCycles_OnceItsHeldEventsAreSettledAsync(string settledBy) {
    await using var pair = await _pairAsync(settledBy);
    var h = pair.Harness;
    var held = await _heldIdsAsync(h);
    var release = HELD_FOR + 1;
    // The origin answers no position ask until the release cycle, as an origin that does not answer for a while.
    h.Interceptor = hop => Task.FromResult(!(hop.Kind == nameof(RequestOriginPositions) && pair.Cycle < release));
    var log = new List<string>();
    long? settledIn = null;
    long? clearedIn = null;
    long sealable = 0;

    for (var cycle = 1; cycle <= release + CLEARS_WITHIN + 6 && clearedIn is null; cycle++) {
      if (settledBy == "excluded" && cycle == release) {
        await EraFixtures.ExcludeByOperatorAsync(h, held);
      }
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      var seal = await h.SealAsync();
      var stillHeld = await _stillHeldAsync(h, held);
      sealable = (await ConvergenceCensus.TakeAsync(pair)).SealableHead;
      log.Add($"cycle {cycle}: seal {seal}, sealable {sealable}, held {stillHeld}");
      if (cycle < release) {
        await Assert.That(seal).IsLessThanOrEqualTo(_heldAt[0])
          .Because($"the seal never passes an event held without its position\n{string.Join("\n", log)}");
      }
      if (cycle == HELD_FOR) {
        await Assert.That(seal).IsEqualTo((_heldAt[0] / WIDTH) * WIDTH)
          .Because("the premise: the seal stands at the start of the sealed epoch the held events lie inside, which no narrower "
            + $"window can compare (#2927)\n{string.Join("\n", log)}");
      }
      settledIn ??= stillHeld == 0 ? cycle : null;
      clearedIn ??= settledIn is not null && seal >= sealable ? cycle : null;
    }

    Console.WriteLine(string.Join("\n", log));
    await Assert.That(settledIn.HasValue).IsTrue().Because($"the held events are {settledBy}\n{string.Join("\n", log)}");
    await Assert.That(clearedIn.HasValue).IsTrue().Because($"the seal reaches the sealable head {sealable}\n{string.Join("\n", log)}");
    await Assert.That(clearedIn!.Value - settledIn!.Value).IsLessThanOrEqualTo(CLEARS_WITHIN)
      .Because($"the seal clears within {CLEARS_WITHIN} cycle(s) of the cycle in which its held events were {settledBy}\n{string.Join("\n", log)}");
    await Assert.That((await ConvergenceCensus.TakeAsync(pair)).BelowSeal).IsEmpty()
      .Because($"the cleared seal passes no difference\n{string.Join("\n", log)}");
  }

  /// <summary>
  /// The origin writes entries of five streams to position <see cref="ORIGIN_HEAD"/>; the consumer receives every one with
  /// its position and version, except the two at <see cref="_heldAt"/>, which it receives without a position.
  /// </summary>
  private async Task<ConvergencePair> _pairAsync(string settledBy) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("seal-held-inside-a-sealed-epoch-" + settledBy, ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    Guid[] streams = [.. Enumerable.Range(0, 5).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, ORIGIN_HEAD,
      n => ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)), emitted);
    var heldIds = new List<Guid>();
    foreach (var at in _heldAt) {
      heldIds.Add(await _atAsync(h, at));
    }
    _ = await h.DeliverInBatchesAsync([.. emitted.Except(heldIds)], withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, heldIds);
    return pair;
  }

  private static async Task<Guid> _atAsync(TwoServiceHarness h, long position) {
    await using var conn = await IntegrityServiceNode.OpenAsync(h.Origin);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_store WHERE commit_sequence = @p";
    cmd.Parameters.AddWithValue("p", position);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Guid[]> _heldIdsAsync(TwoServiceHarness h) {
    var ids = new Guid[_heldAt.Length];
    for (var i = 0; i < ids.Length; i++) {
      ids[i] = await _atAsync(h, _heldAt[i]);
    }
    return ids;
  }

  /// <summary>The held events the consumer still holds without a position and has not excluded.</summary>
  private static Task<long> _stillHeldAsync(TwoServiceHarness h, Guid[] held) => TwoServiceHarness.CountAsync(h.Consumer, """
    SELECT count(*) FROM wh_event_store e
    WHERE e.event_id = ANY(@ids) AND e.origin_commit_sequence IS NULL
      AND NOT EXISTS (SELECT 1 FROM wh_integrity_exclusions x WHERE x.event_id = e.event_id)
    """, ("ids", held));

  /// <summary>
  /// #3201 (deployed shape of Origin A): held events without the origin's position sit in TWO sealed epochs ([20, 30) and
  /// [40, 50) under width 10, mirroring [200000, 300000) and [400000, 500000)), with more than 3 held events per epoch
  /// (and over the 24-candidate cap in the large case), on streams the origin purged before keeping per-event positions.
  /// Once the origin has answered unknown to the bound (3 days), verified placement must still place them by digest-verified
  /// stream/chronological subset and advance the seal to the head; today it fails with subset-size-over-cap /
  /// candidates-over-cap and leaves the seal stuck at 20 forever.
  /// </summary>
  [Test]
  [Arguments(5)]
  [Arguments(15)]
  public async Task ASealHeldInsideASealedEpoch_WithHeldEventsSpreadAcrossEpochsAndOverSubsetCap_PlacesThemAndAdvancesTheSealAsync(
      int perEpochCount) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    await using var pair = await ConvergencePair.CreateAsync($"seal-held-multi-epoch-cap-{perEpochCount}", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var purgedStreamA = TrackedGuid.New().Value;
    var purgedStreamB = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var held = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));

    // Fill [0, 20) cleanly.
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    await EraFixtures.FillToAsync(h, 20, filler, delivered);

    // Put perEpochCount events of purgedStreamA inside sealed epoch [20, 30) (padded cleanly).
    for (var i = 0; i < perEpochCount; i++) {
      held.Add((await h.EmitAsync(ConvergenceEmit.Of(purgedStreamA, new ItemCompleted(purgedStreamA, i + 1))))[0]);
    }
    var headAfterA = await EraFixtures.OriginHeadAsync(h);
    var epochAfterA = ((headAfterA / WIDTH) + 2) * WIDTH; // skip at least one full epoch cleanly
    await EraFixtures.FillToAsync(h, epochAfterA, filler, delivered);

    // Put perEpochCount events of purgedStreamB inside a later sealed epoch [epochAfterA+1, ...).
    for (var i = 0; i < perEpochCount; i++) {
      held.Add((await h.EmitAsync(ConvergenceEmit.Of(purgedStreamB, new ItemCompleted(purgedStreamB, i + 1))))[0]);
    }
    var headAfterB = await EraFixtures.OriginHeadAsync(h);
    var endHead = (((headAfterB / WIDTH) + 2) * WIDTH) + 2;
    await EraFixtures.FillToAsync(h, endHead, filler, delivered);

    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, held);
    // Purge both held streams on the origin before per-event positions were kept (#2967 / #3071).
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, [purgedStreamA, purgedStreamB]);

    var log = new List<string>();
    // Advance cycles with 1-day steps so all held events reach UnknownAnswersBeforeResolution = 3 answers and can settle.
    for (var cycle = 1; cycle <= 12; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      log.Add($"cycle {cycle}: seal={await h.SealAsync()}");
      pair.Clock.Advance(TimeSpan.FromDays(1));
      var census = await ConvergenceCensus.TakeAsync(pair);
      var stillUnplaced = await TwoServiceHarness.CountAsync(h.Consumer, """
        SELECT count(*) FROM wh_event_store e
        WHERE e.event_id = ANY(@ids) AND e.origin_commit_sequence IS NULL
          AND NOT EXISTS (SELECT 1 FROM wh_verified_placements vp WHERE vp.event_id = e.event_id)
          AND NOT EXISTS (SELECT 1 FROM wh_integrity_exclusions x WHERE x.event_id = e.event_id)
        """, ("ids", held.ToArray()));
      if (census.Seal >= census.SealableHead && stillUnplaced == 0) {
        break;
      }
    }

    var finalCensus = await ConvergenceCensus.TakeAsync(pair);
    var remainingUnplaced = await TwoServiceHarness.CountAsync(h.Consumer, """
      SELECT count(*) FROM wh_event_store e
      WHERE e.event_id = ANY(@ids) AND e.origin_commit_sequence IS NULL
        AND NOT EXISTS (SELECT 1 FROM wh_verified_placements vp WHERE vp.event_id = e.event_id)
        AND NOT EXISTS (SELECT 1 FROM wh_integrity_exclusions x WHERE x.event_id = e.event_id)
      """, ("ids", held.ToArray()));
    var unfilled = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COALESCE(SUM(unfilled), 0)::bigint FROM wh_origin_positions_unfilled() WHERE origin_service_id = @o",
      ("o", h.OriginId));
    await Assert.That(remainingUnplaced).IsEqualTo(0L)
      .Because($"all {held.Count} held events across both sealed epochs must be placed by verification once unknown answers reach the bound (#3201)");
    await Assert.That(unfilled).IsEqualTo(0L)
      .Because("verified placement removes placed events from wh_origin_positions_unfilled()");
    await Assert.That(finalCensus.Seal).IsGreaterThanOrEqualTo(finalCensus.SealableHead)
      .Because($"seal must advance past both sealed epochs to {finalCensus.SealableHead} (stuck at {finalCensus.Seal})\n{string.Join("\n", log)}");
    await Assert.That(finalCensus.BelowSeal).IsEmpty();
  }

  /// <summary>
  /// #3201 &amp; #3164 (deployed shape of Origin B): a seal stands mid-epoch (16 inside [0, 50)), holding an unplaceable
  /// event without origin position inside [16, 50) that the origin never emitted. While stopped (both before and after
  /// UnknownAnswersBeforeResolution unknown answers), the integrity health report must report Healthy = false (never
  /// dropping the stop because an aligned window started at 0 below the seal of 16) and IntegrityHealthLog must emit a
  /// Warning; once an operator excludes the unresolved unknown event (#2818/#3184 style), the seal advances to head.
  /// </summary>
  [Test]
  public async Task ASealHeldInsideASealedEpoch_AtAMidEpochSeal_WithUnplaceableEvent_ReportsWarningHealth_AndClearsOnOperatorExclusionAsync() {
    const long EPOCH = 50;
    const long MID_SEAL = 16;
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    await using var pair = await ConvergencePair.CreateAsync("seal-held-mid-epoch-unplaceable", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)EPOCH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, EPOCH);

    Guid[] streams = [.. Enumerable.Range(0, 5).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, 65,
      n => ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)), emitted);
    // Withhold event at 25 so [0, 50) stays mismatched while orphanId is asked 3 times; block stream repair until cycle 6
    // so at25 is only repaired once the operator has seen and excluded orphanId.
    var at25 = await _atAsync(h, 25);
    _ = await h.DeliverInBatchesAsync([.. emitted.Where(id => id != at25)], withStreamVersion: true);

    // Consumer seal stood at mid-epoch 16 before [0, 50) sealed on the origin, and holds an unplaceable orphan event without position.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at)
      VALUES (@o, @s, @now)
      ON CONFLICT (origin_service_id) DO UPDATE SET sealed_through = EXCLUDED.sealed_through, updated_at = EXCLUDED.updated_at
      """,
      ("s", MID_SEAL), ("now", pair.Clock.GetUtcNow()), ("o", h.OriginId));
    var orphanId = (Guid)TrackedGuid.New();
    var orphanStream = TrackedGuid.New().Value;
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence, origin_stream_version)
      VALUES (@e, @s, @s, 'TestAgg', @ty, 'null'::jsonb, 1,
              nextval('wh_commit_seq'), 0, @ts, @o, NULL, NULL)
      """, ("e", orphanId), ("s", orphanStream), ("ty", ConvergenceEmit.TypeOf<EntryAppended>()),
      ("ts", pair.Clock.GetUtcNow() - TimeSpan.FromHours(2)), ("o", h.OriginId));
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@e, '{}'::jsonb, '{}'::jsonb)", ("e", orphanId));

    var warningLogs = new List<string>();
    var healthLog = new IntegrityHealthLog(Options.Create(new StreamIntegrityOptions()), new CapturingWarningLogger(warningLogs));

    h.Interceptor = hop => Task.FromResult(!(hop.Kind == nameof(RequestRedeliveryCommand) && pair.Cycle < 6));

    // Run cycles across 4 days so orphanId receives UnknownAnswersBeforeResolution = 3 unknown answers and escalates.
    for (var cycle = 1; cycle <= 5; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      var seal = await h.SealAsync();
      await Assert.That(seal).IsLessThanOrEqualTo(MID_SEAL).Because("seal must never pass an unplaced unexcluded event");
      pair.Clock.Advance(TimeSpan.FromDays(1));
    }

    var awaiting = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COALESCE(SUM(awaiting), 0)::bigint FROM wh_origin_positions_awaiting_operator() WHERE origin_service_id = @o",
      ("o", h.OriginId));
    await Assert.That(awaiting).IsGreaterThan(0L).Because("unplaceable held event answered unknown 3 times must escalate to awaiting_operator");

    await using var conn = await IntegrityServiceNode.OpenAsync(h.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT healthy, reason, stop_reason, awaiting_operator, unplaced_held_events, sealed_through FROM wh_integrity_health_report(@m, 100) WHERE origin_service_id = @o";
    cmd.Parameters.AddWithValue("m", h.Options.MaxRepairAttemptsPerBucket);
    cmd.Parameters.AddWithValue("o", h.OriginId);
    await using var reader = await cmd.ExecuteReaderAsync();
    await Assert.That(await reader.ReadAsync()).IsTrue();
    var reportHealthy = reader.GetBoolean(0);
    var reportReason = reader.IsDBNull(1) ? null : reader.GetString(1);
    var reportStop = reader.IsDBNull(2) ? null : reader.GetString(2);
    var reportAwaiting = reader.GetInt64(3);
    var reportUnplaced = reader.GetInt64(4);
    var reportSeal = reader.IsDBNull(5) ? null : (long?)reader.GetInt64(5);
    await reader.CloseAsync();

    await Assert.That(reportHealthy).IsFalse().Because("stuck mid-epoch seal with unplaceable held events must report Healthy = false (#3164, #3201)");
    await Assert.That(reportReason).IsNotNull();
    await Assert.That(reportAwaiting).IsGreaterThan(0L);
    await Assert.That(reportUnplaced).IsGreaterThan(0L);

    healthLog.Observe(new IntegrityHealthReport {
      Reported = true,
      Pairs = [
        new IntegrityPairReport(h.OriginId, TwoServiceHarness.ORIGIN_NAME) {
          SealedThrough = reportSeal,
          StopReason = reportStop,
          AwaitingOperator = reportAwaiting,
          UnplacedHeldEvents = reportUnplaced,
        },
      ],
    }, pair.Clock.GetUtcNow());
    await Assert.That(warningLogs.Count).IsGreaterThan(0)
      .Because("IntegrityHealthLog must log Warning for the unhealthy held pair instead of silent healthy/Info (#3164, #3201)");

    // Operator clears the unplaceable event via the UnknownAnswers selection, and the seal advances cleanly to head.
    var exclusions = new PostgresIntegrityExclusions(
      new PostgresArchiveConnection(async ct => await IntegrityServiceNode.OpenAsync(h.Consumer), "public"),
      h.Options, pair.Clock, TwoServiceHarness.CONSUMER_NAME, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    _ = await exclusions.ExcludeAsync(new IntegrityExclusionRequest {
      Selection = new IntegrityExclusionSelection { OriginServiceId = h.OriginId, Unresolved = IntegrityUnresolvedKinds.UnknownAnswers },
      Reason = "operator cleared unplaceable held event (#3201)",
      RequestedBy = "operator-a",
    });

    for (var cycle = 6; cycle <= 9; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
    }
    var finalCensus = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(finalCensus.Seal).IsGreaterThanOrEqualTo(finalCensus.SealableHead);
  }

  /// <summary>
  /// #3201 (Origin B): when a consumer's seal stands mid-epoch (16 inside [0, 50)), the origin aligns its window to
  /// [0, 50). If that window matches only with unplaced held events that cannot yet be placed (<c>u.answers &lt; 3</c>),
  /// <c>wh_integrity_record_seal_stop</c> must record <c>stop_from &gt;= seal</c> (16, not 0) so
  /// <c>wh_integrity_health_report</c> never hides the stop below the seal.
  /// </summary>
  [Test]
  public async Task ASealHeldInsideASealedEpoch_AtAMidEpochSeal_RecordsStopFromAtLeastTheSeal_WhenHeldEventsBlockAlignedWindowAsync() {
    const long EPOCH = 50;
    const long MID_SEAL = 16;
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    await using var pair = await ConvergencePair.CreateAsync("seal-held-mid-epoch-stop-from", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)EPOCH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, EPOCH);

    Guid[] streams = [.. Enumerable.Range(0, 5).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, 65,
      n => ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)), emitted);
    var at25 = await _atAsync(h, 25);
    _ = await h.DeliverInBatchesAsync([.. emitted.Where(id => id != at25)], withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, [at25]);

    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at)
      VALUES (@o, @s, @now)
      ON CONFLICT (origin_service_id) DO UPDATE SET sealed_through = EXCLUDED.sealed_through, updated_at = EXCLUDED.updated_at
      """,
      ("s", MID_SEAL), ("now", pair.Clock.GetUtcNow()), ("o", h.OriginId));

    // Block position asks so at25 remains unpositioned (u.answers = 0) during cycle 1.
    h.Interceptor = hop => Task.FromResult(hop.Kind != nameof(RequestOriginPositions));
    _ = await ConvergenceRunner.CycleAsync(pair, 1);

    await using var conn = await IntegrityServiceNode.OpenAsync(h.Consumer);
    await using var stopCmd = conn.CreateCommand();
    stopCmd.CommandText = "SELECT reason, stop_from FROM wh_integrity_seal_stops WHERE origin_service_id = @o";
    stopCmd.Parameters.AddWithValue("o", h.OriginId);
    await using var stopReader = await stopCmd.ExecuteReaderAsync();
    await Assert.That(await stopReader.ReadAsync()).IsTrue();
    var stopReason = stopReader.GetString(0);
    var stopFrom = stopReader.GetInt64(1);
    await stopReader.CloseAsync();
    await Assert.That(stopFrom).IsGreaterThanOrEqualTo(MID_SEAL)
      .Because($"stop '{stopReason}' at mid-epoch seal {MID_SEAL} must record stop_from >= seal so wh_integrity_health_report does not hide it (#3201)");

    await using var reportCmd = conn.CreateCommand();
    reportCmd.CommandText = "SELECT healthy, reason, stop_reason FROM wh_integrity_health_report(@m, 100) WHERE origin_service_id = @o";
    reportCmd.Parameters.AddWithValue("m", h.Options.MaxRepairAttemptsPerBucket);
    reportCmd.Parameters.AddWithValue("o", h.OriginId);
    await using var reportReader = await reportCmd.ExecuteReaderAsync();
    await Assert.That(await reportReader.ReadAsync()).IsTrue();
    await Assert.That(reportReader.GetBoolean(0)).IsFalse();
    await Assert.That(reportReader.GetString(1)).IsNotNull();
    await Assert.That(reportReader.GetString(2)).IsNotNull();
  }

  private sealed class CapturingWarningLogger(List<string> warnings) : ILogger<IntegrityHealthLog> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (logLevel >= LogLevel.Warning) {
        warnings.Add(formatter(state, exception));
      }
    }
  }
}
