// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Rules;

namespace Whizbang.Core.Tests.Messaging.Compat;

/// <summary>
/// #2615 (owner decision N7): a peer on v0.4521.0, the stable release that runs rule semantics 2 and eligibility SQL 1
/// and knows nothing of negotiation, is understood by this release and understands it. #2865 (owner decision
/// 2026-12-06): rule semantics 4 dropped versions 2 and 3, so the pair no longer compares: each side reads the other's
/// message and pauses (this release as sharing no version, the old code as a semantics version mismatch), and nothing
/// is compared, repaired or redelivered until the peer runs version 4. Its side runs the frozen code
/// of that tag (<see cref="OldRuleSet"/>, <see cref="OldRuleFingerprint"/>); its message is a fixture that tag's own
/// types serialized.
/// </summary>
[Category("Messaging")]
public class V0_4521_0CompatibilityTests {
  private const string PEER = "stable-peer";

  /// <summary>
  /// The rule fingerprint v0.4521.0 sends for <see cref="_types"/>: serialized by that tag's own <c>RuleFingerprint</c>
  /// and <c>RuleSet</c> (built from the tag's sources, System.Text.Json defaults, as its wire writes them).
  /// </summary>
  private const string FIXTURE = """
    {
      "SemanticsVersion": 2,
      "EligibilitySqlVersion": 1,
      "Fingerprint": "02f667531bf3aa08",
      "Types": [
        { "Type": "Contracts.AccountClosed", "Hash": "b724105730d3c14a" },
        { "Type": "Contracts.OrderPlaced", "Hash": "da327fac491f4f74" },
        { "Type": "Contracts.PriceSet", "Hash": "8d625f1a6b840fa5" },
        { "Type": "Contracts.SessionEnded", "Hash": "9b2ad1e049e55ef3" },
        { "Type": "Whizbang.Core.SystemEvents.EventAudited", "Hash": "438ef35d879e71db" }
      ]
    }
    """;

  private static readonly TypeRules[] _types = [
    new("Contracts.OrderPlaced"),
    new("Contracts.SessionEnded") { Ephemeral = "WhenConsumed;PersistedRow", Terminal = true },
    new("Contracts.PriceSet") { Superseding = true, SupersedingGroup = "price", SupersedingKey = "Sku" },
    new("Contracts.AccountClosed") { EndOfLife = "Archive", Terminal = true },
    new("Whizbang.Core.SystemEvents.EventAudited") { DigestExempt = true },
  ];

  /// <summary>The same rules as the old peer declares them, in the old code.</summary>
  private static OldRuleSet _oldPeersOwnRules() => new(2, 1, _types.ToDictionary(t => t.TypeName, t => new OldTypeRules(t.TypeName) {
    Ephemeral = t.Ephemeral,
    Superseding = t.Superseding,
    SupersedingGroup = t.SupersedingGroup,
    SupersedingKey = t.SupersedingKey,
    Terminal = t.Terminal,
    EndOfLife = t.EndOfLife,
    DigestExempt = t.DigestExempt,
  }.Hash(), StringComparer.Ordinal));

  private sealed class Rules : IRuleFingerprintSource {
    public RuleVersionSupport Supported => RuleVersionSupport.Current;

    public RuleSet RulesFor(IEnumerable<string>? eventTypes, int semanticsVersion) {
      var wanted = eventTypes?.Select(RuleTypeName.Of).ToHashSet(StringComparer.Ordinal);
      return new RuleSet(semanticsVersion, RuleSemantics.ELIGIBILITY_SQL_VERSION, _types
        .Where(t => wanted?.Contains(t.TypeName) != false)
        .ToDictionary(t => t.TypeName, t => t.Hash(semanticsVersion), StringComparer.Ordinal));
    }
  }

  private static IntegrityPairGuard _guard() =>
    new(new Rules(), Options.Create(new StreamIntegrityOptions()), NullLogger<IntegrityPairGuard>.Instance);

  private static RuleFingerprint _readFixture() =>
    (RuleFingerprint)JsonSerializer.Deserialize(FIXTURE, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(RuleFingerprint)))!;

  /// <summary>What the old peer reads of a message this release sends: the frozen shape, unknown members ignored.</summary>
  private static OldRuleFingerprint _asTheOldPeerReadsIt(RuleFingerprint stamp) {
    var json = JsonSerializer.Serialize(stamp, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(RuleFingerprint)));
    return JsonSerializer.Deserialize(json, OldRulesJsonContext.Default.OldRuleFingerprint)!;
  }

  [Test]
  public async Task TheFixture_IsWhatTheOldCodeSendsForThoseRulesAsync() {
    var sent = OldRuleFingerprint.From(_oldPeersOwnRules());

    await Assert.That(sent.Fingerprint).IsEqualTo("02f667531bf3aa08")
      .Because("the frozen code reproduces the tag's own output, so it is the code that release runs");
    await Assert.That(JsonSerializer.Deserialize(FIXTURE, OldRulesJsonContext.Default.OldRuleFingerprint)!.ToRuleSet()
      .CompareWith(_oldPeersOwnRules()).IsAgreed).IsTrue();
  }

  [Test]
  public async Task AMessageFromTheOldRelease_IsUnderstood_AndPausesThePairAsync() {
    var guard = _guard();

    var verdict = guard.Admit(PEER, IntegrityPairSide.Consumer, _readFixture());

    await Assert.That(verdict.Reason).IsEqualTo(RulePairHaltReason.NoSharedVersion)
      .Because("the old release runs rule semantics 2, which this release no longer compares under (#2865)");
    await Assert.That(verdict.Negotiated).IsNull();
    await Assert.That(IntegrityPairGuard.IsRulesVersionPause(verdict.Reason)).IsTrue().Because("a pause, not a halt to alert on");
  }

  [Test]
  public async Task OurStamp_ToThatPeer_IsReadByTheOldCode_WhichHaltsTheComparisonAsync() {
    var guard = _guard();
    _ = guard.Admit(PEER, IntegrityPairSide.Origin, _readFixture());

    var read = _asTheOldPeerReadsIt(guard.StampFor(PEER, IntegrityPairSide.Origin, _types.Select(t => t.TypeName)));

    await Assert.That(_oldPeersOwnRules().CompareWith(read.ToRuleSet()).Reason).IsEqualTo(OldRulePairHaltReason.SemanticsVersion)
      .Because("the old code reads the message, though it carries more fields, and halts: it compares nothing either");
  }

  [Test]
  public async Task OurCheckpoint_WithNoConsumerSeen_IsReadByTheOldCode_WhichHaltsItAsync() {
    var read = _asTheOldPeerReadsIt(_guard().StampBroadcast(null));

    await Assert.That(_oldPeersOwnRules().CompareWith(read.ToRuleSet()).Reason).IsEqualTo(OldRulePairHaltReason.SemanticsVersion)
      .Because("a checkpoint is stamped at the floor, now version 4, which the stable release does not run");
  }

  /// <summary>Positive control: the old code halts a message stamped at this release's newest, so the tests above could fail.</summary>
  [Test]
  public async Task OurStamp_AtTheNewestVersion_IsHaltedByTheOldCodeAsync() {
    var read = _asTheOldPeerReadsIt(_guard().StampFor(PEER, IntegrityPairSide.Origin, null));

    await Assert.That(_oldPeersOwnRules().CompareWith(read.ToRuleSet()).Reason).IsEqualTo(OldRulePairHaltReason.SemanticsVersion);
  }
}
