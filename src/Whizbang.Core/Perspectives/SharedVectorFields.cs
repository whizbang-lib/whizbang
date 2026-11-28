// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// One shared vector field's stored-form state, as an instance read it from the database (#2629, #2631).
/// </summary>
/// <param name="Table">The perspective table.</param>
/// <param name="Column">The field's column.</param>
/// <param name="State">One of <see cref="SHARED"/>, <see cref="CONVERTING_IN"/>, <see cref="CONVERTING_OUT"/> or
/// <see cref="CONVERTED_OUT"/>.</param>
/// <param name="View">The table's read view, which reads the field from either place.</param>
/// <param name="Sequence">The number the state was given when the field entered it; numbers only grow.</param>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SharedVectorFieldsTests.cs</tests>
public sealed record SharedVectorFieldState(string Table, string Column, string State, string? View = null, long Sequence = 0) {
  /// <summary>Every row of the field holds a reference to its vector.</summary>
  public const string SHARED = "shared";

  /// <summary>The field was turned shared over rows that still hold their vectors inline.</summary>
  public const string CONVERTING_IN = "converting_in";

  /// <summary>The field was turned off, and some rows still hold a reference.</summary>
  public const string CONVERTING_OUT = "converting_out";

  /// <summary>The field was turned off, every row holds its vector again, and its objects wait to be dropped.</summary>
  public const string CONVERTED_OUT = "converted_out";
}

/// <summary>
/// What this instance last read of the shared vector fields' states, per database and schema it heartbeats in, from which
/// the framework chooses every read path (#2629, #2631): a search driven by a field's vector index only while the field
/// is settled, and the table's read view, which reads either place, while a field turned off still has rows that hold a
/// reference. Read at start and after every heartbeat; the heartbeat reports <see cref="ObservedSequence"/>, so a field
/// turned off has its view and vector table dropped only once every live instance has read that it settled.
/// </summary>
/// <remarks>
/// With nothing read, no field is settled and no table is read through its view: a search over a field that is not
/// settled ranks the vector read from either place, which is right in every state, only not index-driven. A field is
/// settled only when every store that records it says so, because the search is composed before a connection is chosen.
/// </remarks>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SharedVectorFieldsTests.cs</tests>
public static class SharedVectorFields {
  private sealed record Reading(
    IReadOnlyDictionary<(string Table, string Column), SharedVectorFieldState> Fields,
    IReadOnlyDictionary<string, string> Views,
    long Highest);

  private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, Reading> _readings = new(StringComparer.Ordinal);
  private static HashSet<(string Table, string Column)> _declared = [];

  /// <summary>The key of one database and schema's reading.</summary>
  /// <param name="database">The database's name.</param>
  /// <param name="schema">The schema, unquoted; null or empty is <c>public</c>.</param>
  public static string Store(string database, string? schema) =>
    database + "/" + (string.IsNullOrEmpty(schema) ? "public" : schema);

  /// <summary>Records the shared fields this build declares, from the perspective registry it wrote.</summary>
  /// <param name="fields">Each declared shared field's table and column.</param>
  public static void Declare(IEnumerable<(string Table, string Column)> fields) {
    ArgumentNullException.ThrowIfNull(fields);
    Volatile.Write(ref _declared, [.. fields]);
  }

  /// <summary>Replaces what this instance read of the states in one store.</summary>
  /// <param name="store">The store's key, from <see cref="Store"/>.</param>
  /// <param name="states">Every shared vector field the store records.</param>
  public static void Replace(string store, IReadOnlyList<SharedVectorFieldState> states) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(states);
    var fields = new Dictionary<(string, string), SharedVectorFieldState>();
    var views = new Dictionary<string, string>(StringComparer.Ordinal);
    long highest = 0;
    foreach (var state in states) {
      fields[(state.Table, state.Column)] = state;
      highest = Math.Max(highest, state.Sequence);
      if (state.State == SharedVectorFieldState.CONVERTING_OUT && state.View is { } view) {
        views[state.Table] = view;
      }
    }
    _readings[store] = new Reading(fields, views, highest);
  }

  /// <summary>
  /// The largest state number this instance read in <paramref name="store"/>, held below the number of any state that
  /// turns off a field this build declares shared: such an instance maps the field through its view for as long as it
  /// lives. Zero when nothing was read.
  /// </summary>
  /// <param name="store">The store's key, from <see cref="Store"/>.</param>
  public static long ObservedSequence(string store) {
    if (!_readings.TryGetValue(store, out var reading)) {
      return 0;
    }
    var declared = Volatile.Read(ref _declared);
    var observed = reading.Highest;
    foreach (var state in reading.Fields.Values.Where(s =>
               s.State is SharedVectorFieldState.CONVERTING_OUT or SharedVectorFieldState.CONVERTED_OUT
               && declared.Contains((s.Table, s.Column)))) {
      observed = Math.Min(observed, state.Sequence - 1);
    }
    return observed;
  }

  /// <summary>
  /// Whether every row of the field holds a reference, in every store that records it, so a search can be driven by
  /// its vector index.
  /// </summary>
  public static bool IsSettled(string table, string column) {
    var seen = false;
    foreach (var reading in _readings.Values) {
      if (reading.Fields.TryGetValue((table, column), out var field)) {
        if (field.State != SharedVectorFieldState.SHARED) {
          return false;
        }
        seen = true;
      }
    }
    return seen;
  }

  /// <summary>Whether the field was turned off and some rows still hold a reference, so it is read from either place.</summary>
  public static bool IsConvertingOut(string store, string table, string column) =>
    _readings.TryGetValue(store, out var reading)
    && reading.Fields.TryGetValue((table, column), out var field)
    && field.State == SharedVectorFieldState.CONVERTING_OUT;

  /// <summary>The read view to read <paramref name="table"/> through in <paramref name="store"/>, or null for the table.</summary>
  public static string? ViewOf(string store, string table) =>
    _readings.TryGetValue(store, out var reading) && reading.Views.TryGetValue(table, out var view) ? view : null;

  /// <summary>Whether any store has a table to read through its view, so a statement needs looking at.</summary>
  public static bool AnyView => _readings.Values.Any(r => r.Views.Count > 0);
}
