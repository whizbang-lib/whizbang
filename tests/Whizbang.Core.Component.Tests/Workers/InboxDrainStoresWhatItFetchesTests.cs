// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The inbox drain fetches through the storing fetch (#2958, round 6 D5), on both of its fetch paths (the batched fetch
/// and the per-stream tail), with the partition count the claim stores under, so the events it is about to dispatch are
/// stored by the drain whenever the claim did not store them.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDrainWorker.cs</code-under-test>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class InboxDrainStoresWhatItFetchesTests {
  private static readonly JsonSerializerOptions _jsonOpts = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

  private sealed class StoringCoordinator : IWorkCoordinator {
    public Dictionary<Guid, List<InboxBatchRow>> RowsByStream { get; } = [];
    public ConcurrentQueue<int> StoredFetchPartitionCounts { get; } = new();
    public int PlainFetches;

    public Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchStoredAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream, long? maxBytes, int partitionCount,
        CancellationToken cancellationToken = default) {
      StoredFetchPartitionCounts.Enqueue(partitionCount);
      var result = new List<InboxBatchRow>();
      foreach (var sid in streamIds) {
        if (RowsByStream.TryGetValue(sid, out var rows)) {
          result.AddRange(rows.Take(maxPerStream));
        }
      }
      return Task.FromResult<IReadOnlyList<InboxBatchRow>>(result);
    }

    public Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream = 100, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref PlainFetches);
      return Task.FromResult<IReadOnlyList<InboxBatchRow>>([]);
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class DrainChannel : IInboxDrainChannel {
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();
    public ChannelReader<Guid> Reader => _channel.Reader;
    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) => _channel.Writer.WriteAsync(streamId, cancellationToken);
    public bool TryWrite(Guid streamId) => _channel.Writer.TryWrite(streamId);
  }

  private sealed class InboxChannel(int target) : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    public ConcurrentBag<InboxWork> Written { get; } = [];
    public TaskCompletionSource<int> Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) {
      _ = TryWrite(work);
      return ValueTask.CompletedTask;
    }
    public bool TryWrite(InboxWork work) {
      Written.Add(work);
      if (Written.Count >= target) {
        Reached.TrySetResult(Written.Count);
      }
      return _channel.Writer.TryWrite(work);
    }
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) { }
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class Instance : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.NewGuid();
    public string ServiceName => "test-svc";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private static InboxBatchRow _row(Guid messageId, Guid streamId) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
    };
    var typeInfo = _jsonOpts.GetTypeInfo(typeof(MessageEnvelope<JsonElement>))
      ?? throw new InvalidOperationException("Test setup: no JsonTypeInfo for MessageEnvelope<JsonElement>");
    return new InboxBatchRow {
      MessageId = messageId,
      StreamId = streamId,
      HandlerName = "TestHandler",
      MessageType = "TestMessage",
      EventData = JsonSerializer.Serialize(envelope, typeInfo),
      Metadata = "{}",
      Scope = null,
      Status = 1,
      Attempts = 0,
      PartitionNumber = 0,
      IsEvent = true,
    };
  }

  [Test]
  public async Task BothFetchPaths_FetchThroughTheStoringFetch_WithTheClaimsPartitionCountAsync() {
    // One row per page: the batched fetch fills its cap, so the per-stream tail fetches the stream's second row.
    var streamId = (Guid)TrackedGuid.New();
    var coordinator = new StoringCoordinator();
    coordinator.RowsByStream[streamId] = [_row((Guid)TrackedGuid.New(), streamId), _row((Guid)TrackedGuid.New(), streamId)];
    var drain = new DrainChannel();
    var inbox = new InboxChannel(target: 2);
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.Configure<ClaimWorkerOptions>(o => o.PartitionCount = 4096);
    var sp = services.BuildServiceProvider();
    var worker = new InboxDrainWorker(
      sp.GetRequiredService<IServiceScopeFactory>(), new Instance(), drain, inbox,
      Options.Create(new InboxDrainWorkerOptions { Enabled = true, MaxPerStream = 1 }), _jsonOpts, NullLogger<InboxDrainWorker>.Instance);
    using var cts = new CancellationTokenSource();

    await worker.StartAsync(cts.Token);
    await drain.WriteAsync(streamId);
    await inbox.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(coordinator.PlainFetches).IsEqualTo(0).Because("the drain never fetches without storing first");
    await Assert.That(coordinator.StoredFetchPartitionCounts.Count).IsGreaterThanOrEqualTo(2)
      .Because("the batched fetch and the per-stream tail both store");
    await Assert.That(coordinator.StoredFetchPartitionCounts.All(c => c == 4096)).IsTrue()
      .Because("the drain stores under the partition count the claim stores under");
  }

  [Test]
  public async Task WithNoClaimOptionsRegistered_TheDrainStoresUnderTheClaimsDefaultPartitionCountAsync() {
    var streamId = (Guid)TrackedGuid.New();
    var coordinator = new StoringCoordinator();
    coordinator.RowsByStream[streamId] = [_row((Guid)TrackedGuid.New(), streamId)];
    var drain = new DrainChannel();
    var inbox = new InboxChannel(target: 1);
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    var sp = services.BuildServiceProvider();
    var worker = new InboxDrainWorker(
      sp.GetRequiredService<IServiceScopeFactory>(), new Instance(), drain, inbox,
      Options.Create(new InboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }), _jsonOpts, NullLogger<InboxDrainWorker>.Instance);
    using var cts = new CancellationTokenSource();

    await worker.StartAsync(cts.Token);
    await drain.WriteAsync(streamId);
    await inbox.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(coordinator.StoredFetchPartitionCounts.All(c => c == new ClaimWorkerOptions().PartitionCount)).IsTrue();
    await Assert.That(coordinator.StoredFetchPartitionCounts).IsNotEmpty();
  }
}
