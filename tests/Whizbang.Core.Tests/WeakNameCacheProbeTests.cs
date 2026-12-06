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
  [Test]
  public async Task ACallThatRebuildsAWeaklyHeldValueAfterEveryCollection_CostsExtraAsync() {
    var cache = new WeakReference<char[]?>(null);

    var extra = WeakNameCacheProbe.ExtraBytesAfterCollections(() => {
      if (!cache.TryGetTarget(out var held) || held is null) {
        cache.SetTarget(new char[64]);
      }
    });

    await Assert.That(extra).IsGreaterThan(0L).Because("every collected run rebuilds the value the collection emptied");
  }

  // In a parallel suite any thread can start a collection at any moment. One that lands just before or inside the run
  // that should find the value still held makes that run rebuild it too, so the pair reads as no extra cost and the
  // smallest difference becomes zero. Collecting from inside the call on a stretch of consecutive invocations puts such
  // a collection into uncollected runs on every run of this test, whatever order the probe makes its runs in.
  [Test]
  public async Task ACollectionStartedOutsideTheProbe_DuringAnUncollectedRun_DoesNotHideTheRebuildAsync() {
    var cache = new WeakReference<char[]?>(null);
    var calls = 0;
    var outsideCollections = 0;

    var extra = WeakNameCacheProbe.ExtraBytesAfterCollections(() => {
      if (++calls is >= 20 and < 30) {
        GC.Collect();
        outsideCollections++;
      }
      if (!cache.TryGetTarget(out var held) || held is null) {
        cache.SetTarget(new char[64]);
      }
    });

    await Assert.That(outsideCollections).IsEqualTo(10).Because("precondition: the outside collections happened during the measurement");
    await Assert.That(extra).IsGreaterThan(0L)
      .Because("a run some other collection reached is not a run without one, so it says nothing about the call");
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
}
