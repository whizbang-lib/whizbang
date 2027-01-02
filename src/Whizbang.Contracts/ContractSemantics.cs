// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Contracts;

/// <summary>
/// The versions of the shared contracts (#3536), one constant per axis with its floor. An axis is bumped when what it
/// names or computes changes, with a line in the ledger (<c>contract-versions.txt</c>) that says what the step costs.
/// These versions are separate from the integrity rules' (<c>Whizbang.Rules.RuleSemantics</c>): a change here never
/// changes an integrity fingerprint.
/// </summary>
/// <docs>fundamentals/contracts/shared-contracts#versions</docs>
/// <tests>tests/Whizbang.Contracts.Tests/ContractVersionLedgerTests.cs</tests>
public static class ContractSemantics {
  /// <summary>
  /// The naming version (#3539): how topics, subscriptions, queues and exchanges are named
  /// (<see cref="TransportNames"/>). Version 1 is the naming the library has always used.
  /// </summary>
  public const int NAMING_VERSION = 1;

  /// <summary>The oldest naming version this release can still name entities under: its floor.</summary>
  public const int MIN_NAMING_VERSION = 1;
}
