// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3243: the deployed shape of a seal held inside a sealed epoch that the #3201 scenario did not model. The consumer holds
/// many events of one type without the origin's position (more than the held-subset search's candidate cap), each on its
/// own stream, spread over many epochs, on streams the origin purged before it kept positions. Each sealed epoch is short by
/// only the few of them that belong to it, so no fallback that takes the held set whole, by stream or by arrival finds them:
/// only a search by digest does.
/// </summary>
public partial class ConvergenceHeldSealTests {
  /// <summary>The events held without a position: twice the default candidate cap of 24.</summary>
  private const int HELD_CANDIDATES = 48;

  /// <summary>How many held events each sealed epoch after the first is short by, in turn.</summary>
  private static readonly int[] _laterDeficits = [1, 2, 1, 4, 1, 2, 3];

  /// <summary>
  /// #3243: the first sealed epoch holding a held event is short by <paramref name="firstDeficit"/> of
  /// <see cref="HELD_CANDIDATES"/> held events, one per stream, and every later epoch by one to four. Once the origin has
  /// answered unknown to the bound, verification must place each epoch's missing events, nothing else, and the seal must reach
  /// the head. Before #3243 the search skipped a bucket over its candidate cap, so the seal stood at the first such epoch.
  /// </summary>
  [Test]
  [Arguments(1)]
  [Arguments(2)]
  [Arguments(3)]
  [Arguments(4)]
  public async Task ASealHeldInsideASealedEpoch_ShortByAFewOfManyHeldEventsOnePerStream_PlacesEachEpochsByDigest_AndReachesTheHeadAsync(
      int firstDeficit) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    await using var pair = await ConvergencePair.CreateAsync($"seal-held-one-per-stream-{firstDeficit}", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var held = new List<Guid>();
    var heldStreams = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));

    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    await EraFixtures.FillToAsync(h, 2 * WIDTH, filler, delivered);
    var firstHeldEpochStart = 2 * WIDTH;
    var epoch = 0;
    while (held.Count < HELD_CANDIDATES) {
      var deficit = Math.Min(epoch == 0 ? firstDeficit : _laterDeficits[(epoch - 1) % _laterDeficits.Length], HELD_CANDIDATES - held.Count);
      epoch++;
      for (var i = 0; i < deficit; i++) {
        var stream = TrackedGuid.New().Value;
        heldStreams.Add(stream);
        held.Add((await h.EmitAsync(ConvergenceEmit.Of(stream, new ItemCompleted(stream, 1))))[0]);
      }
      var head = await EraFixtures.OriginHeadAsync(h);
      await EraFixtures.FillToAsync(h, ((head / WIDTH) + 1) * WIDTH, filler, delivered);
    }
    await EraFixtures.FillToAsync(h, (await EraFixtures.OriginHeadAsync(h)) + (2 * WIDTH) + 2, filler, delivered);

    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    // Arrival order is not the origin's: the second half first, so neither the oldest nor the newest arrivals are the
    // first sealed epoch's missing events, as on the deployment where they arrived over months.
    var mid = held.Count / 2;
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, [.. held.Skip(mid), .. held.Take(mid)]);
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, heldStreams);

    // As on the deployment, every held event has been answered unknown to the bound before the audit searches the epochs:
    // the consumer's audit asks are lost until then, so no epoch is searched while only a few held events are candidates.
    h.Interceptor = async hop => hop.Kind != nameof(RequestIntegrityManifest) || await _allAnsweredToTheBoundAsync(h, held);
    var log = new List<string>();
    for (var cycle = 1; cycle <= 30; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      pair.Clock.Advance(TimeSpan.FromDays(1));
      var census = await ConvergenceCensus.TakeAsync(pair);
      var unplaced = await _unplacedAsync(h, held);
      log.Add($"cycle {cycle}: seal {census.Seal}, sealable {census.SealableHead}, unplaced {unplaced}");
      if (census.Sealed && unplaced == 0) {
        break;
      }
    }

    var outcomes = await _subsetOutcomesAsync(h);
    var final = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(final.Seal).IsGreaterThan(firstHeldEpochStart)
      .Because($"the first sealed epoch, short by {firstDeficit} of {HELD_CANDIDATES} held events, is placed by digest and passed\n"
        + $"{string.Join("\n", log)}\n{outcomes}");
    await Assert.That(await _unplacedAsync(h, held)).IsEqualTo(0L)
      .Because($"every held event is placed in its epoch by verification\n{string.Join("\n", log)}\n{outcomes}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_verified_placements")).IsEqualTo((long)held.Count)
      .Because("verification places the held events and nothing else");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_exclusions")).IsEqualTo(0L)
      .Because("nothing is excluded: every held event is proven in place");
    await Assert.That(final.Sealed).IsTrue()
      .Because($"the seal reaches the sealable head {final.SealableHead} (stands at {final.Seal})\n{string.Join("\n", log)}\n{outcomes}");
    await Assert.That(final.BelowSeal).IsEmpty();
  }

  private static async Task<bool> _allAnsweredToTheBoundAsync(TwoServiceHarness h, List<Guid> held) =>
    await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = ANY(@ids) AND answers >= @bound",
      ("ids", held.ToArray()), ("bound", h.Options.OriginPositionFill.UnknownAnswersBeforeResolution)) == held.Count;

  private static Task<long> _unplacedAsync(TwoServiceHarness h, List<Guid> held) => TwoServiceHarness.CountAsync(h.Consumer, """
    SELECT count(*) FROM wh_event_store e
    WHERE e.event_id = ANY(@ids) AND e.origin_commit_sequence IS NULL
      AND NOT EXISTS (SELECT 1 FROM wh_verified_placements vp WHERE vp.event_id = e.event_id)
      AND NOT EXISTS (SELECT 1 FROM wh_integrity_exclusions x WHERE x.event_id = e.event_id)
    """, ("ids", held.ToArray()));

  /// <summary>The held-subset search's recorded outcomes, one line per epoch, for a failure's message.</summary>
  private static async Task<string> _subsetOutcomesAsync(TwoServiceHarness h) {
    await using var conn = await IntegrityServiceNode.OpenAsync(h.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT epoch_id, outcome, candidates FROM wh_verified_placement_subset_outcomes ORDER BY epoch_id";
    var lines = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      lines.Add($"epoch {reader.GetInt64(0)}: {reader.GetString(1)} ({reader.GetInt32(2)} candidates)");
    }
    return string.Join("\n", lines);
  }
}
