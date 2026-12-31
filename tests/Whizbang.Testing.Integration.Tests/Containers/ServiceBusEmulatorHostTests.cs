// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// The runs of one machine never share a Service Bus emulator or remove each other's, and a run that follows another
/// reuses the one it left (#3308). Both fixtures used names fixed per machine: a second run with the same configuration
/// joined the first one's emulator and read its messages, and one with another configuration ran
/// <c>docker compose down</c> on it mid-run. The runs here share one stand-in daemon and hold real slots.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/ServiceBusEmulatorHost.cs</code-under-test>
[NotInParallel] // With no test at all: see SlotPortBlock.
public sealed class ServiceBusEmulatorHostTests : IDisposable {
  private const int ONE_MEGABYTE = 1024 * 1024;

  private readonly SlotPortBlock _ports = new();
  private readonly StandInDockerDaemon _daemon = new();
  private readonly PausesPassAtOnce _time = new();
  private readonly List<string> _steps = [];
  private readonly string _folder = Directory.CreateTempSubdirectory("whizbang-emulator-host-").FullName;

  public void Dispose() {
    Directory.Delete(_folder, recursive: true);
    _ports.Dispose();
  }

  /// <summary>One test run's emulator: its own checkout (compose folder), the machine's one daemon and slots.</summary>
  private ServiceBusEmulatorHost _run(string checkout = "a", string config = "{}", ServiceBusEmulatorHost.DockerCommand? docker = null) {
    var folder = Directory.CreateDirectory(Path.Combine(_folder, checkout)).FullName;
    var configFile = Path.Combine(folder, "Config.json");
    File.WriteAllText(configFile, config);
    return new("test", _ports.First, configFile, _steps.Add, folder, docker ?? _daemon.RunAsync, _time);
  }

  private int _idOf(ServiceBusEmulatorHost run) => _daemon.Containers[run.EmulatorContainer].Id;

  /// <summary>What a run that has ended used: the emulator, and whether an earlier run had left it.</summary>
  private sealed record Used(int Id, bool Reused);

  /// <summary>A whole run: starts, uses the emulator, ends.</summary>
  private async Task<Used> _runToTheEndAsync(string checkout = "a", string config = "{}") {
    await using var run = _run(checkout, config);
    var reused = await run.StartOnDaemonAsync(CancellationToken.None);
    run.KeepForReuse();
    return new(_idOf(run), reused);
  }

  [Test]
  [Arguments("{}")]
  [Arguments("""{"another":"configuration"}""")]
  public async Task TwoRunsAtOnce_EachHaveAnEmulatorOfTheirOwn_AndTheOneThatEndsLeavesTheOtherAloneAsync(string secondConfig) {
    await using var first = _run("a");
    _ = await first.StartOnDaemonAsync(CancellationToken.None);
    first.KeepForReuse();
    var firstId = _idOf(first);

    var second = _run("b", secondConfig);
    var reused = await second.StartOnDaemonAsync(CancellationToken.None);
    second.KeepForReuse();

    await Assert.That(reused).IsFalse().Because("a running emulator another run holds is not idle");
    await Assert.That(second.ConnectionString).IsNotEqualTo(first.ConnectionString);
    await Assert.That(_idOf(first)).IsEqualTo(firstId).Because("the second run's start did not recreate the first one's emulator");

    await second.DisposeAsync();

    await Assert.That(_daemon.Containers.Keys).IsEquivalentTo(["whizbang-test-servicebus-test-0", "whizbang-test-mssql-test-0"])
      .Because("an emulator that exists only because two runs overlapped goes when its run ends, and the other one stays");
    await Assert.That(_idOf(first)).IsEqualTo(firstId);
  }

  [Test]
  public async Task ARunThatFollowsAnother_ReusesItsEmulator_AlsoFromAnotherCheckoutAsync() {
    var first = await _runToTheEndAsync("a");
    var second = await _runToTheEndAsync("b");

    await Assert.That(first.Reused).IsFalse();
    await Assert.That(second.Reused).IsTrue();
    await Assert.That(second.Id).IsEqualTo(first.Id);
    await Assert.That(_daemon.Count(" up -d")).IsEqualTo(1);
  }

