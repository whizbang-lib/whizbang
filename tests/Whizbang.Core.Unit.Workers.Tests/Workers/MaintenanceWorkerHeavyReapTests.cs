// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The ephemeral reap's two scans are heavy work (#2913): the bodies offered to a destruction hook and the pairs owed a
/// snapshot are each read inside a server-wide admission. A server too busy for them defers the read, and the reap then
/// deletes nothing it did not read: it never falls back to the unrestricted reap.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
[Category("Core")]
[Category("Workers")]
public class MaintenanceWorkerHeavyReapTests {
  private static readonly EphemeralDestructionTarget[] _batch = [
    new(new Guid("0192f1a0-0000-7000-8000-000000000021"), new Guid("0192f1a0-0000-7000-8000-0000000000c1"), "A"),
  ];

  private sealed class Hook : IDestructionHook {
    public int Before { get; private set; }

    public ValueTask<DestructionResult> OnBeforeDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) {
      Before++;
      return ValueTask.FromResult(DestructionResult.Proceed());
    }

    public ValueTask OnAfterDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  private sealed class Coordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public int BodyReads { get; private set; }
    public int PairReads { get; private set; }
    public int Unrestricted { get; private set; }
    public List<IReadOnlyCollection<Guid>?> Restricted { get; } = [];

    Task<IReadOnlyList<EphemeralDestructionTarget>> IWorkCoordinator.GetEphemeralBodiesAboutToReapAsync(CancellationToken cancellationToken) {
      BodyReads++;
      return Task.FromResult<IReadOnlyList<EphemeralDestructionTarget>>(_batch);
    }

    Task<IReadOnlyList<EphemeralSnapshotTarget>> IWorkCoordinator.GetEphemeralPairsNeedingSnapshotAsync(CancellationToken cancellationToken) {
      PairReads++;
      return Task.FromResult<IReadOnlyList<EphemeralSnapshotTarget>>([]);
    }

    Task<IReadOnlyList<MaintenanceResult>> IWorkCoordinator.PerformMaintenanceAsync(CancellationToken cancellationToken) {
      Unrestricted++;
      return Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
    }

    Task<IReadOnlyList<MaintenanceResult>> IWorkCoordinator.PerformMaintenanceAsync(IReadOnlyCollection<Guid>? ephemeralReapEventIds,
        CancellationToken cancellationToken) {
      Restricted.Add(ephemeralReapEventIds);
      return Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
    }
  }

  private sealed class Registry : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors => new HashSet<LifecycleStage>();
    public IReadOnlyList<Type> GetEventTypes() => [];
  }

  private sealed class ScriptedAdmission(bool admits) : IHeavyWorkAdmission {
    public List<string> Asked { get; } = [];
    public int Released { get; private set; }

    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      Asked.Add(kind);
      return Task.FromResult<IAsyncDisposable?>(admits ? new Lease(this) : null);
    }

    private sealed class Lease(ScriptedAdmission owner) : IAsyncDisposable {
      public ValueTask DisposeAsync() {
        owner.Released++;
        return ValueTask.CompletedTask;
      }
    }
  }

  private static async Task<(Coordinator Coordinator, Hook Hook)> _runAsync(IHeavyWorkAdmission admission, bool withRegistry = false) {
    var coordinator = new Coordinator();
    var hook = new Hook();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IDestructionHook>(hook);
    services.AddSingleton(admission);
    if (withRegistry) {
      services.AddSingleton<IPerspectiveRunnerRegistry>(new Registry());
    }
    var worker = new MaintenanceWorker(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }),
      NullLogger<MaintenanceWorker>.Instance);
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    return (coordinator, hook);
  }

  [Test]
  public async Task ADeferredDestructionRead_ReadsNothing_AndTheReapDeletesNothingAsync() {
    var admission = new ScriptedAdmission(admits: false);

    var (coordinator, hook) = await _runAsync(admission);

    await Assert.That(admission.Asked).Contains("ephemeral-reap-scan");
    await Assert.That(coordinator.BodyReads).IsEqualTo(0);
    await Assert.That(hook.Before).IsEqualTo(0);
    await Assert.That(coordinator.Unrestricted).IsEqualTo(0)
      .Because("a hook is registered, so the reap may delete only what was read for it, and nothing was");
    await Assert.That(coordinator.Restricted.Single()).IsEmpty();
  }

  [Test]
  public async Task AnAdmittedDestructionRead_RunsInsideItsLease_AndTheReapIsTheBatchAsync() {
    var admission = new ScriptedAdmission(admits: true);

    var (coordinator, hook) = await _runAsync(admission);

    await Assert.That(coordinator.BodyReads).IsEqualTo(1);
    await Assert.That(hook.Before).IsEqualTo(1);
    await Assert.That(admission.Released).IsEqualTo(admission.Asked.Count).Because("every lease taken is released");
    await Assert.That(coordinator.Restricted.Single()).IsEquivalentTo(_batch.Select(t => t.EventId));
  }

  [Test]
  public async Task ADeferredSnapshotPass_ReadsNoPairsAsync() {
    var admission = new ScriptedAdmission(admits: false);

    var (coordinator, _) = await _runAsync(admission, withRegistry: true);

    await Assert.That(admission.Asked).Contains("ephemeral-snapshot-scan");
    await Assert.That(coordinator.PairReads).IsEqualTo(0);
  }

  [Test]
  public async Task AnAdmittedSnapshotPass_ReadsThePairsInsideItsLeaseAsync() {
    var admission = new ScriptedAdmission(admits: true);

    var (coordinator, _) = await _runAsync(admission, withRegistry: true);

    await Assert.That(coordinator.PairReads).IsEqualTo(1);
    await Assert.That(admission.Released).IsEqualTo(admission.Asked.Count);
  }
}
