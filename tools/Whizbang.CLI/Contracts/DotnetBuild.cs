// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;

namespace Whizbang.CLI.Contracts;

/// <summary>Runs <c>dotnet build</c> and keeps what it prints.</summary>
/// <tests>tests/Whizbang.Core.Integration.Tests/ContractLocks/ContractLockCliTests.cs</tests>
internal static class DotnetBuild {
  /// <summary>The terminal and the build of the machine the command runs on.</summary>
  public static ContractsEnvironment Environment() => new(
    RunAsync,
    Console.IsInputRedirected ? null : static question => {
      Console.Write(question);
      return Task.FromResult(Console.ReadLine());
    },
    Directory.GetCurrentDirectory(),
    ReleasedContracts.CheckAsync);

  /// <summary>Builds with <paramref name="arguments"/>, the project first.</summary>
  public static async Task<BuildResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) {
    var start = new ProcessStartInfo(System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var argument in (string[])["build", .. arguments, "-nologo", "-tl:off", "-v:minimal"]) {
      start.ArgumentList.Add(argument);
    }
    // The command reads the word "error" in what the build prints.
    start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
    var error = process.StandardError.ReadToEndAsync(cancellationToken);
    await process.WaitForExitAsync(cancellationToken);
    return new(process.ExitCode == 0, [.. (await output + await error).Split('\n').Select(static line => line.TrimEnd('\r')).Where(static line => line.Length > 0)]);
  }
}
