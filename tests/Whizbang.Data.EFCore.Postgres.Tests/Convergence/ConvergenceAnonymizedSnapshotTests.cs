// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Anonymized convergence snapshots (owner's decision on #3010, option C). An anonymized export remaps every id, name and
/// time and recomputes every digest over the remapped ids, so it may be committed: it holds no id of its source and replays
/// to the verdict the source reaches. A pair whose verdict depends on values no remap can recompute (carried folds of cut,
/// purged or archived history, derived composite-child ids) is refused by name; those shapes are covered by synthetic
/// scenarios instead. A raw export stays possible for local diagnosis, and must never enter the repository.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#snapshot-policy</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public partial class ConvergenceAnonymizedSnapshotTests : EFCoreTestBase {
  private const string SALT = "convergence-anonymized-test-salt";

  [Test]
  public async Task AnAnonymizedExport_ReplaysToTheVerdictOfTheRawOne_AndHoldsNoIdOfItsSourceAsync() {
    string rawOrigin, rawConsumer, origin, consumer;
    await using (var pair = await ConvergenceScenarios.SealReAnswerOlderThanTheDeduplicationWindowAsync(ConnectionString, DbContextOptions)) {
      rawOrigin = await ConvergenceSnapshot.ExportAsync(pair.Harness.Origin, SALT, SnapshotMode.Raw);
      rawConsumer = await ConvergenceSnapshot.ExportAsync(pair.Harness.Consumer, SALT, SnapshotMode.Raw);
      origin = await ConvergenceSnapshot.ExportAsync(pair.Harness.Origin, SALT, SnapshotMode.Anonymized);
      consumer = await ConvergenceSnapshot.ExportAsync(pair.Harness.Consumer, SALT, SnapshotMode.Anonymized);
    }

    var sourceIds = _ids(rawOrigin).Concat(_ids(rawConsumer)).Where(id => id != Guid.Empty).ToHashSet();
    var leaked = sourceIds.Where(id => origin.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)
      || consumer.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)).ToList();
    await Assert.That(sourceIds.Count).IsGreaterThan(30).Because("precondition: the source holds events, streams and services");
    await Assert.That(leaked.Count).IsEqualTo(0).Because("no id of the source appears in the anonymized files: " + string.Join(", ", leaked));
    await Assert.That(ConvergenceSnapshot.IsAnonymized(origin) && ConvergenceSnapshot.IsAnonymized(consumer)).IsTrue();

    ConvergenceResult raw;
    await using (var replayed = await ConvergencePair.FromSnapshotAsync("raw", ConnectionString, DbContextOptions, rawOrigin, rawConsumer,
      _asTheScenarioRuns)) {
      raw = await ConvergenceRunner.RunAsync(replayed);
    }
    await using var anonymized = await ConvergencePair.FromSnapshotAsync("anonymized", ConnectionString, DbContextOptions, origin, consumer,
      _asTheScenarioRuns);
    var result = await ConvergenceRunner.RunAsync(anonymized);

    await Assert.That(result.Verdict).IsEqualTo(raw.Verdict).Because($"raw:\n{raw.Report}\nanonymized:\n{result.Report}");
    await Assert.That(result.Census.Seal).IsEqualTo(raw.Census.Seal);
    // The scenario's shape: one event missing, a bulk threshold of one, so the origin redelivers the whole window, events
    // the consumer already stores among them. Since #3007 the inbox drops those as the duplicates they are, so the shape is
    // read from what was redelivered, not from dispatchable work.
    await Assert.That(anonymized.Harness.Redelivered.Count).IsGreaterThan(1)
      .Because("precondition: the replay meets the shape the scenario reproduces (a whole window redelivered over history "
        + "the consumer stores), so the equal verdicts compare something");
    await Assert.That(anonymized.Harness.DispatchableRedeliveries).IsEmpty()
      .Because("#3007: history the consumer already stores never becomes dispatchable work, on a replayed pair too");
  }

  /// <summary>The blocked shapes, each with what its refusal must name.</summary>
  public static IEnumerable<Func<(string Scenario, string Names)>> BlockedShapes() => [
    () => ("purged-before-positions-kept", "carried folds"),
    () => ("stream-archived-before-its-history-arrived", "carried folds"),
    () => ("legacy-children-placed-under-their-legacy-ids", "derived composite-child ids"),
  ];

  [Test]
  [MethodDataSource(nameof(BlockedShapes))]
  public async Task AnAnonymizedExport_OfAShapeNoRemapCanRecompute_IsRefused_NamingWhatBlockedItAsync(string scenario, string names) {
    await using var pair = await ConvergenceScenarios.All.Single(s => s.Name == scenario).BuildAsync(ConnectionString, DbContextOptions);

    PostgresException? refused = null;
    foreach (var store in new[] { pair.Harness.Origin, pair.Harness.Consumer }) {
      try {
        _ = await ConvergenceSnapshot.ExportAsync(store, SALT, SnapshotMode.Anonymized);
      } catch (PostgresException ex) when (ex.MessageText.Contains("refusing an anonymized export", StringComparison.Ordinal)) {
        refused ??= ex;
      }
    }

    await Assert.That(refused).IsNotNull().Because($"{scenario}: a value no remap can recompute blocks a committable file");
    await Assert.That(refused!.MessageText).Contains(names);
    await Assert.That(ConvergenceScenarios.All.Any(s => s.Name == scenario)).IsTrue()
      .Because("every blocked shape is covered by a synthetic scenario built from real types with fresh ids");
  }

  [Test]
  public async Task NoRawSnapshot_IsEverInTheRepository_AndEveryCommittedOneIsAnonymizedAsync() {
    var root = IntegrityEraMatrixGuardTests.RepositoryRoot();
    var offenders = new List<string>();
    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
      if (file.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
          || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
          || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
          || !(file.EndsWith(".ndjson", StringComparison.Ordinal) || file.EndsWith(".jsonl", StringComparison.Ordinal))) {
        continue;
      }
      using var reader = new StreamReader(file);
      var first = await reader.ReadLineAsync() ?? "";
      if (!first.Contains("\"manifest\"", StringComparison.Ordinal)) {
        continue;
      }
      using var manifest = JsonDocument.Parse(first);
      var m = manifest.RootElement.GetProperty("manifest");
      if (!m.TryGetProperty("anonymized", out var anonymized) || !anonymized.GetBoolean()) {
        offenders.Add(Path.GetRelativePath(root, file));
      }
    }
    await Assert.That(offenders.Count).IsEqualTo(0)
      .Because("a raw snapshot holds a source database's ids: it is for local diagnosis outside the repository only:\n"
               + string.Join("\n", offenders));
  }

  /// <summary>The options the scenario runs with, which a replay of it runs with too.</summary>
  private static void _asTheScenarioRuns(Whizbang.Core.Messaging.StreamIntegrityOptions o) {
    o.MaxAuditWindowSequences = 10;
    o.BulkBackfillThresholdEvents = 1;
  }

  private static IEnumerable<Guid> _ids(string snapshot) =>
    _uuid().Matches(snapshot).Select(m => Guid.Parse(m.Value));

  [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
  private static partial Regex _uuid();
}
