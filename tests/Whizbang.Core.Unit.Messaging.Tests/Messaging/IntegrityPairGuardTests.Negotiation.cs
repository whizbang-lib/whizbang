// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Rules;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2615 (owner decisions 2026-11-30 and 2026-12-04): the guard compares a pair under the highest rule version both
/// support, remembers it per pair in memory (N4), stamps each message to a peer under it, stamps a checkpoint under the
/// oldest version negotiated with a recent consumer or the floor (N3), and reports a change of version once.
/// </summary>
public partial class IntegrityPairGuardTests {
  private const string CONSUMER_A = "consumer-a";
  private const string CONSUMER_B = "consumer-b";

  /// <summary>Real rules, hashed in each version's form, so a test sees which form a stamp carries.</summary>
  private sealed class VersionedRules(params TypeRules[] types) : IRuleFingerprintSource {
    public RuleVersionSupport Supported => RuleVersionSupport.Current;

    public RuleSet RulesFor(IEnumerable<string>? eventTypes, int semanticsVersion) {
      var wanted = eventTypes?.Select(RuleTypeName.Of).ToHashSet(StringComparer.Ordinal);
      return new RuleSet(semanticsVersion, RuleSemantics.ELIGIBILITY_SQL_VERSION, types
        .Where(t => wanted?.Contains(t.TypeName) != false)
        .ToDictionary(t => t.TypeName, t => t.Hash(semanticsVersion), StringComparer.Ordinal));
    }
  }

  private static readonly TypeRules _shared = new(SHARED);

  /// <summary>
  /// A peer on a release before #2615: one version, its form's hashes, no range and no forms. A version this release no
  /// longer supports has no form here, so its hash is opaque; it is never compared.
  /// </summary>
  private static RuleFingerprint _oldPeer(int semantics, int sql) =>
    RuleFingerprint.From(new RuleSet(semantics, sql, new Dictionary<string, string>(StringComparer.Ordinal) {
      [SHARED] = RuleVersionSupport.Current.Semantics.Contains(semantics) ? _shared.Hash(semantics) : "opaque",
    }));

  /// <summary>A peer on this release, stamped at its newest, as a first message is.</summary>
  private static RuleFingerprint _newPeer() {
    var source = new VersionedRules(_shared);
    return RuleFingerprint.From(source.RulesFor(null), RuleVersionSupport.Current, []);   // #2865: one semantics form
  }

  /// <summary>
  /// Rules that support more than one version, as a release does while a rule change rolls through a fleet: semantics
  /// 3..4 and eligibility SQL 1..2. Each semantics form hashes the shared type differently, so a stamp shows which forms
  /// it carries. The real rules support one semantics version since #2865 raised the floor; this guard code serves the
  /// next rule version.
  /// </summary>
  private sealed class MultiVersionRules : IRuleFingerprintSource {
    public static readonly RuleVersionSupport Range = new(new RuleVersionRange(3, 4), new RuleVersionRange(1, 2));

    public RuleVersionSupport Supported => Range;

    public RuleSet RulesFor(IEnumerable<string>? eventTypes, int semanticsVersion) =>
      new(semanticsVersion, Range.EligibilitySql.Max, new Dictionary<string, string>(StringComparer.Ordinal) {
        [SHARED] = $"form-{semanticsVersion}",
      });
  }

  /// <summary>A peer that supports exactly one version, with the shared type's hash in that version's form.</summary>
  private static RuleFingerprint _peerAt(int semantics, int sql) =>
    RuleFingerprint.From(new RuleSet(semantics, sql, new Dictionary<string, string>(StringComparer.Ordinal) {
      [SHARED] = $"form-{semantics}",
    }), RuleVersionSupport.Exactly(new RuleVersion(semantics, sql)), []);

