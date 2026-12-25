// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// #3301: the sweep handles each removal on its own. Every start on a Docker host sweeps the whole host, so test processes
/// sharing a build server sweep the same abandoned servers at once. A second sweep finds a container the first is still
/// removing ("removal ... is already in progress") or has removed ("No such container"); both mean the container is
/// being handled, so the sweep goes on to the rest. Any other refusal fails the sweep, naming the container, once every
/// other one has been tried.
/// </summary>
/// <remarks>
/// The docker commands are answered here as a busy shared host answers them, so each case shows one answer with no
/// second process and no timing. Before #3301 one refused removal stopped the sweep, and the containers after it were
/// left for a later start.
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/DedicatedPostgresServer.cs</code-under-test>
[Category("Shard5")]
public class DedicatedPostgresServerSweepRemovalTests {
  /// <summary>A process id no process has, so every stand-in below is abandoned.</summary>
  private const int GONE = int.MaxValue;

  private static readonly string[] _onlyTheOneAfter = ["after"];

  [Test]
  public async Task AContainerAnotherSweepIsAlreadyRemoving_DoesNotStopTheSweepRemovingTheRestAsync() {
    var docker = new AnsweringDocker(("busy", "Error response from daemon: removal of container busy is already in progress"));

    await DedicatedPostgresServer.SweepAbandonedAsync(docker.RunAsync, CancellationToken.None);

    await Assert.That(docker.Removed).IsEquivalentTo(_onlyTheOneAfter)
      .Because("another sweep is removing the first; the one after it is still this sweep's to remove");
  }

  [Test]
  public async Task AContainerAlreadyGone_DoesNotStopTheSweepRemovingTheRestAsync() {
    var docker = new AnsweringDocker(("busy", "Error response from daemon: No such container: busy"));

    await DedicatedPostgresServer.SweepAbandonedAsync(docker.RunAsync, CancellationToken.None);

    await Assert.That(docker.Removed).IsEquivalentTo(_onlyTheOneAfter);
  }

  [Test]
  public async Task AnyOtherRefusal_FailsNamingTheContainer_OnceTheRestHaveBeenRemovedAsync() {
    var docker = new AnsweringDocker(("busy", "Error response from daemon: permission denied"));

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await DedicatedPostgresServer.SweepAbandonedAsync(docker.RunAsync, CancellationToken.None));

    await Assert.That(failure!.Message).Contains("busy").And.Contains("permission denied");
    await Assert.That(docker.Removed).IsEquivalentTo(_onlyTheOneAfter)
      .Because("one container Docker refused is no reason to leave the others running");
  }

  /// <summary>
  /// Lists two abandoned stand-ins, <c>busy</c> then <c>after</c>, and refuses to remove <c>busy</c> with the given
  /// error, as <c>docker rm</c> reports it through the fixture.
  /// </summary>
  private sealed class AnsweringDocker((string Id, string Error) refusal) {
    private readonly List<string> _removed = [];

    internal IReadOnlyList<string> Removed => _removed;

    internal Task<string> RunAsync(string[] args, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      if (args[0] == "ps") {
        var owner = $"{Environment.MachineName}:{GONE}";
        return Task.FromResult($"busy {owner}\nafter {owner}\n");
      }
      var id = args[^1];
      if (id == refusal.Id) {
        throw new InvalidOperationException($"docker {string.Join(' ', args)} failed: {refusal.Error}");
      }
      _removed.Add(id);
      return Task.FromResult(string.Empty);
    }
  }
}
