// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A seal stopping inside one of the origin's sealed epochs, held by events the consumer received without the origin's
/// position (#3169). While no answer reaches the consumer, the seal must stop before the first held event and never pass
/// it; once the held events are placed (the origin's answer fills their positions) or excluded (an operator takes them out
/// of integrity), the seal must reach the origin's sealable head within <see cref="CLEARS_WITHIN"/> cycle(s) of the cycle
/// that settles them.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceHeldSealTests : EFCoreTestBase {
  private const long WIDTH = 10;

  /// <summary>
  /// N (#3169): the cycles after the one that settles its held events within which a seal held inside a sealed epoch
  /// clears. Measured at one for both settlements: a cycle runs its audit before its position fill and its exclusion step
  /// (<see cref="ConvergenceCycle.Steps"/>), so the cycle that settles the events audits the epoch as it was, and the next
  /// cycle's audit is the first to compare it settled.
  /// </summary>
  private const int CLEARS_WITHIN = 1;

  /// <summary>The cycles the position asks are lost for, so the seal stands held long enough to be seen standing.</summary>
  private const int HELD_FOR = 3;

  private const int ORIGIN_HEAD = 45;

  /// <summary>Where the held events sit: inside the origin's third epoch, [20, 30).</summary>
  private static readonly long[] _heldAt = [24, 27];

  [Test]
  [Arguments("placed")]
  [Arguments("excluded")]
  public async Task ASealHeldInsideASealedEpoch_ClearsWithinTheNamedCycles_OnceItsHeldEventsAreSettledAsync(string settledBy) {
    await using var pair = await _pairAsync(settledBy);
    var h = pair.Harness;
    var held = await _heldIdsAsync(h);
    var release = HELD_FOR + 1;
    // The origin answers no position ask until the release cycle, as an origin that does not answer for a while.
    h.Interceptor = hop => Task.FromResult(!(hop.Kind == nameof(RequestOriginPositions) && pair.Cycle < release));
    var log = new List<string>();
    long? settledIn = null;
    long? clearedIn = null;
    long sealable = 0;

    for (var cycle = 1; cycle <= release + CLEARS_WITHIN + 6 && clearedIn is null; cycle++) {
      if (settledBy == "excluded" && cycle == release) {
        await EraFixtures.ExcludeByOperatorAsync(h, held);
      }
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      var seal = await h.SealAsync();
      var stillHeld = await _stillHeldAsync(h, held);
      sealable = (await ConvergenceCensus.TakeAsync(pair)).SealableHead;
      log.Add($"cycle {cycle}: seal {seal}, sealable {sealable}, held {stillHeld}");
      if (cycle < release) {
        await Assert.That(seal).IsLessThanOrEqualTo(_heldAt[0])
          .Because($"the seal never passes an event held without its position\n{string.Join("\n", log)}");
      }
      if (cycle == HELD_FOR) {
        await Assert.That(seal).IsEqualTo((_heldAt[0] / WIDTH) * WIDTH)
          .Because("the premise: the seal stands at the start of the sealed epoch the held events lie inside, which no narrower "
            + $"window can compare (#2927)\n{string.Join("\n", log)}");
      }
      settledIn ??= stillHeld == 0 ? cycle : null;
      clearedIn ??= settledIn is not null && seal >= sealable ? cycle : null;
    }

    Console.WriteLine(string.Join("\n", log));
    await Assert.That(settledIn.HasValue).IsTrue().Because($"the held events are {settledBy}\n{string.Join("\n", log)}");
    await Assert.That(clearedIn.HasValue).IsTrue().Because($"the seal reaches the sealable head {sealable}\n{string.Join("\n", log)}");
    await Assert.That(clearedIn!.Value - settledIn!.Value).IsLessThanOrEqualTo(CLEARS_WITHIN)
      .Because($"the seal clears within {CLEARS_WITHIN} cycle(s) of the cycle in which its held events were {settledBy}\n{string.Join("\n", log)}");
    await Assert.That((await ConvergenceCensus.TakeAsync(pair)).BelowSeal).IsEmpty()
      .Because($"the cleared seal passes no difference\n{string.Join("\n", log)}");
  }

  /// <summary>
  /// The origin writes entries of five streams to position <see cref="ORIGIN_HEAD"/>; the consumer receives every one with
  /// its position and version, except the two at <see cref="_heldAt"/>, which it receives without a position.
  /// </summary>
  private async Task<ConvergencePair> _pairAsync(string settledBy) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("seal-held-inside-a-sealed-epoch-" + settledBy, ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    Guid[] streams = [.. Enumerable.Range(0, 5).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, ORIGIN_HEAD,
      n => ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)), emitted);
    var heldIds = new List<Guid>();
    foreach (var at in _heldAt) {
      heldIds.Add(await _atAsync(h, at));
    }
    _ = await h.DeliverInBatchesAsync([.. emitted.Except(heldIds)], withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, heldIds);
    return pair;
  }

  private static async Task<Guid> _atAsync(TwoServiceHarness h, long position) {
    await using var conn = await IntegrityServiceNode.OpenAsync(h.Origin);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_store WHERE commit_sequence = @p";
    cmd.Parameters.AddWithValue("p", position);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Guid[]> _heldIdsAsync(TwoServiceHarness h) {
    var ids = new Guid[_heldAt.Length];
    for (var i = 0; i < ids.Length; i++) {
      ids[i] = await _atAsync(h, _heldAt[i]);
    }
    return ids;
  }

  /// <summary>The held events the consumer still holds without a position and has not excluded.</summary>
  private static Task<long> _stillHeldAsync(TwoServiceHarness h, Guid[] held) => TwoServiceHarness.CountAsync(h.Consumer, """
    SELECT count(*) FROM wh_event_store e
    WHERE e.event_id = ANY(@ids) AND e.origin_commit_sequence IS NULL
      AND NOT EXISTS (SELECT 1 FROM wh_integrity_exclusions x WHERE x.event_id = e.event_id)
    """, ("ids", held));
}
