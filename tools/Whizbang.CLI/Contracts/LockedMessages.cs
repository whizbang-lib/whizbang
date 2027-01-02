// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Generators.Contracts;

namespace Whizbang.CLI.Contracts;

/// <summary>One message with every version that is locked of it.</summary>
/// <param name="Versions">Its locks, oldest first.</param>
/// <param name="Folder">The folder they are in.</param>
/// <param name="Removal">The record that it was removed, or null.</param>
internal sealed record LockedMessage(IReadOnlyList<MessageContractLock> Versions, string Folder, MessageContractRemoval? Removal) {
  /// <summary>Its latest version.</summary>
  public MessageContractLock Latest => Versions[^1];

  /// <summary>The file its removal is recorded in.</summary>
  public string RemovalFile => Path.Combine(Folder, MessageContractRemoval.FILE);

  /// <summary>The folder of the project it is locked in.</summary>
  public string ProjectFolder => Path.GetFullPath(Path.Combine(Folder, "..", "..", ".."));
}

/// <summary>Finds a message among a project's locks by the name someone types.</summary>
/// <docs>tools/cli-contracts</docs>
/// <tests>tests/Whizbang.CLI.Component.Tests/Contracts/ContractRemoveCommandTests.cs</tests>
internal static class LockedMessages {
  /// <summary>
  /// The message called <paramref name="name"/>: by its key, the full name of its type, or the last part of either when only
  /// one message has it.
  /// </summary>
  /// <param name="project">The project, or a folder with some.</param>
  /// <param name="name">What was typed.</param>
  /// <param name="problem">Why there is no answer, or empty.</param>
  public static LockedMessage? Find(string project, string name, out string problem) => _find(ContractInventory.FoldersOf(project), name, out problem);

  /// <summary>
  /// <see cref="Find"/> among the locks of a library: <paramref name="folder"/> is its contracts folder, or the library's own, as
  /// a project (<c>.whizbang/contracts</c>) or as the package NuGet unpacked (<c>whizbang/contracts</c>).
  /// </summary>
  /// <param name="folder">The folder.</param>
  /// <param name="name">What was typed.</param>
  /// <param name="problem">Why there is no answer, or empty.</param>
  public static LockedMessage? FindIn(string folder, string name, out string problem) =>
    _find([folder, Path.Combine(folder, ".whizbang", "contracts"), Path.Combine(folder, "whizbang", "contracts")], name, out problem);

  private static LockedMessage? _find(IEnumerable<string> folders, string name, out string problem) {
    var messages = folders.Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories).Select(_read).OfType<LockedMessage>().ToList();
    var found = messages.Where(m => m.Latest.Message == name || m.Latest.Type == name).ToList();
    if (found.Count == 0) {
      found = [.. messages.Where(m => _last(m.Latest.Message) == name || _last(m.Latest.Type) == name)];
    }
    problem = found.Count switch {
      0 => $"no message '{name}' is locked here. 'whizbang contracts status' lists what is.",
      1 => "",
      _ => $"'{name}' is more than one message: {string.Join(", ", found.Select(static m => m.Latest.Message).Order(StringComparer.Ordinal))}. Give the whole name, and the project with --project.",
    };
    return found.Count == 1 ? found[0] : null;
  }

  private static LockedMessage? _read(string folder) {
    var locks = Directory.EnumerateFiles(folder, "v*.json")
      .Select(static file => MessageContractLock.Parse(File.ReadAllText(file), out _)).OfType<MessageContractLock>()
      .OrderBy(static l => l.Version).ToList();
    var removal = Path.Combine(folder, MessageContractRemoval.FILE);
    if (locks.Count == 0) {
      return null;
    }
    return new(locks, folder, File.Exists(removal) ? MessageContractRemoval.Parse(File.ReadAllText(removal), out _) : null);
  }

  private static string _last(string name) => name[(name.LastIndexOfAny(['.', '+']) + 1)..];
}
