// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Npgsql;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

/// <summary>
/// Runs one docker command: reports each line of its output as it is written, returns its exit code once it has exited,
/// and stops it when <paramref name="ct"/> is canceled, throwing <see cref="OperationCanceledException"/>.
/// </summary>
/// <param name="args">The command's arguments, after <c>docker</c>.</param>
/// <param name="line">Called with each line of output and the stream it came from, as the line is written.</param>
/// <param name="ct">Cancellation token; canceling it stops the command.</param>
/// <returns>The command's exit code.</returns>
internal delegate Task<int> DockerProcess(IReadOnlyList<string> args, Action<LogStream, string> line, CancellationToken ct);

/// <summary>
/// A PostgreSQL server in a container of its own, for a test that must not share a server with the rest of the suite:
/// one that restarts the server, or one whose result depends on what every other session on the server is doing.
/// </summary>
/// <remarks>
/// <para>
/// The container listens on a fixed host port, so a restart keeps its address. Readiness is read from the server's own
/// log ("ready to accept connections"), streamed as it is written, so neither starting nor restarting waits on a guess.
/// </para>
/// <para>
/// The shared container (<see cref="SharedPostgresContainer"/>) is one server for every test process on a machine,
/// and some of its state is the whole server's: a restart takes it from everyone, and the cleanup horizon is held by
/// the oldest transaction in any of its databases (#3257, see <see cref="CleanupHorizonServer"/>). A test that touches
/// such state gets a server here instead.
/// </para>
/// <para>
/// A start that runs out of time names the one step it was in, how long it had been in it, and the last lines that
/// step printed (#3313). The image declares a data volume, so the server is always removed with it
/// (<c>docker rm --force --volumes</c>); a removal without it leaves one behind per server.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Chaos/RoleAssignmentDatabaseRestartChaosTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/CleanupHorizonServerTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/DedicatedPostgresServerStepTests.cs</tests>
internal sealed class DedicatedPostgresServer : IAsyncDisposable {
  private static readonly string _image = CiImages.Resolve(CiImages.PGVECTOR);
  private const string USER = "whizbang_user";
  private const string DATABASE = "whizbang_dedicated";

  /// <summary>The label every dedicated server carries, so the sweep finds them.</summary>
  internal const string LABEL = "whizbang.dedicated-postgres";

  /// <summary>The label naming the machine and process that started the server, as <c>machine:process-id</c>.</summary>
  internal const string OWNER_LABEL = "whizbang.dedicated-postgres.owner";

  /// <summary>How many of the last lines a failed start reports.</summary>
  private const int TAIL_LINES = 20;

  private readonly string _name = $"whizbang-dedicated-{TrackedGuid.New().Value:N}";
  private readonly string _password = Guid.NewGuid().ToString("N");
  private readonly DockerProcess _docker;
  private int _port;

  private DedicatedPostgresServer(DockerProcess docker) {
    _docker = docker;
  }

  /// <summary>The connection string to the server's own database, as its superuser.</summary>
  public string ConnectionString => new NpgsqlConnectionStringBuilder {
    Host = "127.0.0.1",
    Port = _port,
    Username = USER,
    Password = _password,
    Database = DATABASE,
    Timezone = "UTC",
    IncludeErrorDetail = true,
  }.ConnectionString;

  /// <summary>Starts a server and returns once it accepts connections.</summary>
  /// <param name="ct">Cancellation token.</param>
  /// <param name="settings">
  /// Server settings as <c>name=value</c>, each passed to the server as <c>-c name=value</c> when it starts.
  /// </param>
  /// <returns>The running server, which the caller disposes.</returns>
  [WaitsOnContainerStart]
  public static Task<DedicatedPostgresServer> StartAsync(CancellationToken ct, params string[] settings) =>
    // The real start's guard against a hang runs on the real clock; tests of the deadline pass a FakeTimeProvider.
    StartAsync(ReaperFreeContainers.DefaultStartDeadline, TimeProvider.System, ct, settings); // review-checks:allow

