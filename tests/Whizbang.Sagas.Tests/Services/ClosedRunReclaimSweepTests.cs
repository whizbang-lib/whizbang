// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Services;
using Whizbang.Sagas.Tests.Generators;

namespace Whizbang.Sagas.Tests.Services;

/// <summary>
/// The stranded-saga sweep finds every closed run that needs a reclaim trigger straight from the claim table (#2762): a
/// closed claim with no reclaim claim beside it, one bounded window per pass. A <c>[Saga]</c>-declared saga, which the sweep
/// never enumerated, and a hand-written service whose listing returns only open runs are both reached.
/// </summary>
/// <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
[Category("Unit")]
[Category("Saga")]
public class ClosedRunReclaimSweepTests {

  private const string DECLARED = "GeneratorTestDefault";   // declared with [Saga] in GeneratorTestSagas.cs
  private const string KEPT = "GeneratorTestKept";          // declared with Progress = Keep
  private const string HAND_WRITTEN = "ClosedRunSweepHandWritten";
  private static readonly DateTimeOffset _start = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

  private sealed record Host(StrandedSagaSweepStep Step, IServiceProvider Services, ClaimTableEmitter Emitter, SagaOptions Options, LogSink Log);

  private static Host _host(
      ClaimTableEmitter? emitter = null, IWorkCoordinator? coordinator = null, bool noCoordinator = false,
      params ISagaWatchdogParticipant[] participants) {
    var clock = new ManualClock(_start);
    emitter ??= new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock };
    options.DeclareAbandonAfter(HAND_WRITTEN, TimeSpan.FromHours(1));
    var services = new ServiceCollection();
    services.AddSingleton<ISagaEventEmitter>(emitter);
    services.AddSingleton(options);
    services.AddSingleton(new ClosedRunScanCursor());
    if (!noCoordinator) {
      services.AddSingleton(coordinator ?? new PendingCoordinator(new HashSet<Guid>()));
    }
    foreach (var participant in participants) {
      services.AddSingleton(participant);
    }
    var log = new LogSink();
    return new Host(new StrandedSagaSweepStep(log), services.BuildServiceProvider(), emitter, options, log);
  }

  private static async Task<Guid> _closeAsync(
      ClaimTableEmitter emitter, string sagaName, string? tenant = null, Guid? entity = null, Guid? run = null) {
    var runId = run ?? Guid.CreateVersion7();
    await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(sagaName, runId), Guid.CreateVersion7(), CancellationToken.None);
    emitter.ClosingEvents[runId] = (tenant, entity ?? Guid.Empty);
    return runId;
  }

  private static SagaReclaimDueEvent[] _triggers(ClaimTableEmitter emitter) => [.. emitter.Published.OfType<SagaReclaimDueEvent>()];

  /// <summary>
  /// A run of a <c>[Saga]</c>-declared saga closed with no trigger is given exactly one by the next sweep, in its closing
  /// event's tenant, for its entity, scheduled for the close plus the grace; later sweeps give it none.
  /// </summary>
  [Test]
  public async Task Sweep_DeclaredSagaRunClosedWithNoTrigger_IsGivenExactlyOneAsync() {
    var host = _host();
    var entity = Guid.CreateVersion7();
    var runId = await _closeAsync(host.Emitter, DECLARED, "tenant-a", entity);
    var closedAt = host.Emitter.Claims.Rows.Single().ClaimedAt;

    await host.Step.RunAsync(host.Services, CancellationToken.None);
    await host.Step.RunAsync(host.Services, CancellationToken.None);
    await host.Step.RunAsync(host.Services, CancellationToken.None);

    var trigger = _triggers(host.Emitter).Single();
    await Assert.That(trigger.SagaName).IsEqualTo(DECLARED);
    await Assert.That(trigger.StreamId).IsEqualTo(runId);
    await Assert.That(trigger.EntityId).IsEqualTo(entity);
    await Assert.That(trigger.ClosedAt).IsEqualTo(closedAt);
    await Assert.That(host.Emitter.Scheduled[trigger]).IsEqualTo(closedAt + host.Options.ReclaimGraceFor(DECLARED))
      .Because("the reclaim measures the grace from the closed claim, so the trigger is due when the grace it measures ends");
    await Assert.That(host.Emitter.PublishedInTenant[trigger]).IsEqualTo("tenant-a");
    await Assert.That(host.Emitter.Claims.IsHeld(SagaReclaimGuard.ClaimKey(DECLARED, runId))).IsTrue()
      .Because("the trigger is armed under the run's reclaim claim, so no later sweep or other instance arms another");
    await Assert.That(host.Log.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains('1'))).IsTrue();
  }

  /// <summary>
  /// A hand-written service whose listing returns only open runs never shows the sweep its closed ones; they are reached
  /// from the claim table all the same.
  /// </summary>
  [Test]
  public async Task Sweep_HandWrittenServiceListingOnlyOpenRuns_ItsClosedRunIsStillGivenItsTriggerAsync() {
    var host = _host(participants: new OpenRunsOnlyParticipant(HAND_WRITTEN));
    var runId = await _closeAsync(host.Emitter, HAND_WRITTEN);

    await host.Step.RunAsync(host.Services, CancellationToken.None);

    var trigger = _triggers(host.Emitter).Single();
    await Assert.That(trigger.SagaName).IsEqualTo(HAND_WRITTEN);
    await Assert.That(trigger.StreamId).IsEqualTo(runId);
    await Assert.That(trigger.EntityId).IsEqualTo(Guid.Empty).Because("a run whose closing event names no entity is given the empty one");
    await Assert.That(host.Emitter.PublishedInTenant[trigger]).IsNull();
  }

  /// <summary>
  /// Each pass reads one window of closed claims, armed or not, and the next pass starts where it ended; a window that
  /// reaches the end sends the next pass back to the first claim.
  /// </summary>
  [Test]
  public async Task Sweep_ReadsOneWindowPerPass_AndResumesWhereTheLastEndedAsync() {
    var host = _host();
    for (var i = 0; i < StrandedSagaSweepStep.CLOSED_RUN_SCAN_WINDOW; i++) {
      var armed = await _closeAsync(host.Emitter, DECLARED);
      await host.Emitter.Claims.TryClaimAsync(SagaReclaimGuard.ClaimKey(DECLARED, armed), Guid.CreateVersion7(), CancellationToken.None);
    }
    // The highest run id, so its closed claim sorts after every other: it is in no window but the second.
    var last = await _closeAsync(host.Emitter, DECLARED, run: Guid.Parse("ffffffff-ffff-7fff-bfff-ffffffffffff"));
    var firstWindowEnd = host.Emitter.Claims.Rows.Select(r => r.Key).Where(k => k.StartsWith("saga-closed:", StringComparison.Ordinal))
      .Order(StringComparer.Ordinal).ElementAt(StrandedSagaSweepStep.CLOSED_RUN_SCAN_WINDOW - 1);

    await host.Step.RunAsync(host.Services, CancellationToken.None);
    var armedByTheFirst = _triggers(host.Emitter).Length;
    await host.Step.RunAsync(host.Services, CancellationToken.None);
    await host.Step.RunAsync(host.Services, CancellationToken.None);

    await Assert.That(host.Emitter.Scans).IsEquivalentTo(new (string?, int)[] {
      (null, StrandedSagaSweepStep.CLOSED_RUN_SCAN_WINDOW),
      (firstWindowEnd, StrandedSagaSweepStep.CLOSED_RUN_SCAN_WINDOW),
      (null, StrandedSagaSweepStep.CLOSED_RUN_SCAN_WINDOW),
    }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(armedByTheFirst).IsEqualTo(0).Because("the first window holds only armed runs");
    await Assert.That(_triggers(host.Emitter).Single().StreamId).IsEqualTo(last)
      .Because("the run past the first window is reached by the second pass, however many armed runs come before it");
  }

  /// <summary>A run whose trigger is still waiting in the outbox or an inbox is left alone.</summary>
  [Test]
  public async Task Sweep_ClosedRunWithATriggerStillComing_IsGivenNoneAsync() {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var waiting = await _closeAsync(emitter, DECLARED);
    var coordinator = new PendingCoordinator(new HashSet<Guid> { waiting });
    var host = _host(emitter, coordinator);

    await host.Step.RunAsync(host.Services, CancellationToken.None);

    await Assert.That(_triggers(host.Emitter)).IsEmpty();
    await Assert.That(coordinator.AskedStreams.Single()).IsEquivalentTo([waiting]);
    await Assert.That(host.Log.Entries).IsEmpty();
  }

  /// <summary>With no work coordinator the sweep cannot tell whether a trigger is coming, so it arms none.</summary>
  [Test]
  public async Task Sweep_NoCoordinatorToAsk_ArmsNoneAsync() {
    var host = _host(noCoordinator: true);
    await _closeAsync(host.Emitter, DECLARED);

    await host.Step.RunAsync(host.Services, CancellationToken.None);

    await Assert.That(_triggers(host.Emitter)).IsEmpty();
  }

  /// <summary>
  /// A saga that keeps its progress is given no trigger, and a closed claim of a saga this host does not know (one whose
  /// code is gone) is left for a host that does: nothing here would receive its trigger.
  /// </summary>
  [Test]
  public async Task Sweep_ClosedRunOfAKeptOrUnknownSaga_IsGivenNoneAsync() {
    var coordinator = new PendingCoordinator(new HashSet<Guid>());
    var host = _host(coordinator: coordinator);
    await _closeAsync(host.Emitter, KEPT);
    await _closeAsync(host.Emitter, "ClosedRunSweepNoSuchSaga");

    await host.Step.RunAsync(host.Services, CancellationToken.None);

    await Assert.That(_triggers(host.Emitter)).IsEmpty();
    await Assert.That(coordinator.AskedStreams).IsEmpty().Because("with nothing to arm, nothing is asked");
  }

  /// <summary>An emitter that cannot scan (no Postgres driver) arms nothing, and a host with no saga options scans nothing.</summary>
  [Test]
  public async Task Sweep_ScanCannotTell_OrNoSagaOptions_ArmsNoneAsync() {
    var clock = new ManualClock(_start);
    var blind = _host(new ClaimTableEmitter(new ClaimTable(clock)) { CannotScan = true });
    await _closeAsync(blind.Emitter, DECLARED);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    await _closeAsync(emitter, DECLARED);
    var noOptions = new ServiceCollection().AddSingleton<ISagaEventEmitter>(emitter).BuildServiceProvider();

    await blind.Step.RunAsync(blind.Services, CancellationToken.None);
    await new StrandedSagaSweepStep(new LogSink()).RunAsync(noOptions, CancellationToken.None);

    await Assert.That(_triggers(blind.Emitter)).IsEmpty();
    await Assert.That(_triggers(emitter)).IsEmpty();
    await Assert.That(emitter.Scans).IsEmpty();
  }

  /// <summary>
  /// A host with saga options but no emitter scans nothing, and one with no scan cursor still arms from the first window
  /// each pass.
  /// </summary>
  [Test]
  public async Task Sweep_NoEmitter_ScansNothing_AndNoCursor_StillArmsAsync() {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var runId = await _closeAsync(emitter, DECLARED);
    var options = new SagaOptions { TimeProvider = clock };
    var noEmitter = new ServiceCollection().AddSingleton(options).BuildServiceProvider();
    var noCursor = new ServiceCollection()
      .AddSingleton<ISagaEventEmitter>(emitter)
      .AddSingleton(options)
      .AddSingleton<IWorkCoordinator>(new PendingCoordinator(new HashSet<Guid>()))
      .BuildServiceProvider();

    await new StrandedSagaSweepStep(new LogSink()).RunAsync(noEmitter, CancellationToken.None);
    await new StrandedSagaSweepStep(new LogSink()).RunAsync(noCursor, CancellationToken.None);

    await Assert.That(_triggers(emitter).Single().StreamId).IsEqualTo(runId);
    await Assert.That(emitter.Scans).IsEquivalentTo(new (string?, int)[] { (null, StrandedSagaSweepStep.CLOSED_RUN_SCAN_WINDOW) });
  }

  /// <summary>
  /// A run whose arming is canceled without the sweep being canceled is that run's failure, logged; the sweep's own
  /// cancellation stops the sweep.
  /// </summary>
  [Test]
  public async Task Sweep_ArmingCanceled_IsThatRunsFailureUnlessTheSweepWasCanceledAsync() {
    var host = _host();
    var runId = await _closeAsync(host.Emitter, DECLARED);
    using var cts = new CancellationTokenSource();
    host.Emitter.BeforeClaimAsync = _ => throw new OperationCanceledException();

    await host.Step.RunAsync(host.Services, CancellationToken.None);
    host.Emitter.BeforeClaimAsync = _ => {
      cts.Cancel();
      throw new OperationCanceledException(cts.Token);
    };

    await Assert.That(host.Log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(runId.ToString(), StringComparison.Ordinal))).IsTrue();
    await Assert.That(async () => await host.Step.RunAsync(host.Services, cts.Token)).Throws<OperationCanceledException>();
    await Assert.That(_triggers(host.Emitter)).IsEmpty();
  }

  /// <summary>A run whose trigger fails to arm is logged, and the runs after it are still given theirs.</summary>
  [Test]
  public async Task Sweep_ArmingOneRunFails_IsLoggedAndTheOthersAreArmedAsync() {
    var host = _host();
    var first = await _closeAsync(host.Emitter, DECLARED);
    var second = await _closeAsync(host.Emitter, DECLARED);
    var failing = SagaReclaimGuard.ClaimKey(DECLARED, first);
    host.Emitter.BeforeClaimAsync = key => key == failing ? throw new InvalidOperationException("boom") : Task.CompletedTask;

    await host.Step.RunAsync(host.Services, CancellationToken.None);

    await Assert.That(_triggers(host.Emitter).Single().StreamId).IsEqualTo(second);
    await Assert.That(host.Log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(first.ToString(), StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>A scan that fails is logged and the step goes on; only the sweep's own cancellation stops it.</summary>
  [Test]
  public async Task Sweep_ScanFails_IsLogged_AndCancellationPropagatesAsync() {
    var clock = new ManualClock(_start);
    var failing = _host(new ClaimTableEmitter(new ClaimTable(clock)) { ScanFails = new InvalidOperationException("boom") });
    var canceled = _host(new ClaimTableEmitter(new ClaimTable(clock)) { ScanFails = new OperationCanceledException() });

    await failing.Step.RunAsync(failing.Services, CancellationToken.None);

    await Assert.That(failing.Log.Entries.Any(e => e.Level == LogLevel.Warning)).IsTrue();
    await Assert.That(async () => await canceled.Step.RunAsync(canceled.Services, CancellationToken.None))
      .Throws<OperationCanceledException>();
  }

  /// <summary>
  /// #3077: a closed run whose reclaim trigger was armed and then dead-lettered for good kept its reclaim claim, which the
  /// scan reads as armed, so it was never reclaimed. The sweep releases such runs' claims (the driver settles their dead
  /// letters as superseded, bounded per run) and arms each again, once, in its tenant; a saga kept or unknown here is not
  /// asked for.
  /// </summary>
  [Test]
  public async Task Sweep_ClosedRunWhoseTriggerDeadLettered_IsArmedAgainInItsTenantAsync() {
    var host = _host();
    var entity = Guid.CreateVersion7();
    var runId = await _closeAsync(host.Emitter, DECLARED, "tenant-a", entity);
    await host.Emitter.Claims.TryClaimAsync(SagaReclaimGuard.ClaimKey(DECLARED, runId), Guid.CreateVersion7(), CancellationToken.None);
    host.Emitter.DeadLetteredTriggers.Add(runId);

    await host.Step.RunAsync(host.Services, CancellationToken.None);
    await host.Step.RunAsync(host.Services, CancellationToken.None);

    var trigger = _triggers(host.Emitter).Single();
    await Assert.That(trigger.StreamId).IsEqualTo(runId);
    await Assert.That(trigger.EntityId).IsEqualTo(entity);
    await Assert.That(host.Emitter.PublishedInTenant[trigger]).IsEqualTo("tenant-a")
      .Because("the trigger is armed again in the run's tenant, so it is not refused for its context as the first one was");
    await Assert.That(host.Emitter.Claims.IsHeld(SagaReclaimGuard.ClaimKey(DECLARED, runId))).IsTrue()
      .Because("the new trigger holds the claim again, so it is armed once");
    await Assert.That(host.Emitter.Releases[0]).Contains(DECLARED);
    await Assert.That(host.Emitter.Releases[0]).DoesNotContain(KEPT)
      .Because("a saga that keeps its progress is never reclaimed, so its claims are never released");
  }

  /// <summary>A release that fails is logged and the closed-run scan still runs; only the sweep's cancellation stops it.</summary>
  [Test]
  public async Task Sweep_ReleaseFails_IsLogged_AndTheScanStillRunsAsync() {
    var clock = new ManualClock(_start);
    var failing = _host(new ClaimTableEmitter(new ClaimTable(clock)) { ReleaseFails = new InvalidOperationException("boom") });
    var unarmed = await _closeAsync(failing.Emitter, DECLARED);
    var canceled = _host(new ClaimTableEmitter(new ClaimTable(clock)) { ReleaseFails = new OperationCanceledException() });

    await failing.Step.RunAsync(failing.Services, CancellationToken.None);

    await Assert.That(failing.Log.Entries.Any(e => e.Level == LogLevel.Warning)).IsTrue();
    await Assert.That(_triggers(failing.Emitter).Single().StreamId).IsEqualTo(unarmed);
    await Assert.That(async () => await canceled.Step.RunAsync(canceled.Services, CancellationToken.None))
      .Throws<OperationCanceledException>();
  }

  /// <summary>A host that registers the saga infrastructure gets one scan cursor, which every pass shares.</summary>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task AddWhizbangSagas_RegistersOneScanCursorForEveryPassAsync() {
    using var processWide = new ProcessWideSagaNamespace();
    var services = new ServiceCollection();
    services.AddLogging();

    services.AddWhizbangSagas();
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(services.Count(d => d.ServiceType == typeof(ClosedRunScanCursor))).IsEqualTo(1);
    await Assert.That(provider.GetRequiredService<ClosedRunScanCursor>()).IsSameReferenceAs(provider.GetRequiredService<ClosedRunScanCursor>());
  }

  // ── Test doubles ───────────────────────────────────────────────────────

  /// <summary>A hand-written service whose own sweep sees only its open runs, and arms nothing.</summary>
  private sealed class OpenRunsOnlyParticipant(string name) : ISagaWatchdogParticipant {
    public string SagaName => name;
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken)
      => Task.FromResult(WatchdogTickOutcome.ReArmed);
    public Task<int> ArmStrandedSagasAsync(ISagaWakeLookup wakes, CancellationToken cancellationToken) => Task.FromResult(0);
  }

  private sealed class PendingCoordinator(IReadOnlySet<Guid> pending) : IWorkCoordinator {
    public List<IReadOnlyList<Guid>> AskedStreams { get; } = [];
    public Task<IReadOnlySet<Guid>?> GetStreamsWithPendingMessagesAsync(
        IReadOnlyList<Guid> streamIds, IReadOnlyList<string> messageTypeNames, CancellationToken cancellationToken = default) {
      AskedStreams.Add(streamIds);
      return Task.FromResult<IReadOnlySet<Guid>?>(pending);
    }
    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default)
      => Task.FromResult(new WorkCoordinatorStatistics());
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
      => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
  }

  private sealed record LogEntry(LogLevel Level, string Message);

  private sealed class LogSink : ILogger<StrandedSagaSweepStep> {
    private readonly Lock _lock = new();
    private readonly List<LogEntry> _entries = [];
    public IReadOnlyList<LogEntry> Entries {
      get {
        lock (_lock) {
          return [.. _entries];
        }
      }
    }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_lock) {
        _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
      }
    }
  }
}
