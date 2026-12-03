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

  /// <summary>
  /// The vector table of <paramref name="column"/> on the live table <paramref name="table"/> (bare names): named after
  /// the read model, so a store (#2773) finds the vector table its read model's name was given.
  /// </summary>
  public static string VectorTable(string table, string column) {
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    ArgumentException.ThrowIfNullOrWhiteSpace(column);
    var name = $"{Whizbang.Core.Perspectives.PerspectiveStoreNames.ContractOf(table)}__{column}_vectors";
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
    var bare = _unquote(liveTable[(dot + 1)..]);
    // The columns quoted, so one named by a reserved word reads (#2670); the vector table's name carries a prefix.
    return $"COALESCE({PgIdentifier.QuoteFolded(column)}, (SELECT wb_v.vector FROM {prefix}{VectorTable(bare, column)} wb_v "
      + $"WHERE wb_v.vector_hash = {PgIdentifier.QuoteFolded(column + "_hash")}))::real[]";
  }

  /// <summary>
  /// A promoted vector column as a framework read selects it: from either place when the field is shared, or turned off
  /// with some rows still holding a reference in <paramref name="database"/> (#2631, which
  /// <see cref="Whizbang.Core.Perspectives.SharedVectorFields"/> says); otherwise the column itself. Both as components.
  /// </summary>
  /// <param name="column">The promoted column; a vector.</param>
  /// <param name="database">The database the read runs in.</param>
  /// <param name="liveTable">The live table, as the statement names it (optionally schema-qualified and quoted).</param>
  /// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorColumnsTests.cs</tests>
  public static string SelectVector(Whizbang.Core.Perspectives.SplitPhysicalColumn column, string database, string liveTable) {
    ArgumentException.ThrowIfNullOrWhiteSpace(liveTable);
    var dot = liveTable.LastIndexOf('.');
    var schema = dot < 0 ? null : _unquote(liveTable[..dot]);
    var table = _unquote(liveTable[(dot + 1)..]);
    var bothPlaces = column.IsSharedVector || Whizbang.Core.Perspectives.SharedVectorFields.IsConvertingOut(
      Whizbang.Core.Perspectives.SharedVectorFields.Store(database, schema), table, column.Name);
    return bothPlaces ? Select(column.Name, liveTable) : PgIdentifier.QuoteFolded(column.Name) + "::real[]";
  }

  private static string _unquote(string identifier) =>
    identifier.Length >= 2 && identifier[0] == '"' && identifier[^1] == '"' ? identifier[1..^1] : identifier;
}
