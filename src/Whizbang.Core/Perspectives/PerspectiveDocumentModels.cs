// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Whizbang.Core.Perspectives;

/// <summary>A perspective table and the model type its <c>data</c> document holds.</summary>
/// <param name="Table">The perspective table, unqualified.</param>
/// <param name="Model">The model type.</param>
/// <docs>fundamentals/perspectives/stored-form-migrations#declared-names</docs>
public sealed record PerspectiveDocumentModel(string Table, Type Model);

/// <summary>
/// The model type each perspective table stores, as the host's assemblies registered them at load. The
/// driver-neutral schema generator emits a <c>[ModuleInitializer]</c> in each assembly that declares perspectives,
/// with a <see langword="typeof"/> per table, so a driver that has no model of its own (the Dapper driver) can read a
/// table's declared JSON names from the serializer's metadata for that type, with no reflection (#1874).
/// </summary>
/// <docs>fundamentals/perspectives/stored-form-migrations#declared-names</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveDocumentModelsTests.cs</tests>
public static class PerspectiveDocumentModels {
  private static readonly ConcurrentDictionary<string, Type> _models = new(StringComparer.Ordinal);
  private static readonly ConcurrentDictionary<Type, string> _tables = new();

  /// <summary>
  /// Registers the model <paramref name="table"/> stores, replacing any registered before. Called from generated
  /// module initializers; two perspectives of one model share its table, so the table is the key.
  /// </summary>
  /// <param name="table">The perspective table.</param>
  /// <param name="model">The model type.</param>
  public static void Register(string table, Type model) {
    ArgumentException.ThrowIfNullOrEmpty(table);
    ArgumentNullException.ThrowIfNull(model);
    _models[table] = model;
    _tables[model] = table;
  }

  /// <summary>
  /// Attempts to find the perspective table registered for <paramref name="model"/> (#3021).
  /// </summary>
  /// <param name="model">The perspective model type.</param>
  /// <param name="table">When this method returns, contains the table name if found; otherwise null.</param>
  /// <returns><c>true</c> if a table was registered for <paramref name="model"/>; otherwise <c>false</c>.</returns>
  /// <docs>fundamentals/perspectives/stored-form-migrations#declared-names</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveDocumentModelsTests.cs:TryGetTable_WhenRegistered_ReturnsTrueAndTableAsync</tests>
  public static bool TryGetTable(Type model, [NotNullWhen(true)] out string? table) {
    ArgumentNullException.ThrowIfNull(model);
    return _tables.TryGetValue(model, out table);
  }

  /// <summary>Every registered table and its model, as a new snapshot on each call.</summary>
  /// <returns>A snapshot of the registered tables and their models.</returns>
  public static IReadOnlyList<PerspectiveDocumentModel> GetRegistered() =>
    [.. _models.Select(m => new PerspectiveDocumentModel(m.Key, m.Value))];
}
