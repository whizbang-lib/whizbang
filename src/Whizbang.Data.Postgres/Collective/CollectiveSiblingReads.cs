// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Whether a collective apply's predicate reads a sibling model through <see cref="ICollectiveQuery"/> (#3028 addendum A.6,
/// E23). Such an apply decided against the sibling's state when it ran, which no replay can reconstruct, so a recapture
/// refuses it rather than decide it again against the sibling's state today.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
internal static class CollectiveSiblingReads {
  /// <summary>The refusal reason of an apply whose handler reads a sibling model while it builds its spec.</summary>
  public const string WHILE_BUILDING = "its handler reads a sibling model through ICollectiveQuery.Of<>() while it builds its spec";

  /// <summary>The refusal reason of an apply whose predicate reads a sibling model.</summary>
  public const string IN_PREDICATE = "its predicate reads a sibling model through ICollectiveQuery.Of<>()";

  /// <summary>
  /// Invokes <paramref name="entry"/>'s handler for <paramref name="collective"/> with a query that records any read, and
  /// returns the spec it built with the reason a recapture refuses it, or a null reason when it reads no sibling.
  /// </summary>
  /// <param name="entry">The handler's apply entry.</param>
  /// <param name="handler">The handler.</param>
  /// <param name="collective">The stored collective.</param>
  /// <returns>The options of the spec it built (null when building it read a sibling, or it built no spec) and the refusal
  /// reason, or null.</returns>
  public static (CollectiveApplyOptions? Options, string? Reason) Inspect(CollectiveApplyEntry entry, object handler, ICollectiveEvent collective) {
    object spec;
    var probe = new Probe();
    try {
      spec = entry.Invoker(handler, collective, probe);
    } catch (NotSupportedException) when (probe.Read) {
      return (null, WHILE_BUILDING);
    }
    var parts = spec as ICollectiveSpecSetters;
    var where = parts?.UntypedWhere;
    return (OptionsOf(spec), where is not null && new Finder().Reads(where) ? IN_PREDICATE : null);
  }

  /// <summary>The per-apply options of a spec a handler built, or null when what it built is no spec.</summary>
  /// <param name="spec">What the handler returned.</param>
  /// <returns>The options, or null.</returns>
  public static CollectiveApplyOptions? OptionsOf(object spec) => (spec as ICollectiveSpecSetters)?.UntypedOptions;

  /// <summary>A query a handler may hold but never read from while it builds its spec; a read is recorded and refused.</summary>
  private sealed class Probe : ICollectiveQuery {
    public bool Read { get; private set; }

    public IQueryable<PerspectiveRow<TOther>> Of<TOther>() where TOther : class {
      Read = true;
      throw new NotSupportedException("A recapture does not read sibling models (#3028 addendum A.6).");
    }
  }

  /// <summary>Finds a call on <see cref="ICollectiveQuery"/> anywhere in a predicate.</summary>
  private sealed class Finder : ExpressionVisitor {
    private bool _found;

    public bool Reads(Expression expression) {
      Visit(expression);
      return _found;
    }

    protected override Expression VisitMethodCall(MethodCallExpression node) {
      _found |= node.Method.DeclaringType == typeof(ICollectiveQuery);
      return base.VisitMethodCall(node);
    }
  }
}
