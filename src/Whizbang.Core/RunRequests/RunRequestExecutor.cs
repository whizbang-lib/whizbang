// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.RunRequests;

/// <summary>
/// Runs recorded run requests on the duty holder (#3290): claims them under a lease, runs what each names, records each
/// task's outcome on the request, and publishes the completion event when the request asked for it.
/// </summary>
/// <remarks>
/// <para>
/// The requests that run at once (an integrity check, a worker pass, a maintenance request that passes over the idle
/// gate) are claimed on every maintenance tick, ahead of the idle gate, by <see cref="RunRequestTickStep"/>, and on a
/// request tick. The maintenance requests that wait for the gate are claimed by the maintenance worker in a pass the gate
/// admits, and take their tasks' outcomes from that pass.
/// </para>
/// <para>
/// Each task is isolated: one that throws is recorded failed, by name, and the next one runs. The lease is renewed after
/// each task, so a holder that dies mid-run leaves a request another instance reclaims once the lease lapses. Store
/// failures are logged and never fail the tick; cancellation is shutdown and propagates.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestExecutorTests.cs</tests>
internal sealed partial class RunRequestExecutor(IOptions<RunRequestOptions> options, ILogger<RunRequestExecutor>? logger = null) {
  private readonly RunRequestOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
  private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

  /// <summary>Claims and runs the requests that run at once. Returns how many it ran.</summary>
  public async Task<int> RunPendingAsync(IServiceProvider services, CancellationToken ct) {
    ArgumentNullException.ThrowIfNull(services);
    var claimed = await _claimAsync(services, waitingForIdleGate: false, ct).ConfigureAwait(false);
    foreach (var request in claimed) {
      var results = await _runAsync(services, request, ct).ConfigureAwait(false);
      await _completeAsync(services, request, results, ct).ConfigureAwait(false);
    }
    return claimed.Count;
  }

