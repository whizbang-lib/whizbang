// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The form a process writes a strongly-typed id in inside a perspective document (#2518): the object form every release
/// reads until every database schema the process writes to has opened its gate, then the UUID string, never back.
/// </summary>
/// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
/// <code-under-test>src/Whizbang.Core/Perspectives/WhizbangIdDocumentForm.cs</code-under-test>
public class WhizbangIdDocumentFormTests {
  [Test]
  public async Task AProcessThatKnowsNoSchema_WritesTheObjectFormAsync() {
    var state = new WhizbangIdDocumentFormState();

    await Assert.That(state.WritesUuidString).IsFalse()
      .Because("nothing says the fleet reads the UUID string, so the form every release reads is written");
  }

  [Test]
  public async Task AHeldSchema_WritesTheObjectForm_UntilItsGateOpensAsync() {
    var state = new WhizbangIdDocumentFormState();

    state.Hold("orders", "public");
    var held = state.WritesUuidString;
    state.Open("orders", "public");

    await Assert.That(held).IsFalse();
    await Assert.That(state.WritesUuidString).IsTrue();
  }

  [Test]
  public async Task OneSchemaStillHeld_HoldsTheWholeProcessAsync() {
    var state = new WhizbangIdDocumentFormState();
    state.Open("orders", "public");
    state.Hold("orders", "audit");

    var oneHeld = state.WritesUuidString;
    state.Open("orders", "audit");

    await Assert.That(oneHeld).IsFalse().Because("the process's writers are shared by every schema it writes to");
    await Assert.That(state.WritesUuidString).IsTrue();
  }

  [Test]
  public async Task TheSameSchemaInAnotherDatabase_IsAnotherSchemaAsync() {
    var state = new WhizbangIdDocumentFormState();
    state.Open("orders", "public");
    state.Hold("billing", "public");

    await Assert.That(state.WritesUuidString).IsFalse();
  }

  [Test]
  public async Task AnOpenSchema_StaysOpen_WhenHeldAgainAsync() {
    var state = new WhizbangIdDocumentFormState();
    state.Open("orders", "public");

    state.Hold("orders", "public");

    await Assert.That(state.WritesUuidString).IsTrue().Because("the gate's latch is one-way");
  }

  [Test]
  public async Task AnEmptySchema_IsPublicAsync() {
    var state = new WhizbangIdDocumentFormState();
    state.Hold("orders", null);

    state.Open("orders", "public");

    await Assert.That(state.WritesUuidString).IsTrue();
  }

  /// <summary>
  /// A schema with no gate (not yet migrated, or migrated by an earlier release) is held like any other, so a write that
  /// names no schema keeps the object form while it is (#2518).
  /// </summary>
  [Test]
  public async Task ASchemaWithoutAGate_IsHeld_SoAWriteThatNamesNoSchemaKeepsTheObjectFormAsync() {
    var state = new WhizbangIdDocumentFormState();
    state.Open("db", "orders");
    state.Hold("db", "no_gate");

    await Assert.That(state.WritesUuidString).IsFalse();
    await Assert.That(state.IsHeld("db", "no_gate")).IsTrue();
    await Assert.That(state.IsOpen("db", "orders")).IsTrue();
  }

