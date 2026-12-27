// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// The one way test fixtures start a Testcontainers resource (#3275). On 2026-12-22, with every coverage leg of the merge
/// queue running at once, four suites failed on container starts and none on product code: Testcontainers' resource
/// reaper, started once per process under a fixed name, failed its start and every later container of the process failed
/// on the name; a fixture that kept the unstarted container failed 23 tests on it; and a create the Docker client gave up
/// on after 100 seconds was reported as the fixture's own three-minute deadline. The start here takes no reaper, waits on
/// Docker as long as its own deadline, is ready only once the fixture's round trip answers, and removes whatever a failed
/// start left behind.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/ReaperFreeContainers.cs</code-under-test>
[Category("Integration")]
[NotInParallel("reaper-free-containers")] // one case holds this process's reaper name, which the others must not meet
public class ReaperFreeContainersTests {
  private const string LABEL = "whizbang.test.case";

  /// <summary>A container that runs until it is stopped, from an image every suite already pulls.</summary>
  private static ContainerBuilder _sleeper(string testCase) =>
    new ContainerBuilder(CiImages.PGVECTOR)
      .WithEntrypoint("sleep")
      .WithCommand("infinity")
      .WithLabel(LABEL, testCase);

  private static Task _noReadiness(IContainer container, CancellationToken cancellationToken) => Task.CompletedTask;

