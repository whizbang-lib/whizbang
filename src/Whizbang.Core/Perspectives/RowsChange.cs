// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;

namespace Whizbang.Core.Perspectives;

/// <summary>What a many-row change does to the rows it matches.</summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#routing</docs>
public enum RowsChangeKind {
  /// <summary>Assigns the setters on every matching row.</summary>
  Update = 0,

  /// <summary>Removes every matching row.</summary>
  Delete = 1,
}

/// <summary>
/// The set-based change an <see cref="IRouteMany{TModel, TEvent}"/> event makes to its stream's rows: an update with
/// setters, or a delete, of the rows <see cref="Where"/> matches. The framework adds the stream: the statement never
/// reaches another stream's rows.
/// </summary>
/// <typeparam name="TModel">The row model.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives#routing</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/RowsChangeTests.cs</tests>
public sealed class RowsChange<TModel> where TModel : class {
  internal RowsChange(
      RowsChangeKind kind,
      Expression<Func<TModel, bool>> where,
      Expression<Action<ICollectiveSetters<TModel>>>? setters) {
    Kind = kind;
    Where = where;
    Setters = setters;
  }

  /// <summary>Whether the change updates or deletes the matching rows.</summary>
  public RowsChangeKind Kind { get; }

  /// <summary>The rows of the stream the change reaches. Translated to SQL, as a collective predicate is.</summary>
  public Expression<Func<TModel, bool>> Where { get; }

  /// <summary>The assignments of an update, as a collective spec writes them; null for a delete.</summary>
  public Expression<Action<ICollectiveSetters<TModel>>>? Setters { get; }
}

/// <summary>Makes the <see cref="RowsChange{TModel}"/> an <see cref="IRouteMany{TModel, TEvent}"/> returns.</summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#routing</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/RowsChangeTests.cs</tests>
public static class RowsChange {
  /// <summary>
  /// An update of the stream's rows <paramref name="where"/> matches:
  /// <c>UPDATE ... SET &lt;setters&gt; WHERE id = @stream AND (&lt;where&gt;)</c>.
  /// </summary>
  /// <typeparam name="TModel">The row model.</typeparam>
  /// <param name="where">The rows of the stream to update.</param>
  /// <param name="setters">The assignments, as a collective spec writes them; they never assign a key part.</param>
  /// <returns>The change.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/RowsChangeTests.cs:Update_KeepsTheWhereAndTheSettersAsync</tests>
  public static RowsChange<TModel> Update<TModel>(
      Expression<Func<TModel, bool>> where,
      Expression<Action<ICollectiveSetters<TModel>>> setters) where TModel : class {
    ArgumentNullException.ThrowIfNull(where);
    ArgumentNullException.ThrowIfNull(setters);
    return new RowsChange<TModel>(RowsChangeKind.Update, where, setters);
  }

  /// <summary>
  /// A delete of the stream's rows <paramref name="where"/> matches: <c>DELETE ... WHERE id = @stream AND (&lt;where&gt;)</c>.
  /// </summary>
  /// <typeparam name="TModel">The row model.</typeparam>
  /// <param name="where">The rows of the stream to remove.</param>
  /// <returns>The change.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/RowsChangeTests.cs:Delete_KeepsTheWhereAndHasNoSettersAsync</tests>
  public static RowsChange<TModel> Delete<TModel>(Expression<Func<TModel, bool>> where) where TModel : class {
    ArgumentNullException.ThrowIfNull(where);
    return new RowsChange<TModel>(RowsChangeKind.Delete, where, setters: null);
  }
}
