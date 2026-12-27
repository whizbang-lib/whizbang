// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// A dedicated server whose test process ended without removing it (killed, crashed, timed out) is removed by the next
/// one started on the same machine, and a server whose process is still running is left alone (#3257).
/// </summary>
/// <remarks>
/// <para>
/// A test session removes its server when it ends; a process that is killed never gets there, and the container keeps
/// running with nothing to stop it. One was found still running two hours after its test process was killed.
/// </para>
/// <para>
/// The cases run the sweep a start runs first (<see cref="DedicatedPostgresServer.SweepAbandonedAsync"/>) against
/// containers that are only created, never started: the sweep reads labels and removes, and that is all it needs. They
/// once started a whole server after running stand-ins, and on a loaded build server, where every docker command took a
/// minute or more, that many commands in a row passed the five-minute test timeout (#3301).
/// </para>
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/DedicatedPostgresServer.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("DedicatedPostgresServerSweep")] // every start sweeps the whole host: a sweep in a parallel case removes this case's stand-ins
public class DedicatedPostgresServerSweepTests {
  [Test]
  [Timeout(300000)]
  public async Task TheSweep_RemovesOneWhoseProcessIsGone_AndKeepsOneWhoseProcessIsRunningAsync(
      CancellationToken cancellationToken) {
    var goneProcess = await _theIdOfAProcessThatHasEndedAsync(cancellationToken);
    var abandonedName = _standInName();
    var liveName = _standInName();
    try {
      await Task.WhenAll(
        _createLabeledAsync(abandonedName, $"{Environment.MachineName}:{goneProcess}", cancellationToken),
        _createLabeledAsync(liveName, $"{Environment.MachineName}:{Environment.ProcessId}", cancellationToken));

      await DedicatedPostgresServer.SweepAbandonedAsync(cancellationToken);

      var left = await _standInsLeftAsync(cancellationToken);
      await Assert.That(left).DoesNotContain(abandonedName)
        .Because("its process is gone, so nothing will ever remove it but the next start");
      await Assert.That(left).Contains(liveName)
        .Because("its process is still running and removes it itself");
    } finally {
      await _dockerAsync(allowFailure: true, CancellationToken.None, "rm", "--force", abandonedName, liveName);
    }
  }

  [Test]
  [Timeout(300000)]
  public async Task TheSweep_KeepsOneOwnedByAnotherMachineAsync(CancellationToken cancellationToken) {
    var goneProcess = await _theIdOfAProcessThatHasEndedAsync(cancellationToken);
    var elsewhereName = _standInName();
    try {
      await _createLabeledAsync(elsewhereName, $"another-machine-{TrackedGuid.New().Value:N}:{goneProcess}", cancellationToken);

      await DedicatedPostgresServer.SweepAbandonedAsync(cancellationToken);

      await Assert.That(await _standInsLeftAsync(cancellationToken)).Contains(elsewhereName)
        .Because("a process id means nothing on another machine sharing the Docker host, so it is not ours to judge");
    } finally {
      await _dockerAsync(allowFailure: true, CancellationToken.None, "rm", "--force", elsewhereName);
    }
  }

  /// <summary>
  /// A start sweeps before it runs its own server. The server here is given a setting it refuses, so it never comes up
  /// and the start fails: the abandoned stand-in is gone only if the sweep ran first, not after the server was ready.
  /// </summary>
  [Test]
  [ContainerStartTimeout(300_000)] // a hang guard only: the start ends when the refused server's log ends
  public async Task StartingAServer_SweepsBeforeItRunsItsOwnServerAsync(CancellationToken cancellationToken) {
    var goneProcess = await _theIdOfAProcessThatHasEndedAsync(cancellationToken);
    var abandonedName = _standInName();
    try {
      await _createLabeledAsync(abandonedName, $"{Environment.MachineName}:{goneProcess}", cancellationToken);

      _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => {
        await using var server = await DedicatedPostgresServer.StartAsync(cancellationToken, "whizbang_no_such_setting=on");
      });

      await Assert.That(await _standInsLeftAsync(cancellationToken)).DoesNotContain(abandonedName)
        .Because("the start swept before it ran a server, so a server that never came up still left the host tidied");
    } finally {
      await _dockerAsync(allowFailure: true, CancellationToken.None, "rm", "--force", abandonedName);
    }
  }

  private static async Task<int> _theIdOfAProcessThatHasEndedAsync(CancellationToken cancellationToken) {
    using var process = Process.Start(new ProcessStartInfo(DockerExecutable.PathOrThrow, "--version") {
      RedirectStandardOutput = true,
      UseShellExecute = false,
    })!;
    await process.StandardOutput.ReadToEndAsync(cancellationToken);
    await process.WaitForExitAsync(cancellationToken);
    return process.Id;
  }

  private static string _standInName() => $"whizbang-dedicated-sweep-{TrackedGuid.New().Value:N}";

  /// <summary>
  /// A stand-in carrying the labels a dedicated server gets, created and never started: the sweep lists every container
  /// with the label, whatever its state, and nothing runs in it to stop.
  /// </summary>
  private static Task _createLabeledAsync(string name, string owner, CancellationToken cancellationToken) =>
    _dockerAsync(allowFailure: false, cancellationToken, "create", "--name", name,
      "--label", DedicatedPostgresServer.LABEL, "--label", $"{DedicatedPostgresServer.OWNER_LABEL}={owner}",
      CiImages.Resolve(CiImages.PGVECTOR));

  /// <summary>The names of the stand-ins on the Docker host, in one listing.</summary>
  private static async Task<string[]> _standInsLeftAsync(CancellationToken cancellationToken) =>
    (await _dockerAsync(allowFailure: false, cancellationToken, "ps", "--all", "--filter", $"label={DedicatedPostgresServer.LABEL}",
      "--format", "{{.Names}}"))
      .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

  private static async Task<string> _dockerAsync(bool allowFailure, CancellationToken cancellationToken, params string[] args) {
    var info = new ProcessStartInfo(DockerExecutable.PathOrThrow) {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in args) {
      info.ArgumentList.Add(arg);
    }
    using var process = Process.Start(info)!;
    // Both streams are read while the command runs, so neither pipe can fill and block it.
    var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
    var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
    try {
      await process.WaitForExitAsync(cancellationToken);
    } catch (OperationCanceledException) {
      process.Kill(entireProcessTree: true);
      throw;
    }
    if (process.ExitCode != 0 && !allowFailure) {
      throw new InvalidOperationException($"docker {string.Join(' ', args)} failed: {await error}");
    }
    return await output;
  }
}
