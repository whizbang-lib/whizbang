// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Observability;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// The acquisition hook (#966, requirement 7): the holder loop keeps or wins each role that has
/// duty work, and runs the owed work when it holds it. Its passes renew the lease, so a stuck pass
/// is a lapsed role; completion is fenced, so a holder that lost the role cannot mark work done.
/// Every test drives the pass directly or through deterministic wake signals: nothing sleeps.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Startup/DutyHolderWorker.cs</code-under-test>
[Category("Startup")]
public class DutyHolderWorkerTests {
  private const string ROLE = StartupDuties.MAINTAINER;

  private sealed class Grant(long epoch = 1) : IDutyGrant {
    public Queue<bool> Verifications { get; } = new();
    public bool Disposed { get; private set; }
    public string Duty => ROLE;
    public DateTimeOffset AcquiredAt => DateTimeOffset.UnixEpoch;
    public long? Epoch => epoch;
    public bool DrainRequested { get; set; }
    public Guid? PreviousHolderInstanceId { get; init; }
    public CancellationTokenSource Lost { get; } = new();
    public CancellationToken LostToken => Lost.Token;
    public Task<bool> VerifyStillHeldAsync(CancellationToken cancellationToken) =>
      Task.FromResult(!Disposed && (Verifications.Count == 0 || Verifications.Dequeue()));
    public ValueTask DisposeAsync() {
      Disposed = true;
      return ValueTask.CompletedTask;
    }
  }

  private sealed class Elector : IDutyElector {
    public Queue<Func<DutyAttempt>> Answers { get; } = new();
    public int Attempts { get; private set; }
    public TaskCompletionSource<int> Attempted { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The vote's answer reaches the worker only once this completes, so a test can hold the worker
    /// between "an attempt was made" and "the grant was processed" for as long as it likes.
    /// </summary>
    public Task Proceed { get; set; } = Task.CompletedTask;

    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) {
      Attempts++;
      var answer = Answers.Count > 0 ? Answers.Dequeue() : () => DutyAttempt.Lost(DutyRefusal.Contended, "held elsewhere");
      Task<DutyAttempt> attempt;
      try {
        attempt = _afterAsync(Proceed, answer());
      } finally {
        Attempted.TrySetResult(Attempts);
      }
      return attempt;
    }

    private static async Task<DutyAttempt> _afterAsync(Task proceed, DutyAttempt attempt) {
      await proceed;
      return attempt;
    }
  }

  private sealed class Store : IPendingDutyWorkStore {
    public List<PendingDutyWork> Owed { get; } = [];
    public List<string> Owes { get; } = [];
    public List<string> Completed { get; } = [];
    public List<(string Key, string Error)> Failures { get; } = [];
    public Func<PendingDutyWork, DutyWorkCompletion> Completion { get; set; } = _ => DutyWorkCompletion.Completed;
    public bool FailureRecorded { get; set; } = true;
    public Func<Exception>? ListThrows { get; set; }
    public Func<Exception>? RecordThrows { get; set; }

    public Task OweAsync(string role, string workKey, CancellationToken cancellationToken) {
      Owes.Add(workKey);
      return Task.CompletedTask;
    }
    public Task<IReadOnlyList<PendingDutyWork>> ListOwedAsync(string role, CancellationToken cancellationToken) =>
      ListThrows is { } ex ? Task.FromException<IReadOnlyList<PendingDutyWork>>(ex()) : Task.FromResult<IReadOnlyList<PendingDutyWork>>([.. Owed]);
    public Task<DutyWorkCompletion> CompleteAsync(PendingDutyWork work, IDutyGrant grant, CancellationToken cancellationToken) {
      if (RecordThrows is { } ex) {
        return Task.FromException<DutyWorkCompletion>(ex());
      }
      Completed.Add(work.WorkKey);
      return Task.FromResult(Completion(work));
    }
    public Task<bool> RecordFailureAsync(PendingDutyWork work, IDutyGrant grant, string failure, CancellationToken cancellationToken) {
      if (RecordThrows is { } ex) {
        return Task.FromException<bool>(ex());
      }
      Failures.Add((work.WorkKey, failure));
      return Task.FromResult(FailureRecorded);
    }
  }

  private sealed class Handler(string key, Func<CancellationToken, ValueTask<DutyWorkResult>> run, string role = ROLE) : IDutyWorkHandler {
    public int Runs { get; private set; }
    public string Role => role;
    public string WorkKey => key;
    public ValueTask<DutyWorkResult> RunAsync(IDutyGrant grant, CancellationToken cancellationToken) {
      Runs++;
      return run(cancellationToken);
    }
  }

