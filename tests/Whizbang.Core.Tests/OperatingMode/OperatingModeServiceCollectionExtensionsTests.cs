// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>#2712: the operating state's registration.</summary>
[Category("OperatingMode")]
public class OperatingModeServiceCollectionExtensionsTests {
  private static (ServiceProvider Provider, IConfigurationRoot Configuration) _build(
      Action<IServiceCollection>? configure = null, Dictionary<string, string?>? values = null) {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(values ?? []).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddLogging();
    configure?.Invoke(services);
    services.AddWhizbangOperatingState();
    return (services.BuildServiceProvider(), configuration);
  }

  [Test]
  public async Task AddWhizbangOperatingState_RegistersOneEngine_AsTheStateAndTheController_IdempotentlyAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangOperatingState();
    services.AddWhizbangOperatingState();
    await Assert.That(services.Count(d => d.ServiceType == typeof(OperatingStateEngine))).IsEqualTo(1);

    var (provider, _) = _build();
    await using var disposeProvider = provider;
    var state = provider.GetRequiredService<IOperatingState>();
    await Assert.That(state).IsSameReferenceAs(provider.GetRequiredService<IOperatingModeController>());
    await Assert.That(state.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(((OperatingStateEngine)state).NeedsResolution).IsFalse();
    await Assert.That(provider.GetServices<IHostedService>()).IsNotEmpty();
    await Assert.That(provider.GetRequiredService<OperatingStateResolutionService>()).IsNotNull();
    await Assert.That(() => OperatingModeServiceCollectionExtensions.AddWhizbangOperatingState(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ConfigOperatingMode_Isolated_HoldsMessagingFromTheMomentTheStateExistsAsync() {
    // The configured mode holds from the moment the state exists: nothing needs to run first.
    var (provider, _) = _build(values: new() { ["Whizbang:OperatingMode"] = "Isolated" });
    await using var disposeProvider = provider;

    var state = provider.GetRequiredService<IOperatingState>();

    await Assert.That(state.Mode).IsEqualTo(OperatingModes.ISOLATED);
    await Assert.That(state.Can(OperatingCapabilities.MESSAGING_RELAY)).IsFalse();
  }

  [Test]
  public async Task ABindingStore_RegistersTheFence_FromTheConfiguredEnvironmentAsync() {
    var bindings = new FakeBindingStore();
    var (provider, _) = _build(s => s.AddSingleton<IEnvironmentBindingStore>(bindings),
      new() { ["Whizbang:EnvironmentId"] = "env-a" });
    await using var disposeProvider = provider;

    var engine = provider.GetRequiredService<OperatingStateEngine>();
    var state = await engine.EnsureResolvedAsync();

    await Assert.That(engine.NeedsResolution).IsTrue();
    await Assert.That(state.Fence!.Verdict).IsEqualTo(EnvironmentFenceVerdict.Bound);
    await Assert.That(bindings.Binding!.Identity.EnvironmentId).IsEqualTo("env-a");
    await Assert.That(bindings.Binding.BoundBy).IsEqualTo("instance");
  }

  [Test]
  public async Task AddOperatingCapability_IsSeenByTheStateAsync() {
    var (provider, _) = _build(s => s.AddOperatingCapability("billing.email", c => c.When(OperatingModes.NORMAL, CapabilityOutcome.Substitute)));
    await using var disposeProvider = provider;

    var state = provider.GetRequiredService<IOperatingState>();

    await Assert.That(state.Outcome("billing.email")).IsEqualTo(CapabilityOutcome.Substitute);
    await Assert.That(() => new ServiceCollection().AddOperatingCapability(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task AddOperatingModeParticipant_IsToldOfTransitionsAsync() {
    var (provider, _) = _build(s => s.AddOperatingModeParticipant<CountingParticipant>());
    await using var disposeProvider = provider;

    _ = await provider.GetRequiredService<IOperatingModeController>().RequestAsync(OperatingModes.ISOLATED, "drill", "operator-1");

    var participant = (CountingParticipant)provider.GetServices<IOperatingModeParticipant>().Single();
    await Assert.That(participant.Transitioned).IsEqualTo(1);
  }

  [Test]
  public async Task AConfigurationReload_ChangesTheStateAsync() {
    var (provider, configuration) = _build();
    await using var disposeProvider = provider;
    var state = provider.GetRequiredService<IOperatingState>();
    OperatingStateSnapshot? changed = null;
    state.Changed += s => changed = s;

    configuration["Whizbang:OperatingMode"] = "ReadOnly";
    configuration.Reload();

    // The reload is applied in the reload's own flow: nothing in it waits on I/O.
    await Assert.That(changed).IsNotNull();
    await Assert.That(changed!.Mode).IsEqualTo(OperatingModes.READ_ONLY);
  }

  [Test]
  public async Task NoConfiguration_NeverReloadsAsync() {
    var source = new OperatingModeOptionsChangeTokenSource(null);
    var token = source.GetChangeToken();

    await Assert.That(source.Name).IsEqualTo(Microsoft.Extensions.Options.Options.DefaultName);
    await Assert.That(token.HasChanged).IsFalse();
    await Assert.That(token.ActiveChangeCallbacks).IsFalse();
    token.RegisterChangeCallback(_ => { }, null).Dispose();
  }

  private sealed class CountingParticipant : IOperatingModeParticipant {
    public int Transitioned { get; private set; }

    public ValueTask<OperatingModeVote> OnTransitioningAsync(OperatingStateTransition transition, CancellationToken cancellationToken) =>
      ValueTask.FromResult(OperatingModeVote.Go);

    public ValueTask OnTransitionedAsync(OperatingStateTransition transition, CancellationToken cancellationToken) {
      Transitioned++;
      return ValueTask.CompletedTask;
    }
  }
}
