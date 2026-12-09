// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.RunControl;
using Whizbang.Core.Startup;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// #2960: every instance of a service reads one database, so when that database is slow it is slow for every instance at
/// the same moment. Readiness that turned a single unanswered probe into not-ready took the whole fleet out of rotation
/// together, which moves no traffic anywhere and fails every request at the load balancer. A brief slowdown must leave
/// every instance ready (and say Degraded), and a database that is truly down must still turn them not-ready once it has
/// been down for the fault window.
/// </summary>
/// <remarks>
/// Two hosts, each with its own aggregator and the real <c>event-store</c> and <c>roles</c> sources, share one fake
/// database and one fake clock, and are probed over HTTP the way an orchestrator probes them. The clock advances only once
/// every probe in flight has armed its deadline, so no step depends on timing.
/// </remarks>
/// <docs>resilience/managed-resource-health</docs>
[Category("Health")]
[NotInParallel(nameof(SharedDependencySlowdownTests))]
public class SharedDependencySlowdownTests {
  private static readonly TimeSpan _sourceTimeout = new WhizbangHealthOptions().SourceTimeout;
  private static readonly TimeSpan _faultAfter = new WhizbangHealthOptions().FaultAfter;

  [Test]
  public async Task ABriefSlowdown_LeavesEveryInstanceReady_AndRecoveryIsHealthyAsync(CancellationToken cancellationToken) {
    var clock = new ArmSignalClock();
    var database = new SharedDatabase();
    await using var fleet = await Fleet.StartAsync(clock, database, instances: 2, cancellationToken);

    var before = await fleet.ProbeReadinessAsync(advanceBy: null, cancellationToken);
    // Past the roles component's kept read, so the next probe reads the roles from the database again.
    clock.Advance(TimeSpan.FromSeconds(1));
    database.Switch(DatabaseMode.Slow);
    var slow = await fleet.ProbeReadinessAsync(advanceBy: _sourceTimeout, cancellationToken);
    clock.Advance(TimeSpan.FromSeconds(10));
    var stillSlow = await fleet.ProbeReadinessAsync(advanceBy: _sourceTimeout, cancellationToken);
    // The server catches up: the queries it was sitting on answer, and so does every query after them.
    database.Switch(DatabaseMode.Up);
    var after = await fleet.ProbeReadinessAsync(advanceBy: null, cancellationToken);

    foreach (var probe in before.Concat(after)) {
      await Assert.That(probe.Status).IsEqualTo(HttpStatusCode.OK);
      await Assert.That(probe.Body).StartsWith("Healthy");
    }
    foreach (var probe in slow.Concat(stillSlow)) {
      await Assert.That(probe.Status).IsEqualTo(HttpStatusCode.OK)
        .Because("a database slow for less than the fault window must not take the fleet out of rotation: " + probe.Body);
      await Assert.That(probe.Body).StartsWith("Degraded")
        .And.Contains("event-store=Degraded")
        .And.Contains("roles=Degraded");
    }
  }

  [Test]
  [Arguments(DatabaseMode.Refusing)]
  [Arguments(DatabaseMode.BlackHoled)]
  public async Task ADatabaseThatStaysDown_TurnsEveryInstanceNotReady_AfterTheWindowAsync(
      DatabaseMode outage, CancellationToken cancellationToken) {
    var clock = new ArmSignalClock();
    var database = new SharedDatabase();
    await using var fleet = await Fleet.StartAsync(clock, database, instances: 2, cancellationToken);
    // A refused connection answers at once; a black-holed one never answers, so its deadline has to elapse.
    TimeSpan? deadline = outage == DatabaseMode.BlackHoled ? _sourceTimeout : null;

    database.Switch(outage);
    var inside = await fleet.ProbeReadinessAsync(deadline, cancellationToken);
    clock.Advance(_faultAfter);
    var past = await fleet.ProbeReadinessAsync(deadline, cancellationToken);
    var live = await fleet.ProbeLivenessAsync(deadline, cancellationToken);

    foreach (var probe in inside) {
      await Assert.That(probe.Status).IsEqualTo(HttpStatusCode.OK).Because(probe.Body);
      await Assert.That(probe.Body).Contains("event-store=Degraded");
    }
    foreach (var probe in past) {
      await Assert.That(probe.Status).IsEqualTo(HttpStatusCode.ServiceUnavailable)
        .Because("a database down for the whole window is down, and every instance must say so: " + probe.Body);
      await Assert.That(probe.Body).Contains("event-store=Faulted")
        .And.Contains("roles=Degraded");
    }
    foreach (var probe in live) {
      await Assert.That(probe.Status).IsEqualTo(HttpStatusCode.OK)
        .Because("a dependency outage never restarts a pod");
    }
  }

  public enum DatabaseMode {
    Up,
    Slow,
    Refusing,
    BlackHoled,
  }

  private sealed record Probe(HttpStatusCode Status, string Body);

  /// <summary>The database every instance reads, switched between up, slow and down by the test.</summary>
  private sealed class SharedDatabase {
    private readonly Lock _lock = new();
    private DatabaseMode _mode = DatabaseMode.Up;
    private TaskCompletionSource _caughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Switches the server's behavior; leaving <see cref="DatabaseMode.Slow"/> answers every query it was sitting on.</summary>
    public void Switch(DatabaseMode mode) {
      lock (_lock) {
        if (_mode == DatabaseMode.Slow && mode != DatabaseMode.Slow) {
          _caughtUp.SetResult();
          _caughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _mode = mode;
      }
    }

    public async Task QueryAsync(CancellationToken cancellationToken) {
      // A query whose caller already gave up is never sent.
      cancellationToken.ThrowIfCancellationRequested();
      DatabaseMode mode;
      Task caughtUp;
      lock (_lock) {
        mode = _mode;
        caughtUp = _caughtUp.Task;
      }
      switch (mode) {
        case DatabaseMode.Slow:
          // A query on a stalled server waits until the server catches up.
          await caughtUp;
          return;
        case DatabaseMode.Refusing:
          throw new InvalidOperationException("connection refused");
        case DatabaseMode.BlackHoled:
          // No reply ever arrives, and the client does not observe cancellation.
          await new TaskCompletionSource().Task;
          return;
        default:
          return;
      }
    }
  }

