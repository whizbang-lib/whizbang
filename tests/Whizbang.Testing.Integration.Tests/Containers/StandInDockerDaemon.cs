// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// The part of a Docker daemon the Service Bus emulator fixtures use, in memory: compose projects with named containers
/// that several test runs reach at once. It refuses what the real one refuses (a container name another project has) and
/// keeps every command, so a test can say which run touched which container.
/// </summary>
internal sealed partial class StandInDockerDaemon {
  /// <summary>The time on this daemon's machine, which stands still; a host under test reads the same.</summary>
  internal static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

  internal sealed record Container(string Project, string Image, string Labels, int Id) {
    public string Status { get; set; } = "running";

    /// <summary>When it started, as docker writes it.</summary>
    public string StartedAt { get; init; } = Now.ToString("yyyy-MM-ddTHH:mm:ss.fffffff'00Z'", System.Globalization.CultureInfo.InvariantCulture);
  }

  private int _created;

  public Dictionary<string, Container> Containers { get; } = [];
  public List<string> Commands { get; } = [];

  /// <summary>What the emulator has logged by the n-th read of its log; ready at once by default.</summary>
  public Func<int, string> EmulatorLog { get; set; } = _ => ServiceBusEmulatorHost.READY_LINE;

  /// <summary>A failure for a command, or null to run it.</summary>
  public Func<string, ProcessRunner.Result?> Refuse { get; set; } = _ => null;

  private int _logReads;

  public int Count(string command) => Commands.Count(ran => ran.Contains(command, StringComparison.Ordinal));

  /// <summary>One run's docker command line onto this daemon.</summary>
  public Task<ProcessRunner.Result> RunAsync(string arguments, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    Commands.Add(arguments);
    return Task.FromResult(Refuse(arguments) ?? _run(arguments));
  }

  private ProcessRunner.Result _run(string arguments) {
    if (_composeCommand().Match(arguments) is { Success: true } compose) {
      var project = compose.Groups["project"].Value;
      return compose.Groups["command"].Value switch {
        "up" => _up(project, File.ReadAllText(compose.Groups["file"].Value)),
        "down" => _down(project),
        _ => new(0, "", ""), // pull
      };
    }
    var words = arguments.Split(' ');
    var name = words[0] == "port" ? words[1] : words[^1];
    if (!Containers.TryGetValue(name, out var container)) {
      return new(1, "", $"Error: No such object: {name}");
    }
    return words[0] switch {
      "logs" => new(0, "", EmulatorLog(++_logReads)),
      "port" => new(0, $"0.0.0.0:{49_000 + container.Id}\n[::]:{49_000 + container.Id}\n", ""),
      _ => new(0, _inspect(arguments, container) + "\n", ""),
    };
  }

  /// <summary>The fields the format asks for, in the order the host asks for them.</summary>
  private static string _inspect(string arguments, Container container) => string.Join(' ', new (string Field, string Value)[] {
    (".State.Status", container.Status),
    (".State.StartedAt", container.StartedAt),
    (".Config.Labels", container.Labels),
    (".Config.Image", container.Image),
  }.Where(asked => arguments.Contains(asked.Field, StringComparison.Ordinal)).Select(asked => asked.Value));

  private ProcessRunner.Result _up(string project, string composeFile) {
    foreach (var service in _service().Matches(composeFile).Select(match => match.Groups)) {
      var name = service["name"].Value;
      if (Containers.TryGetValue(name, out var other) && other.Project != project) {
        return new(1, "", $"Conflict. The container name \"/{name}\" is already in use");
      }
      Containers[name] = new(project, service["image"].Value, _label().Match(composeFile).Value, ++_created);
    }
    return new(0, "", "");
  }

  private ProcessRunner.Result _down(string project) {
    foreach (var name in Containers.Where(pair => pair.Value.Project == project).Select(pair => pair.Key).ToArray()) {
      _ = Containers.Remove(name);
    }
    return new(0, "", "");
  }

  [GeneratedRegex("^compose -p (?<project>\\S+) -f \"(?<file>[^\"]+)\" (?<command>\\w+)")]
  private static partial Regex _composeCommand();

  [GeneratedRegex(@"container_name: (?<name>\S+)\s+image: (?<image>\S+)")]
  private static partial Regex _service();

  [GeneratedRegex(@"whizbang\.config-sha256: \S+")]
  private static partial Regex _label();
}
