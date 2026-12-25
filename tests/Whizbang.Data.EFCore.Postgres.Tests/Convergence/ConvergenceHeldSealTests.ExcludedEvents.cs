// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3321: an operator excluded the events the origin answered unknown. The origin answers unknown for two reasons: it never
/// counted the event, or it purged the event before it kept per-event positions and still counts it in its sealed epoch. A
/// mark that read both as "never counted" left the second kind's epochs short by exactly those events, and the seal stopped
/// at the first of them for good.
/// </summary>
public partial class ConvergenceHeldSealTests {
  /// <summary>How many excluded events each of three sealed epochs still counts at the origin.</summary>
  private static readonly int[] _countedPerEpoch = [2, 1, 1];

  /// <summary>
  /// #3321: every event the origin answered unknown is excluded: four it purged and still counts, in three sealed epochs, and
  /// more than the search's candidate cap that it never counted, one of them written in the first of those epochs. The marks
  /// are the ones earlier releases wrote, unknown to the origin, and nobody names an id again. The audit must find by digest
  /// which of them each epoch still counts, record the epoch on those marks only, and take the seal to the head.
  /// </summary>
  /// <param name="epochsPerWindow">The audit window's width in epochs: one, or several as a deployed window is, which has to
  /// narrow to the short epoch before its marks can be searched.</param>
  [Test]
  [Arguments(1)]
  [Arguments(5)]
  public async Task ASealHeldByExcludedEventsTheOriginStillCounts_ProvesThemByDigest_LeavesTheNeverCountedOnesUnknown_AndReachesTheHeadAsync(
      int epochsPerWindow) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    await using var pair = await ConvergencePair.CreateAsync($"seal-held-by-excluded-unknown-{epochsPerWindow}", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = epochsPerWindow * (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var counted = new List<Guid>();
    var countedStreams = new List<Guid>();
    var neverCounted = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    async Task<Guid> emitAlone(List<Guid>? streams) {
      var stream = TrackedGuid.New().Value;
      streams?.Add(stream);
      return (await h.EmitAsync(ConvergenceEmit.Of(stream, new ItemCompleted(stream, 1))))[0];
    }

    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    for (var i = 0; i < h.Options.OriginPositionFill.HeldSubsetMaxCandidates + 1; i++) {
      neverCounted.Add(await emitAlone(null));
    }
    await EraFixtures.FillToAsync(h, 4 * WIDTH, filler, delivered);
    foreach (var deficit in _countedPerEpoch) {
      for (var i = 0; i < deficit; i++) {
        counted.Add(await emitAlone(countedStreams));
      }
      if (neverCounted.Count == h.Options.OriginPositionFill.HeldSubsetMaxCandidates + 1) {
        neverCounted.Add(await emitAlone(null));   // the other kind, in the first of the short epochs
      }
      await EraFixtures.FillToAsync(h, (((await EraFixtures.OriginHeadAsync(h)) / WIDTH) + 1) * WIDTH, filler, delivered);
    }
    await EraFixtures.FillToAsync(h, (await EraFixtures.OriginHeadAsync(h)) + (2 * WIDTH) + 2, filler, delivered);
    List<Guid> excluded = [.. counted, .. neverCounted];

    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, excluded);
    await EraFixtures.LoseOnTheOriginAsync(h, neverCounted);
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, countedStreams);

    // Nothing is audited until the operator excludes what the origin answered unknown, as on a deployment whose release
    // could not place the events yet.
    var isExcluded = false;
    h.Interceptor = hop => Task.FromResult(isExcluded || hop.Kind != nameof(RequestIntegrityManifest));
    var log = new List<string>();
    for (var cycle = 1; cycle <= 30; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      pair.Clock.Advance(TimeSpan.FromDays(1));
      if (!isExcluded && await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = ANY(@ids)",
            ("ids", excluded.ToArray())) == excluded.Count) {
        await EraFixtures.ExcludeByOperatorAsync(h, excluded);
        isExcluded = true;
        await Assert.That(await _markedAsync(h, excluded, 2)).IsEqualTo((long)excluded.Count)
          .Because("premise: the origin answered every one unknown, whether or not it counts it");
      }
      var census = await ConvergenceCensus.TakeAsync(pair);
      log.Add($"cycle {cycle}: excluded {isExcluded}, seal {census.Seal}, sealable {census.SealableHead}");
      if (isExcluded && census.Sealed) {
        break;
      }
    }

    var story = $"{string.Join("\n", log)}\n{await _subsetOutcomesAsync(h)}";
    var final = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(isExcluded).IsTrue().Because(story);
    await Assert.That(final.Sealed).IsTrue()
      .Because($"the seal reaches the sealable head {final.SealableHead} (stands at {final.Seal})\n{story}");
    await Assert.That(final.BelowSeal).IsEmpty();
    await Assert.That(await _markedAsync(h, counted, 3)).IsEqualTo((long)counted.Count)
      .Because($"each event an epoch still counts is marked counted there, by its digest\n{story}");
    await Assert.That(await _markedAsync(h, neverCounted, 2)).IsEqualTo((long)neverCounted.Count)
      .Because("an event the origin never counted stays unknown to it: no digest names it");
  }

  private static Task<long> _markedAsync(TwoServiceHarness h, List<Guid> ids, short state) => TwoServiceHarness.CountAsync(h.Consumer,
    "SELECT count(*) FROM wh_integrity_exclusions WHERE event_id = ANY(@ids) AND origin_state = @s", ("ids", ids.ToArray()), ("s", state));
}
