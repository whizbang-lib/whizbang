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
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3266: a consumer that holds more of a bucket in a sealed epoch than the origin folded holds positioned events the origin
/// may have lost. The audit records the bucket's events in the epoch to ask about (bounded per bucket, once while the
/// bucket's counts hold); the position fill asks the origin about them by id although they are positioned; an event the
/// origin answers it does not hold, from a release that can say so, is recorded lost and counted per origin as the health
/// fact <c>origin_lost_positioned_events</c> while its epoch stands below the seal. Nothing is excluded: an operator
/// excludes them through the reversible exclusion path, after which the fact falls back to zero.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1578_ASurplusInASealedEpochIsAskedAboutAndWhatTheOriginLostIsReported.sql</code-under-test>
public partial class OriginPositionFillSqlTests {
  private const string LOST_FACT = "origin_lost_positioned_events";
  private static readonly long[] _threePositions = [21, 22, 23];
  private static readonly string[] _noTenant = [""];
  private static readonly string[] _surplusType = [TYPE];
  private static readonly DateTimeOffset _surplusNow = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Surplus_AnEpochsSurplus_RecordsEachOfTheBucketsEventsToAsk_OnceWhileItsCountsHoldAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var a = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    var b = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    var c = await _seedAsync(conn, origin, 27, minutesAgo: 60);
    _ = await _seedAsync(conn, origin, 22, minutesAgo: 60, type: OTHER_TYPE);
    _ = await _seedAsync(conn, origin, 31, minutesAgo: 60);
    _ = await _seedAsync(conn, origin, 25, minutesAgo: 60, flags: 256);
    _ = await _seedAsync(conn, origin, null, minutesAgo: 60);

