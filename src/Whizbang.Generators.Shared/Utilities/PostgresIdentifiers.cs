// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Whizbang.Generators.Shared.Utilities;

/// <summary>
/// Names a generator gives PostgreSQL objects, kept within what PostgreSQL will store.
/// </summary>
/// <remarks>
/// <para>
/// PostgreSQL does not refuse an identifier longer than 63 bytes; it truncates it. Two derived names
/// that differ only past that point therefore arrive as one, and <c>CREATE INDEX IF NOT EXISTS</c>
/// quietly skips the second: a long property declared both case-sensitive and case-insensitive got
/// one index, and a long table name made its <c>created_at</c> and <c>updated_at</c> indexes collide.
/// A name that would not fit keeps its first 54 characters and ends in a digest of the whole name, so
/// it stays unique and is the same on every run.
/// </para>
/// <para>
/// A name that already fits is returned unchanged, so no index anyone already has is renamed. For one
/// that did not fit, the new name differs from the truncated one PostgreSQL stored, and the schema
/// pass creates indexes through <c>wh_ensure_index</c>, which finds the existing index by its
/// definition and does not build a second.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspective-indexes</docs>
/// <tests>tests/Whizbang.Generators.Tests/PostgresIdentifiersTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/CompositeIndexNamingTests.cs</tests>
public static class PostgresIdentifiers {
  /// <summary>PostgreSQL's identifier limit (NAMEDATALEN - 1).</summary>
  public const int LIMIT = 63;

  /// <summary>
  /// <paramref name="name"/> as a quoted identifier, its own double quotes doubled.
  /// </summary>
  /// <param name="name">The identifier, unquoted, exactly as it is to be stored.</param>
  /// <returns>The identifier, quoted.</returns>
  public static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

  /// <summary>
  /// <paramref name="name"/> quoted as the identifier PostgreSQL stores for it written bare: ASCII letters folded to
  /// lower case, as the parser folds an unquoted name, then quoted, so a column named by a reserved word
  /// (<c>order</c>, <c>user</c>, <c>table</c>) is still a name to PostgreSQL (#2670).
  /// </summary>
  /// <remarks>
  /// Every promoted column a schema or a store writes into SQL goes through this. Folding keeps each column exactly
  /// the one an earlier release created and wrote with the name bare, so quoting changes no existing column, while
  /// the quotes make every name a property or a <c>ColumnName</c> can give a valid identifier.
  /// </remarks>
  /// <param name="name">The column name as declared.</param>
  /// <returns>The folded name, quoted.</returns>
  public static string QuoteFolded(string name) => Quote(Fold(name));

  /// <summary>
  /// <paramref name="name"/> as PostgreSQL stores it written bare: ASCII letters folded to lower case, as the parser
  /// folds an unquoted name, and every other character kept.
  /// </summary>
  /// <param name="name">The identifier as declared.</param>
  /// <returns>The folded identifier, unquoted.</returns>
  public static string Fold(string name) {
    var folded = new System.Text.StringBuilder(name.Length);
    foreach (var c in name) {
      folded.Append(c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c);
    }
    return folded.ToString();
  }

  /// <summary>
  /// The column a promoted property is stored in: its declared <c>ColumnName</c>, else the snake_case of the property,
  /// folded as PostgreSQL folds a bare name (#2686).
  /// </summary>
  /// <remarks>
  /// Every generator reads a promoted property's column through this, so the schema that creates the column, the EF
  /// model that maps it, the registrations that route queries and writes to it and the indexes over it all name the
  /// one column PostgreSQL stored. The declared case never matters: <c>OrderTotal</c> is the column <c>ordertotal</c>,
  /// which is what a schema writing the name bare always created.
  /// </remarks>
  /// <param name="declared">The <c>ColumnName</c> the attribute declares, or <c>null</c>.</param>
  /// <param name="propertyName">The property's name.</param>
  /// <returns>The column name, folded and unquoted.</returns>
  public static string ColumnName(string? declared, string propertyName) =>
    Fold(declared ?? NamingConventionUtilities.ToSnakeCase(propertyName));

  /// <summary>
  /// <paramref name="name"/> as it is when it fits, or shortened with a stable digest suffix when it
  /// does not.
  /// </summary>
  /// <param name="name">The derived name.</param>
  /// <returns>A name of at most <see cref="LIMIT"/> characters.</returns>
  public static string WithinLimit(string name) {
    if (name.Length <= LIMIT) {
      return name;
    }

    var suffix = "_" + StableHash(name).ToString("x8", CultureInfo.InvariantCulture);

    // A range rather than Substring's two arguments; the project targets the generator's
    // netstandard2.0, where string.Concat has no span overload, so this stays a string.
    return name[..(LIMIT - suffix.Length)] + suffix;
  }

  /// <summary>A hash that is the same on every run.</summary>
  /// <remarks>
  /// FNV-1a rather than <c>string.GetHashCode</c>, which is randomized per process: a generator has
  /// to emit identical output for identical input, or every build looks like a change to the
  /// incremental cache and to anything comparing generated files.
  /// </remarks>
  /// <param name="value">The text to hash.</param>
  /// <returns>The 32-bit FNV-1a hash.</returns>
  public static uint StableHash(string value) {
    var hash = 2166136261u;

    foreach (var c in value) {
      hash = (hash ^ c) * 16777619u;
    }

    return hash;
  }
}