  /// <summary>
  /// The start label a failed start used: Docker keeps no removed container, so the start is repeated with a label of
  /// its own that the test can read back from a container it holds.
  /// </summary>
  private static async Task<string> _startLabelOfAFailedStartAsync(string testCase) {
    string? seen = null;
    _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await ReaperFreeContainers.StartAsync(_sleeper(testCase), "the sleeper", async (started, _) => {
        var inspected = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"inspect {started.Id}", CancellationToken.None);
        using var parsed = System.Text.Json.JsonDocument.Parse(inspected.StandardOutput);
        seen = parsed.RootElement[0].GetProperty("Config").GetProperty("Labels")
          .GetProperty(ReaperFreeContainers.START_LABEL).GetString();
        throw new IOException("no");
      }, CancellationToken.None));
    return seen!;
  }

  /// <summary>
  /// Waits for Docker's destroy event for <paramref name="containerId"/>. Docker removes an auto-remove container after
  /// its stop returns, so a listing taken straight after disposal can still show it on a loaded host; the event is the
  /// removal itself, and <c>--since</c> replays it when the removal finished before the wait began.
  /// </summary>
  private static async Task _destroyedAsync(string containerId, DateTimeOffset since, CancellationToken cancellationToken) {
    using var events = new Process {
      StartInfo = new ProcessStartInfo {
        FileName = DockerExecutable.PathOrThrow,
        Arguments = string.Create(CultureInfo.InvariantCulture,
          $"events --since {since.ToUnixTimeSeconds()} --filter container={containerId} --filter event=destroy --format {{{{.Actor.ID}}}}"),
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
      }
    };
    events.Start();
    var error = events.StandardError.ReadToEndAsync(CancellationToken.None);
    try {
      var line = await events.StandardOutput.ReadLineAsync(cancellationToken);
      var failure = line is null ? await error : string.Empty;
      await Assert.That(line).IsEqualTo(containerId)
        .Because($"docker events streams until it is stopped, so its output ends only if it failed: {failure}");
    } finally {
      events.Kill(entireProcessTree: true);
    }
  }

  private static async Task<string> _containersLabeledAsync(string testCase) {
    var listed = await ProcessRunner.RunAsync(
      DockerExecutable.PathOrThrow, $"ps -aq --filter label={LABEL}={testCase}", CancellationToken.None);
    return listed.StandardOutput.Trim();
  }

  [Test]
  [Timeout(300_000)]
  public async Task AContainer_Starts_WhenThisProcessesResourceReaperCannotAsync(CancellationToken cancellationToken) {
    var reaperName = $"testcontainers-ryuk-{ResourceReaper.DefaultSessionId:D}";
    var squatter = await ProcessRunner.RunAsync(
      DockerExecutable.PathOrThrow, $"create --name {reaperName} {CiImages.Resolve(CiImages.PGVECTOR)}", cancellationToken);
    try {
      await Assert.That(squatter.ExitCode).IsEqualTo(0)
        .Because($"no reaper of this process exists, since nothing in this test process starts one: {squatter.StandardError}");

      await using var container = await ReaperFreeContainers.StartAsync(
        _sleeper(Guid.NewGuid().ToString("N")), "sleeper", _noReadiness, cancellationToken);

      await Assert.That(container.State).IsEqualTo(TestcontainersStates.Running);
    } finally {
      _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"rm -f {reaperName}", CancellationToken.None);
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task AStartedContainer_IsRemovedWhenItIsDisposed_WithNoReaperToRemoveItAsync(CancellationToken cancellationToken) {
    var testCase = Guid.NewGuid().ToString("N");
    var readinessRan = false;

    var container = await ReaperFreeContainers.StartAsync(_sleeper(testCase), "sleeper", (started, _) => {
      readinessRan = started.State == TestcontainersStates.Running;
      return Task.CompletedTask;
    }, cancellationToken);
    await Assert.That(readinessRan).IsTrue().Because("readiness is checked on the started container, before it is handed back");
    await Assert.That(await _containersLabeledAsync(testCase)).IsNotEmpty();

    var disposedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
    var id = container.Id;
    await container.DisposeAsync();
    await _destroyedAsync(id, disposedAt, cancellationToken);

    await Assert.That(await _containersLabeledAsync(testCase)).IsEmpty()
      .Because("Docker removes a container started this way when its disposal stops it");
  }

  [Test]
  [Timeout(300_000)]
  public async Task AReadinessCheckThatFails_FailsTheStart_NamingTheResourceAndTheCause_AndRemovesItAsync(CancellationToken cancellationToken) {
    var testCase = Guid.NewGuid().ToString("N");
    var refused = new IOException("connection refused");

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await ReaperFreeContainers.StartAsync(_sleeper(testCase), "the sleeper", (_, _) => throw refused, cancellationToken));

    await Assert.That(failure!.Message).Contains("the sleeper").And.Contains("connection refused");
    await Assert.That(failure.InnerException).IsSameReferenceAs(refused);
    await Assert.That(await _containersLabeledAsync(testCase)).IsEmpty()
      .Because("a container whose start failed is removed, not left stopped or created");
  }

  [Test]
  [Timeout(300_000)]
  public async Task AStartThatMissesItsDeadline_FailsWithATimeoutNamingTheDeadline_AndRemovesItAsync(CancellationToken cancellationToken) {
    var testCase = Guid.NewGuid().ToString("N");
    var deadline = TimeSpan.FromMinutes(5);
    var clock = new FakeTimeProvider();

    // The deadline passes while the readiness check waits: the clock moves past it from inside the check, so the
    // expiry lands there whatever the host's load, and only the deadline can end the wait.
    var failure = await Assert.ThrowsAsync<TimeoutException>(async () =>
      await ReaperFreeContainers.StartAsync(_sleeper(testCase), "the sleeper", (_, token) => {
        clock.Advance(deadline);
        return new TaskCompletionSource().Task.WaitAsync(token);
      }, cancellationToken, deadline, clock));

    await Assert.That(failure!.Message).Contains("the sleeper").And.Contains(deadline.ToString());
    await Assert.That(failure.InnerException).IsAssignableTo<OperationCanceledException>();
    await Assert.That(await _containersLabeledAsync(testCase)).IsEmpty();
  }

  [Test]
  [Timeout(300_000)]
  public async Task AFailedStartsLeftovers_AreSweptAgainAtProcessExitAsync(CancellationToken cancellationToken) {
    var testCase = Guid.NewGuid().ToString("N");
    // What a create the client gave up on leaves behind: a container carrying the failed start's label, created after
    // the start's own sweep.
    var start = await _startLabelOfAFailedStartAsync(testCase);
    await Assert.That(start).IsNotNull().And.IsNotEmpty();
    var late = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow,
      $"create --label {ReaperFreeContainers.START_LABEL}={start} --label {LABEL}={testCase} {CiImages.Resolve(CiImages.PGVECTOR)}",
      cancellationToken);
    await Assert.That(late.ExitCode).IsEqualTo(0).Because(late.StandardError);

    ReaperFreeContainers.OnProcessExit(null, EventArgs.Empty);

    await Assert.That(await _containersLabeledAsync(testCase)).IsEmpty();
  }

  [Test]
  [Timeout(300_000)]
  public async Task ADockerFailure_FailsTheStartWithDockersAnswer_AndLeavesOthersContainersAloneAsync(CancellationToken cancellationToken) {
    var testCase = Guid.NewGuid().ToString("N");
    var name = $"whizbang-name-taken-{testCase}";
    var squatter = await ProcessRunner.RunAsync(
      DockerExecutable.PathOrThrow, $"create --name {name} {CiImages.Resolve(CiImages.PGVECTOR)}", cancellationToken);
    try {
      await Assert.That(squatter.ExitCode).IsEqualTo(0).Because(squatter.StandardError);

      var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        await ReaperFreeContainers.StartAsync(_sleeper(testCase).WithName(name), "the sleeper", _noReadiness, cancellationToken));

      await Assert.That(failure!.Message).Contains("the sleeper").And.Contains("Conflict");
      var stillThere = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"inspect {name}", CancellationToken.None);
      await Assert.That(stillThere.ExitCode).IsEqualTo(0)
        .Because("only what this start created is removed: the container holding the name is someone else's");
    } finally {
      _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"rm -f {name}", CancellationToken.None);
    }
  }

  [Test]
  public async Task ACallerThatCancels_GetsItsCancellation_NotAStartFailureAsync() {
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(async () =>
      await ReaperFreeContainers.StartAsync(_sleeper(Guid.NewGuid().ToString("N")), "the sleeper", _noReadiness, canceled.Token));
  }

  [Test]
  [Timeout(300_000)]
  public async Task ANetwork_IsCreatedWithNoReaper_AndDeletedWhenDisposedAsync(CancellationToken cancellationToken) {
    var name = $"whizbang-network-{Guid.NewGuid():N}";

    var network = await ReaperFreeContainers.CreateNetworkAsync(new NetworkBuilder().WithName(name), cancellationToken);
    var created = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"network inspect {name}", CancellationToken.None);
    var createdName = network.Network.Name;
    await network.DisposeAsync();
    var afterDispose = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"network inspect {name}", CancellationToken.None);

    await Assert.That(createdName).IsEqualTo(name);
    await Assert.That(created.ExitCode).IsEqualTo(0);
    await Assert.That(afterDispose.ExitCode).IsNotEqualTo(0).Because("disposal deletes the network: no reaper will");
  }
}