  /// <summary>
  /// Starts a server within <paramref name="startDeadline"/>, the sweep, the image pull and the server's first start
  /// included, as <see cref="ReaperFreeContainers"/> bounds a container start.
  /// </summary>
  /// <param name="startDeadline">How long the start may take in all.</param>
  /// <param name="timeProvider">The clock the deadline runs on.</param>
  /// <param name="ct">The caller's cancellation, rethrown as it is.</param>
  /// <param name="settings">Server settings as <c>name=value</c>.</param>
  /// <returns>The running server, which the caller disposes.</returns>
  internal static Task<DedicatedPostgresServer> StartAsync(
      TimeSpan startDeadline, TimeProvider timeProvider, CancellationToken ct, params string[] settings) =>
    StartAsync(startDeadline, timeProvider, RunDockerAsync, ct, settings);

  /// <summary>
  /// <see cref="StartAsync(TimeSpan, TimeProvider, CancellationToken, string[])"/> with the docker commands run by
  /// <paramref name="docker"/>, so a test can hold any one of them as a stalled daemon does.
  /// </summary>
  /// <param name="startDeadline">How long the start may take in all.</param>
  /// <param name="timeProvider">The clock the deadline and each step's time run on.</param>
  /// <param name="docker">Runs each docker command.</param>
  /// <param name="ct">The caller's cancellation, rethrown as it is.</param>
  /// <param name="settings">Server settings as <c>name=value</c>.</param>
  /// <returns>The running server, which the caller disposes.</returns>
  /// <exception cref="TimeoutException">
  /// The deadline passed; the message names the server, the step it was in, how long it had been in it, and the last
  /// lines that step printed.
  /// </exception>
  /// <exception cref="InvalidOperationException">A docker command failed, or the server stopped before it was ready.</exception>
  internal static async Task<DedicatedPostgresServer> StartAsync(
      TimeSpan startDeadline, TimeProvider timeProvider, DockerProcess docker, CancellationToken ct, params string[] settings) {
    var server = new DedicatedPostgresServer(docker);
    var progress = new StartProgress(timeProvider);
    using var expiry = new CancellationTokenSource(startDeadline, timeProvider);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
    try {
      await SweepAbandonedAsync(
        (args, cancel) => {
          progress.Begin($"the sweep of abandoned dedicated servers, running docker {string.Join(' ', args)}");
          return _outputOfAsync(docker, args, progress, cancel);
        },
        deadline.Token);
      using (var probe = new TcpListener(IPAddress.Loopback, 0)) {
        probe.Start();
        server._port = ((IPEndPoint)probe.LocalEndpoint).Port;
      }
      string[] run = ["run", "--detach", "--name", server._name,
        "--label", LABEL, "--label", $"{OWNER_LABEL}={Environment.MachineName}:{Environment.ProcessId}",
        "-e", $"POSTGRES_USER={USER}", "-e", $"POSTGRES_PASSWORD={server._password}", "-e", $"POSTGRES_DB={DATABASE}",
        "--publish", $"127.0.0.1:{server._port}:5432", _image];
      progress.Begin($"running the container with docker run (which pulls {_image} first if this host lacks it)");
      _ = await _outputOfAsync(docker, [.. run, .. settings.SelectMany(static s => new[] { "-c", s })], progress, deadline.Token);
      // The image's first start initializes the data directory on a temporary, socket-only server and then starts
      // the real one: ready is the real server's ready line (PostgresLogReadiness).
      progress.Begin("the server's first start, following docker logs for its ready line");
      await server._waitForLogAsync(null, progress, deadline.Token);
      return server;
    } catch (Exception failure) {
      // What the step had seen, before the removal below runs commands of its own.
      var where = progress.Describe();
      // A server that never came up is still a container, or a docker run that was killed may still create one under
      // this name: it goes with the failure. The removal runs without the start's token, which may have passed.
      await server.DisposeAsync();
      if (ct.IsCancellationRequested) {
        throw;
      }
      if (expiry.IsCancellationRequested) {
        throw new TimeoutException(
          $"The dedicated PostgreSQL server {server._name} did not start and accept connections within {startDeadline}: "
          + where, failure);
      }
      throw;
    }
  }

