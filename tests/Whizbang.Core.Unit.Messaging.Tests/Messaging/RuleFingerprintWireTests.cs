// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Rules;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2362: the rule fingerprint rides every integrity message. It round-trips through the wire JSON on each of the four
/// carriers, and a payload from a release that predates it reads back with none.
/// </summary>
[Category("Messaging")]
public class RuleFingerprintWireTests {
  private static readonly RuleSet _rules = new(RuleSemantics.VERSION, RuleSemantics.ELIGIBILITY_SQL_VERSION,
    new Dictionary<string, string>(StringComparer.Ordinal) { ["Contracts.B"] = "bbbb", ["Contracts.A"] = "aaaa" });

  private static T _roundTrip<T>(T value) {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var json = JsonSerializer.Serialize(value, options.GetTypeInfo(typeof(T)));
    return (T)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(T)))!;
  }

  [Test]
  public async Task From_OrdersTheTypes_AndToRuleSetReadsTheSameRulesBackAsync() {
    var wire = RuleFingerprint.From(_rules);

    await Assert.That(wire.Types.Select(t => t.Type)).IsEquivalentTo(["Contracts.A", "Contracts.B"]);
    await Assert.That(wire.Types[0].Type).IsEqualTo("Contracts.A");
    await Assert.That(wire.Fingerprint).IsEqualTo(_rules.Fingerprint());
    await Assert.That(wire.ToRuleSet().CompareWith(_rules).IsAgreed).IsTrue();
    await Assert.That(wire.ToRuleSet().Fingerprint()).IsEqualTo(_rules.Fingerprint());
    await Assert.That(() => RuleFingerprint.From(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task EveryCarrier_RoundTripsItsFingerprintAsync() {
    var fingerprint = RuleFingerprint.From(_rules);
    var id = Guid.Parse("0193e7a0-0000-7000-8000-000000000001");

    var request = _roundTrip(new RequestIntegrityManifest { RequesterService = "c", Topic = "t", RuleFingerprint = fingerprint });
    var manifest = _roundTrip(new IntegrityManifest {
      ManifestStreamId = id,
      OriginServiceId = id,
      OriginServiceName = "o",
      RuleFingerprint = fingerprint,
    });
    var checkpoint = _roundTrip(new IntegrityCheckpoint {
      CheckpointStreamId = id,
      OriginServiceId = id,
      OriginServiceName = "o",
      FromCommitSequence = 0,
      ToCommitSequence = 1,
      RuleFingerprint = fingerprint,
    });
    var redelivery = _roundTrip(new RequestRedeliveryCommand { RequesterService = "c", Topic = "t", RuleFingerprint = fingerprint });

    foreach (var carried in new[] { request.RuleFingerprint, manifest.RuleFingerprint, checkpoint.RuleFingerprint, redelivery.RuleFingerprint }) {
      await Assert.That(carried).IsNotNull();
      await Assert.That(carried!.Fingerprint).IsEqualTo(fingerprint.Fingerprint);
      await Assert.That(carried.ToRuleSet().CompareWith(_rules).IsAgreed).IsTrue();
    }
  }

  [Test]
  public async Task APayloadFromAnOlderRelease_ReadsBackWithNoFingerprintAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var request = (RequestIntegrityManifest)JsonSerializer.Deserialize("""{"RequesterService":"c","Topic":"t"}""",
      options.GetTypeInfo(typeof(RequestIntegrityManifest)))!;

    await Assert.That(request.RuleFingerprint).IsNull();
    await Assert.That(_rules.CompareWith(request.RuleFingerprint?.ToRuleSet()).Reason).IsEqualTo(RulePairHaltReason.NoFingerprint);
  }

  private static readonly RuleSet _v2 = new(2, 1,
    new Dictionary<string, string>(StringComparer.Ordinal) { ["Contracts.B"] = "bb22", ["Contracts.A"] = "aa22" });

  /// <summary>#2615: a stamp carries its range and its hashes in each other form, lined up with its types.</summary>
  [Test]
  public async Task From_WithARangeAndForms_CarriesBoth_AndToStampReadsThemBackAsync() {
    var wire = RuleFingerprint.From(_rules, RuleVersionSupport.Current, [_v2]);

    await Assert.That(wire.MinSemanticsVersion).IsEqualTo(RuleSemantics.MIN_VERSION);
    await Assert.That(wire.MaxSemanticsVersion).IsEqualTo(RuleSemantics.VERSION);
    await Assert.That(wire.MinEligibilitySqlVersion).IsEqualTo(RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION);
    await Assert.That(wire.MaxEligibilitySqlVersion).IsEqualTo(RuleSemantics.ELIGIBILITY_SQL_VERSION);
    await Assert.That(wire.Forms.Single().SemanticsVersion).IsEqualTo(2);
    await Assert.That(wire.Forms.Single().Hashes).IsEquivalentTo(["aa22", "bb22"]);
    await Assert.That(wire.Forms.Single().Hashes[0]).IsEqualTo("aa22").Because("in Types order");

    var stamp = _roundTrip(new RequestIntegrityManifest { RequesterService = "c", Topic = "t", RuleFingerprint = wire })
      .RuleFingerprint!.ToStamp();

    await Assert.That(stamp.Supported).IsEqualTo(RuleVersionSupport.Current);
    await Assert.That(stamp.Primary.Fingerprint()).IsEqualTo(_rules.Fingerprint());
    await Assert.That(stamp.HashesIn(2)!["Contracts.A"]).IsEqualTo("aa22");
    await Assert.That(stamp.HashesIn(2)!["Contracts.B"]).IsEqualTo("bb22");
    await Assert.That(() => RuleFingerprint.From(_rules, null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => RuleFingerprint.From(_rules, RuleVersionSupport.Current, null!)).Throws<ArgumentNullException>();
  }

  /// <summary>#2615: a stamp from a release before #2615 carries no range and no forms: it supports its stamped version.</summary>
  [Test]
  public async Task ToStamp_OfAStampWithNoRange_HasNoRangeAndNoFormsAsync() {
    var stamp = RuleFingerprint.From(_rules).ToStamp();

    await Assert.That(stamp.Supported).IsNull();
    await Assert.That(stamp.Forms).IsEmpty();
    await Assert.That(stamp.EffectiveSupport).IsEqualTo(RuleVersionSupport.Exactly(
      new RuleVersion(RuleSemantics.VERSION, RuleSemantics.ELIGIBILITY_SQL_VERSION)));
  }

  /// <summary>#2615: a malformed range is not believed, so the sender supports exactly its stamped version.</summary>
  [Test]
  [Arguments(null, 3, 1, 2)]
  [Arguments(2, null, 1, 2)]
  [Arguments(0, 3, 1, 2)]
  [Arguments(3, 2, 1, 2)]
  [Arguments(2, 3, null, 2)]
  [Arguments(2, 3, 1, null)]
  [Arguments(2, 3, 0, 2)]
  [Arguments(2, 3, 2, 1)]
  public async Task ToStamp_OfAMalformedRange_LeavesTheRangeOutAsync(int? semMin, int? semMax, int? sqlMin, int? sqlMax) {
    var wire = RuleFingerprint.From(_rules) with {
      MinSemanticsVersion = semMin,
      MaxSemanticsVersion = semMax,
      MinEligibilitySqlVersion = sqlMin,
      MaxEligibilitySqlVersion = sqlMax,
    };

    await Assert.That(wire.ToStamp().Supported).IsNull();
  }

  /// <summary>#2615: a form whose hashes do not line up with the types cannot be compared, so it is left out.</summary>
  [Test]
  public async Task ToStamp_OfAFormThatDoesNotLineUpWithTheTypes_LeavesItOutAsync() {
    var wire = RuleFingerprint.From(_rules) with {
      Forms = [new RuleHashForm { SemanticsVersion = 2, Hashes = ["only-one"] }, new RuleHashForm { SemanticsVersion = 5, Hashes = ["a4", "b4"] }],
    };

    var stamp = wire.ToStamp();

    await Assert.That(stamp.HashesIn(2)).IsNull();
    await Assert.That(stamp.HashesIn(5)!["Contracts.B"]).IsEqualTo("b4");
  }
}
