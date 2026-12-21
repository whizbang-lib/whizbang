// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3256: a fill cycle that reads the same count of received events without a position as the cycles before it reports no
/// progress: counted every such cycle, and named in one warning when the origin is first judged stalled. A count that sat
/// still for days beside lines saying versions were given read, from the logs alone, as a fill at work.
/// </summary>
/// <docs>resilience/stream-integrity#a-fill-that-makes-no-progress</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionFillStep.cs</code-under-test>
public partial class OriginPositionFillSqlTests {
  [Test]
  [Arguments(false, true)]
  [Arguments(true, true)]
  [Arguments(false, false)]
  public async Task Step_ACountThatDoesNotMove_IsReportedAsNoProgress_WarnedOnce_AndCountedEveryCycleAsync(bool sharedProgress, bool withMetrics) {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _seedAsync(conn, origin, null, minutesAgo: 30);
    _ = await _seedAsync(conn, origin, null, minutesAgo: 20);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var noProgress = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.origin_position_fill.no_progress", noProgress));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    // Shared by the host, the progress spans cycles even though each cycle may run a new step, as a scoped step does; without
    // it, one step keeps its own.
    await using var services = _services(new StreamIntegrityOptions(), null, null, withMetrics ? metrics : null,
      progress: sharedProgress ? new OriginPositionFillProgress() : null);
    var logger = new ListLogger();
    var step = new OriginPositionFillStep(logger);

    for (var cycle = 0; cycle < 4; cycle++) {
      _ = await (sharedProgress ? new OriginPositionFillStep(logger) : step).FillAsync(services, CancellationToken.None);
    }

    var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning
      && e.Message.Contains($"making no progress for origin {origin}", StringComparison.Ordinal)).ToList();
    await Assert.That(warnings.Count).IsEqualTo(1).Because("once per stall, the cycle it is first judged stalled");
    await Assert.That(warnings[0].Message).Contains("still holds 2 received event(s) without a position, the same count for 3 cycles");
    listener.RecordObservableInstruments();
    await Assert.That(noProgress.Sum()).IsEqualTo(withMetrics ? 2L : 0L).Because("the third and the fourth cycle read the same count");
  }
}
