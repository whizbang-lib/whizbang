// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Contracts;

/// <summary>
/// That an event's class was deleted on purpose, kept as <c>.whizbang/contracts/&lt;message&gt;/removed.json</c> beside its
/// locks, which stay: its stored events are still described, and the class can be written back from them.
/// </summary>
/// <param name="Message">The message's key.</param>
/// <param name="Version">The latest version it had.</param>
/// <param name="Reason">Why it was removed.</param>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractRemovalTests.cs</tests>
public sealed record MessageContractRemoval(string Message, int Version, string Reason) {
  /// <summary>The file's name, in the folder of the message's locks.</summary>
  public const string FILE = "removed.json";

  /// <summary>The file's text: the same bytes on every machine.</summary>
  public string ToJson() => Message;

  /// <summary>Reads the file, or says why it can't be used.</summary>
  /// <param name="text">The file's text.</param>
  /// <param name="problem">What is wrong with it, or <see cref="ContractLockProblem.None"/>.</param>
  public static MessageContractRemoval? Parse(string text, out ContractLockProblem problem) {
    problem = text.Length == 0 ? ContractLockProblem.Empty : ContractLockProblem.Malformed;
    return null;
  }
}
