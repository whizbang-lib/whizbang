// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3086 (owner's decision): an origin that answers unknown for nearly everything (its share of unknown answers at or above
/// <c>UnknownHeavyRatio</c>, default 90%, over at least <c>UnknownHeavyMinAnswers</c>, default 1,000) is not caught up
/// with: its asks keep to the ordinary per-cycle budget, one alert names it, and its events are not escalated one by one.
/// The throttle clears on its own once the share falls below the threshold.
/// </summary>
public partial class OriginPositionFillSqlTests {
  [Test]
  public async Task CatchUp_AnOriginThatAnswersUnknownForNearlyEverything_DropsToTheOrdinaryRateAndIsReportedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var i = 0; i < 12; i++) {
      _ = await _seedAsync(conn, origin, null, minutesAgo: 60 - i);
    }
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "rewritten-svc", _t0, "rewritten.requests");
    var options = new StreamIntegrityOptions {
      OriginPositionFill = {
        BatchSize = 1,
        MaxBatchesPerCycle = 2,
        CatchUpBacklog = 1,
        CatchUpMaxBatchesPerCycle = 6,
        UnknownHeavyRatio = 0.9,
        UnknownHeavyMinAnswers = 10,
      },
    };
    await using var services = _services(options, transport, tracker, metrics: null);
    var logger = new ListLogger();
    await _answersAsync(origin, answered: 10, unknown: 10, options);

    var first = await new OriginPositionFillStep(logger).FillAsync(services, CancellationToken.None);
    var second = await new OriginPositionFillStep(logger).FillAsync(services, CancellationToken.None);

    await Assert.That((first.Batches, second.Batches)).IsEqualTo((2, 2))
      .Because("an origin answering unknown for nearly everything keeps to the ordinary budget, whatever its backlog");
    var alerts = logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("nearly everything", StringComparison.Ordinal)).ToList();
    await Assert.That(alerts.Count).IsEqualTo(1).Because("one alert names the origin, not one per cycle");
    await Assert.That(alerts[0].Message).Contains(origin.ToString()).And.Contains("rewritten-svc").And.Contains("10 of 10");
    await Assert.That(logger.Entries.Any(e => e.Message.Contains("catching up", StringComparison.Ordinal))).IsFalse();

    // Its answers turn: the share falls below the threshold, and the catch-up resumes on its own.
    await _answersAsync(origin, answered: 30, unknown: 0, options);
    var third = await new OriginPositionFillStep(logger).FillAsync(services, CancellationToken.None);

    await Assert.That(third.Batches).IsEqualTo(6).Because("below the threshold the backlog is caught up with again");
  }

  /// <summary>
  /// Another origin's backlog still catches up; the origin that answers unknown for nearly everything keeps to the
  /// ordinary budget within that cycle: its asks past it are not sent. An origin judged so that this service no longer
  /// tracks is named by its id.
  /// </summary>
  [Test]
  public async Task CatchUp_OfAnotherOrigin_SendsTheUnanswerableOriginNoMoreThanTheOrdinaryBudgetAsync() {
    await using var conn = await _openAsync();
    var (unanswerable, answerable, untracked) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    for (var i = 0; i < 6; i++) {
      _ = await _seedAsync(conn, unanswerable, null, minutesAgo: 60 - i);
      _ = await _seedAsync(conn, answerable, null, minutesAgo: 60 - i);
    }
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(unanswerable, "rewritten-svc", _t0, "rewritten.requests");
    tracker.RecordCheckpoint(answerable, "steady-svc", _t0, "steady.requests");
    var options = new StreamIntegrityOptions {
      OriginPositionFill = {
        BatchSize = 1,
        MaxBatchesPerCycle = 2,
        CatchUpBacklog = 1,
        CatchUpMaxBatchesPerCycle = 8,
        UnknownHeavyRatio = 0.9,
        UnknownHeavyMinAnswers = 10,
      },
    };
    await using var services = _services(options, transport, tracker, metrics: null);
    var logger = new ListLogger();
    await _answersAsync(unanswerable, answered: 10, unknown: 10, options);
    await _answersAsync(untracked, answered: 10, unknown: 10, options);

    var cycle = await new OriginPositionFillStep(logger).FillAsync(services, CancellationToken.None);

    var requests = transport.Published.Where(p => p.EnvelopeType?.Contains(nameof(RequestOriginPositions), StringComparison.Ordinal) == true).ToList();
    var toUnanswerable = requests.Count(p => p.Destination.Address == "rewritten.requests");
    await Assert.That(cycle.Batches).IsGreaterThan(4).Because("precondition: the other origin's backlog catches up");
    await Assert.That(toUnanswerable).IsEqualTo(2)
      .Because($"the unanswerable origin is sent the ordinary two requests, no more ({cycle.Batches} batches, {requests.Count} sent)");
    await Assert.That(requests.Count).IsLessThan(cycle.Batches).Because("its asks past the ordinary budget were not sent");
    await Assert.That(logger.Entries.Count(e => e.Message.Contains("nearly everything", StringComparison.Ordinal)
      && e.Message.Contains($"'{untracked}' ({untracked})", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("an origin this service no longer tracks is named by its id");
  }

  /// <summary>
  /// The share is read over a recent sample: counts past four times the minimum halve, so an origin that answered unknown
  /// for a long time and then turned is judged on what it answers now. Below the minimum nothing is judged.
  /// </summary>
  [Test]
  public async Task UnknownShare_IsJudgedOnlyPastTheMinimum_AndOverARecentSampleAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var options = new StreamIntegrityOptions { OriginPositionFill = { UnknownHeavyRatio = 0.9, UnknownHeavyMinAnswers = 10 } };

    await Assert.That(await _answersAsync(origin, answered: 9, unknown: 9, options)).IsFalse()
      .Because("nine answers are fewer than the minimum: nothing is judged yet");
    await Assert.That(await _answersAsync(origin, answered: 1, unknown: 1, options)).IsTrue();
    await Assert.That(await _answersAsync(origin, answered: 40, unknown: 40, options)).IsTrue();
    await Assert.That(await _statsAsync(conn, origin))
      .IsEqualTo("25/25").Because("fifty answers pass four times the minimum, so the sample halves");
    await Assert.That(await _answersAsync(origin, answered: 25, unknown: 0, options)).IsFalse()
      .Because("half of the recent sample unknown is under the threshold: the origin is no longer judged unanswerable");
  }

  /// <summary>
  /// #3201: when an origin answers unknown for nearly everything (<c>UnknownHeavy</c>) and hits its ordinary per-cycle
  /// budget while another origin's backlog increases the loop budget, any already-known-unknown event that was not
  /// sent over the wire must NOT have its <c>wh_origin_position_unknown.recorded_at</c> bumped as if it had been asked,
  /// otherwise its recheck backoff is silently pushed out by days without ever being asked.
  /// </summary>
  [Test]
  public async Task CatchUp_AnUnanswerableOriginOverOrdinaryBudget_DoesNotBumpUnknownRecheckWithoutSendingAsync() {
    await using var conn = await _openAsync();
    var (unanswerable, answerable) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var oldAskTime = _t0 - TimeSpan.FromDays(2);
    var unanswerableIds = new List<Guid>();
    for (var i = 0; i < 4; i++) {
      var id = await _seedAsync(conn, unanswerable, null, minutesAgo: 120 - i);
      unanswerableIds.Add(id);
      await using var unk = new NpgsqlCommand(
        "INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers) VALUES (@e, @o, @r, 1)", conn);
      unk.Parameters.AddWithValue("e", id);
      unk.Parameters.AddWithValue("o", unanswerable);
      unk.Parameters.AddWithValue("r", oldAskTime);
      _ = await unk.ExecuteNonQueryAsync();
      _ = await _seedAsync(conn, answerable, null, minutesAgo: 120 - i);
    }

    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(unanswerable, "rewritten-svc", _t0, "rewritten.requests");
    tracker.RecordCheckpoint(answerable, "steady-svc", _t0, "steady.requests");
    var options = new StreamIntegrityOptions {
      OriginPositionFill = {
        BatchSize = 1,
        MaxBatchesPerCycle = 1,
        CatchUpBacklog = 1,
        CatchUpMaxBatchesPerCycle = 8,
        UnknownHeavyRatio = 0.9,
        UnknownHeavyMinAnswers = 10,
        UnknownRecheckAfter = TimeSpan.FromDays(1),
      },
    };
    await using var services = _services(options, transport, tracker, metrics: null);
    _ = await _answersAsync(unanswerable, answered: 10, unknown: 10, options);

    _ = await new OriginPositionFillStep(new ListLogger()).FillAsync(services, CancellationToken.None);

    var askedForUnanswerable = transport.Published
      .Where(p => p.Destination.Address == "rewritten.requests")
      .ToList();
    await Assert.That(askedForUnanswerable.Count).IsEqualTo(1).Because("ordinary budget is 1 batch");

    await using var check = new NpgsqlCommand(
      "SELECT count(*) FROM wh_origin_position_unknown WHERE origin_service_id = @o AND recorded_at = @old", conn);
    check.Parameters.AddWithValue("o", unanswerable);
    check.Parameters.AddWithValue("old", oldAskTime);
    var untouched = (long)(await check.ExecuteScalarAsync())!;
    await Assert.That(untouched).IsEqualTo(3L)
      .Because("the 3 batches over the ordinary budget were not sent over the wire, so their unknown recheck timestamps must stay untouched (#3201)");
  }

  private Task<bool> _answersAsync(Guid origin, int answered, int unknown, StreamIntegrityOptions options) {
    return new OriginPositionStore(_connection()).RecordAnswersAsync(origin, answered, unknown,
      // The fill step's own clock (the services' FakeTimeProvider), so the sample and the step read one time.
      options.OriginPositionFill.UnknownHeavyMinAnswers, options.OriginPositionFill.UnknownHeavyRatio,
      new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero),
      CancellationToken.None);
  }

  private static async Task<string> _statsAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = new NpgsqlCommand(
      "SELECT answered || '/' || unknown FROM wh_origin_position_answer_stats WHERE origin_service_id = @o", conn);
    cmd.Parameters.AddWithValue("o", origin);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
