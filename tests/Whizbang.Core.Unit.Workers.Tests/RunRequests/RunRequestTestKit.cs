// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Tests.Perspectives;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// The run request store's contract kept in memory (#3290), for the unit tests of the intake, the executor and the
/// maintenance worker. The Postgres store is held to the same contract by the SQL tests.
/// </summary>
internal sealed class InMemoryRunRequestStore : IRunRequestStore {
  private readonly List<RunRequest> _rows = [];

  public IReadOnlyList<RunRequest> Rows => _rows;
  public int Doorbells { get; private set; }
  public bool FailClaims { get; set; }
  public bool FailReads { get; set; }
  public bool FailCompletions { get; set; }
  public bool FailRenewals { get; set; }
  public int Renewals { get; private set; }

  /// <summary>Called with each claim, before it is taken.</summary>
  public Action<RunRequestClaim>? Claiming { get; set; }

  public RunRequest Row(Guid requestId) => _rows.Single(r => r.RequestId == requestId);

  public Task<RunRequestSubmitted> SubmitAsync(RunRequestSubmission submission, DateTimeOffset now, CancellationToken cancellationToken) {
    var existing = _rows.Find(r => r.RequestId == submission.RequestId);
    if (existing is not null) {
      return Task.FromResult(new RunRequestSubmitted(existing, Recorded: false));
    }
    var row = new RunRequest {
      RequestId = submission.RequestId,
      Kind = submission.Kind,
      TargetRole = submission.TargetRole,
      Targets = submission.Targets,
      OriginServiceId = submission.OriginServiceId,
      SkipIdleGate = submission.SkipIdleGate,
      WaitsForIdleGate = submission.WaitsForIdleGate,
      ReportBack = submission.ReportBack,
      Reason = submission.Reason,
      RequestedBy = submission.RequestedBy,
      RequestedAt = now,
    };
    if (submission.RefusedBecause is { } reason) {
      row = row with { Status = RunRequestStatus.Refused, CompletedAt = now, Error = reason };
    } else {
      var primary = _rows.Find(r => r.CoalescedInto is null && r.Kind == row.Kind && r.TargetRole == row.TargetRole
        && r.Status is RunRequestStatus.Pending or RunRequestStatus.Running && r.Targets.SequenceEqual(row.Targets)
        && r.OriginServiceId == row.OriginServiceId && r.SkipIdleGate == row.SkipIdleGate);
      row = primary is null ? row : row with { CoalescedInto = primary.RequestId, Status = primary.Status };
      if (primary is null) {
        Doorbells++;
      }
    }
    _rows.Add(row);
    return Task.FromResult(new RunRequestSubmitted(row, Recorded: true));
  }

  public Task<IReadOnlyList<RunRequest>> ClaimAsync(RunRequestClaim claim, CancellationToken cancellationToken) {
    Claiming?.Invoke(claim);
    if (FailClaims) {
      throw new InvalidOperationException("the store is unreachable");
    }
    var picked = _open(claim.TargetRole, claim.WaitingForIdleGate, claim.Now).Take(Math.Max(1, claim.MaxRequests)).ToList();
    var claimed = new List<RunRequest>();
    foreach (var row in picked) {
      var running = row with { Status = RunRequestStatus.Running, ClaimedBy = claim.Owner, StartedAt = claim.Now, LeaseUntil = claim.Now + claim.Lease };
      _replace(running);
      claimed.Add(running);
      foreach (var follower in _rows.Where(f => f.CoalescedInto == row.RequestId).ToList()) {
        _replace(follower with { Status = RunRequestStatus.Running, ClaimedBy = claim.Owner, StartedAt = claim.Now });
      }
    }
    return Task.FromResult<IReadOnlyList<RunRequest>>(claimed);
  }

  public Task<bool> AnyWaitingAsync(string targetRole, bool waitingForIdleGate, DateTimeOffset now, CancellationToken cancellationToken) {
    if (FailReads) {
      throw new InvalidOperationException("the store is unreachable");
    }
    return Task.FromResult(_open(targetRole, waitingForIdleGate, now).Any());
  }

  public Task<bool> RenewLeaseAsync(Guid requestId, Guid owner, DateTimeOffset leaseUntil, CancellationToken cancellationToken) {
    if (FailRenewals) {
      throw new InvalidOperationException("the store is unreachable");
    }
    Renewals++;
    var row = _rows.Find(r => r.RequestId == requestId && r.ClaimedBy == owner && r.Status == RunRequestStatus.Running);
    if (row is null) {
      return Task.FromResult(false);
    }
    _replace(row with { LeaseUntil = leaseUntil });
    return Task.FromResult(true);
  }

