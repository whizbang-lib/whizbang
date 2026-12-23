// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// A dedicated server whose test process ended without removing it (killed, crashed, timed out) is removed by the next
/// one started on the same machine, and a server whose process is still running is left alone (#3257).
/// </summary>
/// <remarks>
/// A test session removes its server when it ends; a process that is killed never gets there, and the container keeps
/// running with nothing to stop it. One was found still running two hours after its test process was killed.
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/DedicatedPostgresServer.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class DedicatedPostgresServerSweepTests {
  [Test]
  [Timeout(300000)]
  public async Task StartingAServer_RemovesOneWhoseProcessIsGone_AndKeepsOneWhoseProcessIsRunningAsync(
      CancellationToken cancellationToken) {
    var goneProcess = await _theIdOfAProcessThatHasEndedAsync(cancellationToken);
    var abandoned = await _runLabeledAsync($"{Environment.MachineName}:{goneProcess}", cancellationToken);
    var live = await _runLabeledAsync($"{Environment.MachineName}:{Environment.ProcessId}", cancellationToken);
    try {
      await using var server = await DedicatedPostgresServer.StartAsync(cancellationToken);

      await Assert.That(await _existsAsync(abandoned, cancellationToken)).IsFalse()
        .Because("its process is gone, so nothing will ever remove it but the next start");
      await Assert.That(await _existsAsync(live, cancellationToken)).IsTrue()
        .Because("its process is still running and removes it itself");
    } finally {
      await _dockerAsync(CancellationToken.None, "rm", "--force", abandoned, live);
    }
  }

  [Test]
  [Timeout(300000)]
  public async Task StartingAServer_KeepsOneOwnedByAnotherMachineAsync(CancellationToken cancellationToken) {
    var goneProcess = await _theIdOfAProcessThatHasEndedAsync(cancellationToken);
    var elsewhere = await _runLabeledAsync($"another-machine-{Guid.NewGuid():N}:{goneProcess}", cancellationToken);
    try {
      await using var server = await DedicatedPostgresServer.StartAsync(cancellationToken);

      await Assert.That(await _existsAsync(elsewhere, cancellationToken)).IsTrue()
        .Because("a process id means nothing on another machine sharing the Docker host, so it is not ours to judge");
    } finally {
      await _dockerAsync(CancellationToken.None, "rm", "--force", elsewhere);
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

  /// <summary>A stand-in container carrying the owner label a dedicated server gets; it only sleeps.</summary>
  private static async Task<string> _runLabeledAsync(string owner, CancellationToken cancellationToken) {
    var name = $"whizbang-dedicated-sweep-{Guid.NewGuid():N}";
    await _dockerAsync(cancellationToken, "run", "--detach", "--name", name,
      "--label", DedicatedPostgresServer.LABEL, "--label", $"{DedicatedPostgresServer.OWNER_LABEL}={owner}",
      "--entrypoint", "sleep", CiImages.Resolve(CiImages.PGVECTOR), "infinity");
    return name;
  }

  private static async Task<bool> _existsAsync(string name, CancellationToken cancellationToken) =>
    (await _dockerAsync(cancellationToken, "ps", "--all", "--quiet", "--filter", $"name=^{name}$")).Trim().Length > 0;

  private static async Task<string> _dockerAsync(CancellationToken cancellationToken, params string[] args) {
    var info = new ProcessStartInfo(DockerExecutable.PathOrThrow) {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in args) {
      info.ArgumentList.Add(arg);
    }
    using var process = Process.Start(info)!;
    var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
    await process.StandardError.ReadToEndAsync(cancellationToken);
    await process.WaitForExitAsync(cancellationToken);
    return output;
  }
}
