// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Core.RunControl;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Whole-perspective blue-green rebuilds handed off by the rebuild request handler, so the handler returns at once and a
/// rebuild's size is not bounded by the inbox handler's budget (#1353). The queue is the service's operations ledger
/// (#2724): a queued rebuild is a ledger row, claimed by lease, so it survives a stopping host and is run by the next
/// start or by another instance (#2721). Queuing also wakes this instance's worker, so a rebuild queued here starts
/// without waiting for the next poll.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/RebuildBackgroundWorkerTests.cs:AQueuedRebuild_IsRunByTheWorker_AndItsOutcomeIsRecordedAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/RebuildRequestsAreRecordedTests.cs:ABlueGreenRebuild_IsRecordedQueued_UnderTheIdDerivedFromTheRequestAsync</tests>
internal sealed class RebuildBackgroundQueue : IDisposable {
  private readonly SemaphoreSlim _wake = new(0, 1);

  /// <summary>Creates the queue over the operations ledger.</summary>
  /// <param name="store">The ledger the queued rebuilds are recorded in and claimed from.</param>
  public RebuildBackgroundQueue(IOperationLedgerStore store) {
    ArgumentNullException.ThrowIfNull(store);
    Store = store;
  }

  /// <summary>The ledger the queued rebuilds are recorded in and claimed from.</summary>
  public IOperationLedgerStore Store { get; }

  /// <summary>Records <paramref name="request"/> as queued and wakes this instance's worker.</summary>
  /// <param name="request">The rebuild.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when it was recorded now; false when the same operation was already recorded.</returns>
  public async Task<bool> EnqueueAsync(OperationRequest request, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(request);
    var recorded = await Store.RequestAsync(request, OperationStart.Queued, cancellationToken).ConfigureAwait(false);
    Wake();
    return recorded;
  }

  /// <summary>Wakes the worker for a pass now instead of at its next poll.</summary>
  public void Wake() {
    try {
      _wake.Release();
    } catch (SemaphoreFullException) {
      // A wake is already pending; the pass it starts sees this rebuild too. Nothing was lost.
    }
  }

  /// <summary>Waits for a wake, or for <paramref name="timeout"/> to pass.</summary>
  internal Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _wake.WaitAsync(timeout, cancellationToken);

  /// <summary>Releases the wake signal; the container disposes the queue with the host.</summary>
  public void Dispose() => _wake.Dispose();
}

/// <summary>
/// Runs the rebuilds queued in the operations ledger, one at a time, each in its own scope, on the host's lifetime (#1353,
/// #2724). Each pass settles the rebuilds recorded as multi-stream runs whose run completed, reaps finished operations
/// past the retention, then claims and runs due operations until none is left. A pass runs at start, when a rebuild is
/// queued on this instance, and at least every <see cref="POLL_INTERVAL"/>, which is how a rebuild queued on another
/// instance, or left by one that stopped, is picked up.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt's outcome is recorded: the counts the rebuild reported and its final state. An attempt that throws is
/// queued again after <see cref="RETRY_DELAY"/> until it has had <see cref="MAX_ATTEMPTS"/>; a rebuild that returns a
/// failed result is finished, since running it again would fail the same way. A stopping host hands the operation it
/// was running back to the queue without counting the attempt: a blue-green rebuild swaps nothing until it completes,
/// so the live table stands, and the next start runs it again.
/// </para>
/// <para>Claims hold the run permit (#2045); a rebuild already claimed is finished while the permit is closed.</para>
/// </remarks>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/RebuildBackgroundWorkerTests.cs:AQueuedRebuild_IsRunByTheWorker_AndItsOutcomeIsRecordedAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/RebuildBackgroundWorkerTests.cs:AHostStoppedWithQueuedRebuilds_CompletesThemAfterRestartAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/RebuildBackgroundWorkerTests.cs:TwoInstances_NeverRunTheSameOperationAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Operations/RebuildBackgroundWorkerLoopTests.cs</tests>
internal sealed partial class RebuildBackgroundWorker : BackgroundService, IObeysRunPermit, IDbMechanismOwner {
  /// <summary>How many times an operation is started before a failure is final.</summary>
  internal const int MAX_ATTEMPTS = 3;

  /// <summary>How long an attempt that threw waits before it is tried again.</summary>
  internal static readonly TimeSpan RETRY_DELAY = TimeSpan.FromMinutes(1);

  /// <summary>How long the worker waits for a wake before it looks anyway.</summary>
  internal static readonly TimeSpan POLL_INTERVAL = TimeSpan.FromSeconds(30);

  /// <summary>How often finished operations past the retention are reaped.</summary>
  internal static readonly TimeSpan REAP_INTERVAL = TimeSpan.FromHours(1);

  /// <summary>The most finished operations one reap deletes.</summary>
  internal const int REAP_BATCH = 1000;

