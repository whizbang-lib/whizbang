// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Rules;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2615 (owner decisions 2026-11-30 and 2026-12-04), across two services over two real stores
/// (<see cref="TwoServiceHarness"/>): the standing rule that integrity rule versions stay backward compatible. For every
/// older version this release still supports (the ledger's floor to its newest; the version ledger tests hold
/// <see cref="RuleVersionSupport.Current"/> to the ledger, so a new version adds its cases here with no edit), a peer on
/// a release that runs only that version and knows nothing of negotiation is compared under it, from either end of the
/// pair: a clean pair finds nothing, and a real loss is found and repaired once.
/// </summary>
/// <docs>resilience/stream-integrity#rule-version-negotiation</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceRuleNegotiationTests : EFCoreTestBase {
  private const string SHARED = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string SHARED_NAME = "TwoService.Contracts.OrderPlaced";
  private const string PAYLOAD = """{"k":"v"}""";

  /// <summary>Every version below this release's newest that it still compares under, axis by axis.</summary>
  public static IEnumerable<Func<(int Semantics, int Sql)>> OlderVersions() {
    var current = RuleVersionSupport.Current;
    for (var semantics = current.Semantics.Min; semantics <= current.Semantics.Max; semantics++) {
      for (var sql = current.EligibilitySql.Min; sql <= current.EligibilitySql.Max; sql++) {
        if (new RuleVersion(semantics, sql) != current.Max) {
          var version = (semantics, sql);
          yield return () => version;
        }
      }
    }
  }

  /// <summary>
  /// A service's rules for the shared type, hashed in each version's form, over the versions it supports; settable, so a
  /// test can roll the service back to an older release mid-run.
  /// </summary>
  private sealed class Rules(RuleVersionSupport supported) : IRuleFingerprintSource {
    public RuleVersionSupport Supported { get; set; } = supported;

    public RuleSet RulesFor(IEnumerable<string>? eventTypes, int semanticsVersion) {
      var covered = new Dictionary<string, string>(StringComparer.Ordinal);
      if (eventTypes?.Select(RuleTypeName.Of).Contains(SHARED_NAME) != false) {
        // A version this release dropped (#2865) is hashed by that release, in its own form; any text stands in for it.
        covered[SHARED_NAME] = semanticsVersion < RuleSemantics.MIN_VERSION
          ? $"dropped-form-{semanticsVersion}"
          : new TypeRules(SHARED_NAME).Hash(semanticsVersion);
      }
      return new RuleSet(semanticsVersion, Supported.EligibilitySql.Max, covered);
    }
  }

  private static Rules _thisRelease() => new(RuleVersionSupport.Current);

  private static Rules _olderRelease(int semantics, int sql) => new(RuleVersionSupport.Exactly(new RuleVersion(semantics, sql)));

  private static async Task _auditBothLevelsAsync(TwoServiceHarness h) {
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);
    await h.AuditAsync(TwoServiceAudit.Streams, SHARED);
  }

  /// <summary>Both sides agree, under the old peer's version.</summary>
  private static async Task _assertAgreedUnderAsync(TwoServiceHarness h, RuleVersion version) {
    var origin = h.OriginGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.CONSUMER_NAME);
    var consumer = h.ConsumerGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME);
    await Assert.That(origin.HaltedSince).IsNull();
    await Assert.That(consumer.HaltedSince).IsNull();
    await Assert.That(origin.Verdict.Negotiated).IsEqualTo(version);
    await Assert.That(consumer.Verdict.Negotiated).IsEqualTo(version);
  }

  [Test]
  [MethodDataSource(nameof(OlderVersions))]
  public async Task AConsumerOnAnOlderRelease_IsComparedUnderItsVersion_AndAnOriginLossIsRepairedAsync(int semantics, int sql) {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _thisRelease(), consumerRules: _olderRelease(semantics, sql));
    h.ConsumerPredatesNegotiation = true;
    var ids = await h.EmitAsync(
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD));
    await h.DeliverAsync([ids[0]]);

    await _auditBothLevelsAsync(h);

    await Assert.That(await h.ConsumerHoldsAsync(ids[1])).IsTrue()
      .Because("the pair compares under the old consumer's version, so the real loss is found and repaired");
    await Assert.That(h.Tally().Restored).IsEqualTo(1).Because("only the lost event is stored again");
    await _assertAgreedUnderAsync(h, new RuleVersion(semantics, sql));
  }

  [Test]
  [MethodDataSource(nameof(OlderVersions))]
  public async Task ACleanPair_UnderAnOlderVersion_FindsNothingToRepairAsync(int semantics, int sql) {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _thisRelease(), consumerRules: _olderRelease(semantics, sql));
    h.ConsumerPredatesNegotiation = true;
    var ids = await h.EmitAsync(
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD));
    await h.DeliverAsync(ids);

    for (var cycle = 1; cycle <= 2; cycle++) {
      await _auditBothLevelsAsync(h);
    }

    await Assert.That(h.Tally()).IsEqualTo(new TwoServiceTally(0, 0, 0, 0))
      .Because("both sides count the same events under the shared version: no false mismatch, no report, no repair");
    await _assertAgreedUnderAsync(h, new RuleVersion(semantics, sql));
  }

  /// <summary>
  /// An origin on a release before negotiation compares only the version an ask is stamped under. The consumer's first
  /// ask after a start is stamped at its newest (it knows nothing of the origin yet, owner decision N4), so the origin
  /// pauses the pair and answers with its own version; the consumer learns it, and its next ask, stamped under it, is
  /// compared, and the loss repaired.
  /// </summary>
  [Test]
  [MethodDataSource(nameof(OlderVersions))]
  public async Task AnOriginOnAnOlderRelease_PausesTheFirstAsk_TeachesItsVersion_AndTheNextAskIsComparedAndRepairedAsync(
      int semantics, int sql) {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _olderRelease(semantics, sql), consumerRules: _thisRelease());
    h.OriginPredatesNegotiation = true;
    var ids = await h.EmitAsync(
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD));
    await h.DeliverAsync([ids[0]]);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);

    await Assert.That(h.Tally().RepairRequests).IsEqualTo(0).Because("the first ask was stamped at a version the old origin lacks");
    var paused = h.OriginGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.CONSUMER_NAME);
    await Assert.That(paused.Verdict.Reason).IsEqualTo(RulePairHaltReason.NoSharedVersion);
    await Assert.That(h.ConsumerGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME).Verdict.Negotiated)
      .IsEqualTo(new RuleVersion(semantics, sql)).Because("the origin's halted answer carried its version, and the consumer learned it");

    await _auditBothLevelsAsync(h);

    await Assert.That(await h.ConsumerHoldsAsync(ids[1])).IsTrue().Because("the next ask is stamped under the learned version");
    await Assert.That(h.Tally().Restored).IsEqualTo(1);
    await _assertAgreedUnderAsync(h, new RuleVersion(semantics, sql));
  }

  /// <summary>
  /// #2865 (owner decision 2026-12-06): rule semantics 4 counts a superseding key in each lane, a class D step, so
  /// versions 2 and 3 are dropped and this release compares under 4 only. A peer on a release that runs only version 3
  /// shares no version with it: the pair pauses with the guard's log line (the two services share no rules version, and
  /// the peer upgrades), nothing is compared, reported, repaired or redelivered, and no row of either store moves. Once
  /// the peer runs version 4 the pair resumes on its own and compares.
  /// </summary>
  [Test]
  public async Task APeerOnADroppedVersion_PausesThePairCleanly_AndItResumesOnceThePeerRunsTheFloorAsync() {
    var consumerRules = _olderRelease(3, RuleSemantics.ELIGIBILITY_SQL_VERSION);
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _thisRelease(), consumerRules: consumerRules);
    var ids = await h.EmitAsync(
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD));
    await h.DeliverAsync([ids[0]]);
    var consumerRows = await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_event_store");

    await _auditBothLevelsAsync(h);

    await Assert.That(h.Tally()).IsEqualTo(new TwoServiceTally(0, 0, 0, 0))
      .Because("a paused pair compares nothing: no false deficit, no report, no repair, no redelivery");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_event_store")).IsEqualTo(consumerRows);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_integrity_ledger")).IsEqualTo(0L);
    await Assert.That(await h.SealAsync()).IsEqualTo(0L).Because("nothing was compared, so nothing was sealed");
    var paused = h.OriginGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.CONSUMER_NAME);
    await Assert.That(paused.Verdict.Reason).IsEqualTo(RulePairHaltReason.NoSharedVersion)
      .Because("the guard pauses the pair and logs that the two share no rules version");
    await Assert.That(paused.HaltedSince.HasValue).IsTrue();

    consumerRules.Supported = RuleVersionSupport.Current;
    await _auditBothLevelsAsync(h);
    await _auditBothLevelsAsync(h);

    await Assert.That(await h.ConsumerHoldsAsync(ids[1])).IsTrue()
      .Because("once both run version 4 the pair resumes and compares, and the real loss is repaired");
    await _assertAgreedUnderAsync(h, RuleVersionSupport.Current.Max);
  }

  private static StreamIntegrityOptions _workerAudit() => new() {
    RepairMode = IntegrityRepairMode.AutoRepairCapped,
    AuditSettleWindowMinutes = 0,
    RepairRequestBackoffSeconds = 0,
    RepairDrainEnabled = false,
    MaxAskSkipMinutes = 0,
  };

  /// <summary>Every row of a seal table, as text, in a fixed order: equal only when nothing in the table changed.</summary>
  private static Task<string> _rowsAsync(TwoServiceStore store, string table) =>
    TwoServiceHarness.DescribeTableAsync(store, table);

  /// <summary>
  /// #2615 (owner decision N6): a seal records that a window matched; it records no rule version, and it is never lowered
  /// or re-checked because the pair negotiates down to an older version. Here the pair seals under the newest version,
  /// the origin rolls back to a release on the oldest version this release supports (and before negotiation), and the
  /// consumer's audits go on: the seal row is untouched and every ask starts at the seal. The seal tables have no column
  /// for a rule version at all. Positive control: a real rewrite of the origin's history moves the same seal row, so a
  /// change to it is visible here.
  /// </summary>
  [Test]
  public async Task ASealReachedUnderTheNewestVersion_IsNeitherLoweredNorRechecked_WhenThePairNegotiatesDownAsync() {
    var originRules = _thisRelease();
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      consumedEventTypes: [SHARED], originRules: originRules, consumerRules: _thisRelease());
    var ids = await h.EmitAsync(
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD));
    await h.DeliverAsync(ids);
    await h.RunConsumerAuditAsync(_workerAudit());
    var seal = await h.SealAsync();
    var sealRow = await _rowsAsync(h.Consumer, "wh_integrity_seals");
    await Assert.That(seal).IsGreaterThan(0L).Because("precondition: the pair sealed under the newest version");
    await Assert.That(h.ConsumerGuard.GetPairs().Single().Verdict.Negotiated).IsEqualTo(RuleVersionSupport.Current.Max);

    // The origin rolls back to a release on this release's floor that knows nothing of negotiation.
    originRules.Supported = RuleVersionSupport.Exactly(RuleVersionSupport.Current.Min);
    h.OriginPredatesNegotiation = true;
    var asksBefore = h.ManifestAskRequests().Count;
    await h.RunConsumerAuditAsync(_workerAudit());   // stamped at the version last negotiated: the origin pauses it
    await h.RunConsumerAuditAsync(_workerAudit());   // stamped under the origin's version, learned from its answer

    await Assert.That(h.ConsumerGuard.GetPairs().Single().Verdict.Negotiated).IsEqualTo(RuleVersionSupport.Current.Min)
      .Because("precondition: the pair now compares under the older version");
    await Assert.That(h.ConsumerGuard.GetPairs().Single().HaltedSince).IsNull();
    await Assert.That(await h.SealAsync()).IsEqualTo(seal).Because("negotiating down never lowers a seal");
    await Assert.That(await _rowsAsync(h.Consumer, "wh_integrity_seals")).IsEqualTo(sealRow)
      .Because("the seal row is untouched: no version is written to it, nothing about it moves");
    var asks = h.ManifestAskRequests().Skip(asksBefore).ToList();
    await Assert.That(asks.Count).IsGreaterThan(0);
    await Assert.That(asks.Select(a => a.SinceSequence).Distinct().ToList()).IsEquivalentTo([seal])
      .Because("every ask after the change starts at the seal: nothing below it is compared again");
    await Assert.That(asks.All(a => !a.Recheck)).IsTrue();
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, """
        SELECT COUNT(*) FROM information_schema.columns
        WHERE table_schema = current_schema()
          AND table_name IN ('wh_integrity_seals', 'wh_integrity_consumer_seals', 'wh_digest_epochs')
          AND (column_name LIKE '%semantics%' OR column_name LIKE '%rule%' OR column_name LIKE '%eligibility%')
        """)).IsEqualTo(0L).Because("a seal records no rule version (owner decision N6)");

    // Positive control: a real rewrite of the origin's history moves the same seal row (its generation), so a change to
    // the row is visible here.
    await h.RewriteOriginHistoryAsync();
    await h.RunConsumerAuditAsync(_workerAudit());
    await Assert.That(await _rowsAsync(h.Consumer, "wh_integrity_seals")).IsNotEqualTo(sealRow)
      .Because("a rewrite moves the seal, and this comparison would see it");
  }
}
