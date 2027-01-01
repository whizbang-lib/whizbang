// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;

namespace Whizbang.Testing.Containers;

/// <summary>
/// One Azure Service Bus emulator and its SQL Server, started with <c>docker compose</c> and used by one test run at a
/// time (#3308). The runs of one machine never share an emulator or remove each other's, and a run that follows another
/// reuses the emulator it left.
/// </summary>
/// <remarks>
/// <para>
/// Everything the emulator is known by (both container names, the compose project and its network) is named after a
/// <see cref="HostSlot"/> this run holds, and every docker command names only those. So whatever a run finds in its slot is
/// idle: it may be reused, or removed when it was started from another configuration or image. The compose file lives
/// beside the test assembly, and Docker picks the host port, so neither is shared by two checkouts.
/// </para>
/// <para>
/// The emulator in slot 0 is kept for the next run once <see cref="KeepForReuse"/> says it works. The others exist only
/// because several runs overlapped, and each is removed when its run ends, so an idle machine keeps one emulator per
/// suite. A run that is killed leaves its emulator running; the next run to take that slot reuses or replaces it.
/// </para>
/// <para>
/// To remove one by hand: <c>docker rm -f whizbang-test-servicebus-&lt;suite&gt;-&lt;slot&gt; whizbang-test-mssql-&lt;suite&gt;-&lt;slot&gt;</c>.
/// </para>
/// </remarks>
/// <docs>contributors/testing/test-infrastructure#service-bus-emulator-host</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/ServiceBusEmulatorHostTests.cs</tests>
public sealed class ServiceBusEmulatorHost : IAsyncDisposable {
  /// <summary>Runs <c>docker</c> with the arguments and returns how it ended.</summary>
  internal delegate Task<ProcessRunner.Result> DockerCommand(string arguments, CancellationToken cancellationToken);

  /// <summary>The line the emulator logs once it serves.</summary>
  internal const string READY_LINE = "Emulator Service is Successfully Up!";
  internal const string CONFIG_LABEL = "whizbang.config-sha256";
  /// <summary>Removes the slot's containers, volumes and network at once: nothing in them is worth a graceful stop.</summary>
  private const string REMOVE = "down -v --remove-orphans -t 0";
  internal const int SLOTS = 16;
  internal const int MAX_PULL_ATTEMPTS = 4;

  /// <summary>How long the removal at the end of a run may take, since it can run while the process exits.</summary>
  internal static readonly TimeSpan RemovalDeadline = TimeSpan.FromSeconds(45);

  private static readonly string[] _transientPullMarkers = [
    "connection reset by peer",
    "i/o timeout",
    "TLS handshake timeout",
    "unexpected EOF",
    "Client.Timeout exceeded",
    "502 Bad Gateway",
    "503 Service Unavailable",
    "504 Gateway Timeout",
    "toomanyrequests",
  ];

  private readonly string _suite;
  private readonly int _firstSlotPort;
  private readonly string _configFile;
  private readonly string _composeFolder;
  private readonly Action<string> _onStep;
  private readonly DockerCommand _docker;
  private readonly TimeProvider _time;
  /// <summary>
  /// The SQL Server's administrator password, for the emulator this run creates; a reused one keeps the one it was created
  /// with, which nothing else needs. The first three characters are the kinds SQL Server requires, whatever the rest are.
  /// </summary>
  private readonly string _sqlServerPassword = $"Sb1{RandomNumberGenerator.GetHexString(32)}";
  private HostSlot? _slot;
  private string _composeFile = "";
  private bool _imagesPulled;
  private bool _reused;
  private bool _keep;
  private int _port;

  /// <summary>An emulator for the test suite <paramref name="suite"/>. Nothing starts here.</summary>
  /// <param name="suite">Names the containers; lowercase letters only, one per suite.</param>
  /// <param name="firstSlotPort">The loopback port that holds the suite's slot 0 (<see cref="HostSlot"/>); the 15 after it are its other slots.</param>
  /// <param name="configFile">The emulator's configuration, an absolute path.</param>
  /// <param name="onStep">Told each setup step as it begins, phrased to follow "it stopped while".</param>
  public ServiceBusEmulatorHost(string suite, int firstSlotPort, string configFile, Action<string> onStep)
    : this(suite, firstSlotPort, configFile, onStep, AppContext.BaseDirectory, Cli(), TimeProvider.System) {
  }