  private readonly RebuildBackgroundQueue _queue;
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly ILogger<RebuildBackgroundWorker> _logger;
  private readonly OperationLedgerOptions _options;
  private readonly TimeProvider _time;
  private DateTimeOffset? _nextReapAt;

  /// <summary>Creates the worker.</summary>
  /// <param name="queue">The queue, over the operations ledger.</param>
  /// <param name="scopeFactory">Creates the scope each rebuild resolves the rebuilder from.</param>
  /// <param name="logger">Logger.</param>
  /// <param name="options">The ledger's retention.</param>
  /// <param name="timeProvider">The clock the reap interval is kept by; the system clock when null.</param>
  /// <param name="runPermit">The instance's run permit; a worker given none is under no run control.</param>
  public RebuildBackgroundWorker(
      RebuildBackgroundQueue queue, IServiceScopeFactory scopeFactory, ILogger<RebuildBackgroundWorker> logger,
      IOptions<OperationLedgerOptions> options, TimeProvider? timeProvider, WhizbangRunPermit? runPermit) {
    ArgumentNullException.ThrowIfNull(queue);
    ArgumentNullException.ThrowIfNull(scopeFactory);
    ArgumentNullException.ThrowIfNull(logger);
    ArgumentNullException.ThrowIfNull(options);
    _queue = queue;
    _scopeFactory = scopeFactory;
    _logger = logger;
    _options = options.Value;
    _time = timeProvider ?? TimeProvider.System;
    RunPermit = runPermit ?? new WhizbangRunPermit();
  }

  /// <summary>The run permit every claim takes a hold of (#2045).</summary>
  public WhizbangRunPermit RunPermit { get; }

  /// <summary>The mechanism this worker's statements are attributed to: <see cref="DbMechanism.Rebuild"/>.</summary>
  public DbMechanism DbMechanism => DbMechanism.Rebuild;

  /// <summary>Raised when a claimed rebuild returns, successful or not.</summary>
  public event Action<RebuildResult> OnRebuildFinished = static _ => { };

  /// <summary>Raised when a claimed rebuild throws, other than by shutdown.</summary>
  public event Action<string, Exception> OnRebuildFailed = static (_, _) => { };

