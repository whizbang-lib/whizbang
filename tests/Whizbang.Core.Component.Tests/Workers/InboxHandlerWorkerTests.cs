// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Tests for <see cref="InboxHandlerWorker"/> — covers the disabled killswitch arms,
/// the ctor guards, and the flush-callback success/failure routing that runs when a
/// handler bundle is enqueued and drained by the inner <see cref="BatchFlusher{T}"/>.
/// </summary>
[Category("Workers")]
public sealed class InboxHandlerWorkerTests {
  // ── Killswitch visibility (B) ────────────────────────────────────────────────────────────────
  // A commit accepted and then never applied is the worst shape a durable path can take: the caller
  // believes the row is finished, it is not, and nothing says so. It sits unprocessed, is re-claimed
  // on every lease expiry, and spends a retry attempt each time until its budget is gone.
  //
  // Disabling commits is a legitimate operator action. Losing the work silently is not: the enqueue
  // had no Enabled guard at all (it wrote into a channel nothing would drain) and the flush dropped
  // its batch with a bare return. Neither logged.

  private sealed class VisibilityLogger : Microsoft.Extensions.Logging.ILogger<InboxHandlerWorker> {
    public List<string> Messages { get; } = [];

    private readonly TaskCompletionSource _matched = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _fragment;

    /// <summary>
    /// Returns a task that completes on the first message containing <paramref name="fragment"/>.
    /// The killswitch log is ExecuteAsync's first statement on the disabled path, so waiting for it
    /// is a deterministic "the body actually ran" signal: on .NET 10 the base class dispatches
    /// ExecuteAsync through Task.Run, and StartAsync returning proves only that it was scheduled.
    /// </summary>
    public Task WaitFor(string fragment) {
      lock (Messages) {
        _fragment = fragment;
        if (Messages.Any(m => m.Contains(fragment, StringComparison.OrdinalIgnoreCase))) {
          _matched.TrySetResult();
        }
      }
      return _matched.Task;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
        TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      var message = formatter(state, exception);
      lock (Messages) {
        Messages.Add(message);
        if (_fragment is not null && message.Contains(_fragment, StringComparison.OrdinalIgnoreCase)) {
          _matched.TrySetResult();
        }
      }
    }
  }

  private static HandlerCommitRequest _visibilityRequest() => new(
    HandlerId: Guid.CreateVersion7(),
    InstanceId: Guid.CreateVersion7(),
    ServiceName: "test",
    HostName: "test-host",
    ProcessId: 1,
    PartitionCount: 10_000,
    InboxCompletion: new HandlerInboxCompletion(Guid.CreateVersion7(), 2));

  [Test]
  public async Task DisabledCommits_EnqueueSaysSo_RatherThanSilentlyAcceptingWorkAsync() {
    var log = new VisibilityLogger();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(new InboxHandlerWorkerOptions { Enabled = false }),
      logger: log,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    await worker.EnqueueAsync(_visibilityRequest());

    var said = log.Messages.Any(m =>
      m.Contains("commit", StringComparison.OrdinalIgnoreCase)
      && m.Contains("disabled", StringComparison.OrdinalIgnoreCase));

    await Assert.That(said).IsTrue()
      .Because("accepting a commit while disabled and saying nothing leaves the caller believing the "
             + "row is durable — it is not, and it will be re-claimed until its retry budget is gone");
  }

  [Test]
  public async Task DisabledCommits_MessageNamesTheConsequenceNotJustTheStateAsync() {
    var log = new VisibilityLogger();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(new InboxHandlerWorkerOptions { Enabled = false }),
      logger: log,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    await worker.EnqueueAsync(_visibilityRequest());

    // "commits are disabled" is a STATE. What an operator needs is what it COSTS — the rows will not
    // complete and will be re-claimed. A message that reports only its own state reads as
    // informational and gets filtered out of exactly the incident it was meant to explain.
    var namesConsequence = log.Messages.Any(m =>
      m.Contains("re-claim", StringComparison.OrdinalIgnoreCase)
      || m.Contains("never complete", StringComparison.OrdinalIgnoreCase)
      || m.Contains("not be committed", StringComparison.OrdinalIgnoreCase));

    await Assert.That(namesConsequence).IsTrue()
      .Because("a killswitch warning naming only its own state is indistinguishable from noise; the "
             + "operator needs to know the rows will not complete");
  }

