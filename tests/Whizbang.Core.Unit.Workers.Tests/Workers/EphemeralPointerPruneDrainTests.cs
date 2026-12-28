// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3354: a cycle's share of the pointer prune is many short calls. It held one connection for as long as it had pointers to
/// remove; now each call is its own, nothing is held between two, and the cycle stops at its budget.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/EphemeralPointerPruneDrain.cs</code-under-test>
[Category("Workers")]
public class EphemeralPointerPruneDrainTests {
  private static readonly EphemeralPointerPruneResult _more = new(10, EphemeralPointerPruneResult.MORE_DUE);
  private static readonly EphemeralPointerPruneResult _done = new(3, "ok");

  [Test]
  public async Task ACycle_CallsUntilTheDrainIsDone_HoldingALeaseForEachCallAloneAsync() {
    var log = new List<string>();
    var coordinator = new PruneCoordinator(log, _more, _more, _done);
    var pruned = new List<long>();

    var deferred = await _runAsync(coordinator, new Admission(log), pruned: pruned);

    await Assert.That(deferred).IsFalse();
    await Assert.That(pruned).IsEquivalentTo([10L, 10L, 3L]);
    await Assert.That(string.Join(' ', log)).IsEqualTo("call admit call:lent release admit call:lent release")
      .Because("the first call asks for no admission; each later one runs on its lease's connection, given back before the next");
  }

  [Test]
  [Arguments("ok")]
  [Arguments("disabled")]
  [Arguments("not due")]
  [Arguments("running on another instance")]
  public async Task ACallWithNothingMoreDue_EndsTheCyclesShare_AndAsksForNoAdmissionAsync(string status) {
    var log = new List<string>();

    var deferred = await _runAsync(new PruneCoordinator(log, new EphemeralPointerPruneResult(0, status)), new Admission(log));

    await Assert.That(deferred).IsFalse();
    await Assert.That(string.Join(' ', log)).IsEqualTo("call");
  }

  [Test]
  public async Task ACycle_StopsAtItsBudget_AndTheNextGoesOnAsync() {
    var clock = new FakeTimeProvider();
    var log = new List<string>();
    var coordinator = new PruneCoordinator(log, _more, _more, _more, _done) { OnCall = _ => clock.Advance(TimeSpan.FromSeconds(20)) };

    await _runAsync(coordinator, clock: clock, budget: TimeSpan.FromSeconds(60));
    await Assert.That(coordinator.Calls).IsEqualTo(3).Because("three calls of twenty seconds spend the minute");

    await _runAsync(coordinator, clock: clock, budget: TimeSpan.FromSeconds(60));
    await Assert.That(coordinator.Calls).IsEqualTo(4).Because("the next cycle goes on, and its first call ends the drain");
  }

  [Test]
  public async Task ACanceledDrain_StartsNoFurtherCall_AndKeepsTheCountOfTheOnesThatEndedAsync() {
    using var stopping = new CancellationTokenSource();
    var log = new List<string>();
    var coordinator = new PruneCoordinator(log, _more, _more, _more) { OnCall = call => { if (call == 2) { stopping.Cancel(); } } };
    var pruned = new List<long>();

    await Assert.That(async () => await _runAsync(coordinator, new Admission(log), pruned: pruned, cancellationToken: stopping.Token))
      .Throws<OperationCanceledException>();

    await Assert.That(pruned).IsEquivalentTo([10L, 10L]);
    await Assert.That(log[^1]).IsEqualTo("release").Because("nothing is held once the drain stops");
  }

  [Test]
  public async Task AServerTooBusyForTheNextCall_EndsTheCyclesShareAsync() {
    var log = new List<string>();
    var coordinator = new PruneCoordinator(log, _more, _more);

    var deferred = await _runAsync(coordinator, new Admission(log) { Refuse = true });

    await Assert.That(deferred).IsTrue();
    await Assert.That(coordinator.Calls).IsEqualTo(1);
  }

  [Test]
  public async Task ACallThatFails_GivesItsLeaseBackAsync() {
    var log = new List<string>();
    var coordinator = new PruneCoordinator(log, _more, _more) {
      OnCall = call => { if (call == 2) { throw new InvalidOperationException("prune failed"); } },
    };

    await Assert.That(async () => await _runAsync(coordinator, new Admission(log))).Throws<InvalidOperationException>();

    await Assert.That(log[^1]).IsEqualTo("release");
  }

  [Test]
  public async Task ALeaseThatLendsNoConnection_LeavesTheCallOnItsOwnAsync() {
    var log = new List<string>();

    await _runAsync(new PruneCoordinator(log, _more, _done), new Admission(log) { Lends = false });

    await Assert.That(string.Join(' ', log)).IsEqualTo("call admit call release")
      .Because("on the maintenance lane the call already runs on the slot's connection");
  }

  [Test]
  public async Task MissingArguments_AreRefusedAsync() {
    var coordinator = new PruneCoordinator([], _done);

    await Assert.That(async () => await EphemeralPointerPruneDrain.RunAsync(null!, null, TimeSpan.Zero, TimeProvider.System, static _ => { }, default))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await EphemeralPointerPruneDrain.RunAsync(coordinator, null, TimeSpan.Zero, null!, static _ => { }, default))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await EphemeralPointerPruneDrain.RunAsync(coordinator, null, TimeSpan.Zero, TimeProvider.System, null!, default))
      .Throws<ArgumentNullException>();
  }

  private static Task<bool> _runAsync(
      IWorkCoordinator coordinator, IHeavyWorkAdmission? admission = null, List<long>? pruned = null, TimeProvider? clock = null,
      TimeSpan? budget = null, CancellationToken cancellationToken = default) =>
    EphemeralPointerPruneDrain.RunAsync(coordinator, admission, budget ?? TimeSpan.FromMinutes(1), clock ?? new FakeTimeProvider(),
      (pruned ?? []).Add, cancellationToken);

  private sealed class Admission(List<string> log) : IHeavyWorkAdmission {
    public bool Refuse { get; init; }
    public bool Lends { get; init; } = true;

    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      log.Add("admit");
      if (Refuse) {
        return Task.FromResult<IAsyncDisposable?>(null);
      }
      return Task.FromResult<IAsyncDisposable?>(Lends ? new LendingLease(log) : new PlainLease(log));
    }
  }

  private sealed class PlainLease(List<string> log) : IAsyncDisposable {
    public ValueTask DisposeAsync() {
      log.Add("release");
      return ValueTask.CompletedTask;
    }
  }

  private sealed class LendingLease(List<string> log) : IHeavyWorkLease {
    public DbConnection? Connection { get; } = new NpgsqlConnection();

    public ValueTask DisposeAsync() {
      log.Add("release");
      return ValueTask.CompletedTask;
    }
  }

  internal sealed class PruneCoordinator(List<string> log, params EphemeralPointerPruneResult[] results) : IWorkCoordinator {
    public int Calls { get; private set; }
    public Action<int> OnCall { get; init; } = static _ => { };

    public Task<EphemeralPointerPruneResult> PruneAncientEphemeralPointersAsync(CancellationToken cancellationToken = default) {
      Calls++;
      log.Add(PinnedConnectionContext.Current is null ? "call" : "call:lent");
      OnCall(Calls);
      return Task.FromResult(results[Calls - 1]);
    }

    // Unused IWorkCoordinator surface for these tests.
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
  }
}
