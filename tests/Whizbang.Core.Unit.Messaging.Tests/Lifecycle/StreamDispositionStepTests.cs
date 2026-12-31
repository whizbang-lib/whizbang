// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #1734 (WS-3 S5) and #1735 (WS-3 S6): the maintenance step that disposes of sealed streams. Each run schedules the
/// sealed streams with no disposition yet, then takes the due ones: a stream a perspective still owes events, or that an
/// active hold covers, is deferred for the retry backoff; a ready one gets its final snapshot at every perspective's
/// cursor, then the PreDestruction hook decides (a veto defers), then the disposition runs: Archive (the default) writes
/// the whole stream through the archive store, Delete purges it, Compact runs the handler and purges, CryptoShred and a
/// Compact with no handler defer and log.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
public class StreamDispositionStepTests {
  private static readonly DateTimeOffset _now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
  private const int BACKOFF_SECONDS = 300;
  private static readonly Guid _stream = new("0192f1a0-0000-7000-8000-0000000000c1");
  private static readonly Guid _cursorEvent = new("0192f1a0-0000-7000-8000-0000000000e1");

  private sealed class Ledger(List<string> log, params DueStreamDisposition[] due) : IStreamDispositionLedger {
    public List<(TimeSpan Grace, int Limit, DateTimeOffset Now)> Scheduled { get; } = [];
    public List<(Guid Stream, DateTimeOffset? Due)> Moved { get; } = [];
    public int? DueLimit { get; private set; }
    public IReadOnlyList<StreamCursorPosition> Cursors { get; init; } = [new("Orders", _cursorEvent)];

    public List<(IReadOnlyList<RunStreamDeclaration> Runs, IReadOnlyList<RunStreamEvent> Events, int BatchSize)> Declared { get; } = [];
    public Exception? DeclareFailure { get; init; }

    public Task<int> DeclareRunStreamsAsync(
        IReadOnlyList<RunStreamDeclaration> runs, IReadOnlyList<RunStreamEvent> events, int batchSize, DateTimeOffset now,
        CancellationToken cancellationToken = default) {
      if (DeclareFailure is not null) {
        return Task.FromException<int>(DeclareFailure);
      }
      Declared.Add((runs, events, batchSize));
      return Task.FromResult(0);
    }

    public Task<int> ScheduleAsync(TimeSpan grace, int limit, DateTimeOffset now, CancellationToken cancellationToken = default) {
      Scheduled.Add((grace, limit, now));
      return Task.FromResult(1);
    }

    public Task<IReadOnlyList<DueStreamDisposition>> GetDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) {
      DueLimit = limit;
      return Task.FromResult<IReadOnlyList<DueStreamDisposition>>(due);
    }

    public Task<IReadOnlyList<StreamCursorPosition>> GetCursorsAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(Cursors);

    public Task SetDueAsync(Guid streamId, DateTimeOffset? due, CancellationToken cancellationToken = default) {
      log.Add(due is null ? "clear" : "defer");
      Moved.Add((streamId, due));
      return Task.CompletedTask;
    }

    // #1740: the end-of-life policies.
    public IReadOnlyList<StreamPolicyCandidate> Candidates { get; init; } = [];
    public List<(IReadOnlyList<StreamEndOfLifePolicy> Policies, DateTimeOffset Now, int Limit)> CandidateQueries { get; } = [];
    public StreamDispositionReadiness CandidateReadiness { get; set; } = StreamDispositionReadiness.Ready;
    public List<IReadOnlyList<Guid>> ReadinessQueries { get; } = [];
    public bool SealSucceeds { get; init; } = true;
    public List<(Guid Stream, long LastVersion, string Reason, DateTimeOffset Now)> Seals { get; } = [];
    public List<(Guid Stream, long Through)> Floors { get; } = [];

    public Task<IReadOnlyList<StreamPolicyCandidate>> GetPolicyCandidatesAsync(
        IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, int limit, CancellationToken cancellationToken = default) {
      CandidateQueries.Add((policies, now, limit));
      return Task.FromResult(Candidates);
    }

