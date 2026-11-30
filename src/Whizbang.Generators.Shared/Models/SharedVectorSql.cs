// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// The names and statements of a <c>[VectorField(Shared = true)]</c> field (#2629), one source for both drivers' schema
/// generators, the EF Core model configuration and the runner, so the table the schema wires is the one every writer
/// and reader names.
/// </summary>
/// <remarks>
/// The wiring itself is migration 770's <c>wh_share_vector_field</c>: the vector table, its declared index, the
/// reference column and its foreign key, the sharing trigger and the read view. A generator emits one call per shared
/// field, after every column of the table exists (the view reads them), and the index on the reference column, which
/// the managed-object manifest declares because it is on the perspective table.
/// </remarks>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <tests>tests/Whizbang.Generators.Tests/SharedVectorFieldGenerationTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/SharedVectorSqlTests.cs</tests>
public static class SharedVectorSql {
  /// <summary>
  /// The EF Core annotation that records the table of a row mapped to its read view: the table the framework's own SQL
  /// addresses (a version read, a set-based write, a rebuild's redirect).
  /// </summary>
  public const string TABLE_ANNOTATION = "Whizbang:PerspectiveTable";

  /// <summary>The column of the perspective table that holds a shared field's reference: its column plus <c>_hash</c>.</summary>
  public static string HashColumn(string column) => column + "_hash";

  /// <summary>The vector table of a shared field: <c>&lt;table&gt;__&lt;column&gt;_vectors</c>, within the identifier limit.</summary>
  public static string VectorTable(string table, string column) => PostgresIdentifiers.WithinLimit($"{table}__{column}_vectors");

  /// <summary>The read view of a table with a shared field: <c>&lt;table&gt;__read</c>, within the identifier limit.</summary>
  public static string View(string table) => PostgresIdentifiers.WithinLimit($"{table}__read");

  /// <summary>
  /// The <c>USING</c> clause of a shared field's declared vector index, on the vector table's <c>vector</c> column, or
  /// null when the field declares none (or an index type the generator cannot name).
  /// </summary>
  public static string? IndexUsing(PhysicalFieldInfo field) {
    if (field?.IsIndexed != true) {
      return null;
    }
    var method = field.VectorIndexType switch {
      GeneratorVectorIndexType.HNSW => "hnsw",
      GeneratorVectorIndexType.IVFFlat => "ivfflat",
      _ => null,
    };
    if (method is null) {
      return null;
    }
    var opclass = field.VectorDistanceMetric switch {
      GeneratorVectorDistanceMetric.L2 => "vector_l2_ops",
      GeneratorVectorDistanceMetric.InnerProduct => "vector_ip_ops",
      _ => "vector_cosine_ops",
    };
    var with = field.VectorIndexType == GeneratorVectorIndexType.IVFFlat && field.VectorIndexLists is { } lists
      ? $" WITH (lists = {lists.ToString(CultureInfo.InvariantCulture)})"
      : "";
    return $"USING {method} (vector {opclass}){with}";
  }

  /// <summary>
  /// The call that wires a shared field, qualified with <paramref name="schemaPrefix"/> (empty for an unqualified call,
  /// <c>"schema".</c> otherwise).
  /// </summary>
  /// <param name="schemaPrefix">The prefix the function is called with.</param>
  /// <param name="table">The perspective table, unqualified.</param>
  /// <param name="field">The shared field.</param>
  /// <param name="indexName">The name of its declared vector index, used when it declares one.</param>
  public static string Wire(string schemaPrefix, string table, PhysicalFieldInfo field, string indexName) {
    var index = IndexUsing(field);
    var dimensions = (field.VectorDimensions ?? 0).ToString(CultureInfo.InvariantCulture);
    var indexArguments = index is null ? "NULL, NULL" : $"'{indexName}', '{index}'";
    return $"SELECT {schemaPrefix}wh_share_vector_field('{table}', '{field.ColumnName}', '{VectorTable(table, field.ColumnName)}', "
      + $"{dimensions}, '{View(table)}', {indexArguments});";
  }

  /// <summary>The index on a shared field's reference column, which the foreign key's checks and the read view join on.</summary>
  public static string HashIndex(string indexName, string qualifiedTable, string column) =>
    $"CREATE INDEX IF NOT EXISTS {indexName} ON {qualifiedTable} ({PostgresIdentifiers.QuoteFolded(HashColumn(column))});";
}