  /// <summary>
  /// Removes the dedicated servers on this Docker host that a process on this machine started and that process is gone.
  /// </summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the sweep is done.</returns>
  /// <remarks>
  /// <para>
  /// A test session removes its server when it ends, but a process that is killed (a timeout, a crash, a canceled run)
  /// never gets there, and the container would run until someone removes it by hand. So every start first removes those:
  /// a server whose owner label names this machine and a process id that is no longer running.
  /// </para>
  /// <para>
  /// A server another machine started is left alone, since its process id means nothing here; so is one whose process
  /// is running, which removes its own. A reused process id can only make the sweep keep a server, never remove a live
  /// one. Every start on a Docker host sweeps it, so test processes sharing a build server sweep the same servers at once:
  /// each removal is handled on its own, a container another sweep is removing or has removed counts as handled, and any
  /// other refusal fails the sweep, naming the container, once every other one has been tried (#3301). A refused listing
  /// is left for the next start.
  /// </para>
  /// </remarks>
  internal static Task SweepAbandonedAsync(CancellationToken ct) =>
    SweepAbandonedAsync((args, cancel) => _outputOfAsync(RunDockerAsync, args, progress: null, cancel), ct);

  /// <summary>
  /// <see cref="SweepAbandonedAsync(CancellationToken)"/> with the docker commands run by <paramref name="docker"/>, so a
  /// test can answer them as a busy host does.
  /// </summary>
  /// <param name="docker">Runs one docker command and returns its standard output, or throws
  /// <see cref="InvalidOperationException"/> with its error.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the sweep is done.</returns>
  /// <exception cref="InvalidOperationException">
  /// Docker refused to remove an abandoned server for a reason other than its being removed already; every other one has
  /// been tried first, and the message names each it refused.
  /// </exception>
  internal static async Task SweepAbandonedAsync(Func<string[], CancellationToken, Task<string>> docker, CancellationToken ct) {
    string listed;
    try {
      listed = await docker(["ps", "--all", "--filter", $"label={LABEL}",
        "--format", $"{{{{.ID}}}} {{{{.Label \"{OWNER_LABEL}\"}}}}"], ct);
    } catch (InvalidOperationException ex) {
      // Docker refused the listing; the next start lists again.
      Console.WriteLine($"[DedicatedPostgresServer] Could not list abandoned dedicated servers: {ex.Message}");
      return;
    }
    var thisMachine = Environment.MachineName + ":";
    var refused = new List<string>();
    foreach (var line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
      var parts = line.Split(' ', 2);
      if (parts.Length == 2 && parts[1].StartsWith(thisMachine, StringComparison.Ordinal)
          && int.TryParse(parts[1][thisMachine.Length..], out var owner) && !_isRunning(owner)) {
        try {
          _ = await docker(["rm", "--force", "--volumes", parts[0]], ct);
        } catch (InvalidOperationException ex) when (_isBeingRemovedElsewhere(ex)) {
          // Another start's sweep on this host is removing it, or has: it is handled.
          Debug.WriteLine($"[DedicatedPostgresServer] {parts[0]} is already being removed: {ex.Message}");
        } catch (InvalidOperationException ex) {
          refused.Add($"{parts[0]}: {ex.Message}");
        }
      }
    }
    if (refused.Count > 0) {
      throw new InvalidOperationException(
        "Docker refused to remove abandoned dedicated servers: " + string.Join("; ", refused));
    }
  }

