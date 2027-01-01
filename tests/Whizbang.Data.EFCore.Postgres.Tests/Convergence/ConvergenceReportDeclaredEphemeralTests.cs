// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3356: a fleet upgrades one service at a time across the release that made the coverage gap report ephemeral. Eligibility
/// follows the flag, so for a while one side counts its reports and the other has taken them out of its digests, reaped and
/// pruned them. The report is a service's own record on its own lane, of a type no other service consumes, so the pair keeps
/// sealing whichever side goes first, and nothing is asked for or repaired.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
/// <docs>fundamentals/events/ephemeral-events#framework-system-events</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceReportDeclaredEphemeralTests : EFCoreTestBase {
  private const int EPHEMERAL = 8;
  private const long WIDTH = 10;
  private static readonly string _report = ConvergenceEmit.TypeOf<PerspectiveCoverageGapDetected>();

  [Test]
  [Arguments("origin", "consumer")]
  [Arguments("consumer", "origin")]
  public async Task AMixedFleet_KeepsSealing_WhicheverSideDeclaresTheReportEphemeralFirstAsync(string first, string second) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    await using var pair = await ConvergencePair.CreateAsync("report-declared-ephemeral", ConnectionString, DbContextOptions, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH, consumerKeepsOnlyConsumed: true);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var entries = TrackedGuid.New().Value;
    // The origin's history: an entry the consumer consumes, then a report of its own, over several epochs.
    await _writeAsync(h, entries, from: 0, count: 40, originFlags: 0, consumerFlags: 0);
    var settled = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(settled.Census.Sealed).IsTrue().Because($"precondition: both sides store the report as durable\n{settled.Report}");
    await Assert.That(await _durableReportsAsync(h, "origin")).IsGreaterThan(0L);
    await Assert.That(await _durableReportsAsync(h, "consumer")).IsGreaterThan(0L);

    // The first side upgrades: new reports are stored ephemeral there, and its history is reclassified.
    await _reclassifyAsync(h, first);
    await _writeAsync(h, entries, from: 40, count: 20, originFlags: first == "origin" ? EPHEMERAL : 0, consumerFlags: first == "consumer" ? EPHEMERAL : 0);
    await Assert.That(await _durableReportsAsync(h, first)).IsEqualTo(0L);
    await Assert.That(await _durableReportsAsync(h, second)).IsGreaterThan(0L).Because("the control: the fleet is mixed");
    var mixed = await ConvergenceRunner.RunAsync(pair);

    // The second side follows.
    await _reclassifyAsync(h, second);
    await _writeAsync(h, entries, from: 60, count: 20, originFlags: EPHEMERAL, consumerFlags: EPHEMERAL);
    var upgraded = await ConvergenceRunner.RunAsync(pair);

    foreach (var result in new[] { mixed, upgraded }) {
      await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    }
    await Assert.That(mixed.Census.SealableHead).IsGreaterThan(settled.Census.SealableHead).Because("the control: the mixed run sealed new history");
  }

  // `count` positions of the origin, an entry (delivered) and a report (its own) in turn, and a report of the consumer's own per five.
  private static async Task _writeAsync(TwoServiceHarness h, Guid entries, int from, int count, int originFlags, int consumerFlags) {
    var delivered = new List<Guid>();
    for (var n = from; n < from + count; n++) {
      if (n % 2 == 0) {
        delivered.Add((await h.EmitAsync(ConvergenceEmit.Of(entries, new EntryAppended(entries, n))))[0]);
      } else {
        _ = await h.EmitAsync(_reportOf(n) with { Flags = originFlags });
      }
      if (n % 5 == 0) {
        _ = await h.EmitOnConsumerAsync(_reportOf(n) with { Flags = consumerFlags });
      }
    }
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
  }

  private static TwoServiceEmit _reportOf(int n) {
    var stream = TrackedGuid.New().Value;
    return ConvergenceEmit.Of(stream, new PerspectiveCoverageGapDetected {
      ReportStreamId = stream,
      PerspectiveName = "Orders",
      GapStreamId = TrackedGuid.New().Value,
      EventCount = n + 1,
    });
  }

  private static TwoServiceStore _store(TwoServiceHarness h, string side) => side == "origin" ? h.Origin : h.Consumer;

  private static Task _reclassifyAsync(TwoServiceHarness h, string side) =>
    TwoServiceHarness.ExecuteAsync(_store(h, side), "SELECT * FROM reclassify_events_ephemeral(@n)", ("n", new[] { _report }));

  private static Task<long> _durableReportsAsync(TwoServiceHarness h, string side) =>
    TwoServiceHarness.CountAsync(_store(h, side), "SELECT count(*) FROM wh_event_store WHERE event_type = @t AND COALESCE(flags, 0) & 8 = 0", ("t", _report));
}
