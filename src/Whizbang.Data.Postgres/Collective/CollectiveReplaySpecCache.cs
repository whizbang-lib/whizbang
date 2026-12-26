// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// A collective spec compiled once for a replay (#3048): folds it into one row, checking the row with the compiled
/// predicate and applying the compiled setters.
/// </summary>
internal interface ICompiledCollectiveApply {
  /// <summary>
  /// Folds the collective into <paramref name="currentModel"/>: when the row is in the cohort, applies the setters with
  /// the values of the spec <paramref name="spec"/> builds, which is asked for only then.
  /// </summary>
  /// <param name="spec">Builds this row's spec from this row's copy of the event, so each row folds its own values.</param>
  /// <param name="currentModel">The single in-memory model being folded.</param>
  /// <param name="streamId">The row's id.</param>
  /// <returns>The model, mutated when it is in the cohort.</returns>
  object ApplyToRow(Func<object> spec, object currentModel, Guid streamId);

  /// <summary>
  /// Applies the setters to <paramref name="currentModel"/> without asking whether the row is in the cohort (#3028 I1): a
  /// stamp records that the apply reached it.
  /// </summary>
  /// <param name="spec">Builds this row's spec from this row's copy of the event.</param>
  /// <param name="currentModel">The single in-memory model being folded.</param>
  /// <returns>The model, mutated.</returns>
  object ApplySetters(Func<object> spec, object currentModel);

  /// <summary>
  /// True when every value the spec sets is immutable (#3055), so every row folds the values of the spec it was compiled
  /// from and <see cref="ApplyToRow"/> never asks for a row's own spec.
  /// </summary>
  bool SharesValues { get; }

  /// <summary>Whether the row is in the spec's cohort, by its compiled <c>Where</c> alone (#3028 I3).</summary>
  /// <param name="currentModel">The row's model.</param>
  /// <param name="streamId">The row's id.</param>
  /// <returns>True when it is.</returns>
  bool InCohort(object currentModel, Guid streamId);
}

/// <summary>An in-memory executor that can compile a spec once for every row a replay folds it into (#3048).</summary>
internal interface ICompilingCollectiveInMemoryExecutor {
  /// <summary>Compiles <paramref name="spec"/>, a spec of the executor's model.</summary>
  ICompiledCollectiveApply Compile(object spec);

  /// <summary>
  /// Whether every value <paramref name="spec"/> sets is immutable, so rows may fold it from one copy of its event. Read
  /// from the setters' expression tree; nothing is compiled.
  /// </summary>
  bool SharesValues(object spec);
}

/// <summary>
/// The compiled specs of the collectives one replay folds (#3048), keyed by the apply (a <c>[CollectiveApplyFor]</c>
/// entry or a fan-out, which names the model) and the collective event's id, and kept least recently used out.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Key.</strong> A collective event's id names one immutable payload, and a pure handler builds the same spec
/// from it every time, so a spec compiled for one row folds every later row of the replay the same way. The apply is its
/// place in the replay's list of applies, fixed for the applier's life, so two applies of one event (two handlers, or two
/// models) never share a compiled spec, and a lookup hashes two numbers rather than an entry.
/// </para>
/// <para>
/// <strong>Bound.</strong> The cache lives as long as its replay applier (one scope: a rebuild, or a drain group's
/// rewinds), because a compiled spec holds the handler instance that scope resolved. Within it, a rebuild across many
/// tenants could meet any number of collectives, so it keeps at most <see cref="Capacity"/> and drops the least recently
/// used: rows of one tenant reuse that tenant's collectives, the ones most recently used. A miss compiles under the lock,
/// so two rows never compile the same collective twice and a hit never waits for more than one compile.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#replay-compiles-each-collective-once</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:TheCache_KeepsTheMostRecentlyUsed_UpToItsCapacityAsync</tests>
internal sealed class CollectiveReplaySpecCache {
  private readonly Lock _gate = new();
  private readonly Dictionary<(int Apply, Guid EventId), LinkedListNode<((int Apply, Guid EventId) Key, ICompiledCollectiveApply Compiled)>> _byKey = [];
  private readonly LinkedList<((int Apply, Guid EventId) Key, ICompiledCollectiveApply Compiled)> _byUse = [];

  /// <summary>A cache that keeps at most <paramref name="capacity"/> compiled specs.</summary>
  /// <param name="capacity">How many compiled specs it keeps; positive.</param>
  public CollectiveReplaySpecCache(int capacity) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
    Capacity = capacity;
  }

  /// <summary>How many compiled specs it keeps at most.</summary>
  public int Capacity { get; private set; }

  /// <summary>
  /// Raises the capacity to <paramref name="capacity"/>, never lowers it. The rows of a rebuild batch fold their tenant's
  /// collectives in one order, so a cache that holds fewer evicts each before the next row asks for it and every fold
  /// compiles again; the batch says how many its rows fold.
  /// </summary>
  /// <param name="capacity">How many compiled specs to keep at least.</param>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayEventsTests.cs:ABatchWhoseRowsFoldMoreCollectivesThanTheSpecCacheHolds_CompilesEachOnceAsync</tests>
  public void GrowTo(int capacity) {
    lock (_gate) {
      Capacity = Math.Max(Capacity, capacity);
    }
  }

  /// <summary>
  /// The compiled spec of <paramref name="eventId"/>'s collective under <paramref name="apply"/>, compiled by
  /// <paramref name="compile"/> when the cache does not hold it.
  /// </summary>
  /// <param name="apply">The entry or fan-out applying the collective: its place among the replay's applies.</param>
  /// <param name="eventId">The collective event's id.</param>
  /// <param name="compile">Compiles the spec on a miss.</param>
  /// <param name="reused">True when the cache held it.</param>
  /// <returns>The compiled spec.</returns>
  public ICompiledCollectiveApply GetOrAdd(int apply, Guid eventId, Func<ICompiledCollectiveApply> compile, out bool reused) {
    var key = (apply, eventId);
    lock (_gate) {
      if (_byKey.TryGetValue(key, out var held)) {
        _byUse.Remove(held);
        _byUse.AddFirst(held);
        reused = true;
        return held.Value.Compiled;
      }
      var compiled = compile();
      _byKey[key] = _byUse.AddFirst((key, compiled));
      if (_byKey.Count > Capacity) {
        _byKey.Remove(_byUse.Last!.Value.Key);
        _byUse.RemoveLast();
      }
      reused = false;
      return compiled;
    }
  }
}
