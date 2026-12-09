// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The "took unowned work from other residues" line (#725) is written only when stealing could have happened and the
/// claim leased new inbox rows (#2958).
/// </summary>
/// <remarks>
/// It was written whenever stealing was allowed and the claim returned any inbox stream. With ownership by map the store
/// never steals (it ignores the request), and a claim returns the streams it re-offers with the ones it acquired, so the
/// line read as cross-residue stealing on every claim that re-offered held work: thousands of lines an hour, typically
/// "0 inbox rows across 1 streams", for something that was not happening.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorker.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/claim-loop#stealing</docs>
[NotInParallel(Order = 105)]
public class ClaimWorkerStealLogTests {
  private const int STOLE_WORK_EVENT = 15;
  /// <summary>Claims 1 and 2 come back without inbox work, so claim 3 is the first that may steal (#725).</summary>
  private const int FIRST_STEALING_CLAIM = 3;

  [Test]
  public async Task WithStealingAllowed_AClaimThatLeasedRows_LogsTheRowsItLeasedAsync() {
    var stream = TrackedGuid.New().Value;

    var lines = await _stealLinesAsync(new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [stream],
      InboxRowsAcquired = 3,
    });

    await Assert.That(lines).Count().IsEqualTo(1);
    await Assert.That(lines[0]).Contains("3 inbox rows")
      .Because("the line counts the rows the acquisition leased, not the rows the batch happens to carry");
  }

  [Test]
  public async Task WithStealingAllowed_AClaimThatOnlyReOffered_LogsNothingAsync() {
    var lines = await _stealLinesAsync(new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [TrackedGuid.New().Value],
    });

    await Assert.That(lines).IsEmpty()
      .Because("a stream the instance already held and re-offered was not taken from anyone");
  }

  [Test]
  public async Task WithStealingAllowed_AClaimThatSaysItLeasedNoRows_LogsNothingAsync() {
    var lines = await _stealLinesAsync(new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [TrackedGuid.New().Value],
      InboxRowsAcquired = 0,
    });

    await Assert.That(lines).IsEmpty();
  }

  [Test]
  public async Task InMapMode_AClaimThatLeasedRows_LogsNothingAsync() {
    var stream = TrackedGuid.New().Value;

    var lines = await _stealLinesAsync(new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [stream],
      InboxRowsAcquired = 3,
      // The epoch of the stream's partition: present only when the service owns partitions by map.
      StreamEpochs = new Dictionary<Guid, long> { [stream] = 4 },
    });

    await Assert.That(lines).IsEmpty()
      .Because("with ownership by map only a partition's owner claims its rows; nothing is stolen whatever the claim asked");
  }

  [Test]
  public async Task WithoutStealingAllowed_AClaimThatLeasedRows_LogsNothingAsync() {
    var lines = await _stealLinesAsync(new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [TrackedGuid.New().Value],
      InboxRowsAcquired = 3,
    }, onCall: 1);

    await Assert.That(lines).IsEmpty().Because("the instance's own residue is not stealing");
  }

  // ===== Helpers =====

  /// <summary>Answers claim <paramref name="onCall"/> with <paramref name="batch"/>, the rest empty; returns the steal lines.</summary>
  private static async Task<List<string>> _stealLinesAsync(WorkBatch batch, int onCall = FIRST_STEALING_CLAIM) {
    var coord = new ScriptedCoordinator(call => call == onCall
      ? batch
      : new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    var logger = new CapturingLogger();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    await using var sp = services.BuildServiceProvider();
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstance(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions { PollingIntervalMilliseconds = 20, PollingMaxIntervalMilliseconds = 60 }),
      logger: logger,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: NullNotifySignalingGate.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      // The claim after the scripted one has begun, so the scripted claim's bookkeeping (and its log line) is done.
      await coord.CallReached(Math.Max(onCall, FIRST_STEALING_CLAIM) + 1).WaitAsync(TimeSpan.FromSeconds(30));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
    return logger.Lines(STOLE_WORK_EVENT);
  }

  private sealed class ScriptedCoordinator(Func<int, WorkBatch> script) : IWorkCoordinator {
    private readonly List<TaskCompletionSource> _reached =
      [.. Enumerable.Range(0, 16).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
    private int _calls;
    public Task CallReached(int call) => _reached[call - 1].Task;

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      var call = Interlocked.Increment(ref _calls);
      if (call <= _reached.Count) { _reached[call - 1].TrySetResult(); }
      return Task.FromResult(script(call));
    }

    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class StubInstance : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New();
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private sealed class CapturingLogger : ILogger<ClaimWorker> {
    private readonly List<(int EventId, string Message)> _entries = [];
    public List<string> Lines(int eventId) {
      lock (_entries) {
        return [.. _entries.Where(e => e.EventId == eventId).Select(e => e.Message)];
      }
    }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_entries) {
        _entries.Add((eventId.Id, formatter(state, exception)));
      }
    }
  }
}
