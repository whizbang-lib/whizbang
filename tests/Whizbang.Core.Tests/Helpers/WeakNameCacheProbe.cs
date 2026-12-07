// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Tests.Helpers;

/// <summary>
/// Measures what a call allocates because of a cache the runtime keeps behind a weak handle, such as the one behind
/// <see cref="Type.Name"/> (#2548). The call runs in pairs: once as it is, and once right after a full collection; the
/// difference is what that collection cost it. A path that reads a type's name only when a log level is enabled costs
/// nothing extra with the level off, while one that reads it eagerly rebuilds the name after every collection, so the
/// difference is positive in every pair. The probe answers with the median difference of all the pairs: work that
/// happens once on the measuring thread (the runtime compiling a method it has just tiered up, or loading a type) lands
/// in one pair, and says nothing about the call, whichever half of the pair it lands in. In the collected half it raises
/// that pair; in the uncollected half it lowers that pair to zero, which the smallest difference, the answer before
/// #2857, read as no rebuild at all. Nothing here depends on timing: the collections are forced and sit outside the
/// measured window, and everything else the call allocates is the same in both halves of a pair.
/// <para>
/// A collection the probe did not ask for (another thread's, in a parallel suite) can empty the weak cache just before
/// or during the run that should find it full, which then rebuilds too and makes the pair read as zero. The uncollected
/// run is therefore preceded by a call that fills the cache, and it counts only when no collection happened from
/// before that call to the end of the run; a pair whose uncollected run was reached by one is discarded and made again.
/// </para>
/// </summary>
internal static class WeakNameCacheProbe {
  /// <summary>How many pairs of runs the measurement makes.</summary>
  public const int RUNS = 25;

  /// <summary>How many uncollected runs the measurement makes, at most, to get <see cref="RUNS"/> no collection reached.</summary>
  public const int MAX_ATTEMPTS = RUNS * 10;

  /// <summary>
  /// The median extra bytes the call allocated on this thread right after a collection, over <see cref="RUNS"/> pairs
  /// of runs (each pair: once as it is, once after a collection); zero when no weak cache is rebuilt.
  /// </summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <returns>The extra bytes a collection costs the call, the median over the pairs; never negative.</returns>
  /// <exception cref="InvalidOperationException">
  /// Collections kept reaching the uncollected runs, so fewer than <see cref="RUNS"/> of <see cref="MAX_ATTEMPTS"/> counted.
  /// </exception>
  public static long ExtraBytesAfterCollections(Action call) => ExtraBytesAfterCollections(call, ProbeRuntime.Gc);

  /// <summary>
  /// The same measurement on <paramref name="runtime"/>: its collections, its collection count and its allocation meter.
  /// A test of the probe itself drives it with a runtime whose collections and allocations it counts, so what the probe
  /// answers follows from what the call did, never from when the real collector ran.
  /// </summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <param name="runtime">What collects, counts collections and meters allocations.</param>
  /// <returns>The extra bytes a collection costs the call, the median over the pairs; never negative.</returns>
  public static long ExtraBytesAfterCollections(Action call, ProbeRuntime runtime) {
    call();
    call();
    var extras = new long[RUNS];
    var pairs = 0;
    var attempts = 0;
    while (pairs < RUNS) {
      if (attempts++ == MAX_ATTEMPTS) {
        throw new InvalidOperationException(
          $"Only {pairs} of {MAX_ATTEMPTS} uncollected runs were not reached by a collection, so the call's cost after one cannot be told apart.");
      }
      if (!_tryMeasureUncollected(call, runtime, out var withoutCollection)) {
        continue;
      }
      var withCollection = _measureCollected(call, runtime);
      extras[pairs++] = Math.Max(0, withCollection - withoutCollection);
    }
    Array.Sort(extras);
    return extras[RUNS / 2];
  }

  /// <summary>Consumes <paramref name="valueTask"/>, which must already have completed successfully on this thread.</summary>
  /// <param name="valueTask">A value task that completed synchronously.</param>
  public static void RunSynchronously(ValueTask valueTask) {
    if (!valueTask.IsCompletedSuccessfully) {
      throw new InvalidOperationException("The measured call did not complete synchronously and successfully, so its allocations are not all on this thread.");
    }
    valueTask.GetAwaiter().GetResult();
  }

  // One run of the call with whatever it holds weakly still held: a call outside the measured window fills it, and the
  // run counts only when no collection, from any thread, came between that call and the end of the run.
  private static bool _tryMeasureUncollected(Action call, ProbeRuntime runtime, out long bytes) {
    var collections = runtime.CollectionCount();
    call();
    bytes = _measure(call, runtime);
    return runtime.CollectionCount() == collections;
  }

  // One run of the call right after a full collection, which is outside the measured window.
  private static long _measureCollected(Action call, ProbeRuntime runtime) {
    runtime.Collect();
    return _measure(call, runtime);
  }

  private static long _measure(Action call, ProbeRuntime runtime) {
    var before = runtime.AllocatedBytes();
    call();
    return runtime.AllocatedBytes() - before;
  }
}

/// <summary>
/// What the <see cref="WeakNameCacheProbe"/> measures with: a full collection, the count of collections, and the bytes
/// allocated on the measuring thread. <see cref="Gc"/> is the real runtime.
/// </summary>
/// <param name="Collect">Runs a full collection.</param>
/// <param name="CollectionCount">How many collections have run, from any thread.</param>
/// <param name="AllocatedBytes">The bytes allocated so far on the measuring thread.</param>
internal sealed record ProbeRuntime(Action Collect, Func<int> CollectionCount, Func<long> AllocatedBytes) {
  /// <summary>The real runtime: <see cref="GC.Collect()"/>, generation-0 collections, the thread's allocation meter.</summary>
  public static ProbeRuntime Gc { get; } =
    new(static () => GC.Collect(), static () => GC.CollectionCount(0), GC.GetAllocatedBytesForCurrentThread);
}