  public Task<IReadOnlyList<RunRequest>> CompleteAsync(RunRequestCompletion completion, CancellationToken cancellationToken) {
    if (FailCompletions) {
      throw new InvalidOperationException("the store is unreachable");
    }
    var row = _rows.Find(r => r.RequestId == completion.RequestId && r.ClaimedBy == completion.Owner && r.Status == RunRequestStatus.Running);
    if (row is null) {
      return Task.FromResult<IReadOnlyList<RunRequest>>([]);
    }
    List<RunRequest> ended = [];
    foreach (var target in new[] { row }.Concat(_rows.Where(f => f.CoalescedInto == row.RequestId)).ToList()) {
      var done = target with {
        Status = completion.Status,
        Results = completion.Results,
        Error = completion.Error,
        CompletedAt = completion.Now,
        LeaseUntil = null,
        ClaimedBy = completion.Owner,
      };
      _replace(done);
      ended.Add(done);
    }
    return Task.FromResult<IReadOnlyList<RunRequest>>(ended);
  }

  public Task<RunRequest?> GetAsync(Guid requestId, CancellationToken cancellationToken) =>
    Task.FromResult(_rows.Find(r => r.RequestId == requestId));

  private IEnumerable<RunRequest> _open(string role, bool waits, DateTimeOffset now) =>
    _rows.Where(r => r.TargetRole == role && r.WaitsForIdleGate == waits && r.CoalescedInto is null
        && (r.Status == RunRequestStatus.Pending || (r.Status == RunRequestStatus.Running && r.LeaseUntil < now)))
      .OrderBy(r => r.RequestedAt).ThenBy(r => r.RequestId);

  private void _replace(RunRequest row) => _rows[_rows.FindIndex(r => r.RequestId == row.RequestId)] = row;
}

/// <summary>A fixed instance, so a claim's owner is known.</summary>
internal sealed class FixedInstance(Guid instanceId, string serviceName = "run-request-service") : IServiceInstanceProvider {
  public Guid InstanceId { get; } = instanceId;
  public string ServiceName { get; } = serviceName;
  public string HostName => "run-request-host";
  public int ProcessId => 1;
  public ServiceInstanceInfo ToInfo() => new() { ServiceName = ServiceName, InstanceId = InstanceId, HostName = HostName, ProcessId = ProcessId };
}

/// <summary>A coordinator whose backlog is whatever the test says, for the idle gate.</summary>
internal sealed class BacklogCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
  public ServiceBacklog? Backlog { get; set; } = new();

  public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(Backlog);
}

/// <summary>Records what each run-request test step saw.</summary>
internal sealed class StepJournal {
  public List<string> Ran { get; } = [];
  public List<MaintenanceRunContext> Contexts { get; } = [];
}

internal sealed class AlphaStep(StepJournal journal) : IMaintenanceStep {
  public const string NAME = "alpha-step";
  public string Name => NAME;
  public Task RunAsync(MaintenanceRunContext context) {
    journal.Ran.Add(NAME);
    journal.Contexts.Add(context);
    return Task.CompletedTask;
  }
}

internal sealed class BetaStep(StepJournal journal) : IMaintenanceStep {
  public const string NAME = "beta-step";
  public string Name => NAME;
  public Task RunAsync(MaintenanceRunContext context) {
    journal.Ran.Add(NAME);
    return Task.CompletedTask;
  }
}

internal sealed class FailingStep(StepJournal journal) : IMaintenanceStep {
  public const string NAME = "failing-step";
  public string Name => NAME;
  public Task RunAsync(MaintenanceRunContext context) {
    journal.Ran.Add(NAME);
    throw new InvalidOperationException("the failing step failed");
  }
}

/// <summary>A heavy step the server-wide admission defers, so its run is put off by its own precondition.</summary>
internal sealed class DeferredHeavyStep(StepJournal journal) : IHeavyMaintenanceStep {
  public const string NAME = "deferred-heavy-step";
  public string Name => NAME;
  public string HeavyWorkKind => "test-heavy";
  public Task RunAsync(MaintenanceRunContext context) {
    journal.Ran.Add(NAME);
    return Task.CompletedTask;
  }
}

internal sealed class RefusingHeavyAdmission : IHeavyWorkAdmission {
  public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) =>
    Task.FromResult<IAsyncDisposable?>(null);
}

/// <summary>A logger that keeps every entry, for any category.</summary>
internal sealed class EntryLogger<T> : ILogger<T> {
  public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