  /// <summary>
  /// The form is decided per schema for a write that names its target: the UUID string into a schema whose gate is open,
  /// the object form into one that is held or was never asked, whatever the process's other schemas say (#2518).
  /// </summary>
  [Test]
  public async Task AWriteToAnOpenSchema_WritesTheUuidString_WhileAnotherIsHeldAsync() {
    var database = "form_" + Guid.CreateVersion7().ToString("N");
    WhizbangIdDocumentForm.Open(database, "orders");
    WhizbangIdDocumentForm.Hold(database, "no_gate");

    bool open;
    bool held;
    bool unasked;
    using (WhizbangIdDocumentForm.WritingTo(database, "orders")) {
      open = WhizbangIdDocumentForm.WritesUuidString;
      using (WhizbangIdDocumentForm.WritingTo(database, "no_gate")) {
        held = WhizbangIdDocumentForm.WritesUuidString;
      }
    }
    using (WhizbangIdDocumentForm.WritingTo(database, "never_asked")) {
      unasked = WhizbangIdDocumentForm.WritesUuidString;
    }

    await Assert.That(open).IsTrue();
    await Assert.That(held).IsFalse();
    await Assert.That(unasked).IsFalse();
    await Assert.That(WhizbangIdDocumentForm.WritesUuidStringTo(database, "orders")).IsTrue();
    await Assert.That(WhizbangIdDocumentForm.WritesUuidStringTo(database, "no_gate")).IsFalse();
    await Assert.That(WhizbangIdDocumentForm.WritesUuidStringTo(database, "never_asked")).IsFalse();
  }

  [Test]
  public async Task AHoldUnderTheNameADatabaseWasKnownByBefore_MovesToTheServersName_AndKeepsHoldingAsync() {
    var state = new WhizbangIdDocumentFormState();
    state.Hold("?pool/orders_alias", "public");
    state.Open("orders", "audit");

    state.Rename("?pool/orders_alias", "orders");

    await Assert.That(state.IsHeld("orders", "public")).IsTrue().Because("the hold meant the schema the server names");
    await Assert.That(state.IsHeld("?pool/orders_alias", "public")).IsFalse();
    await Assert.That(state.WritesUuidString).IsFalse().Because("the moved hold still holds the process");
    state.Open("orders", "public");
    await Assert.That(state.WritesUuidString).IsTrue()
      .Because("the gate opening under the server's name releases the hold made under the other name");
  }

  [Test]
  public async Task Renaming_LeavesASchemaTheServersNameAlreadyOpened_OpenAsync() {
    var state = new WhizbangIdDocumentFormState();
    state.Open("orders", "public");
    state.Hold("?pool/orders_alias", "public");

    state.Rename("?pool/orders_alias", "orders");

    await Assert.That(state.IsOpen("orders", "public")).IsTrue().Because("a gate seen open stays open");
    await Assert.That(state.WritesUuidString).IsTrue();
  }

  [Test]
  public async Task AWriteToSeveralSchemas_WritesTheUuidString_OnlyWhileEveryOneIsOpenAsync() {
    var database = $"several-{TrackedGuid.New().Value}";
    WhizbangIdDocumentForm.Open(database, "orders");
    WhizbangIdDocumentForm.Hold(database, "audit");

    bool oneHeld, bothOpen, none;
    using (WhizbangIdDocumentForm.WritingTo(database, ["orders", "audit"])) {
      oneHeld = WhizbangIdDocumentForm.WritesUuidString;
      WhizbangIdDocumentForm.Open(database, "audit");
      bothOpen = WhizbangIdDocumentForm.WritesUuidString;
    }
    using (WhizbangIdDocumentForm.WritingTo(database, [])) {
      none = WhizbangIdDocumentForm.WritesUuidString;
    }

    await Assert.That(oneHeld).IsFalse().Because("one schema of the write is held, and its rows would get the UUID string");
    await Assert.That(bothOpen).IsTrue();
    await Assert.That(none).IsFalse().Because("a write that names no schema has no gate that allows the UUID string");
  }

  /// <summary>
  /// The form is read once for every strongly-typed id a document write serializes, so reading it allocates nothing:
  /// inside a scope that names several schemas, inside one that names one, and outside any (#2518).
  /// </summary>
  /// <remarks>
  /// The count is this thread's allocated bytes, so it holds only while nothing but the read runs on the thread. This
  /// assembly runs with tiered compilation off (its project file): every method on the read path is compiled once,
  /// fully optimized, by the warm read, and none is promoted mid-loop, which does runtime work on the calling thread
  /// that was counted against the read under CPU load. The test asserts both: the setting holds, and no method was
  /// compiled on this thread while a read was counted.
  /// </remarks>
  [Test]
  public async Task ReadingTheForm_AllocatesNothing_WhateverTheScopeAsync() {
    await Assert.That(AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out var tiered) && !tiered).IsTrue()
      .Because("precondition: the project turns tiered compilation off, so no method is promoted while a read is counted");
    var database = $"alloc-{TrackedGuid.New().Value}";
    WhizbangIdDocumentForm.Open(database, "orders");
    WhizbangIdDocumentForm.Open(database, "audit");

