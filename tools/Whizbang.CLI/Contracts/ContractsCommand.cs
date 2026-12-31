// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.CLI.Contracts;

/// <summary>How a build ended.</summary>
/// <param name="Succeeded">Whether it built.</param>
/// <param name="Lines">Everything it printed.</param>
internal sealed record BuildResult(bool Succeeded, IReadOnlyList<string> Lines);

/// <summary>What the command needs from outside: a build, and someone to ask.</summary>
/// <param name="BuildAsync">Runs <c>dotnet build</c> with these arguments.</param>
/// <param name="AskAsync">Asks a question and returns the answer, or null when there is no terminal to ask at.</param>
/// <param name="Folder">The folder relative paths start from.</param>
internal sealed record ContractsEnvironment(
  Func<IReadOnlyList<string>, CancellationToken, Task<BuildResult>> BuildAsync, Func<string, Task<string?>>? AskAsync, string Folder);

/// <summary>
/// <c>whizbang contracts</c>: locks a project's messages, and says how its messages and their locks stand. Every lock comes
/// from the project's own build (<c>-p:WhizbangLockContracts</c>), so the command and the build option write the same files.
/// </summary>
/// <docs>tools/cli-contracts</docs>
/// <tests>tests/Whizbang.CLI.Tests/Contracts/ContractsCommandTests.cs</tests>
internal static class ContractsCommand {
  /// <summary>Everything is locked, or was locked now.</summary>
  public const int EXIT_DONE = 0;

  /// <summary>Something needs a change first; the output says what.</summary>
  public const int EXIT_REFUSED = 1;

  /// <summary>The arguments can't be used.</summary>
  public const int EXIT_USAGE = 2;

  /// <summary>Runs the command.</summary>
  /// <param name="args">The arguments after <c>contracts</c>.</param>
  /// <param name="output">Where the result goes.</param>
  /// <param name="error">Where failures go.</param>
  /// <param name="environment">The build and the terminal.</param>
  /// <param name="cancellationToken">Stops the build.</param>
  /// <returns>The exit code: 0, 1 or 2.</returns>
  public static async Task<int> RunAsync(
      string[] args, TextWriter output, TextWriter error, ContractsEnvironment environment, CancellationToken cancellationToken) {
    await output.WriteAsync($"{args.Length}{environment.Folder}".AsMemory(), cancellationToken);
    await error.FlushAsync(cancellationToken);
    return -1;
  }
}
