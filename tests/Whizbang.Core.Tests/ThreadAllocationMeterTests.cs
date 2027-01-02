// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.Helpers;

namespace Whizbang.Core.Tests;

/// <summary>
/// The meter every allocation test counts with (#2886, #2955) answers with what the call allocates and nothing else: it
/// counts only on a runtime whose code cannot change after the warm calls (tiered compilation off), refuses a count during
/// which a method was compiled on the measuring thread, and keeps the collection it is asked for out of the count. The
/// extra a collection costs a call is measured with collections held off for the uncollected count, so no collection from
/// any thread can hide it, and a hold that ends early fails as itself; nothing is measured twice.
/// </summary>
/// <code-under-test>tests/Whizbang.Core.Tests/Helpers/ThreadAllocationMeter.cs</code-under-test>
[NotInParallel]
public class ThreadAllocationMeterTests {
  private const int TIMES = 1_000;

  // The real runtime, end to end: one object per call is counted on every call, exactly, so a test that asserts zero
  // fails for an allocation the code under test makes, by its exact size.
  [Test]
  public async Task AnObjectAllocatedOnEveryCall_IsCountedOnEveryCall_ExactlyAsync() {
    object? kept = null;

    var allocated = ThreadAllocationMeter.AllocatedBy(() => kept = new object(), TIMES);

    await Assert.That(kept).IsNotNull();
    await Assert.That(allocated).IsEqualTo(TIMES * 3L * IntPtr.Size)
      .Because("an object with no fields takes three words (header, method table, minimum payload), once per call");
  }

  [Test]
  public async Task ACallThatAllocatesNothing_CountsZeroAsync() {
    var calls = 0;

    var allocated = ThreadAllocationMeter.AllocatedBy(() => calls++, TIMES);

    await Assert.That(calls % TIMES).IsEqualTo(0).Because("warm passes and the count are each exactly the counted size");
    await Assert.That(calls).IsGreaterThanOrEqualTo(2 * TIMES).Because("at least one warm pass, then the counted one");
    await Assert.That(allocated).IsEqualTo(0L);
  }

  [Test]
  public async Task TheProcess_RunsWithTieredCompilationOffAsync() {
    await Assert.That(MeterRuntime.Real.TieredCompilationOff()).IsTrue()
      .Because("this assembly's project turns tiered compilation off, so a method is never recompiled while a call is counted");
  }

  // The meter's own first read of the thread's allocation count compiles the reader on this thread (on a build
  // server, a test run alone, or the only allocation test of its process, failed for it). Read first inside the count, that
  // compilation was charged to the call, so a call that allocates nothing failed as one whose path never settled.
  [Test]
  public async Task TheMetersOwnFirstRead_IsNeverInsideTheCount_SoItsCompilationIsNotChargedToTheCallAsync() {
    var meter = new FakeRuntime { CompilesOnFirstRead = 1 };

    var allocated = ThreadAllocationMeter.AllocatedBy(() => { }, TIMES, meter.Runtime);

    await Assert.That(allocated).IsEqualTo(0L).Because("the reader is compiled before the count, never during it");
  }

  // With tiered compilation on, the code a counted call runs is replaced while it runs (call counting, on-stack
  // replacement, the optimized recompile installed by a background thread), and the first run of the new code does
  // runtime work on the measuring thread that the warm calls never did. The meter refuses to count there at all.
  [Test]
  public async Task WithTieredCompilationOn_TheMeterRefusesToCount_WithoutCallingAsync() {
    var meter = new FakeRuntime { TieredCompilationOff = false };
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => calls++, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("TieredCompilation");
    await Assert.That(calls).IsEqualTo(0).Because("nothing is run that could not be counted");
  }

