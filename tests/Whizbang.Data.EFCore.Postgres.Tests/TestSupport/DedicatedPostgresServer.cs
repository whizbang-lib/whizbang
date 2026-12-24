// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Npgsql;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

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
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Chaos/RoleAssignmentDatabaseRestartChaosTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/CleanupHorizonServerTests.cs</tests>
internal sealed class DedicatedPostgresServer : IAsyncDisposable {
  private static readonly string _image = CiImages.Resolve(CiImages.PGVECTOR);
  private const string USER = "whizbang_user";
  private const string DATABASE = "whizbang_dedicated";

  /// <summary>The label every dedicated server carries, so the sweep finds them.</summary>
  internal const string LABEL = "whizbang.dedicated-postgres";

  /// <summary>The label naming the machine and process that started the server, as <c>machine:process-id</c>.</summary>
  internal const string OWNER_LABEL = "whizbang.dedicated-postgres.owner";
  private readonly string _name = $"whizbang-dedicated-{Guid.NewGuid():N}";
  private readonly string _password = Guid.NewGuid().ToString("N");
  private int _port;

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
  public static async Task<DedicatedPostgresServer> StartAsync(CancellationToken ct, params string[] settings) {
    await SweepAbandonedAsync(ct);
    var server = new DedicatedPostgresServer();
    using (var probe = new TcpListener(IPAddress.Loopback, 0)) {
      probe.Start();
      server._port = ((IPEndPoint)probe.LocalEndpoint).Port;
    }
    string[] run = ["run", "--detach", "--name", server._name,
      "--label", LABEL, "--label", $"{OWNER_LABEL}={Environment.MachineName}:{Environment.ProcessId}",
      "-e", $"POSTGRES_USER={USER}", "-e", $"POSTGRES_PASSWORD={server._password}", "-e", $"POSTGRES_DB={DATABASE}",
      "--publish", $"127.0.0.1:{server._port}:5432", _image];
    _ = await _dockerAsync(ct, [.. run, .. settings.SelectMany(static s => new[] { "-c", s })]);
    try {
      // The image's first start initializes the data directory on a temporary, socket-only server and then starts
      // the real one: ready is the real server's ready line (PostgresLogReadiness).
      await server._waitForLogAsync(null, ct);
    } catch {
      // A server that never came up is still a container; it goes with the failure.
      await server.DisposeAsync();
      throw;
    }
    return server;
  }

  /// <summary>Starts a server within <paramref name="startDeadline"/>.</summary>
  /// <param name="startDeadline">How long the start may take in all.</param>
  /// <param name="timeProvider">The clock the deadline runs on.</param>
  /// <param name="ct">The caller's cancellation.</param>
  /// <param name="settings">Server settings as <c>name=value</c>.</param>
  /// <returns>The running server, which the caller disposes.</returns>
  internal static Task<DedicatedPostgresServer> StartAsync(
      TimeSpan startDeadline, TimeProvider timeProvider, CancellationToken ct, params string[] settings) {
    _ = (startDeadline, timeProvider); // RED: not honored yet
    return StartAsync(ct, settings);
  }

  /// <summary>
  /// Removes the dedicated servers on this Docker host that a process on this machine started and that process is gone.
  /// </summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the sweep is done; it never fails the caller.</returns>
  /// <remarks>
  /// <para>
  /// A test session removes its server when it ends, but a process that is killed (a timeout, a crash, a canceled run)
  /// never gets there, and the container would run until someone removes it by hand. So every start first removes those:
  /// a server whose owner label names this machine and a process id that is no longer running.
  /// </para>
  /// <para>
  /// A server another machine started is left alone, since its process id means nothing here; so is one whose process
  /// is running, which removes its own. A reused process id can only make the sweep keep a server, never remove a live
  /// one. Tidying never fails a test: a Docker error is left for the next start.
  /// </para>
  /// </remarks>
  internal static async Task SweepAbandonedAsync(CancellationToken ct) {
    try {
      var listed = await _dockerAsync(ct, "ps", "--all", "--filter", $"label={LABEL}",
        "--format", $"{{{{.ID}}}} {{{{.Label \"{OWNER_LABEL}\"}}}}");
      var thisMachine = Environment.MachineName + ":";
      foreach (var line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
        var parts = line.Split(' ', 2);
        if (parts.Length == 2 && parts[1].StartsWith(thisMachine, StringComparison.Ordinal)
            && int.TryParse(parts[1][thisMachine.Length..], out var owner) && !_isRunning(owner)) {
          _ = await _dockerAsync(ct, "rm", "--force", parts[0]);
        }
      }
    } catch (InvalidOperationException ex) {
      // Docker refused the listing or the removal; the next start tries again.
      Console.WriteLine($"[DedicatedPostgresServer] Could not remove abandoned dedicated servers: {ex.Message}");
    }
  }

  private static bool _isRunning(int processId) {
    try {
      using var process = Process.GetProcessById(processId);
      return !process.HasExited;
    } catch (ArgumentException) {
      return false;
    }
  }

  /// <summary>Restarts the server and returns once it accepts connections again, on the same address.</summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the server is back.</returns>
  public async Task RestartAsync(CancellationToken ct) {
    _ = await _dockerAsync(ct, "restart", "--time", "5", _name);
    var started = (await _dockerAsync(ct, "inspect", "--format", "{{.State.StartedAt}}", _name)).Trim();
    await _waitForLogAsync(started, ct);
  }

  private async Task _waitForLogAsync(string? since, CancellationToken ct) {
    var args = since is null ? new[] { "logs", "--follow", _name } : ["logs", "--follow", "--since", since, _name];
    using var logs = Process.Start(_startInfo(args)) ?? throw new InvalidOperationException("docker logs did not start");
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var readiness = new PostgresLogReadiness();
    void read(LogStream stream, string? line) {
      if (line is null) {
        return;
      }
      if (readiness.Observe(stream, line)) {
        ready.TrySetResult();
      }
    }
    logs.OutputDataReceived += (_, e) => read(LogStream.StandardOutput, e.Data);
    logs.ErrorDataReceived += (_, e) => read(LogStream.StandardError, e.Data);
    logs.BeginOutputReadLine();
    logs.BeginErrorReadLine();
    try {
      await ready.Task.WaitAsync(ct);
    } finally {
      logs.Kill();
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

  private static async Task<string> _dockerAsync(CancellationToken ct, params string[] args) {
    using var process = Process.Start(_startInfo(args)) ?? throw new InvalidOperationException("docker did not start");
    var output = await process.StandardOutput.ReadToEndAsync(ct);
    var error = await process.StandardError.ReadToEndAsync(ct);
    await process.WaitForExitAsync(ct);
    return process.ExitCode == 0 ? output : throw new InvalidOperationException($"docker {string.Join(' ', args)} failed: {error}");
  }

  /// <summary>Removes the container, whatever state it is in.</summary>
  /// <returns>A task that completes when the container is gone.</returns>
  public async ValueTask DisposeAsync() {
    NpgsqlConnection.ClearAllPools();
    try {
      _ = await _dockerAsync(CancellationToken.None, "rm", "--force", _name);
    } catch (InvalidOperationException) {
      // already gone
    }
  }
}
