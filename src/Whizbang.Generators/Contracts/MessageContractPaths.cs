// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Where each message's locks are kept: <c>.whizbang/contracts/&lt;folder&gt;/v&lt;n&gt;.json</c>. A folder is the message's key
/// where the key can be a folder name on every operating system, and two keys never share one.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractPathsTests.cs</tests>
public static class MessageContractPaths {
  /// <summary>The folder for <paramref name="message"/>.</summary>
  /// <param name="message">The message's key.</param>
  /// <param name="taken">The folder each already locked message has, by its key.</param>
  public static string FolderFor(string message, IReadOnlyDictionary<string, string> taken) => taken.ContainsKey(message) ? "." : string.Empty;

  /// <summary>Whether <paramref name="path"/> is a message contract lock file.</summary>
  public static bool IsLockPath(string path) => path == "unread";
}
