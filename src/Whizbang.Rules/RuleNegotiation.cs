// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Rules;

/// <summary>
/// The rules a peer's integrity message carried (#2615): the rule set it was stamped under (its primary version and that
/// version's type hashes), the versions the peer supports, and the same types' hashes in the peer's other supported
/// semantics forms.
/// </summary>
/// <param name="Primary">The version the message was stamped under, and the type hashes in that version's form.</param>
/// <param name="Supported">The versions the peer supports; null from a release that advertises none.</param>
/// <param name="Forms">The type hashes in each other semantics form the peer supports, by semantics version; null for none.</param>
/// <docs>resilience/stream-integrity#rule-version-negotiation</docs>
/// <tests>tests/Whizbang.Core.Tests/Rules/RuleNegotiationTests.cs</tests>
public sealed record RuleStamp(
  RuleSet Primary, RuleVersionSupport? Supported,
  IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>>? Forms) {
  /// <summary>
  /// The versions the peer supports. A peer that advertised none (a release before #2615), or a range that does not hold
  /// the version it stamped (a malformed stamp), supports exactly the version it stamped.
  /// </summary>
  public RuleVersionSupport EffectiveSupport {
    get {
      var primary = new RuleVersion(Primary.SemanticsVersion, Primary.EligibilitySqlVersion);
      return Supported is { } supported && supported.Contains(primary) ? supported : RuleVersionSupport.Exactly(primary);
    }
  }

  /// <summary>The peer's type hashes in the form of <paramref name="semanticsVersion"/>, or null when it sent none.</summary>
  /// <param name="semanticsVersion">A rule-semantics version.</param>
  /// <returns>The hashes, by type name, or null.</returns>
  public IReadOnlyDictionary<string, string>? HashesIn(int semanticsVersion) {
    if (semanticsVersion == Primary.SemanticsVersion) {
      return Primary.TypeHashes;
    }
    return Forms is not null && Forms.TryGetValue(semanticsVersion, out var hashes) ? hashes : null;
  }
}

/// <summary>
/// Negotiates the rule version a service pair compares under (#2615, owner decision 2026-11-30): the highest version
/// both support, axis by axis; then the types both name are compared in that version's form. A pair halts only when
/// the two share no version, or when they declare different rules for a shared type.
/// </summary>
/// <docs>resilience/stream-integrity#rule-version-negotiation</docs>
/// <tests>tests/Whizbang.Core.Tests/Rules/RuleNegotiationTests.cs</tests>
public static class RuleNegotiation {
  /// <summary>Negotiates with a peer and compares the shared types' rules under the negotiated version.</summary>
  /// <param name="mine">This service's supported versions.</param>
  /// <param name="myRules">
  /// This service's rules for the peer's types in the form of the given semantics version (the
  /// <see cref="RuleSet.TypeHashes"/> are read; the versions are set here).
  /// </param>
  /// <param name="theirs">The peer's stamp, or null when its message carried none.</param>
  /// <returns>
  /// The verdict, with <see cref="RulePairVerdict.Negotiated"/> set whenever a shared version exists (an agreed pair, or
  /// one whose shared types' rules differ).
  /// </returns>
  public static RulePairVerdict Negotiate(RuleVersionSupport mine, Func<int, RuleSet> myRules, RuleStamp? theirs) {
    ArgumentNullException.ThrowIfNull(mine);
    ArgumentNullException.ThrowIfNull(myRules);
    if (theirs is null) {
      return new RulePairVerdict(RulePairHaltReason.NoFingerprint, []);
    }
    if (mine.HighestSharedWith(theirs.EffectiveSupport) is not { } version
        || theirs.HashesIn(version.Semantics) is not { } theirHashes) {
      // No shared version; or a peer that claims the version and sent no hashes in its form, which cannot be compared.
      return new RulePairVerdict(RulePairHaltReason.NoSharedVersion, []);
    }
    var ours = new RuleSet(version.Semantics, version.EligibilitySql, myRules(version.Semantics).TypeHashes);
    var peer = new RuleSet(version.Semantics, version.EligibilitySql, theirHashes);
    return ours.CompareWith(peer) with { Negotiated = version };
  }
}