  [Test]
  public async Task ARunThatFollowsOneWithAnotherConfiguration_ReplacesItsEmulatorAsync() {
    var first = await _runToTheEndAsync(config: "{}");
    var second = await _runToTheEndAsync(config: """{"topic":"added"}""");

    await Assert.That(second.Reused).IsFalse().Because("the emulator reads its topics once, at startup (#3118)");
    await Assert.That(second.Id).IsNotEqualTo(first.Id);
    await Assert.That(_daemon.Containers).Count().IsEqualTo(2);
  }

  [Test]
  [Arguments("servicebus", "exited", null)]
  [Arguments("mssql", "exited", null)]
  [Arguments("mssql", "running", "mcr.microsoft.com/mssql/server:2022-latest")]
  public async Task AnEmulatorThatIsNotWhole_IsReplacedAsync(string container, string status, string? image) {
    var first = await _runToTheEndAsync();
    var name = $"whizbang-test-{container}-test-0";
    var left = _daemon.Containers[name];
    _daemon.Containers[name] = left with { Image = image ?? left.Image, Status = status };

    var second = await _runToTheEndAsync();

    await Assert.That(second.Reused).IsFalse();
    await Assert.That(second.Id).IsNotEqualTo(first.Id);
  }

  /// <summary>
  /// An emulator can run, and serve its own topics, while every request for a topic it lacks waits 30 seconds for an
  /// answer. Each run that reused it failed the same test, so the run that finds it so replaces it.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AnEmulatorToReuse_IsAskedWhetherItWorks_AndReplacedWhenItDoesNotAsync(bool works) {
    var left = await _runToTheEndAsync();
    var asked = new List<string>();

    await using var run = _run();
    var reused = await run.StartOnDaemonAsync(CancellationToken.None, (connection, _) => {
      asked.Add(connection);
      return Task.FromResult(works);
    });
    run.KeepForReuse();