  /// <summary>The signal bus over the in-memory transport: a publish reaches every subscriber before it returns.</summary>
  private sealed class Notify {
    public SignalBus Bus { get; } = new([new InMemorySignalTransport()], []);
    public Notify() => Bus.StartAsync().GetAwaiter().GetResult();
    public void Release(string role) => Bus.PublishAsync(new RoleReleasedSignal(role)).AsTask().GetAwaiter().GetResult();
  }

  private static PendingDutyWork _owed(string key, bool due = true) =>
    new(ROLE, key, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0, null, due);

  private static Handler _done(string key) => new(key, _ => ValueTask.FromResult(DutyWorkResult.Done()));

  private static DutyHolderWorker _worker(Elector elector, Store store, IEnumerable<IDutyWorkHandler> handlers,
      Notify? notify = null, RoleAssignmentMetrics? metrics = null, TimeProvider? time = null,
      IEnumerable<IDutyAcquisitionHandler>? acquisitionHandlers = null, ILogger<DutyHolderWorker>? logger = null) =>
    new(elector, store, handlers, acquisitionHandlers ?? [], Options.Create(new RoleAssignmentOptions()),
      logger ?? NullLogger<DutyHolderWorker>.Instance, notify?.Bus, metrics, time);

  private sealed class OnAcquired(Func<IDutyGrant, CancellationToken, ValueTask>? run = null, string role = ROLE) : IDutyAcquisitionHandler {
    public List<IDutyGrant> Acquisitions { get; } = [];
    public string Role => role;
    public ValueTask OnAcquiredAsync(IDutyGrant grant, CancellationToken cancellationToken) {
      Acquisitions.Add(grant);
      return run?.Invoke(grant, cancellationToken) ?? ValueTask.CompletedTask;
    }
  }

  [Test]
  public async Task WinningTheRole_RunsTheAcquisitionHandlerOnce_WithTheGrantThatWonItAsync() {
    // #1351: work that belongs to acquiring a duty (the maintainer's vacuum) runs on the pass that wins
    // the role, and not again on the passes that merely keep it.
    var previous = Guid.CreateVersion7();
    var grant = new Grant { PreviousHolderInstanceId = previous };
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var onAcquired = new OnAcquired();
    var worker = _worker(elector, new Store(), [], acquisitionHandlers: [onAcquired]);

    await worker.RunOnceAsync(CancellationToken.None);
    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(onAcquired.Acquisitions.Count).IsEqualTo(1).Because("keeping a role is not acquiring it");
    await Assert.That(onAcquired.Acquisitions[0]).IsSameReferenceAs(grant);
    await Assert.That(onAcquired.Acquisitions[0].PreviousHolderInstanceId).IsEqualTo(previous);
  }

  [Test]
  public async Task AnAcquisitionHandlerAlone_MakesTheWorkerHoldItsRoleAsync() {
    // No owed-work handler for the role: the acquisition handler is reason enough to vote for it.
    var worker = _worker(new Elector(), new Store(), [], acquisitionHandlers: [new OnAcquired()]);

    await Assert.That(worker.Roles).IsEquivalentTo([ROLE]);
  }

  [Test]
  public async Task AnAcquisitionHandler_ForARoleNotManaged_IsIgnoredAsync() {
    var worker = _worker(new Elector(), new Store(), [], acquisitionHandlers: [new OnAcquired(role: "not-a-managed-role")]);

    await Assert.That(worker.Roles).IsEmpty();
  }

  [Test]
  public async Task LosingAndWinningTheRoleBack_RunsTheAcquisitionHandlerAgainAsync() {
    var first = new Grant();
    first.Verifications.Enqueue(false);   // the keep step finds the role gone
    var second = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(first));
    elector.Answers.Enqueue(() => DutyAttempt.Granted(second));
    var onAcquired = new OnAcquired();
    var worker = _worker(elector, new Store(), [], acquisitionHandlers: [onAcquired]);

