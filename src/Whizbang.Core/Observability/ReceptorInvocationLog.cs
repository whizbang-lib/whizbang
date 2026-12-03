// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Whizbang.Core.Observability;

/// <summary>
/// The one owner of every access to an envelope's receptor-invocation list: creating it, finding a record in it,
/// appending to it and copying it.
/// </summary>
/// <remarks>
/// <para>
/// One envelope's list is used from more than one flow of control: a Detached lifecycle stage runs its receptors on a
/// task of its own while the pipeline goes on to the next stage against the same envelope, and each receptor reads and
/// appends the list (#2769). <see cref="List{T}.Add"/> counts a slot before it writes it, so every access here holds
/// the list itself while it touches it. The list, not the envelope, is the lock: an envelope view built for a retyped
/// payload shares its source's list.
/// </para>
/// <para>
/// Creation publishes the list with a compare-and-swap, so two first writers at once end up with one list and both
/// records in it; a plain <c>??=</c> let the later writer replace the earlier one's list and lose its record (#2771).
/// </para>
/// </remarks>
/// <docs>fundamentals/receptors/exactly-once-firing</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs</tests>
internal static class ReceptorInvocationLog {
  private static readonly AsyncLocal<Action<List<ReceptorInvocationRecord>>?> _whileHeld = new();

  /// <summary>
  /// Test seam: until the returned scope is disposed, <paramref name="observer"/> runs at the moment an access touches
  /// a list, with that list, so a test can assert in one flow of control that the access holds the list right then.
  /// Flows with the execution context, so it never sees another test's lists. Disposing the scope puts back the
  /// observer that was in place before, so scopes nest. No observer runs outside tests.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs:ObserveWhileHeld_WhenAnInnerObservationEnds_PutsBackTheOuterOneAsync</tests>
  internal static IDisposable ObserveWhileHeld(Action<List<ReceptorInvocationRecord>> observer) {
    var previous = _whileHeld.Value;
    _whileHeld.Value = observer;
    return new Observation(previous);
  }

  private sealed class Observation(Action<List<ReceptorInvocationRecord>>? previous) : IDisposable {
    public void Dispose() => _whileHeld.Value = previous;
  }

  /// <summary>
  /// Returns the list in <paramref name="slot"/>, publishing one from <paramref name="create"/> when there is none.
  /// A writer that loses the race to publish returns the list that won, never its own.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs:GetOrCreate_WhenAnotherWriterCreatesTheListFirst_ReturnsThatListAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs:GetOrCreate_ReturnsTheListAlreadyThere_AndCreatesOneOnlyWhenThereIsNoneAsync</tests>
  internal static List<ReceptorInvocationRecord> GetOrCreate(
      ref List<ReceptorInvocationRecord>? slot, Func<List<ReceptorInvocationRecord>> create) {
    var existing = Volatile.Read(ref slot);
    if (existing is not null) {
      return existing;
    }
    var created = create();
    return Interlocked.CompareExchange(ref slot, created, null) ?? created;
  }

  /// <summary>Appends <paramref name="record"/> while holding the list.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs:DedupStore_ReadsAndAppendsOnlyWhileHoldingTheListAsync</tests>
  internal static void Append(List<ReceptorInvocationRecord> list, ReceptorInvocationRecord record) {
    lock (list) {
      _whileHeld.Value?.Invoke(list);
      list.Add(record);
    }
  }

  /// <summary>Returns the first record <paramref name="match"/> accepts, walking the list while holding it.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs:DedupStore_ReadsAndAppendsOnlyWhileHoldingTheListAsync</tests>
  internal static ReceptorInvocationRecord? Find<TState>(
      List<ReceptorInvocationRecord> list, TState state, Func<ReceptorInvocationRecord, TState, bool> match) {
    lock (list) {
      _whileHeld.Value?.Invoke(list);
      for (int i = 0; i < list.Count; i++) {
        if (match(list[i], state)) {
          return list[i];
        }
      }
    }
    return null;
  }

  /// <summary>A copy of the list taken while holding it, or null for no list.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs:Snapshot_CopiesTheListWhileHoldingItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvocationLogTests.cs:Snapshot_OfNoList_IsNoListAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_CopiesTheReceptorInvocationsWhileHoldingTheListAsync</tests>
  internal static List<ReceptorInvocationRecord>? Snapshot(List<ReceptorInvocationRecord>? list) {
    if (list is null) {
      return null;
    }
    lock (list) {
      _whileHeld.Value?.Invoke(list);
      return [.. list];
    }
  }
}
