// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3497: an origin whose last window carried a deficit and that then writes nothing sends no further checkpoint before its
/// heartbeat. The consumer confirms the gap itself, one checkpoint interval after it first saw it, and the repair it asks for
/// brings the event; a straggler that arrives in between heals it; a restart in between loses nothing. Both services run the
/// whole engine over real stores, and each pair then converges.
/// </summary>
/// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceQuietOriginTests : EFCoreTestBase {
  private const int EVENTS = 12;

  [Test]
  [Arguments(false)]
  [Arguments(true)]    // the consumer restarts between the gap's first sight and its confirmation
  public async Task ADeficitInTheLastWindowOfAnOriginGoneQuiet_IsConfirmedAndRepaired_WithoutAnotherCheckpointAsync(bool restart) {
    await using var pair = await _pairAsync();
    var h = pair.Harness;
    var missing = await _lastWindowWithADeficitAsync(pair);
    var sent = h.CheckpointsSent();
    if (restart) {
      await h.RestartConsumerAsync(forgetGaps: true);
      await h.RunDeliveryDrainsAsync();   // the new process's first pass loads the kept gap and times it
    }

    pair.Clock.Advance(TimeSpan.FromSeconds(59));
    await h.RunDeliveryDrainsAsync();
    var sooner = _confirmed(pair);
    pair.Clock.Advance(TimeSpan.FromSeconds(1));
    await h.RunOriginCheckpointAsync();   // the origin's own cycle: it wrote nothing, so it says nothing
    await h.RunDeliveryDrainsAsync();

    await Assert.That(h.CheckpointsSent()).IsEqualTo(sent).Because("precondition: the origin is quiet");
    await Assert.That(sooner).IsEqualTo(0).Because("a straggler has a whole interval to arrive");
    await Assert.That(_confirmed(pair)).IsEqualTo(1);
    await Assert.That(await h.ConsumerHoldsAsync(missing)).IsTrue()
      .Because("the confirmed gap asks the origin for its window, and the answer carries the event");
    await _convergesAsync(pair);
  }

  [Test]
  public async Task AStragglerThatArrivesBeforeTheRecheck_HealsTheGap_AndNothingIsReportedAsync() {
    await using var pair = await _pairAsync();
    var h = pair.Harness;
    var missing = await _lastWindowWithADeficitAsync(pair);

    _ = await h.DeliverAsync([missing], withStreamVersion: true);
    pair.Clock.Advance(TimeSpan.FromSeconds(60));
    await h.RunDeliveryDrainsAsync();

    await Assert.That(_confirmed(pair)).IsEqualTo(0);
    await Assert.That(h.RedeliveryRequests()).IsEmpty().Because("nothing is missing any more");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_pending_gaps")).IsEqualTo(0L);
    await _convergesAsync(pair);
  }

  private Task<ConvergencePair> _pairAsync() =>
    ConvergencePair.CreateAsync("an origin gone quiet", ConnectionString, DbContextOptions, [ConvergenceEmit.TypeOf<EntryAppended>()]);

  /// <summary>The origin's last events, one of them lost on the way, and the checkpoint that counts them; the lost event.</summary>
  private static async Task<Guid> _lastWindowWithADeficitAsync(ConvergencePair pair) {
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, 10);
    await h.RunOriginCheckpointAsync();   // the first after a start baselines and always goes
    var stream = TrackedGuid.New().Value;
    var ids = await h.EmitAsync([.. Enumerable.Range(1, EVENTS).Select(n => ConvergenceEmit.Of(stream, new EntryAppended(stream, n)))]);
    _ = await h.DeliverAsync([.. ids.SkipLast(1)], withStreamVersion: true);
    pair.Clock.Advance(TimeSpan.FromMinutes(1));
    await h.RunOriginCheckpointAsync();
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_pending_gaps")).IsEqualTo(1L)
      .Because("precondition: the consumer saw the deficit");
    return ids[^1];
  }

  private static int _confirmed(ConvergencePair pair) =>
    pair.Logs.Entries.Count(e => e.EventId == ConvergenceGapAlarms.CONFIRMED_GAP_EVENT_ID);

  private static async Task _convergesAsync(ConvergencePair pair) {
    var result = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  /// <summary>
  /// What a false confirmation costs: after a restart with changed rules the recheck goes by the pair's last verdict, so it
  /// can ask the origin for events the consumer already holds. The answer arrives and changes nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-restart-with-changed-rules</docs>
  [Test]
  public async Task ARedeliveryOfEventsAlreadyHeld_ChangesNothingAsync() {
    await using var pair = await _pairAsync();
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, 10);
    await h.RunOriginCheckpointAsync();
    var stream = TrackedGuid.New().Value;
    var ids = await h.EmitAsync([.. Enumerable.Range(1, EVENTS).Select(n => ConvergenceEmit.Of(stream, new EntryAppended(stream, n)))]);
    _ = await h.DeliverAsync(ids, withStreamVersion: true);
    var before = await TwoServiceHarness.FingerprintAsync(h.Consumer, [stream]);

    await h.OperatorRedeliverAsync([stream], [ConvergenceEmit.TypeOf<EntryAppended>()]);

    await Assert.That(h.Redelivered).IsEquivalentTo(ids).Because("precondition: the origin sent every event again");
    await Assert.That(await TwoServiceHarness.FingerprintAsync(h.Consumer, [stream])).IsEqualTo(before);
    await Assert.That(h.DispatchableRedeliveries).IsEmpty().Because("no handler runs again for an event already handled");
    await _convergesAsync(pair);
  }
}
