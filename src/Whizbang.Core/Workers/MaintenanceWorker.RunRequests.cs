// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// RED stub (#3290): the behavior lands in the GREEN commit.
#pragma warning disable CA1822, S2325, RCS1163, RCS1213, S1144, IDE0060, S1172, CA1823, IDE0052, S4136, CS0067, RCS1175, IDE0051, S3241, CA1801, CS1591, S1186

using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Workers;

/// <summary>#3290: the maintenance worker's part in on-demand runs. Not yet implemented.</summary>
public sealed partial class MaintenanceWorker {
  internal const string MAINTENANCE_STEPS_TASK = "maintenance_steps";

  internal const string HEAVY_STEP_PUT_OFF = "not yet implemented";

  /// <summary>The names of the cycle's built-in tasks.</summary>
  public static IReadOnlyList<string> TaskNames { get; } = [];

  /// <summary>Wakes the worker for a request tick now.</summary>
  public void RequestImmediateTick() { }

  internal bool RequestTickPending => false;

  /// <summary>Raised after each request tick.</summary>
  public event Action? RequestTickCompleted;

  private ISignalSubscription? _subscribeToRunRequests() => null;

  private Task _waitForNextTickAsync(TimeSpan interval, CancellationToken ct) => DelayAsync(interval, ct);

  internal Task RunRequestedTickAsync(CancellationToken ct) {
    RequestTickCompleted?.Invoke();
    return Task.CompletedTask;
  }

  private Task _runPassWithWaitingRequestsAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, MaintenanceRunAdmission admission, CancellationToken ct) =>
    _runMaintenanceCycleAsync(coordinator, sp, admission, ct);

  internal Task<IReadOnlyList<RunTaskResult>> RunRequestedTasksAsync(
      IServiceProvider sp, IReadOnlyList<string> targets, CancellationToken ct) => Task.FromResult<IReadOnlyList<RunTaskResult>>([]);
}

/// <summary>What one pass ran, for the run requests it serves (#3290).</summary>
internal sealed class MaintenancePassRecorder(IReadOnlyCollection<string>? only, bool onDemand, TimeProvider clock) {
  private readonly HashSet<string>? _only = only is null ? null : new(only, StringComparer.Ordinal);
  public bool OnDemand { get; } = onDemand;
  public List<RunTaskResult> Results { get; } = [];
  public bool Runs(string name) => _only?.Contains(name) != false;
  public long Start() => clock.GetTimestamp();
  public void Record(string name, long started, RunTaskOutcome outcome, string? detail = null) =>
    Results.Add(new RunTaskResult(name, outcome, 0, detail));
}
