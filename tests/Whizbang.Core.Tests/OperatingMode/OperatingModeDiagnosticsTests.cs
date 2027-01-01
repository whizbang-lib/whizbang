// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Diagnostics;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>#2712: the operating state's runtime diagnostics, each with its registry id.</summary>
[Category("OperatingMode")]
public class OperatingModeDiagnosticsTests {
  [Test]
  public async Task EachDiagnostic_HasItsRegistryIdAsync() {
    await Assert.That(OperatingModeDiagnostics.RestoredCopy.Id).IsEqualTo("WHIZ704");
    await Assert.That(OperatingModeDiagnostics.ForeignBroker.Id).IsEqualTo("WHIZ705");
    await Assert.That(OperatingModeDiagnostics.ProtectedNamespaceRefused.Id).IsEqualTo("WHIZ706");
    await Assert.That(OperatingModeDiagnostics.UnknownMode.Id).IsEqualTo("WHIZ707");
    await Assert.That(OperatingModeDiagnostics.UndeclaredCapability.Id).IsEqualTo("WHIZ708");
    await Assert.That(OperatingModeDiagnostics.LoosenRefused.Id).IsEqualTo("WHIZ709");
    await Assert.That(OperatingModeDiagnostics.RebindLeftSet.Id).IsEqualTo("WHIZ710");
    await Assert.That(OperatingModeDiagnostics.AutoRebindSkipped.Id).IsEqualTo("WHIZ712");
    await Assert.That(OperatingModeDiagnostics.DatastoreDisconnected.Id).IsEqualTo("WHIZ714");
    await Assert.That(new WhizbangRuntimeDiagnostic("WHIZ999", "t").ToString()).IsEqualTo("WHIZ999: t");
  }

  [Test]
  [Arguments(EnvironmentFenceVerdict.RestoredCopy, "WHIZ704")]
  [Arguments(EnvironmentFenceVerdict.ForeignBroker, "WHIZ705")]
  [Arguments(EnvironmentFenceVerdict.Match, null)]
  [Arguments(EnvironmentFenceVerdict.Bound, null)]
  public async Task For_NamesTheDiagnosticOfAnIsolatingVerdictAsync(EnvironmentFenceVerdict verdict, string? id) {
    await Assert.That(OperatingModeDiagnostics.For(verdict)?.Id).IsEqualTo(id);
  }

  [Test]
  public async Task Fence_OnRestoreDetected_DefaultsToIsolate_AndLogsTheDiagnosticAsync() {
    var recorded = new EnvironmentBinding(Guid.Parse("11111111-1111-4111-8111-111111111111"),
      new EnvironmentIdentity("db.source", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first");
    var result = new EnvironmentFenceResult(EnvironmentFenceVerdict.RestoredCopy, false, recorded,
      new EnvironmentIdentity("db.copy", "app", "bus.example", "env-a"), null);

    var text = OperatingModeDiagnostics.Describe(result);

    await Assert.That(text).StartsWith("WHIZ704").And.Contains("db.source").And.Contains("db.copy")
      .And.Contains("not checked").And.Contains("RebindEnvironment");
    await Assert.That(OperatingModeDiagnostics.Describe(result with { Verdict = EnvironmentFenceVerdict.Match, Broker = BrokerMarkerCheck.Matches }))
      .StartsWith("Environment fence: Match").And.Contains("Matches");
    await Assert.That(new OperatingModeOptions().Fence.OnRestoreDetected).IsEqualTo(RestoreResponse.Isolate);
    await Assert.That(() => OperatingModeDiagnostics.Describe(null!)).Throws<ArgumentNullException>();
  }
}