    await Assert.That(asked).Count().IsEqualTo(1);
    await Assert.That(asked[0]).StartsWith("Endpoint=sb://localhost:");
    await Assert.That(reused).IsEqualTo(works);
    await Assert.That(_idOf(run) == left.Id).IsEqualTo(works);
    await Assert.That(_daemon.Count(" up -d")).IsEqualTo(works ? 1 : 2);
    await Assert.That(await run.StartOnDaemonAsync(CancellationToken.None)).IsEqualTo(works).Because("a second start says what the first did");
  }

  /// <summary>
  /// #3381: an emulator up for 43 hours refused everything as throttled and never recovered, so one is not reused for ever.
  /// </summary>
  [Test]
  [Arguments("2020-01-01T00:00:00.123456789Z", false)]
  [Arguments("not a time", false)]
  [Arguments(null, true)]
  public async Task AnEmulatorThatHasRunTooLong_IsReplacedAsync(string? startedAt, bool reused) {
    var first = await _runToTheEndAsync();
    var name = "whizbang-test-servicebus-test-0";
    _daemon.Containers[name] = _daemon.Containers[name] with { StartedAt = startedAt ?? _daemon.Containers[name].StartedAt };

    var second = await _runToTheEndAsync();

    await Assert.That(second.Reused).IsEqualTo(reused);
    await Assert.That(second.Id == first.Id).IsEqualTo(reused);
  }

  /// <summary>The next run must not inherit an emulator this one watched stop working.</summary>
  [Test]
  public async Task AnEmulatorThatStoppedWorkingDuringTheRun_IsRemovedAsync() {
    await using (var run = _run()) {
      _ = await run.StartOnDaemonAsync(CancellationToken.None);
      run.KeepForReuse();
      run.RemoveAfterUse();
    }

    await Assert.That(_daemon.Containers).IsEmpty();
  }

  [Test]
  public async Task ANewEmulator_IsNotAskedWhetherItWorksAsync() {
    await using var run = _run();

    var reused = await run.StartOnDaemonAsync(CancellationToken.None, (_, _) => throw new InvalidOperationException("asked about a new emulator"));

    await Assert.That(reused).IsFalse();
  }

  /// <summary>
  /// The SQL Server's administrator password is made for each emulator, so none is written in this library's code, and it
  /// meets the server's rule: at least three of upper case, lower case, digits and symbols.
  /// </summary>
  [Test]
  public async Task EachEmulator_HasASqlServerPasswordOfItsOwn_WhichBothContainersAreGivenAsync() {
    await using var first = _run("a");
    _ = await first.StartOnDaemonAsync(CancellationToken.None);
    await using var second = _run("b");
    _ = await second.StartOnDaemonAsync(CancellationToken.None);

    var firstPasswords = await _sqlServerPasswordsAsync("a");
    var secondPasswords = await _sqlServerPasswordsAsync("b");

    await Assert.That(firstPasswords).Count().IsEqualTo(2);
    await Assert.That(firstPasswords[1]).IsEqualTo(firstPasswords[0]).Because("the emulator signs in to the server with it");
    await Assert.That(secondPasswords).Count().IsEqualTo(2);
    await Assert.That(secondPasswords[1]).IsEqualTo(secondPasswords[0]);
    await Assert.That(secondPasswords[0]).IsNotEqualTo(firstPasswords[0]);
    await Assert.That(firstPasswords[0]).Matches("^(?=.*[A-Z])(?=.*[a-z])(?=.*[0-9])[A-Za-z0-9]{32,128}$")
      .Because("letters and digits alone need no quoting in the compose file");
  }

  /// <summary>The passwords in the compose file of the run from <paramref name="checkout"/>, in the order of its services.</summary>
  private async Task<string[]> _sqlServerPasswordsAsync(string checkout) {
    const string VARIABLE = "- MSSQL_SA_PASSWORD=";
    var composeFile = Directory.GetFiles(Path.Combine(_folder, checkout), "docker-compose-*").Single();
    var lines = await File.ReadAllLinesAsync(composeFile);
    return [.. lines.Select(line => line.Trim())
      .Where(line => line.StartsWith(VARIABLE, StringComparison.Ordinal))
      .Select(line => line[VARIABLE.Length..])];
  }

  [Test]
  public async Task AnEmulatorItsRunNeverSaidWorks_IsRemovedAsync() {
    await using (var run = _run()) {
      _ = await run.StartOnDaemonAsync(CancellationToken.None);
    }

    await Assert.That(_daemon.Containers).IsEmpty().Because("the next run must not inherit an emulator whose warmup failed");
  }

  [Test]
  public async Task AContainerFromBeforeSlots_IsNeverTouchedAsync() {
    _daemon.Containers["whizbang-test-servicebus-5682"] = new("whizbang-ecommerce-servicebus-5682", "emulator", "", 900);

    _ = await _runToTheEndAsync();

    await Assert.That(_daemon.Containers.Keys).Contains("whizbang-test-servicebus-5682");
    await Assert.That(_daemon.Commands.Where(command => command.Contains("5682", StringComparison.Ordinal))).IsEmpty();
    await Assert.That(_daemon.Commands.Where(command => command.Contains("prune", StringComparison.Ordinal))).IsEmpty()
      .Because("a prune removes a network another run has created and not yet used");
  }

  [Test]
  public async Task TheImages_ArePulledOnce_AndNotForAnEmulatorThatIsReusedAsync() {
    await using (var first = _run()) {
      await first.PullImagesOnDaemonAsync(CancellationToken.None);
      await first.PullImagesOnDaemonAsync(CancellationToken.None);
      _ = await first.StartOnDaemonAsync(CancellationToken.None);
      _ = await first.StartOnDaemonAsync(CancellationToken.None);
      first.KeepForReuse();
    }
    await using var second = _run();
    await second.PullImagesOnDaemonAsync(CancellationToken.None);
    await Assert.That(await second.StartOnDaemonAsync(CancellationToken.None)).IsTrue();
    await Assert.That(await second.StartOnDaemonAsync(CancellationToken.None)).IsTrue();

    await Assert.That(_daemon.Count(" pull")).IsEqualTo(1);
    await Assert.That(_daemon.Count(" up -d")).IsEqualTo(1);
  }

  /// <summary>A merge-queue run lost every test in the suite to one reset connection (run 44336589626).</summary>
  [Test]
  [Arguments("read: connection reset by peer")]
  [Arguments("net/http: TLS handshake timeout")]
  [Arguments("dial tcp 150.171.69.10:443: i/o timeout")]
  [Arguments("httpReadSeeker: failed open: unexpected EOF")]
  [Arguments("received unexpected HTTP status: 503 Service Unavailable")]
  [Arguments("toomanyrequests: retry later")]
  public async Task APullTheRegistryDropped_IsTriedAgain_FourTimesInAllAsync(string error) {
    _daemon.Refuse = command => command.EndsWith(" pull", StringComparison.Ordinal) && _daemon.Count(" pull") < 4 ? new(1, "", error) : null;
    await using (var run = _run()) {
      _ = await run.StartOnDaemonAsync(CancellationToken.None);
    }
    await Assert.That(_daemon.Count(" pull")).IsEqualTo(4);

    _daemon.Refuse = command => command.EndsWith(" pull", StringComparison.Ordinal) ? new(1, "", error) : null;
    await using var never = _run();
    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await never.StartOnDaemonAsync(CancellationToken.None));
    await Assert.That(failure!.Message).Contains("attempt 4").And.Contains(error);
  }

  [Test]
  [Arguments("manifest for mcr.microsoft.com/mssql/server:nope not found: manifest unknown")]
  [Arguments("Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?")]
  [Arguments("")]
  public async Task APullThatFailsForGood_FailsAtOnceAsync(string error) {
    _daemon.Refuse = command => command.EndsWith(" pull", StringComparison.Ordinal) ? new(1, "", error) : null;
    await using var run = _run();

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await run.StartOnDaemonAsync(CancellationToken.None));

    await Assert.That(failure!.Message).Contains("attempt 1").And.Contains(error);
    await Assert.That(_steps[^1]).Contains("pulling");
  }

  /// <summary>#3306: only the setup's deadline bounds the wait; a fixed 180 seconds failed a start on a loaded host.</summary>
  [Test]
  public async Task AnEmulatorThatIsSlowToComeUp_IsWaitedForUntilItLogsSo_OrTheCallerGivesUpAsync() {
    _daemon.EmulatorLog = reads => reads < 100 ? "SQL Server is starting" : ServiceBusEmulatorHost.READY_LINE;
    await using (var run = _run()) {
      _ = await run.StartOnDaemonAsync(CancellationToken.None);
    }
    await Assert.That(_daemon.Count("logs ")).IsEqualTo(100);

    using var deadline = new CancellationTokenSource();
    _daemon.EmulatorLog = reads => {
      if (reads == 600) {
        deadline.Cancel();
      }
      return "SQL Server is starting";
    };
    await using var stuck = _run();
    await Assert.ThrowsAsync<OperationCanceledException>(async () => await stuck.StartOnDaemonAsync(deadline.Token));
    await Assert.That(_steps[^1]).Contains(ServiceBusEmulatorHost.READY_LINE).And.Contains(stuck.EmulatorContainer);
  }

  [Test]
  public async Task AStartDockerRefuses_FailsWithItsAnswer_AndLeavesNothingAsync() {
    _daemon.Refuse = command => command.EndsWith(" up -d", StringComparison.Ordinal) ? new(1, "", "no space left on device") : null;
    var run = _run();

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await run.StartOnDaemonAsync(CancellationToken.None));
    await Assert.That(failure!.Message).Contains("docker compose up -d").And.Contains("no space left on device");
    await Assert.That(await run.ReadLogsAsync(CancellationToken.None)).Count().IsEqualTo(2);

    await run.DisposeAsync();
    await Assert.That(Directory.GetFiles(_folder, "docker-compose-*", SearchOption.AllDirectories)).IsEmpty();
    using var slot = HostSlot.Take("the next run", _ports.First, 1);
    await Assert.That(slot.Index).IsEqualTo(0).Because("a run that failed lets its slot go");
  }

  [Test]
  public async Task ARemovalThatFails_DoesNotFailTheRun_AndTheNextRunReplacesWhatIsLeftAsync() {
    var run = _run();
    _ = await run.StartOnDaemonAsync(CancellationToken.None);
    var left = _idOf(run);
    _daemon.Refuse = command => command.Contains(" down ", StringComparison.Ordinal) ? new(1, "", "the daemon is gone") : null;
    await run.DisposeAsync();
    await Assert.That(_daemon.Containers).Count().IsEqualTo(2);
    _daemon.Refuse = _ => null;

    var next = await _runToTheEndAsync(config: """{"another":"configuration"}""");

    await Assert.That(next.Id).IsNotEqualTo(left);
  }

  [Test]
  public async Task BeforeAStart_ThereIsNothingToReadOrRemove_AndAMissingConfigurationIsNamedAsync() {
    var run = _run();
    await Assert.That(run.Name).IsEmpty();
    await Assert.That(await run.ReadLogsAsync(CancellationToken.None)).IsEmpty();
    await Assert.That(() => run.ConnectionString).Throws<InvalidOperationException>();
    await run.DisposeAsync();
    await Assert.That(_daemon.Commands).IsEmpty();

    await using var missing = new ServiceBusEmulatorHost("test", _ports.First, Path.Combine(_folder, "nowhere.json"), _steps.Add);
    var failure = await Assert.ThrowsAsync<FileNotFoundException>(async () => await missing.StartOnDaemonAsync(CancellationToken.None));
    await Assert.That(failure!.Message).Contains("nowhere.json");
  }

  /// <summary>
  /// #3310: the emulator's log is read while docker writes it. The stand-in writes a megabyte to each stream, sixteen pipe
  /// buffers, before it exits. The minute is not a wait: a read that starts after the exit never completes.
  /// </summary>
  [Test]
  public async Task ALogLargerThanThePipeBuffer_IsReadWhole_FromBothStreamsAsync(CancellationToken cancellationToken) {
    var docker = ServiceBusEmulatorHost.Cli("/bin/sh");
    await using var run = _run(docker: (arguments, ct) => arguments.StartsWith("logs ", StringComparison.Ordinal)
      ? docker($"-c \"head -c {ONE_MEGABYTE} /dev/zero | tr '\\0' a; head -c {ONE_MEGABYTE} /dev/zero | tr '\\0' b >&2\"", ct)
      : _daemon.RunAsync(arguments, ct));
    await run.PullImagesOnDaemonAsync(cancellationToken);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromMinutes(1));

    var logs = await run.ReadLogsAsync(deadline.Token);

    await Assert.That(logs.Select(log => log.Container)).IsEquivalentTo([run.EmulatorContainer, run.SqlServerContainer]);
    foreach (var text in logs.Select(log => log.Log)) {
      await Assert.That(text.Count(c => c == 'a')).IsEqualTo(ONE_MEGABYTE);
      await Assert.That(text.Count(c => c == 'b')).IsEqualTo(ONE_MEGABYTE);
    }
  }

  /// <summary>
  /// A clock on which the pause between two polls or pulls is over as soon as it starts, and the removal's deadline, the
  /// one longer timer, never passes. It reads the stand-in daemon's time.
  /// </summary>
  private sealed class PausesPassAtOnce : TimeProvider {
    public override DateTimeOffset GetUtcNow() => StandInDockerDaemon.Now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
      base.CreateTimer(callback, state, dueTime < ServiceBusEmulatorHost.RemovalDeadline ? TimeSpan.Zero : Timeout.InfiniteTimeSpan, period);
  }

  [Test]
  public async Task TheInstalledDocker_IsTheOneUsedByDefaultAsync() {
    var version = await ServiceBusEmulatorHost.Cli()("--version", CancellationToken.None);

    await Assert.That(version.StandardOutput).Contains("Docker version");
  }
}