    public Task<IReadOnlyDictionary<Guid, StreamDispositionReadiness>> GetReadinessAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) {
      ReadinessQueries.Add(streamIds);
      return Task.FromResult<IReadOnlyDictionary<Guid, StreamDispositionReadiness>>(streamIds.ToDictionary(s => s, _ => CandidateReadiness));
    }

    // #3378: what still waits.
    public StreamDispositionBacklog? Backlog { get; set; }
    public Exception? BacklogFailure { get; set; }
    public List<(int Policies, DateTimeOffset Now, int Cap)> BacklogQueries { get; } = [];

    public Task<StreamDispositionBacklog?> GetBacklogAsync(
        IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, int cap, CancellationToken cancellationToken = default) {
      BacklogQueries.Add((policies.Count, now, cap));
      return BacklogFailure is null ? Task.FromResult(Backlog) : Task.FromException<StreamDispositionBacklog?>(BacklogFailure);
    }

    public Task<bool> SealIfUnchangedAsync(Guid streamId, long lastVersion, string reason, DateTimeOffset now, CancellationToken cancellationToken = default) {
      log.Add("seal");
      Seals.Add((streamId, lastVersion, reason, now));
      return Task.FromResult(SealSucceeds);
    }

    public Task SetTruncatedThroughAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default) {
      log.Add("floor");
      Floors.Add((streamId, throughVersion));
      return Task.CompletedTask;
    }
  }

  private sealed class Truncator(List<string> log, string status = "truncated", int heldRefusals = 0) : IStreamPrefixTruncator {
    public List<(Guid Stream, long Through, Disposition Disposition, DestructionReason Reason)> Calls { get; } = [];

    public Task<StreamTruncateResult> TruncateAsync(Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException("a policy names its reason");

    public Task<StreamTruncateResult> TruncateAsync(Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) {
      log.Add("truncate");
      Calls.Add((streamId, throughVersion, disposition, reason));
      return Task.FromResult(new StreamTruncateResult(status, 3) { HeldRefusals = heldRefusals });
    }
  }

  private sealed class Store(List<string> log, string status = ArchiveStatus.ARCHIVED) : IArchiveStore {
    public List<ArchiveBatch> Written { get; } = [];

    public Task<ArchiveWriteResult> WriteAsync(ArchiveBatch batch, CancellationToken cancellationToken = default) {
      log.Add("archive");
      Written.Add(batch);
      return Task.FromResult(new ArchiveWriteResult(status, 1, 1, null, 1));
    }

    public async IAsyncEnumerable<ArchivedEvent> ReadAsync(Guid streamId, long fromVersion = 0, [EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }

    public Task<ArchiveRestoreResult> RestoreAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<long> DeleteAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private sealed class Purger(List<string> log) : IStreamPurger {
    public List<StreamPurgeRequest> Requests { get; } = [];

    public Task<StreamPurgeReport> PurgeAsync(StreamPurgeRequest request, CancellationToken cancellationToken = default) {
      log.Add("purge");
      Requests.Add(request);
      return Task.FromResult(new StreamPurgeReport(request.PurgeId, false,
        [new StreamPurgeBatch(0, request.StreamIds, Ran: true, new Dictionary<string, long>(StringComparer.Ordinal) { ["wh_event_store"] = 4 })]));
    }
  }

  private sealed class Hook(List<string> log, DestructionResult? decision = null, Exception? throws = null, Exception? afterThrows = null) : IDestructionHook {
    public DestructionContext? Seen { get; private set; }

    public ValueTask<DestructionResult> OnBeforeDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) {
      Seen = context;
      log.Add("before");
      return throws is null ? ValueTask.FromResult(decision ?? DestructionResult.Proceed()) : ValueTask.FromException<DestructionResult>(throws);
    }

    public ValueTask OnAfterDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) {
      log.Add("after");
      return afterThrows is null ? ValueTask.CompletedTask : ValueTask.FromException(afterThrows);
    }
  }

  private sealed class Compactor(List<string> log) : ICompactionHandler {
    public ValueTask CompactAsync(DestructionContext context, CancellationToken cancellationToken = default) {
      log.Add("compact");
      return ValueTask.CompletedTask;
    }
  }

  private sealed class Runner(List<string> log, Exception? throws = null) : IPerspectiveRunner {
    public Type PerspectiveType => typeof(object);

    public Task<PerspectiveCursorCompletion> RunAsync(Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task BootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) {
      log.Add($"snapshot:{perspectiveName}:{lastProcessedEventId}");
      return throws is null ? Task.CompletedTask : Task.FromException(throws);
    }
  }

  private sealed class Registry(IReadOnlyDictionary<string, IPerspectiveRunner> runners) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) =>
      runners.TryGetValue(perspectiveName, out var runner) ? runner : null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => [];
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private sealed class ListLogger : ILogger<StreamDispositionStep> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private sealed record Harness(List<string> Log, Ledger Ledger, Store Store, Purger Purger, ListLogger Logger, IServiceProvider Services) {
    public Task RunAsync() => new StreamDispositionStep(new FakeTimeProvider(_now), Logger).RunAsync(Services, CancellationToken.None);
  }

  private static Harness _harness(StreamDispositionReadiness readiness = StreamDispositionReadiness.Ready, StreamLifecycleOptions? lifecycle = null,
      DueStreamDisposition[]? due = null, IReadOnlyList<StreamPolicyCandidate>? candidates = null, IDestructionHook? hook = null,
      Func<List<string>, IDestructionHook>? hookFor = null, string storeStatus = ArchiveStatus.ARCHIVED, bool withCompactor = false,
      IPerspectiveRunner? runner = null, IReadOnlyList<StreamCursorPosition>? cursors = null,
      StreamDispositionReadiness candidateReadiness = StreamDispositionReadiness.Ready, bool sealSucceeds = true,
      Func<List<string>, IStreamPrefixTruncator>? truncatorFor = null, IBookClosingHandler? closingHandler = null, IBookCloser? closer = null,
      IWorkCoordinator? coordinator = null, Action<IServiceCollection>? configure = null) {
    var log = new List<string>();
    var ledger = new Ledger(log, due ?? [new DueStreamDisposition(_stream, readiness)]) {
      Cursors = cursors ?? [new("Orders", _cursorEvent)],
      Candidates = candidates ?? [],
      CandidateReadiness = candidateReadiness,
      SealSucceeds = sealSucceeds,
    };
    var store = new Store(log, storeStatus);
    var purger = new Purger(log);
    var services = new ServiceCollection();
    services.AddSingleton<IStreamDispositionLedger>(ledger);
    services.AddSingleton<IArchiveStore>(store);
    services.AddSingleton<IStreamPurger>(purger);
    services.AddSingleton(Options.Create(lifecycle ?? new StreamLifecycleOptions { FinalizeGrace = TimeSpan.FromDays(2), SweepBatchSize = 25 }));
    services.AddSingleton(Options.Create(new MaintenanceWorkerOptions { DestructionRetryBackoffSeconds = BACKOFF_SECONDS }));
    services.AddSingleton<IPerspectiveRunnerRegistry>(new Registry(new Dictionary<string, IPerspectiveRunner> { ["Orders"] = runner ?? new Runner(log) }));
    var theHook = hook ?? hookFor?.Invoke(log);
    if (theHook is not null) {
      services.AddSingleton(theHook);
    }
    if (withCompactor) {
      services.AddSingleton<ICompactionHandler>(new Compactor(log));
    }
    if (truncatorFor is not null) {
      services.AddSingleton(truncatorFor(log));
    }
    if (closingHandler is not null) {
      services.AddSingleton(closingHandler);
    }
    if (closer is not null) {
      services.AddSingleton(closer);
    }
    if (coordinator is not null) {
      services.AddSingleton(coordinator);
    }
    configure?.Invoke(services);
    return new Harness(log, ledger, store, purger, new ListLogger(), services.BuildServiceProvider());
  }

  // ===== What a run is, first (#3359) =====

  [Test]
  public async Task EveryRun_DeclaresTheRunStreamsBeforeAnythingIsDecidedAsync() {
    RunStreamDeclarations.Register(new RunStreamDeclaration("Whizbang.Tests.StepRun", "step-closed:"));
    RunStreamDeclarations.RegisterEvents(new RunStreamEvent("Whizbang.Tests.StepRun", "Whizbang.Tests.StepRunCompleted"));
    var h = _harness();

    await h.RunAsync();

    await Assert.That(h.Ledger.Declared).HasSingleItem();
    await Assert.That(h.Ledger.Declared[0].Runs).Contains(new RunStreamDeclaration("Whizbang.Tests.StepRun", "step-closed:"));
    await Assert.That(h.Ledger.Declared[0].Events).Contains(new RunStreamEvent("Whizbang.Tests.StepRun", "Whizbang.Tests.StepRunCompleted"));
    await Assert.That(h.Ledger.Declared[0].BatchSize).IsEqualTo(25).Because("the walk over the existing rows is bounded by SweepBatchSize");
  }

  [Test]
  public async Task WhenTheRunStreamsCannotBeDeclared_NothingIsScheduledOrEndedAsync() {
    var log = new List<string>();
    var ledger = new Ledger(log, new DueStreamDisposition(_stream, StreamDispositionReadiness.Ready)) { DeclareFailure = new InvalidOperationException("no database") };
    var services = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(ledger)
      .AddSingleton(Options.Create(new StreamLifecycleOptions()))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions()))
      .BuildServiceProvider();

    await Assert.That(() => new StreamDispositionStep(new FakeTimeProvider(_now), new ListLogger()).RunAsync(services, CancellationToken.None))
      .Throws<InvalidOperationException>();

    await Assert.That(ledger.Scheduled).IsEmpty();
    await Assert.That(log).IsEmpty().Because("which streams are runs is unknown, so this cycle ends none");
  }

  [Test]
  public async Task EachRun_SchedulesWithTheGraceAndBatchSize_OnTheHostsClock_AndTakesAtMostABatchAsync() {
    var h = _harness(StreamDispositionReadiness.Done);

    await h.RunAsync();

    await Assert.That(h.Ledger.Scheduled).IsEquivalentTo([(TimeSpan.FromDays(2), 25, _now)]);
    await Assert.That(h.Ledger.DueLimit).IsEqualTo(25);
  }

  [Test]
  public async Task AReadyStream_GetsItsFinalSnapshot_ThenTheHook_ThenIsArchivedWhole_ThenItsScheduleIsClearedAsync() {
    var h = _harness(hookFor: log => new Hook(log));

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo([$"snapshot:Orders:{_cursorEvent}", "before", "archive", "clear", "after"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the final snapshot is durable before anything leaves the hot store, and the default disposition is Archive");
    await Assert.That(h.Store.Written).IsEquivalentTo([ArchiveBatch.WholeStream(_stream)]);
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)null)]);
  }

  [Test]
  public async Task TheHook_IsToldTheReason_TheStream_AndThatArchiveIsDeclaredAsync() {
    Hook? hook = null;
    var h = _harness(hookFor: log => hook = new Hook(log));

    await h.RunAsync();

    await Assert.That(hook!.Seen!.Reason).IsEqualTo(DestructionReason.FinalizeGraceElapsed);
    await Assert.That(hook.Seen.Granularity).IsEqualTo(DestructionGranularity.Stream);
    await Assert.That(hook.Seen.StreamId).IsEqualTo(_stream);
    await Assert.That(hook.Seen.DeclaredDefault).IsEqualTo(Disposition.Archive);
  }

  [Test]
  [Arguments(StreamDispositionReadiness.Blocked)]
  [Arguments(StreamDispositionReadiness.Held)]
  public async Task ABlockedOrHeldStream_IsDeferredForTheBackoff_AndNothingElseRunsAsync(StreamDispositionReadiness readiness) {
    var h = _harness(readiness, hookFor: log => new Hook(log));

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo(["defer"]);
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
  }

  [Test]
  public async Task AStreamThatIsDone_OnlyHasItsScheduleClearedAsync() {
    var h = _harness(StreamDispositionReadiness.Done, hookFor: log => new Hook(log));

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo(["clear"]);
  }

  [Test]
  public async Task AHookThatCancels_DefersForTheBackoff_AndOneThatDefers_MovesTheDueTimeToItsInstantAsync() {
    var later = _now.AddDays(3);
    var canceled = _harness(hookFor: log => new Hook(log, DestructionResult.Canceled));
    var deferred = _harness(hookFor: log => new Hook(log, DestructionResult.Defer(later)));

    await canceled.RunAsync();
    await deferred.RunAsync();

    await Assert.That(canceled.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))])
      .Because("a veto defers: a sealed stream is meant to end, so it is offered again after the backoff");
    await Assert.That(deferred.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)later)]);
    await Assert.That(canceled.Store.Written).IsEmpty();
    await Assert.That(deferred.Store.Written).IsEmpty();
  }

  [Test]
  public async Task AHookThatThrows_Defers_AndNothingIsDisposedAsync() {
    var h = _harness(hookFor: log => new Hook(log, throws: new InvalidOperationException("hook down")));

    await h.RunAsync();

    await Assert.That(h.Store.Written).IsEmpty();
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(h.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains(_stream.ToString(), StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task APostDestructionHookThatThrows_IsLogged_AndTheDispositionStaysDoneAsync() {
    var h = _harness(hookFor: log => new Hook(log, afterThrows: new InvalidOperationException("notify down")));

    await h.RunAsync();

    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)null)])
      .Because("the archive committed; a failed notification cannot undo it, so the schedule is still cleared");
    await Assert.That(h.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains("PostDestruction", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task Cancellation_Propagates_AndDefersNothingAsync() {
    var h = _harness(hookFor: log => new Hook(log, throws: new OperationCanceledException()));
    var afterArchive = _harness(hookFor: log => new Hook(log, afterThrows: new OperationCanceledException()));

    await Assert.That(h.RunAsync).Throws<OperationCanceledException>();
    await Assert.That(afterArchive.RunAsync).Throws<OperationCanceledException>();
    await Assert.That(h.Ledger.Moved).IsEmpty().Because("a shutdown is not a failure to defer");
  }

  [Test]
  public async Task AFinalSnapshotThatFails_Defers_AndNothingIsDisposedAsync() {
    var h = _harness(hookFor: log => new Hook(log), runner: new Runner([], new InvalidOperationException("snapshot store down")));

    await h.RunAsync();

    await Assert.That(h.Log).DoesNotContain("before");
    await Assert.That(h.Store.Written).IsEmpty();
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
  }

  [Test]
  public async Task APerspectiveThisHostCannotRun_OrACursorAtNoEvent_IsNotSnapshotted_AndTheStreamStillGoesAsync() {
    var h = _harness(cursors: [new("Elsewhere", _cursorEvent), new("Orders", null), new("Orders", _cursorEvent)]);

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo([$"snapshot:Orders:{_cursorEvent}", "archive", "clear"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("with no snapshot at a parked cursor a later NewGeneration append falls back to AutoRestore, so nothing is lost");
  }

  [Test]
  public async Task NoRunnerRegistry_TakesNoSnapshot_AndNoHook_ProceedsWithTheArchiveAsync() {
    var log = new List<string>();
    var ledger = new Ledger(log, new DueStreamDisposition(_stream, StreamDispositionReadiness.Ready));
    var store = new Store(log);
    var services = new ServiceCollection();
    services.AddSingleton<IStreamDispositionLedger>(ledger);
    services.AddSingleton<IArchiveStore>(store);
    services.AddSingleton(Options.Create(new StreamLifecycleOptions()));
    services.AddSingleton(Options.Create(new MaintenanceWorkerOptions()));

    await new StreamDispositionStep(new FakeTimeProvider(_now), new ListLogger()).RunAsync(services.BuildServiceProvider(), CancellationToken.None);

    await Assert.That(log).IsEquivalentTo(["archive", "clear"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(ledger.Scheduled[0].Grace).IsEqualTo(TimeSpan.FromDays(7)).Because("the default FinalizeGrace is seven days");
    await Assert.That(ledger.Scheduled[0].Limit).IsEqualTo(500).Because("the default SweepBatchSize is 500");
  }

  [Test]
  public async Task AnArchiveTheStoreRefuses_Defers_AndLogsItsStatusAsync() {
    var h = _harness(hookFor: log => new Hook(log), storeStatus: ArchiveStatus.BLOCKED);

    await h.RunAsync();

    await Assert.That(h.Log).DoesNotContain("after").Because("nothing was destroyed, so nothing is announced");
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(h.Logger.Entries.Exists(e => e.Message.Contains(ArchiveStatus.BLOCKED, StringComparison.Ordinal))).IsTrue();
  }

  private sealed class SealRecordingCoordinator(int refusals = 1) : Whizbang.Core.Tests.Workers.NoOpWorkCoordinator, IWorkCoordinator {
    public List<(Guid Stream, string? Task, DateTimeOffset Now)> Recorded { get; } = [];
    public List<long?> Throughs { get; } = [];

    Task<int> IWorkCoordinator.RecordCutAwaitingSealAsync(Guid streamId, string? task, long? throughVersion, DateTimeOffset now, CancellationToken cancellationToken) {
      Recorded.Add((streamId, task, now));
      Throughs.Add(throughVersion);
      return Task.FromResult(task is null ? 0 : refusals);
    }
  }

  [Test]
  public async Task AWholeStreamArchiveTheSealHolds_IsRecordedAsAwaitingIt_ForEligibleNotYetDeletedAsync() {
    var coordinator = new SealRecordingCoordinator();
    var h = _harness(hookFor: log => new Hook(log), storeStatus: ArchiveStatus.AWAITING_SEAL, coordinator: coordinator);

    await h.RunAsync();

    await Assert.That(coordinator.Recorded).IsEquivalentTo([(_stream, (string?)"archive", _now)])
      .Because("#2529: a whole-stream archive the seal gate holds is counted, or the held-back streams stay invisible");
    await Assert.That(coordinator.Throughs).IsEquivalentTo([(long?)null]).Because("a whole-stream archive cuts every version");
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))])
      .Because("its first refusal waits the base backoff");
  }

  /// <summary>
  /// #2666: a stream the seal gate holds backs off by its own refusals in a row, doubling from the base backoff up to
  /// <see cref="StreamDispositionStep.MaxHeldBackoff"/>, so held streams stop filling every batch and the archivable
  /// streams behind them are reached.
  /// </summary>
  [Test]
  [Arguments(2, 2 * BACKOFF_SECONDS)]
  [Arguments(3, 4 * BACKOFF_SECONDS)]
  [Arguments(9, 256 * BACKOFF_SECONDS)]
  [Arguments(10, 24 * 60 * 60)]
  [Arguments(int.MaxValue, 24 * 60 * 60)]
  public async Task AWholeStreamArchiveTheSealHolds_BacksOffByItsRefusalsInARow_DoublingUpToTheCapAsync(int refusals, int seconds) {
    var coordinator = new SealRecordingCoordinator(refusals);
    var h = _harness(hookFor: log => new Hook(log), storeStatus: ArchiveStatus.AWAITING_SEAL, coordinator: coordinator);

    await h.RunAsync();

    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(seconds))]);
    await Assert.That(h.Logger.Entries.Exists(e => e.Level >= LogLevel.Warning)).IsFalse()
      .Because("#2667: a held stream is counted per origin and its origin is warned about once; a warning per stream per run is noise");
  }

  [Test]
  public async Task AnArchiveTheSealHolds_OnAHostWithNoCoordinator_WaitsTheBaseBackoffAsync() {
    var h = _harness(hookFor: log => new Hook(log), storeStatus: ArchiveStatus.AWAITING_SEAL);

    await h.RunAsync();

    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))])
      .Because("with nothing counting its refusals, a held stream is treated as held for the first time");
  }

  [Test]
  [Arguments(0, 300, 300)]
  [Arguments(1, 300, 300)]
  [Arguments(4, 300, 2400)]
  [Arguments(3, 2 * 24 * 60 * 60, 2 * 24 * 60 * 60)]
  [Arguments(1, 0, 0)]
  public async Task HeldBackoff_IsTheBaseDoubledPerRefusalAfterTheFirst_CappedAtADay_OrAtTheBaseWhenThatIsLongerAsync(
      int refusals, int baseSeconds, int expectedSeconds) {
    var backoff = StreamDispositionStep.HeldBackoff(TimeSpan.FromSeconds(baseSeconds), refusals);

    await Assert.That(backoff).IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    await Assert.That(StreamDispositionStep.MaxHeldBackoff).IsEqualTo(TimeSpan.FromDays(1));
  }

  [Test]
  [Arguments(ArchiveStatus.ARCHIVED)]
  [Arguments(ArchiveStatus.BLOCKED)]
  public async Task AWholeStreamArchiveAnsweredOtherwise_ForgetsTheStreamAsync(string status) {
    var coordinator = new SealRecordingCoordinator();
    var h = _harness(hookFor: log => new Hook(log), storeStatus: status, coordinator: coordinator);

    await h.RunAsync();

    await Assert.That(coordinator.Recorded).IsEquivalentTo([(_stream, (string?)null, _now)])
      .Because("a stream is counted as held only while its last cut answered awaiting_seal");
  }

  [Test]
  public async Task Delete_PurgesTheStream_SayingWhoAndWhyAsync() {
    var h = _harness(hookFor: log => new Hook(log, DestructionResult.Proceed(Disposition.Delete)));

    await h.RunAsync();

    await Assert.That(h.Store.Written).IsEmpty();
    await Assert.That(h.Purger.Requests).Count().IsEqualTo(1);
    await Assert.That(h.Purger.Requests[0].StreamIds).IsEquivalentTo([_stream]);
    await Assert.That(h.Purger.Requests[0].RequestedBy).IsEqualTo(StreamDispositionStep.STEP_NAME);
    await Assert.That(h.Log).Contains("after");
  }

  [Test]
  public async Task Compact_RunsTheHandler_ThenPurges_AndWithNoHandler_DefersAndLogsAsync() {
    var withHandler = _harness(hookFor: log => new Hook(log, DestructionResult.Proceed(Disposition.Compact)), withCompactor: true);
    var without = _harness(hookFor: log => new Hook(log, DestructionResult.Proceed(Disposition.Compact)));

    await withHandler.RunAsync();
    await without.RunAsync();

    await Assert.That(withHandler.Log).IsEquivalentTo([$"snapshot:Orders:{_cursorEvent}", "before", "compact", "purge", "clear", "after"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(without.Purger.Requests).IsEmpty();
    await Assert.That(without.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(without.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains(nameof(ICompactionHandler), StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task CryptoShred_WhoseStreamCannotBeChecked_Defers_AndLogsAsync() {
    // No coordinator: the stream's events cannot be listed, so whether its keys are destroyed cannot be told.
    var h = _harness(hookFor: log => new Hook(log, DestructionResult.Proceed(Disposition.CryptoShred)));

    await h.RunAsync();

    await Assert.That(h.Store.Written).IsEmpty();
    await Assert.That(h.Purger.Requests).IsEmpty();
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(h.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains("CryptoShred", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task CryptoShred_WhileAKeyOfTheStreamIsLive_Defers_AndOnceDestroyed_PurgesAsADeletePurgesAsync() {
    var subject = Guid.CreateVersion7();
    var noteId = Guid.CreateVersion7();
    var coordinator = new EventsCoordinator([new EphemeralDestructionTarget(noteId, _stream, Whizbang.Core.Tests.Workers.CryptoShredDoubles.NoteType())]);
    var stored = new Whizbang.Core.Tests.Workers.CryptoShredDoubles.StoredEvents([(noteId, new Whizbang.Core.Tests.Workers.CryptoShredDoubles.NoteTaken(subject, null))]);
    var live = new Whizbang.Core.Tests.Workers.CryptoShredDoubles.KeyStore(
      [new Whizbang.Core.DataProtection.SubjectKeyRef(subject, Whizbang.Core.Attributes.DataClass.PersonalData)]);
    var held = _harness(hookFor: log => new Hook(log, DestructionResult.Proceed(Disposition.CryptoShred)), coordinator: coordinator,
      configure: s => s.AddSingleton<IEventStore>(stored).AddSingleton<Whizbang.Core.DataProtection.ISubjectKeyStore>(live));
    var shredded = _harness(hookFor: log => new Hook(log, DestructionResult.Proceed(Disposition.CryptoShred)), coordinator: coordinator,
      configure: s => s.AddSingleton<IEventStore>(stored)
        .AddSingleton<Whizbang.Core.DataProtection.ISubjectKeyStore>(new Whizbang.Core.Tests.Workers.CryptoShredDoubles.KeyStore([])));

    await held.RunAsync();
    await shredded.RunAsync();

    await Assert.That(held.Purger.Requests).IsEmpty();
    await Assert.That(held.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(held.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains("subject key", StringComparison.Ordinal))).IsTrue();
    await Assert.That(shredded.Purger.Requests).Count().IsEqualTo(1).Because("every key is destroyed: what is left is unreadable, and goes");
    await Assert.That(shredded.Log).Contains("purge");
  }

  [Test]
  public async Task CryptoShred_WhenTheKeyStoreDoesNotAnswer_PurgesNothingAsync() {
    var noteId = Guid.CreateVersion7();
    var h = _harness(hookFor: log => new Hook(log, DestructionResult.Proceed(Disposition.CryptoShred)),
      coordinator: new EventsCoordinator([new EphemeralDestructionTarget(noteId, _stream, Whizbang.Core.Tests.Workers.CryptoShredDoubles.NoteType())]),
      configure: s => s
        .AddSingleton<IEventStore>(new Whizbang.Core.Tests.Workers.CryptoShredDoubles.StoredEvents(
          [(noteId, new Whizbang.Core.Tests.Workers.CryptoShredDoubles.NoteTaken(Guid.CreateVersion7(), null))]))
        .AddSingleton<Whizbang.Core.DataProtection.ISubjectKeyStore>(new Whizbang.Core.Tests.Workers.CryptoShredDoubles.KeyStore([], down: true)));

    await h.RunAsync();

    await Assert.That(h.Purger.Requests).IsEmpty().Because("unavailable is not erased");
    await Assert.That(h.Ledger.Moved).Count().IsEqualTo(1).Because("the stream is deferred and comes back");
  }

  /// <summary>A coordinator that lists the given events as the stream's.</summary>
  private sealed class EventsCoordinator(EphemeralDestructionTarget[] events) : Whizbang.Core.Tests.Workers.NoOpWorkCoordinator, IWorkCoordinator {
    Task<IReadOnlyList<EphemeralDestructionTarget>> IWorkCoordinator.GetStreamTruncateTargetsAsync(
        Guid streamId, long throughVersion, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<EphemeralDestructionTarget>>(events);
  }

  [Test]
  public async Task FromServices_UsesTheHostsClockAndLogger_OrTheSystemClockAndNoLogAsync() {
    var ledger = new Ledger([]);
    var hosted = new ServiceCollection()
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
      .AddLogging()
      .AddSingleton<IStreamDispositionLedger>(ledger)
      .AddSingleton(Options.Create(new StreamLifecycleOptions()))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions()))
      .BuildServiceProvider();
    var bare = new ServiceCollection().BuildServiceProvider();

    var fromHost = StreamDispositionStep.FromServices(hosted);
    var fromNothing = StreamDispositionStep.FromServices(bare);
    await fromHost.RunAsync(hosted, CancellationToken.None);

    await Assert.That(ledger.Scheduled[0].Now).IsEqualTo(_now).Because("the host's registered clock decides the schedule");
    await Assert.That(fromHost.Name).IsEqualTo("stream-disposition");
    await Assert.That(fromNothing.Name).IsEqualTo("stream-disposition");
    await Assert.That(() => StreamDispositionStep.FromServices(null!)).Throws<ArgumentNullException>();
  }
  // ===== #1740 (WS-3 S11): the end-of-life policies =====

  private const string POLICY_TYPE = "Shop.Order";

  private static StreamLifecycleOptions _policies(StreamLifecycleAction action = StreamLifecycleAction.Archive, bool enabled = true) {
    var options = new StreamLifecycleOptions { Enabled = enabled, SweepBatchSize = 25 };
    options.Types[POLICY_TYPE] = new StreamTypeLifecycleOptions { IdleTtl = TimeSpan.FromDays(30), Action = action };
    return options;
  }

  private static StreamPolicyCandidate _candidate(StreamEndOfLifeTrigger trigger = StreamEndOfLifeTrigger.IdleTtl, long? through = null) =>
    new(_stream, POLICY_TYPE, trigger, 12, through);

  [Test]
  public async Task Policies_AreNotEvaluated_UntilEnabled_OrWhenNoTypeSetsATrigger_AndAreAskedWithTheClockAndBatchOnceEnabledAsync() {
    var off = _harness(lifecycle: _policies(enabled: false), due: [], candidates: [_candidate()]);
    var noTrigger = new StreamLifecycleOptions { Enabled = true };
    noTrigger.Types[POLICY_TYPE] = new StreamTypeLifecycleOptions { Action = StreamLifecycleAction.Purge };
    var none = _harness(lifecycle: noTrigger, due: []);
    var on = _harness(lifecycle: _policies(), due: []);

    await off.RunAsync();
    await none.RunAsync();
    await on.RunAsync();

    await Assert.That(off.Ledger.CandidateQueries).IsEmpty()
      .Because("Enabled is false by default: a policy acts on streams nobody sealed, so it runs only once a host turns it on");
    await Assert.That(off.Store.Written).IsEmpty();
    await Assert.That(none.Ledger.CandidateQueries).IsEmpty().Because("with no trigger there is nothing to look for, so the ledger is not read");
    await Assert.That(on.Ledger.CandidateQueries).Count().IsEqualTo(1);
    await Assert.That(on.Ledger.CandidateQueries[0].Now).IsEqualTo(_now);
    await Assert.That(on.Ledger.CandidateQueries[0].Limit).IsEqualTo(25).Because("SweepBatchSize bounds the streams a cycle acts on");
    await Assert.That(on.Ledger.CandidateQueries[0].Policies).IsEquivalentTo(
      [new StreamEndOfLifePolicy(POLICY_TYPE, TimeSpan.FromDays(30), null, null, null, StreamLifecycleAction.Archive)]);
  }

  [Test]
  [Arguments(StreamEndOfLifeTrigger.IdleTtl, DestructionReason.IdleTtlElapsed)]
  [Arguments(StreamEndOfLifeTrigger.MaxAge, DestructionReason.MaxAgeReached)]
  [Arguments(StreamEndOfLifeTrigger.TenantByteCap, DestructionReason.TenantByteCapExceeded)]
  public async Task APickedStream_GetsItsFinalSnapshot_ThenTheHookWithItsTriggersReason_ThenIsArchivedWhole_AndIsNotSealedAsync(
      StreamEndOfLifeTrigger trigger, DestructionReason reason) {
    Hook? hook = null;
    var h = _harness(lifecycle: _policies(), due: [], candidates: [_candidate(trigger)], hookFor: log => hook = new Hook(log));

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo([$"snapshot:Orders:{_cursorEvent}", "before", "archive", "clear", "after"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("an archive is reversible and its stream may be appended to again under its AppendToArchived policy, so it is not sealed");
    await Assert.That(hook!.Seen!.Reason).IsEqualTo(reason);
    await Assert.That(hook.Seen.DeclaredDefault).IsEqualTo(Disposition.Archive);
    await Assert.That(hook.Seen.StreamId).IsEqualTo(_stream);
    await Assert.That(h.Store.Written).IsEquivalentTo([ArchiveBatch.WholeStream(_stream)]);
    await Assert.That(h.Ledger.ReadinessQueries).Count().IsEqualTo(1);
    await Assert.That(h.Ledger.ReadinessQueries[0]).IsEquivalentTo([_stream]);
  }

  [Test]
  [Arguments(StreamEndOfLifeTrigger.IdleTtl, "IdleTtl")]
  [Arguments(StreamEndOfLifeTrigger.MaxAge, "MaxAge")]
  [Arguments(StreamEndOfLifeTrigger.TenantByteCap, "TenantByteCap")]
  public async Task Purge_TheHookFirst_ThenTheStreamIsSealedIfUnchanged_ThenPurged_SayingWhichTriggerAsync(StreamEndOfLifeTrigger trigger, string named) {
    var h = _harness(lifecycle: _policies(StreamLifecycleAction.Purge), due: [], candidates: [_candidate(trigger)], hookFor: log => new Hook(log));

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo([$"snapshot:Orders:{_cursorEvent}", "before", "seal", "purge", "clear", "after"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the seal at the version the policy saw closes the stream to appends, so an append between the pick and the purge is never lost");
    await Assert.That(h.Ledger.Seals).Count().IsEqualTo(1);
    await Assert.That(h.Ledger.Seals[0].Stream).IsEqualTo(_stream);
    await Assert.That(h.Ledger.Seals[0].LastVersion).IsEqualTo(12L);
    await Assert.That(h.Ledger.Seals[0].Now).IsEqualTo(_now);
    await Assert.That(h.Ledger.Seals[0].Reason).Contains(named);
    await Assert.That(h.Purger.Requests[0].StreamIds).IsEquivalentTo([_stream]);
    await Assert.That(h.Purger.Requests[0].RequestedBy).IsEqualTo(StreamDispositionStep.STEP_NAME);
    await Assert.That(h.Purger.Requests[0].Reason).Contains(named);
  }

  [Test]
  public async Task Purge_OfAStreamAppendedToSinceItWasPicked_IsLeftAlone_AndNothingIsPurgedAsync() {
    var h = _harness(lifecycle: _policies(StreamLifecycleAction.Purge), due: [], candidates: [_candidate()], hookFor: log => new Hook(log),
      sealSucceeds: false);

    await h.RunAsync();

    await Assert.That(h.Purger.Requests).IsEmpty().Because("the stream came back to life: purging it would lose the new event");
    await Assert.That(h.Log).DoesNotContain("after");
    await Assert.That(h.Ledger.Moved).IsEmpty().Because("nothing is deferred: the next cycle decides afresh whether a trigger still picks it");
  }

  [Test]
  public async Task Compact_RunsTheHandlerAfterTheSeal_ThenPurges_AndWithNoHandler_DefersWithoutSealingAsync() {
    var withHandler = _harness(lifecycle: _policies(StreamLifecycleAction.Compact), due: [], candidates: [_candidate()],
      hookFor: log => new Hook(log), withCompactor: true);
    var without = _harness(lifecycle: _policies(StreamLifecycleAction.Compact), due: [], candidates: [_candidate()], hookFor: log => new Hook(log));

    await withHandler.RunAsync();
    await without.RunAsync();

    await Assert.That(withHandler.Log).IsEquivalentTo([$"snapshot:Orders:{_cursorEvent}", "before", "seal", "compact", "purge", "clear", "after"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(without.Log).DoesNotContain("seal")
      .Because("a stream that cannot be compacted is kept open: sealing it would refuse its appends for nothing");
    await Assert.That(without.Purger.Requests).IsEmpty();
    await Assert.That(without.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
  }

  [Test]
  [Arguments(StreamDispositionReadiness.Blocked)]
  [Arguments(StreamDispositionReadiness.Held)]
  public async Task APickedStreamThatIsBlockedOrHeld_IsDeferredForTheBackoff_AndNothingElseRunsAsync(StreamDispositionReadiness readiness) {
    var h = _harness(lifecycle: _policies(StreamLifecycleAction.Purge), due: [], candidates: [_candidate()], hookFor: log => new Hook(log),
      candidateReadiness: readiness);

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo(["defer"])
      .Because("a deferred stream has a due time, which keeps it out of the next cycles' picks until the backoff ends");
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
  }

  [Test]
  public async Task AHookThatCancels_DefersAPickedStreamForTheBackoff_AndOneThatDefers_UntilItsInstant_NeitherSealsAsync() {
    var later = _now.AddDays(3);
    var canceled = _harness(lifecycle: _policies(StreamLifecycleAction.Purge), due: [], candidates: [_candidate()],
      hookFor: log => new Hook(log, DestructionResult.Canceled));
    var deferred = _harness(lifecycle: _policies(StreamLifecycleAction.Purge), due: [], candidates: [_candidate()],
      hookFor: log => new Hook(log, DestructionResult.Defer(later)));

    await canceled.RunAsync();
    await deferred.RunAsync();

    await Assert.That(canceled.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(deferred.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)later)]);
    await Assert.That(canceled.Ledger.Seals).IsEmpty().Because("a veto leaves the stream open: the hook is asked before the seal");
    await Assert.That(deferred.Ledger.Seals).IsEmpty();
    await Assert.That(canceled.Purger.Requests).IsEmpty();
  }

  [Test]
  [Arguments(StreamLifecycleAction.Archive, Disposition.Archive)]
  [Arguments(StreamLifecycleAction.Purge, Disposition.Delete)]
  [Arguments(StreamLifecycleAction.Compact, Disposition.Compact)]
  public async Task TheVersionCap_TruncatesThePrefixThroughTheTruncator_WithItsReason_AndRecordsTheCutAsync(
      StreamLifecycleAction action, Disposition disposition) {
    Truncator? truncator = null;
    var h = _harness(lifecycle: _policies(action), due: [], candidates: [_candidate(StreamEndOfLifeTrigger.VersionCap, through: 9)],
      truncatorFor: log => truncator = new Truncator(log));

    await h.RunAsync();

    await Assert.That(truncator!.Calls).IsEquivalentTo([(_stream, 9L, disposition, DestructionReason.VersionCapExceeded)])
      .Because("the truncator owns the prefix's gates, the hook and the compaction; the hook is told the version cap is why");
    await Assert.That(h.Log).IsEquivalentTo(["truncate", "floor"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(h.Ledger.Floors).IsEquivalentTo([(_stream, 9L)]);
    await Assert.That(h.Ledger.ReadinessQueries).IsEmpty().Because("the prefix truncate applies its own consumption gate and holds");
  }

  [Test]
  public async Task TheVersionCap_ATruncateThatDidNotHappen_DefersAndLogsItsStatus_AndNoTruncator_DefersAndLogsAsync() {
    var refused = _harness(lifecycle: _policies(), due: [], candidates: [_candidate(StreamEndOfLifeTrigger.VersionCap, through: 9)],
      truncatorFor: log => new Truncator(log, "blocked"));
    var missing = _harness(lifecycle: _policies(), due: [], candidates: [_candidate(StreamEndOfLifeTrigger.VersionCap, through: 9)]);

    await refused.RunAsync();
    await missing.RunAsync();

    await Assert.That(refused.Ledger.Floors).IsEmpty().Because("only a prefix that left the hot store moves the recorded cut");
    await Assert.That(refused.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(refused.Logger.Entries.Exists(e => e.Message.Contains("blocked", StringComparison.Ordinal))).IsTrue();
    await Assert.That(missing.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(missing.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains(nameof(IStreamPrefixTruncator), StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>#2666: a version-cap cut the seal gate holds backs off by the refusals the truncator counted, as an archive does.</summary>
  [Test]
  public async Task TheVersionCap_ACutTheSealHolds_BacksOffByItsRefusalsInARowAsync() {
    var h = _harness(lifecycle: _policies(), due: [], candidates: [_candidate(StreamEndOfLifeTrigger.VersionCap, through: 9)],
      truncatorFor: log => new Truncator(log, ArchiveStatus.AWAITING_SEAL, heldRefusals: 4));

    await h.RunAsync();

    await Assert.That(h.Ledger.Floors).IsEmpty();
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(8 * BACKOFF_SECONDS))]);
  }

  // ===== #3357: a version cap takes the snapshots it needs =====

  private static readonly Guid _tip = new("0192f1a0-0000-7000-8000-0000000000e9");

  /// <summary>A ledger that says which snapshots a cut needs, and whether the ones taken stand.</summary>
  private sealed class CutLedger(IStreamDispositionLedger inner, List<string> log, IReadOnlyList<PrefixCutSnapshot> needed, bool stands = true, IReadOnlyList<UnclosedRun>? unclosed = null) : IStreamDispositionLedger {
    public List<(int Policies, DateTimeOffset Now, TimeSpan Grace, int Limit)> RunsAsked { get; } = [];

    public Task<IReadOnlyList<UnclosedRun>> GetUnclosedRunsAsync(
        IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, TimeSpan grace, int limit, CancellationToken cancellationToken = default) {
      RunsAsked.Add((policies.Count, now, grace, limit));
      return Task.FromResult(unclosed ?? []);
    }

    public Task<int> DeclareRunStreamsAsync(IReadOnlyList<RunStreamDeclaration> runs, IReadOnlyList<RunStreamEvent> events, int batchSize, DateTimeOffset now, CancellationToken cancellationToken = default) =>
      inner.DeclareRunStreamsAsync(runs, events, batchSize, now, cancellationToken);
    public Task<int> ScheduleAsync(TimeSpan grace, int limit, DateTimeOffset now, CancellationToken cancellationToken = default) => inner.ScheduleAsync(grace, limit, now, cancellationToken);
    public Task<IReadOnlyList<DueStreamDisposition>> GetDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) => inner.GetDueAsync(now, limit, cancellationToken);
    public Task<IReadOnlyList<StreamCursorPosition>> GetCursorsAsync(Guid streamId, CancellationToken cancellationToken = default) => inner.GetCursorsAsync(streamId, cancellationToken);
    public Task SetDueAsync(Guid streamId, DateTimeOffset? due, CancellationToken cancellationToken = default) => inner.SetDueAsync(streamId, due, cancellationToken);
    public Task<IReadOnlyList<StreamPolicyCandidate>> GetPolicyCandidatesAsync(IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, int limit, CancellationToken cancellationToken = default) =>
      inner.GetPolicyCandidatesAsync(policies, now, limit, cancellationToken);
    public Task<IReadOnlyDictionary<Guid, StreamDispositionReadiness>> GetReadinessAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) => inner.GetReadinessAsync(streamIds, cancellationToken);
    public Task<bool> SealIfUnchangedAsync(Guid streamId, long lastVersion, string reason, DateTimeOffset now, CancellationToken cancellationToken = default) => inner.SealIfUnchangedAsync(streamId, lastVersion, reason, now, cancellationToken);
    public Task SetTruncatedThroughAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default) => inner.SetTruncatedThroughAsync(streamId, throughVersion, cancellationToken);

    public Task<IReadOnlyList<PrefixCutSnapshot>> GetPrefixCutSnapshotsAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default) {
      log.Add($"needed:{throughVersion}");
      return Task.FromResult(needed);
    }

    public Task<bool> KeepPrefixCutSnapshotAsync(Guid streamId, string perspectiveName, Guid snapshotEventId, CancellationToken cancellationToken = default) {
      log.Add($"keep:{perspectiveName}:{snapshotEventId}");
      return Task.FromResult(stands);
    }
  }

  /// <summary>A runner that says what its bootstrap did.</summary>
  private sealed class ReportingRunner(SnapshotBootstrapOutcome outcome) : IPerspectiveRunner {
    public Type PerspectiveType => typeof(object);
    public Task<PerspectiveCursorCompletion> RunAsync(Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task BootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<SnapshotBootstrapOutcome> TryBootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) => Task.FromResult(outcome);
  }

  private static async Task<Harness> _cutAsync(IReadOnlyList<PrefixCutSnapshot> needed, bool stands = true, IPerspectiveRunner? runner = null) {
    var h = _harness(lifecycle: _policies(), due: [], candidates: [_candidate(StreamEndOfLifeTrigger.VersionCap, through: 9)],
      runner: runner, truncatorFor: log => new Truncator(log));
    var services = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(new CutLedger(h.Ledger, h.Log, needed, stands))
      .AddSingleton(h.Services.GetRequiredService<IOptions<StreamLifecycleOptions>>())
      .AddSingleton(h.Services.GetRequiredService<IOptions<MaintenanceWorkerOptions>>())
      .AddSingleton(h.Services.GetRequiredService<IPerspectiveRunnerRegistry>())
      .AddSingleton(h.Services.GetRequiredService<IStreamPrefixTruncator>())
      .BuildServiceProvider();
    await (h with { Services = services }).RunAsync();
    return h;
  }

  private static readonly DateTimeOffset _retried = _now.AddSeconds(BACKOFF_SECONDS);

  [Test]
  public async Task TheVersionCap_TakesTheSnapshotsItNeeds_AtTheStreamsNewestEvent_ThenCutsAsync() {
    var h = await _cutAsync([new PrefixCutSnapshot("Orders", _tip, HoldsTheCut: true)]);

    await Assert.That(h.Log).IsEquivalentTo(["needed:9", $"snapshot:Orders:{_tip}", $"keep:Orders:{_tip}", "truncate", "floor"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the snapshot is durable, and known to stand, before the prefix goes");
  }

  [Test]
  public async Task TheVersionCap_NeedingNoSnapshot_TakesNone_AndCutsAsync() {
    var h = await _cutAsync([]);

    await Assert.That(h.Log).IsEquivalentTo(["needed:9", "truncate", "floor"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task TheVersionCap_APerspectiveBehind_DefersACutItsNewestSnapshotIsInAsync() {
    var h = await _cutAsync([new PrefixCutSnapshot("Orders", null, HoldsTheCut: true)]);

    await Assert.That(h.Log).IsEquivalentTo(["needed:9", "defer"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_retried)]);
    await Assert.That(h.Logger.Entries.Exists(e => e.Message.Contains(ArchiveStatus.SNAPSHOT_IN_RANGE, StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task TheVersionCap_APerspectiveThisHostCannotRun_IsLeftToTheTruncatesOwnRulesAsync() {
    var h = await _cutAsync([new PrefixCutSnapshot("Retired", null, HoldsTheCut: true)]);

    await Assert.That(h.Log).IsEquivalentTo(["needed:9", "truncate", "floor"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("nothing here can ever bring it up to date, so it must not hold a purging cut for good; an archiving one still refuses it");
  }

  [Test]
  public async Task TheVersionCap_APerspectiveBehindWithNoSnapshotInThePrefix_HoldsNothingBackAsync() {
    var h = await _cutAsync([new PrefixCutSnapshot("Orders", null, HoldsTheCut: false)]);

    await Assert.That(h.Log).IsEquivalentTo(["needed:9", "truncate", "floor"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the cut takes nothing of it, as before: a service with snapshots off is still trimmed while it is busy");
  }

  [Test]
  [Arguments(true, false)]
  [Arguments(false, true)]
  public async Task TheVersionCap_ASnapshotThatDoesNotStand_DefersOnlyACutThePrefixHoldsOneForAsync(bool holds, bool cut) {
    var h = await _cutAsync([new PrefixCutSnapshot("Orders", _tip, holds)], stands: false);

    await Assert.That(h.Log.Contains("truncate")).IsEqualTo(cut);
    await Assert.That(h.Log.Contains("defer")).IsEqualTo(!cut);
  }

  [Test]
  [Arguments(SnapshotBootstrapOutcome.Deferred, true, false)]
  [Arguments(SnapshotBootstrapOutcome.Deferred, false, true)]
  [Arguments(SnapshotBootstrapOutcome.Refused, true, false)]
  [Arguments(SnapshotBootstrapOutcome.Refused, false, true)]
  [Arguments(SnapshotBootstrapOutcome.RowMissing, true, true)]
  [Arguments(SnapshotBootstrapOutcome.SnapshotsOff, true, true)]
  public async Task TheVersionCap_ASnapshotNotWritten_DefersTheCutOnlyWhenOneIsStillToComeAsync(SnapshotBootstrapOutcome outcome, bool holds, bool cut) {
    var h = await _cutAsync([new PrefixCutSnapshot("Orders", _tip, holds)], runner: new ReportingRunner(outcome));

    await Assert.That(h.Log.Contains("truncate")).IsEqualTo(cut)
      .Because("a perspective with no row, or with snapshots off, will never have a newer one; the truncate's own rules decide");
    await Assert.That(h.Log.Exists(l => l.StartsWith("keep:", StringComparison.Ordinal))).IsFalse().Because("nothing was written to keep");
  }

  [Test]
  [Arguments(SnapshotBootstrapOutcome.Written, true)]
  [Arguments(SnapshotBootstrapOutcome.Written, false)]
  [Arguments(SnapshotBootstrapOutcome.NotReported, true)]
  [Arguments(SnapshotBootstrapOutcome.NotReported, false)]
  public async Task TheVersionCap_ASnapshotWritten_OrNotSaidToBe_IsKept_AndTheCutWaitsUnlessItStandsAsync(SnapshotBootstrapOutcome outcome, bool stands) {
    var h = await _cutAsync([new PrefixCutSnapshot("Orders", _tip, HoldsTheCut: true)], stands, new ReportingRunner(outcome));

    string[] expected = stands
      ? ["needed:9", $"keep:Orders:{_tip}", "truncate", "floor"]
      : ["needed:9", $"keep:Orders:{_tip}", "defer"];
    await Assert.That(h.Log).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the ledger says whether the snapshot still stands for the stream; the runner only says it wrote one");
  }

  [Test]
  public async Task TheVersionCap_WithNoRunnerRegistry_AsksForNoSnapshot_AndCutsAsync() {
    var log = new List<string>();
    var ledger = new Ledger(log) { Candidates = [_candidate(StreamEndOfLifeTrigger.VersionCap, through: 9)] };
    var services = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(new CutLedger(ledger, log, [new PrefixCutSnapshot("Orders", null, HoldsTheCut: true)]))
      .AddSingleton(Options.Create(_policies()))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions { DestructionRetryBackoffSeconds = BACKOFF_SECONDS }))
      .AddSingleton<IStreamPrefixTruncator>(new Truncator(log))
      .BuildServiceProvider();

    await new StreamDispositionStep(new FakeTimeProvider(_now), new ListLogger()).RunAsync(services, CancellationToken.None);

    await Assert.That(log).IsEquivalentTo(["truncate", "floor"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  // ===== #3355: a run that ended before closed claims were taken =====

  private static async Task<(List<string> Log, Ledger Inner, CutLedger Ledger, Store Store)> _runsAsync(
      IReadOnlyList<StreamPolicyCandidate> picked, IReadOnlyList<UnclosedRun> unclosed, int batch = 25) {
    var log = new List<string>();
    var inner = new Ledger(log) { Candidates = picked };
    var ledger = new CutLedger(inner, log, [], unclosed: unclosed);
    var store = new Store(log);
    var lifecycle = _policies();
    lifecycle.SweepBatchSize = batch;
    lifecycle.EndedRunGrace = TimeSpan.FromDays(3);
    var services = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(ledger)
      .AddSingleton<IArchiveStore>(store)
      .AddSingleton(Options.Create(lifecycle))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions { DestructionRetryBackoffSeconds = BACKOFF_SECONDS }))
      .BuildServiceProvider();
    await new StreamDispositionStep(new FakeTimeProvider(_now), new ListLogger()).RunAsync(services, CancellationToken.None);
    return (log, inner, ledger, store);
  }

  [Test]
  public async Task ARunThatEnded_WithNoClosedClaim_IsEndedAsAPickedStreamIsAsync() {
    var (_, inner, ledger, store) = await _runsAsync([], [new UnclosedRun(_candidate(), UnclosedRunState.Ended)]);

    await Assert.That(store.Written).IsEquivalentTo([ArchiveBatch.WholeStream(_stream)]);
    await Assert.That(inner.ReadinessQueries.SelectMany(q => q)).IsEquivalentTo([_stream]).Because("owed work and holds defer it like any other");
    await Assert.That(ledger.RunsAsked).IsEquivalentTo([(1, _now, TimeSpan.FromDays(3), 25)]);
  }

  [Test]
  [Arguments(UnclosedRunState.Open)]
  [Arguments(UnclosedRunState.WorkPending)]
  public async Task ARunStillOpen_OrWithWorkPending_Stays_AndIsAskedAgainInADayAsync(UnclosedRunState state) {
    var (log, inner, _, store) = await _runsAsync([], [new UnclosedRun(_candidate(), state)]);

    await Assert.That(store.Written).IsEmpty();
    await Assert.That(log).IsEquivalentTo(["defer"]);
    await Assert.That(inner.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddDays(1))])
      .Because("runs that never end must not fill every batch the oldest-first pick takes");
  }

  [Test]
  public async Task TheRunsAskedAbout_FillWhatIsLeftOfTheBatch_AndNoneWhenItIsFullAsync() {
    var second = new StreamPolicyCandidate(new Guid("0192f1a0-0000-7000-8000-0000000000c2"), POLICY_TYPE, StreamEndOfLifeTrigger.IdleTtl, 1, null);

    var (_, _, room, _) = await _runsAsync([_candidate()], [], batch: 2);
    var (_, _, full, _) = await _runsAsync([_candidate(), second], [new UnclosedRun(_candidate(), UnclosedRunState.Ended)], batch: 2);

    await Assert.That(room.RunsAsked.Select(a => a.Limit)).IsEquivalentTo([1]);
    await Assert.That(full.RunsAsked).IsEmpty().Because("one cycle takes at most one batch");
  }

  [Test]
  public async Task ALedgerThatSaysNothingOfSnapshotsOrRuns_NeedsNone_FindsNone_AndLetsATakenOneStandAsync() {
    IStreamDispositionLedger ledger = new Ledger([]);

    await using (var kept = ledger.KeepConnectionOpen()) {
      await Assert.That(kept).IsNotNull().Because("a ledger that keeps no connection still has something to dispose");
    }
    await Assert.That(await ledger.GetUnclosedRunsAsync([], _now, TimeSpan.FromDays(7), 10)).IsEmpty();

    await Assert.That(await ledger.GetPrefixCutSnapshotsAsync(_stream, 9)).IsEmpty();
    await Assert.That(await ledger.KeepPrefixCutSnapshotAsync(_stream, "Orders", _tip)).IsTrue();
  }

  [Test]
  public async Task APickedStreamThatFails_IsLoggedAndDeferred_AndTheNextPickStillRunsAsync() {
    var second = new Guid("0192f1a0-0000-7000-8000-0000000000c2");
    var h = _harness(lifecycle: _policies(), due: [],
      candidates: [_candidate(), new StreamPolicyCandidate(second, POLICY_TYPE, StreamEndOfLifeTrigger.VersionCap, 20, 10)],
      hookFor: log => new Hook(log), runner: new Runner([], new InvalidOperationException("snapshot store down")),
      truncatorFor: log => new Truncator(log));

    await h.RunAsync();

    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(h.Ledger.Floors).IsEquivalentTo([(second, 10L)]).Because("one broken stream never holds back the sweep");
    await Assert.That(h.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains(_stream.ToString(), StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task ASealedStreamsDisposition_IsItsTypesAction_AndArchiveForATypeWithNoneAsync() {
    Hook? typed = null;
    Hook? untyped = null;
    var lifecycle = _policies(StreamLifecycleAction.Purge, enabled: false);
    var purged = _harness(lifecycle: lifecycle, due: [new DueStreamDisposition(_stream, StreamDispositionReadiness.Ready, POLICY_TYPE)],
      hookFor: log => typed = new Hook(log));
    var archived = _harness(lifecycle: lifecycle, due: [new DueStreamDisposition(_stream, StreamDispositionReadiness.Ready, "Shop.Cart")],
      hookFor: log => untyped = new Hook(log));

    await purged.RunAsync();
    await archived.RunAsync();

    await Assert.That(typed!.Seen!.DeclaredDefault).IsEqualTo(Disposition.Delete)
      .Because("finalized plus grace is one of the type's triggers, so it runs the type's action, with or without Enabled");
    await Assert.That(purged.Purger.Requests).Count().IsEqualTo(1);
    await Assert.That(untyped!.Seen!.DeclaredDefault).IsEqualTo(Disposition.Archive);
    await Assert.That(archived.Store.Written).Count().IsEqualTo(1);
  }

  // ===== #1741 (WS-3 S12): closing the books by policy =====

  public sealed record ProbeClosed([property: StreamId] Guid LedgerId = default) : IEvent;

  public sealed record ProbeOpened : OpeningBalance;

  private sealed class ClosingHandler(bool prepares = true) : IBookClosingHandler {
    public List<BookClosingContext> Asked { get; } = [];

    public ValueTask<BooksToClose?> PrepareAsync(BookClosingContext context, CancellationToken cancellationToken = default) {
      Asked.Add(context);
      return ValueTask.FromResult(prepares ? BooksToClose.Of(new ProbeClosed(), new ProbeOpened()) : null);
    }
  }

  private sealed class Closer(BookCloseStatus status = BookCloseStatus.Closed) : IBookCloser {
    public List<(Guid Stream, Type Closing, Type Opening)> Calls { get; } = [];

    public Task<BookCloseResult> CloseBooksAsync<TClosing, TOpening>(
        Guid streamId, TClosing closingSummary, TOpening openingBalance, CancellationToken cancellationToken = default)
        where TClosing : IEvent
        where TOpening : OpeningBalance {
      Calls.Add((streamId, typeof(TClosing), typeof(TOpening)));
      return Task.FromResult(new BookCloseResult(status, status == BookCloseStatus.Closed ? Guid.Empty : null));
    }
  }

  [Test]
  [Arguments(StreamEndOfLifeTrigger.IdleTtl, DestructionReason.IdleTtlElapsed)]
  [Arguments(StreamEndOfLifeTrigger.VersionCap, DestructionReason.VersionCapExceeded)]
  public async Task CloseBooks_AsksTheHandlerForTheEvents_ThenTheCloserClosesTheBooks_WithNoHookNoGateAndNoTruncateAsync(
      StreamEndOfLifeTrigger trigger, DestructionReason reason) {
    var handler = new ClosingHandler();
    var closer = new Closer();
    Truncator? truncator = null;
    var h = _harness(lifecycle: _policies(StreamLifecycleAction.CloseBooks), due: [],
      candidates: [_candidate(trigger, through: trigger == StreamEndOfLifeTrigger.VersionCap ? 9 : null)],
      hookFor: log => new Hook(log), truncatorFor: log => truncator = new Truncator(log), closingHandler: handler, closer: closer);

    await h.RunAsync();

    await Assert.That(handler.Asked).IsEquivalentTo([new BookClosingContext(_stream, POLICY_TYPE, reason, 12)])
      .Because("the handler is told the stream, its type, which trigger picked it and the version it was picked at");
    await Assert.That(closer.Calls.Select(c => (c.Stream, c.Closing.Name, c.Opening.Name)))
      .IsEquivalentTo([(_stream, nameof(ProbeClosed), nameof(ProbeOpened))]);
    await Assert.That(h.Log).DoesNotContain("before")
      .Because("closing the books destroys nothing: the predecessor is sealed whole, and its own disposition runs the gates and the hook later");
    await Assert.That(truncator!.Calls).IsEmpty().Because("a version cap whose action closes the books closes them instead of cutting the prefix");
    await Assert.That(h.Ledger.ReadinessQueries).Count().IsEqualTo(1)
      .Because("#2808: the stream is asked in the one readiness read the cycle makes, for whether it waits for a replay");
    await Assert.That(h.Ledger.Moved).IsEmpty();
  }

  [Test]
  public async Task CloseBooks_WhileTheStreamAwaitsItsReplay_DoesNotAskTheHandler_DefersIt_AndAsksItOnceTheWaitClearsAsync() {
    var handler = new ClosingHandler();
    var closer = new Closer();
    var h = _harness(lifecycle: _policies(StreamLifecycleAction.CloseBooks), due: [], candidates: [_candidate()],
      candidateReadiness: StreamDispositionReadiness.AwaitingReplay, closingHandler: handler, closer: closer);

    await h.RunAsync();
    var askedWhileWaiting = handler.Asked.Count;
    var deferredWhileWaiting = h.Ledger.Moved.ToList();
    h.Ledger.CandidateReadiness = StreamDispositionReadiness.Ready;
    await h.RunAsync();

    await Assert.That(askedWhileWaiting).IsEqualTo(0)
      .Because("the handler is application code; asking it for books the closer would refuse is cost and side effects for nothing (#2808)");
    await Assert.That(deferredWhileWaiting).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))])
      .Because("the stream is offered again after the backoff, not asked every cycle");
    await Assert.That(h.Logger.Entries.Count(e => e.Message.Contains(nameof(StreamDispositionReadiness.AwaitingReplay), StringComparison.Ordinal)))
      .IsEqualTo(1);
    await Assert.That(handler.Asked).Count().IsEqualTo(1).Because("once nothing waits, the books close as before");
    await Assert.That(closer.Calls).Count().IsEqualTo(1);
  }

  [Test]
  public async Task CloseBooks_OfAStreamAPerspectiveOwesOrAHoldCovers_StillClosesThem_SinceClosingDestroysNothingAsync() {
    var handler = new ClosingHandler();
    var closer = new Closer();
    var h = _harness(lifecycle: _policies(StreamLifecycleAction.CloseBooks), due: [], candidates: [_candidate()],
      candidateReadiness: StreamDispositionReadiness.Blocked, closingHandler: handler, closer: closer);

    await h.RunAsync();

    await Assert.That(closer.Calls).Count().IsEqualTo(1)
      .Because("only the replay wait stops a close: the destruction gates guard the predecessor's own later disposition");
  }

  [Test]
  public async Task CloseBooks_AHandlerThatReturnsNothing_DefersTheStream_AndNothingIsClosedAsync() {
    var closer = new Closer();
    var h = _harness(lifecycle: _policies(StreamLifecycleAction.CloseBooks), due: [], candidates: [_candidate()],
      closingHandler: new ClosingHandler(prepares: false), closer: closer);

    await h.RunAsync();

    await Assert.That(closer.Calls).IsEmpty();
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))])
      .Because("a handler that is not ready leaves the stream open, offered again after the backoff");
  }

  [Test]
  public async Task CloseBooks_NoHandlerOrNoCloser_DefersAndLogs_AndARefusedClose_IsLoggedAndLeftForTheNextCycleAsync() {
    var noHandler = _harness(lifecycle: _policies(StreamLifecycleAction.CloseBooks), due: [], candidates: [_candidate()], closer: new Closer());
    var noCloser = _harness(lifecycle: _policies(StreamLifecycleAction.CloseBooks), due: [], candidates: [_candidate()],
      closingHandler: new ClosingHandler());
    var changed = _harness(lifecycle: _policies(StreamLifecycleAction.CloseBooks), due: [], candidates: [_candidate()],
      closingHandler: new ClosingHandler(), closer: new Closer(BookCloseStatus.StreamChanged));

    await noHandler.RunAsync();
    await noCloser.RunAsync();
    await changed.RunAsync();

    await Assert.That(noHandler.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(noHandler.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains(nameof(IBookClosingHandler), StringComparison.Ordinal))).IsTrue();
    await Assert.That(noCloser.Ledger.Moved).IsEquivalentTo([(_stream, (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS))]);
    await Assert.That(noCloser.Logger.Entries.Exists(e => e.Level == LogLevel.Warning && e.Message.Contains(nameof(IBookCloser), StringComparison.Ordinal))).IsTrue();
    await Assert.That(changed.Ledger.Moved).IsEmpty()
      .Because("a stream appended to while its books were closing is picked again only if a trigger still holds next cycle");
    await Assert.That(changed.Logger.Entries.Exists(e => e.Message.Contains(nameof(BookCloseStatus.StreamChanged), StringComparison.Ordinal))).IsTrue();
  }

  // ===== What the step did and what still waits (#3378) =====

  private const string METERS = "whizbang.maintenance.stream_disposition.";

  private static MaintenanceMetrics _meters() =>
    new(new WhizbangMetrics(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));

  // A passive counter that counted nothing reports one zero with no tags; only what was counted is read here.
  private static List<string> _read(MaintenanceMetrics metrics, string name, string tag) =>
    [.. ProbeMeterReader.ReadSeries(metrics.RowsAffected.Meter, METERS + name).Where(s => s.Tags.ContainsKey(tag)).Select(s => $"{s.Tags[tag]}|{s.Tags["trigger"]}|{s.Value}")];

  [Test]
  public async Task EachDisposition_CountsItsStreamAndEvents_ByOutcomeAndTriggerAsync() {
    async Task<(List<string> Streams, List<string> Events)> CountedAsync(StreamLifecycleAction action, StreamPolicyCandidate? candidate, bool compactor = false) {
      var metrics = _meters();
      var h = _harness(lifecycle: _policies(action), due: candidate is null ? null : [], candidates: candidate is null ? [] : [candidate], withCompactor: compactor,
        truncatorFor: log => new Truncator(log), configure: s => s.AddSingleton(metrics));
      await h.RunAsync();
      return (_read(metrics, "streams", "outcome"), _read(metrics, "events", "outcome"));
    }

    var sealedStream = await CountedAsync(StreamLifecycleAction.Archive, null);
    var purged = await CountedAsync(StreamLifecycleAction.Purge, _candidate(StreamEndOfLifeTrigger.MaxAge));
    var compacted = await CountedAsync(StreamLifecycleAction.Compact, _candidate(StreamEndOfLifeTrigger.TenantByteCap), compactor: true);
    var truncated = await CountedAsync(StreamLifecycleAction.Archive, _candidate(StreamEndOfLifeTrigger.VersionCap, through: 5));

    await Assert.That(sealedStream.Streams).IsEquivalentTo(["archived|FinalizeGrace|1"]);
    await Assert.That(sealedStream.Events).IsEquivalentTo(["archived|FinalizeGrace|1"]);
    await Assert.That(purged.Streams).IsEquivalentTo(["purged|MaxAge|1"]);
    await Assert.That(purged.Events).IsEquivalentTo(["purged|MaxAge|4"]);
    await Assert.That(compacted.Streams).IsEquivalentTo(["compacted|TenantByteCap|1"]);
    await Assert.That(compacted.Events).IsEquivalentTo(["compacted|TenantByteCap|4"]);
    await Assert.That(truncated.Streams).IsEquivalentTo(["truncated|VersionCap|1"]).Because("a cut leaves the stream, whatever became of the prefix");
    await Assert.That(truncated.Events).IsEquivalentTo(["truncated|VersionCap|3"]);
  }

  [Test]
  public async Task AStreamPutOff_IsCountedByItsReasonAsync() {
    async Task<List<string>> PutOffAsync(StreamDispositionReadiness readiness = StreamDispositionReadiness.Ready, DestructionResult? decision = null,
        string storeStatus = ArchiveStatus.ARCHIVED, IPerspectiveRunner? runner = null) {
      var metrics = _meters();
      var h = _harness(readiness, hookFor: log => new Hook(log, decision), storeStatus: storeStatus, runner: runner, configure: s => s.AddSingleton(metrics));
      await h.RunAsync();
      await Assert.That(_read(metrics, "streams", "outcome")).IsEmpty();
      return _read(metrics, "put_off", "reason");
    }

    await Assert.That(await PutOffAsync(StreamDispositionReadiness.Blocked)).IsEquivalentTo(["blocked|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(StreamDispositionReadiness.Held)).IsEquivalentTo(["held|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(StreamDispositionReadiness.AwaitingReplay)).IsEquivalentTo(["awaiting_replay|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(decision: DestructionResult.Canceled)).IsEquivalentTo(["hook_canceled|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(decision: DestructionResult.Defer(_now.AddDays(3)))).IsEquivalentTo(["hook_deferred|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(decision: DestructionResult.Proceed(Disposition.CryptoShred))).IsEquivalentTo(["keys_live|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(decision: DestructionResult.Proceed(Disposition.Compact))).IsEquivalentTo(["unavailable|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(storeStatus: ArchiveStatus.AWAITING_SEAL)).IsEquivalentTo(["awaiting_seal|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(storeStatus: ArchiveStatus.NOTHING_TO_ARCHIVE)).IsEquivalentTo(["nothing_to_archive|FinalizeGrace|1"]);
    await Assert.That(await PutOffAsync(runner: new Runner([], new InvalidOperationException("snapshot store down")))).IsEquivalentTo(["failed|FinalizeGrace|1"]);
  }

  [Test]
  public async Task APickedStreamPutOff_IsCountedByItsReason_AndItsTriggerAsync() {
    async Task<List<string>> PutOffAsync(StreamLifecycleAction action, StreamPolicyCandidate candidate, bool sealSucceeds = true,
        Func<List<string>, IStreamPrefixTruncator>? truncatorFor = null, IBookClosingHandler? handler = null, IBookCloser? closer = null,
        StreamDispositionReadiness readiness = StreamDispositionReadiness.Ready) {
      var metrics = _meters();
      var h = _harness(lifecycle: _policies(action), due: [], candidates: [candidate], candidateReadiness: readiness, sealSucceeds: sealSucceeds,
        truncatorFor: truncatorFor, closingHandler: handler, closer: closer, configure: s => s.AddSingleton(metrics));
      await h.RunAsync();
      return _read(metrics, "put_off", "reason");
    }
    var idle = _candidate();
    var capped = _candidate(StreamEndOfLifeTrigger.VersionCap, through: 5);

    await Assert.That(await PutOffAsync(StreamLifecycleAction.Purge, idle, sealSucceeds: false)).IsEquivalentTo(["appended_since|IdleTtl|1"]);
    await Assert.That(await PutOffAsync(StreamLifecycleAction.Archive, capped)).IsEquivalentTo(["unavailable|VersionCap|1"]);
    await Assert.That(await PutOffAsync(StreamLifecycleAction.Archive, capped, truncatorFor: log => new Truncator(log, "no_carry_forward")))
      .IsEquivalentTo(["no_carry_forward|VersionCap|1"]);
    await Assert.That(await PutOffAsync(StreamLifecycleAction.CloseBooks, idle)).IsEquivalentTo(["unavailable|IdleTtl|1"]);
    await Assert.That(await PutOffAsync(StreamLifecycleAction.CloseBooks, idle, handler: new ClosingHandler(), closer: new Closer(), readiness: StreamDispositionReadiness.AwaitingReplay))
      .IsEquivalentTo(["awaiting_replay|IdleTtl|1"]);
    await Assert.That(await PutOffAsync(StreamLifecycleAction.CloseBooks, idle, handler: new ClosingHandler(prepares: false), closer: new Closer()))
      .IsEquivalentTo(["books_not_prepared|IdleTtl|1"]);
    await Assert.That(await PutOffAsync(StreamLifecycleAction.CloseBooks, idle, handler: new ClosingHandler(), closer: new Closer(BookCloseStatus.StreamChanged)))
      .IsEquivalentTo(["books_not_closed|IdleTtl|1"]);
    await Assert.That(await PutOffAsync(StreamLifecycleAction.CloseBooks, idle, handler: new ClosingHandler(), closer: new Closer())).IsEmpty()
      .Because("closed books are neither put off nor disposed of: the sealed stream's own disposition comes later");
  }

  [Test]
  public async Task ACutThatWaitsForASnapshot_AndARunThatStays_AreCountedAsPutOffAsync() {
    async Task<List<string>> PutOffAsync(StreamPolicyCandidate? candidate, IReadOnlyList<PrefixCutSnapshot> needed, IReadOnlyList<UnclosedRun> unclosed) {
      var metrics = _meters();
      var h = _harness(lifecycle: _policies(), due: [], candidates: candidate is null ? [] : [candidate], truncatorFor: log => new Truncator(log), configure: s => {
        s.AddSingleton(metrics);
        var inner = (IStreamDispositionLedger)s.Single(d => d.ServiceType == typeof(IStreamDispositionLedger)).ImplementationInstance!;
        s.AddSingleton<IStreamDispositionLedger>(new CutLedger(inner, [], needed, unclosed: unclosed));
      });
      await h.RunAsync();
      return _read(metrics, "put_off", "reason");
    }

    await Assert.That(await PutOffAsync(_candidate(StreamEndOfLifeTrigger.VersionCap, through: 5), [new PrefixCutSnapshot("Orders", null, HoldsTheCut: true)], []))
      .IsEquivalentTo(["snapshot_in_range|VersionCap|1"]);
    await Assert.That(await PutOffAsync(null, [], [new UnclosedRun(_candidate(), UnclosedRunState.Open)])).IsEquivalentTo(["run_open|IdleTtl|1"]);
    await Assert.That(await PutOffAsync(null, [], [new UnclosedRun(_candidate(), UnclosedRunState.WorkPending)])).IsEquivalentTo(["run_work_pending|IdleTtl|1"]);
  }

  [Test]
  public async Task AfterItsStreams_TheStepCountsWhatStillWaits_AndWithdrawsTheCountThatFailedAsync() {
    var metrics = _meters();
    var h = _harness(lifecycle: _policies(), configure: s => s.AddSingleton(metrics));
    h.Ledger.Backlog = new StreamDispositionBacklog(new PendingRows(340_000, false), _now.AddDays(-30));
    var without = _harness(lifecycle: _policies(enabled: false), configure: s => s.AddSingleton(_meters()));

    await h.RunAsync();
    await without.RunAsync();
    var waiting = ProbeMeterReader.ReadSeries(metrics.RowsAffected.Meter, METERS + "waiting").Single().Value;
    var oldest = ProbeMeterReader.ReadDoubleSeries(metrics.RowsAffected.Meter, METERS + "oldest_waiting_age_seconds").Single().Value;
    h.Ledger.BacklogFailure = new InvalidOperationException("statement timeout");
    await h.RunAsync();

    await Assert.That(waiting).IsEqualTo(340_000L);
    await Assert.That(oldest).IsEqualTo(TimeSpan.FromDays(30).TotalSeconds);
    await Assert.That(h.Ledger.BacklogQueries[0]).IsEqualTo((1, _now, 100_000));
    await Assert.That(without.Ledger.BacklogQueries.Single().Policies).IsEqualTo(0).Because("policies that are off make no stream wait; a finished grace does");
    await Assert.That(ProbeMeterReader.ReadSeries(metrics.RowsAffected.Meter, METERS + "waiting")).IsEmpty()
      .Because("a frozen count reads as cleanup that stopped");
    await Assert.That(h.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("still wait", StringComparison.Ordinal))).IsEqualTo(1);
    h.Ledger.BacklogFailure = new OperationCanceledException();
    await Assert.That(h.RunAsync).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task WithNoMeters_NothingIsCountedAsync() {
    var h = _harness();

    await h.RunAsync();

    await Assert.That(h.Ledger.BacklogQueries).IsEmpty().Because("a count nobody reads is a query for nothing");
    await Assert.That(h.Store.Written).Count().IsEqualTo(1);
    await Assert.That(await ((IStreamDispositionLedger)new CutLedger(h.Ledger, [], [])).GetBacklogAsync([], _now, 10)).IsNull();
  }

  [Test]
  public async Task ARunOfTheStep_RecordsHowLongItTook_AFailedOneTooAsync() {
    var metrics = _meters();
    using var recorded = new MetricAssertionHelper(metrics.RowsAffected.Meter);
    var clock = new FakeTimeProvider(_now);
    var h = _harness(hookFor: log => new Hook(log, throws: new OperationCanceledException()), configure: s => s.AddSingleton(metrics));
    var slow = _harness(configure: s => {
      s.AddSingleton(metrics);
      s.AddSingleton<IDestructionHook>(new ClockMovingHook(clock, TimeSpan.FromMilliseconds(250)));
    });

    await new StreamDispositionStep(clock, slow.Logger).RunAsync(slow.Services, CancellationToken.None);
    await Assert.That(() => new StreamDispositionStep(clock, h.Logger).RunAsync(h.Services, CancellationToken.None)).Throws<OperationCanceledException>();

    await Assert.That(recorded.GetByName(METERS + "duration").Select(m => m.Value)).IsEquivalentTo([250d, 0d]);
  }

  private sealed class ClockMovingHook(FakeTimeProvider clock, TimeSpan by) : IDestructionHook {
    public ValueTask<DestructionResult> OnBeforeDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) {
      clock.Advance(by);
      return ValueTask.FromResult(DestructionResult.Proceed());
    }

    public ValueTask OnAfterDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }
}
