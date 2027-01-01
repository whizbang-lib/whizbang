// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3265: the consumer received a stream's events without the origin's positions and cut the stream before it learned them,
/// so its removal of them is parked at epoch -1 with each event recorded as carried and unplaced. The origin booked the same
/// removal under the sealed epoch the events sat in and purged them without keeping positions, so it answers unknown for
/// every one, forever. No window counts an epoch -1 removal, so the consumer's epoch is short by exactly those events and,
/// before #3265, the seal stopped there for good: only a position moved a carried event out of epoch -1, and the held-subset
/// search read only the events the store still held.
/// </summary>
public partial class ConvergenceHeldSealTests {
  /// <summary>
  /// #3265: one or two sealed epochs are each short by events the consumer cut before it knew their positions and the origin
  /// purged without keeping them, one event of each of three types per stream. Once the origin has answered unknown to the
  /// bound, verification must place each carried event in the epoch its digest proves, nothing else, and the seal must reach
  /// the head. With two epochs, each type carries more events than either epoch lacks, so each epoch's few are found by
  /// their digest among the carried ones.
  /// </summary>
  [Test]
  [Arguments("purge", 1)]
  [Arguments("purge", 2)]
  [Arguments("archive", 1)]
  [Arguments("archive", 2)]
  public async Task ASealHeldByEventsTheConsumerCutUnpositioned_AndTheOriginPurgedWithoutPositions_PlacesThemByDigest_AndReachesTheHeadAsync(
      string cut, int epochs) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<ItemStarted>(),
      ConvergenceEmit.TypeOf<ItemCompleted>(), ConvergenceEmit.TypeOf<StepRecorded>()];
    await using var pair = await ConvergencePair.CreateAsync($"seal-held-by-carried-{cut}-{epochs}", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var carried = new List<Guid>();
    var cutStreams = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));

    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    await EraFixtures.FillToAsync(h, 2 * WIDTH, filler, delivered);
    var firstCarriedEpochStart = 2 * WIDTH;
    for (var e = 0; e < epochs; e++) {
      // One stream per epoch, one event of each of three types, all inside the epoch.
      var stream = TrackedGuid.New().Value;
      cutStreams.Add(stream);
      carried.AddRange(await h.EmitAsync(
        ConvergenceEmit.Of(stream, new ItemStarted(stream, 1)),
        ConvergenceEmit.Of(stream, new ItemCompleted(stream, 2)),
        ConvergenceEmit.Of(stream, new StepRecorded(stream, 3))));
      var head = await EraFixtures.OriginHeadAsync(h);
      await EraFixtures.FillToAsync(h, ((head / WIDTH) + 2) * WIDTH, filler, delivered);
    }
    await EraFixtures.FillToAsync(h, (await EraFixtures.OriginHeadAsync(h)) + (2 * WIDTH) + 2, filler, delivered);

    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, carried);
    // The consumer cuts the streams before it learns their positions: each event is carried, unplaced, at epoch -1.
    foreach (var stream in cutStreams) {
      await _cutOnConsumerAsync(h, cut, stream);
    }
    await Assert.That(await _carriedUnplacedAsync(h, carried)).IsEqualTo((long)carried.Count)
      .Because("precondition: the consumer's cut carried every event without a position");
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, cutStreams);

    // The audit compares the epochs only once every carried event has been answered unknown to the bound, as on the
    // deployment, where the asks had been answered for weeks.
    h.Interceptor = async hop => hop.Kind != nameof(RequestIntegrityManifest) || await _allAnsweredToTheBoundAsync(h, carried);
    var log = new List<string>();
    for (var cycle = 1; cycle <= 30; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      pair.Clock.Advance(TimeSpan.FromDays(1));
      var census = await ConvergenceCensus.TakeAsync(pair);
      var unplaced = await _carriedUnplacedAsync(h, carried);
      log.Add($"cycle {cycle}: seal {census.Seal}, sealable {census.SealableHead}, carried unplaced {unplaced}");
      if (census.Sealed && unplaced == 0) {
        break;
      }
    }

    var outcomes = await _subsetOutcomesAsync(h);
    var final = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(final.Seal).IsGreaterThan(firstCarriedEpochStart)
      .Because($"the first epoch short by carried events is placed by digest and passed\n{string.Join("\n", log)}\n{outcomes}");
    await Assert.That(await _carriedUnplacedAsync(h, carried)).IsEqualTo(0L)
      .Because($"every carried event is placed in its epoch by verification\n{string.Join("\n", log)}\n{outcomes}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, """
        SELECT count(*) FROM wh_unplaced_carried_events
        WHERE event_id = ANY(@ids) AND placed_verified AND placed_position = (placed_position / @w) * @w
        """, ("ids", carried.ToArray()), ("w", WIDTH)))
      .IsEqualTo((long)carried.Count)
      .Because("each is marked placed by verification, at the first position of its epoch, never at a position the origin gave");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_digest_epoch_removed WHERE epoch_id = -1 AND removed_count <> 0"))
      .IsEqualTo(0L).Because("nothing is left parked at epoch -1");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_exclusions")).IsEqualTo(0L)
      .Because("nothing is excluded: every carried event is proven in place");
    await Assert.That(final.Sealed).IsTrue()
      .Because($"the seal reaches the sealable head {final.SealableHead} (stands at {final.Seal})\n{string.Join("\n", log)}\n{outcomes}");
    await Assert.That(final.BelowSeal).IsEmpty();
  }

  private static async Task _cutOnConsumerAsync(TwoServiceHarness h, string cut, Guid stream) {
    if (cut == "archive") {
      await EraFixtures.ArchiveOnConsumerAsync(h, stream);
      return;
    }
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'stream-disposition', @r)",
      ("s", new[] { stream }), ("p", TrackedGuid.New().Value), ("r", EraFixtures.DISPOSITION_PURGE_REASON));
  }

  private static Task<long> _carriedUnplacedAsync(TwoServiceHarness h, List<Guid> carried) => TwoServiceHarness.CountAsync(h.Consumer,
    "SELECT count(*) FROM wh_unplaced_carried_events WHERE event_id = ANY(@ids) AND placed_position IS NULL",
    ("ids", carried.ToArray()));
}
