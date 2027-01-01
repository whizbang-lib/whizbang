// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3445: a cancellation a worker's own stop did not cause (a command that timed out, a wait inside a call that was given
/// up on) is a failure of that one tick. Taken for the stop, it ended the worker's loop for the life of the process, with
/// nothing logged. Each worker here meets such a cancellation in its first tick and must run another; and each must still
/// end at once, quietly, when the cancellation is its stop's.
/// </summary>
/// <remarks>
/// Nothing waits on time: the tick is the creation of a scope (or the one call a worker makes instead), which the test
/// counts, and the wait ends as soon as the worker either ticks again or ends.
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures</docs>
[Category("Workers")]
public class CanceledTickTests {
  private const string UNREACHABLE = "Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p;Timeout=1";

  /// <summary>One worker, built over a tick the test decides.</summary>
  /// <param name="Name">The worker.</param>
  /// <param name="Build">Builds it over the tick and the clock.</param>
  /// <param name="Before">How many scopes it opens before the tick under test.</param>
  public sealed record WorkerLoop(string Name, Func<Tick, FakeTimeProvider, BackgroundService> Build, int Before = 0) {
    /// <inheritdoc />
    public override string ToString() => Name;
  }

  /// <summary>
  /// What a tick of the worker does first: canceled the first time it is asked, after the warm-up calls, and signaled every
  /// time after that.
  /// </summary>
  public sealed class Tick(int before, Action onCanceled) : IServiceScopeFactory, IBacklogPeek, ICoordinationDataSource, IDutyElector, IDisposable {
    private readonly ServiceProvider _services = new ServiceCollection()
      .AddSingleton<ITableStatisticsProvider>(new NullTableStatistics())
      .AddSingleton<INotifyDebounceStatsProvider>(new NullDebounceStatistics())
      .AddSingleton<IWorkCoordinator>(new NoOpWorkCoordinator())
      .BuildServiceProvider();
    private readonly TaskCompletionSource _again = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _before = before;
    private int _calls;

    /// <summary>What the tick under test throws: a cancellation, unless the test compares it with any other failure.</summary>
    public Exception FailWith { get; init; } = new OperationCanceledException("a wait inside the tick was given up on");

    /// <summary>Completes when the tick was canceled.</summary>
    public Task Canceled => _canceled.Task;

    /// <summary>Makes the next call the one that is canceled, whatever came before.</summary>
    public void CancelTheNext() => _before = _calls;

    /// <summary>Completes when the worker ticks again after the canceled tick.</summary>
    public Task Again => _again.Task;
    public string TransportName => "test";

    private void _tick() {
      var call = Interlocked.Increment(ref _calls) - _before;
      if (call == 1) {
        onCanceled();
        _canceled.TrySetResult();
        throw FailWith;
      }
      if (call > 1) {
        _again.TrySetResult();
      }
    }

    public IServiceScope CreateScope() {
      _tick();
      return _services.GetRequiredService<IServiceScopeFactory>().CreateScope();
    }

    public Task<IReadOnlyList<BacklogSample>> PeekAsync(CancellationToken cancellationToken) {
      _tick();
      return Task.FromResult<IReadOnlyList<BacklogSample>>([]);
    }

    Npgsql.NpgsqlDataSource? ICoordinationDataSource.DataSource {
      get {
        _tick();
        return null;
      }
    }

    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) {
      _tick();
      return Task.FromException<DutyAttempt>(new InvalidOperationException("nobody votes here"));
    }

