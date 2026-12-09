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
/// which a method was compiled on the measuring thread, and keeps the collection it is asked for out of the count.
/// </summary>
/// <code-under-test>tests/Whizbang.Core.Tests/Helpers/ThreadAllocationMeter.cs</code-under-test>
[NotInParallel("AllocationMeasurement")]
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

    await Assert.That(calls).IsEqualTo(TIMES + 2).Because("two warm calls, then the counted ones");
    await Assert.That(allocated).IsEqualTo(0L);
  }

  [Test]
  public async Task TheProcess_RunsWithTieredCompilationOffAsync() {
    await Assert.That(MeterRuntime.Real.TieredCompilationOff()).IsTrue()
      .Because("this assembly's project turns tiered compilation off, so a method is never recompiled while a call is counted");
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

  // A method compiled on the measuring thread while the call was counted means the warm calls did not run the counted
  // path, so the count holds the runtime's work, not only the call's: the meter fails as that, not as an allocation.
  [Test]
  public async Task AMethodCompiledOnTheThreadWhileCounting_FailsAsItself_NotAsAnAllocationAsync() {
    var meter = new FakeRuntime();
    var calls = 0;

    await Assert.That(() => ThreadAllocationMeter.AllocatedBy(() => {
      if (++calls == 3) {
        meter.Compiled++;
      }
    }, TIMES, meter.Runtime))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("1 method(s) were compiled");
  }

  // A method compiled during the warm calls is what they are for, and is not counted against the call: the first fills
  // what the call caches, the second runs the path a cache hit takes.
  [Test]
  public async Task WhatTheWarmCallsCompileAndAllocate_IsNotCountedAsync() {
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

    await Assert.That(allocated).IsEqualTo(8L * TIMES).Because("the warm calls' eight bytes each are not counted");
  }

  // The collection a weak-cache test asks for runs after the warm calls and before the count starts, so what the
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

    string[] order = ["call", "call", "collect", "count", "call", "call", "count"];
    await Assert.That(meter.Events).IsEquivalentTo(order)
      .Because("warm calls, collection, then the counted calls between two readings of the meter");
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

  /// <summary>
  /// A runtime the meter's own tests count on: its allocation meter and compiled-method count move only when a test moves
  /// them, and it records when the meter collects and reads, so what the meter answers follows from what the call did.
  /// </summary>
  private sealed class FakeRuntime {
    public FakeRuntime() {
      Runtime = new MeterRuntime(
        () => TieredCompilationOff,
        () => {
          Events.Add("count");
          return Allocated;
        },
        () => Compiled,
        () => Events.Add("collect"));
    }

    public MeterRuntime Runtime { get; }

    public bool TieredCompilationOff { get; init; } = true;

    public long Allocated { get; set; }

    public long Compiled { get; set; }

    public List<string> Events { get; } = [];
  }
}
