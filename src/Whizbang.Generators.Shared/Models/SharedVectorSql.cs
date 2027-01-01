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

  /// <summary>
  /// The deprecated read alias of a read model with a shared field (#2629's read view): <c>&lt;table&gt;__read</c>, within
  /// the identifier limit. Since #2773 it reads the read contract, and refuses writes once the window closes.
  /// </summary>
  public static string View(string table) => PostgresIdentifiers.WithinLimit($"{table}__read");

  /// <summary>
  /// The view an EF Core context maps a row with a shared field to (#2773, owner decision D3): <c>&lt;table&gt;__rw</c>,
  /// within the identifier limit. It reads each shared vector where it is and writes through to the store; only the
  /// framework writes it.
  /// </summary>
  public static string WriteView(string table) => PostgresIdentifiers.WithinLimit($"{table}__rw");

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
  /// <param name="store">The read model's store (#2773), unqualified: the table the field's rows are in.</param>
  /// <param name="contract">The read model's contract name, which the vector table and the views are named after.</param>
  /// <param name="field">The shared field.</param>
  /// <param name="indexName">The name of its declared vector index, used when it declares one.</param>
  public static string Wire(string schemaPrefix, string store, string contract, PhysicalFieldInfo field, string indexName) {
    var index = IndexUsing(field);
    var dimensions = (field.VectorDimensions ?? 0).ToString(CultureInfo.InvariantCulture);
    var indexArguments = index is null ? "NULL, NULL" : $"'{indexName}', '{index}'";
    return $"SELECT {schemaPrefix}wh_share_vector_field('{store}', '{field.ColumnName}', '{VectorTable(contract, field.ColumnName)}', "
      + $"{dimensions}, '{WriteView(contract)}', {indexArguments});";
  }

  /// <summary>
  /// The call that (re)defines a read model's contract view over its store (#2773), last in the model's DDL, qualified
  /// with <paramref name="schemaPrefix"/>.
  /// </summary>
  /// <param name="schemaPrefix">The prefix the function is called with.</param>
  /// <param name="store">The read model's store, unqualified.</param>
  /// <param name="contract">The read model's contract name.</param>
  /// <param name="hasSharedField">Whether the model declares a shared vector field, which keeps its deprecated
  /// <see cref="View"/> alias.</param>
  /// <docs>fundamentals/perspectives/read-contract</docs>
  public static string DefineContract(string schemaPrefix, string store, string contract, bool hasSharedField) =>
    $"SELECT {schemaPrefix}wh_define_read_contract('{store}', '{contract}', {(hasSharedField ? $"'{View(contract)}'" : "NULL")});";

  /// <summary>The index on a shared field's reference column, which the foreign key's checks and the read view join on.</summary>
  public static string HashIndex(string indexName, string qualifiedTable, string column) =>
    $"CREATE INDEX IF NOT EXISTS {indexName} ON {qualifiedTable} ({PostgresIdentifiers.QuoteFolded(HashColumn(column))});";
}
