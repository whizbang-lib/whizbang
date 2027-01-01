// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;

namespace Whizbang.Testing.Containers;

/// <summary>One container's log, captured when its fixture's setup failed.</summary>
/// <param name="Container">The container's name.</param>
/// <param name="Log">Everything <c>docker logs</c> printed for it.</param>
public sealed record ContainerLog(string Container, string Log);

/// <summary>
/// Records a container fixture's setup steps and, when the setup fails, writes what happened to a file: the step it
/// stopped on, every step before it with its time, the exception, and each container's log. A setup that fails before
/// any test runs ends the test session with no test output, and the test platform keeps the fixture's console output
/// to itself, so without this file the cause cannot be read from CI (#2759). Capture the container logs before the
/// fixture's cleanup removes the containers.
/// </summary>
/// <param name="fixture">What is being set up, as the report names it, such as "Service Bus emulator".</param>
/// <param name="clock">The clock each step is stamped with; the system clock when omitted.</param>
/// <docs>contributors/testing/test-infrastructure#container-setup-report</docs>
/// <tests>tests/Whizbang.Testing.Tests/Containers/ContainerSetupReportTests.cs</tests>
/// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/ContainerSetupReportFileTests.cs</tests>
public sealed class ContainerSetupReport(string fixture, TimeProvider? clock = null) {
  private readonly TimeProvider _clock = clock ?? TimeProvider.System;
  private readonly List<string> _steps = [];
  private readonly Lock _gate = new();

  /// <summary>The step in progress, so a setup that misses its deadline can say where it stopped.</summary>
  public string CurrentStep { get; private set; } = "not started";

  /// <summary>Starts <paramref name="step"/>: it becomes the current step, is stamped with the time and echoed to the console.</summary>
  /// <param name="step">What the setup is doing now, phrased to follow "failed while".</param>
  public void Step(string step) {
    var line = $"{_clock.GetUtcNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {step}";
    lock (_gate) {
      CurrentStep = step;
      _steps.Add(line);
    }
    Console.WriteLine($"[{fixture}] {line}");
  }

  /// <summary>The report of a failed setup.</summary>
  /// <param name="failure">What the setup threw.</param>
  /// <param name="containerLogs">Each container's log, captured before cleanup.</param>
  /// <returns>The report text.</returns>
  public string Render(Exception failure, IReadOnlyList<ContainerLog> containerLogs) {
    var text = new StringBuilder();
    lock (_gate) {
      text.Append(CultureInfo.InvariantCulture, $"{fixture} setup failed while {CurrentStep}").AppendLine().AppendLine();
      text.AppendLine("Steps (UTC):");
      foreach (var step in _steps) {
        text.Append("  ").AppendLine(step);
      }
    }
    text.AppendLine().AppendLine("Exception:").AppendLine(failure.ToString());
    foreach (var container in containerLogs) {
      text.AppendLine().Append(CultureInfo.InvariantCulture, $"== docker logs {container.Container} ==").AppendLine();
      text.AppendLine(string.IsNullOrEmpty(container.Log) ? "(no output)" : container.Log);
    }
    return text.ToString();
  }

  /// <summary>Writes <see cref="Render"/>'s report to <paramref name="fileName"/> in <paramref name="directory"/>, creating the directory.</summary>
  /// <param name="directory">Where the report goes; CI uploads and prints the setup reports it finds under test results.</param>
  /// <param name="fileName">The report's file name.</param>
  /// <param name="failure">What the setup threw.</param>
  /// <param name="containerLogs">Each container's log, captured before cleanup.</param>
  /// <param name="cancellationToken">Ends the write.</param>
  /// <returns>The report's path.</returns>
  public async Task<string> WriteAsync(
    string directory,
    string fileName,
    Exception failure,
    IReadOnlyList<ContainerLog> containerLogs,
    CancellationToken cancellationToken = default) {
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, fileName);
    await File.WriteAllTextAsync(path, Render(failure, containerLogs), cancellationToken).ConfigureAwait(false);
    return path;
  }
}
