// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The convergence eras' digest-repair upgrade (<see cref="EraFixtures.DigestRepairUpgrade"/>) replays migrations on a store
/// that never ran them. A replayed file defines objects a later migration may redefine, and a store that runs the upgrade
/// for real runs that later migration after it; a replay that stops short leaves the harness on a definition production
/// no longer runs (1319's walk over 1621's, #3237; 1319's group check and give-back over 1442's). So the replay must end
/// every object it defines on that object's last word.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
[Category("Integration")]
[Category("Shard5")]
public class EraFixturesUpgradeReplayTests {
  [Test]
  public async Task TheDigestRepairUpgrade_EndsEveryObjectItDefines_OnItsLastWordAsync() {
    var migrations = new PostgresMigrationProvider().GetMigrations();
    var objects = migrations.ToDictionary(m => m.Name, m => MigrationObjectExtractor.Extract(m.Sql).Objects, StringComparer.Ordinal);
    var replayed = EraFixtures.DigestRepairUpgrade.ToHashSet(StringComparer.Ordinal);
    var lastWord = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var migration in migrations) {
      foreach (var obj in objects[migration.Name]) {
        lastWord[obj] = migration.Name;
      }
    }

    var missed = replayed.SelectMany(name => objects[name])
      .Distinct(StringComparer.Ordinal)
      .Where(obj => !replayed.Contains(lastWord[obj]))
      .Select(obj => $"{obj} (last word {lastWord[obj]})")
      .Order(StringComparer.Ordinal)
      .ToList();

    await Assert.That(replayed).Contains("1442_TheEpochGridIsComputedOnce").And.Contains("1621_TheRemovedRowAuditIsPacedByTheRowsItChecks")
      .Because("1442 redefines 1319's group check and give-back, and 1621 its walk");
    await Assert.That(missed).IsEmpty()
      .Because("a replayed object whose last definition is not replayed leaves the harness on a definition production no longer runs");
  }
}
