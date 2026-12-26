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
/// <see cref="IsReleased"/> looks once, so it can expect release only when the release is complete by the time
/// <c>abandon</c> returns. Release that finishes on the thread pool keeps the object reachable from a queued work item
/// until that item runs, and one look reads it as kept: wait for it with <see cref="WaitUntilReleasedAsync"/>. A canceled
/// channel wait is one of these on every channel, however its continuations run: the channel takes the waiter off its
/// queue in a work item of its own, and on .NET 10 the waiter still holds the wait's task until then (#3278). A check
/// that expects release needs a positive control that expects the opposite under the same helpers, so a collector that
/// never ran cannot pass it.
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
  /// Completes once the object <paramref name="abandon"/> made and dropped has been collected, however long the work that
  /// releases it takes to run.
  /// </summary>
  /// <remarks>
  /// Each pass is a full collection, and a pass that finds the object alive goes to the back of the thread pool's queue,
  /// behind the work item that releases it. The wait ends on the object's own state, never on time: an object something
  /// keeps for good is waited for until <paramref name="cancellationToken"/> or the test's timeout ends the test.
  /// </remarks>
  /// <param name="abandon">Makes the object, hands it to the code under test, drops every reference of its own, and returns it.</param>
  /// <param name="cancellationToken">Ends the wait with the object still alive.</param>
  /// <exception cref="OperationCanceledException">The token was canceled while something still kept the object.</exception>
  /// <tests>tests/Whizbang.Testing.Tests/Async/LoopWaitProbeTests.cs:ReleaseCheck_AnObjectPendingWorkHolds_IsWaitedForAsync</tests>
  public static Task WaitUntilReleasedAsync(Func<object> abandon, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(abandon);
    return _waitUntilCollectedAsync(_abandon(abandon), cancellationToken);
  }

  private static Task _waitUntilCollectedAsync(WeakReference weak, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    Collect();
    return weak.IsAlive ? Task.FromException(new InvalidOperationException("still alive after one look")) : Task.CompletedTask;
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
