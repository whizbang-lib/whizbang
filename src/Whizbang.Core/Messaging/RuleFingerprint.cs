// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Rules;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The eligibility rules a service applies to the event types an integrity message is about (#2362), as the message
/// carries them: both rule versions, the fingerprint, and each covered type's rule hash. Every manifest request,
/// manifest, checkpoint and redelivery request carries one; the receiver compares it with its own rules over the types
/// both name and halts the pair on a mismatch. A message without one comes from a release that predates it and is a
/// mismatch too.
/// </summary>
/// <remarks>
/// #2615: the primary fields (both versions, the fingerprint and <see cref="Types"/>) keep their meaning, the version the
/// message is stamped under, so a release before #2615 still reads them. The range fields and <see cref="Forms"/> are
/// optional and say which other versions the sender supports and its type hashes in each other semantics form, so a
/// receiver can negotiate the highest version both support. A release before #2615 sends neither and supports exactly
/// its stamped version.
/// </remarks>
/// <docs>resilience/stream-integrity#rule-fingerprint</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RuleFingerprintWireTests.cs</tests>
public sealed record RuleFingerprint {
  /// <summary>The sender's <see cref="RuleSemantics.VERSION"/>.</summary>
  public required int SemanticsVersion { get; init; }

  /// <summary>The sender's <see cref="RuleSemantics.ELIGIBILITY_SQL_VERSION"/>.</summary>
  public required int EligibilitySqlVersion { get; init; }

  /// <summary>The fingerprint over the covered types (<see cref="RuleSet.Fingerprint"/>), for logs and reports.</summary>
  public required string Fingerprint { get; init; }

  /// <summary>Each covered type the sender knows, with its rule hash.</summary>
  public List<TypeRuleHash> Types { get; init; } = [];

  /// <summary>#2615: the oldest rule-semantics version the sender supports; null from a release before #2615.</summary>
  public int? MinSemanticsVersion { get; init; }

  /// <summary>#2615: the newest rule-semantics version the sender supports; null from a release before #2615.</summary>
  public int? MaxSemanticsVersion { get; init; }

  /// <summary>#2615: the oldest SQL eligibility rule version the sender supports; null from a release before #2615.</summary>
  public int? MinEligibilitySqlVersion { get; init; }

  /// <summary>#2615: the newest SQL eligibility rule version the sender supports; null from a release before #2615.</summary>
  public int? MaxEligibilitySqlVersion { get; init; }

  /// <summary>
  /// #2615: the covered types' hashes in each other semantics form the sender supports, in <see cref="Types"/> order.
  /// Empty from a release before #2615.
  /// </summary>
  public List<RuleHashForm> Forms { get; init; } = [];

  /// <summary>The wire form of a rule set.</summary>
  /// <param name="rules">The rules.</param>
  /// <returns>The fingerprint the message carries.</returns>
  public static RuleFingerprint From(RuleSet rules) {
    ArgumentNullException.ThrowIfNull(rules);
    return new RuleFingerprint {
      SemanticsVersion = rules.SemanticsVersion,
      EligibilitySqlVersion = rules.EligibilitySqlVersion,
      Fingerprint = rules.Fingerprint(),
      Types = [.. rules.TypeHashes.OrderBy(t => t.Key, StringComparer.Ordinal)
        .Select(t => new TypeRuleHash { Type = t.Key, Hash = t.Value })],
    };
  }

  /// <summary>
  /// #2615: the wire form of a stamp: the rule set it is stamped under, the versions the sender supports, and the same
  /// types' hashes in each other form.
  /// </summary>
  /// <param name="primary">The rules in the version the message is stamped under.</param>
  /// <param name="supported">The versions the sender supports.</param>
  /// <param name="otherForms">The same types' rules in each other semantics form; each names every type of <paramref name="primary"/>.</param>
  /// <returns>The fingerprint the message carries.</returns>
  public static RuleFingerprint From(RuleSet primary, RuleVersionSupport supported, IEnumerable<RuleSet> otherForms) {
    ArgumentNullException.ThrowIfNull(supported);
    ArgumentNullException.ThrowIfNull(otherForms);
    var wire = From(primary);
    return wire with {
      MinSemanticsVersion = supported.Semantics.Min,
      MaxSemanticsVersion = supported.Semantics.Max,
      MinEligibilitySqlVersion = supported.EligibilitySql.Min,
      MaxEligibilitySqlVersion = supported.EligibilitySql.Max,
      Forms = [.. otherForms.Select(form => new RuleHashForm {
        SemanticsVersion = form.SemanticsVersion,
        Hashes = [.. wire.Types.Select(t => form.TypeHashes[t.Type])],
      })],
    };
  }

  /// <summary>
  /// #2615: what the message carried, for the negotiation. A range that is missing or malformed (a bound missing, below
  /// version 1, or reversed) is left out, so the sender supports exactly its stamped version; a form whose hashes do not
  /// line up with <see cref="Types"/> is left out, so that version cannot be compared.
  /// </summary>
  /// <returns>The stamp.</returns>
  public RuleStamp ToStamp() {
    RuleVersionSupport? supported = null;
    if (MinSemanticsVersion is int semMin && MaxSemanticsVersion is int semMax && semMin >= 1 && semMax >= semMin
        && MinEligibilitySqlVersion is int sqlMin && MaxEligibilitySqlVersion is int sqlMax && sqlMin >= 1 && sqlMax >= sqlMin) {
      supported = new RuleVersionSupport(new RuleVersionRange(semMin, semMax), new RuleVersionRange(sqlMin, sqlMax));
    }
    var forms = new Dictionary<int, IReadOnlyDictionary<string, string>>();
    foreach (var form in Forms.Where(f => f.Hashes.Count == Types.Count)) {
      var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
      for (var i = 0; i < Types.Count; i++) {
        hashes[Types[i].Type] = form.Hashes[i];
      }
      forms[form.SemanticsVersion] = hashes;
    }
    return new RuleStamp(ToRuleSet(), supported, forms);
  }

  /// <summary>The rule set the message carried, for the comparison.</summary>
  /// <returns>The rules.</returns>
  public RuleSet ToRuleSet() {
    var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var type in Types) {
      hashes[type.Type] = type.Hash;
    }
    return new RuleSet(SemanticsVersion, EligibilitySqlVersion, hashes);
  }
}

/// <summary>One event type's rule hash on the wire (#2362).</summary>
/// <docs>resilience/stream-integrity#rule-fingerprint</docs>
public sealed record TypeRuleHash {
  /// <summary>The type's name without its assembly.</summary>
  public required string Type { get; init; }

  /// <summary>Its <see cref="TypeRules.Hash"/>.</summary>
  public required string Hash { get; init; }
}

/// <summary>
/// #2615: a message's covered types' rule hashes in one more semantics form the sender supports, in the order of
/// <see cref="RuleFingerprint.Types"/>, so a receiver that negotiates that version can compare them.
/// </summary>
/// <docs>resilience/stream-integrity#rule-version-negotiation</docs>
public sealed record RuleHashForm {
  /// <summary>The rule-semantics version whose form the hashes are in.</summary>
  public required int SemanticsVersion { get; init; }

  /// <summary>Each covered type's <see cref="TypeRules.Hash(int)"/> in that form, in <see cref="RuleFingerprint.Types"/> order.</summary>
  public List<string> Hashes { get; init; } = [];
}
