// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3076: an unknown answer about a composite child from an origin release that could not place composite children (one
/// that answers without stream versions, before #2994) is no evidence that the child cannot be placed, only that the
/// origin could not yet try. Such answers are kept apart (<c>unable_answers</c>) and do not count toward the unknown-answer
/// bound or its backoff (#3015): the child is asked again at the recheck interval, and as soon as the origin answers as a
/// release that can place it (it is recorded in <c>wh_origin_answers_ids</c>), its children answered that way are asked
/// again at once, under the ask's per-cycle budget. Unknowns the new release gives itself count and back off as before.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class OriginPositionUnknownSqlTests : EFCoreTestBase {
  private const string ESCALATION = "until an operator excludes them";
  private const string UPGRADE = "1314_AnUnknownAnswerFromAReleaseThatCouldNotPlaceChildrenDoesNotCount";

  /// <summary>
  /// A consumer holds a composite child its origin answers unknown. For three days the origin runs a release that cannot
  /// place children; on day 4 it is upgraded. Counted, the three old answers would have reached the bound and put the child
  /// on the backoff (asked again on day 5, escalated on day 3). Not counted, the child is asked on day 4, the upgraded
  /// origin's three answers then reach the bound, and it is escalated once, by the third of them.
  /// </summary>
  [Test]
  public async Task AnUnknownAnsweredByAReleaseThatCouldNotPlaceChildren_IsAskedAgainNow_UnderTheCycleBudgetAsync() {
    await using var pair = await _pairAsync("unknown-from-an-unable-release");
    var h = pair.Harness;
    var child = await _heldCompositeChildAsync(h);
    h.OriginRelease = TwoServiceRelease.BeforeTheRound;

    var askedOn = new List<int>();
    for (var day = 1; day <= 12; day++) {
      if (day == 4) {
        h.OriginRelease = TwoServiceRelease.Current;
      }
      await _cycleAsync(pair, day, child, askedOn);
    }

    await Assert.That(askedOn).IsEquivalentTo([1, 2, 3, 4, 5, 6, 8, 12], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the three answers the earlier release gave do not count: the child is asked on day 4 at once, and the upgraded "
               + $"origin's own three answers (days 4 to 6) start the backoff; asked on days {string.Join(", ", askedOn)}");
    var escalations = _escalations(pair);
    await Assert.That(escalations).IsEquivalentTo([6])
      .Because($"the third answer that counts escalates it, once; escalated in cycles {string.Join(", ", escalations)}");
    await Assert.That(await _unknownAsync(h, child)).IsEqualTo((5L, 3L))
      .Because("the store keeps both counts: five answers that count, three from the release that could not place children");
  }

  /// <summary>An upgraded origin's own unknown answers about a composite child count and back off as #3015's do.</summary>
  [Test]
  public async Task AnUnknownTheNewReleaseGivesItself_BacksOffNormallyAsync() {
    await using var pair = await _pairAsync("unknown-from-the-new-release");
    var h = pair.Harness;
    var child = await _heldCompositeChildAsync(h);

    var askedOn = new List<int>();
    for (var day = 1; day <= 18; day++) {
      await _cycleAsync(pair, day, child, askedOn);
    }

    await Assert.That(askedOn).IsEquivalentTo([1, 2, 3, 5, 9, 17], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because($"answers from a release that can place children count from the first; asked on days {string.Join(", ", askedOn)}");
    await Assert.That(_escalations(pair)).IsEquivalentTo([3]);
    await Assert.That(await _unknownAsync(h, child)).IsEqualTo((6L, 0L));
  }

  /// <summary>
  /// An earlier release's unknown answer about an event that is no composite child is evidence as before: it counts, and
  /// backs off. Its answer of a position it holds is filled as before.
  /// </summary>
  [Test]
  public async Task AnUnknownFromAnEarlierRelease_AboutAnEventThatIsNoCompositeChild_CountsAsBeforeAsync() {
    await using var pair = await _pairAsync("unknown-not-a-child-from-an-earlier-release");
    var h = pair.Harness;
    h.OriginRelease = TwoServiceRelease.BeforeTheRound;
    var stream = TrackedGuid.New().Value;
    var emitted = await h.EmitAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 1)), ConvergenceEmit.Of(stream, new EntryAppended(stream, 2)));
    _ = await h.DeliverAsync([emitted[0]], withSequence: false, withStreamVersion: true);
    await h.CheckpointAsync();
    pair.Clock.Advance(TimeSpan.FromDays(1));
    _ = await h.RunConsumerPositionFillAsync();
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_event_store WHERE event_id = @e AND origin_commit_sequence IS NOT NULL", ("e", emitted[0])))
      .IsEqualTo(1L).Because("precondition: the earlier release's answer of a position it holds is filled");
    var phantom = TrackedGuid.New().Value;
    _ = await h.DeliverUnderAsync(emitted[1], phantom, withSequence: false);
    await h.CheckpointAsync();

    var askedOn = new List<int>();
    for (var day = 1; day <= 10; day++) {
      await _cycleAsync(pair, day, phantom, askedOn);
    }

    await Assert.That(askedOn).IsEquivalentTo([1, 2, 3, 5, 9], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because($"an event that is no composite child is answered as any release answers it; asked on days {string.Join(", ", askedOn)}");
    await Assert.That(_escalations(pair)).IsEquivalentTo([3]);
    await Assert.That(await _unknownAsync(h, phantom)).IsEqualTo((5L, 0L));
  }

  /// <summary>
  /// #3086: a consumer holding forty events its origin never wrote under those ids (an origin that rewrote its ids in bulk).
  /// The first cycle catches up as usual; its answers are all unknown, so from then on the origin is judged to answer
  /// unknown for nearly everything: each cycle asks at most the ordinary budget, so no cycle resolves more than that, one
  /// alert names the origin, and its events are not escalated to an operator one by one.
  /// </summary>
  [Test]
  public async Task Resolution_IsBoundedPerCycleAsync() {
    await using var pair = await ConvergencePair.CreateAsync("unknown-for-nearly-everything", ConnectionString, DbContextOptions,
      [ConvergenceEmit.TypeOf<EntryAppended>()], o => {
        o.OriginPositionFill.BatchSize = 5;
        o.OriginPositionFill.MaxBatchesPerCycle = 1;
        o.OriginPositionFill.CatchUpBacklog = 10;
        o.OriginPositionFill.CatchUpMaxBatchesPerCycle = 10;
        o.OriginPositionFill.CatchUpTarget = TimeSpan.FromSeconds(1);
        o.OriginPositionFill.UnknownHeavyMinAnswers = 10;
      });
    var h = pair.Harness;
    var stream = TrackedGuid.New().Value;
    var emitted = await h.EmitAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 1)));
    var phantoms = new HashSet<Guid>();
    for (var i = 0; i < 40; i++) {
      var phantom = TrackedGuid.New().Value;
      _ = await h.DeliverUnderAsync(emitted[0], phantom, withSequence: false);
      _ = phantoms.Add(phantom);
    }
    await h.CheckpointAsync();

    var askedPerDay = new List<int>();
    for (var day = 1; day <= 5; day++) {
      pair.Clock.Advance(TimeSpan.FromDays(1));
      pair.Logs.Cycle = day;
      var before = h.PositionAsks().Count;
      _ = await h.RunConsumerPositionFillAsync();
      askedPerDay.Add(h.PositionAsks().Skip(before).SelectMany(a => a.EventIds).Count(phantoms.Contains));
    }

    await Assert.That(askedPerDay[0]).IsEqualTo(40).Because("precondition: before any answer, the backlog is caught up with");
    await Assert.That(askedPerDay.Skip(1).All(n => n <= 5)).IsTrue()
      .Because($"then each cycle asks, and so resolves, at most the ordinary budget; asked per day: {string.Join(", ", askedPerDay)}");
    await Assert.That(_escalations(pair)).IsEmpty().Because("its events are not escalated to an operator one by one");
    await Assert.That(pair.Logs.Entries.Count(e => e.Level >= LogLevel.Warning && e.Message.Contains("nearly everything", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("one alert names the origin");
  }

  /// <summary>
  /// The moment an origin is first recorded as one that answers ids, its children answered unknown only by its earlier
  /// release are due at once, inside the recheck interval, and a walk parked over them wakes: nobody waits a day for the
  /// first useful ask. A child it already answered as the new release keeps its wait.
  /// </summary>
  [Test]
  public async Task AnOriginFirstAnsweringAsANewRelease_MakesItsChildrenAnsweredByTheEarlierOneDueAtOnce_AndWakesItsWalkAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var origin = TrackedGuid.New().Value;
    var (unable, counted) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _execAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, unable_answers)
      VALUES (@u, @o, NOW() - INTERVAL '1 hour', 0, 2), (@c, @o, NOW() - INTERVAL '1 hour', 1, 0);
      INSERT INTO wh_origin_position_walk (origin_service_id, after_created_at, after_event_id, next_lap_at, updated_at,
                                           parked_lo, parked_hi, parked_count)
      VALUES (@o, NULL, NULL, NOW() + INTERVAL '2 days', NOW(), 1, 2, 3);
      """, ("u", unable), ("c", counted), ("o", origin));

    await _execAsync(conn, "SELECT wh_record_origin_answers_ids(@o, NOW(), ARRAY[]::uuid[])", ("o", origin));

    await Assert.That(await _flagAsync(conn, "SELECT recorded_at = '-infinity' FROM wh_origin_position_unknown WHERE event_id = @e", ("e", unable)))
      .IsTrue().Because("a child only the earlier release answered is due at once");
    await Assert.That(await _flagAsync(conn, "SELECT recorded_at > NOW() - INTERVAL '2 hours' FROM wh_origin_position_unknown WHERE event_id = @e", ("e", counted)))
      .IsTrue().Because("an answer that counts keeps its wait");
    await Assert.That(await _flagAsync(conn, "SELECT parked_count IS NULL AND next_lap_at IS NULL FROM wh_origin_position_walk WHERE origin_service_id = @o", ("o", origin)))
      .IsTrue().Because("the walk parked over the child wakes, so the child is asked in the next cycle");

    await _execAsync(conn, "UPDATE wh_origin_position_unknown SET recorded_at = NOW() WHERE event_id = @e", ("e", unable));
    await _execAsync(conn, "SELECT wh_record_origin_answers_ids(@o, NOW(), ARRAY[]::uuid[])", ("o", origin));
    await Assert.That(await _flagAsync(conn, "SELECT recorded_at = '-infinity' FROM wh_origin_position_unknown WHERE event_id = @e", ("e", unable)))
      .IsFalse().Because("only the first record of the origin makes them due: later answers find it recorded");
  }

  /// <summary>
  /// The upgrade, once: a composite child answered unknown before answers were told apart counts those answers as the
  /// earlier release's. Its escalation, made on answers that do not count, is withdrawn. A child of an origin already
  /// recorded as answering ids is due at once; one of an origin still on the earlier release waits its recheck interval.
  /// An event that is no composite child keeps its count.
  /// </summary>
  [Test]
  public async Task TheUpgrade_CountsTheAnswersRecordedBefore_AsTheEarlierReleasesForCompositeChildrenOnlyAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var (able, earlier) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var (ableChild, earlierChild, plain) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _holdAsync(conn, ableChild, able, flags: 4);
    await _holdAsync(conn, earlierChild, earlier, flags: 4);
    await _holdAsync(conn, plain, able, flags: 0);
    await _execAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES (@a, @able, NOW() - INTERVAL '1 hour', 3, NOW()), (@e, @earlier, NOW() - INTERVAL '1 hour', 3, NOW()),
             (@p, @able, NOW() - INTERVAL '1 hour', 3, NOW());
      INSERT INTO wh_origin_answers_ids (origin_service_id, recorded_at) VALUES (@able, NOW());
      DELETE FROM wh_settings WHERE setting_key = 'origin_position_unable_answers_backfilled';
      """, ("a", ableChild), ("e", earlierChild), ("p", plain), ("able", able), ("earlier", earlier));

    await _applyAsync(conn, $"Migrations.{UPGRADE}.sql");

    await Assert.That(await _rowAsync(conn, ableChild)).IsEqualTo("0|3|f|t");
    await Assert.That(await _rowAsync(conn, earlierChild)).IsEqualTo("0|3|f|f");
    await Assert.That(await _rowAsync(conn, plain)).IsEqualTo("3|0|t|f").Because("an event that is no composite child keeps its count");
    await _execAsync(conn, "UPDATE wh_origin_position_unknown SET answers = 1 WHERE event_id = @e", ("e", ableChild));
    await _applyAsync(conn, $"Migrations.{UPGRADE}.sql");
    await Assert.That(await _rowAsync(conn, ableChild)).StartsWith("1|").Because("once: a re-run of the file finds its marker");
  }

  // ===== helpers =====

  private async Task<ConvergencePair> _pairAsync(string name) =>
    await ConvergencePair.CreateAsync(name, ConnectionString, DbContextOptions, [ConvergenceEmit.TypeOf<EntryAppended>()]);

  /// <summary>A composite child the consumer holds without a position, under an id its origin never wrote.</summary>
  private static async Task<Guid> _heldCompositeChildAsync(TwoServiceHarness h) {
    var stream = TrackedGuid.New().Value;
    var emitted = await h.EmitAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 1)));
    var child = TrackedGuid.New().Value;
    _ = await h.DeliverUnderAsync(emitted[0], child, withSequence: false);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 4 WHERE event_id = @e", ("e", child));
    await h.CheckpointAsync();
    return child;
  }

  private static async Task _cycleAsync(ConvergencePair pair, int day, Guid child, List<int> askedOn) {
    var h = pair.Harness;
    pair.Clock.Advance(TimeSpan.FromDays(1));
    pair.Logs.Cycle = day;
    var before = h.PositionAsks().Count;
    _ = await h.RunConsumerPositionFillAsync();
    if (h.PositionAsks().Skip(before).Any(a => a.EventIds.Contains(child))) {
      askedOn.Add(day);
    }
  }

  private static List<int> _escalations(ConvergencePair pair) =>
    [.. pair.Logs.Entries.Where(e => e.Level >= LogLevel.Warning && e.Message.Contains(ESCALATION, StringComparison.Ordinal)).Select(e => e.Cycle)];

  private static async Task<(long Answers, long Unable)> _unknownAsync(TwoServiceHarness h, Guid child) =>
    (await TwoServiceHarness.CountAsync(h.Consumer, "SELECT answers FROM wh_origin_position_unknown WHERE event_id = @e", ("e", child)),
     await TwoServiceHarness.CountAsync(h.Consumer, "SELECT unable_answers FROM wh_origin_position_unknown WHERE event_id = @e", ("e", child)));

  private static Task _holdAsync(NpgsqlConnection conn, Guid id, Guid origin, int flags) => _execAsync(conn, """
    INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, created_at, flags,
                                origin_service_id)
    VALUES (@id, gen_random_uuid(), gen_random_uuid(), 'Agg', 'Contracts.Child, Contracts', NULL, 1, NOW(), @f, @o)
    """, ("id", id), ("f", flags), ("o", origin));

  private static async Task<string> _rowAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = new NpgsqlCommand("""
      SELECT answers || '|' || unable_answers || '|' || (escalated_at IS NOT NULL)::text::char || '|' || (recorded_at = '-infinity')::text::char
      FROM wh_origin_position_unknown WHERE event_id = @e
      """, conn);
    cmd.Parameters.AddWithValue("e", id);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _applyAsync(NpgsqlConnection conn, string resource) {
    var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      $"Whizbang.Data.Postgres.{resource}") ?? throw new InvalidOperationException($"{resource} is not embedded");
    using var reader = new StreamReader(stream);
    await _execAsync(conn, Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      // drained: run for its effect
    }
  }

  private static async Task<bool> _flagAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }
}