    public void Dispose() => _services.Dispose();
  }

  /// <summary>Every worker whose loop this issue fixed, each with a tick the test can cancel.</summary>
  public static IEnumerable<Func<WorkerLoop>> Loops() {
    yield return () => new("schedule", static (tick, clock) => new ScheduleWorker(tick,
      Options.Create(new TemporalOptions { Enabled = true, BackstopIntervalMilliseconds = 1 }), NullLogger<ScheduleWorker>.Instance,
      NullLoggerFactory.Instance, NullSignalBus.Instance, clock));
    yield return () => new("backlog age", static (tick, clock) => new BacklogAgeWorker([tick], [],
      Options.Create(new BacklogAgeOptions { Enabled = true }), new BacklogAgeState(), new BacklogAgeMetrics(_metrics()),
      NullLogger<BacklogAgeWorker>.Instance, timeProvider: clock));
    yield return () => new("repair drain", static (tick, clock) => new RepairDrainWorker(tick,
      Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, RepairDrainEnabled = true, RepairDrainRatePerSecond = 10 }),
      NullLogger<RepairDrainWorker>.Instance, clock), Before: 1);
    yield return () => new("transport dead-letter drain", static (tick, _) => new TransportDeadLetterDrainWorker(tick,
      Options.Create(new TransportDeadLetterDrainWorkerOptions { Enabled = true, IntervalMinutes = 0 }), _metrics(),
      NullLogger<TransportDeadLetterDrainWorker>.Instance));
    yield return () => new("integrity checkpoint", static (tick, clock) => new IntegrityCheckpointWorker(tick,
      Options.Create(new StreamIntegrityOptions { CheckpointsEnabled = true, CheckpointIntervalSeconds = 0 }),
      NullLogger<IntegrityCheckpointWorker>.Instance, clock));
    yield return () => new("integrity audit", static (tick, _) => new IntegrityAuditWorker(tick,
      Options.Create(new StreamIntegrityOptions { AuditEnabled = true, AuditOnStartup = false, AuditIntervalMinutes = 0 }), NullLogger<IntegrityAuditWorker>.Instance));
    yield return () => new("dead-letter recovery scan", static (tick, clock) => _recovery(tick, clock, RetryHeldOnStartupMode.Off));
    yield return () => new("dead-letter recovery startup campaign", static (tick, clock) => _recovery(tick, clock, RetryHeldOnStartupMode.Canary));
    yield return () => new("subscription backfill", static (tick, clock) => new SubscriptionBackfillWorker(tick,
      Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped }), NullLogger<SubscriptionBackfillWorker>.Instance, clock), Before: 1);
    yield return () => new("origin re-attribution", static (tick, clock) => new OriginReattributionWorker(tick,
      Options.Create(new StreamIntegrityOptions { ReattributionEnabled = true, ReattributionIntervalSeconds = 1 }),
      NullLogger<OriginReattributionWorker>.Instance, clock));
    yield return () => new("ledger re-check", static (tick, clock) => new IntegrityLedgerRecheckWorker(tick,
      Options.Create(new StreamIntegrityOptions { LedgerRecheckIntervalSeconds = 1 }), NullLogger<IntegrityLedgerRecheckWorker>.Instance, clock));
    yield return () => new("maintenance", static (tick, _) => new MaintenanceWorker(tick,
      Options.Create(new MaintenanceWorkerOptions { Enabled = true, IntervalMinutes = 0 }), NullLogger<MaintenanceWorker>.Instance), Before: 1);
    yield return () => new("event type sampler, naming the database", static (tick, clock) => _eventTypes(tick, clock));
    yield return () => new("event type sampler, sampling", static (tick, clock) => _eventTypes(tick, clock), Before: 1);
    yield return () => new("pending reclamation sampler, naming the database", static (tick, clock) => _reclamation(tick, clock));
    yield return () => new("pending reclamation sampler, sampling", static (tick, clock) => _reclamation(tick, clock), Before: 1);
    yield return () => new("notify debounce statistics", static (tick, clock) => new NotifyDebounceStatsCollector(tick,
      new NotifyDebounceMetrics(_metrics()), NullLogger<NotifyDebounceStatsCollector>.Instance, clock));
    yield return () => new("table statistics", static (tick, clock) => new TableStatisticsCollector(tick,
      new TableStatisticsMetrics(_metrics()), NullLogger<TableStatisticsCollector>.Instance, Options.Create(new TableStatisticsOptions()), clock));
    yield return () => new("partition handover", static (tick, clock) => new PartitionHandoverWorker(tick,
      new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()), new PartitionTenures(), [],
      NullLogger<PartitionHandoverWorker>.Instance, new PartitionHandoverWorkerSettings { Time = clock }));
    yield return () => new("commit-order stamper", static (tick, clock) => new PgCommitOrderStamperWorker(
      Options.Create(new WhizbangNotificationOptions { DirectConnectionString = UNREACHABLE }),
      Options.Create(new CommitOrderStamperOptions { LeaderElectionRetry = TimeSpan.FromMilliseconds(1) }), _configuration(), NullSignalBus.Instance,
      NullLogger<PgCommitOrderStamperWorker>.Instance, dutyElector: tick, timeProvider: clock));
    yield return () => new("durable signal retention", static (tick, _) => new PgDurableSignalRetentionWorker(
      Options.Create(new WhizbangNotificationOptions()), _configuration(), NullLogger<PgDurableSignalRetentionWorker>.Instance,
      notificationDataSource: tick) { SweepInterval = TimeSpan.FromMilliseconds(1) });
    yield return () => new("instance lifecycle monitor", static (tick, clock) => new PgInstanceLifecycleMonitor(
      Options.Create(new WhizbangNotificationOptions()), _configuration(), NullSignalBus.Instance,
      NullLogger<PgInstanceLifecycleMonitor>.Instance, notificationDataSource: tick, timeProvider: clock));
  }

  [Test]
  [Timeout(60_000)]
  [MethodDataSource(nameof(Loops))]
  public async Task ACancellationThatIsNotTheStop_CostsOneTick_NotTheLoopAsync(WorkerLoop loop, CancellationToken cancellationToken) =>
    await _costsOneTickAsync(loop, new OperationCanceledException("a wait inside the tick was given up on"), cancellationToken);

  /// <summary>The same as any other failure, which is what such a cancellation is.</summary>
  [Test]
  [Timeout(60_000)]
  [MethodDataSource(nameof(Loops))]
  public async Task AnyOtherFailure_CostsOneTickTooAsync(WorkerLoop loop, CancellationToken cancellationToken) =>
    await _costsOneTickAsync(loop, new InvalidOperationException("the store refused"), cancellationToken);

  private static async Task _costsOneTickAsync(WorkerLoop loop, Exception failure, CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    using var tick = new Tick(loop.Before, static () => { }) { FailWith = failure };
    using var worker = loop.Build(tick, clock);

    await worker.StartAsync(CancellationToken.None);
    await FakeClockPump.StepUntilAsync(clock, Task.WhenAny(tick.Again, worker.ExecuteTask!), TimeSpan.FromMinutes(1)).WaitAsync(cancellationToken);
    var endedByItself = worker.ExecuteTask!.IsCompleted;
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(endedByItself).IsFalse().Because("nothing asked the worker to stop");
    await Assert.That(tick.Again.IsCompletedSuccessfully).IsTrue();
    await Assert.That(worker.ExecuteTask.IsFaulted).IsFalse();
  }

  [Test]
  [Timeout(60_000)]
  [MethodDataSource(nameof(Loops))]
  public async Task TheStopsOwnCancellationInsideATick_EndsTheLoopQuietlyAsync(WorkerLoop loop, CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    using var stopping = new CancellationTokenSource();
    using var tick = new Tick(loop.Before, stopping.Cancel);
    using var worker = loop.Build(tick, clock);

    await worker.StartAsync(stopping.Token);
    await FakeClockPump.StepUntilAsync(clock, Task.WhenAny(tick.Again, worker.ExecuteTask!), TimeSpan.FromMinutes(1)).WaitAsync(cancellationToken);
    await worker.ExecuteTask!.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(tick.Again.IsCompleted).IsFalse().Because("a stopping worker starts no other tick");
    await Assert.That(worker.ExecuteTask.IsFaulted).IsFalse();
  }

  /// <summary>
  /// A run request's tick runs inside the maintenance loop's wait for its interval. Canceled with no stop, it let the
  /// cancellation through to the wait, which ended the loop: one request could stop maintenance for good.
  /// </summary>
  [Test]
  [Timeout(60_000)]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ARequestedMaintenanceTickCanceled_IsAFailedTick_AndTheNextRequestStillRunsAsync(bool canceled, CancellationToken cancellationToken) {
    using var tick = new Tick(int.MaxValue, static () => { }) {
      FailWith = canceled ? new OperationCanceledException("given up on") : new InvalidOperationException("the store refused"),
    };
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var worker = new MaintenanceWorker(tick,
      Options.Create(new MaintenanceWorkerOptions { Enabled = true, FirstPassJitter = 0 }), NullLogger<MaintenanceWorker>.Instance) {
      DelayAsync = (_, token) => {
        waiting.TrySetResult();
        return Task.Delay(Timeout.InfiniteTimeSpan, token); // review-checks:allow waits on cancellation only, never on time
      },
    };
    await worker.StartAsync(cancellationToken);
    await waiting.Task.WaitAsync(cancellationToken);

    tick.CancelTheNext();
    worker.RequestImmediateTick();
    await tick.Canceled.WaitAsync(cancellationToken);
    worker.RequestImmediateTick();
    await Task.WhenAny(tick.Again, worker.ExecuteTask!).WaitAsync(cancellationToken);
    var ended = worker.ExecuteTask!.IsCompleted;
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(ended).IsFalse();
    await Assert.That(tick.Again.IsCompleted).IsTrue();
  }

  /// <summary>
  /// The one-shot reconciliation has no loop to lose, but a pass that ends canceled with no stop is a failed pass and says
  /// so: unreported, a growth nobody asked to backfill would look like one already handled.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AnExpansionPassCanceled_IsReported_UnlessItIsTheStopsAsync(bool isTheStop) {
    using var stopping = new CancellationTokenSource();
    using var tick = new Tick(0, isTheStop ? stopping.Cancel : static () => { });
    var log = new ErrorCount();
    using var worker = new SubscriptionExpansionWorker(tick, Options.Create(new StreamIntegrityOptions()), log);

    await worker.StartAsync(stopping.Token);
    await worker.ExecuteTask!;

    await Assert.That(log.Errors).IsEqualTo(isTheStop ? 0 : 1);
  }

  private sealed class ErrorCount : Microsoft.Extensions.Logging.ILogger<SubscriptionExpansionWorker> {
    public int Errors { get; private set; }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error) {
        Errors++;
      }
    }
  }

  private static WhizbangMetrics _metrics() =>
    new(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());

  private static IConfiguration _configuration() => new ConfigurationBuilder().Build();

  private static DeadLetterRecoveryWorker _recovery(Tick tick, FakeTimeProvider clock, RetryHeldOnStartupMode campaign) => new(tick,
    Options.Create(new DeadLetterRecoveryOptions {
      Enabled = true,
      EnableGenerationReplay = false,
      AutoCanaryOnNewGeneration = false,
      RetryHeldOnStartup = campaign,
      ScanIntervalMinutes = 1,
    }),
    Options.Create(new StreamIntegrityOptions()), new DefaultGenerationProvider(), NullLogger<DeadLetterRecoveryWorker>.Instance,
    new NoOpWorkNotificationListener(), timeProvider: clock);

  private static EventTypeBytesSampler _eventTypes(Tick tick, FakeTimeProvider clock) => new(tick,
    new TableStatisticsMetrics(_metrics()), Options.Create(new TableStatisticsOptions()), NullLogger<EventTypeBytesSampler>.Instance, clock);

  private static PendingReclamationSampler _reclamation(Tick tick, FakeTimeProvider clock) => new(tick,
    new MaintenanceMetrics(_metrics()), Options.Create(new TableStatisticsOptions()), NullLogger<PendingReclamationSampler>.Instance, clock);

  private sealed class NullTableStatistics : ITableStatisticsProvider {
    public Task<IReadOnlyDictionary<string, long>> GetEstimatedTableSizesAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
  }

  private sealed class NullDebounceStatistics : INotifyDebounceStatsProvider {
    public Task<IReadOnlyList<NotifyDebounceKindStats>> GetStatsAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<NotifyDebounceKindStats>>([]);
  }
}
