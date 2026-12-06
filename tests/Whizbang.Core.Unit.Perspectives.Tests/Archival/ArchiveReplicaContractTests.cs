// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Archival;

/// <summary>
/// The archive's replica contract (#2870): a replica is a full location, Required unless it says otherwise; every
/// configured location is a different place; the selection carries the replicas beside the primary store; the repair
/// step's budget defaults and refusals; the step runs one budgeted repair per cycle through the coordinator, and nothing
/// without one; and the backfill command is a control-plane system command.
/// </summary>
/// <docs>fundamentals/events/archive-store#archive-replicas</docs>
public class ArchiveReplicaContractTests {
  private static ArchiveLocation _at(string container, string endpoint = "https://account.example", string name = "default") =>
    new("test", endpoint, name, container);

  [Test]
  public async Task Replica_IsRequiredByDefault_AndNamesItsStoresLocationAsync() {
    var store = new Store(_at("replica"));

    var replica = new ArchiveReplica(store);

    await Assert.That(replica.Required).IsTrue().Because("a replica the service names is one it relies on unless it says otherwise");
    await Assert.That(replica.Location).IsEqualTo(store.Location);
    await Assert.That(new ArchiveReplica(store, Required: false).Required).IsFalse();
  }

  [Test]
  public async Task RefusalFor_EveryLocationIsAnotherPlace_WithAnEndpointAndALogicalNameAsync() {
    var primary = _at("primary");

    await Assert.That(ArchiveReplica.RefusalFor(primary, [])).IsNull();
    await Assert.That(ArchiveReplica.RefusalFor(primary, [new(new Store(_at("replica"))), new(new Store(_at("other", "https://second.example")))]))
      .IsNull();
    await Assert.That(ArchiveReplica.RefusalFor(primary, [new(new Store(_at(" PRIMARY ")))]))
      .Contains("the primary location").Because("locations are compared in normalized form: the same place written another way is the same place");
    await Assert.That(ArchiveReplica.RefusalFor(primary, [new(new Store(_at("replica"))), new(new Store(_at("Replica")))]))
      .Contains("more than once");
    await Assert.That(ArchiveReplica.RefusalFor(primary, [new(new Store(new ArchiveLocation("test", null, "default", "replica")))]))
      .Contains("no endpoint");
    await Assert.That(ArchiveReplica.RefusalFor(primary, [new(new Store(_at("replica", name: "a;b")))]))
      .Contains("logical name");
    await Assert.That(() => ArchiveReplica.RefusalFor(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => ArchiveReplica.RefusalFor(primary, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Selection_HasNoReplicasUnlessGivenThem_AndResolvesThemAsync() {
    var replica = new ArchiveReplica(new Store(_at("replica")), Required: false);
    var services = new ServiceCollection();
    services.TryAddWhizbangArchiveObjectStore(_ => new ArchiveObjectStoreSelection(new Store(_at("primary")), "code") { Replicas = [replica] });
    await using var provider = services.BuildServiceProvider();

    await Assert.That(new ArchiveObjectStoreSelection(null, "none").Replicas).IsEmpty()
      .Because("a single location is configured exactly as before");
    await Assert.That(ArchiveObjectStoreSelection.ResolveReplicas(provider)).IsEquivalentTo([replica]);
    await Assert.That(ArchiveObjectStoreSelection.ResolveReplicas(new ServiceCollection().BuildServiceProvider())).IsEmpty();
    await Assert.That(() => ArchiveObjectStoreSelection.ResolveReplicas(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Settings_RepairBudget_DefaultsToAHundredObjectsAnd256MiBPerRun_AndRefusesLessThanOneAsync() {
    var settings = new ArchiveObjectStoreSettings();

    await Assert.That(settings.RepairMaxObjectsPerRun).IsEqualTo(ArchiveObjectStoreSettings.DEFAULT_REPAIR_MAX_OBJECTS_PER_RUN);
    await Assert.That(ArchiveObjectStoreSettings.DEFAULT_REPAIR_MAX_OBJECTS_PER_RUN).IsEqualTo(100);
    await Assert.That(settings.RepairMaxBytesPerRun).IsEqualTo(256L * 1024 * 1024);
    await Assert.That(new ArchiveObjectStoreSettings { RepairMaxObjectsPerRun = 0 }.Refusal()).Contains("RepairMaxObjectsPerRun is 0");
    await Assert.That(new ArchiveObjectStoreSettings { RepairMaxBytesPerRun = 0 }.Refusal()).Contains("RepairMaxBytesPerRun is 0");
    await Assert.That(new ArchiveObjectStoreSettings { RepairMaxObjectsPerRun = 1, RepairMaxBytesPerRun = 1 }.Refusal()).IsNull();
  }

  [Test]
  public async Task RepairStep_RunsOneBudgetedRepairPerCycle_AndWithoutACoordinatorDoesNothingAsync() {
    var coordinator = new RecordingReplicas();
    var services = new ServiceCollection().BuildServiceProvider();

    var step = new ArchiveReplicaRepairStep(coordinator);
    await step.RunAsync(services, CancellationToken.None);
    await new ArchiveReplicaRepairStep(coordinator: null).RunAsync(services, CancellationToken.None);

    await Assert.That(step.Name).IsEqualTo("archive-replica-repair");
    await Assert.That(coordinator.Repairs).IsEqualTo(1);
    await Assert.That(async () => await step.RunAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task BackfillCommand_IsAControlPlaneSystemCommand_ThatStartsOrPausesEveryReplicaUnlessItNamesOneAsync() {
    var every = new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Pause);
    var one = new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Start, Container: "replica", Endpoint: "https://account.example");

    await Assert.That(every.Container).IsNull();
    await Assert.That(every.Endpoint).IsNull();
    await Assert.That(every.Matches(_at("anything"))).IsTrue();
    await Assert.That(one.Matches(_at(" REPLICA "))).IsTrue().Because("a location is named by its normalized form");
    await Assert.That(one.Matches(_at("replica", "https://ACCOUNT.example:443/"))).IsTrue();
    await Assert.That(one.Matches(_at("other"))).IsFalse();
    await Assert.That(one.Matches(_at("replica", "https://second.example"))).IsFalse();
    await Assert.That(new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Start, Container: "replica").Matches(_at("replica", "https://second.example")))
      .IsTrue().Because("a command naming only a container matches it on any account");
    await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(TypeNameFormatter.Format(typeof(ArchiveReplicaBackfillCommand)))).IsTrue();
    await Assert.That(() => one.Matches(null!)).Throws<ArgumentNullException>();
  }

  private sealed class Store(ArchiveLocation location) : IArchiveObjectStore {
    public ArchiveLocation Location { get; } = location;
    public ArchiveObjectStoreSettings Settings { get; } = new();
    public Task PrepareAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<bool> PutAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<byte[]> GetAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(Array.Empty<byte>());
    public Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public async IAsyncEnumerable<ArchiveObjectInfo> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
  }

  private sealed class RecordingReplicas : IArchiveReplicaCoordinator {
    public int Repairs { get; private set; }
    public IReadOnlyList<ArchiveReplica> Replicas { get; } = [];
    public Task<ArchiveReplicaRepairResult> RepairReplicasAsync(CancellationToken cancellationToken = default) {
      Repairs++;
      return Task.FromResult(new ArchiveReplicaRepairResult(0, 0, 0, 0));
    }
    public Task<IReadOnlyList<ArchiveReplicaProgress>> ReplicaProgressAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<int> SetReplicaBackfillPausedAsync(bool paused, Func<ArchiveLocation, bool>? which = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<long> RepointLocationAsync(long fromLocationId, ArchiveLocation to, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}
