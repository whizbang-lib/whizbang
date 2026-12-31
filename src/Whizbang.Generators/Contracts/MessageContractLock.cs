// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>Why a message contract lock file can't be used.</summary>
public enum ContractLockProblem {
  /// <summary>Nothing is wrong with it.</summary>
  None = 0,
  /// <summary>The file has no content.</summary>
  Empty = 1,
  /// <summary>The file still holds a Git conflict.</summary>
  Conflict = 2,
  /// <summary>The file isn't JSON, or a part every lock has is missing or of the wrong kind.</summary>
  Malformed = 3,
  /// <summary>A newer version of the library wrote the file.</summary>
  NewerFormat = 4,
  /// <summary>The shape in the file isn't the one it was locked with: it was edited by hand.</summary>
  Edited = 5,
  /// <summary>The file's name gives another version than its content.</summary>
  Misplaced = 6,
  /// <summary>Another file holds the same version of the same message.</summary>
  Duplicate = 7,
}

/// <summary>
/// One committed version of one message: its key, version, reasons and full shape. Stored as
/// <c>.whizbang/contracts/&lt;message&gt;/v&lt;n&gt;.json</c>.
/// </summary>
/// <param name="Message">The message's key, frozen when it was first locked.</param>
/// <param name="Version">The version, 1 or higher.</param>
/// <param name="Type">The full name of the type that had this version when it was locked.</param>
/// <param name="PinnedId">That type's pinned id, which finds it again after a rename, or null.</param>
/// <param name="Reasons">Why the version exists. Empty for version 1.</param>
/// <param name="Shape">What a reader of its JSON depends on.</param>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractLockTests.cs</tests>
public sealed record MessageContractLock(
  string Message,
  int Version,
  string Type,
  string? PinnedId,
  EquatableArray<string> Reasons,
  MessageContractShape Shape) {

  /// <summary>The format this library writes, and the newest it reads.</summary>
  public const int FORMAT = 1;

  /// <summary>The file's text: the same bytes on every machine, with one line per member so changes merge line by line.</summary>
  public string ToJson() => MessageContractLockWriter.Write(this);

  /// <summary>Reads a lock file, or says why it can't be used. A damaged file is never taken for a missing one.</summary>
  /// <param name="text">The file's text.</param>
  /// <param name="problem">What is wrong with it, or <see cref="ContractLockProblem.None"/>.</param>
  /// <returns>The lock, or null when there is a problem.</returns>
  public static MessageContractLock? Parse(string text, out ContractLockProblem problem) =>
    MessageContractLockReader.Read(text, out problem);
}
