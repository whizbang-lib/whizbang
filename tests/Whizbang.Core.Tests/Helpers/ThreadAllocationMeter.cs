// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime;
using System.Runtime.CompilerServices;
using TUnit.Core;

namespace Whizbang.Core.Tests.Helpers;

/// <summary>
/// Counts the bytes a call allocates on the calling thread, and nothing the runtime does there on its own (#2886, #2955).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/> counts every managed allocation on the thread, the runtime's own
/// included. The runtime allocates on a thread the first time that thread runs a piece of code: compiling it, loading
/// a type it names, running a static constructor, filling a lazily built runtime cache. Warm passes pay all of that
/// before the count starts, but only when the counted calls run the very code the warm passes ran. Each warm pass is
/// the counted pass itself (the same number of calls), and passes are made until one compiles nothing on this thread,
/// so every path the count will take, a branch first taken on a later call included, has run first; a call whose
/// passes keep compiling fails as that after <see cref="MAX_WARM_PASSES"/>. With tiered
/// compilation on they do not: a method is promoted after a number of calls and its optimized code, compiled on a
/// background thread, is installed at a moment no test chooses, so the counted calls run code the warm passes never ran,
/// and its first run does that runtime work inside the count. It was counted as 1,160 bytes against a stream id check
/// and 4.8 to 8.1 KB against a form read that allocate nothing, in a few runs of many under coverage or CPU load.
/// </para>
/// <para>
/// The meter therefore counts only in a process that runs with tiered compilation off (the test project's
/// <c>&lt;TieredCompilation&gt;false&lt;/TieredCompilation&gt;</c>): every method is compiled once, fully optimized, by
/// the warm passes, and never replaced. It refuses to count otherwise, and fails a count during which a method was
/// compiled on the measuring thread, because that means the warm passes did not run the counted path. Both failures name
/// themselves, so runtime work is never reported as an allocation. A collection a test asks for runs after the warm passes
/// and before the count, so the count starts with the first call after it and holds nothing the collection did.
/// Nothing depends on timing: the answer is the call's allocations, on every run.
/// </para>
/// <para>
/// When the counted calls did not all allocate the same, the meter writes to the test's output which ones differed, by
/// how much, and what the process did around each (collections, lock waits, methods compiled). The count is
/// not changed by it.
/// </para>
/// <para>
/// The runtime's count itself is exact only while no background collection runs. 64 bytes once appeared in one count of
/// 1,000 dispatcher invokes and in none of 12 million repeats, and 48 later, in one call with no collection, lock wait or
/// compile around it (#3428). Measured on net11.0 on Linux, with other threads asking for background collections: 8 to 72
/// bytes were added to about one call in 32,000, for plain arrays as for a service scope, and to none in the same runs
/// with concurrent collection off. The meter therefore counts only in a process that runs with it off (the test project's
/// <c>&lt;ConcurrentGarbageCollection&gt;false&lt;/ConcurrentGarbageCollection&gt;</c>).
/// </para>
/// <para>
/// Tiered compilation is not the only thing that replaces code in the background. The dependency injection container's
/// dynamic engine compiles a service's resolver on a thread-pool thread after its first resolutions and installs it
/// whenever that finishes; the first call that runs it compiles the dynamic method on the calling thread. A dispatcher
/// invoke resolves its receptor on every call, so that compile landed on the 6th to the 9th invoke in measured runs and,
/// under load in CI, inside the count (#2997: "1 method(s) were compiled", <c>dynamicClass::ResolveService</c>). The
/// meter therefore also counts only with that engine off
/// (<c>Microsoft.Extensions.DependencyInjection.DisableDynamicEngine</c>, as under AOT, where it is always off).
/// </para>
/// <para>
/// The meter also counts only in a test that runs alone (<c>[NotInParallel]</c> with no key). Code another test runs
/// can land on the measuring thread: an <see cref="System.Diagnostics.ActivityListener"/> or a
/// <see cref="System.Diagnostics.Metrics.MeterListener"/> another test registered for a source the call writes to runs
/// its callback on the thread that starts the activity or records the measurement, and another test's forced
/// collection would end the meter's hold on collections.
/// </para>
/// <para>
/// <see cref="ExtraAfterCollectionBy(Action)"/> answers what a collection costs a call: the runtime keeps some values
/// (a type's name and namespace, for two) behind weak handles, so a call that reads one rebuilds it after every
/// collection (#2548). The call is counted once with collections held off (a no-GC region, so no collection from any
/// thread can empty the value before or during the count) and once right after a full collection the meter forces and
/// confirms; the difference is the rebuild. A hold that a collection ended anyway (another test forcing one, or
/// allocating past the hold's budget) fails as itself. Nothing is measured twice and no median is taken: it replaces
/// the weak-cache probe that did both.
/// </para>
/// </remarks>
internal static class ThreadAllocationMeter {
  /// <summary>The bytes <paramref name="call"/> allocates on this thread over <paramref name="times"/> calls, after its warm passes.</summary>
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
    _warm(call, times, runtime);
    return _count(call, times, runtime);
  }

  /// <summary>
  /// The bytes <paramref name="call"/> allocates on this thread over <paramref name="times"/> calls made right after a
  /// full collection, which runs after the warm passes and outside the count: a call that rebuilds a value the runtime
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
    _warm(call, times, runtime);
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

  /// <summary>
  /// The extra bytes <paramref name="call"/> allocates on this thread right after a full collection, compared with the
  /// same call while no collection can run: zero for a call that reads nothing the runtime holds weakly, the size of the
  /// rebuilt value for one that does.
  /// </summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <returns>The bytes the call allocated after the collection, less the bytes it allocated with collections held off.</returns>
  public static long ExtraAfterCollectionBy(Action call) => ExtraAfterCollectionBy(call, MeterRuntime.Real);

  /// <summary>The same measurement on <paramref name="runtime"/>.</summary>
  /// <param name="call">The call, run synchronously on the measuring thread.</param>
  /// <param name="runtime">What the meter checks, reads, holds and collects with.</param>
  /// <returns>The bytes the call allocated after the collection, less the bytes it allocated with collections held off.</returns>
  public static long ExtraAfterCollectionBy(Action call, MeterRuntime runtime) {
    _ready(call, 1, runtime);
    _warm(call, 1, runtime);
    var uncollected = _countWithCollectionsHeld(call, runtime);
    runtime.Collect();
    return _count(call, 1, runtime) - uncollected;
  }

  /// <summary>Consumes <paramref name="valueTask"/>, which must already have completed successfully on this thread.</summary>
  /// <param name="valueTask">A value task that completed synchronously.</param>
  public static void RunSynchronously(ValueTask valueTask) {
    if (!valueTask.IsCompletedSuccessfully) {
      throw new InvalidOperationException(
        "The measured call did not complete synchronously and successfully, so its allocations are not all on this thread.");
    }
    valueTask.GetAwaiter().GetResult();
  }

  // Holding collections off may start with a collection of the runtime's own, so the call runs once inside the hold
  // before the count, refilling anything that collection emptied.
  private static long _countWithCollectionsHeld(Action call, MeterRuntime runtime) {
    if (!runtime.HoldCollections()) {
      throw new InvalidOperationException(
        "The runtime would not hold collections off, so a count without a collection could not be made.");
    }
    long bytes;
    bool held;
    try {
      call();
      bytes = _count(call, 1, runtime);
    } finally {
      held = runtime.ReleaseCollections();
    }
    if (!held) {
      throw new InvalidOperationException(
        "A collection ran while collections were held off (another test forced one, or allocated past the hold's " +
        "budget), so the count without a collection may hold a rebuild and the extra a collection costs is unknown.");
    }
    return bytes;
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
    if (!runtime.ResolverCompilationOff()) {
      throw new InvalidOperationException(
        "Allocations are counted only with the dependency injection container's dynamic engine off " +
        "(<RuntimeHostConfigurationOption Include=\"Microsoft.Extensions.DependencyInjection.DisableDynamicEngine\" " +
        "Value=\"true\" /> in the test project): with it on, a service's resolver is compiled on another thread and " +
        "installed whenever that finishes, and its first run compiles it on this thread inside the count.");
    }
    if (!runtime.BackgroundCollectionsOff()) {
      throw new InvalidOperationException(
        "Allocations are counted only with background collections off " +
        "(<ConcurrentGarbageCollection>false</ConcurrentGarbageCollection> in the test project): while one runs, the " +
        "runtime's count of a thread's allocations drifts by a few dozen bytes the call did not allocate.");
    }
    if (!runtime.RunsAlone()) {
      throw new InvalidOperationException(
        "Allocations are counted only in a test that runs alone ([NotInParallel] with no key): another test running at " +
        "the same time can run its own code on this thread (an ActivityListener or MeterListener callback for a source " +
        "the call writes to) or force a collection, and that would be counted against the call.");
    }
    // The meter's own readers, read once before any count: the first read of each compiles it on this thread, and inside
    // the count that compilation was charged to the call, in any process where no earlier count had read them.
    _ = runtime.CompiledMethods();
    _ = runtime.AllocatedBytes();
    _ = runtime.CallBytes();
    _ = runtime.Surroundings();
  }

  /// <summary>How many warm passes the meter makes, at most, before it gives up on a call whose path never settles.</summary>
  public const int MAX_WARM_PASSES = 5;

  /// <summary>How many calls that allocated unlike the others a report names, at most.</summary>
  public const int MAX_REPORTED_CALLS = 5;

  // Passes of exactly the counted size, until one compiles nothing on this thread: every path the counted pass will take
  // (a cache filled on the first call, a branch first taken on a later one) has then run and been compiled, because the
  // counted pass is the same calls again. A call whose passes keep compiling fails as that, naming it.
  private static void _warm(Action call, int times, MeterRuntime runtime) {
    var compiled = 0L;
    for (var pass = 1; pass <= MAX_WARM_PASSES; pass++) {
      var before = runtime.CompiledMethods();
      for (var i = 0; i < times; i++) {
        call();
      }
      compiled = runtime.CompiledMethods() - before;
      if (compiled == 0) {
        return;
      }
    }
    throw new InvalidOperationException(
      $"Warm pass {MAX_WARM_PASSES} of {times} call(s) still compiled {compiled} method(s) on this thread, so the " +
      "call's path never settles and no count of it would hold only its own allocations.");
  }

  // The two windows nest: allocations are read outside the compiled-method reads, so the compile window holds the counted
  // calls and nothing else, and the allocation window holds those calls and two reads of the compiled-method count, made
  // once already by _ready. The first read of the thread's allocations in a process compiles its reader; it is made
  // before either window opens, so that compile is in neither (#3140: under `dotnet test` nothing in the process had
  // read them before, and the compile landed between the compiled-method reads, once per test process).
  //
  // Each call is also read on its own, into arrays made before the windows open: the readers allocate nothing, so the
  // count is what it was, and a total that one call threw off names that call and what the process did around it.
  private static long _count(Action call, int times, MeterRuntime runtime) {
    var bytes = new long[times + 1];
    var around = new MeterSurroundings[times + 1];
    var before = runtime.AllocatedBytes();
    var compiled = runtime.CompiledMethods();
    bytes[0] = runtime.CallBytes();
    around[0] = runtime.Surroundings();
    for (var i = 1; i <= times; i++) {
      call();
      bytes[i] = runtime.CallBytes();
      around[i] = runtime.Surroundings();
    }
    compiled = runtime.CompiledMethods() - compiled;
    var allocated = runtime.AllocatedBytes() - before;
    if (compiled != 0) {
      throw new InvalidOperationException(
        $"{compiled} method(s) were compiled on this thread while the call was counted, so the warm-up did not run the " +
        $"counted path and the {allocated} bytes counted include the runtime compiling it.");
    }
    _reportUnlikeCalls(bytes, around, runtime);
    return allocated;
  }

  private static void _reportUnlikeCalls(long[] bytes, MeterSurroundings[] around, MeterRuntime runtime) {
    var perCall = bytes.Skip(1).Select((after, i) => (Call: i + 1, Bytes: after - bytes[i])).ToList();
    var usual = perCall.CountBy(c => c.Bytes).MaxBy(c => c.Value).Key;
    var unlike = perCall.Where(c => c.Bytes != usual).ToList();
    if (unlike.Count == 0) {
      return;
    }
    var named = unlike.Take(MAX_REPORTED_CALLS).Select(c => {
      var (was, now) = (around[c.Call - 1], around[c.Call]);
      return $"call {c.Call} allocated {c.Bytes} (collections +{now.Collections - was.Collections}, " +
        $"lock waits +{now.LockWaits - was.LockWaits}, methods compiled +{now.CompiledMethods - was.CompiledMethods})";
    });
    runtime.Report(
      $"{unlike.Count} of {perCall.Count} counted calls did not allocate the {usual} bytes the others did: " +
      string.Join("; ", named));
  }
}

