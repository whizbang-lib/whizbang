// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Generators.Shared.Models;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// Parity guard: the Dapper driver orders its migrations at run time and the EF Core generator orders them at build
/// time, with two copies of one rule because the generator runs as an analyzer and cannot be referenced at run time.
/// Both drivers must run the same migrations in the same order, so the two copies must agree on every pair of names.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/MigrationFileOrder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators.Shared/Models/MigrationResourceOrder.cs</code-under-test>
[Category("Shard3")]
public class MigrationFileOrderParityTests {
  [Test]
  public async Task BothDrivers_OrderEveryPairOfNamesTheSameWayAsync() {
    string[] names = [.. new PostgresMigrationProvider().GetMigrations().Select(m => m.Name + ".sql").Take(60),
      "1006_A.sql", "1006_B.sql", "993_A.sql", "0993_A.sql", "99_A.sql", "1000_A.sql", "README.sql", "-first.sql",
      "/repo/Migrations/1006_A.sql", @"C:\repo\Migrations\993_A.sql"];
    var disagreements = new List<string>();

    foreach (var x in names) {
      foreach (var y in names) {
        if (Math.Sign(MigrationFileOrder.Instance.Compare(x, y)) != Math.Sign(MigrationResourceOrder.Instance.Compare(x, y))) {
          disagreements.Add($"{x} vs {y}");
        }
      }
    }

    await Assert.That(disagreements).IsEmpty();
    await Assert.That(Math.Sign(MigrationFileOrder.Instance.Compare("1006_A.sql", "993_A.sql"))).IsEqualTo(1)
      .Because("a positive control: the rule being compared is the numeric one");
  }
}
