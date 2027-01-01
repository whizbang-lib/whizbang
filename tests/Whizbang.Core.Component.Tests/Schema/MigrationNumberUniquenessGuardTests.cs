// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Schema;

/// <summary>
/// Every migration number names one migration (#3010). Two files under one number run in their name order, which reads
/// as an accident and has been one: 1176 shipped twice from two branches that merged on the same day. The collisions
/// that shipped before this guard keep their numbers, each listed here; a new one fails until one of the files is
/// renumbered (a shipped file through <c>MigrationFileRenames</c>, so a database that applied it under its old name does
/// not apply it again).
/// </summary>
/// <docs>contributors/data-engines/writing-migrations#numbering-and-order</docs>
[Category("Schema")]
public partial class MigrationNumberUniquenessGuardTests {
  /// <summary>The numbers two shipped migrations share, kept because renaming them gains nothing a database can see.</summary>
  private static readonly string[] _grandfathered = ["040", "042", "106", "200", "213", "410", "411", "557", "906", "994"];

  [GeneratedRegex(@"^(\d{3,})_.*\.sql$")]
  private static partial Regex _numbered();

  [Test]
  public async Task EveryMigrationNumber_NamesOneMigration_SaveTheCollisionsThatShippedBeforeTheGuardAsync() {
    var directory = Path.Combine(_repoRoot(), "src", "Whizbang.Data.Postgres", "Migrations");
    var numbers = Directory.EnumerateFiles(directory, "*.sql")
      .Select(Path.GetFileName)
      .Where(name => !name!.EndsWith(".down.sql", StringComparison.Ordinal))
      .Select(name => _numbered().Match(name!))
      .Where(m => m.Success)
      .GroupBy(m => m.Groups[1].Value, StringComparer.Ordinal)
      .ToList();
    var shared = numbers.Where(g => g.Count() > 1).Select(g => g.Key).Order(StringComparer.Ordinal).ToList();

    await Assert.That(numbers.Count).IsGreaterThan(500).Because("a positive control: the scan read the migrations");
    await Assert.That(shared.Except(_grandfathered).ToList()).IsEmpty()
      .Because("a migration number names one migration; renumber one of: " + string.Join(", ", shared.Except(_grandfathered)));
    await Assert.That(_grandfathered.Except(shared).ToList()).IsEmpty()
      .Because("a collision listed here no longer exists; remove it from the list");
  }

  private static string _repoRoot() {
    var dir = AppContext.BaseDirectory;
    while (!Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
      dir = Path.GetDirectoryName(dir) ?? throw new InvalidOperationException("The repository root was not found above " + AppContext.BaseDirectory);
    }
    return dir;
  }
}
