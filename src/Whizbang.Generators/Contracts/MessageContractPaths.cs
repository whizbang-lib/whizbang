// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Where each message's locks are kept: <c>.whizbang/contracts/&lt;folder&gt;/v&lt;n&gt;.json</c>. A folder is the message's key
/// where the key can be a folder name on every operating system, and two keys never share one.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractPathsTests.cs</tests>
public static class MessageContractPaths {
  // Leaves room for the project's own path, the file name and a second key's mark within Windows' limit.
  private const int LONGEST_FOLDER = 100;

  private static readonly HashSet<string> _deviceNames = new(StringComparer.OrdinalIgnoreCase) {
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
  };

  /// <summary>The folder for <paramref name="message"/>.</summary>
  /// <param name="message">The message's key.</param>
  /// <param name="taken">The folder each already locked message has, by its key.</param>
  public static string FolderFor(string message, IReadOnlyDictionary<string, string> taken) {
    if (taken.TryGetValue(message, out var own)) {
      return own;
    }
    var folder = _escaped(message);
    var isTooLong = folder.Length > LONGEST_FOLDER;
    // Windows and macOS see one folder where only the case differs, so the second key's folder carries a mark of its own.
    if (!isTooLong && !taken.Values.Contains(folder, StringComparer.OrdinalIgnoreCase)) {
      return folder;
    }
    return $"{(isTooLong ? folder[..LONGEST_FOLDER] : folder)}~{_markOf(message)}";
  }

  /// <summary>Whether <paramref name="path"/> is a lock of the project in <paramref name="projectFolder"/>, or of any when that isn't known.</summary>
  public static bool IsOwnLockPath(string path, string? projectFolder) =>
    IsLockPath(path) && (projectFolder is null || projectFolder.Trim().Length == 0
      || path.Replace('\\', '/').StartsWith(projectFolder.Trim().Replace('\\', '/').TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// Whether <paramref name="path"/> is a lock of a message the project reads as a type of its own: a copy kept in
  /// <c>.whizbang/represented</c>, the sender's own file in another project, or the one a library's package brings.
  /// </summary>
  public static bool IsSendersLockPath(string path, string? projectFolder) =>
    _isVersionFileIn("represented", path) || _isVersionFileIn("contracts", path, PACKAGED) || (IsLockPath(path) && !IsOwnLockPath(path, projectFolder));

  /// <summary>Whether <paramref name="path"/> is a message contract lock file.</summary>
  public static bool IsLockPath(string path) => _isVersionFileIn("contracts", path);

  /// <summary>Whether <paramref name="path"/> records that a message was removed (<see cref="MessageContractRemoval"/>).</summary>
  public static bool IsRemovalPath(string path) =>
    path.Replace('\\', '/').Split('/') is [.., ".whizbang", "contracts", { Length: > 0 }, MessageContractRemoval.FILE];

  // Where a package has them. NuGet leaves folders out whose names start with a dot.
  private const string PACKAGED = "whizbang";

  // .whizbang/<kind>/<message>/v<n>.json, wherever the project is.
  private static bool _isVersionFileIn(string kind, string path, string root = ".whizbang") =>
    path.Replace('\\', '/').Split('/') is [.., var at, var folder, { Length: > 0 }, var file] && at == root && folder == kind && _isVersionFile(file);

  private static bool _isVersionFile(string file) {
    const string extension = ".json";
    if (file.Length <= extension.Length + 1 || file[0] != 'v' || !file.EndsWith(extension, StringComparison.Ordinal)) {
      return false;
    }
    var number = file[1..^extension.Length];
    return number[0] != '0' && number.All(static c => c is >= '0' and <= '9');
  }

  /// <summary>The name of the folder a lock file is in.</summary>
  public static string FolderOf(string lockPath) => lockPath.Replace('\\', '/').Split('/')[^2];

  /// <summary>
  /// The key with every character some file system refuses written as <c>%XX</c>. A last dot is one of them, and so is the
  /// first letter of a name Windows keeps for a device.
  /// </summary>
  private static string _escaped(string message) {
    var folder = new StringBuilder();
    var isDevice = _deviceNames.Contains(message.Split('.')[0]);
    var i = 0;
    while (i < message.Length) {
      var c = message[i];
      var isKept = (c < 128 && char.IsLetterOrDigit(c)) || c is '_' or '-' or '+' || (c == '.' && i < message.Length - 1);
      if (isKept && !(i == 0 && isDevice)) {
        folder.Append(c);
        i++;
        continue;
      }
      // A character outside the basic plane is two of them, and is written whole.
      var length = char.IsHighSurrogate(c) && i + 1 < message.Length ? 2 : 1;
      foreach (var b in Encoding.UTF8.GetBytes(message.Substring(i, length))) {
        folder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
      }
      i += length;
    }
    return folder.ToString();
  }

  private static string _markOf(string message) {
    using var sha = SHA256.Create();
    return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(message)).Take(4).Select(static b => b.ToString("x2", CultureInfo.InvariantCulture)));
  }
}
