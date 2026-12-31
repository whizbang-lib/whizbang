// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// A new migration never adds a column with its default in the same statement (#3442): PostgreSQL then keeps the value in
/// the catalog and leaves the older rows without it, which pg_squeeze indexed as empty. The column is added empty, given
/// its default for new rows, filled in small batches, and only then marked required.
/// </summary>
/// <docs>contributors/data-engines/writing-migrations</docs>
[Category("Migrations")]
[Category("Shard4")]
public partial class MigrationAddedColumnGuardTests {
  /// <summary>The highest-numbered migration that shipped before this rule; it and every earlier file are frozen.</summary>
  private const int LAST_SHIPPED_MIGRATION = 1836;

  [GeneratedRegex(@"--[^\n]*|/\*.*?\*/", RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
  private static partial Regex _comments();

  // From the column's name up to the next action of the statement (another ADD, an ALTER COLUMN) or its end.
  [GeneratedRegex(@"\bADD\s+(?:COLUMN\s+)?(?!CONSTRAINT\b|PRIMARY\b|UNIQUE\b|CHECK\b|FOREIGN\b|EXCLUDE\b)(?:IF\s+NOT\s+EXISTS\s+)?(?<column>[\w""]+)\s(?:(?!\b(?:ADD|ALTER)\s|;).)*?\bDEFAULT\b",
    RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
  private static partial Regex _addedWithDefault();

  private static List<string> _columnsAddedWithADefault(string sql) =>
    [.. _addedWithDefault().Matches(_comments().Replace(sql, "")).Select(static m => m.Groups["column"].Value)];

  [Test]
  public async Task NoNewMigration_AddsAColumnWithItsDefaultAsync() {
    var offenders = new PostgresMigrationProvider(typeof(PostgresMigrationProvider).Assembly, "__SCHEMA__").GetMigrations()
      .Where(static m => int.Parse(m.Name.AsSpan(0, m.Name.IndexOf('_')), CultureInfo.InvariantCulture) > LAST_SHIPPED_MIGRATION)
      .SelectMany(static m => _columnsAddedWithADefault(m.Sql).Select(c => $"{m.Name}: {c}"))
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("a default added with the column is never written into the older rows; add the column empty, SET DEFAULT, "
        + "fill the older rows in small batches, then SET NOT NULL (Migrations/README.md, rule 15)");
  }

  [Test]
  [Arguments("ALTER TABLE __SCHEMA__.wh_x ADD COLUMN IF NOT EXISTS k INT NOT NULL DEFAULT 0;", "k")]
  [Arguments("alter table __SCHEMA__.wh_x\n  add column a text,\n  add column b int default 1;", "b")]
  [Arguments("ALTER TABLE __SCHEMA__.wh_x ADD k BOOLEAN DEFAULT false;", "k")]
  [Arguments("ALTER TABLE __SCHEMA__.wh_x ADD COLUMN k INT; ALTER TABLE __SCHEMA__.wh_x ALTER COLUMN k SET DEFAULT 0;", "")]
  [Arguments("ALTER TABLE __SCHEMA__.wh_x ADD COLUMN k INT, ALTER COLUMN k SET DEFAULT 0;", "")]
  [Arguments("-- ADD COLUMN k INT DEFAULT 0\nCREATE TABLE IF NOT EXISTS __SCHEMA__.wh_x (k INT NOT NULL DEFAULT 0);", "")]
  [Arguments("ALTER TABLE __SCHEMA__.wh_x ADD CONSTRAINT c CHECK (k IS NOT NULL), ALTER COLUMN k SET DEFAULT 0;", "")]
  public async Task TheRule_ReadsWhichColumnsAreAddedWithADefaultAsync(string sql, string expected) =>
    await Assert.That(string.Join(',', _columnsAddedWithADefault(sql))).IsEqualTo(expected);
}
