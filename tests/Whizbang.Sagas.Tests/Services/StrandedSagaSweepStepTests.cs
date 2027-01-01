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
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests.Services;

/// <summary>
/// The stranded-saga sweep runs as a maintenance step: after the schema is ready, once the service has
/// settled, on the maintenance interval. It asks the work coordinator which sagas still have a tick
/// coming and has every saga service arm the ones whose chain has ended.
/// </summary>
[Category("Unit")]
[Category("Saga")]
public class StrandedSagaSweepStepTests {

  private static readonly string _tickTypeName =
    EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.AssemblyQualifiedName(typeof(SagaCompletionWatchdogTickEvent)));

  private static readonly string _reclaimTypeName =
    EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.AssemblyQualifiedName(typeof(SagaReclaimDueEvent)));

  private static (StrandedSagaSweepStep Step, IServiceProvider Services, LogSink Log) _build(
      IWorkCoordinator? coordinator, params ISagaWatchdogParticipant[] participants) {
    var services = new ServiceCollection();
    if (coordinator is not null) {
      services.AddSingleton(coordinator);
    }
    foreach (var p in participants) {
      services.AddSingleton(p);
    }
    var log = new LogSink();
    return (new StrandedSagaSweepStep(log), services.BuildServiceProvider(), log);
  }

  [Test]
  public async Task Step_AsksTheCoordinatorForPendingTicks_AndHandsItsAnswerToEachSagaAsync() {
    var waiting = Guid.Parse("00000000-0000-0000-0000-000000000001");
    var stopped = Guid.Parse("00000000-0000-0000-0000-000000000002");
    var coordinator = new PendingCoordinator(new HashSet<Guid> { waiting });
    var participant = new AskingParticipant("A", [waiting, stopped]);
    var (step, services, _) = _build(coordinator, participant);

    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(participant.Answer).IsNotNull();
    await Assert.That(participant.Answer).IsEquivalentTo([waiting]);
    await Assert.That(coordinator.AskedStreams.Single()).IsEquivalentTo([waiting, stopped]);
    await Assert.That(coordinator.AskedTypes.Single()).IsEquivalentTo([_tickTypeName])
      .Because("only a watchdog tick is a wake; any other message on the saga's stream is not");
  }

  /// <summary>
  /// The step answers which closed runs still have a reclaim trigger coming from the coordinator's outbox and inbox,
  /// asking about the trigger's type alone (#2744); with no coordinator it cannot tell.
  /// </summary>
  [Test]
  public async Task Step_AsksTheCoordinatorForPendingReclaimTriggersAsync() {
    var waiting = Guid.Parse("00000000-0000-0000-0000-000000000004");
    var coordinator = new PendingCoordinator(new HashSet<Guid> { waiting });
    var participant = new ReclaimAskingParticipant("A", [waiting]);
    var unanswered = new ReclaimAskingParticipant("B", [waiting]);
    var (step, services, _) = _build(coordinator, participant);
    var (noCoordinatorStep, noCoordinatorServices, _) = _build(null, unanswered);

    await step.RunAsync(services, CancellationToken.None);
    await noCoordinatorStep.RunAsync(noCoordinatorServices, CancellationToken.None);

    await Assert.That(participant.Answer).IsEquivalentTo([waiting]);
    await Assert.That(coordinator.AskedTypes.Single()).IsEquivalentTo([_reclaimTypeName])
      .Because("only a reclaim trigger answers whether a closed run's reclaim is armed");
    await Assert.That(unanswered.Asked).IsTrue();
    await Assert.That(unanswered.Answer).IsNull();
  }

  [Test]
  public async Task Step_WithNoWorkCoordinator_AnswersUnknownAsync() {
    var participant = new AskingParticipant("A", [Guid.Parse("00000000-0000-0000-0000-000000000003")]);
    var (step, services, _) = _build(null, participant);

    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(participant.Asked).IsTrue();
    await Assert.That(participant.Answer).IsNull()
      .Because("with nothing to ask, the sweep must act as if every saga had a tick coming");
  }

  [Test]
  public async Task Step_AFailingSaga_IsLogged_AndTheNextStillSweepsAsync() {
    var after = new AskingParticipant("After", []);
    var (step, services, log) = _build(new PendingCoordinator(new HashSet<Guid>()),
      new ThrowingParticipant("Broken", new InvalidOperationException("boom")), after);

    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(after.Asked).IsTrue()
      .Because("one saga service that cannot enumerate its sagas must not stop the sweep of the others");
    await Assert.That(log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("Broken", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task Step_Canceled_PropagatesAsync() {
    var (step, services, _) = _build(new PendingCoordinator(new HashSet<Guid>()),
      new ThrowingParticipant("Canceled", new OperationCanceledException()));

    await Assert.That(async () => await step.RunAsync(services, CancellationToken.None))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task Step_LogsTheTicksItArmed_ByNameAsync() {
    var (step, services, log) = _build(new PendingCoordinator(new HashSet<Guid>()), new ArmingParticipant("Import", 2));

    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(log.Entries.Any(e => e.Level == LogLevel.Information
      && e.Message.Contains("Import", StringComparison.Ordinal) && e.Message.Contains('2'))).IsTrue()
      .Because("an operator must see that stranded sagas were found and re-armed");
  }

  [Test]
  public async Task Step_ArmingNothing_LogsNothingAsync() {
    var (step, services, log) = _build(new PendingCoordinator(new HashSet<Guid>()), new ArmingParticipant("Import", 0));

    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(log.Entries).IsEmpty();
  }

  [Test]
  public async Task Step_IsNamedForLogsAsync() {
    var (step, _, _) = _build(null);

    await Assert.That(step.Name).IsEqualTo("stranded-saga-sweep");
  }

  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task AddWhizbangSagas_RegistersTheSweepAsAMaintenanceStepOnceAsync() {
    using var processWide = new ProcessWideSagaNamespace();   // AddWhizbangSagas sets the process-wide namespace
    var services = new ServiceCollection();
    services.AddLogging();

    services.AddWhizbangSagas();
    services.AddWhizbangSagas();

    await Assert.That(services.Count(d => d.ServiceType == typeof(IMaintenanceStep)
      && d.ImplementationType == typeof(StrandedSagaSweepStep))).IsEqualTo(1)
      .Because("the maintenance cycle runs registered steps; registering twice would sweep twice");
  }

  /// <summary>
  /// A service that registers sagas but has no dispatcher sweeps in silence (#3441): the default emitter publishes
  /// through the dispatcher, so without one there is no emitter, and the steps that arm reclaims have nothing to do.
  /// </summary>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task Step_SagasRegisteredAndNoDispatcher_SweepsWithNothingLoggedAsync() {
    using var processWide = new ProcessWideSagaNamespace();   // AddWhizbangSagas sets the process-wide namespace
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IWorkCoordinator>(new PendingCoordinator(new HashSet<Guid>()));
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var log = new LogSink();

    await new StrandedSagaSweepStep(log).RunAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That(log.Entries).IsEmpty()
      .Because("a service with no dispatcher has nothing to publish a reclaim through, and warned about it every cycle");
  }

  /// <summary>
  /// An application's own emitter needs no dispatcher, so a service with one and no dispatcher still has its closed runs
  /// released and scanned through it (#3441).
  /// </summary>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task Step_ApplicationsOwnEmitterAndNoDispatcher_StillReleasesAndScansAsync() {
    using var processWide = new ProcessWideSagaNamespace();
    var emitter = new CountingEmitter();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangSagas();
    services.AddSingleton<ISagaEventEmitter>(emitter);
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var log = new LogSink();

    await new StrandedSagaSweepStep(log).RunAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That((emitter.Releases, emitter.Scans)).IsEqualTo((1, 1));
    await Assert.That(log.Entries).IsEmpty();
  }

  // ── Test doubles ───────────────────────────────────────────────────────

  private sealed class AskingParticipant(string name, IReadOnlyList<Guid> ids) : ISagaWatchdogParticipant {
    public bool Asked { get; private set; }
    public IReadOnlySet<Guid>? Answer { get; private set; }
    public string SagaName => name;
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken)
      => Task.FromResult(WatchdogTickOutcome.ReArmed);
    public async Task<int> ArmStrandedSagasAsync(ISagaWakeLookup wakes, CancellationToken cancellationToken) {
      Asked = true;
      Answer = await wakes.WithPendingWakeAsync(ids, cancellationToken);
      return 0;
    }
  }

  private sealed class ReclaimAskingParticipant(string name, IReadOnlyList<Guid> ids) : ISagaWatchdogParticipant {
    public bool Asked { get; private set; }
    public IReadOnlySet<Guid>? Answer { get; private set; }
    public string SagaName => name;
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken)
      => Task.FromResult(WatchdogTickOutcome.ReArmed);
    public async Task<int> ArmStrandedSagasAsync(ISagaWakeLookup wakes, CancellationToken cancellationToken) {
      Asked = true;
      Answer = await wakes.WithPendingReclaimAsync(ids, cancellationToken);
      return 0;
    }
  }

  private sealed class ArmingParticipant(string name, int arms) : ISagaWatchdogParticipant {
    public string SagaName => name;
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken)
      => Task.FromResult(WatchdogTickOutcome.ReArmed);
    public Task<int> ArmStrandedSagasAsync(ISagaWakeLookup wakes, CancellationToken cancellationToken) => Task.FromResult(arms);
  }

  private sealed class ThrowingParticipant(string name, Exception ex) : ISagaWatchdogParticipant {
    public string SagaName => name;
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken)
      => Task.FromResult(WatchdogTickOutcome.ReArmed);
    public Task<int> ArmStrandedSagasAsync(ISagaWakeLookup wakes, CancellationToken cancellationToken) => Task.FromException<int>(ex);
  }

  private sealed class CountingEmitter : ISagaEventEmitter {
    public int Releases { get; private set; }
    public int Scans { get; private set; }
    public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent => Task.CompletedTask;
    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken)
      where TEvent : IEvent => Task.FromResult(true);
    public Task<IReadOnlyList<UnarmedClosedRun>?> ReleaseDeadLetteredReclaimsAsync(
        IReadOnlyCollection<string> sagaNames, int limit, int maxRearms, CancellationToken cancellationToken) {
      Releases++;
      return Task.FromResult<IReadOnlyList<UnarmedClosedRun>?>(null);
    }
    public Task<ClosedRunScan?> ScanClosedRunsAsync(string? after, int window, CancellationToken cancellationToken) {
      Scans++;
      return Task.FromResult<ClosedRunScan?>(null);
    }
  }

  private sealed class PendingCoordinator(IReadOnlySet<Guid> pending) : IWorkCoordinator {
    public List<IReadOnlyList<Guid>> AskedStreams { get; } = [];
    public List<IReadOnlyList<string>> AskedTypes { get; } = [];
    public Task<IReadOnlySet<Guid>?> GetStreamsWithPendingMessagesAsync(
        IReadOnlyList<Guid> streamIds, IReadOnlyList<string> messageTypeNames, CancellationToken cancellationToken = default) {
      AskedStreams.Add(streamIds);
      AskedTypes.Add(messageTypeNames);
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
