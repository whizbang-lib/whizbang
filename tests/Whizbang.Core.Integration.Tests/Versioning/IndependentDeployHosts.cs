// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Core.Interfaces;
using Whizbang.Testing.Containers;

namespace Whizbang.Core.Integration.Tests.Versioning;

/// <summary>
/// Runs the two service processes of <c>tests/Whizbang.IndependentDeploy.Fixtures</c>, each compiled against its own
/// build of one contracts assembly: both send every message they have, and both receive what each of them sent. Runs
/// once for the tests that share it, before the first of them.
/// </summary>
public sealed class IndependentDeployHosts : IAsyncInitializer, IAsyncDisposable {
  /// <summary>The build a service still runs when it was not deployed with the change.</summary>
  public const string EARLIER = "earlier";

  /// <summary>The build a service runs once it is deployed with the change.</summary>
  public const string LATER = "later";

  // Every wait here ends when a process exits. This only bounds a process that never does.
  private static readonly TimeSpan _deadline = TimeSpan.FromMinutes(5);

  private readonly string _directory = Path.Combine(Path.GetTempPath(), "whizbang-independent-deploy-" + Guid.NewGuid().ToString("N"));
  private readonly Dictionary<(string Sender, string Reader), IReadOnlyList<JsonObject>> _results = [];

  /// <summary>What <paramref name="reader"/> made of each message <paramref name="sender"/> sent.</summary>
  public IReadOnlyList<JsonObject> Results(string sender, string reader) => _results[(sender, reader)];

  /// <inheritdoc />
  public async Task InitializeAsync() {
    Directory.CreateDirectory(_directory);
    using var deadline = new CancellationTokenSource(_deadline);
    string[] builds = [EARLIER, LATER];
    foreach (var sender in builds) {
      await _runAsync(sender, $"send \"{_wire(sender)}\"", deadline.Token);
    }
    foreach (var sender in builds) {
      foreach (var reader in builds) {
        var output = Path.Combine(_directory, $"{sender}-to-{reader}.json");
        await _runAsync(reader, $"receive \"{_wire(sender)}\" \"{output}\"", deadline.Token);
        var results = JsonNode.Parse(await File.ReadAllTextAsync(output, deadline.Token))!.AsArray();
        _results[(sender, reader)] = [.. results.Select(result => result!.AsObject())];
      }
    }
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() {
    if (Directory.Exists(_directory)) {
      Directory.Delete(_directory, recursive: true);
    }
    return ValueTask.CompletedTask;
  }

  private string _wire(string sender) => Path.Combine(_directory, sender);

  // This project's build places each host here (PlaceIndependentDeployHosts in the project file). One that is not there
  // fails every test: without it nothing was exchanged.
  private static async Task _runAsync(string build, string arguments, CancellationToken cancellationToken) {
    var host = Path.Combine(AppContext.BaseDirectory, "independent-deploy", build, "Whizbang.IndependentDeploy.Host.dll");
    if (!File.Exists(host)) {
      throw new FileNotFoundException($"The {build} service process is missing. Building this test project places it there.", host);
    }
    // The CLI sets DOTNET_HOST_PATH for the processes it runs; a runner without it has dotnet on its PATH.
    var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
    ProcessRunner.Result result;
    try {
      result = await ProcessRunner.RunAsync(dotnet, $"\"{host}\" {arguments}", cancellationToken);
    } catch (OperationCanceledException canceled) {
      throw new TimeoutException($"The service processes did not finish within {_deadline}; stopped the {build} one at: {arguments}", canceled);
    }
    if (result.ExitCode != 0) {
      throw new InvalidOperationException(
        $"The {build} service process exited with {result.ExitCode} at: {arguments}\n{result.StandardOutput}\n{result.StandardError}");
    }
  }
}