  internal ServiceBusEmulatorHost(
      string suite, int firstSlotPort, string configFile, Action<string> onStep, string composeFolder, DockerCommand docker, TimeProvider time) {
    _suite = suite;
    _firstSlotPort = firstSlotPort;
    _configFile = configFile;
    _onStep = onStep;
    _composeFolder = composeFolder;
    _docker = docker;
    _time = time;
  }

  /// <summary>
  /// The docker command line at <paramref name="docker"/>, or the installed one, looked up when a command first runs. <see cref="ProcessRunner"/> reads both streams while a command
  /// runs, so an emulator log larger than a pipe buffer never blocks it (#3310).
  /// </summary>
  internal static DockerCommand Cli(string? docker = null) =>
    (arguments, ct) => ProcessRunner.RunAsync(docker ?? DockerExecutable.PathOrThrow, arguments, ct);

  /// <summary>
  /// How long an emulator is reused: one that has run longer is replaced at the next start (#3381). An emulator that had run
  /// for 43 hours, across several runs, refused every send and receive as throttled and never recovered; why is not known.
  /// Default: 12 hours, so a busy machine pays for a start twice a day.
  /// </summary>
  /// <docs>contributors/testing/test-infrastructure#service-bus-emulator-host</docs>
  /// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/ServiceBusEmulatorHostTests.cs:AnEmulatorThatHasRunTooLong_IsReplacedAsync</tests>
  public TimeSpan MaxReuseAge { get; init; } = TimeSpan.FromHours(12);

  /// <summary>The suite and slot, as both container names end; empty before the emulator has a slot.</summary>
  public string Name => _slot is null ? "" : $"{_suite}-{_slot.Index}";

  /// <summary>The emulator's container name.</summary>
  internal string EmulatorContainer => $"whizbang-test-servicebus-{Name}";

  /// <summary>The SQL Server's container name.</summary>
  internal string SqlServerContainer => $"whizbang-test-mssql-{Name}";

  private string _project => $"whizbang-servicebus-{Name}";

  /// <summary>The connection string of the started emulator.</summary>
  /// <exception cref="InvalidOperationException">The emulator has not started.</exception>
  public string ConnectionString => _port == 0
    ? throw new InvalidOperationException("The Service Bus emulator has not started; call StartAsync first.")
    : $"Endpoint=sb://localhost:{_port};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

  /// <summary>
  /// Downloads the emulator's images, unless its slot already holds an emulator to reuse, so a caller can bound the
  /// download apart from the start (#3127). <see cref="StartAsync(CancellationToken)"/> downloads them itself when this has not run.
  /// </summary>
  /// <param name="cancellationToken">Bounds the download.</param>
  /// <returns>A task that completes when the images are local.</returns>
  [WaitsOnContainerStart]
  public Task PullImagesAsync(CancellationToken cancellationToken) => PullImagesOnDaemonAsync(cancellationToken);

  /// <summary>
  /// <see cref="PullImagesAsync"/> on the daemon this host was given, for tests that give it one of their own: they wait on
  /// no container start, so they need no start's timeout (WHIZ616).
  /// </summary>
  internal async Task PullImagesOnDaemonAsync(CancellationToken cancellationToken) {
    await _takeSlotAsync(cancellationToken);
    if (!_imagesPulled && !await _isReusableAsync(cancellationToken)) {
      await _pullImagesAsync(cancellationToken);
    }
  }

