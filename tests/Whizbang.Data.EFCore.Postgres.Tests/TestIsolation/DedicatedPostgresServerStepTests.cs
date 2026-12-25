// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// #3313: a dedicated server's start that runs out of time names the one step it was in, how long it had been in it,
/// and the last output that step showed. On a loaded build server a start once spent its whole fifteen minutes and failed
/// with "A task was canceled" and a list of every step it might have been in. The daemon's own events showed the time
/// went to <c>docker run</c> (about thirteen minutes before the container was created and started), leaving the server
/// a minute and a half to initialize; the failure itself said none of that.
/// </summary>
/// <remarks>
/// The docker commands are answered by a stand-in that holds the chosen step until the deadline passes, on a fake clock,
/// so each case is one hang with no daemon and no timing. Each case also shows the server is removed with its data volume
/// (<c>docker rm --force --volumes</c>): the image declares one, and a removal without it left one behind per server,
/// 183 of them (17 GB) on one build server whose disk was 89% full.
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/DedicatedPostgresServer.cs</code-under-test>
[Category("Shard5")]
public class DedicatedPostgresServerStepTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromMinutes(15);
  private static readonly string[][] _theAbandonedOneWithItsVolume = [["rm", "--force", "--volumes", "abandoned-one"]];

  [Test]
  public async Task ADockerRunThatNeverReturns_FailsNamingTheRun_HowLongItRan_AndWhatItLastPrintedAsync() {
    var clock = new FakeTimeProvider();
    var docker = new StandInDocker { HoldPs = true, HoldRun = true };
    docker.RunLines.Add((LogStream.StandardError, "Unable to find image 'pgvector/pgvector:pg17' locally"));
    docker.RunLines.Add((LogStream.StandardError, "pg17: Pulling from pgvector/pgvector"));

    var start = DedicatedPostgresServer.StartAsync(_deadline, clock, docker.RunAsync, CancellationToken.None);
    await docker.Entered("ps");
    clock.Advance(TimeSpan.FromMinutes(5));
    docker.Release("ps");
    await docker.Entered("run");
    clock.Advance(TimeSpan.FromMinutes(10));
    var failure = await Assert.ThrowsAsync<TimeoutException>(async () => await start);

    await Assert.That(failure!.Message).Contains("docker run")
      .Because("the run is the step the start was in when its deadline passed");
    await Assert.That(failure.Message).Contains("for 00:10:00")
      .Because("the sweep took the first five minutes; the run had the rest");
    await Assert.That(failure.Message).Contains("pg17: Pulling from pgvector/pgvector")
      .Because("the run's last words say whether it was pulling the image or waiting on the daemon");
    await Assert.That(failure.Message).DoesNotContain("docker ps")
      .Because("the failure names the one step it was in, not every step it might have been in");
    await Assert.That(docker.RemovedWithItsVolume(docker.ContainerName!)).IsTrue()
      .Because("a run given up on may still create its container, and that goes with its volume");
  }

  [Test]
  public async Task AServerThatNeverWritesItsReadyLine_FailsNamingTheWait_AndTheLastLinesOfItsLogAsync() {
    var clock = new FakeTimeProvider();
    var docker = new StandInDocker { HoldLogs = true };
    // The image's temporary init server: ready on its socket only, which is not ready for a test.
    docker.LogLines.Add((LogStream.StandardError, "LOG:  listening on Unix socket \"/var/run/postgresql/.s.PGSQL.5432\""));
    docker.LogLines.Add((LogStream.StandardError, "LOG:  database system is ready to accept connections"));
    docker.LogLines.Add((LogStream.StandardOutput, "waiting for server to shut down...."));

    var start = DedicatedPostgresServer.StartAsync(_deadline, clock, docker.RunAsync, CancellationToken.None);
    await docker.Entered("logs");
    clock.Advance(_deadline);
    var failure = await Assert.ThrowsAsync<TimeoutException>(async () => await start);

    await Assert.That(failure!.Message).Contains("ready line")
      .Because("the server's first start is the step the start was in");
    await Assert.That(failure.Message).Contains("for 00:15:00");
    await Assert.That(failure.Message).Contains("waiting for server to shut down....")
      .Because("the end of the server's log is what it was doing when the start gave up");
    await Assert.That(docker.RemovedWithItsVolume(docker.ContainerName!)).IsTrue();
  }

  [Test]
  public async Task ASweepThatNeverReturns_FailsNamingTheSweepsCommandAsync() {
    var clock = new FakeTimeProvider();
    var docker = new StandInDocker { HoldPs = true, ReleasePsOnCancel = false };

    var start = DedicatedPostgresServer.StartAsync(_deadline, clock, docker.RunAsync, CancellationToken.None);
    await docker.Entered("ps");
    clock.Advance(_deadline);
    var failure = await Assert.ThrowsAsync<TimeoutException>(async () => await start);

    await Assert.That(failure!.Message).Contains("the sweep").And.Contains("docker ps")
      .Because("the sweep's listing is the step the start was in");
    await Assert.That(failure.Message).Contains("no output")
      .Because("a step that printed nothing says so, rather than leaving the reader to guess");
  }

  [Test]
  public async Task AServerThatComesUp_IsRemovedWithItsVolumeAsync() {
    var docker = new StandInDocker();
    docker.LogLines.Add((LogStream.StandardError, "LOG:  listening on IPv4 address \"0.0.0.0\", port 5432"));
    docker.LogLines.Add((LogStream.StandardError, "LOG:  database system is ready to accept connections"));

    var server = await DedicatedPostgresServer.StartAsync(_deadline, new FakeTimeProvider(), docker.RunAsync, CancellationToken.None);
    await server.DisposeAsync();

    await Assert.That(docker.Removals).IsEquivalentTo([new[] { "rm", "--force", "--volumes", docker.ContainerName! }]);
    await Assert.That(docker.Following).IsEqualTo(0)
      .Because("the log follower is stopped once the ready line is in");
  }

  [Test]
  public async Task AServerWhoseLogEndsBeforeItIsReady_FailsWithTheEndOfItsLogAsync() {
    var docker = new StandInDocker();
    docker.LogLines.Add((LogStream.StandardError, "FATAL:  unrecognized configuration parameter \"whizbang_no_such_setting\""));

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await DedicatedPostgresServer.StartAsync(_deadline, new FakeTimeProvider(), docker.RunAsync, CancellationToken.None));

    await Assert.That(failure!.Message).Contains("stopped before it accepted connections")
      .And.Contains("whizbang_no_such_setting");
  }

  [Test]
  public async Task ARunDockerRefuses_FailsWithDockersErrorAsync() {
    var docker = new StandInDocker { RunExitCode = 125 };
    docker.RunLines.Add((LogStream.StandardError, "docker: Error response from daemon: port is already allocated."));

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await DedicatedPostgresServer.StartAsync(_deadline, new FakeTimeProvider(), docker.RunAsync, CancellationToken.None));

    await Assert.That(failure!.Message).Contains("docker run").And.Contains("port is already allocated");
  }

  [Test]
  public async Task TheSweepRemovesAnAbandonedServerWithItsVolumeAsync() {
    var docker = new StandInDocker { Abandoned = "abandoned-one" };

    await DedicatedPostgresServer.SweepAbandonedAsync(
      async (args, ct) => {
        var output = new List<string>();
        _ = await docker.RunAsync(args, (_, line) => output.Add(line), ct);
        return string.Join('\n', output);
      },
      CancellationToken.None);

    await Assert.That(docker.Removals).IsEquivalentTo(_theAbandonedOneWithItsVolume);
  }

  [Test]
  public async Task ACallerThatCancelsDuringARun_GetsItsCancellation_NotATimeoutAsync() {
    using var caller = new CancellationTokenSource();
    var docker = new StandInDocker { HoldRun = true };

    var start = DedicatedPostgresServer.StartAsync(_deadline, new FakeTimeProvider(), docker.RunAsync, caller.Token);
    await docker.Entered("run");
    await caller.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(async () => await start);
  }

  /// <summary>
  /// Answers the docker commands a start runs. A held command signals it has started and then runs until it is canceled;
  /// every other one answers at once. Each command's lines are reported before it holds or exits.
  /// </summary>
  private sealed class StandInDocker {
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TaskCompletionSource> _entered = [];
    private readonly Dictionary<string, TaskCompletionSource> _released = [];
    private readonly List<string[]> _removals = [];
    private int _following;

    internal bool HoldPs { get; init; }
    internal bool ReleasePsOnCancel { get; init; } = true;
    internal bool HoldRun { get; init; }
    internal bool HoldLogs { get; init; }
    internal int RunExitCode { get; init; }
    internal string? Abandoned { get; init; }
    internal List<(LogStream Stream, string Line)> RunLines { get; } = [];
    internal List<(LogStream Stream, string Line)> LogLines { get; } = [];
    internal string? ContainerName { get; private set; }

    internal IReadOnlyList<string[]> Removals {
      get {
        lock (_lock) {
          return [.. _removals];
        }
      }
    }

    /// <summary>Whether <paramref name="name"/> was removed with <c>docker rm --force --volumes</c>.</summary>
    internal bool RemovedWithItsVolume(string name) =>
      Removals.Any(removal => removal.SequenceEqual(["rm", "--force", "--volumes", name]));

    internal int Following => Volatile.Read(ref _following);

    internal Task Entered(string verb) => _signal(_entered, verb).Task;

    internal void Release(string verb) => _signal(_released, verb).TrySetResult();

    internal async Task<int> RunAsync(IReadOnlyList<string> args, Action<LogStream, string> line, CancellationToken ct) {
      ct.ThrowIfCancellationRequested();
      var verb = args[0];
      _signal(_entered, verb).TrySetResult();
      switch (verb) {
        case "ps":
          if (HoldPs) {
            await _signal(_released, "ps").Task.WaitAsync(ct);
          }
          if (Abandoned is not null) {
            line(LogStream.StandardOutput, $"{Abandoned} {Environment.MachineName}:{int.MaxValue}");
          }
          return 0;
        case "run":
          ContainerName = args[args.ToList().IndexOf("--name") + 1];
          foreach (var (stream, text) in RunLines) {
            line(stream, text);
          }
          if (HoldRun) {
            await new TaskCompletionSource().Task.WaitAsync(ct);
          }
          if (RunExitCode == 0) {
            line(LogStream.StandardOutput, "644ba8e4327b90001c58f7009ecf75135f6fef79f5a2577aa9776eec37538989");
          }
          return RunExitCode;
        case "logs":
          Interlocked.Increment(ref _following);
          try {
            foreach (var (stream, text) in LogLines) {
              line(stream, text);
              ct.ThrowIfCancellationRequested();
            }
            if (HoldLogs) {
              await new TaskCompletionSource().Task.WaitAsync(ct);
            }
            return 0;
          } finally {
            Interlocked.Decrement(ref _following);
          }
        case "rm":
          lock (_lock) {
            _removals.Add([.. args]);
          }
          return 0;
        default:
          throw new InvalidOperationException($"the stand-in does not answer docker {string.Join(' ', args)}");
      }
    }

    private TaskCompletionSource _signal(Dictionary<string, TaskCompletionSource> signals, string verb) {
      lock (_lock) {
        if (!signals.TryGetValue(verb, out var signal)) {
          signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          signals[verb] = signal;
        }
        return signal;
      }
    }
  }
}
