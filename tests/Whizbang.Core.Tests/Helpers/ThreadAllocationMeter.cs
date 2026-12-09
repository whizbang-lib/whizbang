// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Tests.Helpers;

/// <summary>
/// Counts the bytes a call allocates on the calling thread, and nothing the runtime does there on its own (#2886, #2955).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/> counts every managed allocation on the thread, the runtime's own
/// included. The runtime allocates on a thread the first time that thread runs a piece of code: compiling it, loading
/// a type it names, running a static constructor, filling a lazily built runtime cache. Warm calls pay all of that
/// before the count starts, but only when the counted calls run the very code the warm calls ran. Two warm calls are
/// made: the first fills what the call caches, the second runs the path every later call takes. With tiered
/// compilation on they do not: a method is promoted after a number of calls and its optimized code, compiled on a
/// background thread, is installed at a moment no test chooses, so the counted calls run code the warm calls never ran,
/// and its first run does that runtime work inside the count. It was counted as 1,160 bytes against a stream id check
/// and 4.8 to 8.1 KB against a form read that allocate nothing, in a few runs of many under coverage or CPU load.
/// </para>
/// <para>
/// The meter therefore counts only in a process that runs with tiered compilation off (the test project's
/// <c>&lt;TieredCompilation&gt;false&lt;/TieredCompilation&gt;</c>): every method is compiled once, fully optimized, by
/// the warm calls, and never replaced. It refuses to count otherwise, and fails a count during which a method was
/// compiled on the measuring thread, because that means the warm calls did not run the counted path. Both failures name
/// themselves, so runtime work is never reported as an allocation. A collection a test asks for runs after the warm calls
/// and before the count, so the count starts with the first call after it and holds nothing the collection did.
/// Nothing depends on timing: the answer is the call's allocations, on every run.
/// </para>
/// </remarks>
internal static class ThreadAllocationMeter {
  /// <summary>The bytes <paramref name="call"/> allocates on this thread over <paramref name="times"/> calls, after two warm calls.</summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <param name="times">How many calls are counted.</param>
  /// <returns>The bytes the counted calls allocated.</returns>
  public static long AllocatedBy(Action call, int times) => AllocatedBy(call, times, MeterRuntime.Real);

  /// <summary>The same count on <paramref name="runtime"/>.</summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <param name="times">How many calls are counted.</param>
  /// <param name="runtime">What the meter checks, reads and collects with.</param>
  /// <returns>The bytes the counted calls allocated.</returns>
  public static long AllocatedBy(Action call, int times, MeterRuntime runtime) {
    _ready(call, times, runtime);
    _warm(call);
    return _count(call, times, runtime);
  }

  /// <summary>
  /// The bytes <paramref name="call"/> allocates on this thread over <paramref name="times"/> calls made right after a
  /// full collection, which runs after two warm calls and outside the count: a call that rebuilds a value the runtime
  /// holds weakly (a type's name, for one) is caught on every run, and the collection's own work is never counted.
  /// </summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <param name="times">How many calls are counted.</param>
  /// <returns>The bytes the counted calls allocated.</returns>
  public static long AllocatedAfterCollectionBy(Action call, int times) =>
    AllocatedAfterCollectionBy(call, times, MeterRuntime.Real);

  /// <summary>The same count on <paramref name="runtime"/>.</summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <param name="times">How many calls are counted.</param>
  /// <param name="runtime">What the meter checks, reads and collects with.</param>
  /// <returns>The bytes the counted calls allocated.</returns>
  public static long AllocatedAfterCollectionBy(Action call, int times, MeterRuntime runtime) {
    _ready(call, times, runtime);
    _warm(call);
    runtime.Collect();
    return _count(call, times, runtime);
  }

  /// <summary>
  /// The bytes one call of <paramref name="call"/> allocates on this thread, with no warm call of the meter's: for a call
  /// whose warm-up its test makes itself (a wait that must be completed before the next one starts).
  /// </summary>
  /// <param name="call">The call, run synchronously on the measuring thread, already warmed by the test.</param>
  /// <returns>The bytes the call allocated.</returns>
  public static long Count(Action call) => Count(call, MeterRuntime.Real);

  /// <summary>The same count on <paramref name="runtime"/>.</summary>
  /// <param name="call">The call, run synchronously on the measuring thread, already warmed by the test.</param>
  /// <param name="runtime">What the meter checks, reads and collects with.</param>
  /// <returns>The bytes the call allocated.</returns>
  public static long Count(Action call, MeterRuntime runtime) {
    _ready(call, 1, runtime);
    return _count(call, 1, runtime);
  }

  private static void _ready(Action call, int times, MeterRuntime runtime) {
    ArgumentNullException.ThrowIfNull(call);
    ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
    if (!runtime.TieredCompilationOff()) {
      throw new InvalidOperationException(
        "Allocations are counted only with tiered compilation off (<TieredCompilation>false</TieredCompilation> in the " +
        "test project): with it on, the code a counted call runs is replaced at a moment no test chooses, and the first " +
        "run of the new code does runtime work on this thread that would be counted against the call.");
    }
  }

  // The first call fills what the call caches; the second runs the path every later call takes.
  private static void _warm(Action call) {
    call();
    call();
  }

  private static long _count(Action call, int times, MeterRuntime runtime) {
    var compiled = runtime.CompiledMethods();
    var before = runtime.AllocatedBytes();
    for (var i = 0; i < times; i++) {
      call();
    }
    var allocated = runtime.AllocatedBytes() - before;
    compiled = runtime.CompiledMethods() - compiled;
    if (compiled != 0) {
      throw new InvalidOperationException(
        $"{compiled} method(s) were compiled on this thread while the call was counted, so the warm-up did not run the " +
        $"counted path and the {allocated} bytes counted include the runtime compiling it.");
    }
    return allocated;
  }
}

/// <summary>
/// What the <see cref="ThreadAllocationMeter"/> counts with. <see cref="Real"/> is the runtime; the meter's own tests
/// drive it with one whose readings they set.
/// </summary>
/// <param name="TieredCompilationOff">Whether the process runs with tiered compilation off.</param>
/// <param name="AllocatedBytes">The bytes allocated so far on the measuring thread.</param>
/// <param name="CompiledMethods">The methods compiled so far on the measuring thread.</param>
/// <param name="Collect">Runs a full, blocking collection.</param>
internal sealed record MeterRuntime(Func<bool> TieredCompilationOff, Func<long> AllocatedBytes, Func<long> CompiledMethods, Action Collect) {
  /// <summary>The real runtime: the project's tiered compilation setting, the thread's allocation and compilation counts, <see cref="GC.Collect()"/>.</summary>
  public static MeterRuntime Real { get; } = new(
    static () => AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out var tiered) && !tiered,
    GC.GetAllocatedBytesForCurrentThread,
    static () => System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true),
    static () => GC.Collect());
}
