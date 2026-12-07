// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.Helpers;

namespace Whizbang.Core.Tests;

/// <summary>
/// The probe that measures what a call allocates because a collection emptied a weak cache (#2548) answers by what the
/// call does on every run, not by what happened once: a call that rebuilds a weakly held value after each collection
/// costs extra on every collected run, while one-off work on the measuring thread (the runtime compiling a method it has
/// just tiered up, loading a type) lands on one run and says nothing about the call.
/// </summary>
/// <code-under-test>tests/Whizbang.Core.Tests/Helpers/WeakNameCacheProbe.cs</code-under-test>
public class WeakNameCacheProbeTests {
  // #2857: the probe's own tests run it on a heap whose collections and allocations they count, so what it answers follows
  // from what the call did. On the real collector a collection or one-off work the probe cannot see lands in a run on its
  // own schedule, and the answer depended on when.
  [Test]
  public async Task ACallThatRebuildsAWeaklyHeldValueAfterEveryCollection_CostsExtraAsync() {
    var heap = new CountingHeap();

    var extra = WeakNameCacheProbe.ExtraBytesAfterCollections(heap.GetOrRebuild, heap.Runtime);

    await Assert.That(heap.Rebuilds).IsEqualTo(WeakNameCacheProbe.RUNS + 1)
      .Because("the first call builds the value and every collected run rebuilds it; no uncollected run does");
    await Assert.That(extra).IsEqualTo(CountingHeap.VALUE_BYTES).Because("every collected run rebuilds the value the collection emptied");
  }

  // The real collector, end to end: the collection the probe forces before each collected run empties a weakly held value,
  // so each of those runs rebuilds it. The count only grows when some other collection lands too, so the floor holds on
  // every run.
  [Test]
  public async Task TheProbesCollections_EmptyAWeaklyHeldValue_SoEveryCollectedRunRebuildsItAsync() {
    var cache = new WeakReference<char[]?>(null);
    var rebuilds = 0;

    _ = WeakNameCacheProbe.ExtraBytesAfterCollections(() => {
      if (!cache.TryGetTarget(out var held) || held is null) {
        cache.SetTarget(new char[64]);
        rebuilds++;
      }
    });

    await Assert.That(rebuilds).IsGreaterThanOrEqualTo(WeakNameCacheProbe.RUNS + 1)
      .Because("a forced full collection empties a value nothing holds strongly, so every collected run rebuilds it");
  }

  // A collection the probe did not ask for (another thread's, in a parallel suite) that lands in an uncollected run makes
  // that run rebuild too, so the pair reads as no extra cost. Such a pair is discarded and made again.
  [Test]
  public async Task ACollectionStartedOutsideTheProbe_DuringAnUncollectedRun_DoesNotHideTheRebuildAsync() {
    var heap = new CountingHeap();
    var calls = 0;
    var outsideCollections = 0;

    var extra = WeakNameCacheProbe.ExtraBytesAfterCollections(() => {
      if (++calls is >= 20 and < 30) {
        heap.Runtime.Collect();
        outsideCollections++;
      }
      heap.GetOrRebuild();
    }, heap.Runtime);

    await Assert.That(outsideCollections).IsEqualTo(10).Because("precondition: the outside collections happened during the measurement");
    await Assert.That(extra).IsEqualTo(CountingHeap.VALUE_BYTES)
      .Because("a run some other collection reached is not a run without one, so it says nothing about the call");
  }

  // One-off work on the measuring thread (the runtime finishing a tier-up, loading a type) that lands in an uncollected run
  // makes that one pair read as no extra cost. One pair says nothing about the call, in either direction.
  [Test]
  public async Task OneOffWorkOnTheMeasuringThread_DuringAnUncollectedRun_DoesNotHideTheRebuildAsync() {
    var heap = new CountingHeap();
    var calls = 0;
    var oneOffs = 0;

    var extra = WeakNameCacheProbe.ExtraBytesAfterCollections(() => {
      // The fourth call is the first pair's uncollected run: two warm-up calls, then the call that fills the value.
      if (++calls == 4) {
        heap.Allocate(2 * CountingHeap.VALUE_BYTES);
        oneOffs++;
      }
      heap.GetOrRebuild();
    }, heap.Runtime);

    await Assert.That(oneOffs).IsEqualTo(1).Because("precondition: the one-off work happened during the measurement");
    await Assert.That(extra).IsEqualTo(CountingHeap.VALUE_BYTES)
      .Because("every other pair shows the rebuild, so one pair's one-off work does not decide the answer");
  }

  // A call that collects on every invocation leaves no run without a collection, so there is nothing to compare against:
  // the probe says so instead of answering with a number it could not measure.
  [Test]
  public async Task CollectionsReachingEveryUncollectedRun_FailLoudlyInsteadOfAnsweringAsync() {
    await Assert.That(() => WeakNameCacheProbe.ExtraBytesAfterCollections(() => GC.Collect()))
      .Throws<InvalidOperationException>()
      .WithMessageContaining($"of {WeakNameCacheProbe.MAX_ATTEMPTS} uncollected runs");
  }

  [Test]
  public async Task OneOffWorkOnTheMeasuringThread_DuringACollectedRun_IsNotCountedAgainstTheCallAsync() {
    var calls = 0;
    var kept = new List<byte[]>();

    // A call that allocates nothing, except once, on an invocation late in the measurement (where the runtime finishing
    // a tier-up on this thread would fall): it is not a weak-cache rebuild, so it costs nothing extra.
    var extra = WeakNameCacheProbe.ExtraBytesAfterCollections(() => {
      if (++calls == 40) {
        kept.Add(new byte[4096]);
      }
    });

    await Assert.That(kept.Count).IsEqualTo(1).Because("precondition: the one-off allocation happened during the measurement");
    await Assert.That(extra).IsEqualTo(0L);
  }

  [Test]
  public async Task ACallThatAllocatesTheSameEveryRun_CostsNothingExtraAsync() {
    var kept = new List<object>(capacity: 256);

    var extra = WeakNameCacheProbe.ExtraBytesAfterCollections(() => kept.Add(new object()));

    await Assert.That(extra).IsEqualTo(0L).Because("what the call allocates either way is not what the collections cost it");
  }

  /// <summary>
  /// A heap the probe's own tests measure on: a collection empties the one weakly held value and is counted, and the
  /// meter reads only what the call allocates here, so a rebuild is observable and nothing else moves the numbers.
  /// </summary>
  private sealed class CountingHeap {
    public const long VALUE_BYTES = 64;

    private bool _held;
    private int _collections;
    private long _allocated;

    public CountingHeap() {
      Runtime = new ProbeRuntime(() => {
        _collections++;
        _held = false;
      }, () => _collections, () => _allocated);
    }

    public ProbeRuntime Runtime { get; }

    public int Rebuilds { get; private set; }

    public void GetOrRebuild() {
      if (!_held) {
        Allocate(VALUE_BYTES);
        _held = true;
        Rebuilds++;
      }
    }

    public void Allocate(long bytes) => _allocated += bytes;
  }
}
