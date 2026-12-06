// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;
using Whizbang.Rules;

namespace Whizbang.Core.Tests.Rules;

/// <summary>
/// #2615 (owner decisions N1, N2): integrity rule versions stay backward compatible. The ledger
/// (<c>src/Whizbang.Rules/rule-versions.txt</c>) records every version of each axis with the class of the step that
/// introduced it, and the floor of each axis with the owner's approval. These tests hold the code to it: the newest
/// version is the code's, the floor is the code's and carries an approval, every version above the floor is a step a
/// service can still answer under (class A, B or C), and every supported semantics version has a frozen hash form.
/// </summary>
[Category("Rules")]
public class RuleVersionLedgerTests {
  private sealed record Step(string Axis, int Version, string Class);

  private sealed record Floor(string Axis, int Version, string Approval);

  private static async Task<(List<Step> Steps, List<Floor> Floors)> _ledgerAsync() {
    await using var stream = typeof(RuleVersionLedgerTests).Assembly.GetManifestResourceStream("WhizbangRules/rule-versions.txt")!;
    using var reader = new StreamReader(stream);
    var lines = (await reader.ReadToEndAsync()).Split('\n')
      .Select(l => l.TrimEnd('\r').Trim())
      .Where(l => l.Length > 0 && !l.StartsWith('#'))
      .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
      .ToList();
    var floors = lines.Where(l => l[0] == "floor").Select(l => new Floor(l[1], int.Parse(l[2], System.Globalization.CultureInfo.InvariantCulture), l.Length > 3 ? l[3] : "")).ToList();
    var steps = lines.Where(l => l[0] != "floor").Select(l => new Step(l[0], int.Parse(l[1], System.Globalization.CultureInfo.InvariantCulture), l[2])).ToList();
    return (steps, floors);
  }

  [Test]
  [Arguments("semantics", RuleSemantics.MIN_VERSION, RuleSemantics.VERSION)]
  [Arguments("sql", RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION, RuleSemantics.ELIGIBILITY_SQL_VERSION)]
  public async Task EachAxis_RecordsEveryVersion_TheCodesNewest_AndTheCodesApprovedFloorAsync(string axis, int min, int max) {
    var (steps, floors) = await _ledgerAsync();
    var versions = steps.Where(s => s.Axis == axis).Select(s => s.Version).ToList();

    await Assert.That(versions).IsEquivalentTo(Enumerable.Range(1, versions.Count))
      .Because("every version of the axis is recorded once, from 1, in order");
    await Assert.That(versions[^1]).IsEqualTo(max).Because("a new version is recorded with its class when it ships");
    var floor = floors.Last(f => f.Axis == axis);   // #2865: a raised floor is appended; the newest line is the floor
    await Assert.That(floor.Version).IsEqualTo(min)
      .Because("the floor in code is the approved one: raising it drops versions, which needs the owner's approval");
    await Assert.That(floor.Approval).Contains("owner-approved").Because("every floor names the owner's approval");
  }

  [Test]
  public async Task EveryVersionAboveTheFloor_IsAStepAnOlderVersionCanStillBeAnsweredUnderAsync() {
    var (steps, floors) = await _ledgerAsync();

    foreach (var step in steps) {
      var floor = floors.Last(f => f.Axis == step.Axis).Version;
      if (step.Version == 1) {
        await Assert.That(step.Class).IsEqualTo("-");
      } else if (step.Version > floor) {
        await Assert.That(step.Class).IsIn("A", "B", "C")
          .Because($"{step.Axis} {step.Version} is above the floor, so the version before it must still be answered: a class D step drops it and needs the owner's approval with the floor raised past it");
      } else {
        await Assert.That(step.Class).IsIn("A", "B", "C", "D");
      }
    }
  }

  /// <summary>Class C steps would need a delta function; none exists today, so none may be declared without one.</summary>
  [Test]
  public async Task NoVersion_IsAnEnumerableDeltaStepYet_SoNoDeltaFunctionIsOwedAsync() {
    var (steps, _) = await _ledgerAsync();

    await Assert.That(steps.Where(s => s.Class == "C")).IsEmpty()
      .Because("a class C step ships with its delta function and a compatibility test; this test changes with the first");
  }

  [Test]
  public async Task CodeSupport_IsTheLedgersFloorToNewestAsync() {
    var (steps, floors) = await _ledgerAsync();

    await Assert.That(RuleVersionSupport.Current).IsEqualTo(new RuleVersionSupport(
      new RuleVersionRange(floors.Last(f => f.Axis == "semantics").Version, steps.Where(s => s.Axis == "semantics").Max(s => s.Version)),
      new RuleVersionRange(floors.Last(f => f.Axis == "sql").Version, steps.Where(s => s.Axis == "sql").Max(s => s.Version))));
  }

  [Test]
  public async Task EverySupportedSemanticsVersion_HasAHashFormAsync() {
    var rules = new TypeRules("Contracts.OrderPlaced") { Terminal = true };

    for (var version = RuleSemantics.MIN_VERSION; version <= RuleSemantics.VERSION; version++) {
      await Assert.That(rules.Canonical(version)).IsNotNull();
      await Assert.That(rules.Hash(version).Length).IsEqualTo(16);
    }
  }
}
