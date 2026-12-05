// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

[NotInParallel(Order = 100)]
public class OutboxCompletionFlushWorkerTests {

  private sealed class CapturingCoordinator : IWorkCoordinator {
    public TaskCompletionSource<IReadOnlyList<Guid>> FirstBatch { get; } = new();
    private readonly Lock _gate = new();
    private readonly List<Guid> _completed = [];
    private readonly List<Guid> _sentWithoutPosition = [];
    public int Expected { get; set; } = int.MaxValue;
    public TaskCompletionSource<(Guid[] Completed, Guid[] SentWithoutPosition)> AllLanded { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<int> CompleteOutboxPublishedAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default) {
      FirstBatch.TrySetResult(ids);
      return Task.FromResult(ids.Count);
    }
    public Task<int> CompleteOutboxPublishedAsync(IReadOnlyList<Guid> ids, bool debugMode, CancellationToken cancellationToken = default) {
      FirstBatch.TrySetResult(ids);
      return Task.FromResult(ids.Count);
    }
    public Task<int> CompleteOutboxPublishedAsync(IReadOnlyList<Guid> ids, IReadOnlyList<long?>? epochs,
        IReadOnlyList<Guid>? sentWithoutPosition, bool debugMode, CancellationToken cancellationToken = default) {
      lock (_gate) {
        _completed.AddRange(ids);
        _sentWithoutPosition.AddRange(sentWithoutPosition ?? []);
        if (_completed.Count >= Expected) {
          AllLanded.TrySetResult(([.. _completed], [.. _sentWithoutPosition]));
        }
      }
      FirstBatch.TrySetResult(ids);
      return Task.FromResult(ids.Count);
    }
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default)
      => throw new InvalidOperationException("not used");
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  [Test]
  public async Task EnqueuedIds_FlushedToCoordinatorAsync() {
    var coord = new CapturingCoordinator();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();

    var worker = new OutboxCompletionFlushWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new OutboxCompletionFlushWorkerOptions {
        Flusher = new BatchFlusherOptions {
          MaxBatchSize = 100,
          CoalesceWindowMs = 25,
          ImmediateFlushThreshold = 5,
          ChannelCapacity = 1_000
        }
      }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<OutboxCompletionFlushWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    var id = TrackedGuid.New();
    await worker.EnqueueAsync(id);

    // 30s tolerates heavy parallel load on a contended test machine running 12k+ tests
    // across 10 modules — the BatchFlusher's Task.Run startup can be queued for several
    // seconds when the scheduler is saturated.
    var batch = await coord.FirstBatch.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await Assert.That(batch.Count).IsGreaterThanOrEqualTo(1);
    await Assert.That(batch).Contains((Guid)id);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// #2825: the drain says, with each completion, whether the message left without its commit sequence, and the flush
  /// hands those ids to the coordinator beside the batch, so the store records what was actually sent.
  /// </summary>
  [Test]
  public async Task EnqueuedIds_SentWithoutTheirPosition_ReachTheCoordinatorBesideTheBatchAsync() {
    var coord = new CapturingCoordinator { Expected = 3 };
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var worker = new OutboxCompletionFlushWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new OutboxCompletionFlushWorkerOptions {
        Flusher = new BatchFlusherOptions { MaxBatchSize = 100, CoalesceWindowMs = 25, ImmediateFlushThreshold = 3, ChannelCapacity = 1_000 }
      }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<OutboxCompletionFlushWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    IOutboxCompletionChannel channel = worker;
    var unpositioned = (Guid)TrackedGuid.New();
    var positioned = (Guid)TrackedGuid.New();
    var plain = (Guid)TrackedGuid.New();

    await channel.EnqueueAsync(unpositioned, sentWithoutPosition: true);
    await channel.EnqueueAsync(positioned, sentWithoutPosition: false);
    await channel.EnqueueAsync(plain);
    var (completed, sentWithoutPosition) = await coord.AllLanded.Task.WaitAsync(TimeSpan.FromSeconds(30));

    await Assert.That(completed).IsEquivalentTo([unpositioned, positioned, plain]);
    await Assert.That(sentWithoutPosition).IsEquivalentTo([unpositioned]);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ExecuteAsync_DisabledOptions_NoFlushHappensAsync() {
    var coord = new CapturingCoordinator();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();

    var gate = new SchemaReadyGate();
    gate.MarkReady();  // gate ready, but Enabled=false should still skip the flush loop
    var worker = new OutboxCompletionFlushWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new OutboxCompletionFlushWorkerOptions {
        Enabled = false,
        Flusher = new BatchFlusherOptions {
          MaxBatchSize = 100,
          CoalesceWindowMs = 25,
          ImmediateFlushThreshold = 1,
          ChannelCapacity = 1_000
        }
      }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<OutboxCompletionFlushWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    // Enqueue lands on the channel but the flush loop never runs.
    await worker.EnqueueAsync(TrackedGuid.New());

    _ = await Task.WhenAny(coord.FirstBatch.Task, Task.Delay(500, CancellationToken.None));
    await Assert.That(coord.FirstBatch.Task.IsCompleted).IsFalse();

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }
}
