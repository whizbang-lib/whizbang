// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Whizbang.Core.Tests.Messaging.Compat;

// #2615 (owner decision N7): the rule comparison and the rule fingerprint's wire shape of release v0.4521.0, frozen.
// Copied from the tag, renamed only (an "Old" prefix) and trimmed to what a peer on that release runs when it reads a
// message: never edit the logic. Source blobs at v0.4521.0:
//   src/Whizbang.Rules/TypeRules.cs                 62f33831a6731357f94abdf4d93a57921ad107d2
//   src/Whizbang.Rules/RuleSet.cs                   6cfa60cb23e4f52b7c2b4b74278d6959ee61da5f
//   src/Whizbang.Rules/RuleHashing.cs               3ac932233a93e1b803f1198bb09c3d776c604e9a
//   src/Whizbang.Core/Messaging/RuleFingerprint.cs  f60f3e626da346f1ee687196e89b3685f81321d3

/// <summary>v0.4521.0 <c>TypeRules</c>: the canonical form without <c>retired=</c>.</summary>
internal sealed record OldTypeRules(string TypeName) {
  public string? Ephemeral { get; init; }
  public bool Superseding { get; init; }
  public string? SupersedingGroup { get; init; }
  public string? SupersedingKey { get; init; }
  public bool Terminal { get; init; }
  public string? EndOfLife { get; init; }
  public bool DigestExempt { get; init; }

  public string Canonical() =>
    string.Create(CultureInfo.InvariantCulture,
      $"type={TypeName};ephemeral={Ephemeral};superseding={Superseding};group={SupersedingGroup};key={SupersedingKey};"
      + $"terminal={Terminal};end_of_life={EndOfLife};digest_exempt={DigestExempt}");

  public string Hash() => OldRuleHashing.Short(Canonical());
}

/// <summary>v0.4521.0 <c>RuleHashing</c>.</summary>
internal static class OldRuleHashing {
  internal static string Short(string text) =>
    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));
}

/// <summary>v0.4521.0 <c>RulePairHaltReason</c>.</summary>
internal enum OldRulePairHaltReason {
  None = 0,
  NoFingerprint = 1,
  SemanticsVersion = 2,
  EligibilitySqlVersion = 3,
  TypeRules = 4,
}

/// <summary>v0.4521.0 <c>RulePairVerdict</c>.</summary>
internal sealed record OldRulePairVerdict(OldRulePairHaltReason Reason, IReadOnlyList<string> DifferingTypes) {
  public static OldRulePairVerdict Agrees { get; } = new(OldRulePairHaltReason.None, []);

  public bool IsAgreed => Reason == OldRulePairHaltReason.None;
}

/// <summary>v0.4521.0 <c>RuleSet</c>: the exact-version comparison an old peer runs.</summary>
internal sealed record OldRuleSet(int SemanticsVersion, int EligibilitySqlVersion, IReadOnlyDictionary<string, string> TypeHashes) {
  public string Fingerprint() {
    var text = new StringBuilder();
    text.Append(CultureInfo.InvariantCulture, $"semantics={SemanticsVersion};sql={EligibilitySqlVersion}");
    foreach (var (type, hash) in TypeHashes.OrderBy(t => t.Key, StringComparer.Ordinal)) {
      text.Append(CultureInfo.InvariantCulture, $"\n{type}={hash}");
    }
    return OldRuleHashing.Short(text.ToString());
  }

  public OldRulePairVerdict CompareWith(OldRuleSet? peer) {
    if (peer is null) {
      return new OldRulePairVerdict(OldRulePairHaltReason.NoFingerprint, []);
    }
    if (peer.SemanticsVersion != SemanticsVersion) {
      return new OldRulePairVerdict(OldRulePairHaltReason.SemanticsVersion, []);
    }
    if (peer.EligibilitySqlVersion != EligibilitySqlVersion) {
      return new OldRulePairVerdict(OldRulePairHaltReason.EligibilitySqlVersion, []);
    }
    List<string> differing = [.. TypeHashes
      .Where(mine => peer.TypeHashes.TryGetValue(mine.Key, out var theirs) && !string.Equals(theirs, mine.Value, StringComparison.Ordinal))
      .Select(mine => mine.Key)
      .Order(StringComparer.Ordinal)];
    return differing.Count == 0 ? OldRulePairVerdict.Agrees : new OldRulePairVerdict(OldRulePairHaltReason.TypeRules, differing);
  }
}

/// <summary>v0.4521.0 <c>RuleFingerprint</c>: the wire shape an old peer deserializes.</summary>
internal sealed record OldRuleFingerprint {
  public required int SemanticsVersion { get; init; }
  public required int EligibilitySqlVersion { get; init; }
  public required string Fingerprint { get; init; }
  public List<OldTypeRuleHash> Types { get; init; } = [];

  public static OldRuleFingerprint From(OldRuleSet rules) => new() {
    SemanticsVersion = rules.SemanticsVersion,
    EligibilitySqlVersion = rules.EligibilitySqlVersion,
    Fingerprint = rules.Fingerprint(),
    Types = [.. rules.TypeHashes.OrderBy(t => t.Key, StringComparer.Ordinal)
      .Select(t => new OldTypeRuleHash { Type = t.Key, Hash = t.Value })],
  };

  public OldRuleSet ToRuleSet() {
    var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var type in Types) {
      hashes[type.Type] = type.Hash;
    }
    return new OldRuleSet(SemanticsVersion, EligibilitySqlVersion, hashes);
  }
}

/// <summary>v0.4521.0 <c>TypeRuleHash</c>.</summary>
internal sealed record OldTypeRuleHash {
  public required string Type { get; init; }
  public required string Hash { get; init; }
}

/// <summary>Serialization of the frozen shape with System.Text.Json defaults, as an old peer reads unknown members (ignored).</summary>
[JsonSerializable(typeof(OldRuleFingerprint))]
internal sealed partial class OldRulesJsonContext : JsonSerializerContext;
