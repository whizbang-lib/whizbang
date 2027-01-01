// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;

// Expected values are written inline, next to the assertion they belong to.
#pragma warning disable CA1861

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>#2712: binding the operating state's settings from configuration, without reflection.</summary>
[Category("OperatingMode")]
public class OperatingModeOptionsTests {
  private static OperatingModeOptions _bind(Dictionary<string, string?> values) {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    var options = new OperatingModeOptions();
    new ConfigureOperatingModeOptions(configuration).Configure(options);
    return options;
  }

  [Test]
  public async Task MissingOperatingMode_IsNormal_IsolateOnRestore_NoEnvironmentAsync() {
    var options = _bind([]);

    await Assert.That(options.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(options.Fence.OnRestoreDetected).IsEqualTo(RestoreResponse.Isolate);
    await Assert.That(options.Fence.RebindEnvironment).IsFalse();
    await Assert.That(options.EnvironmentId).IsNull();
    await Assert.That(options.Fence.ProtectedNamespaces).IsEmpty();
    await Assert.That(options.Modes).IsEmpty();
  }

  [Test]
  public async Task NoConfiguration_BindsNothingAsync() {
    var options = new OperatingModeOptions();
    new ConfigureOperatingModeOptions(null).Configure(options);

    await Assert.That(options.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(() => new ConfigureOperatingModeOptions(null).Configure(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task EverySetting_BindsFromItsKeyAsync() {
    var options = _bind(new() {
      ["Whizbang:OperatingMode"] = "isolated",
      ["Whizbang:EnvironmentId"] = " staging ",
      ["Whizbang:EnvironmentFence:OnRestoreDetected"] = "refusestart",
      ["Whizbang:EnvironmentFence:RebindEnvironment"] = "true",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:0:Namespace"] = " production-bus.example ",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:0:Owner"] = " production ",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:1:Namespace"] = "shared-bus.example",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:2:Owner"] = "nobody",
      ["Whizbang:OperatingModes:Isolated:Capabilities:billing.email"] = "Substitute",
      ["Whizbang:OperatingModes:isolated:Capabilities:whizbang.schedules"] = "allow",
      ["Whizbang:OperatingModes:DryRun:BasedOn"] = "isolated",
      ["Whizbang:OperatingModes:DryRun:Capabilities:whizbang.messaging.relay"] = "Allow",
      ["Whizbang:OperatingModes:Isolated:Capabilities:app.bogus"] = "Sometimes",
      ["Whizbang:OperatingModes:Isolated:Allowlists:billing.email:0"] = " example.com ",
      ["Whizbang:OperatingModes:Isolated:Allowlists:billing.email:1"] = "",
    });

    await Assert.That(options.Mode).IsEqualTo(OperatingModes.ISOLATED);
    await Assert.That(options.EnvironmentId).IsEqualTo("staging");
    await Assert.That(options.Fence.OnRestoreDetected).IsEqualTo(RestoreResponse.RefuseStart);
    await Assert.That(options.Fence.RebindEnvironment).IsTrue();
    await Assert.That(options.Fence.ProtectedNamespaces).IsEquivalentTo([
      new ProtectedNamespace("production-bus.example", "production"),
      new ProtectedNamespace("shared-bus.example", ""),
    ]);
    await Assert.That(options.Modes["isolated"].Capabilities["BILLING.EMAIL"]).IsEqualTo(CapabilityOutcome.Substitute);
    await Assert.That(options.Modes[OperatingModes.ISOLATED].Capabilities["whizbang.schedules"]).IsEqualTo(CapabilityOutcome.Allow);
    await Assert.That(options.Modes["DryRun"].BasedOn).IsEqualTo(OperatingModes.ISOLATED);
    await Assert.That(options.Modes["DryRun"].Capabilities["whizbang.messaging.relay"]).IsEqualTo(CapabilityOutcome.Allow);
    await Assert.That(options.Modes[OperatingModes.ISOLATED].Allowlists["billing.email"]).IsEquivalentTo(["example.com"]);
    // An outcome that names nothing is ignored, so the default holds.
    await Assert.That(options.Modes[OperatingModes.ISOLATED].Capabilities.ContainsKey("app.bogus")).IsFalse();
  }

  [Test]
  [Arguments("Isolate", RestoreResponse.Isolate)]
  [Arguments("RefuseStart", RestoreResponse.RefuseStart)]
  [Arguments("whatever", RestoreResponse.Isolate)]
  public async Task OnRestoreDetected_UnknownTextKeepsTheSafeDefaultAsync(string text, RestoreResponse expected) {
    var options = _bind(new() { ["Whizbang:EnvironmentFence:OnRestoreDetected"] = text });
    await Assert.That(options.Fence.OnRestoreDetected).IsEqualTo(expected);
  }

  [Test]
  public async Task OnRestoreDetected_IsolateText_ResetsAnEarlierRefuseStartAsync() {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:EnvironmentFence:OnRestoreDetected"] = "Isolate" }).Build();
    var options = new OperatingModeOptions();
    options.Fence.OnRestoreDetected = RestoreResponse.RefuseStart;
    new ConfigureOperatingModeOptions(configuration).Configure(options);
    await Assert.That(options.Fence.OnRestoreDetected).IsEqualTo(RestoreResponse.Isolate);
  }

  [Test]
  // namespace, this environment, protected against it, listed
  [Arguments("PRODUCTION-bus.example", "production", false, true)]
  [Arguments("production-bus.example", "staging", true, true)]
  [Arguments("production-bus.example", null, true, true)]
  [Arguments("shared-bus.example", "production", true, true)]
  [Arguments("staging-bus.example", "staging", false, false)]
  [Arguments(null, "staging", false, false)]
  public async Task ProtectedNamespace_OwnerConnectsInAnyMode_OtherEnvironmentsAndRestoredCopiesNeverConnectAsync(
      string? ns, string? environmentId, bool protectedAgainst, bool listed) {
    var fence = new EnvironmentFenceOptions();
    fence.ProtectedNamespaces.Add(new ProtectedNamespace("production-bus.example ", "production"));
    fence.ProtectedNamespaces.Add(new ProtectedNamespace("shared-bus.example", ""));

    await Assert.That(fence.IsProtectedAgainst(ns, environmentId)).IsEqualTo(protectedAgainst);
    await Assert.That(fence.IsListed(ns)).IsEqualTo(listed);
  }

  [Test]
  public async Task ProtectedNamespace_AddedInCodeWithoutANamespaceOrOwner_NeverMatches_OrProtectsAgainstEveryInstanceAsync() {
    // Configuration never binds a null, but code can add an entry from a caller without nullable annotations.
    var fence = new EnvironmentFenceOptions();
    fence.ProtectedNamespaces.Add(new ProtectedNamespace(null!, "production"));
    fence.ProtectedNamespaces.Add(new ProtectedNamespace("ownerless-bus.example", null!));

    // An entry without a namespace names no broker.
    await Assert.That(fence.IsListed("production-bus.example")).IsFalse();
    // An entry without an owner is owned by no environment, like an empty owner from configuration: every instance is
    // kept off it, one without an environment id included.
    await Assert.That(fence.IsListed("ownerless-bus.example")).IsTrue();
    await Assert.That(fence.IsProtectedAgainst("ownerless-bus.example", "staging")).IsTrue();
    await Assert.That(fence.IsProtectedAgainst("ownerless-bus.example", null)).IsTrue();
  }

  [Test]
  public async Task AllowlistEntries_WithoutAValue_AreIgnoredAsync() {
    var options = _bind(new() {
      ["Whizbang:OperatingModes:Isolated:Allowlists:billing.email:0"] = "example.com",
      ["Whizbang:OperatingModes:Isolated:Allowlists:billing.email:1"] = null,
      ["Whizbang:OperatingModes:Isolated:Allowlists:billing.email:2:nested"] = "not a target",
    });

    await Assert.That(options.Modes[OperatingModes.ISOLATED].Allowlists["billing.email"]).IsEquivalentTo(["example.com"]);
  }
}
