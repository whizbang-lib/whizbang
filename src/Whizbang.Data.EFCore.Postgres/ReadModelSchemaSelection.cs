// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Picks the generated schema SQL of the read models a caller names (#2774): the statements the schema pass runs for
/// each one's table, which build the table, its indexes, and any side table and view its storage layout declares.
/// Called by the generated <c>CreateWhizbangReadModelSchemaAsync</c>, so a test gets exactly the schema the runtime
/// builds for the models it names, and nothing it did not name.
/// </summary>
/// <docs>operations/testing/read-model-sql#creating-the-real-schema</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadModelSchemaSelectionTests.cs</tests>
public static class ReadModelSchemaSelection {
  /// <summary>The schema SQL of each named model's table, once per table, in the order the models are named.</summary>
  /// <param name="models">The read models to create.</param>
  /// <param name="readModels">The context's read models and their tables, as the generator emits them.</param>
  /// <param name="entries">The context's per-table schema SQL, as the generator emits it.</param>
  /// <param name="contextName">The context's name, for the error when a model is not one of its read models.</param>
  /// <returns>The statements to apply.</returns>
  /// <exception cref="ArgumentException">A named model is not a read model of the context.</exception>
  /// <exception cref="InvalidOperationException">A read model's table has no generated schema.</exception>
  public static IReadOnlyList<string> Select(
      IEnumerable<Type> models,
      IReadOnlyList<(Type Model, string Table)> readModels,
      IReadOnlyList<(string Name, string Sql)> entries,
      string contextName) {
    ArgumentNullException.ThrowIfNull(models);
    ArgumentNullException.ThrowIfNull(readModels);
    ArgumentNullException.ThrowIfNull(entries);
    var statements = new List<string>();
    var tables = new HashSet<string>(StringComparer.Ordinal);
    foreach (var model in models) {
      var table = _tableOf(model, readModels)
        ?? throw new ArgumentException(
          $"{Whizbang.Core.TypeNameFormatter.ForLog(model)} is not the read model of any perspective of {contextName}.", nameof(models));
      if (!tables.Add(table)) {
        continue;
      }
      var sql = _sqlOf(table, entries)
        ?? throw new InvalidOperationException($"The read model table {table} of {contextName} has no generated schema.");
      statements.Add(sql);
    }
    return statements;
  }

  private static string? _tableOf(Type model, IReadOnlyList<(Type Model, string Table)> readModels) {
    foreach (var (candidate, table) in readModels) {
      if (candidate == model) {
        return table;
      }
    }
    return null;
  }

  private static string? _sqlOf(string table, IReadOnlyList<(string Name, string Sql)> entries) {
    foreach (var (name, sql) in entries) {
      if (string.Equals(name, table, StringComparison.Ordinal)) {
        return sql;
      }
    }
    return null;
  }
}