  private sealed class RunningLifecycle : IWhizbangLifecycleState {
    public LifecyclePhase Phase => LifecyclePhase.Running;
    public ValueTask AdvanceToAsync(LifecyclePhase phase, CancellationToken cancellationToken) => default;
    public ValueTask FaultAsync(CancellationToken cancellationToken) => default;
  }

  private sealed class DatabaseRoleReader(SharedDatabase database) : IRoleAssignmentReader {
    public async Task<IReadOnlyList<RoleAssignmentSnapshot>> ReadAssignmentsAsync(CancellationToken cancellationToken) {
      await database.QueryAsync(cancellationToken);
      return [];
    }
  }

  /// <summary>
  /// A fake clock that counts the source deadlines armed on it (timers due in <see cref="WhizbangHealthOptions.SourceTimeout"/>),
  /// so a test advances it only once every probe in flight has armed its deadline.
  /// </summary>
  private sealed class ArmSignalClock : FakeTimeProvider {
    private readonly Channel<bool> _signal = Channel.CreateUnbounded<bool>();
    private int _armed;

    public int Armed => Volatile.Read(ref _armed);

    public async Task ArmedAsync(int total, CancellationToken cancellationToken) {
      while (Volatile.Read(ref _armed) < total) {
        _ = await _signal.Reader.ReadAsync(cancellationToken);
      }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      // Registered first and counted after: counted first, a test could advance the clock in between, before the timer
      // existed, and the deadline would then never elapse.
      var timer = base.CreateTimer(callback, state, dueTime, period);
      if (dueTime == _sourceTimeout) {
        Interlocked.Increment(ref _armed);
        _signal.Writer.TryWrite(true);
      }
      return timer;
    }
  }

  /// <summary>Instances of one service, each with its own aggregator, over one database and one clock.</summary>
  private sealed class Fleet(ArmSignalClock clock, IReadOnlyList<(WebApplication App, HttpClient Client)> instances)
      : IAsyncDisposable {
    private const int SOURCES_PER_INSTANCE = 2;

    public static async Task<Fleet> StartAsync(
        ArmSignalClock clock, SharedDatabase database, int instances, CancellationToken cancellationToken) {
      var started = new List<(WebApplication, HttpClient)>();
      for (var i = 0; i < instances; i++) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddWhizbangManagedHealth();
        builder.Services.AddHealthChecks().AddWhizbangManagedHealthChecks();
        var lifecycle = new RunningLifecycle();
        builder.Services.AddSingleton<IWhizbangHealthSource>(ConnectivityHealthSource.AlwaysRequired(
          "event-store",
          async ct => {
            await database.QueryAsync(ct);
            return true;
          },
          lifecycle, "database unreachable"));
        var roles = new RoleAssignmentOptions();
        roles.Roles.Clear();
        // Reads on every probe, as a host whose kept read has aged out does.
        builder.Services.AddSingleton<IWhizbangHealthSource>(new RoleAssignmentHealthSource(
          new DatabaseRoleReader(database), Options.Create(roles), null, clock, TimeSpan.FromTicks(1)));
        var app = builder.Build();
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live"), ResponseWriter = _write });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = r => r.Tags.Contains("ready"), ResponseWriter = _write });
        await app.StartAsync(cancellationToken);
        started.Add((app, app.GetTestClient()));
      }
      return new Fleet(clock, started);
    }

    public Task<Probe[]> ProbeReadinessAsync(TimeSpan? advanceBy, CancellationToken cancellationToken)
      => _probeAsync("/health/ready", advanceBy, cancellationToken);

    public Task<Probe[]> ProbeLivenessAsync(TimeSpan? advanceBy, CancellationToken cancellationToken)
      => _probeAsync("/health/live", advanceBy, cancellationToken);

    /// <summary>
    /// Probes every instance at once. When <paramref name="advanceBy"/> is given, the clock moves by it once every
    /// source on every instance has armed its deadline: the probes then answer at the deadline, together, as a fleet
    /// probed against a slow database does. Without it, every source answers on its own.
    /// </summary>
    private async Task<Probe[]> _probeAsync(string path, TimeSpan? advanceBy, CancellationToken cancellationToken) {
      var armedBefore = clock.Armed;
      var requests = instances.Select(i => _getAsync(i.Client, path, cancellationToken)).ToArray();
      if (advanceBy is { } advance) {
        await clock.ArmedAsync(armedBefore + (instances.Count * SOURCES_PER_INSTANCE), cancellationToken);
        clock.Advance(advance);
      }
      return await Task.WhenAll(requests);
    }

    private static async Task<Probe> _getAsync(HttpClient client, string path, CancellationToken cancellationToken) {
      using var response = await client.GetAsync(path, cancellationToken);
      return new Probe(response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private static Task _write(HttpContext context, HealthReport report) {
      context.Response.ContentType = "text/plain";
      var detail = string.Join("; ", report.Entries.Select(e => $"{e.Key}: {e.Value.Description}"));
      return context.Response.WriteAsync($"{report.Status} | {detail}", Encoding.UTF8);
    }

    public async ValueTask DisposeAsync() {
      foreach (var (app, client) in instances) {
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
      }
    }
  }
}