  /// <summary>Raised after each pass with the number of rebuilds it ran; a pass that failed reports zero.</summary>
  public event Action<int> OnPassCompleted = static _ => { };

  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    _options.Validate();
    while (!stoppingToken.IsCancellationRequested) {
      var ran = 0;
      try {
        ran = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || RunPermit.State == RunState.Stopped) {
        break;
      } catch (Exception ex) {
        // A failed pass is reported and the next one tries again; it never stops the host.
        LogPassFailed(_logger, ex);
      }
      OnPassCompleted(ran);
      await _queue.WaitAsync(POLL_INTERVAL, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
    // #2721: nothing queued is lost. The ledger keeps every queued rebuild, and the one running was handed back.
    LogStopped(_logger);
  }

  /// <summary>One pass: settle routed operations, reap if due, then claim and run due operations until none is left.</summary>
  /// <param name="cancellationToken">The host's stopping token.</param>
  /// <returns>How many rebuilds the pass ran.</returns>
  internal async Task<int> RunOnceAsync(CancellationToken cancellationToken) {
    // #2045: nothing is written while the run permit is closed, and each write is a hold the run-control path waits for.
    using (await RunPermit.EnterAsync(cancellationToken).ConfigureAwait(false)) {
      var settled = await _queue.Store.SettleRunsAsync(cancellationToken).ConfigureAwait(false);
      if (settled > 0) {
        LogSettled(_logger, settled);
      }
      await _reapIfDueAsync(cancellationToken).ConfigureAwait(false);
    }
    var ran = 0;
    while (true) {
      ClaimedOperation? claimed;
      using (await RunPermit.EnterAsync(cancellationToken).ConfigureAwait(false)) {
        claimed = await _queue.Store.ClaimAsync(MAX_ATTEMPTS, cancellationToken).ConfigureAwait(false);
      }
      if (claimed is null) {
        return ran;
      }
      await _runAsync(claimed, cancellationToken).ConfigureAwait(false);
      ran++;
    }
  }

  private async Task _reapIfDueAsync(CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    if (_nextReapAt is { } next && now < next) {
      return;
    }
    _nextReapAt = now + REAP_INTERVAL;
    var reaped = await _queue.Store.ReapAsync(_options.FinishedRetention, REAP_BATCH, cancellationToken).ConfigureAwait(false);
    LogReaped(_logger, reaped);
  }

  private async Task _runAsync(ClaimedOperation claimed, CancellationToken stoppingToken) {
    var request = claimed.Request;
    try {
      var scope = _scopeFactory.CreateAsyncScope();
      await using (scope.ConfigureAwait(false)) {
        var rebuilder = scope.ServiceProvider.GetRequiredService<IPerspectiveRebuilder>();
        var result = await RebuildOperation.RunAsync(scope.ServiceProvider, rebuilder, request, stoppingToken).ConfigureAwait(false);
        await RebuildOperation.RecordAsync(_queue.Store, request.OperationId, result).ConfigureAwait(false);
        LogFinished(_logger, request.PerspectiveName, result.Success, result.StreamsProcessed, request.OperationId);
        OnRebuildFinished(result);
      }
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      // A blue-green rebuild swaps nothing until it completes, so the live table stands; the next start runs it again.
      await _queue.Store.ReleaseAsync(request.OperationId, CancellationToken.None).ConfigureAwait(false);
      LogHandedBack(_logger, request.PerspectiveName, request.OperationId);
      throw;
    } catch (Exception ex) {
      // One failed rebuild is recorded and never stops the queue; it is tried again until its attempts are used up.
      var retry = claimed.Attempts < MAX_ATTEMPTS ? RETRY_DELAY : (TimeSpan?)null;
      await _queue.Store.FinishAsync(request.OperationId, OperationState.Failed, null, RebuildOperation.ReasonOf(ex), retry,
        CancellationToken.None).ConfigureAwait(false);
      LogFailed(_logger, ex, request.PerspectiveName, request.OperationId, claimed.Attempts, MAX_ATTEMPTS);
      OnRebuildFailed(request.PerspectiveName, ex);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Background rebuild of {PerspectiveName} finished: success {Success}, {StreamsProcessed} streams (operation {OperationId}).")]
  static partial void LogFinished(ILogger logger, string perspectiveName, bool success, int streamsProcessed, Guid operationId);

  [LoggerMessage(EventId = 2, Level = LogLevel.Error,
    Message = "Background rebuild of {PerspectiveName} failed on attempt {Attempt} of {MaxAttempts} (operation {OperationId}); the live table is unchanged.")]
  static partial void LogFailed(ILogger logger, Exception exception, string perspectiveName, Guid operationId, int attempt, int maxAttempts);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Background rebuild worker stopped; queued rebuilds stay queued in the operations ledger and run on the next start or on another instance.")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "A background rebuild pass failed; the next pass tries again.")]
  static partial void LogPassFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 5, Level = LogLevel.Information,
    Message = "Background rebuild of {PerspectiveName} was cut short by the host stopping and handed back to the operations ledger (operation {OperationId}).")]
  static partial void LogHandedBack(ILogger logger, string perspectiveName, Guid operationId);

  [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "Settled {Count} rebuild operation(s) whose multi-stream run completed.")]
  static partial void LogSettled(ILogger logger, int count);

  [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "Reaped {Count} finished operation(s) past their retention.")]
  static partial void LogReaped(ILogger logger, int count);
}

/// <summary>Running one recorded rebuild and recording how it ended: shared by the request handler and the worker.</summary>
internal static class RebuildOperation {
  /// <summary>
  /// Runs <paramref name="request"/> in the mode it was asked for. A coverage catch-up (#3294) runs in
  /// <paramref name="services"/>, the operation's scope, where it finds the walk and the rebuild handling for its batches.
  /// </summary>
  internal static Task<RebuildResult> RunAsync(
      IServiceProvider services, IPerspectiveRebuilder rebuilder, OperationRequest request, CancellationToken cancellationToken) {
    if (request.StreamIds is not null) {
      return rebuilder.RebuildStreamsAsync(request.PerspectiveName, request.StreamIds, request.Origin, cancellationToken);
    }
    if (request.Mode == RebuildMode.CoverageCatchUp) {
      return Whizbang.Core.Workers.PerspectiveCoverageCatchUp.RunAsync(services, request.PerspectiveName, request.Origin, cancellationToken);
    }
    if (request.Mode == RebuildMode.InPlace) {
      return rebuilder.RebuildInPlaceAsync(request.PerspectiveName, request.Origin, cancellationToken);
    }
    return rebuilder.RebuildBlueGreenAsync(request.PerspectiveName, request.Origin, cancellationToken);
  }

  /// <summary>Finishes the operation with <paramref name="result"/>'s state, counts and error.</summary>
  internal static Task<bool> RecordAsync(IOperationLedgerStore store, Guid operationId, RebuildResult result) =>
    store.FinishAsync(operationId, OperationOutcome.StateOf(result), OperationOutcome.From(result),
      result.Success ? null : result.Error, null, CancellationToken.None);

  /// <summary>The reason recorded for an attempt that threw.</summary>
  internal static string ReasonOf(Exception exception) =>
    $"{Whizbang.Core.TypeNameFormatter.ForLog(exception.GetType())}: {exception.Message}";
}
