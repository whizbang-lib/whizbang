// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Whizbang.Generators.Contracts;

/// <summary>A lock file that can't be used, and why.</summary>
public sealed record UnusableLock(string Path, ContractLockProblem Problem);

/// <summary>Every message contract lock of a project, or what is wrong with its files.</summary>
/// <param name="Locks">The locks that could be read.</param>
/// <param name="Unusable">The files that couldn't.</param>
/// <param name="Folders">The folder each message's locks are in, by its key.</param>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractLockSetTests.cs</tests>
public sealed record MessageContractLockSet(
  IReadOnlyList<MessageContractLock> Locks, IReadOnlyList<UnusableLock> Unusable, IReadOnlyDictionary<string, string> Folders) {
  /// <summary>The events recorded as removed.</summary>
  public IReadOnlyList<MessageContractRemoval> Removed { get; internal init; } = [];

  /// <summary>Reads the lock files among <paramref name="files"/>.</summary>
  /// <param name="files">Paths and texts. A file that isn't a lock file is passed over.</param>
  public static MessageContractLockSet Read(IEnumerable<KeyValuePair<string, string>> files) => Read(files, MessageContractPaths.IsLockPath);

  /// <summary>Reads the lock files among <paramref name="files"/> that <paramref name="isWanted"/> picks by their paths.</summary>
  internal static MessageContractLockSet Read(IEnumerable<KeyValuePair<string, string>> files, System.Func<string, bool> isWanted) {
    var locks = new List<MessageContractLock>();
    var unusable = new List<UnusableLock>();
    var folders = new Dictionary<string, string>(System.StringComparer.Ordinal);
    var seen = new HashSet<(string, int)>();
    // By path, so which of two duplicates is reported doesn't depend on the order the build lists them in.
    var removed = new List<MessageContractRemoval>();
    var all = files.ToList();
    // A removal is wanted where the locks beside it are.
    foreach (var file in all.Where(f => MessageContractPaths.IsRemovalPath(f.Key) && isWanted(f.Key[..^MessageContractRemoval.FILE.Length] + "v1.json"))) {
      if (MessageContractRemoval.Parse(file.Value, out var problem) is { } removal) {
        removed.Add(removal);
      } else {
        unusable.Add(new(file.Key, problem));
      }
    }
    foreach (var file in all.Where(f => isWanted(f.Key)).OrderBy(static f => f.Key, System.StringComparer.Ordinal)) {
      var read = MessageContractLock.Parse(file.Value, out var problem);
      if (read is not null) {
        problem = _problemOfPlace(file.Key, read, seen);
      }
      if (problem == ContractLockProblem.None) {
        locks.Add(read!);
        folders[read!.Message] = MessageContractPaths.FolderOf(file.Key);
      } else {
        unusable.Add(new(file.Key, problem));
      }
    }
    return new(locks, unusable, folders) { Removed = removed };
  }

  private static ContractLockProblem _problemOfPlace(string path, MessageContractLock read, HashSet<(string, int)> seen) {
    var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
    if (Path.GetFileNameWithoutExtension(name) != "v" + read.Version.ToString(CultureInfo.InvariantCulture)) {
      return ContractLockProblem.Misplaced;
    }
    return seen.Add((read.Message, read.Version)) ? ContractLockProblem.None : ContractLockProblem.Duplicate;
  }
}