    Reading several, one, unscoped;
    using (WhizbangIdDocumentForm.WritingTo(database, ["orders", "audit"])) {
      several = _allocatedReading(10_000);
    }
    using (WhizbangIdDocumentForm.WritingTo(database, "orders")) {
      one = _allocatedReading(10_000);
    }
    unscoped = _allocatedReading(10_000);

    await Assert.That((several.Compiled, one.Compiled, unscoped.Compiled)).IsEqualTo((0L, 0L, 0L))
      .Because("precondition: nothing was compiled on this thread while a read was counted");
    await Assert.That(several.Allocated).IsEqualTo(0L).Because("the document write path reads the form once per id");
    await Assert.That(one.Allocated).IsEqualTo(0L);
    await Assert.That(unscoped.Allocated).IsEqualTo(0L);
  }

  /// <summary>The bytes one thread allocated over a counted run of reads, and the methods compiled on it meanwhile.</summary>
  private readonly record struct Reading(long Allocated, long Compiled);

  /// <summary>
  /// The bytes this thread allocates reading the form <paramref name="reads"/> times, after one warm read that compiles
  /// everything the read calls, and the methods compiled on this thread while they were counted.
  /// </summary>
  /// <remarks>
  /// Compiled fully optimized once, at entry, whatever the runtime's tiering: a tiered loop of this length is replaced
  /// on the stack mid-loop, and that compilation runs on this thread.
  /// </remarks>
  [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
  private static Reading _allocatedReading(int reads) {
    // The warm read, and a first call of each counter, so the count covers the reads alone.
    var open = WhizbangIdDocumentForm.WritesUuidString;
    _ = GC.GetAllocatedBytesForCurrentThread();
    var compiled = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < reads; i++) {
      open &= WhizbangIdDocumentForm.WritesUuidString;
    }
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    compiled = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - compiled;
    GC.KeepAlive(open);
    return new Reading(allocated, compiled);
  }

  [Test]
  public async Task AScope_SetsTheFormForItsFlow_AndRestoresTheOneBeforeAsync() {
    // The form a scope restores is pinned to schemas only this test touches. The process-wide form is shared with every
    // test in the assembly that opens or holds a gate, so reading it before the scopes and again after raced them.
    var database = "form_" + Guid.CreateVersion7().ToString("N");
    WhizbangIdDocumentForm.Open(database, "opened");
    WhizbangIdDocumentForm.Hold(database, "held");

    foreach (var (schema, before) in new[] { ("opened", true), ("held", false) }) {
      using (WhizbangIdDocumentForm.WritingTo(database, schema)) {
        bool inner;
        bool outer;
        using (WhizbangIdDocumentForm.ScopeTo(!before)) {
          using (WhizbangIdDocumentForm.ScopeTo(before)) {
            inner = WhizbangIdDocumentForm.WritesUuidString;
          }
          outer = WhizbangIdDocumentForm.WritesUuidString;
        }
        var after = WhizbangIdDocumentForm.WritesUuidString;

        await Assert.That(inner).IsEqualTo(before).Because($"the innermost scope decides ({schema})");
        await Assert.That(outer).IsEqualTo(!before).Because($"disposing a scope restores the scope around it ({schema})");
        await Assert.That(after).IsEqualTo(before).Because($"disposing the last scope restores the target's form ({schema})");
      }
    }
  }
}