    await worker.RunOnceAsync(CancellationToken.None);
    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(onAcquired.Acquisitions).IsEquivalentTo(new IDutyGrant[] { first, second });
  }

  [Test]
  public async Task AFailingAcquisitionHandler_IsLogged_AndTheRoleAndItsOwedWorkCarryOnAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store();
    store.Owed.Add(_owed("Rewrite"));
    var rewrite = _done("Rewrite");
    var failing = new OnAcquired((_, _) => throw new InvalidOperationException("vacuum refused"));
    var logger = new FakeLogger<DutyHolderWorker>();
    var worker = _worker(elector, store, [rewrite], acquisitionHandlers: [failing], logger: logger);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(worker.Holds(ROLE)).IsTrue().Because("a failed acquisition step does not give the role up");
    await Assert.That(rewrite.Runs).IsEqualTo(1).Because("owed work still runs after a failed acquisition step");
    var record = logger.Collector.GetSnapshot().Single(r => r.Level == LogLevel.Warning);
    await Assert.That(record.Message).Contains(ROLE);
    await Assert.That(record.Message).Contains(nameof(OnAcquired));
    await Assert.That(record.Exception).IsTypeOf<InvalidOperationException>();
  }

  [Test]
  public async Task ACanceledAcquisitionHandler_PropagatesTheCancellationAsync() {
    using var cts = new CancellationTokenSource();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var canceling = new OnAcquired((_, ct) => {
      cts.Cancel();
      ct.ThrowIfCancellationRequested();
      return ValueTask.CompletedTask;
    });
    var worker = _worker(elector, new Store(), [], acquisitionHandlers: [canceling]);

    await Assert.That(async () => await worker.RunOnceAsync(cts.Token)).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task Roles_AreTheManagedRolesThatHaveHandlers_AndTheFirstHandlerForAKeyWinsAsync() {
    var first = _done("Rewrite");
    var second = _done("Rewrite");
    var worker = _worker(new Elector(), new Store(),
      [first, second, new Handler("Migrate", _ => ValueTask.FromResult(DutyWorkResult.Done()), StartupDuties.MIGRATOR)]);

    await Assert.That(worker.Roles).IsEquivalentTo([ROLE])
      .Because("the migrator is held for one migration at a time, never by the standing holder loop, so its handler is ignored");

    var elector = new Elector();
    var grant = new Grant();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var store = new Store();
    store.Owed.Add(_owed("Rewrite"));
    await _worker(elector, store, [first, second]).RunOnceAsync(CancellationToken.None);
    await Assert.That(first.Runs).IsEqualTo(1);
    await Assert.That(second.Runs).IsEqualTo(0);
  }

  [Test]
  public async Task Pass_WhileAnotherInstanceHolds_RunsNothingAsync() {
    var handler = _done("Rewrite");
    var store = new Store();
    store.Owed.Add(_owed("Rewrite"));
    var worker = _worker(new Elector(), store, [handler]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(worker.Holds(ROLE)).IsFalse();
    await Assert.That(handler.Runs).IsEqualTo(0).Because("only the holder runs owed duty work");
  }

  [Test]
  public async Task BecomingTheHolder_RunsTheDueOwedWorkItHasHandlersFor_AndCompletesItAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new RoleAssignmentMetrics(new WhizbangMetrics(factory));
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store();
    store.Owed.AddRange([_owed("Rewrite"), _owed("BackingOff", due: false), _owed("FromANewerVersion")]);
    var rewrite = _done("Rewrite");
    var backingOff = _done("BackingOff");
    var worker = _worker(elector, store, [rewrite, backingOff], metrics: metrics);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(worker.Holds(ROLE)).IsTrue();
    await Assert.That(store.Completed).IsEquivalentTo(["Rewrite"]);
    await Assert.That(backingOff.Runs).IsEqualTo(0).Because("a failed attempt backs off before the holder retries it");
    var runs = ProbeMeterReader.ReadSeries(factory.CreatedMeters[0], "whizbang.roles.work_runs").Single(r => r.Tags.Count > 0);
    await Assert.That(runs.Tags[RoleAssignmentMetrics.OUTCOME_TAG]).IsEqualTo(RoleAssignmentMetrics.OUTCOME_COMPLETED);
  }

  [Test]
  public async Task LaterPasses_KeepTheRoleByVerifying_WithoutVotingAgainAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var worker = _worker(elector, new Store(), [_done("Rewrite")]);

    await worker.RunOnceAsync(CancellationToken.None);
    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(elector.Attempts).IsEqualTo(1).Because("the pass verifies, which renews the lease from this loop");
  }

  [Test]
  public async Task AGrantThatNoLongerVerifies_IsDropped_AndThePassVotesAgainAsync() {
    var lost = new Grant();
    lost.Verifications.Enqueue(false);
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(lost));
    var worker = _worker(elector, new Store(), [_done("Rewrite")]);
    await worker.RunOnceAsync(CancellationToken.None);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(lost.Disposed).IsTrue();
    await Assert.That(elector.Attempts).IsEqualTo(2);
    await Assert.That(worker.Holds(ROLE)).IsFalse();
  }

  [Test]
  public async Task AVoteThatThrows_IsRetriedOnTheNextPassAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => throw new InvalidOperationException("database unreachable"));
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var worker = _worker(elector, new Store(), [_done("Rewrite")]);

    await worker.RunOnceAsync(CancellationToken.None);
    await Assert.That(worker.Holds(ROLE)).IsFalse();
    await worker.RunOnceAsync(CancellationToken.None);
    await Assert.That(worker.Holds(ROLE)).IsTrue();
  }

  [Test]
  public async Task AListThatThrows_RunsNothing_AndKeepsTheRoleAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var handler = _done("Rewrite");
    var worker = _worker(elector, new Store { ListThrows = () => new InvalidOperationException("down") }, [handler]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(handler.Runs).IsEqualTo(0);
    await Assert.That(worker.Holds(ROLE)).IsTrue();
  }

  [Test]
  public async Task WorkThatIsNotDone_OrThrows_StaysOwed_WithItsFailureRecordedAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store();
    store.Owed.AddRange([_owed("Failing"), _owed("Throwing"), _owed("Silent"), _owed("Later")]);
    var later = _done("Later");
    var worker = _worker(elector, store, [
      new Handler("Failing", _ => ValueTask.FromResult(DutyWorkResult.NotDone("table locked"))),
      new Handler("Throwing", _ => throw new InvalidOperationException("boom")),
      new Handler("Silent", _ => ValueTask.FromResult(new DutyWorkResult(DutyWorkStatus.NotDone))),
      later]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(store.Failures).IsEquivalentTo([
      ("Failing", "table locked"), ("Throwing", "InvalidOperationException: boom"), ("Silent", "not done")]);
    await Assert.That(later.Runs).IsEqualTo(1).Because("one piece of work failing does not hold up the rest");
  }

  [Test]
  public async Task DeferredWork_IsNeitherCompletedNorFailedAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store();
    store.Owed.Add(_owed("Rewrite"));
    var worker = _worker(elector, store, [new Handler("Rewrite", _ => ValueTask.FromResult(DutyWorkResult.Deferred("starting")))]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(store.Completed).IsEmpty();
    await Assert.That(store.Failures).IsEmpty();
  }

  [Test]
  [Arguments(DutyWorkCompletion.OwedAgain, 2)]
  [Arguments(DutyWorkCompletion.Fenced, 1)]
  public async Task ACompletionThatIsOwedAgainContinues_AndOneThatIsFencedStopsThePassAsync(DutyWorkCompletion completion, int expectedRuns) {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store { Completion = _ => completion };
    store.Owed.AddRange([_owed("First"), _owed("Second")]);
    var first = _done("First");
    var second = _done("Second");
    var worker = _worker(elector, store, [first, second]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(first.Runs + second.Runs).IsEqualTo(expectedRuns);
  }

  [Test]
  public async Task AFailureTheFenceRefuses_StopsThePassAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store { FailureRecorded = false };
    store.Owed.AddRange([_owed("Failing"), _owed("Later")]);
    var later = _done("Later");
    var worker = _worker(elector, store, [new Handler("Failing", _ => ValueTask.FromResult(DutyWorkResult.NotDone("x"))), later]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(later.Runs).IsEqualTo(0).Because("a holder that lost the role stops running its work");
    await Assert.That(worker.Holds(ROLE)).IsFalse().Because("the fence's refusal is proof the role is gone");
  }

  [Test]
  public async Task AnOutcomeThatCannotBeRecorded_LeavesTheWorkOwed_AndThePassContinuesAsync() {
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store { RecordThrows = () => new InvalidOperationException("down") };
    store.Owed.AddRange([_owed("First"), _owed("Second")]);
    var second = _done("Second");
    var worker = _worker(elector, store, [_done("First"), second]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(second.Runs).IsEqualTo(1);
  }

  [Test]
  public async Task LosingTheRoleBetweenTwoPiecesOfWork_StopsBeforeTheSecondAsync() {
    var grant = new Grant();
    grant.Verifications.Enqueue(true);    // before First
    grant.Verifications.Enqueue(false);   // before Second
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var store = new Store();
    store.Owed.AddRange([_owed("First"), _owed("Second")]);
    var second = _done("Second");
    var worker = _worker(elector, store, [_done("First"), second]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(second.Runs).IsEqualTo(0).Because("each unit of exclusive work is preceded by a verify");
  }

  [Test]
  public async Task CancellationDuringAPass_PropagatesFromEachStageAsync() {
    // Each stage cancels the pass's own token while it is in flight, as a host stopping would.
    static OperationCanceledException stop(CancellationTokenSource cts) {
      cts.Cancel();
      return new OperationCanceledException(cts.Token);
    }

    static async Task assertCanceledAsync(Func<CancellationTokenSource, (Elector, Store, IDutyWorkHandler)> arrange) {
      using var cts = new CancellationTokenSource();
      var (elector, store, handler) = arrange(cts);
      await Assert.That(async () => await _worker(elector, store, [handler]).RunOnceAsync(cts.Token))
        .Throws<OperationCanceledException>();
    }

    static Elector granting() {
      var elector = new Elector();
      elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
      return elector;
    }

    static Store owing(Store store) {
      store.Owed.Add(_owed("Rewrite"));
      return store;
    }

    await assertCanceledAsync(cts => {
      var elector = new Elector();
      elector.Answers.Enqueue(() => throw stop(cts));
      return (elector, new Store(), _done("Rewrite"));
    });
    await assertCanceledAsync(cts => (granting(), new Store { ListThrows = () => stop(cts) }, _done("Rewrite")));
    await assertCanceledAsync(cts => (granting(), owing(new Store()), new Handler("Rewrite", _ => throw stop(cts))));
    await assertCanceledAsync(cts => (granting(), owing(new Store { RecordThrows = () => stop(cts) }), _done("Rewrite")));

    using var already = new CancellationTokenSource();
    await already.CancelAsync();
    await Assert.That(async () => await _worker(granting(), new Store(), [_done("Rewrite")]).RunOnceAsync(already.Token))
      .Throws<OperationCanceledException>().Because("the pass gate honors the token too");
  }

  [Test]
  public async Task TheHostedLoop_PassesOnItsInterval_WakesOnARelease_AndReleasesOnStopAsync() {
    var time = new FakeTimeProvider();
    var notify = new Notify();
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Lost(DutyRefusal.Contended, "held elsewhere"));
    elector.Answers.Enqueue(() => DutyAttempt.Lost(DutyRefusal.Contended, "held elsewhere"));
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var worker = _worker(elector, new Store(), [_done("Rewrite")], notify, time: time);

    await worker.StartAsync(CancellationToken.None);
    await Assert.That(await elector.Attempted.Task).IsEqualTo(1);

    // The pass cadence runs on the injected clock.
    elector.Attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    time.Advance(new RoleAssignmentOptions().RenewInterval);
    await Assert.That(await elector.Attempted.Task).IsEqualTo(2);

    // A release of some other role is not ours to act on; a release of ours re-votes at once. The
    // wake request is raised on the notifying thread, so whether a release woke the loop is known
    // the moment OnNotification returns: no wait, and a wrong wake fails here every time.
    elector.Attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var wakes = 0;
    worker.OnWakeRequested += () => Interlocked.Increment(ref wakes);
    notify.Release("some-other-role");
    await Assert.That(Volatile.Read(ref wakes)).IsEqualTo(0)
      .Because("a release of a role this worker holds no work for must not wake a pass");
    // The grant is held back between the attempt and its processing, which is the window #1707 raced:
    // "an attempt was made" is not "the role is held". Only the held-role signal proves the latter.
    var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var becameHolder = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBecameHolder += role => becameHolder.TrySetResult(role);
    elector.Proceed = proceed.Task;
    notify.Release(ROLE);
    await Assert.That(Volatile.Read(ref wakes)).IsEqualTo(1).Because("a release of our role wakes the next pass");
    await Assert.That(await elector.Attempted.Task).IsEqualTo(3);
    await Assert.That(becameHolder.Task.IsCompleted).IsFalse()
      .Because("the vote's answer has not reached the worker yet, so nothing is held");
    proceed.SetResult();
    await Assert.That(await becameHolder.Task).IsEqualTo(ROLE);
    await Assert.That(worker.Holds(ROLE)).IsTrue();

    await worker.StopAsync(CancellationToken.None);
    await Assert.That(grant.Disposed).IsTrue().Because("a graceful stop releases the role, so the next holder takes it at once");
    notify.Release(ROLE);
    await Assert.That(Volatile.Read(ref wakes)).IsEqualTo(1)
      .Because("a stopped worker has left the bus: a later release wakes nothing");
    worker.Dispose();
  }

  [Test]
  public async Task TheHostedLoop_ARelease_OfARoleHeldOnlyForItsAcquisitionWork_WakesAPassAsync() {
    // #1711: a role can be held only because something runs on acquiring it (#1351: the maintainer's
    // vacuum). Its hand-off is as urgent as any other: the release must wake the next pass rather than
    // leave the role unheld until the next interval.
    var notify = new Notify();
    var elector = new Elector();
    var worker = _worker(elector, new Store(), [], notify, time: new FakeTimeProvider(), acquisitionHandlers: [new OnAcquired()]);
    var wakes = 0;
    worker.OnWakeRequested += () => Interlocked.Increment(ref wakes);

    await worker.StartAsync(CancellationToken.None);
    await elector.Attempted.Task;   // the loop subscribes before its first pass
    notify.Release(ROLE);

    await Assert.That(Volatile.Read(ref wakes)).IsEqualTo(1)
      .Because("the role is one this worker votes for, so its release wakes a pass at once");
    await worker.StopAsync(CancellationToken.None);
    worker.Dispose();
  }

  [Test]
  public async Task TheHostedLoop_StoppingMidPass_EndsTheLoop_WithoutANotifyConnectionAsync() {
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    var store = new Store();
    store.Owed.Add(_owed("Slow"));
    var slow = new Handler("Slow", async ct => {
      entered.TrySetResult();
      await Task.Delay(Timeout.Infinite, ct);
      return DutyWorkResult.Done();
    });
    var worker = _worker(elector, store, [slow]);

    await worker.StartAsync(CancellationToken.None);
    await entered.Task;
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(worker.Holds(ROLE)).IsFalse().Because("stopping released what the loop held");
    worker.Dispose();
  }

  [Test]
  public async Task Constructor_RefusesNullsAsync() {
    var options = Options.Create(new RoleAssignmentOptions());
    var logger = NullLogger<DutyHolderWorker>.Instance;
    await Assert.That(() => new DutyHolderWorker(null!, new Store(), [], [], options, logger, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new DutyHolderWorker(new Elector(), null!, [], [], options, logger, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new DutyHolderWorker(new Elector(), new Store(), null!, [], options, logger, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new DutyHolderWorker(new Elector(), new Store(), [], null!, options, logger, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new DutyHolderWorker(new Elector(), new Store(), [], [], null!, logger, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new DutyHolderWorker(new Elector(), new Store(), [], [], options, null!, null)).Throws<ArgumentNullException>();
  }

  private sealed class BatchElector : IDutyElector {
    public List<IReadOnlyList<string>> Batches { get; } = [];
    public Func<string, DutyAttempt> Answer { get; set; } = _ => DutyAttempt.Granted(new Grant());

    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("the pass votes for every role it does not hold in one call");

    public Task<IReadOnlyList<DutyAttempt>> TryAcquireManyAsync(IReadOnlyList<string> duties, CancellationToken cancellationToken) {
      Batches.Add([.. duties]);
      return Task.FromResult<IReadOnlyList<DutyAttempt>>([.. duties.Select(Answer)]);
    }
  }

  [Test]
  public async Task APass_VotesForEveryRoleItDoesNotHold_InOneCallAsync() {
    var elector = new BatchElector();
    var stamper = new Handler("Stamp", _ => ValueTask.FromResult(DutyWorkResult.Done()), "commit-stamper");
    var options = new RoleAssignmentOptions();
    options.Roles.Add("commit-stamper");
    var worker = new DutyHolderWorker(elector, new Store(), [_done("Rewrite"), stamper], [], Options.Create(options),
      NullLogger<DutyHolderWorker>.Instance, null);

    await worker.RunOnceAsync(CancellationToken.None);
    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(elector.Batches.Count).IsEqualTo(1).Because("held roles are verified, not voted for again");
    await Assert.That(elector.Batches[0]).IsEquivalentTo(["commit-stamper", ROLE]);
    await Assert.That(worker.Holds("commit-stamper")).IsTrue();
    await Assert.That(worker.Holds(ROLE)).IsTrue();
  }

  [Test]
  public async Task ADrainRequest_FinishesTheStepInHand_ThenReleasesTheRoleAsync() {
    // Decision 2 of #968: a newer-version instance asked for the role. The holder finishes the piece of
    // work it is on, does not start the next, and releases the role so the newer instance wins it.
    using var factory = new TestMeterFactory();
    var metrics = new RoleAssignmentMetrics(new WhizbangMetrics(factory));
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var store = new Store();
    store.Owed.AddRange([_owed("First"), _owed("Second")]);
    var first = new Handler("First", _ => {
      grant.DrainRequested = true;   // learned on a renewal while this step ran
      return ValueTask.FromResult(DutyWorkResult.Done());
    });
    var second = _done("Second");
    var worker = _worker(elector, store, [first, second], metrics: metrics);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(store.Completed).IsEquivalentTo(["First"]).Because("the step in hand is finished and recorded");
    await Assert.That(second.Runs).IsEqualTo(0).Because("no new step starts once a drain is asked for");
    await Assert.That(grant.Disposed).IsTrue();
    await Assert.That(worker.Holds(ROLE)).IsFalse();
    var drains = ProbeMeterReader.ReadSeries(factory.CreatedMeters[0], "whizbang.roles.drains").Single(r => r.Tags.Count > 0);
    await Assert.That(drains.Tags[RoleAssignmentMetrics.ROLE_TAG]).IsEqualTo(ROLE);
  }

  [Test]
  public async Task ADrainRequest_WithNothingOwed_ReleasesOnTheNextPassAsync() {
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var worker = _worker(elector, new Store(), [_done("Rewrite")]);
    await worker.RunOnceAsync(CancellationToken.None);
    await Assert.That(worker.Holds(ROLE)).IsTrue();

    grant.DrainRequested = true;
    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(grant.Disposed).IsTrue();
    await Assert.That(worker.Holds(ROLE)).IsFalse();
  }

  [Test]
  public async Task ADrainRequest_WithCancellationAlreadyRequested_PropagatesAsync() {
    var grant = new Grant();
    using var cts = new CancellationTokenSource();
    var worker = new DutyHolderWorker(new BlockingVerifyElector(grant, cts), new Store(), [_done("Rewrite")], [],
      Options.Create(new RoleAssignmentOptions()), NullLogger<DutyHolderWorker>.Instance, null);
    await worker.RunOnceAsync(CancellationToken.None);
    grant.DrainRequested = true;

    await Assert.That(async () => await worker.RunOnceAsync(cts.Token)).Throws<OperationCanceledException>();
    await Assert.That(worker.Holds(ROLE)).IsTrue().Because("a canceled pass releases nothing; the host's stop does");
  }

  // --- #2140: a grant that is lost stops the exclusive work running under it -----------------------

  [Test]
  public async Task AGrantLostMidAcquisitionWork_CancelsThatWork_AndTheWorkerLetsTheRoleGoAsync() {
    // The elector learned the role is gone while the holder was inside its acquisition work: that work is canceled
    // through the grant's token, so it never runs beside the next holder's.
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var canceled = false;
    var onAcquired = new OnAcquired(async (_, token) => {
      started.TrySetResult();
      try {
        await _untilCanceledAsync(token);
      } catch (OperationCanceledException) {
        canceled = true;
        throw;
      }
    });
    var store = new Store();
    store.Owed.Add(_owed("Rewrite"));
    var rewrite = _done("Rewrite");
    var worker = _worker(elector, store, [rewrite], acquisitionHandlers: [onAcquired]);

    var pass = worker.RunOnceAsync(CancellationToken.None);
    await started.Task;
    await grant.Lost.CancelAsync();
    await pass;

    await Assert.That(canceled).IsTrue();
    await Assert.That(rewrite.Runs).IsEqualTo(0).Because("no exclusive work starts under a lost grant");
    await Assert.That(worker.Holds(ROLE)).IsFalse();
    await Assert.That(grant.Disposed).IsTrue();
  }

  [Test]
  public async Task AGrantLostMidOwedWork_CancelsThatWork_AndRunsNoMoreAsync() {
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = new Handler("First", async token => {
      started.TrySetResult();
      await _untilCanceledAsync(token);
      return DutyWorkResult.Done();
    });
    var second = _done("Second");
    var store = new Store();
    store.Owed.Add(_owed("First"));
    store.Owed.Add(_owed("Second"));
    var worker = _worker(elector, store, [first, second]);

    var pass = worker.RunOnceAsync(CancellationToken.None);
    await started.Task;
    await grant.Lost.CancelAsync();
    await pass;

    await Assert.That(second.Runs).IsEqualTo(0);
    await Assert.That(store.Completed).IsEmpty();
    await Assert.That(worker.Holds(ROLE)).IsFalse();
  }

  [Test]
  public async Task Holds_TurnsFalseTheMomentTheGrantIsLost_WithoutWaitingForAPassAsync() {
    // MaintainerDuty asks Holds before each piece of fleet-wide work; it must not wait for the next pass to learn.
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var worker = _worker(elector, new Store(), [_done("Rewrite")]);
    await worker.RunOnceAsync(CancellationToken.None);
    await Assert.That(worker.Holds(ROLE)).IsTrue();

    await grant.Lost.CancelAsync();

    await Assert.That(worker.Holds(ROLE)).IsFalse();
  }

  [Test]
  public async Task TenureOf_MovesEachTimeTheRoleIsWonAsync() {
    // #3497: an instance that wins a role again cannot trust what it kept in memory from its last tenure.
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var worker = _worker(elector, new Store(), [_done("Rewrite")]);
    var never = worker.TenureOf(ROLE);
    long? onWinning = null;
    worker.OnBecameHolder += role => onWinning = worker.TenureOf(role);

    await worker.RunOnceAsync(CancellationToken.None);
    var first = worker.TenureOf(ROLE);
    await worker.RunOnceAsync(CancellationToken.None);
    var kept = worker.TenureOf(ROLE);
    await worker.ReleaseHeldAsync();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(new Grant()));
    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That((never, first, kept, worker.TenureOf(ROLE))).IsEqualTo((0L, 1L, 1L, 2L));
    await Assert.That(onWinning).IsEqualTo(2L).Because("the tenure has moved by the time the role reads as held");
  }

  [Test]
  public async Task StoppingDuringWork_IsNotMistakenForALostGrant_AndKeepsTheRoleForTheHostsStopAsync() {
    var grant = new Grant();
    var elector = new Elector();
    elector.Answers.Enqueue(() => DutyAttempt.Granted(grant));
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var store = new Store();
    store.Owed.Add(_owed("Rewrite"));
    var worker = _worker(elector, store, [new Handler("Rewrite", async token => {
      started.TrySetResult();
      await _untilCanceledAsync(token);
      return DutyWorkResult.Done();
    })]);
    using var stop = new CancellationTokenSource();

    var pass = worker.RunOnceAsync(stop.Token);
    await started.Task;
    await stop.CancelAsync();

    await Assert.That(async () => await pass).Throws<OperationCanceledException>();
    await Assert.That(worker.Holds(ROLE)).IsTrue();
    await Assert.That(grant.Disposed).IsFalse();
  }

  /// <summary>
  /// Completes, canceled, the moment <paramref name="token"/> is canceled: work that stands still until the code under
  /// test cancels it, waiting on that exact transition rather than on any clock.
  /// </summary>
  private static Task _untilCanceledAsync(CancellationToken token) {
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    _ = token.Register(() => canceled.TrySetCanceled(token));
    return canceled.Task;
  }

  /// <summary>Grants once; the token is canceled by the time the pass reaches the drain.</summary>
  private sealed class BlockingVerifyElector(Grant grant, CancellationTokenSource cts) : IDutyElector {
    private bool _granted;
    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) {
      if (_granted) {
        return Task.FromResult(DutyAttempt.Lost(DutyRefusal.Contended, "held"));
      }
      _granted = true;
      return Task.FromResult(DutyAttempt.Granted(new CancelOnVerifyGrant(grant, cts)));
    }
  }

  private sealed class CancelOnVerifyGrant(Grant inner, CancellationTokenSource cts) : IDutyGrant {
    private int _verifies;
    public string Duty => inner.Duty;
    public DateTimeOffset AcquiredAt => inner.AcquiredAt;
    public long? Epoch => inner.Epoch;
    public bool DrainRequested => inner.DrainRequested;
    public Task<bool> VerifyStillHeldAsync(CancellationToken cancellationToken) {
      if (++_verifies == 1) {
        cts.Cancel();   // the keep step passes; by the drain check the token is canceled
      }
      return Task.FromResult(true);
    }
    public ValueTask DisposeAsync() => inner.DisposeAsync();
  }
}
