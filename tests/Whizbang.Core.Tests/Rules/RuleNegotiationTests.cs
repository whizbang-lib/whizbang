// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;
using Whizbang.Rules;

namespace Whizbang.Core.Tests.Rules;

/// <summary>
/// #2615 (owner decision 2026-11-30): a service pair compares under the highest rule version both support, axis by
/// axis, comparing the shared types in that version's form, and halts only when the two share no version or declare
/// different rules for a shared type.
/// </summary>
[Category("Rules")]
public class RuleNegotiationTests {
  private const string SHARED = "Contracts.OrderPlaced";

  private static RuleVersionSupport _support(int semMin, int semMax, int sqlMin, int sqlMax) =>
    new(new RuleVersionRange(semMin, semMax), new RuleVersionRange(sqlMin, sqlMax));

  /// <summary>This side's rules: the shared type's hash is "h{semantics}", so a test sees which form was compared.</summary>
  private static RuleSet _mine(int semantics) =>
    new(semantics, 99, new Dictionary<string, string>(StringComparer.Ordinal) { [SHARED] = $"h{semantics}" });

  private static Dictionary<string, string> _hashes(string hash) => new(StringComparer.Ordinal) { [SHARED] = hash };

  private static RuleStamp _stamp(int semantics, int sql, string hash, RuleVersionSupport? supported = null,
      Dictionary<int, IReadOnlyDictionary<string, string>>? forms = null) =>
    new(new RuleSet(semantics, sql, _hashes(hash)), supported, forms);

  [Test]
  public async Task Range_RejectsAnEmptyRangeOrOneBelowVersionOneAsync() {
    await Assert.That(() => new RuleVersionRange(0, 1)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => new RuleVersionRange(3, 2)).Throws<ArgumentOutOfRangeException>();
    var range = new RuleVersionRange(2, 3);
    await Assert.That(range.Min).IsEqualTo(2);
    await Assert.That(range.Max).IsEqualTo(3);
    await Assert.That(range.ToString()).IsEqualTo("2..3");
    await Assert.That(new RuleVersionRange(2, 2).ToString()).IsEqualTo("2");
  }

  [Test]
  public async Task Range_ContainsOnlyItsBoundsAndWhatLiesBetweenAsync() {
    var range = new RuleVersionRange(2, 4);

    await Assert.That(range.Contains(1)).IsFalse();
    await Assert.That(range.Contains(2)).IsTrue();
    await Assert.That(range.Contains(3)).IsTrue();
    await Assert.That(range.Contains(4)).IsTrue();
    await Assert.That(range.Contains(5)).IsFalse();
  }

  [Test]
  [Arguments(2, 3, 2, 3, 3)]
  [Arguments(2, 3, 1, 2, 2)]
  [Arguments(1, 2, 2, 5, 2)]
  [Arguments(3, 3, 3, 3, 3)]
  [Arguments(1, 1, 2, 3, null)]
  [Arguments(4, 5, 2, 3, null)]
  public async Task Range_HighestSharedWith_IsTheHighestVersionBothHoldOrNoneAsync(
      int aMin, int aMax, int bMin, int bMax, int? expected) {
    var a = new RuleVersionRange(aMin, aMax);
    var b = new RuleVersionRange(bMin, bMax);

    await Assert.That(a.HighestSharedWith(b)).IsEqualTo(expected);
    await Assert.That(b.HighestSharedWith(a)).IsEqualTo(expected).Because("negotiation is symmetric");
  }

  [Test]
  public async Task Support_Current_IsTheFloorToTheNewestVersionOfEachAxisAsync() {
    var current = RuleVersionSupport.Current;

    await Assert.That(current.Max).IsEqualTo(new RuleVersion(RuleSemantics.VERSION, RuleSemantics.ELIGIBILITY_SQL_VERSION));
    await Assert.That(current.Min).IsEqualTo(new RuleVersion(RuleSemantics.MIN_VERSION, RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION));
    // #2865: with the semantics floor at its newest the range is one version, written alone.
    await Assert.That(current.ToString()).IsEqualTo(
      $"semantics {RuleSemantics.VERSION}, eligibility SQL {RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION}..{RuleSemantics.ELIGIBILITY_SQL_VERSION}");
  }

  [Test]
  public async Task Support_Exactly_HoldsOneVersion_AndContainsChecksBothAxesAsync() {
    var exactly = RuleVersionSupport.Exactly(new RuleVersion(2, 1));

    await Assert.That(exactly.Min).IsEqualTo(new RuleVersion(2, 1));
    await Assert.That(exactly.Max).IsEqualTo(new RuleVersion(2, 1));
    await Assert.That(exactly.Contains(new RuleVersion(2, 1))).IsTrue();
    await Assert.That(exactly.Contains(new RuleVersion(3, 1))).IsFalse();
    await Assert.That(exactly.Contains(new RuleVersion(2, 2))).IsFalse();
  }