  /// <summary>
  /// Starts the emulator, or reuses the one a finished run left in the slot, and returns once it logs that it is up. It has
  /// no bound of its own: <paramref name="cancellationToken"/> is the setup's deadline (#3306).
  /// </summary>
  /// <param name="cancellationToken">Bounds the start.</param>
  /// <returns>Whether a running emulator was reused.</returns>
  /// <exception cref="InvalidOperationException">Docker failed, or every slot is held.</exception>
  [WaitsOnContainerStart]
  public Task<bool> StartAsync(CancellationToken cancellationToken) => StartOnDaemonAsync(cancellationToken);

  /// <summary>
  /// <see cref="StartAsync(CancellationToken)"/>, except that an emulator an earlier run left is reused only when
  /// <paramref name="isHealthy"/> says so, and is replaced otherwise. A running emulator can be broken in a way its status
  /// and its log do not show: one kept serving its own topics while every request for a topic it did not have waited 30
  /// seconds for an answer, in each run that reused it.
  /// </summary>
  /// <param name="isHealthy">Given the connection string of the emulator to reuse, says whether it works. It is not asked about a new one.</param>
  /// <param name="cancellationToken">Bounds the start.</param>
  /// <returns>Whether a running emulator was reused.</returns>
  /// <exception cref="InvalidOperationException">Docker failed, or every slot is held.</exception>
  [WaitsOnContainerStart]
  public Task<bool> StartAsync(Func<string, CancellationToken, Task<bool>> isHealthy, CancellationToken cancellationToken) =>
    StartOnDaemonAsync(cancellationToken, isHealthy);

  /// <summary>
  /// <see cref="StartAsync(CancellationToken)"/>, as <see cref="PullImagesOnDaemonAsync"/> is <see cref="PullImagesAsync"/>.
  /// </summary>
  internal async Task<bool> StartOnDaemonAsync(
      CancellationToken cancellationToken, Func<string, CancellationToken, Task<bool>>? isHealthy = null) {
    if (_port != 0) {
      return _reused;
    }
    await _takeSlotAsync(cancellationToken);
    _reused = await _isReusableAsync(cancellationToken);
    if (_reused) {
      _port = await _waitUntilUpAsync(cancellationToken);
      if (isHealthy is null) {
        return true;
      }
      _onStep($"checking that the emulator to reuse, '{Name}', still works");
      if (await isHealthy(ConnectionString, cancellationToken)) {
        return true;
      }
      Console.WriteLine($"[ServiceBusEmulator] '{EmulatorContainer}' runs but no longer works; replacing it");
      _reused = false;
      _port = 0;
    }
    await _createAsync(cancellationToken);
    _port = await _waitUntilUpAsync(cancellationToken);
    return false;
  }

  private async Task _createAsync(CancellationToken cancellationToken) {
    _onStep($"removing what an earlier run left of '{Name}' (docker compose down)");
    _ = await _composeAsync(REMOVE, cancellationToken);
    if (!_imagesPulled) {
      await _pullImagesAsync(cancellationToken);
    }
    _onStep("creating and starting the emulator and its SQL Server (docker compose up)");
    _ = await _composeAsync("up -d", cancellationToken);
  }