  private static InboxHandlerWorkerOptions _enabledOptions() => new() {
    Enabled = true,
    Flusher = new BatchFlusherOptions {
      MaxBatchSize = 10,
      CoalesceWindowMs = 5,
      ImmediateFlushThreshold = 1,
      ChannelCapacity = 100
    }
  };

  private static HandlerCommitRequest _request(Guid handlerId, Guid messageId) => new(
    HandlerId: handlerId,
    InstanceId: Guid.NewGuid(),
    ServiceName: "svc",
    HostName: "host",
    ProcessId: 1,
    PartitionCount: 2,
    InboxCompletion: new HandlerInboxCompletion(messageId, 0));

  // ==========================================================================
  // Constructor guard tests
  // ==========================================================================

  [Test]
  public async Task Constructor_ThrowsOnNullScopeFactoryAsync() {
    var options = Options.Create(_enabledOptions());
    await Assert.That(() => new InboxHandlerWorker(
      scopeFactory: null!,
      failureChannel: new CapturingFailureChannel(),
      options: options,
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter()))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_ThrowsOnNullFailureChannelAsync() {
    var options = Options.Create(_enabledOptions());
    await Assert.That(() => new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: null!,
      options: options,
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter()))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_ThrowsOnNullOptionsAsync() {
    await Assert.That(() => new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: new CapturingFailureChannel(),
      options: null!,
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter()))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_ThrowsOnNullLoggerAsync() {
    var options = Options.Create(_enabledOptions());
    await Assert.That(() => new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: new CapturingFailureChannel(),
      options: options,
      logger: null!,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter()))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_ThrowsOnNullInboxChannelWriterAsync() {
    var options = Options.Create(_enabledOptions());
    await Assert.That(() => new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: new CapturingFailureChannel(),
      options: options,
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: null!))
      .Throws<ArgumentNullException>();
  }

  // ==========================================================================
  // Disabled killswitch tests
  // ==========================================================================

