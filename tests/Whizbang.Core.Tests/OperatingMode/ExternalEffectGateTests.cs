// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Security;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2714: the external-effect gate runs, substitutes or suppresses an application's effect by its capability's
/// outcome, records every suppression in the dry-run ledger, and counts it.
/// </summary>
[Category("OperatingMode")]
public class ExternalEffectGateTests {
  private const string EMAIL = "billing.email";

  internal sealed class CapturingLedger : IDryRunLedger {
    public List<DryRunEntry> Entries { get; } = [];
    public void Record(DryRunEntry entry) => Entries.Add(entry);
  }

  private sealed class TenantScope(string tenantId) : IScopeContext {
    public PerspectiveScope Scope { get; } = new() { TenantId = tenantId };
    public IReadOnlyDictionary<string, string> Claims => new Dictionary<string, string>();
    public IReadOnlySet<string> Roles => new HashSet<string>();
    public IReadOnlySet<Permission> Permissions => new HashSet<Permission>();
    public IReadOnlySet<SecurityPrincipalId> SecurityPrincipals => new HashSet<SecurityPrincipalId>();
    public string? ActualPrincipal => null;
    public string? EffectivePrincipal => null;
    public SecurityContextType ContextType => SecurityContextType.User;
    public bool HasPermission(Permission permission) => false;
    public bool HasAnyPermission(params Permission[] permissions) => false;
    public bool HasAllPermissions(params Permission[] permissions) => false;
    public bool HasRole(string roleName) => false;
    public bool HasAnyRole(params string[] roleNames) => false;
    public bool IsMemberOfAny(params SecurityPrincipalId[] principals) => false;
    public bool IsMemberOfAll(params SecurityPrincipalId[] principals) => false;
  }

  private sealed class FixedSubstitute(string capability, object? result) : IExternalEffectSubstitute {
    public List<string> Targets { get; } = [];
    public string Capability { get; } = capability;

    public Task<object?> RunAsync(string target, CancellationToken cancellationToken) {
      Targets.Add(target);
      return Task.FromResult(result);
    }
  }

  private static OperatingCapabilityDeclaration _declare(CapabilityOutcome isolated) {
    var services = new ServiceCollection();
    services.AddOperatingCapability(EMAIL, c => c.When(ISOLATED, isolated));
    return (OperatingCapabilityDeclaration)services.Single(d => d.ServiceType == typeof(OperatingCapabilityDeclaration)).ImplementationInstance!;
  }

  internal static (ExternalEffectGate Gate, CapturingLedger Ledger, OperatingStateEngine Engine) Build(
      CapabilityOutcome isolated, string mode = ISOLATED, IMeterFactory? meters = null, IExternalEffectSubstitute[]? substitutes = null,
      params string[] allowlist) {
    var options = new OperatingModeOptions { Mode = mode };
    if (allowlist.Length > 0) {
      options.Modes[ISOLATED] = new OperatingModeDefinition();
      options.Modes[ISOLATED].Allowlists[EMAIL] = [.. allowlist];
    }
    var engine = Engines.Build(new TestOptionsMonitor(options), declarations: [_declare(isolated)]);
    var ledger = new CapturingLedger();
    var gate = new ExternalEffectGate(engine, ledger, substitutes ?? [], () => new OperatingModeIdentity("billing", Engines.InstanceOf("billing")),
      new FakeTimeProvider(DateTimeOffset.UnixEpoch), NullLogger<ExternalEffectGate>.Instance, meters);
    return (gate, ledger, engine);
  }

  [Test]
  public async Task Gate_Allow_RunsTheEffectAndReturnsItsResultAsync() {
    var (gate, ledger, _) = Build(CapabilityOutcome.Suppress, mode: NORMAL);
    var ran = 0;

    var withResult = await gate.RunAsync(EMAIL, "smtp", _ => Task.FromResult(42));
    var without = await gate.RunAsync(EMAIL, "smtp", _ => {
      ran++;
      return Task.CompletedTask;
    });
    var sync = gate.Run(EMAIL, "smtp", () => "sent");

    await Assert.That(withResult.Ran).IsTrue();
    await Assert.That(withResult.Value).IsEqualTo(42);
    await Assert.That(withResult.Outcome).IsEqualTo(CapabilityOutcome.Allow);
    await Assert.That(without.Ran).IsTrue();
    await Assert.That(without.WasSuppressed).IsFalse();
    await Assert.That(without.WasSubstituted).IsFalse();
    await Assert.That(ran).IsEqualTo(1);
    await Assert.That(sync.Value).IsEqualTo("sent");
    await Assert.That(ledger.Entries).IsEmpty();
  }

