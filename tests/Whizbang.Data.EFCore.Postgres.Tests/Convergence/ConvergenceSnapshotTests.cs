// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The convergence snapshot (#3010): the export an operator runs, scrubbed, and the load that replays it. A pair exported
/// and loaded into fresh stores reaches the verdict it reached where it was taken, and the export holds no payload, no type,
/// tenant or service name, while equal names alias equally on both sides.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#exporting-a-snapshot</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceSnapshotTests : EFCoreTestBase {
  private const string SALT = "convergence-snapshot-test-salt";

  [Test]
  public async Task APairExportedAndLoaded_ReachesTheVerdictItReachedWhereItWasTakenAsync() {
    string originSnapshot;
    string consumerSnapshot;
    ConvergenceResult taken;
    // Exported as built, then run: the replay starts from exactly the state the original run started from.
    await using (var pair = await ConvergenceScenarios.StreamArchivedBeforeItsHistoryArrivedAsync(ConnectionString, DbContextOptions)) {
      originSnapshot = await ConvergenceSnapshot.ExportAsync(pair.Harness.Origin, SALT, SnapshotMode.Raw);
      consumerSnapshot = await ConvergenceSnapshot.ExportAsync(pair.Harness.Consumer, SALT, SnapshotMode.Raw);
      taken = await ConvergenceRunner.RunAsync(pair);
    }

    await using var replayed = await ConvergencePair.FromSnapshotAsync("replayed", ConnectionString, DbContextOptions,
      originSnapshot, consumerSnapshot, o => o.MaxAuditWindowSequences = 10);
    var result = await ConvergenceRunner.RunAsync(replayed);

    await Assert.That(result.Verdict).IsEqualTo(taken.Verdict).Because($"where it was taken:\n{taken.Report}\nreplayed:\n{result.Report}");
    await Assert.That(_kinds(result.Census)).IsEqualTo(_kinds(taken.Census))
      .Because("the same events block, for the same reasons");
    await Assert.That(result.Census.Seal).IsEqualTo(taken.Census.Seal);
  }

  [Test]
  public async Task TheExport_HoldsNoPayloadOrName_AndAliasesEqualNamesEquallyOnBothSidesAsync() {
    await using var pair = await ConvergenceScenarios.StreamArchivedBeforeItsHistoryArrivedAsync(ConnectionString, DbContextOptions);
    var type = ConvergenceEmit.TypeOf<EntryAppended>();

    var origin = await ConvergenceSnapshot.ExportAsync(pair.Harness.Origin, SALT, SnapshotMode.Raw);
    var consumer = await ConvergenceSnapshot.ExportAsync(pair.Harness.Consumer, SALT, SnapshotMode.Raw);

    foreach (var (side, text) in new[] { ("origin", origin), ("consumer", consumer) }) {
      await Assert.That(text.Contains("wh_event_store", StringComparison.Ordinal)).IsTrue().Because($"precondition: the {side} exported its events");
      foreach (var name in new[] { "Whizbang.Data.EFCore.Postgres.Tests", "EntryAppended", TwoServiceHarness.ORIGIN_NAME,
          TwoServiceHarness.CONSUMER_NAME, "\"entryId\"" }) {
        await Assert.That(text.Contains(name, StringComparison.OrdinalIgnoreCase)).IsFalse()
          .Because($"the {side}'s export must not hold '{name}': names are aliased and payloads are never exported");
      }
    }
    var originTypes = _eventTypes(origin);
    var consumerTypes = _eventTypes(consumer);
    await Assert.That(originTypes.Count).IsEqualTo(1).Because("precondition: the origin wrote one type of event");
    await Assert.That(consumerTypes.Intersect(originTypes).Count()).IsEqualTo(1)
      .Because($"{type} aliases to the same name on both sides, so the two sides still compare");
  }

  [Test]
  public async Task AnExportWithAnotherSalt_AliasesDifferentlyAsync() {
    await using var pair = await ConvergenceScenarios.StreamArchivedBeforeItsHistoryArrivedAsync(ConnectionString, DbContextOptions);

    var one = _eventTypes(await ConvergenceSnapshot.ExportAsync(pair.Harness.Origin, SALT, SnapshotMode.Raw));
    var other = _eventTypes(await ConvergenceSnapshot.ExportAsync(pair.Harness.Origin, SALT + "-other", SnapshotMode.Raw));

    await Assert.That(one.Intersect(other).Count()).IsEqualTo(0).Because("an alias is derived from the salt, so it cannot be looked up without it");
  }

  private static string _kinds(PairCensus census) =>
    string.Join(", ", census.Blockers.GroupBy(b => b.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));

  private static HashSet<string> _eventTypes(string snapshot) {
    var types = new HashSet<string>(StringComparer.Ordinal);
    foreach (var line in snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
      using var document = JsonDocument.Parse(line);
      if (document.RootElement.TryGetProperty("table", out var table) && table.GetString() == "wh_event_store") {
        types.Add(document.RootElement.GetProperty("row").GetProperty("event_type").GetString()!);
      }
    }
    return types;
  }
}
