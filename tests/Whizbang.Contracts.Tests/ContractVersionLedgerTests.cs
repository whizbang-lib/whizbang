// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Whizbang.Contracts.Tests;

/// <summary>
/// #3536: the contracts ledger (<c>src/Whizbang.Contracts/contract-versions.txt</c>) records every version of each
/// axis with the class of the step that introduced it, and each axis's floor. These tests hold the code to it, and
/// hold it apart from the integrity rules' ledger: a naming change is never an integrity rules bump.
/// </summary>
/// <docs>fundamentals/contracts/shared-contracts#versions</docs>
[Category("Contracts")]
public class ContractVersionLedgerTests {
  private sealed record Step(string Axis, int Version, string Class);

  private sealed record Floor(string Axis, int Version, string Approval);

  private static async Task<(List<Step> Steps, List<Floor> Floors)> _ledgerAsync(string logicalName) {
    var lines = (await Resources.LinesAsync(logicalName))
      .ConvertAll(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    var floors = lines.Where(l => l[0] == "floor")
      .Select(l => new Floor(l[1], int.Parse(l[2], CultureInfo.InvariantCulture), l.Length > 3 ? l[3] : "")).ToList();
    var steps = lines.Where(l => l[0] != "floor")
      .Select(l => new Step(l[0], int.Parse(l[1], CultureInfo.InvariantCulture), l[2])).ToList();
    return (steps, floors);
  }

  [Test]
  [Arguments("naming", ContractSemantics.MIN_NAMING_VERSION, ContractSemantics.NAMING_VERSION)]
  public async Task EachAxis_RecordsEveryVersion_TheCodesNewest_AndTheCodesFloorAsync(string axis, int min, int max) {
    var (steps, floors) = await _ledgerAsync("WhizbangContracts/contract-versions.txt");
    var versions = steps.Where(s => s.Axis == axis).Select(s => s.Version).ToList();

    await Assert.That(versions).IsEquivalentTo(Enumerable.Range(1, versions.Count))
      .Because("every version of the axis is recorded once, from 1, in order");
    await Assert.That(versions[^1]).IsEqualTo(max).Because("a new version is recorded with its class when it ships");
    var floor = floors.Last(f => f.Axis == axis);
    await Assert.That(floor.Version).IsEqualTo(min).Because("the floor in code is the recorded one");
    await Assert.That(floor.Approval).IsNotEmpty().Because("every floor says what allowed it");
    if (floor.Version > 1) {
      await Assert.That(floor.Approval).Contains("owner-approved")
        .Because("raising a floor drops versions, which needs the owner's approval");
    }
  }

  [Test]
  public async Task EveryAxisInTheLedger_IsAnAxisOfTheCodeAsync() {
    var (steps, floors) = await _ledgerAsync("WhizbangContracts/contract-versions.txt");

    await Assert.That(steps.Select(s => s.Axis).Concat(floors.Select(f => f.Axis)).Distinct()).IsEquivalentTo(["naming"])
      .Because("an axis is added to ContractSemantics, ContractVersion and this test together");
  }

  [Test]
  public async Task EveryVersionAboveTheFloor_IsAStepTheVersionBeforeItCanStillBeNamedUnderAsync() {
    var (steps, floors) = await _ledgerAsync("WhizbangContracts/contract-versions.txt");

    foreach (var step in steps) {
      var floor = floors.Last(f => f.Axis == step.Axis).Version;
      if (step.Version == 1) {
        await Assert.That(step.Class).IsEqualTo("-");
      } else if (step.Version > floor) {
        await Assert.That(step.Class).IsIn("A", "B", "C")
          .Because($"{step.Axis} {step.Version} is above the floor, so the version before it must still work: a class D step drops it and needs the owner's approval with the floor raised past it");
      } else {
        await Assert.That(step.Class).IsIn("A", "B", "C", "D");
      }
    }
  }

  /// <summary>
  /// The design choice of #3536: the contracts have their own ledger. No contracts axis is recorded in the integrity
  /// rules' ledger and no integrity axis in this one, so a change to a name can never pause an integrity pair.
  /// </summary>
  /// <docs>fundamentals/contracts/shared-contracts#why-not-part-of-the-integrity-rules</docs>
  [Test]
  public async Task TheContractsLedger_AndTheIntegrityRulesLedger_ShareNoAxisAsync() {
    var (contractSteps, _) = await _ledgerAsync("WhizbangContracts/contract-versions.txt");
    var (ruleSteps, ruleFloors) = await _ledgerAsync("WhizbangRules/rule-versions.txt");
    var ruleAxes = ruleSteps.Select(s => s.Axis).Concat(ruleFloors.Select(f => f.Axis)).Distinct().ToList();

    await Assert.That(ruleAxes).IsEquivalentTo(["semantics", "sql"])
      .Because("the integrity rules' ledger holds the integrity axes only");
    await Assert.That(contractSteps.Select(s => s.Axis).Intersect(ruleAxes)).IsEmpty();
  }
}
