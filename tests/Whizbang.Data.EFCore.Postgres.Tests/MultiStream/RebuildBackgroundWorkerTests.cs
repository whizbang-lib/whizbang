// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Operations;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.EFCore.Postgres.Tests.MultiStream;

/// <summary>
/// The background rebuild worker (#1353, #2724): a whole-perspective rebuild the request handler queued runs here, on the
/// host's own lifetime, not under the inbox handler's budget. The queue is the service's operations ledger, not this
/// instance's memory: the worker claims each operation by lease and records how it ended, a stopping host hands its
/// operation back, and whatever is still queued is run after a restart or by another instance (#2721). Two instances
/// never run the same operation. Waits are on the worker's own signals; liveness and due times are seeded on the
/// database's clock.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/RebuildBackgroundQueue.cs</code-under-test>
[Category("Shard1")]
public class RebuildBackgroundWorkerTests : EFCoreTestBase {
  private const string PERSPECTIVE = "Test.Balance";
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);
  private static readonly Guid _a = Guid.Parse("019a2724-0000-7000-8000-0000000001a1");
  private static readonly Guid _b = Guid.Parse("019a2724-0000-7000-8000-0000000001b2");

  [Test]
  public async Task AQueuedRebuild_IsRunByTheWorker_AndItsOutcomeIsRecordedAsync() {
    var host = _host(_a);
    var finished = _signal<RebuildResult>(h => host.Worker.OnRebuildFinished += h);
    var request = _request(new RebuildOrigin(Guid.CreateVersion7(), RebuildTrigger.Requested, "ops-team"));

    await host.Worker.StartAsync(CancellationToken.None);
    try {
      await Assert.That(await host.Queue.EnqueueAsync(request, CancellationToken.None)).IsTrue();
      var result = await finished.Task.WaitAsync(_deadline);

      await Assert.That(result.Success).IsTrue();
      await Assert.That(host.Rebuilder.Calls.Single()).IsEqualTo((PERSPECTIVE, "BlueGreen", request.Origin));
      var record = (await host.Ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
      await Assert.That(record.State).IsEqualTo(OperationState.Succeeded);
      await Assert.That(record.LastOutcome).IsEqualTo(new OperationOutcome(1, 0, 0, 0, 0, 0, 0));
      await Assert.That(record.RequestedBy).IsEqualTo("ops-team");
    } finally {
      await host.Worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task AClaimedOperation_IsRunInTheModeItWasRequestedInAsync() {
    var host = _host(_a);
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finishedCount = 0;
    host.Worker.OnRebuildFinished += _ => {
      if (Interlocked.Increment(ref finishedCount) == 3) {
        done.TrySetResult();
      }
    };
    _ = await host.Queue.EnqueueAsync(_request() with { PerspectiveName = "Test.Streams", Mode = RebuildMode.InPlace, StreamIds = [Guid.CreateVersion7()] },
      CancellationToken.None);
    _ = await host.Queue.EnqueueAsync(_request() with { PerspectiveName = "Test.InPlace", Mode = RebuildMode.InPlace }, CancellationToken.None);
    _ = await host.Queue.EnqueueAsync(_request() with { PerspectiveName = "Test.BlueGreen" }, CancellationToken.None);

    await host.Worker.StartAsync(CancellationToken.None);
    try {
      await done.Task.WaitAsync(_deadline);
    } finally {
      await host.Worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(host.Rebuilder.Calls.Select(c => c.Perspective + ":" + c.Mode))
      .IsEquivalentTo(["Test.Streams:Streams", "Test.InPlace:InPlace", "Test.BlueGreen:BlueGreen"])
      .Because("an operation handed back by the instance that ran it where it was received is run again as it was asked for");
  }

  [Test]
  public async Task ARebuildThatThrows_IsQueuedAgainForLater_AndTheNextQueuedRebuildStillRunsAsync() {
    var host = _host(_a, failFirst: true);
    var failed = _signal<Exception>(h => host.Worker.OnRebuildFailed += (_, ex) => h(ex));
    var finished = _signal<RebuildResult>(h => host.Worker.OnRebuildFinished += h);
    var first = _request();
    var second = _request() with { PerspectiveName = "Test.Second" };
    _ = await host.Queue.EnqueueAsync(first, CancellationToken.None);
    _ = await host.Queue.EnqueueAsync(second, CancellationToken.None);

    await host.Worker.StartAsync(CancellationToken.None);
    try {
      await Assert.That(await failed.Task.WaitAsync(_deadline)).IsTypeOf<InvalidOperationException>();
      await Assert.That((await finished.Task.WaitAsync(_deadline)).PerspectiveName).IsEqualTo("Test.Second")
        .Because("one failed rebuild never stops the queue");
      var record = (await host.Ledger.ReadOperationAsync(first.OperationId, CancellationToken.None))!;
      await Assert.That(record.State).IsEqualTo(OperationState.Requested)
        .Because("an attempt that threw is tried again, after the retry delay, until its attempts are used up");
      await Assert.That(record.NextAttemptAt.HasValue).IsTrue();
      await Assert.That(record.LastReason!).Contains("shadow table could not be built");
    } finally {
      await host.Worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task ARebuildThatThrowsOnItsLastAttempt_IsRecordedFailedAsync() {
    var host = _host(_a, failFirst: true);
    var failed = _signal<Exception>(h => host.Worker.OnRebuildFailed += (_, ex) => h(ex));
    var request = _request();
    _ = await host.Queue.EnqueueAsync(request, CancellationToken.None);
    await using (var conn = await _openAsync()) {
      await _execAsync(conn, $"UPDATE wh_operations SET attempts = {RebuildBackgroundWorker.MAX_ATTEMPTS - 1} WHERE operation_id = '{request.OperationId}'");
    }

    await host.Worker.StartAsync(CancellationToken.None);
    try {
      _ = await failed.Task.WaitAsync(_deadline);
    } finally {
      await host.Worker.StopAsync(CancellationToken.None);
    }

    var record = (await host.Ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Failed);
    await Assert.That(record.Attempts).IsEqualTo(RebuildBackgroundWorker.MAX_ATTEMPTS);
    await Assert.That(record.NextAttemptAt).IsNull();
  }

  [Test]
  public async Task ARebuildThatRefusesItsStreams_IsRecordedRefused_WithItsCountsAsync() {
    var host = _host(_a, refuse: true);
    var finished = _signal<RebuildResult>(h => host.Worker.OnRebuildFinished += h);
    var request = _request();

    await host.Worker.StartAsync(CancellationToken.None);
    try {
      _ = await host.Queue.EnqueueAsync(request, CancellationToken.None);
      _ = await finished.Task.WaitAsync(_deadline);
    } finally {
      await host.Worker.StopAsync(CancellationToken.None);
    }

    var record = (await host.Ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Refused);
    await Assert.That(record.LastOutcome!.Refused).IsEqualTo(2);
    await Assert.That(record.LastReason).IsEqualTo("2 state-based streams refused");
  }

  /// <summary>#2721: a host that stops with rebuilds queued, one of them running, leaves them all to the next start.</summary>
  [Test]
  public async Task AHostStoppedWithQueuedRebuilds_CompletesThemAfterRestartAsync() {
    var before = _host(_a, blockUntilCanceled: true);
    var first = _request();
    var second = _request() with { PerspectiveName = "Test.Second" };
    _ = await before.Queue.EnqueueAsync(first, CancellationToken.None);
    _ = await before.Queue.EnqueueAsync(second, CancellationToken.None);
    await before.Worker.StartAsync(CancellationToken.None);
    await before.Rebuilder.Entered.WaitAsync(_deadline);
    await before.Worker.StopAsync(CancellationToken.None);
    await before.Worker.ExecuteTask!.WaitAsync(_deadline);

    await Assert.That((await before.Ledger.ReadOperationAsync(first.OperationId, CancellationToken.None))!.State)
      .IsEqualTo(OperationState.Requested).Because("the stopping host hands the rebuild it was running back");
    await Assert.That((await before.Ledger.ReadOperationAsync(second.OperationId, CancellationToken.None))!.State)
      .IsEqualTo(OperationState.Requested);

    // The restarted service is a new instance
    var after = _host(_b);
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finishedCount = 0;
    after.Worker.OnRebuildFinished += _ => {
      if (Interlocked.Increment(ref finishedCount) == 2) {
        done.TrySetResult();
      }
    };
    await after.Worker.StartAsync(CancellationToken.None);
    try {
      await done.Task.WaitAsync(_deadline);
    } finally {
      await after.Worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(after.Rebuilder.Calls.Select(c => c.Perspective)).IsEquivalentTo([PERSPECTIVE, "Test.Second"]);
    foreach (var request in new[] { first, second }) {
      var record = (await after.Ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
      await Assert.That(record.State).IsEqualTo(OperationState.Succeeded);
      await Assert.That(record.Attempts).IsEqualTo(1).Because("an attempt cut short by a stop is not counted");
    }
  }

  [Test]
  public async Task StoppingDuringARebuild_HandsItBack_WithoutReportingAFailure_AndSaysTheWorkStaysQueuedAsync() {
    var log = new CapturingLogger();
    var host = _host(_a, blockUntilCanceled: true, logger: log);
    var failures = new List<Exception>();
    host.Worker.OnRebuildFailed += (_, ex) => failures.Add(ex);
    var request = _request();

    await host.Worker.StartAsync(CancellationToken.None);
    _ = await host.Queue.EnqueueAsync(request, CancellationToken.None);
    await host.Rebuilder.Entered.WaitAsync(_deadline);
    await host.Worker.StopAsync(CancellationToken.None);
    await host.Worker.ExecuteTask!.WaitAsync(_deadline);

    await Assert.That(host.Worker.ExecuteTask.Status).IsEqualTo(TaskStatus.RanToCompletion);
    await Assert.That(failures).IsEmpty()
      .Because("a rebuild cut short by shutdown is not a failed rebuild: blue-green swaps nothing until it finishes");
    var record = (await host.Ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Requested);
    await Assert.That(record.Attempts).IsEqualTo(0);
    await Assert.That(log.Messages.Any(m => m.Contains("stay queued in the operations ledger"))).IsTrue()
      .Because("the stop log says where the work went");
  }

  [Test]
  public async Task TwoInstances_NeverRunTheSameOperationAsync() {
    await using (var conn = await _openAsync()) {
      await _heartbeatAsync(conn, _a);
      await _heartbeatAsync(conn, _b);
    }
    var a = _host(_a, blockUntilCanceled: true);
    var b = _host(_b);
    var request = _request();
    _ = await a.Queue.EnqueueAsync(request, CancellationToken.None);

    await a.Worker.StartAsync(CancellationToken.None);
    try {
      await a.Rebuilder.Entered.WaitAsync(_deadline);

      await Assert.That(await b.Worker.RunOnceAsync(CancellationToken.None)).IsEqualTo(0)
        .Because("the operation is held by a live instance");
      await Assert.That(b.Rebuilder.Calls).IsEmpty();
    } finally {
      await a.Worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task ARebuildCanceledOnItsOwn_IsReportedAsAFailureAsync() {
    var host = _host(_a, cancelOnItsOwn: true);
    var failed = _signal<Exception>(h => host.Worker.OnRebuildFailed += (_, ex) => h(ex));

    await host.Worker.StartAsync(CancellationToken.None);
    try {
      _ = await host.Queue.EnqueueAsync(_request(), CancellationToken.None);

      await Assert.That(await failed.Task.WaitAsync(_deadline)).IsAssignableTo<OperationCanceledException>()
        .Because("only the host stopping ends a rebuild quietly; a timeout inside it is a failure to report");
    } finally {
      await host.Worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task APass_SettlesRoutedOperations_AndReapsFinishedOnes_AtMostOncePerReapIntervalAsync() {
    var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    var host = _host(_a, clock: clock);
    await using var conn = await _openAsync();
    var routed = _request();
    await _execAsync(conn, "INSERT INTO wh_multi_stream_runs (run_id, command_type, payload, stream_count, completed_at) "
      + $"VALUES ('{routed.OperationId}', 'Probe.Command, Probe', '{{}}', 0, clock_timestamp())");
    _ = await host.Ledger.RequestAsync(routed, OperationStart.Routed, CancellationToken.None);
    var old = _request();
    _ = await host.Ledger.RequestAsync(old, OperationStart.RunHere, CancellationToken.None);
    _ = await host.Ledger.FinishAsync(old.OperationId, OperationState.Succeeded, null, null, null, CancellationToken.None);
    await _execAsync(conn, $"UPDATE wh_operations SET finished_at = clock_timestamp() - INTERVAL '8 days' WHERE operation_id = '{old.OperationId}'");

    await host.Worker.RunOnceAsync(CancellationToken.None);

    await Assert.That((await host.Ledger.ReadOperationAsync(routed.OperationId, CancellationToken.None))!.State)
      .IsEqualTo(OperationState.Succeeded);
    await Assert.That(await host.Ledger.ReadOperationAsync(old.OperationId, CancellationToken.None)).IsNull();

    var again = _request();
    _ = await host.Ledger.RequestAsync(again, OperationStart.RunHere, CancellationToken.None);
    _ = await host.Ledger.FinishAsync(again.OperationId, OperationState.Succeeded, null, null, null, CancellationToken.None);
    await _execAsync(conn, $"UPDATE wh_operations SET finished_at = clock_timestamp() - INTERVAL '8 days' WHERE operation_id = '{again.OperationId}'");

    await host.Worker.RunOnceAsync(CancellationToken.None);
    await Assert.That(await host.Ledger.ReadOperationAsync(again.OperationId, CancellationToken.None)).IsNotNull()
      .Because("the reap runs at most once per interval");

    clock.Advance(RebuildBackgroundWorker.REAP_INTERVAL);
    await host.Worker.RunOnceAsync(CancellationToken.None);
    await Assert.That(await host.Ledger.ReadOperationAsync(again.OperationId, CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task AFailedPass_IsReported_AndTheNextPassStillRunsAsync() {
    var store = new FailingOnceStore();
    var queue = new RebuildBackgroundQueue(store);
    var log = new CapturingLogger();
    var worker = new RebuildBackgroundWorker(queue, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      log, Options.Create(new OperationLedgerOptions()), null, null);
    var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var passes = 0;
    worker.OnPassCompleted += _ => {
      if (Interlocked.Increment(ref passes) == 2) {
        secondPass.TrySetResult();
      }
    };

    await worker.StartAsync(CancellationToken.None);
    try {
      queue.Wake();
      await secondPass.Task.WaitAsync(_deadline);
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(log.Messages.Any(m => m.Contains("background rebuild pass failed"))).IsTrue();
    await Assert.That(store.Settles).IsGreaterThanOrEqualTo(2);
  }

  [Test]
  public async Task AnInvalidRetention_StopsTheWorkerAtStartAsync() {
    var worker = new RebuildBackgroundWorker(new RebuildBackgroundQueue(new RecordingLedgerStore()),
      new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      NullLogger<RebuildBackgroundWorker>.Instance,
      Options.Create(new OperationLedgerOptions { FinishedRetention = TimeSpan.Zero }), null, null);

    await worker.StartAsync(CancellationToken.None);
    await Assert.That(async () => await worker.ExecuteTask!.WaitAsync(_deadline)).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task Constructor_NullDependencies_ThrowAsync() {
    var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    var logger = NullLogger<RebuildBackgroundWorker>.Instance;
    var queue = new RebuildBackgroundQueue(new RecordingLedgerStore());
    var options = Options.Create(new OperationLedgerOptions());

    await Assert.That(() => new RebuildBackgroundWorker(null!, scopes, logger, options, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new RebuildBackgroundWorker(queue, null!, logger, options, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new RebuildBackgroundWorker(queue, scopes, null!, options, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new RebuildBackgroundWorker(queue, scopes, logger, null!, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new RebuildBackgroundQueue(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => queue.EnqueueAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  // --- helpers ----------------------------------------------------------------------------------

  private sealed record Host(RebuildBackgroundWorker Worker, RebuildBackgroundQueue Queue, PgOperationLedger Ledger, LedgerRebuilder Rebuilder);

  private Host _host(Guid instance, bool failFirst = false, bool blockUntilCanceled = false, bool cancelOnItsOwn = false,
      bool refuse = false, ILogger<RebuildBackgroundWorker>? logger = null, TimeProvider? clock = null) {
    var rebuilder = new LedgerRebuilder {
      FailFirst = failFirst,
      BlockUntilCanceled = blockUntilCanceled,
      CancelOnItsOwn = cancelOnItsOwn,
      Refuse = refuse,
    };
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRebuilder>(rebuilder);
    var sp = services.BuildServiceProvider();
    var ledger = new PgOperationLedger(
      new PostgresArchiveConnection(async ct => await _openAsync(ct), null), new ServiceInstanceProvider(instance, "test", "test-host", 1));
    var queue = new RebuildBackgroundQueue(ledger);
    var worker = new RebuildBackgroundWorker(queue, sp.GetRequiredService<IServiceScopeFactory>(),
      logger ?? NullLogger<RebuildBackgroundWorker>.Instance, Options.Create(new OperationLedgerOptions()), clock, null);
    return new Host(worker, queue, ledger, rebuilder);
  }

  private static OperationRequest _request(RebuildOrigin? origin = null) =>
    new(Guid.CreateVersion7(), PERSPECTIVE, RebuildMode.BlueGreen, null, origin ?? new RebuildOrigin(null, RebuildTrigger.Requested, null));

  private static TaskCompletionSource<T> _signal<T>(Action<Action<T>> subscribe) {
    var signal = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    subscribe(value => signal.TrySetResult(value));
    return signal;
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken = default) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, @mode)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("mode", InstanceConnectionModes.POOLED);
    await cmd.ExecuteNonQueryAsync();
  }

  private sealed class CapturingLogger : ILogger<RebuildBackgroundWorker> {
    private readonly List<string> _messages = [];

    public IReadOnlyList<string> Messages {
      get {
        lock (_messages) {
          return [.. _messages];
        }
      }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_messages) {
        _messages.Add(formatter(state, exception));
      }
    }
  }

  /// <summary>A ledger whose first settle throws, so the first pass fails.</summary>
  private sealed class FailingOnceStore : IOperationLedgerStore {
    private int _settles;

    public int Settles => Volatile.Read(ref _settles);

    public Task<int> SettleRunsAsync(CancellationToken cancellationToken) =>
      Interlocked.Increment(ref _settles) == 1
        ? throw new NpgsqlException("the database is restarting")
        : Task.FromResult(0);

    public Task<bool> RequestAsync(OperationRequest request, OperationStart start, CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<ClaimedOperation?> ClaimAsync(int maxAttempts, CancellationToken cancellationToken) => Task.FromResult<ClaimedOperation?>(null);
    public Task<bool> FinishAsync(Guid operationId, OperationState state, OperationOutcome? outcome, string? reason, TimeSpan? retryAfter,
      CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<bool> ReleaseAsync(Guid operationId, CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<int> ReapAsync(TimeSpan retention, int limit, CancellationToken cancellationToken) => Task.FromResult(0);
  }

  internal sealed class LedgerRebuilder : IPerspectiveRebuilder {
    private int _calls;
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool FailFirst { get; init; }
    public bool BlockUntilCanceled { get; init; }
    public bool CancelOnItsOwn { get; init; }
    public bool Refuse { get; init; }
    public Task Entered => _entered.Task;
    public List<(string Perspective, string Mode, RebuildOrigin Origin)> Calls { get; } = [];

    private async Task<RebuildResult> _runAsync(string perspectiveName, string mode, RebuildOrigin origin, CancellationToken ct) {
      lock (Calls) {
        Calls.Add((perspectiveName, mode, origin));
      }
      _entered.TrySetResult();
      if (BlockUntilCanceled) {
        await Task.Delay(Timeout.Infinite, ct);
      }
      if (CancelOnItsOwn) {
        throw new TaskCanceledException("timed out inside the rebuild");
      }
      if (FailFirst && Interlocked.Increment(ref _calls) == 1) {
        throw new InvalidOperationException("shadow table could not be built");
      }
      return Refuse
        ? new RebuildResult(perspectiveName, 0, 0, TimeSpan.Zero, false, "2 state-based streams refused") { StreamsRefused = 2 }
        : new RebuildResult(perspectiveName, 1, 1, TimeSpan.Zero, Success: true, Error: null);
    }

    public Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, RebuildOrigin origin, CancellationToken ct = default) =>
      _runAsync(perspectiveName, "BlueGreen", origin, ct);
    public Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, RebuildOrigin origin, CancellationToken ct = default) =>
      _runAsync(perspectiveName, "InPlace", origin, ct);
    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, RebuildOrigin origin, CancellationToken ct = default) =>
      _runAsync(perspectiveName, "Streams", origin, ct);
    public Task<RebuildStatus?> GetRebuildStatusAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
  }
}