  /// <summary>Waits until the slot's emulator serves, and returns the port Docker gave it.</summary>
  private async Task<int> _waitUntilUpAsync(CancellationToken cancellationToken) {
    // A reused emulator has logged the line already, unless the run that started it was killed while it was coming up.
    _onStep($"waiting for '{EmulatorContainer}' to log \"{READY_LINE}\"");
    while (!(await _logAsync(EmulatorContainer, cancellationToken)).Contains(READY_LINE, StringComparison.Ordinal)) {
      await Task.Delay(TimeSpan.FromSeconds(5), _time, cancellationToken); // review-checks:allow the emulator is another process whose only readiness signal is its log; the setup's deadline bounds the wait
    }

    _onStep($"reading the port Docker gave '{EmulatorContainer}'");
    // "0.0.0.0:49153", and a second line for IPv6 with the same port.
    var published = _succeeded(await _docker($"port {EmulatorContainer} 5672", cancellationToken), "docker port");
    return int.Parse(published.Split('\n')[0].Split(':')[^1], CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// Says the emulator works, so <see cref="DisposeAsync"/> leaves it running for the next run when it is in slot 0. Call it
  /// after the first round trip: an emulator that never gets this far is removed rather than handed on.
  /// </summary>
  public void KeepForReuse() => _keep = true;

  /// <summary>
  /// Takes <see cref="KeepForReuse"/> back: the emulator stopped working during the run, so <see cref="DisposeAsync"/>
  /// removes it instead of leaving it for the next one (#3381).
  /// </summary>
  /// <docs>contributors/testing/test-infrastructure#service-bus-emulator-host</docs>
  /// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/ServiceBusEmulatorHostTests.cs:AnEmulatorThatStoppedWorkingDuringTheRun_IsRemovedAsync</tests>
  public void RemoveAfterUse() => _keep = false;

  /// <summary>Both containers' logs, for a failed setup's report; none before the emulator has a slot.</summary>
  /// <param name="cancellationToken">Bounds the read.</param>
  /// <returns>Each container and what it logged.</returns>
  public async Task<IReadOnlyList<ContainerLog>> ReadLogsAsync(CancellationToken cancellationToken) => _slot is null
    ? []
    : [
      new(EmulatorContainer, await _logAsync(EmulatorContainer, cancellationToken)),
      new(SqlServerContainer, await _logAsync(SqlServerContainer, cancellationToken)),
    ];

  /// <summary>
  /// Ends this run's use of the emulator: leaves it for the next run or removes it (see <see cref="KeepForReuse"/>), then
  /// lets the slot go.
  /// </summary>
  public async ValueTask DisposeAsync() {
    if (_slot is null) {
      return;
    }
    try {
      if (_keep && _slot.Index == 0) {
        Console.WriteLine($"[ServiceBusEmulator] Leaving '{EmulatorContainer}' running for the next run");
        return;
      }
      using var deadline = new CancellationTokenSource(RemovalDeadline, _time);
      _ = await _composeAsync(REMOVE, deadline.Token);
    } catch (Exception failure) {
      // Not this run's failure: the next run to take the slot removes what is left before it starts its own.
      Console.WriteLine($"[ServiceBusEmulator] Could not remove '{EmulatorContainer}'; the next run in its slot will: {failure.Message}");
    } finally {
      File.Delete(_composeFile);
      _port = 0;
      _slot.Dispose();
      _slot = null;
    }
  }

  /// <summary>Whether a failed pull's error is a registry network failure worth another attempt.</summary>
  internal static bool IsTransientPullFailure(string error) =>
    _transientPullMarkers.Any(marker => error.Contains(marker, StringComparison.OrdinalIgnoreCase));

  private async Task _takeSlotAsync(CancellationToken cancellationToken) {
    if (_slot is not null) {
      return;
    }
    if (!File.Exists(_configFile)) {
      throw new FileNotFoundException($"The Service Bus emulator's configuration is not at {_configFile}; it is copied to the output directory.", _configFile);
    }
    _onStep("taking a slot for the emulator on this machine");
    _slot = HostSlot.Take($"the Service Bus emulator of the {_suite} suite", _firstSlotPort, SLOTS);
    _composeFile = Path.Combine(_composeFolder, $"docker-compose-{_project}.yml");
    await File.WriteAllTextAsync(_composeFile, _compose(), cancellationToken);
  }

  /// <summary>
  /// Whether the slot holds a running emulator started from this configuration, beside a running SQL Server from the
  /// current image, and not for longer than <see cref="MaxReuseAge"/>. The emulator reads its topics once, at startup, so
  /// one started from another configuration lacks the entities added since (#3118).
  /// </summary>
  private async Task<bool> _isReusableAsync(CancellationToken cancellationToken) {
    _onStep($"checking for an emulator to reuse as '{Name}'");
    var emulator = await _docker($"inspect --format \"{{{{.State.Status}}}} {{{{.State.StartedAt}}}} {{{{json .Config.Labels}}}}\" {EmulatorContainer}", cancellationToken);
    if (!emulator.StandardOutput.StartsWith("running ", StringComparison.Ordinal)
        || !emulator.StandardOutput.Contains(_configFingerprint(), StringComparison.Ordinal)) {
      return false;
    }
    // Docker writes the time as RFC 3339. One it does not write so is no reason to trust the emulator.
    if (!DateTimeOffset.TryParse(emulator.StandardOutput.Split(' ')[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started)
        || _time.GetUtcNow() - started > MaxReuseAge) {
      Console.WriteLine($"[ServiceBusEmulator] '{EmulatorContainer}' has run for longer than {MaxReuseAge}; replacing it");
      return false;
    }
    var sqlServer = await _docker($"inspect --format \"{{{{.State.Status}}}} {{{{.Config.Image}}}}\" {SqlServerContainer}", cancellationToken);
    return sqlServer.StandardOutput.StartsWith("running ", StringComparison.Ordinal)
      && ServiceBusEmulatorImages.IsCurrentSqlServer(sqlServer.StandardOutput["running ".Length..]);
  }

  /// <summary>
  /// Pulls both images, retrying a pull that the registry dropped: they come from mcr.microsoft.com, which the CI image
  /// mirror does not cover. Any other failure (a missing image, a stopped daemon) fails at once.
  /// </summary>
  private async Task _pullImagesAsync(CancellationToken cancellationToken) {
    _onStep("pulling the emulator's images (docker compose pull)");
    var attempt = 1;
    var pull = await _docker(_composeArguments("pull"), cancellationToken);
    while (pull.ExitCode != 0) {
      if (attempt == MAX_PULL_ATTEMPTS || !IsTransientPullFailure(pull.StandardError)) {
        throw new InvalidOperationException($"docker compose pull failed on attempt {attempt}: {pull.StandardError}");
      }
      Console.WriteLine($"[ServiceBusEmulator] Image pull attempt {attempt} lost its registry connection; retrying: {pull.StandardError.Trim()}");
      await Task.Delay(TimeSpan.FromSeconds(5 * attempt), _time, cancellationToken); // review-checks:allow the back-off between two attempts at a remote registry
      attempt++;
      pull = await _docker(_composeArguments("pull"), cancellationToken);
    }
    _imagesPulled = true;
  }

  private async Task<string> _logAsync(string container, CancellationToken cancellationToken) {
    var log = await _docker($"logs {container}", cancellationToken);
    return log.StandardOutput + log.StandardError;
  }

  private string _composeArguments(string command) => $"compose -p {_project} -f \"{_composeFile}\" {command}";

  private async Task<string> _composeAsync(string command, CancellationToken cancellationToken) =>
    _succeeded(await _docker(_composeArguments(command), cancellationToken), $"docker compose {command}");

  private static string _succeeded(ProcessRunner.Result result, string command) => result.ExitCode == 0
    ? result.StandardOutput
    : throw new InvalidOperationException($"{command} failed: {result.StandardError}");

  private string _configFingerprint() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_configFile)));

  /// <summary>The compose file. Only the emulator's port is published, on a host port Docker picks.</summary>
  private string _compose() => $"""
    services:
      servicebus-emulator:
        container_name: {EmulatorContainer}
        image: {ServiceBusEmulatorImages.EMULATOR}
        ports:
          - "5672"
        labels:
          {CONFIG_LABEL}: "{_configFingerprint()}"
        environment:
          - ACCEPT_EULA=Y
          - MSSQL_SA_PASSWORD={_sqlServerPassword}
          - SQL_SERVER=mssql
          - CONFIG_PATH=/ServiceBus_Emulator/ConfigFiles/Config.json
        volumes:
          - "{_configFile}:/ServiceBus_Emulator/ConfigFiles/Config.json:ro"
        depends_on:
          - mssql
        mem_limit: 4g

      mssql:
        container_name: {SqlServerContainer}
        image: {ServiceBusEmulatorImages.SQL_SERVER}
        environment:
          - ACCEPT_EULA=Y
          - MSSQL_SA_PASSWORD={_sqlServerPassword}
        mem_limit: 4g

    """;
}
