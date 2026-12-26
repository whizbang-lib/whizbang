// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Whizbang.Testing.Async;

/// <summary>
/// Whether an object a test made and dropped is still kept alive by something else: a channel's waiter queue, a token's
/// callback list, a task's continuations. The check a counting wrapper cannot make, because what keeps the object is
/// not a seam the test can hand in.
/// </summary>
/// <remarks>
/// <para>
/// <c>abandon</c> runs in a method of its own that is never inlined, so nothing on the test's stack keeps what it
/// returns alive; a full collection then decides. Whatever is still alive afterwards is kept by something reachable
/// from a root, typically the long-lived object the code under test registered it with.
/// </para>
/// <para>
/// Release must be complete when <c>abandon</c> returns. A completion that finishes on the thread pool can keep the
/// object reachable for a moment from a queued work item, which reads as kept: make the release synchronous (a cancel
/// rather than a cancel-async), or wait for it with <see cref="UntilReleasedAsync"/>. A channel wait whose token is
/// canceled is such a release on .NET 10, whatever the channel's options (#3277). A check that expects release needs a positive control that expects the
/// opposite under the same helpers, so a collector that never ran cannot pass it.
/// </para>
/// </remarks>
/// <docs>contributors/testing/loop-waits</docs>
/// <tests>tests/Whizbang.Testing.Tests/Async/LoopWaitProbeTests.cs</tests>
public static class ReleaseCheck {
  /// <summary>True when the object <paramref name="abandon"/> made and dropped is collected by a full collection.</summary>
  /// <param name="abandon">Makes the object, hands it to the code under test, drops every reference of its own, and returns it.</param>
  public static bool IsReleased(Func<object> abandon) {
    ArgumentNullException.ThrowIfNull(abandon);
    var weak = _abandon(abandon);
    Collect();
    return !weak.IsAlive;
  }

  /// <summary>
  /// Completes once the object <paramref name="abandon"/> made and dropped is collected. For a release that finishes on
  /// the thread pool: each round collects, then waits for a work item of its own to run. The pool runs its shared queue
  /// in order, so whatever the release queued earlier has started by then. An object that is never released ends the
  /// wait by <paramref name="cancellationToken"/>, so pass the test's own.
  /// </summary>
  /// <param name="abandon">Makes the object, hands it to the code under test, drops every reference of its own, and returns it.</param>
  /// <param name="cancellationToken">Ends the wait for an object something still keeps.</param>
  /// <exception cref="OperationCanceledException">The token was canceled while something still kept the object.</exception>
  /// <tests>tests/Whizbang.Testing.Tests/Async/LoopWaitProbeTests.cs:ReleaseCheck_UntilReleased_WaitsForAHolderThatLetsGoLaterAsync</tests>
  /// <tests>tests/Whizbang.Testing.Tests/Async/LoopWaitProbeTests.cs:ReleaseCheck_UntilReleased_OfAnObjectStillKept_EndsWithTheTokenAsync</tests>
  public static async Task UntilReleasedAsync(Func<object> abandon, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(abandon);
    var weak = _abandon(abandon);
    Collect();
    while (weak.IsAlive) {
      await Task.Factory.StartNew(static () => { }, cancellationToken, TaskCreationOptions.PreferFairness, TaskScheduler.Default)
        .ConfigureAwait(false);
      Collect();
    }
  }

  /// <summary>A full, blocking collection with finalizers run, twice so objects a finalizer freed are collected too.</summary>
  [SuppressMessage("Major Code Smell", "S1215:\"GC.Collect\" should not be called", Justification = "A release check is decided by a full collection: whether anything still keeps the object is exactly what it asks.")]
  public static void Collect() {
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static WeakReference _abandon(Func<object> abandon) => new(abandon());
}