    var first = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 3, maxEvents: 100);
    var checks = await _checksAsync(conn, origin);
    var again = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 3, maxEvents: 100);
    var wide = await _recordSurplusAsync(conn, origin, 20, 40, originCount: 1, heldCount: 3, maxEvents: 100);
    var even = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 3, heldCount: 3, maxEvents: 100);
    var notInEvents = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 3, heldCount: 4, maxEvents: 100);

    await Assert.That(first).IsEqualTo(("asked", 3))
      .Because("the bucket's positioned events in the epoch that the fold counts, none of another type, epoch, an excluded or "
               + "an unpositioned one, are recorded to ask the origin about");
    await Assert.That(checks).IsEquivalentTo([$"{a}|2", $"{b}|2", $"{c}|2"]);
    await Assert.That(again).IsEqualTo(("unchanged", 0)).Because("a bucket whose counts hold is not read again");
    await Assert.That(wide).IsEqualTo(("not-one-epoch", 0)).Because("only a window that is one sealed epoch is a surplus to ask about");
    await Assert.That(even).IsEqualTo(("no-surplus", 0));
    await Assert.That(notInEvents).IsEqualTo(("not-positioned", 0))
      .Because("three positioned events against the origin's three: the surplus is in no positioned event (a removal booked "
               + "here), so asking the origin about its events would settle nothing");
  }

  [Test]
  public async Task Surplus_ABucketHoldingMoreThanTheBound_RecordsNothing_AndSaysSoAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    foreach (var position in _threePositions) {
      _ = await _seedAsync(conn, origin, position, minutesAgo: 60);
    }

    var result = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 3, maxEvents: 2);

    await Assert.That(result).IsEqualTo(("over-bound", 0))
      .Because("the bucket holds more events in the epoch than one audit asks about; none is recorded");
    await Assert.That(await _checksAsync(conn, origin)).IsEmpty();
  }

  [Test]
  public async Task Surplus_TheOriginsAnswers_ReportWhatItLost_AsAHealthFact_UntilAnOperatorExcludesItOrTheSealPassesAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var held = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    var found = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    var lost = await _seedAsync(conn, origin, 27, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 3, maxEvents: 100);

    var firstAsk = await _askSurplusAsync(conn, _surplusNow);
    var notAgain = await _askSurplusAsync(conn, _surplusNow.AddHours(1));
    var recorded = await _answerSurplusAsync(conn, origin, [held], [found, lost], _surplusNow);
    var factAfterAnswer = await _factOfAsync(conn, origin);
    var askedAgain = await _askSurplusAsync(conn, _surplusNow.AddDays(2));
    _ = await _answerSurplusAsync(conn, origin, [found], [], _surplusNow.AddDays(2));
    var factAfterFound = await _factOfAsync(conn, origin);
    await _execWithAsync(conn, "UPDATE wh_event_store SET flags = 256 WHERE event_id = @id", ("id", lost));
    _ = await _askSurplusAsync(conn, _surplusNow.AddDays(4));
    var factAfterExclusion = await _factOfAsync(conn, origin);

    await Assert.That(firstAsk.Origin).IsEqualTo(origin);
    await Assert.That(firstAsk.Ids).IsEquivalentTo([held, found, lost]);
    await Assert.That(notAgain.Ids).IsEmpty().Because("an asked check waits the recheck interval for its answer");
    await Assert.That(recorded).IsEqualTo(2);
    await Assert.That(factAfterAnswer).IsEqualTo(2L)
      .Because("the events the origin answered it does not hold are counted for the operator, per origin");
    await Assert.That(askedAgain.Ids).IsEquivalentTo([found, lost])
      .Because("the origin may yet find what it lost (an archive indexed later); one it holds is never asked again");
    await Assert.That(factAfterFound).IsEqualTo(1L).Because("an event the origin then holds is no longer lost");
    await Assert.That(factAfterExclusion).IsEqualTo(0L)
      .Because("an operator's exclusion settles it, and nothing is excluded but by the operator");

    // The seal passing the epoch settles it too.
    var later = await _seedAsync(conn, origin, 28, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 4, maxEvents: 100);
    _ = await _answerSurplusAsync(conn, origin, [], [later], _surplusNow.AddDays(4));
    var factBeforeSeal = await _factOfAsync(conn, origin);
    await _execWithAsync(conn, "UPDATE wh_integrity_seals SET sealed_through = 30 WHERE origin_service_id = @o", ("o", origin));
    _ = await _askSurplusAsync(conn, _surplusNow.AddDays(6));

    await Assert.That(factBeforeSeal).IsEqualTo(1L);
    await Assert.That(await _factOfAsync(conn, origin)).IsEqualTo(0L);
    await Assert.That(await _checksAsync(conn, origin)).IsEmpty().Because("the epoch is below the seal: nothing is left to ask");
  }

  [Test]
  public async Task Fill_AnAnswerFromAnOriginThatCanSay_RecordsTheSurplusEventsItDoesNotHoldAsLost_AndChangesNothingElseAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var held = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    var lost = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 2, maxEvents: 100);

    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics: null);
    var logger = new AnswerLogger();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);

    await receptor.HandleAsync(new OriginPositionsAnswer { OriginServiceId = origin, OriginServiceName = "origin-svc", Unknown = [held, lost] });
    var factFromAnEarlierRelease = await _factOfAsync(conn, origin);
    var warnedFromAnEarlierRelease = logger.Entries.Count(e => e.Level == LogLevel.Warning);
    await receptor.HandleAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      IntegrityLevel = Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS,
      Positions = [new OriginPosition(held, 21)],
      Unknown = [lost],
    });

    await Assert.That(warnedFromAnEarlierRelease).IsEqualTo(0);
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning
        && e.Message.Contains("1 event(s) this service holds at positions inside a sealed epoch", StringComparison.Ordinal)
        && e.Message.Contains("reversible exclusion path", StringComparison.Ordinal)))
      .IsTrue().Because("the loss is named for an operator, with the remedy, by the answer that recorded it");
    await Assert.That(factFromAnEarlierRelease ?? 0L).IsEqualTo(0L)
      .Because("an origin below the level that names composite children cannot say it does not hold an event: no evidence");
    await Assert.That(await _factOfAsync(conn, origin)).IsEqualTo(1L);
    await Assert.That(await _checksAsync(conn, origin, answered: true)).IsEquivalentTo([$"{held}|1", $"{lost}|2"]);
    await Assert.That(await _scalarLongAsync(conn,
        $"SELECT count(*) FROM wh_event_store WHERE event_id IN ('{held}', '{lost}') AND origin_commit_sequence IN (21, 24)"))
      .IsEqualTo(2L).Because("a positioned event keeps its position whatever the answer");
    await Assert.That(await _scalarLongAsync(conn, $"SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = '{lost}'"))
      .IsEqualTo(0L).Because("a positioned event is no held event waiting on a position: nothing escalates or excludes it");
  }

  [Test]
  public async Task Step_AsksTheOriginAboutASealedEpochsSurplus_AmongItsReasksAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var a = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    var b = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 2, maxEvents: 100);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    _ = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    await Assert.That(transport.Published.ConvertAll(p => _request(p).EventIds.Order().ToList()))
      .IsEquivalentTo([new[] { a, b }.Order().ToList()])
      .Because("the positioned events of a sealed epoch's surplus are asked of the origin by id, as a re-ask");
  }

  // ── fixture ──

  // An audited origin (a seal at 0 and a request address) with epochs ten positions wide.
  private static async Task<Guid> _surplusOriginAsync(NpgsqlConnection conn) {
    var origin = TrackedGuid.New().Value;
    await _execWithAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, 0, @now);
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', 'origin.requests', @now);
      """, ("o", origin), ("now", _surplusNow));
    return origin;
  }

  private static async Task<(string Outcome, int Recorded)> _recordSurplusAsync(NpgsqlConnection conn, Guid origin, long since, long until,
      int originCount, int heldCount, int maxEvents) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT outcome, recorded FROM wh_origin_surplus_record(@o, @since, @until, @te, @ty, @origin_counts, @held_counts, @max, @now)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue(nameof(since), since);
    cmd.Parameters.AddWithValue(nameof(until), until);
    cmd.Parameters.AddWithValue("te", _noTenant);
    cmd.Parameters.AddWithValue("ty", _surplusType);
    cmd.Parameters.AddWithValue("origin_counts", new[] { originCount });
    cmd.Parameters.AddWithValue("held_counts", new[] { heldCount });
    cmd.Parameters.AddWithValue("max", maxEvents);
    cmd.Parameters.AddWithValue("now", _surplusNow);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.GetString(0), reader.GetInt32(1));
  }

  private static async Task<(Guid? Origin, List<Guid> Ids)> _askSurplusAsync(NpgsqlConnection conn, DateTimeOffset now) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_service_id, event_ids FROM wh_origin_surplus_ask(500, INTERVAL '1 day', @now)";
    cmd.Parameters.AddWithValue(nameof(now), now);
    await using var reader = await cmd.ExecuteReaderAsync();
    return await reader.ReadAsync() ? (reader.GetGuid(0), [.. reader.GetFieldValue<Guid[]>(1).Order()]) : (null, []);
  }

  private static async Task<int> _answerSurplusAsync(NpgsqlConnection conn, Guid origin, Guid[] held, Guid[] lost, DateTimeOffset now) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_origin_surplus_answer(@o, @held, @lost, @now)";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue(nameof(held), held);
    cmd.Parameters.AddWithValue(nameof(lost), lost);
    cmd.Parameters.AddWithValue(nameof(now), now);
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  // The checks recorded for the origin: event|epoch, or event|answer once answered.
  private static async Task<List<string>> _checksAsync(NpgsqlConnection conn, Guid origin, bool answered = false) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = answered
      ? "SELECT event_id::text || '|' || answer FROM wh_origin_surplus_checks WHERE origin_service_id = @o AND answer IS NOT NULL"
      : "SELECT event_id::text || '|' || epoch_id FROM wh_origin_surplus_checks WHERE origin_service_id = @o";
    cmd.Parameters.AddWithValue("o", origin);
    List<string> rows = [];
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetString(0));
    }
    return rows;
  }

  private static async Task<long?> _factOfAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT value FROM wh_integrity_health_facts WHERE origin_service_id = @o AND fact = @f";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("f", LOST_FACT);
    return await cmd.ExecuteScalarAsync() is long value ? value : null;
  }

  private static async Task<long> _scalarLongAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }
}
