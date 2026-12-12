// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// An event the origin purged before the consumer received it (#3052): the origin wrote it, kept its position, and purged
/// its stream by its disposition; the consumer holds the stream's other events and never this one. Nobody can redeliver
/// it. The pair must stop at it and never seal over it, record it once where an operator sees it, and stop asking: no
/// drill-down that names no stream, no ask repeated every audit, and no warning repeated every cycle.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#liveness-findings</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergencePurgedBeforeReceiptTests : EFCoreTestBase {
  [Test]
  public async Task AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync() {
    var shape = await OriginPurgedAnEventBeforeTheConsumerReceivedItAsync(ConnectionString, DbContextOptions);
    await using var pair = shape.Pair;

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict.SealedOverDifference).IsFalse()
      .Because($"the seal must stop before the event the consumer never received\n{result.Report}");
    await Assert.That(result.Census.Blockers.Select(b => b.EventId)).Contains(shape.Lost)
      .Because($"the pair stops at the purged event\n{result.Report}");
    await Assert.That(await _recordedAsync(pair, shape)).IsGreaterThan(0L)
      .Because($"the lost event is recorded where an operator sees it\n{result.Report}");
    await Assert.That(result.Verdict.Liveness).IsEqualTo(LivenessFinding.None)
      .Because($"once recorded, nothing is asked again every audit\n{result.Report}");
    var lastCycle = pair.Logs.Entries.Count == 0 ? 0 : pair.Logs.Entries.Max(e => e.Cycle);
    await Assert.That(pair.Logs.Entries.Count(e => e.Cycle == lastCycle && e.Level >= LogLevel.Warning)).IsEqualTo(0)
      .Because($"a loss recorded once is not warned about again every cycle\n{result.Report}");
  }

  /// <summary>The shape: the pair, the purged stream, and the event the consumer never received.</summary>
  internal sealed record PurgedBeforeReceipt(ConvergencePair Pair, Guid Stream, Guid Lost, long Position);

  /// <summary>
  /// An origin's 130-position history the consumer holds (<see cref="ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync"/>),
  /// then a stream of three entries whose middle one the consumer never received, then fillers past one audit's reach and
  /// to the end of an epoch. Everything else is delivered with its position and stream version; then the origin purges the
  /// stream by its disposition, which keeps each purged event's position (1175).
  /// </summary>
  internal static async Task<PurgedBeforeReceipt> OriginPurgedAnEventBeforeTheConsumerReceivedItAsync(
      string connectionString, Microsoft.EntityFrameworkCore.DbContextOptions<WorkCoordinationDbContext> options) {
    var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(connectionString, options);
    var h = pair.Harness;
    var width = (long)h.Options.MaxAuditWindowSequences;
    var reach = width * h.Options.MaxAuditWindowsPerAudit;
    var stream = TrackedGuid.New().Value;
    var fillers = TrackedGuid.New().Value;
    var written = await h.EmitAsync([.. Enumerable.Range(0, 3).Select(k => ConvergenceEmit.Of(stream, new EntryAppended(stream, k)))]);
    var position = await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @e",
      ("e", written[1]));
    var delivered = new List<Guid> { written[0], written[2] };
    var head = await EraFixtures.OriginHeadAsync(h) + reach + width;
    await EraFixtures.FillToAsync(h, ((head / width) + 2) * width, n => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n)), delivered);
    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    await TwoServiceHarness.ExecuteAsync(h.Origin,
      "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'stream-disposition', @r)",
      ("s", new[] { stream }), ("p", TrackedGuid.New().Value), ("r", EraFixtures.DISPOSITION_PURGE_REASON));
    return new PurgedBeforeReceipt(pair, stream, written[1], position);
  }

  /// <summary>Where the engine recorded the lost event or its stream for an operator: ledger rows, unknown answers, warnings.</summary>
  private static async Task<long> _recordedAsync(ConvergencePair pair, PurgedBeforeReceipt shape) {
    var ledger = await TwoServiceHarness.CountAsync(pair.Harness.Consumer, """
      SELECT count(*) FROM wh_integrity_ledger
      WHERE stream_id = @s OR (window_from <= @p AND window_until > @p)
      """, ("s", shape.Stream), ("p", shape.Position));
    var unknown = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = @e", ("e", shape.Lost));
    var logged = pair.Logs.Entries.Count(e => e.Level >= LogLevel.Warning
      && (e.Message.Contains(shape.Stream.ToString(), StringComparison.Ordinal)
          || e.Message.Contains(shape.Lost.ToString(), StringComparison.Ordinal)));
    return ledger + unknown + logged;
  }
}
