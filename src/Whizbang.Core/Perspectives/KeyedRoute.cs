// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Where one event of a keyed perspective goes, as the generated runner decides it: to one row, by its key, with the
/// perspective's <c>Apply</c>; or to many rows, with the perspective's set-based change.
/// </summary>
/// <typeparam name="TModel">The row model.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives#stream-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class KeyedRoute<TModel> where TModel : class {
  internal KeyedRoute(KeyedRowKey? key, Func<TModel, TModel>? apply, RowsChange<TModel>? change) {
    Key = key;
    Apply = apply;
    Change = change;
  }

  /// <summary>The row a one-row event goes to; null for a many-row event.</summary>
  public KeyedRowKey? Key { get; }

  /// <summary>The one-row event's <c>Apply</c>, bound to the event; null for a many-row event.</summary>
  public Func<TModel, TModel>? Apply { get; }

  /// <summary>The many-row event's change; null for a one-row event.</summary>
  public RowsChange<TModel>? Change { get; }
}

/// <summary>Makes the <see cref="KeyedRoute{TModel}"/> a generated keyed runner returns for an event.</summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#stream-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:Route_OneAndMany_RequireWhatTheyCarryAsync</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class KeyedRoute {
  /// <summary>An event that changes the one row <paramref name="key"/> names, with <paramref name="apply"/>.</summary>
  /// <typeparam name="TModel">The row model.</typeparam>
  /// <param name="key">The row's key parts.</param>
  /// <param name="apply">The perspective's <c>Apply</c>, bound to the event.</param>
  /// <returns>The route.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:Route_OneAndMany_RequireWhatTheyCarryAsync</tests>
  public static KeyedRoute<TModel> One<TModel>(KeyedRowKey key, Func<TModel, TModel> apply) where TModel : class {
    ArgumentNullException.ThrowIfNull(key);
    ArgumentNullException.ThrowIfNull(apply);
    return new KeyedRoute<TModel>(key, apply, change: null);
  }

  /// <summary>An event that changes the stream's rows <paramref name="change"/> matches, in one statement.</summary>
  /// <typeparam name="TModel">The row model.</typeparam>
  /// <param name="change">The perspective's set-based change.</param>
  /// <returns>The route.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:Route_OneAndMany_RequireWhatTheyCarryAsync</tests>
  public static KeyedRoute<TModel> Many<TModel>(RowsChange<TModel> change) where TModel : class {
    ArgumentNullException.ThrowIfNull(change);
    return new KeyedRoute<TModel>(key: null, apply: null, change);
  }
}