  [Test]
  public async Task Gate_Suppress_ReturnsSuppressed_RecordsTheLedger_AndIncrementsTheCounterAsync() {
    var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var meters = services.GetRequiredService<IMeterFactory>();
    using var suppressed = new MetricCollector<long>(meters, OperatingStateEngine.METER_NAME, ExternalEffectGate.SUPPRESSED_COUNTER);
    var (gate, ledger, _) = Build(CapabilityOutcome.Suppress, meters: meters);
    var ran = false;

    var outcome = await gate.RunAsync(EMAIL, "smtp", _ => {
      ran = true;
      return Task.CompletedTask;
    });
    var sync = gate.Run(EMAIL, "smtp", () => 1);

    await Assert.That(ran).IsFalse();
    await Assert.That(outcome.WasSuppressed).IsTrue();
    await Assert.That(outcome.Capability).IsEqualTo(EMAIL);
    await Assert.That(outcome.Outcome).IsEqualTo(CapabilityOutcome.Suppress);
    await Assert.That(sync.WasSuppressed).IsTrue();
    await Assert.That(sync.Value).IsEqualTo(0);
    await Assert.That(ledger.Entries).Count().IsEqualTo(2);
    await Assert.That(suppressed.GetMeasurementSnapshot().Sum(m => m.Value)).IsEqualTo(2);
    await Assert.That(suppressed.LastMeasurement!.Tags["capability"]).IsEqualTo(EMAIL);
  }

