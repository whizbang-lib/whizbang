// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>
/// How a store that reads a perspective row with SQL reads a <c>[VectorField(Shared = true)]</c> column (#2629): the
/// row's column is empty once written, and its reference names the vector in the field's vector table.
/// </summary>
/// <remarks>
/// The vector table's name is the schema generators' (<c>SharedVectorSql.VectorTable</c>), repeated because a runtime
/// assembly cannot use a generator's: <c>&lt;table&gt;__&lt;column&gt;_vectors</c> as it is when it fits, otherwise its
/// first 54 characters and a 32-bit FNV-1a digest of the whole. A test fails when the two differ. It is derived from the
/// live table, which a rebuild's shadow table shares its vector tables with.
/// </remarks>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorColumnsTests.cs</tests>
public static class SharedVectorColumns {
  private const int IDENTIFIER_LIMIT = 63;

  /// <summary>The vector table of <paramref name="column"/> on the live table <paramref name="table"/> (bare names).</summary>
  public static string VectorTable(string table, string column) {
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    ArgumentException.ThrowIfNullOrWhiteSpace(column);
    var name = $"{table}__{column}_vectors";
    if (name.Length <= IDENTIFIER_LIMIT) {
      return name;
    }
    var hash = 2166136261u;
    foreach (var c in name) {
      hash = (hash ^ c) * 16777619u;
    }
    var suffix = "_" + hash.ToString("x8", CultureInfo.InvariantCulture);
    return name[..(IDENTIFIER_LIMIT - suffix.Length)] + suffix;
  }

  /// <summary>
  /// The select expression of a shared vector column: the vector the row's reference names, or the row's own column
  /// while a conversion has not yet moved it, as the model's components (<c>real[]</c>).
  /// </summary>
  /// <param name="column">The field's column, a plain identifier.</param>
  /// <param name="liveTable">
  /// The live perspective table, bare or qualified (<c>schema.table</c>, either part quoted); the vector table is
  /// qualified as it is.
  /// </param>
  public static string Select(string column, string liveTable) {
    ArgumentException.ThrowIfNullOrWhiteSpace(liveTable);
    var dot = liveTable.LastIndexOf('.');
    var prefix = liveTable[..(dot + 1)];
    var last = liveTable[(dot + 1)..];
    var bare = last.Length >= 2 && last[0] == '"' && last[^1] == '"' ? last[1..^1] : last;
    return $"COALESCE({column}, (SELECT wb_v.vector FROM {prefix}{VectorTable(bare, column)} wb_v "
      + $"WHERE wb_v.vector_hash = {column}_hash))::real[]";
  }
}
