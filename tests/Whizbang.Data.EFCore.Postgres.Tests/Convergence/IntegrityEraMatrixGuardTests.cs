// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The era matrix's guard (#3010). The mechanism list comes from the compiled assemblies, never from memory: every
/// maintenance step, hosted worker and receptor the shipped engine holds is classified, and every one that moves integrity
/// state names its mechanism. The matrix has a row for every era and a cell for every mechanism in it, every linked test
/// exists, and the number of gaps cannot grow. Adding a mechanism, an era, or an entry point without its row fails here.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-era-matrix</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityEraMatrixGuardTests {
  private static readonly Assembly[] _engine = [
    typeof(IMaintenanceStep).Assembly,                               // Whizbang.Core
    typeof(Whizbang.Data.Postgres.OriginPositionFillStep).Assembly,  // Whizbang.Data.Postgres
    typeof(IntegrityManifestReceptor).Assembly,                      // Whizbang.Data.EFCore.Postgres
  ];

  /// <summary>Every engine entry point the shipped assemblies hold, by type name, found by reflection.</summary>
  internal static List<string> EntryPointsInTheAssemblies() => [.. _engine
    .SelectMany(a => a.GetTypes())
    .Where(t => t is { IsClass: true, IsAbstract: false } && _isEntryPoint(t))
    .Select(t => t.IsGenericType ? t.Name[..t.Name.IndexOf('`', StringComparison.Ordinal)] : t.Name)
    .Distinct()
    .Order(StringComparer.Ordinal)];

  private static bool _isEntryPoint(Type t) =>
    typeof(IMaintenanceStep).IsAssignableFrom(t)
    || typeof(IHostedService).IsAssignableFrom(t)
    || t.GetInterfaces().Any(i => i.IsGenericType
      && (i.GetGenericTypeDefinition() == typeof(IReceptor<>) || i.GetGenericTypeDefinition() == typeof(IReceptor<,>)));

  [Test]
  public async Task EveryEntryPointOfTheEngine_IsClassified_AndNoClassificationIsStaleAsync() {
    var found = EntryPointsInTheAssemblies();
    var classified = IntegrityEntryPoints.All.Keys.ToList();

    var unclassified = found.Except(classified).ToList();
    var stale = classified.Except(found).ToList();

    await Assert.That(unclassified.Count).IsEqualTo(0)
      .Because("a maintenance step, worker or receptor is integrity work or is not; classify it in IntegrityEntryPoints:\n"
               + string.Join(", ", unclassified));
    await Assert.That(stale.Count).IsEqualTo(0)
      .Because("a classification names a type the engine no longer holds:\n" + string.Join(", ", stale));
  }

  [Test]
  public async Task EveryMechanism_HasAnEntryPoint_AndTheCycleAndTheWire_DriveWhatTheirClassificationSaysAsync() {
    var all = IntegrityEntryPoints.All;
    var withoutEntry = Enum.GetValues<IntegrityMechanism>()
      .Where(m => !all.Values.Any(c => (c.Mechanism == m || c.Also.Contains(m)) && c.Role is EntryPointRole.Cycle or EntryPointRole.Wire)).ToList();
    var cycle = ConvergenceCycle.Steps.Select(s => (s.EntryPoint.Name, s.Mechanism)).Distinct().ToList();
    var misnamedSteps = cycle.Where(s => !all.TryGetValue(s.Name, out var c) || c.Role != EntryPointRole.Cycle).Select(s => s.Name).ToList();
    var notInCycle = all.Where(e => e.Value.Role == EntryPointRole.Cycle && !cycle.Any(s => s.Name == e.Key)).Select(e => e.Key).ToList();
    var wire = all.Where(e => e.Value.Role == EntryPointRole.Wire).Select(e => e.Key).Order(StringComparer.Ordinal).ToList();
    var undocumented = all.Where(e => e.Value.Role is not (EntryPointRole.Cycle or EntryPointRole.Wire)
      && (e.Value.Why is null || e.Value.Why.Length < 20)).Select(e => e.Key).ToList();
    var settlers = all.Where(e => e.Value.Era is not null && (e.Value.Role != EntryPointRole.Cycle || e.Value.Why is null))
      .Select(e => e.Key).ToList();

    await Assert.That(withoutEntry.Count).IsEqualTo(0)
      .Because("a mechanism nothing drives is not a mechanism of the engine:\n" + string.Join(", ", withoutEntry));
    await Assert.That(misnamedSteps.Count).IsEqualTo(0)
      .Because("every step of the cycle is an entry point classified Cycle:\n" + string.Join(", ", misnamedSteps));
    await Assert.That(notInCycle.Count).IsEqualTo(0)
      .Because("an entry point classified Cycle is run by a step:\n" + string.Join(", ", notInCycle));
    await Assert.That(string.Join(", ", wire)).IsEqualTo(string.Join(", ", ConvergenceCycle.WireReceptors.Order(StringComparer.Ordinal)))
      .Because("the receptors classified Wire are the ones the harness's wire delivers to");
    await Assert.That(undocumented.Count).IsEqualTo(0)
      .Because("an entry point the cycle does not run says why:\n" + string.Join(", ", undocumented));
    await Assert.That(settlers.Count).IsEqualTo(0)
      .Because("a step that settles an era runs in the cycle and says what it settles:\n" + string.Join(", ", settlers));
  }

  [Test]
  public async Task EveryEra_HasOneDefinition_AWayToRecognizeIt_AndAFixtureOrAReasonAsync() {
    var eras = Enum.GetValues<IntegrityEra>();
    var defined = IntegrityEras.All.Select(d => d.Era).ToList();
    var problems = new List<string>();
    problems.AddRange(eras.Where(e => defined.Count(d => d == e) != 1).Select(e => $"{e} is defined {defined.Count(d => d == e)} time(s)"));
    foreach (var d in IntegrityEras.All) {
      if (d.RecognizedOn == EraSide.Pair ? d.RecognizeSql is not null : d.RecognizeSql is null && d.NotRecognizableBecause is null) {
        problems.Add($"{d.Era}: a pair era is recognized by the census, a store's era by a query or a reason it has none");
      }
      if (d.Fixture is null && d.NoFixtureBecause is null) {
        problems.Add($"{d.Era}: no fixture and no reason");
      }
      if (d.Fixture is not null && typeof(EraFixtures).GetMethod(d.Fixture) is null) {
        problems.Add($"{d.Era}: the fixture {d.Fixture} does not exist");
      }
      if (d.Fixture is not null && !IntegrityEraFixtureTests.Fixtures.ContainsKey(d.Era)) {
        problems.Add($"{d.Era}: its fixture is not proven by IntegrityEraFixtureTests");
      }
    }
    await Assert.That(problems.Count).IsEqualTo(0).Because(string.Join("\n", problems));
  }

  [Test]
  public async Task TheMatrix_HoldsACellForEveryMechanismOfEveryEra_EachATestOrAReasonAsync() {
    var problems = new List<string>();
    foreach (var era in Enum.GetValues<IntegrityEra>()) {
      if (!IntegrityEraMatrix.Rows.TryGetValue(era, out var row)) {
        problems.Add($"{era} has no row");
        continue;
      }
      foreach (var mechanism in Enum.GetValues<IntegrityMechanism>()) {
        if (!row.TryGetValue(mechanism, out var cell)) {
          problems.Add($"{era} x {mechanism} has no cell");
        } else if (cell.Kind != MatrixCellKind.Test && cell.Text.Length < 25) {
          problems.Add($"{era} x {mechanism}: a reason says why, in a sentence");
        }
      }
    }
    await Assert.That(problems.Count).IsEqualTo(0).Because(string.Join("\n", problems));
  }

  [Test]
  public async Task EveryLinkedTest_Exists_AndEveryLinkedScenarioIsOneTheGateRunsAsync() {
    var root = RepositoryRoot();
    var problems = new List<string>();
    foreach (var (era, row) in IntegrityEraMatrix.Rows) {
      foreach (var (mechanism, cell) in row.Where(c => c.Value.Kind == MatrixCellKind.Test)) {
        var link = cell.Text;
        var scenario = link.Contains('#', StringComparison.Ordinal) ? link[(link.IndexOf('#', StringComparison.Ordinal) + 1)..] : null;
        var target = scenario is null ? link : link[..link.IndexOf('#', StringComparison.Ordinal)];
        var colon = target.LastIndexOf(':');
        var file = Path.Combine(root, target[..colon]);
        var method = target[(colon + 1)..];
        if (!File.Exists(file)) {
          problems.Add($"{era} x {mechanism}: {target[..colon]} does not exist");
        } else if (!(await File.ReadAllTextAsync(file)).Contains($"public async Task {method}(", StringComparison.Ordinal)) {
          problems.Add($"{era} x {mechanism}: {method} is not a test in {target[..colon]}");
        }
        if (scenario is not null && ConvergenceScenarios.All.All(s => s.Name != scenario)
            && !(Enum.TryParse<IntegrityEra>(scenario, out var run) && IntegrityEraFixtureTests.Fixtures.ContainsKey(run))) {
          problems.Add($"{era} x {mechanism}: no convergence scenario or era with a fixture is named {scenario}");
        }
      }
    }
    await Assert.That(problems.Count).IsEqualTo(0).Because(string.Join("\n", problems));
  }

  [Test]
  public async Task TheGaps_AreTheOnesKnown_SoClosingOneLowersTheCountAndNoneIsAddedSilentlyAsync() {
    var cells = IntegrityEraMatrix.Rows.Values.SelectMany(r => r.Values).ToList();
    var gaps = cells.Count(c => c.Kind == MatrixCellKind.Gap);

    await Assert.That(gaps).IsEqualTo(IntegrityEraMatrix.KNOWN_GAPS)
      .Because($"the matrix holds {cells.Count(c => c.Kind == MatrixCellKind.Test)} tested cells, " +
               $"{cells.Count(c => c.Kind == MatrixCellKind.CannotOccur)} that cannot occur and {gaps} gaps: a closed gap lowers " +
               "KNOWN_GAPS, and a new gap must be a deliberate change to it");
  }

  [Test]
  public async Task EveryKnownRedShape_IsAShapeTheMatrixRuns_AndItsReasonNamesTheIssueTrackingItAsync() {
    var shapes = ConvergenceMatrixSlice.Shapes().Select(s => s()).ToHashSet(StringComparer.Ordinal);
    const string tracked = "; tracked in #";
    static bool namesAnIssue(string reason) {
      var at = reason.LastIndexOf(tracked, StringComparison.Ordinal);
      var issue = at < 0 ? "" : reason[(at + tracked.Length)..];
      return issue.Length > 0 && issue.All(char.IsAsciiDigit);
    }
    var problems = ConvergenceKnownRed.Shapes
      .Where(r => !shapes.Contains(r.Key) || !r.Value.StartsWith("RED: ", StringComparison.Ordinal) || !namesAnIssue(r.Value))
      .Select(r => $"{r.Key}: a known-red shape is one the matrix runs, and its reason reads 'RED: <what>; tracked in #<issue>'")
      .ToList();

    await Assert.That(problems.Count).IsEqualTo(0).Because(string.Join("\n", problems));
  }

  /// <summary>The repository's root: the directory above the test's output that holds the solution file.</summary>
  internal static string RepositoryRoot() {
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent) {
      if (File.Exists(Path.Combine(dir.FullName, "Whizbang.slnx"))) {
        return dir.FullName;
      }
    }
    throw new InvalidOperationException("the repository root (Whizbang.slnx) is not above " + AppContext.BaseDirectory);
  }
}
