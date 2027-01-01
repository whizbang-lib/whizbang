// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Rules;

/// <summary>
/// The versions of the eligibility rules that are not declared per type (#2362): what a digest means, and the SQL
/// rule every digest fold runs. Both travel in every rule fingerprint, so two services whose code counts differently
/// halt their pair instead of comparing digests computed two ways.
/// </summary>
/// <docs>resilience/stream-integrity#rule-fingerprint</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/EligibilitySqlVersionTests.cs:TheEligibilityConstants_MatchTheGoldenHashOfTheirVersionAsync</tests>
public static class RuleSemantics {
  /// <summary>
  /// The rule-semantics version: what an integrity digest counts and how. Bump it with any change to what a digest
  /// means (a cut that carries its removed part, a superseding key counted once), so a mixed pair during the rollout
  /// halts instead of repairing losses that are not real. Version 3 (#2329): a type declared retired is counted by no
  /// digest on either side of a pair. Version 4 (#2865): a superseding key is counted once in each lane that holds a copy
  /// of it, by that lane's oldest copy, instead of once across the store.
  /// </summary>
  public const int VERSION = 4;

  /// <summary>
  /// The version of the SQL eligibility rule (<c>__DIGEST_ELIGIBLE__</c>, <c>__INTEGRITY_COUNTED__</c> and
  /// <c>__DIGEST_EXEMPT_TYPES__</c>). A guard test holds the constants' text to a golden copy, so the text cannot change
  /// without this version changing with it. Version 2 (#2588): an event an operator excluded from integrity is counted by
  /// neither rule. A pair whose two sides run different versions halts its comparisons until both run the same one.
  /// </summary>
  public const int ELIGIBILITY_SQL_VERSION = 2;

  /// <summary>
  /// The oldest rule-semantics version this release can compare under (#2615): its floor. Version 1 counted cuts and
  /// superseding keys another way across all history (a class D step in <c>rule-versions.txt</c>), so it cannot be
  /// answered without a second fold. Raising the floor drops versions and needs the owner's approval for each. Version 4
  /// (#2865) counts a superseding key in each lane, which changes what every lane holding a key of more than one lane
  /// means across all history, another class D step: versions 2 and 3 are dropped, with the owner's approval recorded in
  /// the ledger, and a peer on them pauses its pairs until it runs version 4.
  /// </summary>
  public const int MIN_VERSION = 4;

  /// <summary>
  /// The oldest SQL eligibility rule version this release can compare under (#2615). Version 2 changed only what a
  /// receiver leaves out of its own comparison (a class B step), so version 1 is answered from the same stored digests.
  /// </summary>
  public const int MIN_ELIGIBILITY_SQL_VERSION = 1;
}
