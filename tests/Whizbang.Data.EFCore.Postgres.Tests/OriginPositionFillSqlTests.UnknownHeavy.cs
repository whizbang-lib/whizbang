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

  private Task<bool> _answersAsync(Guid origin, int answered, int unknown, StreamIntegrityOptions options) {
    return new OriginPositionStore(_connection()).RecordAnswersAsync(origin, answered, unknown,
      options.OriginPositionFill.UnknownHeavyMinAnswers, options.OriginPositionFill.UnknownHeavyRatio, DateTimeOffset.UtcNow,
      CancellationToken.None);
  }

  private static async Task<string> _statsAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = new NpgsqlCommand(
      "SELECT answered || '/' || unknown FROM wh_origin_position_answer_stats WHERE origin_service_id = @o", conn);
    cmd.Parameters.AddWithValue("o", origin);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