  [Test]
  public async Task Support_HighestSharedWith_NegotiatesEachAxisOnItsOwn_AndNeedsBothAsync() {
    var mine = _support(2, 3, 1, 2);

    await Assert.That(mine.HighestSharedWith(_support(2, 2, 1, 1))).IsEqualTo(new RuleVersion(2, 1));
    await Assert.That(mine.HighestSharedWith(_support(3, 4, 1, 1))).IsEqualTo(new RuleVersion(3, 1));
    await Assert.That(mine.HighestSharedWith(_support(2, 2, 2, 3))).IsEqualTo(new RuleVersion(2, 2));
    await Assert.That(mine.HighestSharedWith(_support(1, 1, 1, 2))).IsNull().Because("no shared semantics version");
    await Assert.That(mine.HighestSharedWith(_support(2, 3, 3, 3))).IsNull().Because("no shared SQL version");
    await Assert.That(() => mine.HighestSharedWith(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Stamp_WithoutARange_SupportsExactlyItsPrimaryVersionAsync() {
    var stamp = _stamp(2, 1, "x");

    await Assert.That(stamp.EffectiveSupport).IsEqualTo(RuleVersionSupport.Exactly(new RuleVersion(2, 1)));
  }

  [Test]
  public async Task Stamp_WithARangeThatHoldsItsPrimary_SupportsTheRange_ElseOnlyItsPrimaryAsync() {
    var wide = _support(2, 3, 1, 2);

    await Assert.That(_stamp(2, 1, "x", wide).EffectiveSupport).IsEqualTo(wide);
    await Assert.That(_stamp(4, 1, "x", wide).EffectiveSupport)
      .IsEqualTo(RuleVersionSupport.Exactly(new RuleVersion(4, 1)))
      .Because("a range that does not hold the stamped version is malformed, so only the stamped version is believed");
  }

  [Test]
  public async Task Stamp_HashesIn_ReadsThePrimaryOrAFormOrNothingAsync() {
    var forms = new Dictionary<int, IReadOnlyDictionary<string, string>> { [3] = _hashes("form3") };

    await Assert.That(_stamp(2, 1, "primary", forms: forms).HashesIn(2)![SHARED]).IsEqualTo("primary");
    await Assert.That(_stamp(2, 1, "primary", forms: forms).HashesIn(3)![SHARED]).IsEqualTo("form3");
    await Assert.That(_stamp(2, 1, "primary", forms: forms).HashesIn(4)).IsNull();
    await Assert.That(_stamp(2, 1, "primary").HashesIn(3)).IsNull().Because("no forms at all");
  }

  [Test]
  public async Task Negotiate_NoStamp_IsNoFingerprint_WithNoVersionAsync() {
    var verdict = RuleNegotiation.Negotiate(_support(2, 3, 1, 2), _mine, null);

    await Assert.That(verdict.Reason).IsEqualTo(RulePairHaltReason.NoFingerprint);
    await Assert.That(verdict.Negotiated).IsNull();
  }

  /// <summary>An old peer (a release that advertises no range) is compared under its version, in its version's form.</summary>
  [Test]
  public async Task Negotiate_AnOldPeerWithinTheRange_AgreesUnderItsVersion_InItsFormAsync() {
    var verdict = RuleNegotiation.Negotiate(_support(2, 3, 1, 2), _mine, _stamp(2, 1, "h2"));

    await Assert.That(verdict.IsAgreed).IsTrue();
    await Assert.That(verdict.Negotiated).IsEqualTo(new RuleVersion(2, 1));
  }

  [Test]
  public async Task Negotiate_TwoRanges_AgreeUnderTheHighestSharedVersion_ReadingThePeersFormOfItAsync() {
    var forms = new Dictionary<int, IReadOnlyDictionary<string, string>> { [3] = _hashes("h3") };
    var verdict = RuleNegotiation.Negotiate(_support(2, 3, 1, 2), _mine, _stamp(2, 1, "h2", _support(2, 4, 1, 3), forms));

    await Assert.That(verdict.IsAgreed).IsTrue();
    await Assert.That(verdict.Negotiated).IsEqualTo(new RuleVersion(3, 2))
      .Because("the peer stamped 2 for an older guess, but both support 3 and SQL 2");
  }

  [Test]
  public async Task Negotiate_NoSharedVersion_IsNoSharedVersion_WithNoVersionAsync() {
    var below = RuleNegotiation.Negotiate(_support(2, 3, 1, 2), _mine, _stamp(1, 1, "h1"));
    var above = RuleNegotiation.Negotiate(_support(2, 3, 1, 2), _mine, _stamp(5, 3, "h5", _support(4, 5, 3, 3)));

    await Assert.That(below.Reason).IsEqualTo(RulePairHaltReason.NoSharedVersion);
    await Assert.That(below.Negotiated).IsNull();
    await Assert.That(above.Reason).IsEqualTo(RulePairHaltReason.NoSharedVersion);
  }

  [Test]
  public async Task Negotiate_APeerClaimingAVersionWithoutItsForm_IsNoSharedVersionAsync() {
    var verdict = RuleNegotiation.Negotiate(_support(2, 3, 1, 2), _mine, _stamp(2, 1, "h2", _support(2, 3, 1, 2)));

    await Assert.That(verdict.Reason).IsEqualTo(RulePairHaltReason.NoSharedVersion)
      .Because("version 3 is shared but the peer sent no hashes in its form, so nothing can be compared");
  }

  [Test]
  public async Task Negotiate_ASharedTypesRulesDiffer_IsTypeRules_UnderTheNegotiatedVersionAsync() {
    var verdict = RuleNegotiation.Negotiate(_support(2, 3, 1, 2), _mine, _stamp(2, 1, "changed"));

    await Assert.That(verdict.Reason).IsEqualTo(RulePairHaltReason.TypeRules);
    await Assert.That(verdict.DifferingTypes).IsEquivalentTo([SHARED]);
    await Assert.That(verdict.Negotiated).IsEqualTo(new RuleVersion(2, 1));
  }

  [Test]
  public async Task Negotiate_RejectsNullArgumentsAsync() {
    await Assert.That(() => RuleNegotiation.Negotiate(null!, _mine, null)).Throws<ArgumentNullException>();
    await Assert.That(() => RuleNegotiation.Negotiate(_support(2, 3, 1, 2), null!, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task CompareWith_NegotiatesNothingAsync() {
    var verdict = _mine(3).CompareWith(_mine(3));

    await Assert.That(verdict.IsAgreed).IsTrue();
    await Assert.That(verdict.Negotiated).IsNull();
  }
}
