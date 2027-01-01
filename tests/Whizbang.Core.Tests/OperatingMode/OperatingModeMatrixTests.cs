// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using static Whizbang.Core.OperatingMode.CapabilityOutcome;
using static Whizbang.Core.OperatingMode.OperatingCapabilities;

// Expected values are written inline, next to the assertion they belong to.
#pragma warning disable CA1861

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: the mode-to-capability matrix. Each built-in default is stated here row by row, so a default that flips fails
/// the row that names it.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeMatrixTests {
  [Test]
  public async Task Outcomes_AreOrderedLeastRestrictiveFirstAsync() {
    CapabilityOutcome[] ordered = [Allow, Allowlist, Substitute, Hold, Suppress, Deny];
    for (var i = 1; i < ordered.Length; i++) {
      await Assert.That((int)ordered[i]).IsGreaterThan((int)ordered[i - 1]);
    }
  }

  [Test]
  [Arguments(Allow, Hold, Hold)]
  [Arguments(Deny, Hold, Deny)]
  [Arguments(Suppress, Suppress, Suppress)]
  public async Task MostRestrictive_PicksTheHigherOutcomeAsync(CapabilityOutcome a, CapabilityOutcome b, CapabilityOutcome expected) {
    await Assert.That(CapabilityOutcomes.MostRestrictive(a, b)).IsEqualTo(expected);
    await Assert.That(CapabilityOutcomes.MostRestrictive(b, a)).IsEqualTo(expected);
  }

  [Test]
  [Arguments("hold", Hold)]
  [Arguments(" Allowlist ", Allowlist)]
  [Arguments("SUBSTITUTE", Substitute)]
  public async Task Parse_ReadsAnOutcomeWithoutRegardToCaseAsync(string text, CapabilityOutcome expected) {
    await Assert.That(CapabilityOutcomes.Parse(text)).IsEqualTo(expected);
  }

  [Test]
  [Arguments(null)]
  [Arguments("")]
  [Arguments("Sometimes")]
  public async Task Parse_TextThatNamesNoOutcome_IsNullAsync(string? text) {
    await Assert.That(CapabilityOutcomes.Parse(text)).IsNull();
  }

  [Test]
  [Arguments(null, OperatingModes.NORMAL)]
  [Arguments("  ", OperatingModes.NORMAL)]
  [Arguments("isolated", OperatingModes.ISOLATED)]
  [Arguments("READONLY", OperatingModes.READ_ONLY)]
  [Arguments(" standby ", OperatingModes.STANDBY)]
  [Arguments(" LoadTest ", "LoadTest")]
  public async Task Canonicalize_BuiltInNamesInAnyCase_MissingIsNormalAsync(string? mode, string expected) {
    await Assert.That(OperatingModes.Canonicalize(mode)).IsEqualTo(expected);
  }

  [Test]
  [Arguments(OperatingModes.NORMAL, 0)]
  [Arguments(OperatingModes.READ_ONLY, 10)]
  [Arguments(OperatingModes.ISOLATED, 20)]
  [Arguments("LoadTest", 20)]
  [Arguments(OperatingModes.DISCONNECTED, 25)]
  [Arguments(OperatingModes.STANDBY, 30)]
  public async Task RankOf_OrdersModesByRestrictionAsync(string mode, int rank) {
    await Assert.That(OperatingModes.RankOf(mode)).IsEqualTo(rank);
  }

  [Test]
  // Normal: everything allowed.
  [Arguments(OperatingModes.NORMAL, MESSAGING_RELAY, Allow)]
  [Arguments(OperatingModes.NORMAL, MESSAGING_CONSUME, Allow)]
  [Arguments(OperatingModes.NORMAL, PROVISIONING, Allow)]
  [Arguments(OperatingModes.NORMAL, PROVISIONING_RECREATE, Allow)]
  [Arguments(OperatingModes.NORMAL, SCHEDULES, Allow)]
  [Arguments(OperatingModes.NORMAL, COMMANDS_ACCEPT, Allow)]
  [Arguments(OperatingModes.NORMAL, EXTERNAL, Allow)]
  // Isolated: messaging per the fence (the broker rule), no recreate, schedules held, external suppressed.
  [Arguments(OperatingModes.ISOLATED, MESSAGING_RELAY, Allow)]
  [Arguments(OperatingModes.ISOLATED, MESSAGING_CONSUME, Allow)]
  [Arguments(OperatingModes.ISOLATED, PROVISIONING, Allow)]
  [Arguments(OperatingModes.ISOLATED, PROVISIONING_RECREATE, Deny)]
  [Arguments(OperatingModes.ISOLATED, SCHEDULES, Hold)]
  [Arguments(OperatingModes.ISOLATED, COMMANDS_ACCEPT, Allow)]
  [Arguments(OperatingModes.ISOLATED, EXTERNAL, Suppress)]
  // ReadOnly: relay and schedules held, provisioning and commands refused, consume runs.
  [Arguments(OperatingModes.READ_ONLY, MESSAGING_RELAY, Hold)]
  [Arguments(OperatingModes.READ_ONLY, MESSAGING_CONSUME, Allow)]
  [Arguments(OperatingModes.READ_ONLY, PROVISIONING, Deny)]
  [Arguments(OperatingModes.READ_ONLY, PROVISIONING_RECREATE, Deny)]
  [Arguments(OperatingModes.READ_ONLY, SCHEDULES, Hold)]
  [Arguments(OperatingModes.READ_ONLY, COMMANDS_ACCEPT, Deny)]
  [Arguments(OperatingModes.READ_ONLY, EXTERNAL, Allow)]
  // Standby (reserved): every framework capability held.
  [Arguments(OperatingModes.DISCONNECTED, MESSAGING_RELAY, Hold)]
  [Arguments(OperatingModes.DISCONNECTED, MESSAGING_CONSUME, Hold)]
  [Arguments(OperatingModes.DISCONNECTED, PROVISIONING, Hold)]
  [Arguments(OperatingModes.DISCONNECTED, PROVISIONING_RECREATE, Deny)]
  [Arguments(OperatingModes.DISCONNECTED, SCHEDULES, Hold)]
  [Arguments(OperatingModes.DISCONNECTED, COMMANDS_ACCEPT, Deny)]
  [Arguments(OperatingModes.DISCONNECTED, EXTERNAL, Allow)]
  [Arguments(OperatingModes.STANDBY, MESSAGING_RELAY, Hold)]
  [Arguments(OperatingModes.STANDBY, MESSAGING_CONSUME, Hold)]
  [Arguments(OperatingModes.STANDBY, PROVISIONING, Hold)]
  [Arguments(OperatingModes.STANDBY, PROVISIONING_RECREATE, Deny)]
  [Arguments(OperatingModes.STANDBY, SCHEDULES, Hold)]
  [Arguments(OperatingModes.STANDBY, COMMANDS_ACCEPT, Deny)]
  [Arguments(OperatingModes.STANDBY, EXTERNAL, Suppress)]
  public async Task CodeDefaults_AreTheDocumentedMatrixAsync(string mode, string capability, CapabilityOutcome expected) {
    await Assert.That(OperatingModeMatrix.Default.Outcome(mode, capability)).IsEqualTo(expected);
  }

  private static Dictionary<string, OperatingModeDefinition> _modes(params (string Mode, string? BasedOn, (string Capability, CapabilityOutcome Outcome)[] Cells)[] modes) {
    var result = new Dictionary<string, OperatingModeDefinition>(StringComparer.OrdinalIgnoreCase);
    foreach (var (mode, basedOn, cells) in modes) {
      var definition = new OperatingModeDefinition { BasedOn = basedOn };
      foreach (var (capability, outcome) in cells) {
        definition.Capabilities[capability] = outcome;
      }
      result[mode] = definition;
    }
    return result;
  }

  private static OperatingCapabilityDeclaration _declare(string name, Action<OperatingCapabilityBuilder> configure) {
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    services.AddOperatingCapability(name, configure);
    return (OperatingCapabilityDeclaration)services.Single(d => d.ServiceType == typeof(OperatingCapabilityDeclaration)).ImplementationInstance!;
  }

  [Test]
  public async Task AddOperatingCapability_DeclaresTheDefaultPerMode_AndConfigOverridesItAsync() {
    var declared = _declare("billing.email", c => c.When("isolated", Substitute).When(OperatingModes.READ_ONLY, Allow));
    var matrix = new OperatingModeMatrix([declared], _modes((OperatingModes.READ_ONLY, null, [("BILLING.EMAIL", Deny)])));

    await Assert.That(matrix.Outcome(OperatingModes.ISOLATED, "billing.email")).IsEqualTo(Substitute);
    // Configuration overrides the declared default.
    await Assert.That(matrix.Outcome(OperatingModes.READ_ONLY, "billing.email")).IsEqualTo(Deny);
    // A mode the declaration leaves out takes the umbrella's outcome there.
    await Assert.That(matrix.Outcome(OperatingModes.STANDBY, "billing.email")).IsEqualTo(Suppress);
    await Assert.That(matrix.Outcome(OperatingModes.NORMAL, "billing.email")).IsEqualTo(Allow);
    await Assert.That(matrix.GetCapabilities()).Contains("billing.email");
    await Assert.That(() => new OperatingCapabilityBuilder().When(" ", Allow)).Throws<ArgumentException>();
  }

  [Test]
  public async Task Isolated_AnUndeclaredApplicationCapability_DefaultsToSuppressAsync() {
    // Declared with no outcome for Isolated: it takes whizbang.external's, which is Suppress.
    var matrix = new OperatingModeMatrix([_declare("partners.payroll", _ => { })], _modes());

    await Assert.That(matrix.Outcome(OperatingModes.ISOLATED, "partners.payroll")).IsEqualTo(Suppress);
    await Assert.That(matrix.Outcome(OperatingModes.READ_ONLY, "partners.payroll")).IsEqualTo(Allow);
  }

  [Test]
  public async Task CheckingAnUndeclaredCapability_ThrowsNamingItAsync() {
    var thrown = await Assert.That(() => OperatingModeMatrix.Default.Outcome(OperatingModes.NORMAL, "billing.emial"))
      .Throws<UndeclaredCapabilityException>();

    await Assert.That(thrown!.Capability).IsEqualTo("billing.emial");
    await Assert.That(thrown.Message).Contains("WHIZ708").And.Contains("billing.emial");
    await Assert.That(new UndeclaredCapabilityException().Message).Contains("WHIZ708");
    await Assert.That(new UndeclaredCapabilityException("m").Capability).IsNull();
    await Assert.That(new UndeclaredCapabilityException("m", new InvalidOperationException()).InnerException).IsNotNull();
  }

  [Test]
  public async Task CustomMode_StartsFromItsBaseMode_AndAppliesItsOverridesAsync() {
    var matrix = new OperatingModeMatrix([], _modes(
      ("DryRun", OperatingModes.ISOLATED, [(MESSAGING_RELAY, Allow), (SCHEDULES, Allow)]),
      ("RestrictedEgress", OperatingModes.NORMAL, [(EXTERNAL, Allowlist)]),
      ("NoBase", null, [])));

    await Assert.That(matrix.Outcome("dryrun", SCHEDULES)).IsEqualTo(Allow);
    await Assert.That(matrix.Outcome("DryRun", EXTERNAL)).IsEqualTo(Suppress);
    await Assert.That(matrix.Outcome("DryRun", PROVISIONING_RECREATE)).IsEqualTo(Deny);
    await Assert.That(matrix.Outcome("RestrictedEgress", EXTERNAL)).IsEqualTo(Allowlist);
    await Assert.That(matrix.Outcome("RestrictedEgress", SCHEDULES)).IsEqualTo(Allow);
    // No base named: it starts from Isolated.
    await Assert.That(matrix.Outcome("NoBase", SCHEDULES)).IsEqualTo(Hold);
    await Assert.That(matrix.RankOf("DryRun")).IsEqualTo(20);
    await Assert.That(matrix.RankOf("RestrictedEgress")).IsEqualTo(0);
    await Assert.That(matrix.RefusalOf("DryRun")).IsNull();
    await Assert.That(matrix.GetSelectableModes()).IsEquivalentTo(["Normal", "Isolated", "ReadOnly", "DryRun", "NoBase", "RestrictedEgress"]);
  }

  [Test]
  public async Task Allowlist_AcceptsListedTargetsAndDomains_InheritsFromTheBaseModeAsync() {
    var modes = _modes(
      (OperatingModes.ISOLATED, null, [("billing.email", Allowlist)]),
      ("Restricted", OperatingModes.NORMAL, [("billing.email", Allowlist)]),
      ("Drill", OperatingModes.ISOLATED, []));
    modes[OperatingModes.ISOLATED].Allowlists["billing.email"] = ["example.com", "ops@partner.test"];
    var matrix = new OperatingModeMatrix([_declare("billing.email", _ => { })], modes);

    await Assert.That(matrix.AllowlistAccepts(OperatingModes.ISOLATED, "billing.email", "a@example.com")).IsTrue();
    await Assert.That(matrix.AllowlistAccepts(OperatingModes.ISOLATED, "billing.email", "mail.EXAMPLE.com")).IsTrue();
    await Assert.That(matrix.AllowlistAccepts(OperatingModes.ISOLATED, "billing.email", "example.com")).IsTrue();
    await Assert.That(matrix.AllowlistAccepts(OperatingModes.ISOLATED, "billing.email", "ops@partner.test")).IsTrue();
    await Assert.That(matrix.AllowlistAccepts(OperatingModes.ISOLATED, "billing.email", "a@notexample.com")).IsFalse();
    // A custom mode without a list of its own uses its base mode's; a built-in mode without one accepts nothing.
    await Assert.That(matrix.AllowlistAccepts("Drill", "billing.email", "a@example.com")).IsTrue();
    await Assert.That(matrix.AllowlistAccepts("Restricted", "billing.email", "a@example.com")).IsFalse();
    await Assert.That(() => matrix.AllowlistAccepts(OperatingModes.ISOLATED, " ", "x")).Throws<ArgumentException>();
    await Assert.That(() => matrix.AllowlistAccepts(OperatingModes.ISOLATED, "billing.email", null!)).Throws<ArgumentNullException>();

    var state = new OperatingStateSnapshot(matrix,
      [new OperatingStateImposition(OperatingStateSource.Configuration, OperatingModes.ISOLATED, "r", "a", DateTimeOffset.UnixEpoch)],
      isResolved: true, needsResolution: false, fence: null, brokerProtected: false, sequence: 0, since: DateTimeOffset.UnixEpoch);
    await Assert.That(state.Allows("billing.email", "a@example.com")).IsTrue();
    await Assert.That(state.Allows("billing.email", "a@elsewhere.test")).IsFalse();
    await Assert.That(state.Allows(OperatingCapabilities.COMMANDS_ACCEPT, "anything")).IsTrue();
    await Assert.That(state.Allows(OperatingCapabilities.EXTERNAL, "anything")).IsFalse();
    await Assert.That(() => state.Allows("billing.email", null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Configuration_OverridesABuiltInDefaultAsync() {
    var matrix = new OperatingModeMatrix([], _modes((OperatingModes.ISOLATED, null, [(SCHEDULES, Allow)])));

    await Assert.That(matrix.Outcome("isolated", SCHEDULES)).IsEqualTo(Allow);
    await Assert.That(matrix.Outcome(OperatingModes.READ_ONLY, SCHEDULES)).IsEqualTo(Hold);
    await Assert.That(matrix.RefusalOf(OperatingModes.ISOLATED)).IsNull();
  }

  [Test]
  [Arguments("Bogus", "names no mode")]
  [Arguments("standby", "reserved")]
  [Arguments("OnStandby", "based on 'Standby'")]
  [Arguments("OnCustom", "based on 'DryRun'")]
  public async Task UnknownOrReservedMode_IsRefusedAtStart_NamingTheModesThatExistAsync(string mode, string why) {
    var matrix = new OperatingModeMatrix([], _modes(
      ("DryRun", OperatingModes.ISOLATED, []),
      ("OnStandby", OperatingModes.STANDBY, []),
      ("OnCustom", "DryRun", [])));

    var refusal = matrix.RefusalOf(mode);

    await Assert.That(refusal).Contains("WHIZ707").And.Contains(why).And.Contains("Normal, Isolated, ReadOnly, DryRun");
  }

  [Test]
  [Arguments(Suppress)]
  [Arguments(Deny)]
  public async Task CustomMode_SuppressOnRelay_IsRefusedAtStartAsync(CapabilityOutcome relay) {
    var matrix = new OperatingModeMatrix([], _modes(("Lossy", OperatingModes.ISOLATED, [(MESSAGING_RELAY, relay)])));

    await Assert.That(matrix.RefusalOf("Lossy")).Contains("would drop outbox rows");
    await Assert.That(matrix.RefusalOf(OperatingModes.NORMAL)).IsNull();
  }

  [Test]
  public async Task IsMessaging_AndWaitsForResolution_NameTheBrokerCapabilitiesAsync() {
    foreach (var capability in new[] { MESSAGING_RELAY, MESSAGING_CONSUME, PROVISIONING, PROVISIONING_RECREATE }) {
      await Assert.That(OperatingCapabilities.IsMessaging(capability.ToUpperInvariant())).IsTrue();
      await Assert.That(OperatingCapabilities.WaitsForResolution(capability)).IsTrue();
    }
    await Assert.That(OperatingCapabilities.IsMessaging(SCHEDULES)).IsFalse();
    await Assert.That(OperatingCapabilities.WaitsForResolution(SCHEDULES)).IsTrue();
    await Assert.That(OperatingCapabilities.WaitsForResolution(COMMANDS_ACCEPT)).IsFalse();
    await Assert.That(OperatingCapabilities.IsMessaging(EXTERNAL)).IsFalse();
  }

  [Test]
  public async Task CustomMode_BasedOnAModeItCannotStartFrom_IsRefused_AndReadsAsIsolatedAsync() {
    // Based on another custom mode: refused at selection, and wherever it is still read (a stale row, a reload being
    // refused) it ranks and behaves as Isolated, the safe base.
    var matrix = new OperatingModeMatrix([], _modes(("Rehearsal", OperatingModes.ISOLATED, []), ("Drill", "Rehearsal", [])));

    await Assert.That(matrix.RefusalOf("Drill")).Contains("based on 'Rehearsal'");
    await Assert.That(matrix.RankOf("Drill")).IsEqualTo(OperatingModes.RankOf(OperatingModes.ISOLATED));
    await Assert.That(matrix.Outcome("Drill", EXTERNAL)).IsEqualTo(Suppress);
    await Assert.That(matrix.Outcome("Drill", SCHEDULES)).IsEqualTo(Hold);
  }
}