  /// <summary>Whether a maintenance request waits for a pass the idle gate admits.</summary>
  public async Task<bool> AnyWaitingForIdleGateAsync(IServiceProvider services, CancellationToken ct) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.GetService<IRunRequestStore>() is not { } store) {
      return false;
    }
    try {
      return await store.AnyWaitingAsync(StartupDuties.MAINTAINER, waitingForIdleGate: true, _now(services), ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogStoreFailed(_logger, "read", ex);
      return false;
    }
  }

  /// <summary>Claims the maintenance requests that wait for the idle gate; called in a pass the gate admitted.</summary>
  public Task<IReadOnlyList<RunRequest>> ClaimWaitingForIdleGateAsync(IServiceProvider services, CancellationToken ct) {
    ArgumentNullException.ThrowIfNull(services);
    return _claimAsync(services, waitingForIdleGate: true, ct);
  }

  /// <summary>Records each claimed maintenance request's outcome from the pass that served it.</summary>
  public async Task CompleteMaintenanceAsync(
      IServiceProvider services, IReadOnlyList<RunRequest> claimed, IReadOnlyList<RunTaskResult> passResults, CancellationToken ct) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(claimed);
    ArgumentNullException.ThrowIfNull(passResults);
    foreach (var request in claimed) {
      await _completeAsync(services, request, ResultsFor(request, passResults), ct).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// The outcomes of the names <paramref name="request"/> named, in the order the pass ran them; every outcome for a
  /// request that named nothing. A name the pass did not run is recorded skipped.
  /// </summary>
  internal static IReadOnlyList<RunTaskResult> ResultsFor(RunRequest request, IReadOnlyList<RunTaskResult> passResults) {
    if (request.Targets.Count == 0) {
      return passResults;
    }
    var named = new HashSet<string>(request.Targets, StringComparer.Ordinal);
    var results = passResults.Where(r => named.Contains(r.Name)).ToList();
    foreach (var missing in request.Targets.Where(t => !results.Exists(r => string.Equals(r.Name, t, StringComparison.Ordinal)))) {
      results.Add(new RunTaskResult(missing, RunTaskOutcome.Skipped, 0, "the pass did not run it: no task or step of that name is registered now"));
    }
    return results;
  }

  /// <summary>Done unless a task failed (Failed) or every task refused (Refused).</summary>
  internal static RunRequestStatus StatusOf(IReadOnlyList<RunTaskResult> results) {
    if (results.Any(r => r.Outcome == RunTaskOutcome.Failed)) {
      return RunRequestStatus.Failed;
    }
    return results.Count > 0 && results.All(r => r.Outcome == RunTaskOutcome.Refused) ? RunRequestStatus.Refused : RunRequestStatus.Done;
  }

  private async Task<IReadOnlyList<RunRequest>> _claimAsync(IServiceProvider services, bool waitingForIdleGate, CancellationToken ct) {
    // A claim is the duty holder's, and never taken while the run permit is closed (#2045): asked here, so a caller that
    // forgot to ask cannot claim through a stand-down, a pause or a stop.
    if (!MaintainerDuty.IsThisInstancesTurn(services)
        || services.GetService<IRunRequestStore>() is not { } store
        || services.GetService<IServiceInstanceProvider>() is not { } instance) {
      return [];
    }
    try {
      return await store.ClaimAsync(new RunRequestClaim(instance.InstanceId, StartupDuties.MAINTAINER, waitingForIdleGate,
        _now(services), _options.Lease, Math.Max(1, _options.MaxRequestsPerTick)), ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogStoreFailed(_logger, "claim", ex);
      return [];
    }
  }

  private async Task<IReadOnlyList<RunTaskResult>> _runAsync(IServiceProvider services, RunRequest request, CancellationToken ct) {
    LogRequestStarted(_logger, request.RequestId, request.Kind, request.Targets);
    if (string.Equals(request.Kind, RunRequestKinds.MAINTENANCE, StringComparison.Ordinal)) {
      if (services.GetService<MaintenanceWorker>() is not { } worker) {
        return [new RunTaskResult(RunRequestKinds.MAINTENANCE, RunTaskOutcome.Refused, 0, "no maintenance worker is registered in this host")];
      }
      try {
        return await worker.RunRequestedTasksAsync(services, request.Targets, ct).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // The pass could not start (its coordinator could not be built): the request fails as a whole, by its kind's name.
        LogTaskFailed(_logger, request.RequestId, RunRequestKinds.MAINTENANCE, ex);
        return [new RunTaskResult(RunRequestKinds.MAINTENANCE, RunTaskOutcome.Failed, 0, ex.Message)];
      }
    }
    var actions = services.GetServices<IRunNowAction>().Where(a => string.Equals(a.Kind, request.Kind, StringComparison.Ordinal)).ToList();
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var lease = services.GetRequiredService<IRunRequestStore>();
    var owner = services.GetRequiredService<IServiceInstanceProvider>().InstanceId;
    var results = new List<RunTaskResult>(request.Targets.Count);
    foreach (var name in request.Targets) {
      var started = clock.GetTimestamp();
      var action = actions.Find(a => string.Equals(a.Name, name, StringComparison.Ordinal));
      RunTaskResult result;
      if (action is null) {
        result = new RunTaskResult(name, RunTaskOutcome.Refused, 0, $"no {request.Kind} named '{name}' is registered in this host");
      } else {
        try {
          var outcome = await action.RunAsync(new RunNowActionContext(services, request, clock.GetUtcNow(), ct)).ConfigureAwait(false);
          result = new RunTaskResult(name, outcome.Outcome, _elapsedMs(clock, started), outcome.Detail);
        } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
          // A task's own timeout is its failure; only shutdown stops the request.
          LogTaskFailed(_logger, request.RequestId, name, ex);
          result = new RunTaskResult(name, RunTaskOutcome.Failed, _elapsedMs(clock, started), ex.Message);
        }
      }
      results.Add(result);
      await _renewAsync(lease, request.RequestId, owner, clock.GetUtcNow() + _options.Lease, ct).ConfigureAwait(false);
    }
    return results;
  }

  private async Task _renewAsync(IRunRequestStore store, Guid requestId, Guid owner, DateTimeOffset until, CancellationToken ct) {
    try {
      if (!await store.RenewLeaseAsync(requestId, owner, until, ct).ConfigureAwait(false)) {
        LogLeaseLost(_logger, requestId);
      }
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogStoreFailed(_logger, "lease renewal", ex);
    }
  }

  private async Task _completeAsync(IServiceProvider services, RunRequest request, IReadOnlyList<RunTaskResult> results, CancellationToken ct) {
    var store = services.GetRequiredService<IRunRequestStore>();
    var owner = services.GetRequiredService<IServiceInstanceProvider>().InstanceId;
    var status = StatusOf(results);
    var failed = results.Where(r => r.Outcome == RunTaskOutcome.Failed).Select(r => r.Name).ToList();
    var error = failed.Count > 0 ? $"failed: {string.Join(", ", failed)}" : null;
    IReadOnlyList<RunRequest> ended;
    try {
      ended = await store.CompleteAsync(new RunRequestCompletion(request.RequestId, owner, status, results, error, _now(services)), ct)
        .ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogStoreFailed(_logger, "completion", ex);
      return;
    }
    if (ended.Count == 0) {
      LogLeaseLost(_logger, request.RequestId);
      return;
    }
    LogRequestEnded(_logger, request.RequestId, request.Kind, status, ended.Count - 1);
    foreach (var done in ended.Where(r => r.ReportBack)) {
      await ReportAsync(services, done, _logger).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Publishes <see cref="RunRequestCompleted"/> for an ended request that asked for it. Best-effort: a publish that
  /// fails is logged; the outcome stays readable on the request's row.
  /// </summary>
  internal static async Task ReportAsync(IServiceProvider services, RunRequest request, ILogger logger) {
    if (services.GetService<IDispatcher>() is not { } dispatcher) {
      LogReportNotPublished(logger, request.RequestId, null);
      return;
    }
    var completed = new RunRequestCompleted(request.RequestId, request.Kind, request.Status, request.Results, request.Error,
      services.GetService<IServiceInstanceProvider>()?.ServiceName, request.CompletedAt ?? _now(services));
    try {
      await dispatcher.AsSystem().ForAllTenants().PublishAsync(completed).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogReportNotPublished(logger, request.RequestId, ex);
    }
  }

  private static long _elapsedMs(TimeProvider clock, long started) => (long)clock.GetElapsedTime(started).TotalMilliseconds;

  private static DateTimeOffset _now(IServiceProvider services) => (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

  [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Run request {RequestId} started: {Kind} [{Targets}] (#3290)")]
  static partial void LogRequestStarted(ILogger logger, Guid requestId, string kind, IReadOnlyList<string> targets);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Run request {RequestId} ({Kind}) ended {Status}; {Coalesced} coalesced request(s) ended with it (#3290)")]
  static partial void LogRequestEnded(ILogger logger, Guid requestId, string kind, RunRequestStatus status, int coalesced);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Run request {RequestId}: task '{Task}' failed; the request's other tasks still run, and the failure is recorded on the request (#3290)")]
  static partial void LogTaskFailed(ILogger logger, Guid requestId, string task, Exception exception);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Run request {RequestId}: this instance no longer holds its claim (its lease lapsed and another instance reclaimed it), so its outcome here is not recorded (#3290)")]
  static partial void LogLeaseLost(ILogger logger, Guid requestId);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "The run request store failed during {Operation}; the requests wait for the next tick, and a claimed one is reclaimed once its lease lapses (#3290)")]
  static partial void LogStoreFailed(ILogger logger, string operation, Exception exception);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Run request {RequestId}: the completion event could not be published; the outcome is on the request's row (#3290)")]
  static partial void LogReportNotPublished(ILogger logger, Guid requestId, Exception? exception);
}

/// <summary>
/// The tick step that runs recorded run requests on the duty holder (#3290), on every maintenance tick and ahead of the
/// idle gate. Inert where no run request store is registered.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestExecutorTests.cs</tests>
internal sealed class RunRequestTickStep(RunRequestExecutor executor) : IMaintenanceTickStep {
  /// <summary>The step's name, under which a failure is counted.</summary>
  public const string NAME = "run-requests";

  /// <inheritdoc />
  public string Name => NAME;

  /// <inheritdoc />
  public Task RunTickAsync(MaintenanceTickContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return executor.RunPendingAsync(context.Services, context.CancellationToken);
  }
}
