// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.SourceGuards;

/// <summary>
/// Gravity for schema names (#3535): a schema interpolated into SQL goes through the one identifier-quoting helper
/// (<c>PgIdentifier.Quote</c>), so a schema named by a reserved word, or with upper-case letters or special characters,
/// is the schema that was created. A variable named <c>schema</c> holds the bare name, so writing
/// <c>{schema}.wh_inbox</c> or <c>\"{schema}\".wh_inbox</c> into a string is refused here; the quoted name is held in a
/// variable that says so (<c>quotedSchema</c>) or written as <c>{PgIdentifier.Quote(schema)}</c>.
/// </summary>
/// <remarks>
/// The scan reads every C# file under <c>src</c> with comments removed. The allowlist holds the files that write the
/// bare name on purpose, each with its reason, and only shrinks: an entry that no longer matches fails.
/// </remarks>
/// <docs>operations/infrastructure/migrations#schema-names</docs>
public partial class SchemaIdentifierSourceGuardTests {
  private const string DISPLAY = "a name shown to a reader (a log line, a progress report, an error message), not SQL";

  private static readonly Dictionary<string, string> _allowlist = new(StringComparer.Ordinal) {
    ["src/Whizbang.Data.Postgres/Perspectives/DeclaredKeySpellingPass.cs"] = DISPLAY,
    ["src/Whizbang.Data.Postgres/EnumColumnRewriteSql.cs"] = DISPLAY + ": the text of a RAISE inside a string literal",
    ["src/Whizbang.Data.Postgres/PostgresTableArchiveStore.cs"] = "the archive location's name, a key compared as text",
    ["src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs"] = "a SQL comment naming the table a block creates",
  };

  // {schema}.x or {_schema}.x, and the hand-quoted \"{schema}\".x; a doubled brace ({{schema}}) is a raw-string literal
  // brace, not an interpolation.
  [GeneratedRegex(@"(?<!\{)\{_?schema\}\.|\\""\{_?schema\}\\""\.")]
  private static partial Regex _bareSchema();

  [GeneratedRegex(@"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
  private static partial Regex _comments();

  [Test]
  public async Task NoStatement_NamesASchemaBare_SourceGuardAsync() {
    var offenders = SourceTree.Repository.Read("src", "*.cs", path => !_allowlist.ContainsKey(path))
      .Where(file => _bareSchema().IsMatch(_comments().Replace(file.Text, string.Empty)))
      .Select(file => file.Path)
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("a schema is written into SQL as {PgIdentifier.Quote(schema)} or from a variable named quotedSchema: "
             + string.Join(", ", offenders));
  }

  [Test]
  public async Task TheGuard_FindsABareAndAHandQuotedSchema_AndLeavesTheQuotedFormsAsync() {
    await Assert.That(_bareSchema().IsMatch("$\"SELECT 1 FROM {schema}.wh_inbox\"")).IsTrue();
    await Assert.That(_bareSchema().IsMatch("$\"SELECT 1 FROM {_schema}.wh_inbox\"")).IsTrue();
    await Assert.That(_bareSchema().IsMatch("$\"SELECT 1 FROM \\\"{schema}\\\".wh_inbox\"")).IsTrue();
    await Assert.That(_bareSchema().IsMatch("$\"SELECT 1 FROM {PgIdentifier.Quote(schema)}.wh_inbox\"")).IsFalse();
    await Assert.That(_bareSchema().IsMatch("$\"SELECT 1 FROM {quotedSchema}.wh_inbox\"")).IsFalse();
    await Assert.That(_bareSchema().IsMatch("$$\"\"\"SELECT 1 FROM {{schema}}.wh_inbox\"\"\"")).IsFalse();
    await Assert.That(_bareSchema().IsMatch(_comments().Replace("// FROM {schema}.wh_inbox", string.Empty))).IsFalse();
  }

  [Test]
  public async Task EveryAllowlistEntry_StillMatchesAsync() {
    var sources = SourceTree.Repository.Read("src", "*.cs", _allowlist.ContainsKey)
      .ToDictionary(file => file.Path, file => _comments().Replace(file.Text, string.Empty), StringComparer.Ordinal);

    var stale = _allowlist.Keys.Where(path => !sources.TryGetValue(path, out var code) || !_bareSchema().IsMatch(code)).ToList();

    await Assert.That(stale).IsEmpty()
      .Because("an allowlist only shrinks: remove an entry once its file no longer writes the bare name: " + string.Join(", ", stale));
  }
}