  /// <summary>
  /// Whether a refused removal means another sweep has the container: it is removing it, or it is gone.
  /// </summary>
  private static bool _isBeingRemovedElsewhere(InvalidOperationException refusal) =>
    refusal.Message.Contains("is already in progress", StringComparison.OrdinalIgnoreCase)
    || refusal.Message.Contains("No such container", StringComparison.OrdinalIgnoreCase);

  private static bool _isRunning(int processId) {
    try {
      using var process = Process.GetProcessById(processId);
      return !process.HasExited;
    } catch (ArgumentException) {
      return false;
    }
  }

  /// <summary>Runs a command inside the server's container, as its root user, and returns its standard output.</summary>
  /// <param name="ct">Cancellation token.</param>
  /// <param name="command">The command and its arguments.</param>
  /// <returns>What it printed.</returns>
  /// <exception cref="InvalidOperationException">The command failed; the message carries its standard error.</exception>
  public Task<string> ExecuteAsync(CancellationToken ct, params string[] command) =>
    _outputOfAsync(_docker, ["exec", "--user", "root", _name, .. command], progress: null, ct);

  /// <summary>Restarts the server and returns once it accepts connections again, on the same address.</summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the server is back.</returns>
  public async Task RestartAsync(CancellationToken ct) {
    _ = await _outputOfAsync(_docker, ["restart", "--time", "5", _name], progress: null, ct);
    await _waitUntilStartedAsync(ct);
  }

  /// <summary>Stops the server and leaves it stopped: nothing listens on its address when this returns.</summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the server is down.</returns>
  public Task StopAsync(CancellationToken ct) =>
    _outputOfAsync(_docker, ["stop", "--time", "5", _name], progress: null, ct);

  /// <summary>Starts a stopped server and returns once it accepts connections again, on the same address, with its data.</summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the server is back.</returns>
  public async Task StartAgainAsync(CancellationToken ct) {
    _ = await _outputOfAsync(_docker, ["start", _name], progress: null, ct);
    await _waitUntilStartedAsync(ct);
  }

  private async Task _waitUntilStartedAsync(CancellationToken ct) {
    var started = (await _outputOfAsync(_docker, ["inspect", "--format", "{{.State.StartedAt}}", _name], progress: null, ct)).Trim();
    await _waitForLogAsync(started, progress: null, ct);
  }

  /// <summary>
  /// Follows the server's log until it shows the server accepting connections (<see cref="PostgresLogReadiness"/>), and
  /// then stops following it. A log that ends first, because the server stopped, fails the wait with the end of that log.
  /// </summary>
  private async Task _waitForLogAsync(string? since, StartProgress? progress, CancellationToken ct) {
    string[] args = since is null ? ["logs", "--follow", _name] : ["logs", "--follow", "--since", since, _name];
    var readiness = new PostgresLogReadiness();
    var tail = new Queue<string>();
    var ready = false;
    using var follow = CancellationTokenSource.CreateLinkedTokenSource(ct);
    void read(LogStream stream, string line) {
      progress?.Saw(line);
      bool nowReady;
      lock (tail) {
        tail.Enqueue(line);
        if (tail.Count > TAIL_LINES) {
          _ = tail.Dequeue();
        }
        nowReady = !ready && readiness.Observe(stream, line);
        ready |= nowReady;
      }
      if (nowReady) {
        // Ready: the follower has nothing more to say that the start needs.
        follow.Cancel();
      }
    }
    try {
      _ = await _docker(args, read, follow.Token);
    } catch (OperationCanceledException) when (isReady()) {
      return;
    }
    if (isReady()) {
      return;
    }
    lock (tail) {
      throw new InvalidOperationException(
        $"The dedicated PostgreSQL server {_name} stopped before it accepted connections; the end of its log:"
        + Environment.NewLine + string.Join(Environment.NewLine, tail));
    }

    bool isReady() {
      lock (tail) {
        return ready;
      }
    }
  }

