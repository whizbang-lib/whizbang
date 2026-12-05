// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;
using Whizbang.Rules;

namespace Whizbang.Core.Tests.Rules;

/// <summary>
/// #2362: a type's rules hash every rule field, so a change to any of them changes the hash, and equal rules hash equal.
/// </summary>
[Category("Rules")]
public class TypeRulesTests {
  private static readonly TypeRules _base = new("Contracts.OrderPlaced");

  [Test]
  public async Task Hash_IsSixteenLowercaseHexDigits_AndEqualRulesHashEqualAsync() {
    var hash = _base.Hash();

    await Assert.That(hash.Length).IsEqualTo(16);
    await Assert.That(hash.All(c => char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c))).IsTrue();
    await Assert.That(new TypeRules("Contracts.OrderPlaced").Hash()).IsEqualTo(hash);
  }

  [Test]
  public async Task Canonical_NamesEveryFieldInAFixedOrderAsync() {
    var rules = new TypeRules("Contracts.OrderPlaced") {
      Ephemeral = "WhenConsumed;Memory",
      Superseding = true,
      SupersedingGroup = "g",
      SupersedingKey = "Model",
      Terminal = true,
      EndOfLife = "Archive",
      DigestExempt = true,
      Retired = true,
    };

    await Assert.That(rules.Canonical()).IsEqualTo(
      "type=Contracts.OrderPlaced;ephemeral=WhenConsumed;Memory;superseding=True;group=g;key=Model;terminal=True;"
      + "end_of_life=Archive;digest_exempt=True;retired=True");
    await Assert.That(_base.Canonical()).IsEqualTo(
      "type=Contracts.OrderPlaced;ephemeral=;superseding=False;group=;key=;terminal=False;end_of_life=;digest_exempt=False;"
      + "retired=False");
  }

  /// <summary>Each rule field, changed alone, changes the hash: a rule a fingerprint ignored could differ unseen.</summary>
  [Test]
  public async Task Hash_ChangesWithEveryRuleFieldAsync() {
    TypeRules[] variants = [
      _base with { TypeName = "Contracts.Other" },
      _base with { Ephemeral = "WhenConsumed;Memory" },
      _base with { Superseding = true },
      _base with { SupersedingGroup = "g" },
      _base with { SupersedingKey = "Model" },
      _base with { Terminal = true },
      _base with { EndOfLife = "Archive" },
      _base with { DigestExempt = true },
      // #2329: a retired type is counted by no digest, so two services that disagree on it must halt their pair.
      _base with { Retired = true },
    ];

    var hashes = variants.Select(v => v.Hash()).Append(_base.Hash()).ToList();

    await Assert.That(hashes.Distinct().Count()).IsEqualTo(hashes.Count);
  }

  /// <summary>
  /// #2615 (owner decision N7): the semantics 2 form is the text v0.4521.0 hashed, byte for byte. These hashes were
  /// computed by that tag's own <c>TypeRules</c> (blob 62f33831a6731357f94abdf4d93a57921ad107d2), so a pair that
  /// negotiates version 2 with a service on that release compares the hashes that release sends.
  /// </summary>
  [Test]
  [Arguments("Contracts.OrderPlaced", null, false, null, null, false, null, false, "da327fac491f4f74")]
  [Arguments("Contracts.SessionEnded", "WhenConsumed;PersistedRow", false, null, null, true, null, false, "9b2ad1e049e55ef3")]
  [Arguments("Contracts.PriceSet", null, true, "price", "Sku", false, null, false, "8d625f1a6b840fa5")]
  [Arguments("Contracts.AccountClosed", null, false, null, null, true, "Archive", false, "b724105730d3c14a")]
  [Arguments("Whizbang.Core.SystemEvents.EventAudited", null, false, null, null, false, null, true, "438ef35d879e71db")]
  public async Task Hash_InTheSemantics2Form_IsWhatV0_4521_0HashedAsync(string type, string? ephemeral, bool superseding,
      string? group, string? key, bool terminal, string? endOfLife, bool exempt, string expected) {
    var rules = new TypeRules(type) {
      Ephemeral = ephemeral,
      Superseding = superseding,
      SupersedingGroup = group,
      SupersedingKey = key,
      Terminal = terminal,
      EndOfLife = endOfLife,
      DigestExempt = exempt,
    };

    await Assert.That(rules.Hash(2)).IsEqualTo(expected);
    await Assert.That(rules.Hash(RuleSemantics.VERSION)).IsEqualTo(rules.Hash())
      .Because("the current version's form is the current text");
    await Assert.That(rules.Hash(2)).IsNotEqualTo(rules.Hash()).Because("the forms differ: version 3 added retired=");
  }

  /// <summary>
  /// #2615: a retired type has no semantics 2 form. It hashes a marker no declared type matches, so a version 2 peer that
  /// still declares the type sees it differ (as one-sided retirement does today), and two retired sides agree.
  /// </summary>
  [Test]
  public async Task Hash_OfARetiredTypeInTheSemantics2Form_IsAMarkerNoDeclaredTypeMatchesAsync() {
    var retired = new TypeRules("Contracts.OrderPlaced") { Retired = true };

    await Assert.That(retired.Canonical(2)).IsNull();
    await Assert.That(retired.Hash(2)).IsNotEqualTo(_base.Hash(2));
    await Assert.That(retired.Hash(2)).IsEqualTo(new TypeRules("Contracts.OrderPlaced") { Retired = true, Terminal = true }.Hash(2))
      .Because("a retired type's other fields no longer matter; two retired sides agree");
    await Assert.That(retired.Hash(2).Length).IsEqualTo(16);
  }

  [Test]
  [Arguments(1)]
  [Arguments(RuleSemantics.VERSION + 1)]
  public async Task Canonical_OfAnUnsupportedSemanticsVersion_ThrowsAsync(int version) {
    await Assert.That(() => _base.Canonical(version)).Throws<ArgumentOutOfRangeException>();
  }
}
