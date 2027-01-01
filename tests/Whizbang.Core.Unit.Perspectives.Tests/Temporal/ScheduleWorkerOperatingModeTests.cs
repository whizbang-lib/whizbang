// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Signals;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// #2712: whizbang.schedules. Held (the default in Isolated and ReadOnly), a tick claims nothing, so a restored copy's
/// overdue schedules do not fire at once; when the capability returns they fire on the next tick.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleWorker.cs</code-under-test>
public class ScheduleWorkerOperatingModeTests {
  private sealed class CountingClaimer : IScheduleClaimer {
    public int Claims { get; private set; }

    public Task<int> ClaimDueSchedulesAsync(int limit, CancellationToken cancellationToken = default) {
      Claims++;
      return Task.FromResult(0);
    }

    public Task<DateTimeOffset?> GetNextFireTimeAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

    public Task<ScheduleOverdueReading?> GetOverdueSchedulesAsync(TimeSpan bound, CancellationToken cancellationToken = default) =>
      Task.FromResult<ScheduleOverdueReading?>(null);
  }

  private sealed class FailingBindingStore : IEnvironmentBindingStore {
    public Task<(string Host, string Database)> CurrentDatabaseAsync(CancellationToken cancellationToken) =>
      throw new InvalidOperationException("database unreachable");
    public Task<EnvironmentBinding?> ReadBindingAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();
    public Task<EnvironmentBinding> BindAsync(EnvironmentBinding binding, CancellationToken cancellationToken) => throw new InvalidOperationException();
    public Task RebindAsync(EnvironmentBinding binding, string reason, CancellationToken cancellationToken) => throw new InvalidOperationException();
    public Task<EnvironmentBinding?> ReadProvisionalAsync(EnvironmentIdentity current, CancellationToken cancellationToken) => throw new InvalidOperationException();
    public Task<EnvironmentBinding> RecordProvisionalAsync(EnvironmentBinding provisional, CancellationToken cancellationToken) => throw new InvalidOperationException();
  }

  private static (ScheduleWorker Worker, CountingClaimer Claimer, IConfigurationRoot Configuration, IOperatingState State) _build(
      string mode, bool failingFence = false) {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:OperatingMode"] = mode }).Build();
    var claimer = new CountingClaimer();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<IScheduleClaimer>(claimer);
    if (failingFence) {
      services.AddSingleton<IEnvironmentBindingStore>(new FailingBindingStore());
    }
    services.AddWhizbangOperatingState();
    var provider = services.BuildServiceProvider();
    var state = provider.GetRequiredService<IOperatingState>();
    var worker = new ScheduleWorker(
      provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new TemporalOptions()), NullLogger<ScheduleWorker>.Instance,
      NullLoggerFactory.Instance, NullSignalBus.Instance);
    return (worker, claimer, configuration, state);
  }

  [Test]
  public async Task Isolated_Schedules_AreHeld_OverdueSchedulesDoNotFireAsync() {
    var (worker, claimer, configuration, state) = _build("Isolated");
    using var disposeWorker = worker;

    await Assert.That(await worker.TickOnceAsync()).IsEqualTo(0);
    await Assert.That(claimer.Claims).IsEqualTo(0);

    var changed = false;
    state.Changed += _ => changed = true;
    configuration["Whizbang:OperatingMode"] = "Normal";
    configuration.Reload();
    // The reload is applied in the reload's own flow: nothing in it waits on I/O.
    await Assert.That(changed).IsTrue();
    await worker.ApplyAsync(state.Current, CancellationToken.None);

    _ = await worker.TickOnceAsync();
    await Assert.That(claimer.Claims).IsEqualTo(1);
  }

  [Test]
  public async Task AnUnresolvedState_HoldsSchedulesAsync() {
    var (worker, claimer, _, _) = _build("Normal", failingFence: true);
    using var disposeWorker = worker;

    await Assert.That(await worker.TickOnceAsync()).IsEqualTo(0);
    await Assert.That(claimer.Claims).IsEqualTo(0);
  }

  [Test]
  public async Task AResolvableState_IsResolvedBeforeTheTickAsync() {
    // A fence that resolves: the tick resolves the state first, then fires.
    var configuration = new ConfigurationBuilder().Build();
    var claimer = new CountingClaimer();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<IScheduleClaimer>(claimer);
    services.AddSingleton<IOperatingStateStore>(new EmptyStore());
    services.AddWhizbangOperatingState();
    await using var provider = services.BuildServiceProvider();
    using var worker = new ScheduleWorker(
      provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new TemporalOptions()), NullLogger<ScheduleWorker>.Instance,
      NullLoggerFactory.Instance, NullSignalBus.Instance);

    _ = await worker.TickOnceAsync();

    await Assert.That(claimer.Claims).IsEqualTo(1);
  }

  private sealed class EmptyStore : IOperatingStateStore {
    public Task<PersistedOperatingState?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult<PersistedOperatingState?>(null);
    public Task<PersistedOperatingState> WriteAsync(string mode, Guid requestId, string reason, string actor, Guid? bindingId, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
    public Task RecordAsync(OperatingStateSource source, string fromMode, string toMode, string reason, string actor, CancellationToken cancellationToken) =>
      Task.CompletedTask;
    public Task<PersistedOperatingState?> WriteFleetAsync(
        Whizbang.Core.OperatingMode.Fleet.RequestOperatingModeChange request, string mode, Guid? bindingId, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
  }
}
