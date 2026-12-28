// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3343: held events whose digest proves the sealed epoch they belong to are placed once the origin has answered them
/// unknown one time. The answers after the first come days apart, and the proof does not change with them.
/// </summary>
public partial class ConvergenceHeldSealTests {
  /// <summary>
  /// Three held events on purged streams: one sealed epoch is short by one of them, a later one by the other two, so the
  /// first is a subset of what is held and the last is all that is left. The clock never reaches a second ask, so a
  /// placement that waits for more than one answer leaves the seal at the first epoch.
  /// </summary>
  [Test]
  public async Task ASealHeldByEventsTheirDigestPlaces_AnsweredUnknownOnce_ReachesTheHeadWithoutASecondAnswerAsync() {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    await using var pair = await ConvergencePair.CreateAsync("seal-held-one-answer", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var held = new List<Guid>();
    var heldStreams = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    async Task holdAsync() {
      var stream = TrackedGuid.New().Value;
      heldStreams.Add(stream);
      held.Add((await h.EmitAsync(ConvergenceEmit.Of(stream, new ItemCompleted(stream, 1))))[0]);
    }

    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    await EraFixtures.FillToAsync(h, 2 * WIDTH, filler, delivered);
    await holdAsync();
    await EraFixtures.FillToAsync(h, 4 * WIDTH, filler, delivered);
    await holdAsync();
    await holdAsync();
    await EraFixtures.FillToAsync(h, (6 * WIDTH) + 2, filler, delivered);

    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, held);
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, heldStreams);

    // An hour a cycle, well inside UnknownRecheckAfter (a day): no event is asked about twice.
    var log = new List<string>();
    for (var cycle = 1; cycle <= 12; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      pair.Clock.Advance(TimeSpan.FromHours(1));
      var census = await ConvergenceCensus.TakeAsync(pair);
      log.Add($"cycle {cycle}: seal {census.Seal}, sealable {census.SealableHead}, unplaced {await _unplacedAsync(h, held)}");
      if (census.Sealed && await _unplacedAsync(h, held) == 0) {
        break;
      }
    }

    var detail = $"{string.Join("\n", log)}\n{await _subsetOutcomesAsync(h)}";
    var final = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COALESCE(MAX(answers), 0) FROM wh_origin_position_unknown"))
      .IsLessThanOrEqualTo(1L).Because("the origin was asked about each held event once, so nothing here rests on a second answer");
    await Assert.That(await _unplacedAsync(h, held)).IsEqualTo(0L)
      .Because($"each held event is placed in the epoch its digest proves, after one unknown answer\n{detail}");
    await Assert.That(final.Sealed).IsTrue()
      .Because($"the seal reaches the sealable head {final.SealableHead} (stands at {final.Seal})\n{detail}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_exclusions")).IsEqualTo(0L)
      .Because("excluding an event is not proven by a digest, and still waits for the bound of its own");
    await Assert.That(final.BelowSeal).IsEmpty();
  }
}
