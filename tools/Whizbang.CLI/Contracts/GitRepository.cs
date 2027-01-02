// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Diagnostics;

namespace Whizbang.CLI.Contracts;

/// <summary>Reads a Git repository through the <c>git</c> command.</summary>
/// <param name="root">The folder every command runs in.</param>
/// <tests>tests/Whizbang.CLI.Component.Tests/Contracts/ReleasedContractsTests.cs</tests>
internal sealed class GitRepository(string root) {
  /// <summary>The folder every command runs in.</summary>
  public string Root => root;

  // By its full path, from the absolute folders of PATH only: a git in the folder being checked must never be the one run.
  private static readonly Lazy<string?> _git = new(static () =>
    (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(Path.IsPathFullyQualified)
      .SelectMany(static folder => new[] { Path.Combine(folder, "git"), Path.Combine(folder, "git.exe") })
      .FirstOrDefault(File.Exists));

  /// <summary>The repository around <paramref name="folder"/>, from its root, or null when there is none or no Git.</summary>
  public static async Task<GitRepository?> FindAsync(string folder, CancellationToken cancellationToken) =>
    await new GitRepository(folder).ReadAsync(["rev-parse", "--show-toplevel"], cancellationToken) is { } root ? new GitRepository(root.Trim()) : null;

  /// <summary>What a command printed, or null when it failed.</summary>
  public async Task<string?> ReadAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) {
    if (_git.Value is not { } program) {
      return null;
    }
    var start = new ProcessStartInfo(program) {
      WorkingDirectory = root,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var argument in arguments) {
      start.ArgumentList.Add(argument);
    }
    try {
      using var git = Process.Start(start)!;
      var error = git.StandardError.ReadToEndAsync(cancellationToken);
      var output = await git.StandardOutput.ReadToEndAsync(cancellationToken);
      await error;
      await git.WaitForExitAsync(cancellationToken);
      return git.ExitCode == 0 ? output : null;
    } catch (Win32Exception) {
      return null; // The file can't be run.
    }
  }

  /// <summary>The full id of the commit <paramref name="name"/> stands for, or null.</summary>
  public async Task<string?> CommitAsync(string name, CancellationToken cancellationToken) =>
    (await ReadAsync(["rev-parse", "--verify", "--quiet", $"{name}^{{commit}}"], cancellationToken))?.Trim();

  /// <summary>
  /// The branch a version is released by reaching: the one named, or the remote's default branch, or else its develop, main
  /// or master. The same rule as the lock command's (SoftwareExtravaganza.Whizbang.Generators.ContractLocks.targets).
  /// </summary>
  /// <returns>The branch, or null with why it can't be told.</returns>
  public async Task<(string? Branch, string Problem)> FindSharedBranchAsync(string? named, CancellationToken cancellationToken) {
    var remotes = (await ReadAsync(["remote"], cancellationToken) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var remote = remotes.Contains("origin") ? "origin" : remotes.FirstOrDefault();
    if (remote is null && named is null) {
      return (null, "this repository has no remote, so nothing says which message contract versions were released. Name the branch with --shared-branch.");
    }
    string[] candidates = named is not null
      ? [$"{remote}/{named}", named]
      : [(await ReadAsync(["rev-parse", "--abbrev-ref", $"{remote}/HEAD"], cancellationToken) ?? "").Trim(), $"{remote}/develop", $"{remote}/main", $"{remote}/master"];
    var found = await candidates.Where(static c => c.Length > 0).ToAsyncEnumerable()
      .FirstOrDefaultAsync(async (candidate, token) => await CommitAsync(candidate, token) is not null, cancellationToken);
    if (found is not null) {
      return (found, "");
    }
    var wanted = named is null ? $"of {remote}" : $"'{named}'";
    return (null, $"the shared branch {wanted} can't be found, so nothing says which message contract versions were released. Fetch it, or name it with --shared-branch.");
  }
}