  /// <summary>
  /// #2615: a stamp carries this service's hashes in every other semantics form it supports, so a peer that negotiates
  /// another version compares without asking again. With semantics 3..4 supported, a stamp under 4 carries 3's form.
  /// </summary>
  [Test]
  public async Task StampFor_WithAnotherSemanticsVersionSupported_CarriesItsHashesInThatFormAsync() {
    var (guard, _, _, services) = _guard(new MultiVersionRules());
    await using var owned = services;

    var stamp = guard.StampFor(PEER, IntegrityPairSide.Consumer, [SHARED]);

    await Assert.That((stamp.SemanticsVersion, stamp.EligibilitySqlVersion)).IsEqualTo((4, 2))
      .Because("before any negotiation a peer is stamped under this service's newest version");
    await Assert.That(stamp.Types.Select(t => t.Hash)).IsEquivalentTo(["form-4"]);
    await Assert.That((stamp.MinSemanticsVersion, stamp.MaxSemanticsVersion)).IsEqualTo(((int?)3, (int?)4));
    var other = stamp.Forms.Single();
    await Assert.That(other.SemanticsVersion).IsEqualTo(3).Because("every supported version but the stamped one");
    await Assert.That(other.Hashes).IsEquivalentTo(["form-3"]);
  }

  /// <summary>
  /// #2615: a change of negotiated version is counted with its direction and logged once, on every axis: down on the
  /// eligibility SQL rule within one semantics version, up on it, down across semantics versions, and up across them.
  /// </summary>
  [Test]
  public async Task Admit_EveryDirectionOfAVersionChange_IsCountedAndLoggedAsSuchAsync() {
    var (guard, log, _, services) = _guard(new MultiVersionRules());
    await using var owned = services;
    using var changes = new Recorder<long>(services.GetRequiredService<IMeterFactory>(),
      "whizbang.stream_integrity.pair_rules_version_changes");

    var steps = new[] { (4, 1), (4, 2), (3, 2), (4, 2) };
    foreach (var (semantics, sql) in steps) {
      var verdict = guard.Admit(PEER, IntegrityPairSide.Origin, _peerAt(semantics, sql));
      await Assert.That(verdict.Negotiated).IsEqualTo(new RuleVersion(semantics, sql))
        .Because("precondition: the pair moves to each version its peer supports");
    }

    await Assert.That(changes.GetMeasurementSnapshot().Select(m => (string)m.Tags["direction"]!).ToList())
      .IsEquivalentTo(["down", "up", "down", "up"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("from the newest (4, 2): a lower SQL rule, a higher one, a lower semantics version, a higher one");
    var lines = log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
    await Assert.That(lines.Count).IsEqualTo(4).Because("one line per change");
    for (var i = 0; i < steps.Length; i++) {
      await Assert.That(lines[i]).Contains(PEER)
        .And.Contains($"rule semantics {steps[i].Item1}, eligibility SQL {steps[i].Item2}");
    }
  }

  /// <summary>#2615: without metrics a change of version is still logged; there is no counter to add to.</summary>
  [Test]
  public async Task Admit_AVersionChangeWithoutMetrics_IsLoggedAndNotCountedAsync() {
    var (guard, log, _, services) = _guard(new MultiVersionRules(), withMetrics: false);
    await using var owned = services;
    using var changes = new Recorder<long>(services.GetRequiredService<IMeterFactory>(),
      "whizbang.stream_integrity.pair_rules_version_changes");

    var verdict = guard.Admit(PEER, IntegrityPairSide.Origin, _peerAt(3, 1));

    await Assert.That(verdict.Negotiated).IsEqualTo(new RuleVersion(3, 1));
    await Assert.That(log.Entries.Single(e => e.Level == LogLevel.Information).Message)
      .Contains("rule semantics 3, eligibility SQL 1");
    await Assert.That(changes.GetMeasurementSnapshot()).IsEmpty().Because("a guard built without metrics counts nothing");
  }

  [Test]
  public async Task Options_LookBackOneDayForTheCheckpointsVersionByDefaultAsync() {
    await Assert.That(new StreamIntegrityOptions().PairGuard.BroadcastVersionLookback).IsEqualTo(TimeSpan.FromDays(1));
  }

  [Test]
  public async Task Admit_AnOldPeerWithinTheRange_AgreesUnderItsVersion_ReportsTheChangeOnce_AndGaugesItAsync() {
    var (guard, log, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    var factory = services.GetRequiredService<IMeterFactory>();
    using var changes = new Recorder<long>(factory, "whizbang.stream_integrity.pair_rules_version_changes");
    using var gauge = new Recorder<long>(factory, "whizbang.stream_integrity.pair_rules_version");

    var verdict = guard.Admit(PEER, IntegrityPairSide.Consumer, _oldPeer(RuleSemantics.VERSION, 1));
    _ = guard.Admit(PEER, IntegrityPairSide.Consumer, _oldPeer(RuleSemantics.VERSION, 1));

    await Assert.That(verdict.IsAgreed).IsTrue().Because("a release before #2615 within the range is compared, not paused");
    await Assert.That(verdict.Negotiated).IsEqualTo(new RuleVersion(RuleSemantics.VERSION, 1));
    var (level, message) = log.Entries.Single();
    await Assert.That(level).IsEqualTo(LogLevel.Information).Because("a change of version is reported once, not per message");
    await Assert.That(message).Contains(PEER).And.Contains($"rule semantics {RuleSemantics.VERSION}, eligibility SQL 1")
      .And.Contains(RuleVersionSupport.Current.ToString()).And.Contains($"semantics {RuleSemantics.VERSION}, eligibility SQL 1");
    var counted = changes.GetMeasurementSnapshot().Single();
    await Assert.That(counted.Tags["direction"]).IsEqualTo("down");
    await Assert.That(counted.Tags["side"]).IsEqualTo("consumer");
    await Assert.That(guard.GetPairs().Single().PeerSupport).IsEqualTo(RuleVersionSupport.Exactly(new RuleVersion(RuleSemantics.VERSION, 1)));

    gauge.RecordObservableInstruments();
    var gauged = gauge.GetMeasurementSnapshot().ToDictionary(m => (string)m.Tags["axis"]!, m => m.Value);
    await Assert.That(gauged["semantics"]).IsEqualTo((long)RuleSemantics.VERSION);
    await Assert.That(gauged["eligibility_sql"]).IsEqualTo(1L);
  }

  [Test]
  public async Task Admit_APeerThatUpgrades_MovesThePairUp_AndOneOnAnOlderSqlRuleMovesItDownAsync() {
    var (guard, log, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    using var changes = new Recorder<long>(services.GetRequiredService<IMeterFactory>(),
      "whizbang.stream_integrity.pair_rules_version_changes");

    var older = guard.Admit(PEER, IntegrityPairSide.Origin, _oldPeer(RuleSemantics.VERSION, 1));
    var upgraded = guard.Admit(PEER, IntegrityPairSide.Origin, _newPeer());

    await Assert.That(older.Negotiated).IsEqualTo(new RuleVersion(RuleSemantics.VERSION, 1));
    await Assert.That(upgraded.Negotiated).IsEqualTo(RuleVersionSupport.Current.Max);
    await Assert.That(changes.GetMeasurementSnapshot().Select(m => (string)m.Tags["direction"]!)).IsEquivalentTo(["down", "up"]);
    await Assert.That(log.Entries.Count(e => e.Level == LogLevel.Information)).IsEqualTo(2);
  }

  [Test]
  public async Task Admit_APeerAtThisServicesNewest_ReportsNoChangeAsync() {
    var (guard, log, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;

    var verdict = guard.Admit(PEER, IntegrityPairSide.Origin, _newPeer());

    await Assert.That(verdict.Negotiated).IsEqualTo(RuleVersionSupport.Current.Max);
    await Assert.That(log.Entries).IsEmpty();
  }

  [Test]
  public async Task Admit_AnOldPeersSharedTypeInItsFormDiffers_IsHaltedForTheType_UnderItsVersionAsync() {
    var (guard, _, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    var differing = RuleFingerprint.From(new RuleSet(RuleSemantics.VERSION, 1,
      new Dictionary<string, string>(StringComparer.Ordinal) { [SHARED] = (_shared with { Terminal = true }).Hash() }));

    var verdict = guard.Admit(PEER, IntegrityPairSide.Origin, differing);

    await Assert.That(verdict.Reason).IsEqualTo(RulePairHaltReason.TypeRules);
    await Assert.That(verdict.DifferingTypes).IsEquivalentTo([SHARED]);
    await Assert.That(verdict.Negotiated).IsEqualTo(new RuleVersion(RuleSemantics.VERSION, 1));
  }

  [Test]
  public async Task StampFor_BeforeAnyContact_IsTheNewestVersion_WithTheRangeAndEveryOtherFormAsync() {
    var (guard, _, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;

    var stamp = guard.StampFor(PEER, IntegrityPairSide.Consumer, [SHARED]);

    await Assert.That(stamp.SemanticsVersion).IsEqualTo(RuleSemantics.VERSION);
    await Assert.That(stamp.EligibilitySqlVersion).IsEqualTo(RuleSemantics.ELIGIBILITY_SQL_VERSION);
    await Assert.That(stamp.Types.Single().Hash).IsEqualTo(_shared.Hash());
    await Assert.That(stamp.MinSemanticsVersion).IsEqualTo(RuleSemantics.MIN_VERSION);
    await Assert.That(stamp.MaxSemanticsVersion).IsEqualTo(RuleSemantics.VERSION);
    await Assert.That(stamp.MinEligibilitySqlVersion).IsEqualTo(RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION);
    await Assert.That(stamp.MaxEligibilitySqlVersion).IsEqualTo(RuleSemantics.ELIGIBILITY_SQL_VERSION);
    await Assert.That(stamp.Forms).IsEmpty().Because("#2865: with the floor at the newest version there is no other form");
    await Assert.That(() => guard.StampFor(null!, IntegrityPairSide.Consumer, null)).Throws<ArgumentNullException>();
  }

  /// <summary>N4: the version learned from a peer's message stamps the next message to it, so an old peer agrees.</summary>
  [Test]
  public async Task StampFor_AfterNegotiatingAnOlderVersion_IsStampedUnderIt_InItsForm_ForThatPairOnlyAsync() {
    var (guard, _, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    _ = guard.Admit(PEER, IntegrityPairSide.Consumer, _oldPeer(RuleSemantics.VERSION, 1));

    var stamp = guard.StampFor(PEER, IntegrityPairSide.Consumer, [SHARED]);
    var otherSide = guard.StampFor(PEER, IntegrityPairSide.Origin, [SHARED]);

    await Assert.That(stamp.SemanticsVersion).IsEqualTo(RuleSemantics.VERSION);
    await Assert.That(stamp.EligibilitySqlVersion).IsEqualTo(1).Because("the old peer runs the older SQL rule");
    await Assert.That(stamp.Types.Single().Hash).IsEqualTo(_shared.Hash());
    await Assert.That(otherSide.EligibilitySqlVersion).IsEqualTo(RuleSemantics.ELIGIBILITY_SQL_VERSION)
      .Because("each pair keeps its own version");
  }

  [Test]
  public async Task StampFor_APairThatSharesNoVersion_IsTheNewestVersionAsync() {
    var (guard, _, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    _ = guard.Admit(PEER, IntegrityPairSide.Origin, _oldPeer(RuleSemantics.MIN_VERSION - 1, 1));

    await Assert.That(guard.StampFor(PEER, IntegrityPairSide.Origin, null).SemanticsVersion).IsEqualTo(RuleSemantics.VERSION);
  }

  /// <summary>N3: with no consumer seen, a checkpoint is stamped at the floor, which the stable releases read.</summary>
  [Test]
  public async Task StampBroadcast_WithNoConsumerSeen_IsTheFloor_InItsFormAsync() {
    var (guard, _, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    _ = guard.Admit(PEER, IntegrityPairSide.Consumer, _newPeer());   // an origin of this service: not a consumer

    var stamp = guard.StampBroadcast([SHARED]);

    await Assert.That(stamp.SemanticsVersion).IsEqualTo(RuleSemantics.MIN_VERSION);
    await Assert.That(stamp.EligibilitySqlVersion).IsEqualTo(RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION);
    await Assert.That(stamp.Types.Single().Hash).IsEqualTo(_shared.Hash(RuleSemantics.MIN_VERSION));
    await Assert.That(stamp.Forms).IsEmpty().Because("#2865: the floor is the newest semantics version, so there is no other form");
  }

  /// <summary>N3: the oldest version negotiated with a recent consumer, axis by axis; one gone past the lookback is not.</summary>
  [Test]
  public async Task StampBroadcast_IsTheOldestVersionOfTheConsumersSeenWithinTheLookback_AxisByAxisAsync() {
    var (guard, _, time, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    _ = guard.Admit(CONSUMER_A, IntegrityPairSide.Origin, _oldPeer(RuleSemantics.VERSION, 1));
    _ = guard.Admit(CONSUMER_B, IntegrityPairSide.Origin, _newPeer());
    _ = guard.Admit("too-old", IntegrityPairSide.Origin, _oldPeer(RuleSemantics.MIN_VERSION - 1, 1));

    var mixed = guard.StampBroadcast([SHARED]);
    time.Advance(TimeSpan.FromHours(23));
    _ = guard.Admit(CONSUMER_B, IntegrityPairSide.Origin, _newPeer());
    time.Advance(TimeSpan.FromHours(2));
    var afterTheOldConsumerWentQuiet = guard.StampBroadcast([SHARED]);
    time.Advance(TimeSpan.FromDays(2));
    var afterAllWentQuiet = guard.StampBroadcast([SHARED]);

    await Assert.That((mixed.SemanticsVersion, mixed.EligibilitySqlVersion)).IsEqualTo((RuleSemantics.VERSION, 1))
      .Because("consumer A reads semantics 3, SQL 1; B negotiates from the range; a consumer sharing no version is not counted");
    await Assert.That((afterTheOldConsumerWentQuiet.SemanticsVersion, afterTheOldConsumerWentQuiet.EligibilitySqlVersion))
      .IsEqualTo((RuleSemantics.VERSION, RuleSemantics.ELIGIBILITY_SQL_VERSION))
      .Because("consumer A was last seen 25 hours ago, past the one-day lookback");
    await Assert.That(afterAllWentQuiet.SemanticsVersion).IsEqualTo(RuleSemantics.MIN_VERSION);
  }

  [Test]
  public async Task StampBroadcast_TakesEachAxisMinimum_FromDifferentConsumersAsync() {
    var (guard, _, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    _ = guard.Admit(CONSUMER_A, IntegrityPairSide.Origin, _oldPeer(RuleSemantics.VERSION, RuleSemantics.ELIGIBILITY_SQL_VERSION));
    _ = guard.Admit(CONSUMER_B, IntegrityPairSide.Origin, _oldPeer(RuleSemantics.VERSION, 1));

    var stamp = guard.StampBroadcast(null);

    await Assert.That((stamp.SemanticsVersion, stamp.EligibilitySqlVersion)).IsEqualTo((RuleSemantics.VERSION, 1));
  }

  /// <summary>A peer that upgrades past this pair's semantics version moves the pair up.</summary>
  [Test]
  public async Task Admit_APeerThatUpgradesItsSemantics_MovesThePairUpAsync() {
    var (guard, _, _, services) = _guard(new VersionedRules(_shared));
    await using var owned = services;
    using var changes = new Recorder<long>(services.GetRequiredService<IMeterFactory>(),
      "whizbang.stream_integrity.pair_rules_version_changes");

    _ = guard.Admit(PEER, IntegrityPairSide.Consumer, _oldPeer(RuleSemantics.VERSION, 1));
    var upgraded = guard.Admit(PEER, IntegrityPairSide.Consumer, _newPeer());

    await Assert.That(upgraded.Negotiated).IsEqualTo(RuleVersionSupport.Current.Max);
    await Assert.That(changes.GetMeasurementSnapshot().Select(m => (string)m.Tags["direction"]!)).IsEquivalentTo(["down", "up"]);
  }

  /// <summary>
  /// #2615 (owner decision N5): sharing no version is a pause, and so are the version reasons halts kept before #2615
  /// recorded; the other reasons are halts.
  /// </summary>
  [Test]
  [Arguments(RulePairHaltReason.None, false)]
  [Arguments(RulePairHaltReason.NoFingerprint, false)]
  [Arguments(RulePairHaltReason.SemanticsVersion, true)]
  [Arguments(RulePairHaltReason.EligibilitySqlVersion, true)]
  [Arguments(RulePairHaltReason.TypeRules, false)]
  [Arguments(RulePairHaltReason.NoSharedVersion, true)]
  public async Task IsRulesVersionPause_IsTrueForEveryVersionReason_AndNoOtherAsync(RulePairHaltReason reason, bool pause) {
    await Assert.That(IntegrityPairGuard.IsRulesVersionPause(reason)).IsEqualTo(pause);
  }
}