  [Test]
  public async Task ExecuteAsync_WhenDisabled_DoesNotCommitAndStopsCleanlyAsync() {
    // Arrange - Enabled=false: ExecuteAsync takes the disabled branch (LogDisabled + infinite delay)
    var opts = _enabledOptions();
    opts.Enabled = false;
    var coordinator = new StubCoordinator();
    var log = new VisibilityLogger();
    var reachedDisabledArm = log.WaitFor("disabled via options");
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(opts),
      logger: log,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    // Act - Start, wait for ExecuteAsync's disabled arm to actually log (the body's first
    // statement on this path), enqueue a request, then stop. Without that wait a zero-commit
    // assertion is satisfied just as well by a body the thread pool never started.
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await reachedDisabledArm.WaitAsync(TimeSpan.FromSeconds(10));
    await worker.EnqueueAsync(_request(Guid.NewGuid(), Guid.NewGuid()), cts.Token);
    await worker.StopAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(10));
    await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    // Assert - the disabled flush-callback early-returns; coordinator never invoked.
    await Assert.That(coordinator.CallCount).IsEqualTo(0)
      .Because("a disabled worker that still committed would make the operator's killswitch a lie");
    await Assert.That(worker.ExecuteTask!.IsFaulted).IsFalse()
      .Because("a parked, disabled worker must unpark and return cleanly on stop rather than "
             + "surfacing the shutdown cancellation as a crashed hosted service");
  }

  // ==========================================================================
  // Flush routing tests
  // ==========================================================================

  [Test]
  public async Task EnqueuedRequest_WhenCommitSucceeds_DoesNotEnqueueFailureAsync() {
    // Arrange
    var handlerId = Guid.NewGuid();
    var messageId = Guid.NewGuid();
    var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var coordinator = new StubCoordinator(reqs => {
      committed.TrySetResult();
      return [new HandlerBatchResult(reqs[0].HandlerId, Success: true, ErrorMessage: null)];
    });
    var failures = new CapturingFailureChannel();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: failures,
      options: Options.Create(_enabledOptions()),
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    // Act
    await worker.EnqueueAsync(_request(handlerId, messageId), cts.Token);
    await committed.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
    await worker.StopAsync(cts.Token);

    // Assert - success result routes nothing to the failure channel
    await Assert.That(coordinator.CallCount).IsGreaterThanOrEqualTo(1);
    await Assert.That(failures.Enqueued.Count).IsEqualTo(0);
  }

  [Test]
  public async Task EnqueuedRequest_WhenCommitFails_RoutesFailureToFailureChannelAsync() {
    // Arrange - coordinator returns a failing result for the handler
    var handlerId = Guid.NewGuid();
    var messageId = Guid.NewGuid();
    var coordinator = new StubCoordinator(reqs =>
      [new HandlerBatchResult(reqs[0].HandlerId, Success: false, ErrorMessage: "commit exploded")]);
    var failures = new CapturingFailureChannel();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: failures,
      options: Options.Create(_enabledOptions()),
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    // Act
    await worker.EnqueueAsync(_request(handlerId, messageId), cts.Token);
    var routed = await failures.WaitForOneAsync(TimeSpan.FromSeconds(5));
    await worker.StopAsync(cts.Token);

    // Assert - the failed handler's inbox message id is routed with the error text
    await Assert.That(routed.Category).IsEqualTo(WorkCategory.Inbox);
    await Assert.That(routed.Failure.MessageId).IsEqualTo(messageId);
    await Assert.That(routed.Failure.Error).IsEqualTo("commit exploded");
    await Assert.That(routed.Failure.Reason).IsEqualTo(MessageFailureReason.Unknown);
  }

  [Test]
  public async Task EnqueuedRequest_WhenCommitFailsWithNullError_RoutesUnknownAsync() {
    // Arrange - failing result with null ErrorMessage exercises the "?? unknown" fallback
    var handlerId = Guid.NewGuid();
    var messageId = Guid.NewGuid();
    var coordinator = new StubCoordinator(reqs =>
      [new HandlerBatchResult(reqs[0].HandlerId, Success: false, ErrorMessage: null)]);
    var failures = new CapturingFailureChannel();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: failures,
      options: Options.Create(_enabledOptions()),
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);

    // Act
    await worker.EnqueueAsync(_request(handlerId, messageId), cts.Token);
    var routed = await failures.WaitForOneAsync(TimeSpan.FromSeconds(5));
    await worker.StopAsync(cts.Token);

    // Assert
    await Assert.That(routed.Failure.Error).IsEqualTo("unknown");
  }

  // ==========================================================================
  // #1789: a per-row commit failure is visible at Warning, with the row it names
  // ==========================================================================

  private sealed class LevelLogger : Microsoft.Extensions.Logging.ILogger<InboxHandlerWorker> {
    public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
        TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (Entries) {
        Entries.Add((logLevel, formatter(state, exception)));
      }
    }

    public List<string> At(Microsoft.Extensions.Logging.LogLevel level) {
      lock (Entries) {
        return [.. Entries.Where(e => e.Level == level).Select(e => e.Message)];
      }
    }
  }

  [Test]
  public async Task CommitFailure_IsLoggedAtWarning_WithTheMessageIdTypeAndErrorAsync() {
    var messageId = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    var coordinator = new StubCoordinator(reqs =>
      [new HandlerBatchResult(reqs[0].HandlerId, Success: false, ErrorMessage: "duplicate key value violates unique constraint")]);
    var failures = new CapturingFailureChannel();
    var log = new LevelLogger();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: failures,
      options: Options.Create(_enabledOptions()),
      logger: log,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await worker.EnqueueAsync(_request(messageId, messageId) with { MessageType = "Contracts.Orders.OrderPlaced, Contracts" }, cts.Token);
    // The failure is routed after it is logged, so the routed failure is the signal that the line exists.
    _ = await failures.WaitForOneAsync(TimeSpan.FromSeconds(10));
    await worker.StopAsync(cts.Token);

    var warning = log.At(Microsoft.Extensions.Logging.LogLevel.Warning)
      .SingleOrDefault(m => m.Contains(messageId.ToString(), StringComparison.Ordinal));
    await Assert.That(warning).IsNotNull()
      .Because("a commit that failed for one row was counted only in a Debug line, so no operator ever saw it");
    await Assert.That(warning).Contains("Contracts.Orders.OrderPlaced, Contracts")
      .And.Contains("duplicate key value violates unique constraint");
  }

  [Test]
  public async Task CommitFailure_ForAResultNamingNoRequest_IsStillLoggedAsync() {
    // A result whose handler id matches no request cannot be routed to the failure channel, and was
    // skipped without a word. It is logged so the failure is not lost along with its routing.
    var stray = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    var routed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var coordinator = new StubCoordinator(reqs => {
      routed.TrySetResult();
      return [new HandlerBatchResult(stray, Success: false, ErrorMessage: "orphan result")];
    });
    var log = new LevelLogger();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(_enabledOptions()),
      logger: log,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    var id = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    await worker.EnqueueAsync(_request(id, id), cts.Token);
    await routed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    // StopAsync drains the flusher, so the flush that returned the stray result has finished logging.
    await worker.StopAsync(cts.Token);

    await Assert.That(log.At(Microsoft.Extensions.Logging.LogLevel.Warning)
        .Any(m => m.Contains(stray.ToString(), StringComparison.Ordinal) && m.Contains("orphan result", StringComparison.Ordinal)))
      .IsTrue();
  }

  [Test]
  public async Task ManyCommitFailuresInOneFlush_LogTheFirstIndividually_ThenOneSummaryOfTheRestAsync() {
    const int rows = 12;
    var coordinator = new StubCoordinator(reqs =>
      [.. reqs.Select(r => new HandlerBatchResult(r.HandlerId, Success: false, ErrorMessage: "commit refused"))]);
    var failures = new CapturingFailureChannel();
    var log = new LevelLogger();
    // One flush of exactly twelve: the batch forms when the twelfth request arrives.
    var options = new InboxHandlerWorkerOptions {
      Enabled = true,
      Flusher = new BatchFlusherOptions { MaxBatchSize = rows, ImmediateFlushThreshold = rows, CoalesceWindowMs = 600_000, ChannelCapacity = 100 }
    };
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: failures,
      options: Options.Create(options),
      logger: log,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    for (var i = 0; i < rows; i++) {
      var id = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
      await worker.EnqueueAsync(_request(id, id), cts.Token);
    }
    await worker.StopAsync(cts.Token);

    var warnings = log.At(Microsoft.Extensions.Logging.LogLevel.Warning);
    var individual = warnings.Count(m => m.Contains("commit refused", StringComparison.Ordinal));
    await Assert.That(individual).IsEqualTo(InboxHandlerWorker.MAX_COMMIT_FAILURES_LOGGED_PER_FLUSH)
      .Because("a flush where every row fails must not turn into a line per row; the first few carry the detail");
    await Assert.That(warnings.Any(m => m.Contains($"{rows - InboxHandlerWorker.MAX_COMMIT_FAILURES_LOGGED_PER_FLUSH} more", StringComparison.Ordinal)))
      .IsTrue()
      .Because("the rows past the cap are still counted, in one summary line");
    await Assert.That(failures.Enqueued.Count).IsEqualTo(rows)
      .Because("logging is capped, routing is not: every failed row still reaches the failure channel");
  }

  // ==========================================================================
  // #1788: a row waiting for its commit stops being held once the commit flush ends
  // ==========================================================================

  private static async Task<(InboxChannelWriter Writer, Guid Id)> _heldCommitPendingAsync(InboxChannelWriter? existing = null) {
    var writer = existing ?? new InboxChannelWriter();
    var id = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    await writer.WriteAsync(new InboxWork {
      MessageId = id,
      Envelope = new Whizbang.Core.Observability.MessageEnvelope<System.Text.Json.JsonElement> {
        MessageId = Whizbang.Core.ValueObjects.MessageId.From(id),
        Payload = System.Text.Json.JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new Whizbang.Core.Observability.MessageDispatchContext {
          Mode = Whizbang.Core.Dispatch.DispatchModes.Local,
          Source = MessageSource.Inbox,
        },
      },
      MessageType = "Contracts.Orders.OrderPlaced, Contracts",
    });
    _ = writer.TryBeginDispatch(id);
    writer.MarkCommitPending(id);
    writer.EndDispatch(id);
    return (writer, id);
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task CommitFlush_ReleasesACommittedRow_AndHoldsAFailedOneUntilItsFailureLandsAsync(bool success) {
    var (writer, id) = await _heldCommitPendingAsync();
    var coordinator = new StubCoordinator(reqs =>
      [new HandlerBatchResult(reqs[0].HandlerId, Success: success, ErrorMessage: success ? null : "commit refused")]);
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(_enabledOptions()),
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: writer);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await worker.EnqueueAsync(_request(id, id), cts.Token);
    // StopAsync drains the flusher, so the flush of this request has ended when it returns.
    await worker.StopAsync(cts.Token);

    await Assert.That(writer.IsInFlight(id)).IsEqualTo(!success)
      .Because("a committed row is gone from the store; a failed one is still leased here until its failure is stored, and a drain would run it again (#3421)");
    writer.ReleaseLandedFailure(id);
    await Assert.That(writer.IsInFlight(id)).IsFalse().Because("its failure landed, so it is free for its next attempt");
  }

  [Test]
  [Arguments(1)]
  [Arguments(2)]
  public async Task CommitFlushThatThrows_KeepsTheRowHeld_UntilItLandsOrIsGivenUpAsync(int maxFlushAttempts) {
    var (writer, id) = await _heldCommitPendingAsync();
    var calls = 0;
    var heldAtSecondCall = false;
    var coordinator = new StubCoordinator(reqs => {
      if (++calls == 1) {
        throw new TimeoutException("the store did not answer");
      }
      heldAtSecondCall = writer.IsInFlight(id);
      return [new HandlerBatchResult(reqs[0].HandlerId, Success: true, ErrorMessage: null)];
    });
    var options = _enabledOptions();
    options.Flusher.MaxFlushAttempts = maxFlushAttempts;
    options.Flusher.FlushRetryBackoffMs = 1;
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(coordinator),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(options),
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: writer);

    await worker.StartAsync(CancellationToken.None);
    await worker.EnqueueAsync(_request(id, id));
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(calls).IsEqualTo(maxFlushAttempts);
    await Assert.That(heldAtSecondCall).IsEqualTo(maxFlushAttempts == 2).Because("a commit being tried again is still waiting to land");
    await Assert.That(writer.IsInFlight(id)).IsFalse().Because("it landed, or will never be tried again");
  }

  [Test]
  public async Task DisabledCommits_ReleaseTheHeldRow_TheyRefuseAsync() {
    var (writer, id) = await _heldCommitPendingAsync();
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(new InboxHandlerWorkerOptions { Enabled = false }),
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: writer);

    await worker.EnqueueAsync(_request(id, id));

    await Assert.That(writer.IsInFlight(id)).IsFalse()
      .Because("a refused commit will never land, so the row must not stay held waiting for it");
  }

  [Test]
  public async Task WorkerPipeline_WiresTheInboxChannelWriterIntoTheCommitWorkerAsync() {
    // Resolved from the real registration: a commit the worker refuses releases the row from the writer DI hands
    // the dispatch path, which only happens when the optional dependency was actually injected.
    var services = new ServiceCollection().AddLogging();
    services.AddWhizbangWorkers();
    services.Configure<InboxHandlerWorkerOptions>(o => o.Enabled = false);
    await using var sp = services.BuildServiceProvider();
    var writer = (InboxChannelWriter)sp.GetRequiredService<IInboxChannelWriter>();
    var (_, id) = await _heldCommitPendingAsync(writer);
    var worker = sp.GetRequiredService<InboxHandlerWorker>();

    await worker.EnqueueAsync(_request(id, id));

    await Assert.That(writer.IsInFlight(id)).IsFalse();
  }

  [Test]
  public async Task EnqueueAsync_ThrowsOnNullRequestAsync() {
    var worker = new InboxHandlerWorker(
      scopeFactory: new StubScopeFactory(new StubCoordinator()),
      failureChannel: new CapturingFailureChannel(),
      options: Options.Create(_enabledOptions()),
      logger: NullLogger<InboxHandlerWorker>.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      inboxChannelWriter: new InboxChannelWriter());

    await Assert.That(async () => await worker.EnqueueAsync(null!)).Throws<ArgumentNullException>();
  }

  // ==========================================================================
  // Test doubles
  // ==========================================================================

  private sealed class CapturingFailureChannel : IFailureChannel, IDisposable {
    public List<CategorizedFailure> Enqueued { get; } = [];
    private readonly SemaphoreSlim _signal = new(0);

    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      lock (Enqueued) {
        Enqueued.Add(new CategorizedFailure(category, failure));
      }
      _signal.Release();
      return ValueTask.CompletedTask;
    }

    public async Task<CategorizedFailure> WaitForOneAsync(TimeSpan timeout) {
      await _signal.WaitAsync(timeout);
      lock (Enqueued) {
        return Enqueued[^1];
      }
    }

    public void Dispose() => _signal.Dispose();
  }

  private sealed class StubCoordinator : MinimalWorkCoordinator {
    private readonly Func<IReadOnlyList<HandlerCommitRequest>, IReadOnlyList<HandlerBatchResult>>? _handler;
    private int _callCount;

    public int CallCount => Volatile.Read(ref _callCount);

    public StubCoordinator() { }

    public StubCoordinator(Func<IReadOnlyList<HandlerCommitRequest>, IReadOnlyList<HandlerBatchResult>> handler) {
      _handler = handler;
    }

    public override Task<IReadOnlyList<HandlerBatchResult>> CommitHandlerBatchAsync(
      IReadOnlyList<HandlerCommitRequest> requests, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _callCount);
      var results = _handler?.Invoke(requests)
        ?? [.. requests.Select(r => new HandlerBatchResult(r.HandlerId, Success: true, ErrorMessage: null))];
      return Task.FromResult(results);
    }
  }

  // Minimal IWorkCoordinator implementation for the worker's single dependency.
  private abstract class MinimalWorkCoordinator : IWorkCoordinator {
    public virtual Task<IReadOnlyList<HandlerBatchResult>> CommitHandlerBatchAsync(
      IReadOnlyList<HandlerCommitRequest> requests, CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<HandlerBatchResult>>([]);

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default)
      => Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [], SyncInquiryResults = null });

    public Task<IReadOnlyList<SyncInquiryResult>> ResolveSyncInquiriesAsync(
      IReadOnlyList<SyncInquiry> inquiries, CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<SyncInquiryResult>>([]);

    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default)
      => Task.CompletedTask;

    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default)
      => Task.CompletedTask;

    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default)
      => Task.CompletedTask;

    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default)
      => Task.FromResult(new WorkCoordinatorStatistics());

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
      => Task.CompletedTask;

    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
      => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class StubScopeFactory(IWorkCoordinator coordinator) : IServiceScopeFactory {
    private readonly IWorkCoordinator _coordinator = coordinator;

    public IServiceScope CreateScope() => new StubScope(_coordinator);

    private sealed class StubScope(IWorkCoordinator coordinator) : IServiceScope {
      public IServiceProvider ServiceProvider { get; } = new StubProvider(coordinator);
      public void Dispose() { }
    }

    private sealed class StubProvider(IWorkCoordinator coordinator) : IServiceProvider {
      private readonly IWorkCoordinator _coordinator = coordinator;

      public object? GetService(Type serviceType)
        => serviceType == typeof(IWorkCoordinator) ? _coordinator : null;
    }
  }
}
