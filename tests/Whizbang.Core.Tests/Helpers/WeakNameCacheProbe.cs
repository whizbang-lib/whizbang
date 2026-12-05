// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Tests.Helpers;

/// <summary>
/// Measures what a call allocates because of a cache the runtime keeps behind a weak handle, such as the one behind
/// <see cref="Type.Name"/> (#2548). The call runs in pairs: once as it is, and once right after a full collection; the
/// difference is what that collection cost it. A path that reads a type's name only when a log level is enabled costs
/// nothing extra with the level off, while one that reads it eagerly rebuilds the name after every collection, so the
/// difference is positive in every pair. The probe answers with the smallest difference of all the pairs: work that
/// happens once on the measuring thread (the runtime compiling a method it has just tiered up, or loading a type) lands
/// in one pair, and says nothing about the call. Nothing here depends on timing: the collections are forced and sit
/// outside the measured window, and everything else the call allocates is the same in both halves of a pair.
/// </summary>
internal static class WeakNameCacheProbe {
  /// <summary>How many pairs of runs the measurement makes.</summary>
  public const int RUNS = 25;

  /// <summary>
  /// The fewest extra bytes the call allocated on this thread right after a collection, over <see cref="RUNS"/> pairs
  /// of runs (each pair: once as it is, once after a collection); zero when no weak cache is rebuilt.
  /// </summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <returns>The extra bytes a collection costs the call, in the pair where it cost the least; never negative.</returns>
  public static long ExtraBytesAfterCollections(Action call) {
    call();
    call();
    var least = long.MaxValue;
    for (var i = 0; i < RUNS; i++) {
      var withoutCollection = _measure(call, collect: false);
      var withCollection = _measure(call, collect: true);
      least = Math.Min(least, Math.Max(0, withCollection - withoutCollection));
    }
    return least;
  }

  /// <summary>Consumes <paramref name="valueTask"/>, which must already have completed successfully on this thread.</summary>
  /// <param name="valueTask">A value task that completed synchronously.</param>
  public static void RunSynchronously(ValueTask valueTask) {
    if (!valueTask.IsCompletedSuccessfully) {
      throw new InvalidOperationException("The measured call did not complete synchronously and successfully, so its allocations are not all on this thread.");
    }
    valueTask.GetAwaiter().GetResult();
  }

  // One run of the call, after a full collection when asked; the collection itself is outside the measured window.
  private static long _measure(Action call, bool collect) {
    if (collect) {
      GC.Collect();
    }
    var before = GC.GetAllocatedBytesForCurrentThread();
    call();
    return GC.GetAllocatedBytesForCurrentThread() - before;
  }
}