/// <summary>
/// What the <see cref="ThreadAllocationMeter"/> counts with. <see cref="Real"/> is the runtime; the meter's own tests
/// drive it with one whose readings they set.
/// </summary>
/// <param name="RunsAlone">Whether the current test runs alone, with no other test running at the same time.</param>
/// <param name="ResolverCompilationOff">Whether the dependency injection container's dynamic engine is off.</param>
/// <param name="TieredCompilationOff">Whether the process runs with tiered compilation off.</param>
/// <param name="BackgroundCollectionsOff">Whether the process never collects in the background.</param>
/// <param name="AllocatedBytes">The bytes allocated so far on the measuring thread.</param>
/// <param name="CompiledMethods">The methods compiled so far on the measuring thread.</param>
/// <param name="Collect">Runs a full, blocking collection, confirmed to have collected.</param>
/// <param name="HoldCollections">Holds every collection off until released; false when the runtime refuses.</param>
/// <param name="ReleaseCollections">Ends the hold; false when no hold was in place to the end (a collection ended it).</param>
/// <param name="CallBytes">The bytes allocated so far on the measuring thread, read around each counted call.</param>
/// <param name="Surroundings">What has happened in the process so far, read around each counted call.</param>
/// <param name="Report">Takes the description of the calls that did not allocate what the others did.</param>
internal sealed record MeterRuntime(
    Func<bool> RunsAlone,
    Func<bool> ResolverCompilationOff,
    Func<bool> TieredCompilationOff,
    Func<bool> BackgroundCollectionsOff,
    Func<long> AllocatedBytes,
    Func<long> CompiledMethods,
    Action Collect,
    Func<bool> HoldCollections,
    Func<bool> ReleaseCollections,
    Func<long> CallBytes,
    Func<MeterSurroundings> Surroundings,
    Action<string> Report) {
  /// <summary>
  /// How many bytes the whole process may allocate while collections are held off. The hold lasts one call and one
  /// counted call, so only another test allocating this much in that window, or forcing a collection, can end it.
  /// </summary>
  public const long HOLD_BUDGET = 64L * 1024 * 1024;

  /// <summary>
  /// The real runtime: the project's tiered compilation setting, the thread's allocation and compilation counts, a
  /// confirmed <see cref="GC.Collect()"/>, and a no-GC region as the hold.
  /// </summary>
  public static MeterRuntime Real { get; } = new(
    static () => RunsAloneIn(TestContext.Current),
    static () => AppContext.TryGetSwitch("Microsoft.Extensions.DependencyInjection.DisableDynamicEngine", out var off) && off,
    static () => AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out var tiered) && !tiered,
    static () => AppContext.TryGetSwitch("System.GC.Concurrent", out var concurrent) && !concurrent,
    GC.GetAllocatedBytesForCurrentThread,
    static () => System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true),
    static () => CollectConfirmed(GC.Collect),
    static () => GC.TryStartNoGCRegion(HOLD_BUDGET),
    _releaseNoGcRegion,
    GC.GetAllocatedBytesForCurrentThread,
    static () => new MeterSurroundings(
      GC.CollectionCount(0),
      Monitor.LockContentionCount,
      System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: false)),
    Console.WriteLine);

  /// <summary>
  /// Whether <paramref name="test"/> runs alone: it carries a <c>[NotInParallel]</c> with no key, which TUnit runs with
  /// no other test at the same time.
  /// </summary>
  /// <param name="test">The test's context, or null outside a test.</param>
  /// <returns>True when the test runs alone.</returns>
  public static bool RunsAloneIn(TestContext? test) =>
    test?.Parallelism.Constraints.Any(constraint =>
      constraint is NotInParallelConstraint { NotInParallelConstraintKeys.Count: 0 }) == true;

  /// <summary>
  /// Runs <paramref name="collect"/> and confirms by its signal that a full collection ran: an object nothing
  /// references, made just before, is gone afterwards.
  /// </summary>
  /// <param name="collect">What should run a full, blocking collection.</param>
  /// <exception cref="InvalidOperationException">The object nothing references survived, so no full collection ran.</exception>
  public static void CollectConfirmed(Action collect) {
    var unreferenced = _unreferenced();
    collect();
    if (unreferenced.IsAlive) {
      throw new InvalidOperationException(
        "The collection did not collect an object nothing references, so a value held weakly may still be held and " +
        "a rebuild after the collection would not be seen.");
    }
  }

  // Made in its own frame, so nothing on the caller's stack refers to the object.
  [MethodImpl(MethodImplOptions.NoInlining)]
  private static WeakReference _unreferenced() => new(new object());

  // EndNoGCRegion throws when the region already ended (a forced collection, or the budget allocated): that is the
  // answer "not held to the end", which the meter reports as its own failure, naming it.
  private static bool _releaseNoGcRegion() {
    if (GCSettings.LatencyMode != GCLatencyMode.NoGCRegion) {
      return false;
    }
    try {
      GC.EndNoGCRegion();
      return true;
    } catch (InvalidOperationException) {
      return false;
    }
  }
}

/// <summary>What the process has done so far, for telling what went on around one counted call.</summary>
/// <param name="Collections">The collections run, of every generation.</param>
/// <param name="LockWaits">The times a thread found a lock taken.</param>
/// <param name="CompiledMethods">The methods compiled, on any thread.</param>
internal readonly record struct MeterSurroundings(long Collections, long LockWaits, long CompiledMethods);
