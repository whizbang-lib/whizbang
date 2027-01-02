// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Offloads;
using Whizbang.Core.RunControl;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Health;

/// <summary>
/// Covers the offload managed-resource health wiring: the <see cref="IMessageBodyStore.CheckConnectivityAsync"/>
/// default (returns <see langword="true"/>) and the smart registration in <c>AddWhizbangWorkers</c> — a real
/// probe of the store the offload options name, or assumed healthy when they name none.
/// </summary>
public class OffloadHealthWiringTests {

  /// <summary>Store that uses the default connectivity (always reachable).</summary>
  private sealed class DefaultStore : IMessageBodyStore {
    public string ProviderName => "fake";
    public Task<MessageBodyClaim> UploadAsync(ReadOnlyMemory<byte> body, string contentType,
      MessageBodyUploadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<ReadOnlyMemory<byte>> DownloadAsync(MessageBodyClaim claim,
      MessageBodyDownloadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task DeleteAsync(MessageBodyClaim claim,
      MessageBodyDeleteOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  }

  /// <summary>Store that reports unreachable — proves the source uses the probe, not assumed-healthy.</summary>
  private sealed class UnreachableStore : IMessageBodyStore {
    public string ProviderName => "fake";
    public ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
    public Task<MessageBodyClaim> UploadAsync(ReadOnlyMemory<byte> body, string contentType,
      MessageBodyUploadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<ReadOnlyMemory<byte>> DownloadAsync(MessageBodyClaim claim,
      MessageBodyDownloadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task DeleteAsync(MessageBodyClaim claim,
      MessageBodyDeleteOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  }

  [Test]
  public async Task DefaultCheckConnectivity_ReturnsTrueAsync() {
    IMessageBodyStore store = new DefaultStore();
    await Assert.That(await store.CheckConnectivityAsync()).IsTrue();
  }

  private const string PROVIDER = "fake";

  // Registers the way every host does: the offload hook's options name a provider, and the store is keyed by that name.
  private static async Task<ComponentState> _offloadStateAsync(
      LifecyclePhase phase, string? providerName, Action<IServiceCollection>? registerStore = null) {
    var services = new ServiceCollection();
    services.AddWhizbangWorkers();
    services.AddWhizbangBodyOffload();
    services.Configure<MessageBodyOffloadOptions>(options => options.ProviderName = providerName);
    registerStore?.Invoke(services);
    await using var provider = services.BuildServiceProvider();
    var lifecycle = provider.GetRequiredService<IWhizbangLifecycleState>();
    await lifecycle.AdvanceToAsync(phase, CancellationToken.None);
    var source = provider.GetServices<IWhizbangHealthSource>().Single(s => s.Component == "offload");
    return (await source.ReportAsync(CancellationToken.None)).State;
  }

  [Test]
  public async Task ConfiguredStore_Reachable_WhileRunning_OperationalAsync()
    => await Assert.That(await _offloadStateAsync(LifecyclePhase.Running, PROVIDER,
        services => services.AddWhizbangMessageBodyStore<DefaultStore>(PROVIDER)))
      .IsEqualTo(ComponentState.Operational);

  /// <summary>A body store that cannot be reached is reported, through the keyed registration hosts use (#3467).</summary>
  [Test]
  public async Task ConfiguredStore_Unreachable_WhileRunning_FaultedAsync()
    => await Assert.That(await _offloadStateAsync(LifecyclePhase.Running, PROVIDER,
        services => services.AddWhizbangMessageBodyStore<UnreachableStore>(PROVIDER)))
      .IsEqualTo(ComponentState.Faulted);

  /// <summary>With several stores registered, the one the options name is probed, not another.</summary>
  [Test]
  public async Task TwoStores_TheConfiguredOneIsProbedAsync() {
    static void register(IServiceCollection services) => services
      .AddWhizbangMessageBodyStore<DefaultStore>("reachable")
      .AddWhizbangMessageBodyStore<UnreachableStore>("unreachable");

    await Assert.That(await _offloadStateAsync(LifecyclePhase.Running, "reachable", register)).IsEqualTo(ComponentState.Operational);
    await Assert.That(await _offloadStateAsync(LifecyclePhase.Running, "unreachable", register)).IsEqualTo(ComponentState.Faulted);
  }

  /// <summary>A provider name with no store under it fails every offload, so it is a fault and not "no offload".</summary>
  [Test]
  public async Task ConfiguredName_WithNoStoreRegistered_WhileRunning_FaultedAsync()
    => await Assert.That(await _offloadStateAsync(LifecyclePhase.Running, PROVIDER)).IsEqualTo(ComponentState.Faulted);

  /// <summary>A store that cannot be built faults its own component; it does not stop the other health sources resolving.</summary>
  [Test]
  public async Task ConfiguredStore_WhoseFactoryThrows_WhileRunning_FaultedAsync()
    => await Assert.That(await _offloadStateAsync(LifecyclePhase.Running, PROVIDER,
        services => services.AddKeyedSingleton<IMessageBodyStore>(PROVIDER,
          (_, _) => throw new InvalidOperationException("no account configured"))))
      .IsEqualTo(ComponentState.Faulted);

  [Test]
  public async Task ConfiguredStore_Unreachable_WhileMigrating_IsNotProbedAsync()
    => await Assert.That(await _offloadStateAsync(LifecyclePhase.Migrating, PROVIDER,
        services => services.AddWhizbangMessageBodyStore<UnreachableStore>(PROVIDER)))
      .IsEqualTo(ComponentState.PausedByDesign);

  /// <summary>With no provider name nothing is offloaded, so a store that is registered but unused cannot fail the service.</summary>
  [Test]
  [Arguments(null)]
  [Arguments(" ")]
  public async Task NoProviderName_AssumedHealthy_WhileRunning_OperationalAsync(string? providerName)
    => await Assert.That(await _offloadStateAsync(LifecyclePhase.Running, providerName,
        services => services.AddWhizbangMessageBodyStore<UnreachableStore>(PROVIDER)))
      .IsEqualTo(ComponentState.Operational);

  /// <summary>A host that never adds body offload still reports the component, healthy.</summary>
  [Test]
  public async Task OffloadNeverAdded_WhileRunning_OperationalAsync() {
    await using var provider = new ServiceCollection().AddWhizbangWorkers().BuildServiceProvider();
    await provider.GetRequiredService<IWhizbangLifecycleState>().AdvanceToAsync(LifecyclePhase.Running, CancellationToken.None);
    var source = provider.GetServices<IWhizbangHealthSource>().Single(s => s.Component == "offload");

    await Assert.That((await source.ReportAsync(CancellationToken.None)).State).IsEqualTo(ComponentState.Operational);
  }
}
