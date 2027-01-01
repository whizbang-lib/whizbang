// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Generators.Contracts;

namespace Whizbang.CLI.Contracts;

/// <summary>The latest locked version of one message, and why it was removed, when it was.</summary>
internal sealed record LatestLock(string Message, string Kind, int Version, string? Removed);

/// <summary>What the lock files of a project, or of every project under a folder, say is locked.</summary>
/// <param name="Latest">The latest version of each message, by name.</param>
/// <param name="Unreadable">The files that can't be read, by their path under the contracts folder.</param>
/// <tests>tests/Whizbang.CLI.Tests/Contracts/ContractsCommandTests.cs</tests>
internal sealed record ContractInventory(IReadOnlyList<LatestLock> Latest, IReadOnlyList<string> Unreadable) {
  private static readonly HashSet<string> _passedOver = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git" };

  /// <summary>Reads the locks of <paramref name="project"/>: a project file, or a folder or solution with projects under it.</summary>
  public static ContractInventory Read(string project) {
    var latest = new List<LatestLock>();
    var unreadable = new List<string>();
    foreach (var contracts in FoldersOf(project)) {
      _read(contracts, latest, unreadable);
    }
    return new(
      [.. latest.GroupBy(static l => l.Message, StringComparer.Ordinal).Select(static g => g.MaxBy(static l => l.Version)!).OrderBy(static l => l.Message, StringComparer.Ordinal)],
      [.. unreadable.Order(StringComparer.Ordinal)]);
  }

  private static void _read(string contracts, List<LatestLock> latest, List<string> unreadable) {
    if (!Directory.Exists(contracts)) {
      return;
    }
    foreach (var file in Directory.EnumerateFiles(contracts, "v*.json", SearchOption.AllDirectories)) {
      try {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var root = document.RootElement;
        latest.Add(new(root.GetProperty("message").GetString()!, root.GetProperty("kind").GetString()!, root.GetProperty("version").GetInt32(), _removed(file)));
      } catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) {
        unreadable.Add(Path.GetRelativePath(contracts, file).Replace('\\', '/'));
      }
    }
  }

  private static string? _removed(string lockFile) {
    var file = Path.Combine(Path.GetDirectoryName(lockFile)!, MessageContractRemoval.FILE);
    return File.Exists(file) ? MessageContractRemoval.Parse(File.ReadAllText(file), out _)?.Reason : null;
  }

  /// <summary>The contracts folder of <paramref name="project"/>, or of every project under a folder or beside a solution.</summary>
  internal static IEnumerable<string> FoldersOf(string project) {
    var folder = Directory.Exists(project) ? project : Path.GetDirectoryName(project)!;
    return Path.GetExtension(project).EndsWith("proj", StringComparison.OrdinalIgnoreCase)
      ? [Path.Combine(folder, ".whizbang", "contracts")]
      : _contractsUnder(folder);
  }

  private static IEnumerable<string> _contractsUnder(string folder) {
    var waiting = new Stack<string>([folder]);
    while (waiting.TryPop(out var at)) {
      var contracts = Path.Combine(at, ".whizbang", "contracts");
      if (Directory.Exists(contracts)) {
        yield return contracts;
      }
      foreach (var below in Directory.EnumerateDirectories(at).Where(static d => !_passedOver.Contains(Path.GetFileName(d)))) {
        waiting.Push(below);
      }
    }
  }
}
