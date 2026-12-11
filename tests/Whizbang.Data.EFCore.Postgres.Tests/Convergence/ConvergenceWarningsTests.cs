// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The repeated-warning detector (#3010, #3015): a warning logged in two or more cycles without progress is a liveness
/// finding; beside progress, once, or below Warning it is not; ids and numbers do not make two warnings different; and only
/// an allowlisted warning with its reason is exempt.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-repeated-warning-detector</docs>
[Category("Unit")]
[Category("Shard5")]
public class ConvergenceWarningsTests {
  private const string CATEGORY = "Whizbang.Data.EFCore.Postgres.IntegrityManifestReceptor";
  private static readonly HashSet<int> _still = [4, 5, 6];

  private static ConvergenceLogEntry _at(int cycle, string message, LogLevel level = LogLevel.Warning, string category = CATEGORY) =>
    new(cycle, category, level, 0, message);

  [Test]
  public async Task AWarningInTwoCyclesWithoutProgress_IsFound_WithItsCyclesAsync() {
    var found = ConvergenceWarnings.Find([_at(4, "repair refused"), _at(5, "repair refused")], _still, []);

    await Assert.That(found.Count).IsEqualTo(1);
    await Assert.That(found[0].Cycles).IsEquivalentTo([4, 5]);
    await Assert.That(found[0].Category).IsEqualTo("IntegrityManifestReceptor");
    await Assert.That(found[0].ToString()).Contains("warned in 2 cycles without progress (4, 5)");
  }

  [Test]
  public async Task AWarningRepeatedBesideProgress_IsNotFoundAsync() {
    // Cycles 1 and 2 made progress: the work the warning names was moving.
    var found = ConvergenceWarnings.Find([_at(1, "repair refused"), _at(2, "repair refused"), _at(4, "repair refused")], _still, []);

    await Assert.That(found.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AWarningLoggedTwiceInOneCycle_IsNotARepeatAcrossCyclesAsync() {
    var found = ConvergenceWarnings.Find([_at(5, "repair refused"), _at(5, "repair refused")], _still, []);

    await Assert.That(found.Count).IsEqualTo(0);
  }

  [Test]
  public async Task InformationRepeatedWithoutProgress_IsNotAWarningAsync() {
    var found = ConvergenceWarnings.Find([_at(4, "pass done", LogLevel.Information), _at(5, "pass done", LogLevel.Information)], _still, []);

    await Assert.That(found.Count).IsEqualTo(0);
  }

  [Test]
  public async Task IdsAndNumbersAreMasked_SoAClimbingCounterIsOneWarningAsync() {
    var found = ConvergenceWarnings.Find([
      _at(4, "event 0193a5c2-7d4e-7a10-8000-000000000001 asked 3 times"),
      _at(6, "event 0193a5c2-7d4e-7a10-8000-000000000002 asked 4 times")], _still, []);

    await Assert.That(found.Count).IsEqualTo(1);
    await Assert.That(ConvergenceWarnings.Mask("event 0193a5c2-7d4e-7a10-8000-000000000001 asked 3 times")).IsEqualTo("event <id> asked <n> times");
  }

  [Test]
  public async Task TheSameTextFromTwoCategories_IsTwoWarningsAsync() {
    var found = ConvergenceWarnings.Find([_at(4, "stuck"), _at(5, "stuck", category: "Other.Category")], _still, []);

    await Assert.That(found.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AnAllowlistedWarning_IsExempt_OnlyInItsCategoryAsync() {
    AllowedRepeatingWarning[] allow = [new("IntegrityManifestReceptor", "by design", "it says it repeats every audit")];

    var exempt = ConvergenceWarnings.Find([_at(4, "skipped, by design"), _at(5, "skipped, by design")], _still, allow);
    var elsewhere = ConvergenceWarnings.Find(
      [_at(4, "skipped, by design", category: "X.Other"), _at(5, "skipped, by design", category: "X.Other")], _still, allow);

    await Assert.That(exempt.Count).IsEqualTo(0);
    await Assert.That(elsewhere.Count).IsEqualTo(1);
  }

  [Test]
  public async Task EveryAllowlistEntry_SaysWhyItRepeatsByDesignAsync() {
    var unexplained = ConvergenceWarnings.Allowlist
      .Where(a => string.IsNullOrWhiteSpace(a.Category) || string.IsNullOrWhiteSpace(a.Fragment) || string.IsNullOrWhiteSpace(a.Reason))
      .ToList();

    await Assert.That(unexplained.Count).IsEqualTo(0).Because("an exemption names its category, its message and why it repeats");
  }
}