  [Test]
  public async Task DryRunLedger_RecordsCapabilityTargetTenantAndTime_AndNoPayloadAsync() {
    var (gate, ledger, _) = Build(CapabilityOutcome.Suppress);
    var previous = ScopeContextAccessor.CurrentContext;
    ScopeContextAccessor.CurrentContext = new TenantScope("tenant-1");
    try {
      _ = await gate.RunAsync(EMAIL, "smtp", _ => Task.FromResult("payload with someone@example.com"));
    } finally {
      ScopeContextAccessor.CurrentContext = previous;
    }

    var entry = ledger.Entries.Single();
    await Assert.That(entry.Capability).IsEqualTo(EMAIL);
    await Assert.That(entry.Target).IsEqualTo("smtp");
    await Assert.That(entry.Tenant).IsEqualTo("tenant-1");
    await Assert.That(entry.Service).IsEqualTo("billing");
    await Assert.That(entry.Instance).IsEqualTo(Engines.InstanceOf("billing"));
    await Assert.That(entry.Mode).IsEqualTo(ISOLATED);
    await Assert.That(entry.Outcome).IsEqualTo(CapabilityOutcome.Suppress);
    await Assert.That(entry.RecordedAt).IsEqualTo(DateTimeOffset.UnixEpoch);
    // The record has no member that could carry a payload or an address.
    await Assert.That(entry.ToString()).DoesNotContain("example.com");

    // Without a database the entry is logged.
    var logged = new LoggingDryRunLedger(NullLogger<LoggingDryRunLedger>.Instance);
    logged.Record(entry);
    await Assert.That(() => logged.Record(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new LoggingDryRunLedger(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Gate_Allowlist_RunsForAcceptedTargets_SuppressesTheRestAsync() {
    var (gate, ledger, _) = Build(CapabilityOutcome.Allowlist, allowlist: "example.com");

    var accepted = await gate.RunAsync(EMAIL, "a@example.com", _ => Task.FromResult(true));
    var refused = await gate.RunAsync(EMAIL, "a@elsewhere.test", _ => Task.FromResult(true));

    await Assert.That(accepted.Ran).IsTrue();
    await Assert.That(refused.WasSuppressed).IsTrue();
    await Assert.That(ledger.Entries.Single().Outcome).IsEqualTo(CapabilityOutcome.Allowlist);
  }

  [Test]
  public async Task Gate_Substitute_RunsTheSubstitute_OrSuppressesWithoutOneAsync() {
    var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var meters = services.GetRequiredService<IMeterFactory>();
    using var substituted = new MetricCollector<long>(meters, OperatingStateEngine.METER_NAME, ExternalEffectGate.SUBSTITUTED_COUNTER);
    var substitute = new FixedSubstitute("BILLING.EMAIL", 7);
    var (gate, ledger, _) = Build(CapabilityOutcome.Substitute, meters: meters, substitutes: [substitute]);

    var typed = await gate.RunAsync(EMAIL, "smtp", _ => Task.FromResult(1));
    var otherType = await gate.RunAsync(EMAIL, "smtp", _ => Task.FromResult("text"));
    var sync = gate.Run(EMAIL, "smtp", () => 1);

    await Assert.That(typed.WasSubstituted).IsTrue();
    await Assert.That(typed.Value).IsEqualTo(7);
    await Assert.That(otherType.Value).IsNull();
    await Assert.That(substitute.Targets).Count().IsEqualTo(2);
    await Assert.That(substituted.GetMeasurementSnapshot()).Count().IsEqualTo(2);
    // A synchronous effect cannot wait for a substitute: it is suppressed.
    await Assert.That(sync.WasSuppressed).IsTrue();

    var (uncounted, _, _) = Build(CapabilityOutcome.Substitute, substitutes: [substitute]);
    await Assert.That((await uncounted.RunAsync(EMAIL, "smtp", _ => Task.FromResult(1))).Value).IsEqualTo(7);

    var (withoutSubstitute, _, _) = Build(CapabilityOutcome.Substitute);
    var none = await withoutSubstitute.RunAsync(EMAIL, "smtp", _ => Task.FromResult(1));
    await Assert.That(none.WasSuppressed).IsTrue();
    await Assert.That(ledger.Entries).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Gate_HoldThrowsHeld_DenyThrowsDenied_AndAnUndeclaredCapabilityThrowsAsync() {
    var (held, _, _) = Build(CapabilityOutcome.Hold);
    var heldError = await Assert.That(async () => await held.RunAsync(EMAIL, "smtp", _ => Task.CompletedTask)).Throws<CapabilityHeldException>();
    await Assert.That(heldError!.Capability).IsEqualTo(EMAIL);

    var (denied, ledger, _) = Build(CapabilityOutcome.Deny);
    var deniedError = await Assert.That(() => denied.Run(EMAIL, "smtp", () => 1)).Throws<CapabilityDeniedException>();
    await Assert.That(deniedError!.Capability).IsEqualTo(EMAIL);
    await Assert.That(ledger.Entries).IsEmpty();

    await Assert.That(async () => await denied.RunAsync("never.declared", "x", _ => Task.CompletedTask)).Throws<InvalidOperationException>();
    await Assert.That(async () => await denied.RunAsync(EMAIL, "x", (Func<CancellationToken, Task>)null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await denied.RunAsync<int>(EMAIL, "x", null!)).Throws<ArgumentNullException>();
    await Assert.That(() => denied.Run<int>(EMAIL, "x", null!)).Throws<ArgumentNullException>();
    await Assert.That(() => denied.Decide(" ", "x")).Throws<ArgumentException>();
    await Assert.That(() => denied.Decide(EMAIL, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Gate_OverAStateThatIsNotTheEngine_DeniesWithoutCountingAsync() {
    var (_, _, engine) = Build(CapabilityOutcome.Deny);
    var gate = new ExternalEffectGate(new SnapshotOnlyState(engine.Current), new CapturingLedger(), [],
      () => new OperatingModeIdentity("billing", Guid.Empty), new FakeTimeProvider(DateTimeOffset.UnixEpoch), NullLogger<ExternalEffectGate>.Instance, null);

    await Assert.That(() => gate.Run(EMAIL, "smtp", () => 1)).Throws<CapabilityDeniedException>();
  }
}