  // A method compiled on the measuring thread while the call was counted means the warm passes did not run the counted
  // path, so the count holds the runtime's work, not only the call's: the meter fails as that, not as an allocation.
  [Test]
  public async Task AMethodCompiledOnTheThreadWhileCounting_FailsAsItself_NotAsAnAllocationAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => {
      // The second call of the counted pass: the one warm pass compiled nothing, so the count follows it.
      if (++calls == TIMES + 2) {
        meter.Compiled++;
      }
    }, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("1 method(s) were compiled");
  }

  // The count reads the thread's allocations and its compiled-method count around the calls. The first read of either in
  // the process compiles the reader, and only the run host decides whether something in the process read it before:
  // under `dotnet test` nothing had, so the first allocation read compiled inside the count and the meter failed as
  // "1 method(s) were compiled" with nothing wrong with the call, once per test process (#3140). Each reader's first
  // call is made outside the window it would spoil, whatever ran before.
  [Test]
  public async Task TheFirstReadOfTheThreadsAllocations_CompilesOutsideTheCountAsync() {
    var meter = new FakeRuntime { FirstAllocationReadCompiles = true };

    var allocated = ThreadAllocationMeter.AllocatedBy(() => meter.Allocated += 8, TIMES, meter.Runtime);

    await Assert.That(allocated).IsEqualTo(8L * TIMES)
      .Because("compiling the meter's own reader is not a method the counted calls compiled");
  }

  [Test]
  public async Task TheFirstReadOfTheThreadsAllocations_CompilesOutsideACountWithoutWarmCallsAsync() {
    var meter = new FakeRuntime { FirstAllocationReadCompiles = true };

    var allocated = ThreadAllocationMeter.Count(() => meter.Allocated += 16, meter.Runtime);

    await Assert.That(allocated).IsEqualTo(16L);
  }

  [Test]
  public async Task TheFirstReadOfTheCompiledMethodCount_AllocatesOutsideTheCountAsync() {
    var meter = new FakeRuntime { FirstCompiledReadAllocates = true };

    var allocated = ThreadAllocationMeter.Count(() => meter.Allocated += 16, meter.Runtime);

    await Assert.That(allocated).IsEqualTo(16L)
      .Because("what compiling the meter's own reader allocates is not what the call allocated");
  }

  // 64 bytes once appeared in one count of 1,000 dispatcher invokes and never in 12 million repeats, and the total alone
  // could not say which invoke paid them or what else the process was doing. The count is unchanged; the report says both.
  [Test]
  public async Task ACallThatAllocatesUnlikeTheOthers_IsReportedWithWhatHappenedAroundItAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    var allocated = ThreadAllocationMeter.AllocatedBy(() => {
      meter.Allocated += 8;
      // The fifth call of the counted pass, which follows the one warm pass.
      if (++calls == TIMES + 5) {
        meter.Allocated += 64;
        meter.Surroundings = new MeterSurroundings(1, 2, 3);
      }
    }, TIMES, meter.Runtime);

    await Assert.That(allocated).IsEqualTo((8L * TIMES) + 64).Because("the report explains the count and never changes it");
    await Assert.That(meter.Reports).Count().IsEqualTo(1);
    await Assert.That(meter.Reports[0]).IsEqualTo(
      $"1 of {TIMES} counted calls did not allocate the 8 bytes the others did: " +
      "call 5 allocated 72 (collections +1, lock waits +2, methods compiled +3)");
  }

  [Test]
  public async Task ManyCallsThatAllocateUnlikeTheOthers_AreCountedAndTheFirstFewNamedAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    _ = ThreadAllocationMeter.AllocatedBy(() => meter.Allocated += calls++ % 10 == 0 ? 24 : 8, TIMES, meter.Runtime);

    await Assert.That(meter.Reports).Count().IsEqualTo(1);
    await Assert.That(meter.Reports[0]).StartsWith($"{TIMES / 10} of {TIMES} counted calls did not allocate the 8 bytes the others did: call 1 allocated 24 ");
    await Assert.That(meter.Reports[0].Split(" allocated ").Length - 1).IsEqualTo(ThreadAllocationMeter.MAX_REPORTED_CALLS);
  }

  [Test]
  public async Task CallsThatAllAllocateTheSame_ReportNothingAsync() {
    var meter = new FakeRuntime();

    _ = ThreadAllocationMeter.AllocatedBy(() => meter.Allocated += 8, TIMES, meter.Runtime);

    await Assert.That(meter.Reports).IsEmpty();
  }

  // What the warm passes compile and allocate is what they are for, and is not counted against the call.
  [Test]
  public async Task WhatTheWarmPassesCompileAndAllocate_IsNotCountedAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    var allocated = ThreadAllocationMeter.AllocatedBy(() => {
      if (++calls <= 2) {
        meter.Compiled++;
        meter.Allocated += 4_096;
      }
    }, TIMES, meter.Runtime);

    await Assert.That(allocated).IsEqualTo(0L);
  }

  [Test]
  public async Task TheCount_IsWhatTheCountedCallsAllocated_AndNothingBeforeThemAsync() {
    var meter = new FakeRuntime();

    var allocated = ThreadAllocationMeter.AllocatedBy(() => meter.Allocated += 8, TIMES, meter.Runtime);

    await Assert.That(allocated).IsEqualTo(8L * TIMES).Because("the warm pass's eight bytes a call are not counted");
  }

  // A path the call first takes on a later call (a branch reached on the 500th, a cache that fills after some calls) is
  // taken by a warm pass, because each warm pass is the counted pass itself: on the real runtime its method is compiled
  // during the first pass, the second compiles nothing, and the count holds the call's allocations alone. Two warm
  // calls, the meter's warm-up before, left that compile inside the count (#2997's CI failure had this shape).
  [Test]
  public async Task OnTheRealRuntime_APathFirstTakenOnALaterCall_IsCompiledBeforeTheCountAsync() {
    var calls = 0;

    var allocated = ThreadAllocationMeter.AllocatedBy(() => {
      if (++calls % TIMES == TIMES / 2) {
        _firstTakenOnALaterCall();
      }
    }, TIMES);

    await Assert.That(allocated).IsEqualTo(0L);
  }

  [Test]
  public async Task WarmPasses_AreMadeUntilOneCompilesNothing_ThenTheCountAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    var allocated = ThreadAllocationMeter.AllocatedBy(() => {
      // A method compiled in each of the first two passes, as a path first reached late in a pass would be.
      if (++calls is TIMES / 2 or TIMES + (TIMES / 2)) {
        meter.Compiled++;
      }
    }, TIMES, meter.Runtime);

    await Assert.That(calls).IsEqualTo(4 * TIMES).Because("two passes compiled, the third compiled nothing, then the count");
    await Assert.That(allocated).IsEqualTo(0L);
  }

  // A call whose every pass compiles something has no steady path, so no count of it could hold only its allocations:
  // the meter says so after its last warm pass, without counting.
  [Test]
  public async Task ACallThatNeverStopsCompiling_FailsAsItself_WithoutCountingAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => {
      calls++;
      meter.Compiled++;
    }, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("never settles");
    await Assert.That(calls).IsEqualTo(ThreadAllocationMeter.MAX_WARM_PASSES * TIMES);
    await Assert.That(meter.Events.Count(e => e == "count")).IsEqualTo(1)
      .Because("only the meter's own first read, made before anything is counted");
  }

  // Another test running at the same time can run its own code on the measuring thread (a listener's callback for a
  // source the call writes to), so the meter counts only in a test that runs alone.
  [Test]
  public async Task InATestThatDoesNotRunAlone_TheMeterRefusesToCount_WithoutCallingAsync() {
    var meter = new FakeRuntime { RunsAlone = false };
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => calls++, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("[NotInParallel] with no key");
    await Assert.That(calls).IsEqualTo(0);
  }

  // The container's dynamic engine compiles a resolver on another thread and installs it at a moment no test chooses, so
  // its first run lands on the measuring thread at an iteration that depends on load (#2997): the meter refuses to count
  // with it on.
  [Test]
  public async Task WithTheContainersDynamicEngineOn_TheMeterRefusesToCount_WithoutCallingAsync() {
    var meter = new FakeRuntime { ResolverCompilationOff = false };
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => calls++, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("DisableDynamicEngine");
    await Assert.That(calls).IsEqualTo(0);
  }

  [Test]
  public async Task TheProcess_RunsWithTheContainersDynamicEngineOffAsync() {
    await Assert.That(MeterRuntime.Real.ResolverCompilationOff()).IsTrue()
      .Because("this assembly's project sets DisableDynamicEngine, so no resolver is compiled while a call is counted");
  }

  // While a background collection runs, the runtime's count of a thread's allocations drifts: 8 to 72 bytes were added
  // to one call in some 32,000 that each allocated the same plain arrays, with no collection counted around it (#3428).
  // The meter refuses to count in a process that may run one.
  [Test]
  public async Task WithBackgroundCollectionsOn_TheMeterRefusesToCount_WithoutCallingAsync() {
    var meter = new FakeRuntime { BackgroundCollectionsOff = false };
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => calls++, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("ConcurrentGarbageCollection");
    await Assert.That(calls).IsEqualTo(0);
  }

  [Test]
  public async Task TheProcess_RunsWithBackgroundCollectionsOffAsync() {
    await Assert.That(MeterRuntime.Real.BackgroundCollectionsOff()).IsTrue()
      .Because("this assembly's project turns concurrent collection off, so the thread's allocation count is exact while a call is counted");
  }

  [Test]
  public async Task ThisTest_RunsAlone_AndNoTestContextIsNotAloneAsync() {
    await Assert.That(MeterRuntime.Real.RunsAlone()).IsTrue().Because("the class carries [NotInParallel] with no key");
    await Assert.That(MeterRuntime.RunsAloneIn(null)).IsFalse().Because("outside a test nothing says it runs alone");
  }

  // The collection a weak-cache test asks for runs after the warm passes and before the count starts, so what the
  // collection itself does on the thread is never counted, and the first counted call is the first after it.
  [Test]
  public async Task AfterACollection_TheCollectionRunsBetweenTheWarmCallAndTheCountAsync() {
    var meter = new FakeRuntime();

    var allocated = ThreadAllocationMeter.AllocatedAfterCollectionBy(() => {
      meter.Events.Add("call");
      if (meter.Events.Count(e => e == "collect") == 1 && meter.Events.Count(e => e == "call") == 3) {
        meter.Allocated += 64;
      }
    }, 2, meter.Runtime);

    string[] order = ["count", "call", "call", "collect", "count", "call", "call", "count"];
    await Assert.That(meter.Events).IsEquivalentTo(order)
      .Because("the meter's first read, a warm pass, the collection, then the counted calls between two readings of the meter");
    await Assert.That(allocated).IsEqualTo(64L).Because("the first call after the collection rebuilt what it emptied");
  }

  [Test]
  public async Task WithTieredCompilationOn_NoCollectionIsMadeEitherAsync() {
    var meter = new FakeRuntime { TieredCompilationOff = false };

    await Assert.That(() => ThreadAllocationMeter.AllocatedAfterCollectionBy(() => { }, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>();
    await Assert.That(meter.Events).IsEmpty();
  }

  // A call whose warm-up is more than one call of itself (a wait that must be completed between calls) is warmed by its
  // test, and counted without a warm call of the meter's.
  [Test]
  public async Task Counting_MakesNoWarmCallOfItsOwnAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    var allocated = ThreadAllocationMeter.Count(() => {
      calls++;
      meter.Allocated += 16;
    }, meter.Runtime);

    await Assert.That(calls).IsEqualTo(1);
    await Assert.That(allocated).IsEqualTo(16L);
  }

  [Test]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task ANumberOfCallsBelowOne_IsRefusedAsync(int times) {
    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => { }, times))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task ANullCall_IsRefusedAsync() {
    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(null!, TIMES)).Throws<ArgumentNullException>();
    await Assert.That(() => ThreadAllocationMeter.AllocatedAfterCollectionBy(null!, TIMES)).Throws<ArgumentNullException>();
    await Assert.That(() => ThreadAllocationMeter.Count(null!)).Throws<ArgumentNullException>();
  }

  // ---- The extra a collection costs a call (#2548's weak-cache tests; deterministic since the #2886/#2955 follow-up) ----

  // A call that rebuilds a weakly held value after every collection costs that value's bytes extra: the count right
  // after the meter's collection holds the rebuild, the count with collections held off does not.
  [Test]
  public async Task ACallThatRebuildsAWeaklyHeldValueAfterACollection_CostsTheValueExtraAsync() {
    var meter = new FakeRuntime();

    var extra = ThreadAllocationMeter.ExtraAfterCollectionBy(meter.GetOrRebuild, meter.Runtime);

    await Assert.That(extra).IsEqualTo(FakeRuntime.VALUE_BYTES);
  }

  // Holding collections off may itself start with a collection (the runtime makes room for the hold). The call is run
  // once more inside the hold before the count, so the uncollected count never holds a rebuild that collection caused.
  [Test]
  public async Task TheCollectionAHoldStartsWith_IsRefilledBeforeTheUncollectedCountAsync() {
    var meter = new FakeRuntime { HoldCollects = true };

    var extra = ThreadAllocationMeter.ExtraAfterCollectionBy(meter.GetOrRebuild, meter.Runtime);

    await Assert.That(extra).IsEqualTo(FakeRuntime.VALUE_BYTES)
      .Because("the refill inside the hold rebuilt what the hold's own collection emptied, outside the count");
  }

  [Test]
  public async Task TheMeasurement_WarmsHoldsRefillsCountsReleasesCollectsAndCounts_InThatOrderAsync() {
    var meter = new FakeRuntime();

    _ = ThreadAllocationMeter.ExtraAfterCollectionBy(() => meter.Events.Add("call"), meter.Runtime);

    string[] order = ["count", "call", "hold", "call", "count", "call", "count", "release", "collect", "count", "call", "count"];
    await Assert.That(meter.Events).IsEquivalentTo(order);
  }

  // A collection that lands while collections are held off (another test forcing one, or allocating past the hold's
  // budget) ends the hold, so the uncollected count may hold a rebuild and hide the extra. The meter fails as that,
  // naming it, instead of answering or measuring again.
  [Test]
  public async Task ACollectionWhileCollectionsAreHeldOff_FailsAsItself_WithoutMeasuringAgainAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.ExtraAfterCollectionBy(() => {
      if (++calls == 2) {
        meter.Runtime.Collect();
      }
      meter.GetOrRebuild();
    }, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("A collection ran while collections were held off");
    await Assert.That(calls).IsEqualTo(3).Because("the warm pass, the refill and the uncollected count; nothing after");
  }

  [Test]
  public async Task AHoldTheRuntimeRefuses_FailsAsItself_WithoutCountingAsync() {
    var meter = new FakeRuntime { HoldRefused = true };

    await Assert.That(() => ThreadAllocationMeter.ExtraAfterCollectionBy(() => meter.Events.Add("call"), meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("would not hold collections off");
    await Assert.That(meter.Events.Count(e => e == "count")).IsEqualTo(1)
      .Because("only the meter's own first read, made before anything is counted");
  }

  [Test]
  public async Task AMethodCompiledWhileHeld_StillReleasesTheHoldAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.ExtraAfterCollectionBy(() => {
      if (++calls == 3) {
        meter.Compiled++;
      }
    }, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("were compiled");
    await Assert.That(meter.Events[^1]).IsEqualTo("release");
  }

  [Test]
  public async Task WithTieredCompilationOn_NothingIsHeldOrCollectedAsync() {
    var meter = new FakeRuntime { TieredCompilationOff = false };

    await Assert.That(() => ThreadAllocationMeter.ExtraAfterCollectionBy(() => { }, meter.Runtime))
      .Throws<InvalidOperationException>();
    await Assert.That(meter.Events).IsEmpty();
  }

  // The real runtime, end to end: a value held only weakly is emptied by the meter's collection, so the call rebuilds it
  // right after, and the extra is exactly that value's size.
  [Test]
  public async Task OnTheRealRuntime_AWeaklyHeldValue_IsRebuiltAfterTheCollection_AndCostsExactlyItsSizeAsync() {
    var cache = new WeakReference<char[]?>(null);
    char[]? kept = null;
    var size = ThreadAllocationMeter.AllocatedBy(() => kept = new char[64], 1);

    var extra = ThreadAllocationMeter.ExtraAfterCollectionBy(() => {
      if (!cache.TryGetTarget(out var held) || held is null) {
        cache.SetTarget(new char[64]);
      }
    });

    await Assert.That(kept).IsNotNull();
    await Assert.That(extra).IsEqualTo(size);
  }

  // The same value held strongly by the test is never emptied, so the call costs nothing extra: the extra is the weak
  // hold's, not the collection's or the meter's.
  [Test]
  public async Task OnTheRealRuntime_AValueHeldStrongly_CostsNothingExtraAsync() {
    var strong = new char[64];
    var cache = new WeakReference<char[]?>(strong);

    var extra = ThreadAllocationMeter.ExtraAfterCollectionBy(() => {
      if (!cache.TryGetTarget(out var held) || held is null) {
        cache.SetTarget(new char[64]);
      }
    });

    GC.KeepAlive(strong);
    await Assert.That(extra).IsEqualTo(0L);
  }

  [Test]
  public async Task OnTheRealRuntime_ACallThatAllocatesTheSameEveryRun_CostsNothingExtraAsync() {
    object? kept = null;

    var extra = ThreadAllocationMeter.ExtraAfterCollectionBy(() => kept = new object());

    await Assert.That(kept).IsNotNull();
    await Assert.That(extra).IsEqualTo(0L);
  }

  [Test]
  public async Task OnTheRealRuntime_ACallThatForcesACollection_FailsAsAnEndedHoldAsync() {
    await Assert.That(() => ThreadAllocationMeter.ExtraAfterCollectionBy(GC.Collect))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("A collection ran while collections were held off");
  }

  [Test]
  public async Task OnTheRealRuntime_ReleasingAHoldNeverTaken_AnswersThatNothingWasHeldAsync() {
    await Assert.That(MeterRuntime.Real.ReleaseCollections()).IsFalse();
  }

  // The meter's collection is confirmed by its signal, an object nothing references being gone afterwards, rather than
  // assumed: a collection that did not run fails as that.
  [Test]
  public async Task ACollectionThatDidNotCollect_FailsAsItselfAsync() {
    await Assert.That(() => MeterRuntime.CollectConfirmed(static () => { }))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("did not collect");
  }

  [Test]
  public async Task AFullCollection_IsConfirmedAsync() {
    await Assert.That(() => MeterRuntime.CollectConfirmed(GC.Collect)).ThrowsNothing();
  }

  [Test]
  public async Task ACompletedValueTask_IsConsumed_AndAPendingOneRefusedAsync() {
    var pending = new TaskCompletionSource();

    ThreadAllocationMeter.RunSynchronously(ValueTask.CompletedTask);

    await Assert.That(() => ThreadAllocationMeter.RunSynchronously(new ValueTask(pending.Task)))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("did not complete synchronously");
    pending.SetResult();
  }

  [Test]
  public async Task ANullCallToMeasureTheExtra_IsRefusedAsync() {
    await Assert.That(() => ThreadAllocationMeter.ExtraAfterCollectionBy(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// A runtime the meter's own tests count on: its allocation meter and compiled-method count move only when a test moves
  /// them, a collection empties its one weakly held value, and it records when the meter holds, releases, collects and
  /// reads, so what the meter answers follows from what the call did.
  /// </summary>
  private sealed class FakeRuntime {
    public const long VALUE_BYTES = 64;

    /// <summary>What compiling a reader allocates on the thread, in a test of a reader's first call.</summary>
    public const long READER_COMPILE_BYTES = 512;

    private bool _valueHeld;
    private bool _allocationReadCompiled;
    private bool _compiledReadAllocated;
    private bool _holding;
    private bool _holdBroken;
    private bool _read;

    public FakeRuntime() {
      Runtime = new MeterRuntime(
        () => RunsAlone,
        () => ResolverCompilationOff,
        () => TieredCompilationOff,
        () => BackgroundCollectionsOff,
        () => {
          Events.Add("count");
          if (FirstAllocationReadCompiles && !_allocationReadCompiled) {
            _allocationReadCompiled = true;
            Compiled++;
          }
          if (!_read) {
            _read = true;
            Compiled += CompilesOnFirstRead;
          }
          return Allocated;
        },
        () => {
          if (FirstCompiledReadAllocates && !_compiledReadAllocated) {
            _compiledReadAllocated = true;
            Allocated += READER_COMPILE_BYTES;
          }
          return Compiled;
        },
        () => {
          Events.Add("collect");
          _valueHeld = false;
          _holdBroken |= _holding;
        },
        () => {
          Events.Add("hold");
          if (HoldRefused) {
            return false;
          }
          _valueHeld &= !HoldCollects;
          _holding = true;
          _holdBroken = false;
          return true;
        },
        () => {
          Events.Add("release");
          var held = _holding && !_holdBroken;
          _holding = false;
          return held;
        },
        () => Allocated,
        () => Surroundings,
        Reports.Add);
    }

    public MeterRuntime Runtime { get; }

    public bool TieredCompilationOff { get; init; } = true;

    public bool RunsAlone { get; init; } = true;

    public bool ResolverCompilationOff { get; init; } = true;

    public bool BackgroundCollectionsOff { get; init; } = true;

    /// <summary>The hold starts with a collection of its own, as the runtime's may.</summary>
    public bool HoldCollects { get; init; }

    public bool HoldRefused { get; init; }

    /// <summary>
    /// The first read of the thread's allocations compiles the reader, as on a runtime where nothing in the process read
    /// them before (#3140): the compile happens when the read is called, before it answers.
    /// </summary>
    public bool FirstAllocationReadCompiles { get; init; }

    /// <summary>The first read of the thread's compiled-method count compiles the reader, and compiling allocates.</summary>
    public bool FirstCompiledReadAllocates { get; init; }

    /// <summary>Methods the runtime compiles on this thread the first time the allocation count is read, as the real one
    /// compiles the reader on its first use.</summary>
    public long CompilesOnFirstRead { get; init; }

    public long Allocated { get; set; }

    public long Compiled { get; set; }

    public MeterSurroundings Surroundings { get; set; }

    public List<string> Events { get; } = [];

    public List<string> Reports { get; } = [];

    /// <summary>Reads the weakly held value, rebuilding it (and allocating its bytes) when a collection emptied it.</summary>
    public void GetOrRebuild() {
      if (!_valueHeld) {
        Allocated += VALUE_BYTES;
        _valueHeld = true;
      }
    }
  }

  // Called only by the test of a path first taken on a later call, so it is compiled the first time that call takes it.
  [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
  private static void _firstTakenOnALaterCall() {
    // Empty on purpose: what matters is that the runtime compiles it the first time a call reaches it.
  }
}