  /// <summary>
  /// Runs a docker command to its exit and returns its standard output; a failure throws
  /// <see cref="InvalidOperationException"/> with its standard error.
  /// </summary>
  private static async Task<string> _outputOfAsync(
      DockerProcess docker, IReadOnlyList<string> args, StartProgress? progress, CancellationToken ct) {
    var output = new List<string>();
    var error = new List<string>();
    var exitCode = await docker(args, (stream, line) => {
      progress?.Saw(line);
      var lines = stream == LogStream.StandardOutput ? output : error;
      lock (lines) {
        lines.Add(line);
      }
    }, ct);
    if (exitCode == 0) {
      lock (output) {
        return string.Join('\n', output);
      }
    }
    lock (error) {
      throw new InvalidOperationException($"docker {string.Join(' ', args)} failed: {string.Join('\n', error)}");
    }
  }

  /// <summary>
  /// The real <see cref="DockerProcess"/>: the <c>docker</c> command. Both streams are read while it runs, so neither pipe
  /// can fill and block it, and a canceled wait kills it, since a docker command left running after its start gave up
  /// still acts on the daemon. The wait ends at the cancellation, not when the killed command's pipes close.
  /// </summary>
  internal static async Task<int> RunDockerAsync(IReadOnlyList<string> args, Action<LogStream, string> line, CancellationToken ct) {
    ct.ThrowIfCancellationRequested();
    using var process = Process.Start(_startInfo(args)) ?? throw new InvalidOperationException("docker did not start");
    await using var kill = ct.Register(static state => _kill((Process)state!), process);
    var output = _pumpAsync(process.StandardOutput, LogStream.StandardOutput, line);
    var error = _pumpAsync(process.StandardError, LogStream.StandardError, line);
    await Task.WhenAll(output, error).WaitAsync(ct);
    await process.WaitForExitAsync(ct);
    return process.ExitCode;
  }

  private static async Task _pumpAsync(StreamReader reader, LogStream stream, Action<LogStream, string> line) {
    while (await reader.ReadLineAsync(CancellationToken.None) is { } text) {
      line(stream, text);
    }
  }

  private static void _kill(Process process) {
    try {
      process.Kill(entireProcessTree: true);
    } catch (InvalidOperationException) {
      // It has exited already.
    }
  }

  private static ProcessStartInfo _startInfo(IEnumerable<string> args) {
    var info = new ProcessStartInfo {
      FileName = DockerExecutable.PathOrThrow,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
    };
    foreach (var arg in args) {
      info.ArgumentList.Add(arg);
    }
    return info;
  }

  /// <summary>Removes the container and its data volume, whatever state it is in.</summary>
  /// <returns>A task that completes when the container is gone.</returns>
  public async ValueTask DisposeAsync() {
    NpgsqlConnection.ClearAllPools();
    try {
      _ = await _outputOfAsync(_docker, ["rm", "--force", "--volumes", _name], progress: null, CancellationToken.None);
    } catch (InvalidOperationException) {
      // already gone
    }
  }

  /// <summary>The step a start is in, when it began, and the last lines it printed.</summary>
  private sealed class StartProgress(TimeProvider timeProvider) {
    private readonly Lock _lock = new();
    private readonly Queue<string> _seen = new();
    private string _step = "starting";
    private long _began = timeProvider.GetTimestamp();

    internal void Begin(string step) {
      lock (_lock) {
        _step = step;
        _began = timeProvider.GetTimestamp();
        _seen.Clear();
      }
    }

    internal void Saw(string line) {
      lock (_lock) {
        _seen.Enqueue(line);
        if (_seen.Count > TAIL_LINES) {
          _ = _seen.Dequeue();
        }
      }
    }

    internal string Describe() {
      lock (_lock) {
        var elapsed = timeProvider.GetElapsedTime(_began);
        var seen = _seen.Count == 0
          ? "It had printed no output."
          : "The last it printed:" + Environment.NewLine + string.Join(Environment.NewLine, _seen);
        return $"it was in {_step}, for {elapsed}. {seen}";
      }
    }
  }
}
