// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Security.Attributes;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>A receptor whose whole job is an email: the generator records its capability.</summary>
[RequiresCapability("billing.email")]
internal sealed class SendsInvoiceEmail;

/// <summary>A receptor with no capability.</summary>
internal sealed class SendsNothing;

/// <summary>
/// #2714: [RequiresCapability] is recorded by the generator and applied before the receptor runs, on every invocation
/// path, as a receptor interceptor.
/// </summary>
[Category("OperatingMode")]
public class RequiresCapabilityTests {
  private static readonly MessageEnvelope<string> _envelope = new() {
    MessageId = new MessageId(TrackedGuid.New()),
    Payload = "invoice",
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
  };

  private sealed class CountingSubstitute : IExternalEffectSubstitute {
    public int Runs { get; private set; }
    public string Capability => "billing.email";

    public Task<object?> RunAsync(string target, CancellationToken cancellationToken) {
      Runs++;
      return Task.FromResult<object?>(null);
    }
  }

  private static (RequiresCapabilityInterceptor Interceptor, ExternalEffectGateTests.CapturingLedger Ledger) _build(
      CapabilityOutcome isolated, CountingSubstitute? substitute = null, IMeterFactory? meters = null) {
    var (gate, ledger, _) = ExternalEffectGateTests.Build(isolated, meters: meters, substitutes: substitute is null ? [] : [substitute]);
    return (new RequiresCapabilityInterceptor(gate, substitute is null ? [] : [substitute]), ledger);
  }

  [Test]
  public async Task RequiresCapability_IsRecordedByTheGenerator_NoReflectionAsync() {
    await Assert.That(RequiredCapabilities.Of(typeof(SendsInvoiceEmail))).IsEqualTo("billing.email");
    await Assert.That(RequiredCapabilities.Of(typeof(SendsNothing))).IsNull();
    await Assert.That(() => RequiredCapabilities.Of(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RequiredCapabilities.Register(null!, "x")).Throws<ArgumentNullException>();
    await Assert.That(() => RequiredCapabilities.Register(typeof(SendsNothing), " ")).Throws<ArgumentException>();
    await Assert.That(new RequiresCapabilityAttribute("x").Capability).IsEqualTo("x");
  }

  [Test]
  public async Task RequiresCapability_Allow_RunsTheReceptor_AndAReceptorWithoutOneIsNotAskedAboutAsync() {
    var (allowing, _) = _build(CapabilityOutcome.Allow);
    var (suppressing, ledger) = _build(CapabilityOutcome.Suppress);

    var allowed = await allowing.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);
    var unrelated = await suppressing.CanInvokeAsync(typeof(SendsNothing), _envelope, null);

    await Assert.That(allowed.Allow).IsTrue();
    await Assert.That(unrelated.Allow).IsTrue();
    await Assert.That(ledger.Entries).IsEmpty();
    await Assert.That(async () => await allowing.CanInvokeAsync(null!, _envelope, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task RequiresCapability_Suppress_CompletesTheMessageAsSuppressed_WithoutRunningTheReceptorAsync() {
    var (interceptor, ledger) = _build(CapabilityOutcome.Suppress);

    var result = await interceptor.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);

    // DropQuiet: the receptor is skipped, the message completes, and nothing is retried or dead-lettered.
    await Assert.That(result.Allow).IsFalse();
    await Assert.That(result.OnDenied).IsEqualTo(DeniedAction.DropQuiet);
    var entry = ledger.Entries.Single();
    await Assert.That(entry.Capability).IsEqualTo("billing.email");
    await Assert.That(entry.Target).Contains(nameof(SendsInvoiceEmail));
  }

  [Test]
  public async Task RequiresCapability_Allowlist_FailsClosed_SinceAnAttributeHasNoTargetAsync() {
    var (interceptor, ledger) = _build(CapabilityOutcome.Allowlist);

    var result = await interceptor.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);

    await Assert.That(result.OnDenied).IsEqualTo(DeniedAction.DropQuiet);
    await Assert.That(ledger.Entries).Count().IsEqualTo(1);
  }

  [Test]
  public async Task RequiresCapability_Substitute_RunsTheSubstituteInstead_OrSuppressesWithoutOneAsync() {
    var substitute = new CountingSubstitute();
    var (withSubstitute, ledger) = _build(CapabilityOutcome.Substitute, substitute);
    var (withoutSubstitute, otherLedger) = _build(CapabilityOutcome.Substitute);

    var substituted = await withSubstitute.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);
    var suppressed = await withoutSubstitute.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);

    await Assert.That(substitute.Runs).IsEqualTo(1);
    await Assert.That(substituted.OnDenied).IsEqualTo(DeniedAction.DropQuiet);
    await Assert.That(substituted.Reason).Contains("substituted");
    await Assert.That(ledger.Entries).IsEmpty();
    await Assert.That(suppressed.OnDenied).IsEqualTo(DeniedAction.DropQuiet);
    await Assert.That(otherLedger.Entries).Count().IsEqualTo(1);
  }

  [Test]
  public async Task RequiresCapability_Substitute_CountsTheSubstitution_AsTheGateDoesAsync() {
    var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var meters = services.GetRequiredService<IMeterFactory>();
    using var substituted = new MetricCollector<long>(
      meters, OperatingStateEngine.METER_NAME, ExternalEffectGate.SUBSTITUTED_COUNTER);
    var (interceptor, _) = _build(CapabilityOutcome.Substitute, new CountingSubstitute(), meters);
    var (withoutSubstitute, _) = _build(CapabilityOutcome.Substitute, meters: meters);

    _ = await interceptor.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);
    // Suppressed for want of a substitute: not a substitution.
    _ = await withoutSubstitute.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);

    var measurement = substituted.GetMeasurementSnapshot().Single();
    await Assert.That(measurement.Value).IsEqualTo(1);
    await Assert.That(measurement.Tags["capability"]).IsEqualTo("billing.email");
  }

  [Test]
  public async Task RequiresCapability_Hold_NamesTheHeldCapability_SoTheInboxCanParkItAsync() {
    // The held capability is named so the inbox parks the message on its lock; Throw is what any path that cannot park
    // does (the attempt fails and is retried). Deny names none, so it is never parked.
    var (held, heldLedger) = _build(CapabilityOutcome.Hold);
    var (denied, _) = _build(CapabilityOutcome.Deny);

    var holding = await held.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);
    var denying = await denied.CanInvokeAsync(typeof(SendsInvoiceEmail), _envelope, null);

    await Assert.That(holding.OnDenied).IsEqualTo(DeniedAction.Throw);
    await Assert.That(holding.Reason).Contains("Hold");
    await Assert.That(holding.HeldCapability).IsEqualTo("billing.email");
    await Assert.That(denying.HeldCapability).IsNull();
    await Assert.That(denying.OnDenied).IsEqualTo(DeniedAction.Throw);
    await Assert.That(denying.Reason).Contains("denied");
    await Assert.That(heldLedger.Entries).IsEmpty();
    await Assert.That(() => new RequiresCapabilityInterceptor(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => new RequiresCapabilityInterceptor(ExternalEffectGateTests.Build(CapabilityOutcome.Allow).Gate, null!))
      .Throws<ArgumentNullException>();
  }
}