  /// <summary>Called with each entry's message as it is written.</summary>
  public Action<string>? OnEntry { get; set; }
  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
  public bool IsEnabled(LogLevel logLevel) => true;
  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
    var message = formatter(state, exception);
    Entries.Add((logLevel, message, exception));
    OnEntry?.Invoke(message);
  }
  public bool Saw(string text) => Entries.Exists(e => e.Message.Contains(text, StringComparison.Ordinal));
}

/// <summary>
/// One service's run-request plumbing, wired the way <c>AddWhizbang</c> and a Postgres driver wire it, over the in-memory
/// store: the intake, the executor and tick step, and a maintenance worker on a fake clock.
/// </summary>
internal sealed class RunRequestHost : IAsyncDisposable {
  public static readonly DateTimeOffset Start = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

  public FakeTimeProvider Clock { get; } = new(Start);
  public InMemoryRunRequestStore Store { get; }
  public BacklogCoordinator Coordinator { get; } = new();
  public StepJournal Journal { get; } = new();
  public RebuildEventDispatcherDouble Dispatcher { get; }
  public EntryLogger<MaintenanceWorker> WorkerLogger { get; } = new();
  public EntryLogger<RunRequestExecutor> ExecutorLogger { get; } = new();
  public EntryLogger<RunRequestIntake> IntakeLogger { get; } = new();
  public ServiceProvider Provider { get; }
  public MaintenanceWorker Worker { get; }
  public HousekeepingCoordinator? Housekeeping { get; }
  public Guid InstanceId { get; }

  public RunRequestHost(
      Action<IServiceCollection>? register = null, bool withHousekeeping = false, InMemoryRunRequestStore? store = null,
      Guid? instanceId = null, bool publishFails = false, Dictionary<string, string?>? configuration = null, bool withClock = true) {
    Store = store ?? new InMemoryRunRequestStore();
    InstanceId = instanceId ?? Guid.Parse("01000000-0000-0000-0000-0000000000a1");
    Dispatcher = new RebuildEventDispatcherDouble(throwOnPublish: publishFails);
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build());
    if (withClock) {
      services.AddSingleton<TimeProvider>(Clock);
    }
    services.AddSingleton<IWorkCoordinator>(Coordinator);
    services.AddSingleton<IServiceInstanceProvider>(new FixedInstance(InstanceId));
    services.AddSingleton<IRunRequestStore>(Store);
    services.AddSingleton<IDispatcher>(Dispatcher);
    services.AddSingleton(Journal);
    services.AddSingleton<ILogger<RunRequestExecutor>>(ExecutorLogger);
    services.AddSingleton<ILogger<RunRequestIntake>>(IntakeLogger);
    services.AddWhizbangRunRequests();
    register?.Invoke(services);
    Housekeeping = withHousekeeping
      ? new HousekeepingCoordinator(
        new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero, MaxDeferral = TimeSpan.FromHours(1) }, Clock)
      : null;
    services.AddSingleton(sp => new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, StuckRowSentinelEnabled = false }),
      WorkerLogger,
      housekeeping: Housekeeping));
    Provider = services.BuildServiceProvider();
    Worker = Provider.GetRequiredService<MaintenanceWorker>();
  }

  public RunRequestIntake Intake => Provider.GetRequiredService<RunRequestIntake>();
  public RunRequestExecutor Executor => Provider.GetRequiredService<RunRequestExecutor>();

  /// <summary>Records a submission through the intake.</summary>
  public async Task<RunRequest> SubmitAsync(RunRequestSubmission submission) =>
    (await Intake.SubmitAsync(submission, CancellationToken.None))!.Request;

  /// <summary>Runs the requests that run at once, as the tick step does on the duty holder.</summary>
  public async Task<int> RunPendingAsync() {
    await using var scope = Provider.CreateAsyncScope();
    return await Executor.RunPendingAsync(scope.ServiceProvider, CancellationToken.None);
  }

  public IReadOnlyList<RunRequestCompleted> Completions => [.. Dispatcher.Published.OfType<RunRequestCompleted>()];

  public static RunRequestSubmission Maintenance(Guid id, params string[] targets) =>
    new() { RequestId = id, Kind = RunRequestKinds.MAINTENANCE, Targets = targets };

  public static RunRequestSubmission Integrity(Guid id, params string[] targets) =>
    new() { RequestId = id, Kind = RunRequestKinds.INTEGRITY, Targets = targets };

  public ValueTask DisposeAsync() => Provider.DisposeAsync();
}
