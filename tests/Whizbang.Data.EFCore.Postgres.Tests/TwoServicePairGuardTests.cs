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
/// #2362, across two services over two real stores (<see cref="TwoServiceHarness"/>): integrity runs for the pair only
/// while both apply the same eligibility rules to the event types they share. Each test loses one event on the way to
/// the consumer, so a pair that proceeds finds and repairs it, and a halted pair leaves it alone and says why.
/// </summary>
/// <docs>resilience/stream-integrity#the-pair-guard</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServicePairGuardTests : EFCoreTestBase {
  private const string SHARED = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string SHARED_NAME = "TwoService.Contracts.OrderPlaced";
  private const string NOT_SHARED_NAME = "TwoService.Contracts.AuditNoted";
  private const string PAYLOAD = """{"k":"v"}""";

  /// <summary>A service's declared rules, by type name; settable, so a test can align them mid-run.</summary>
  private sealed class Rules(params TypeRules[] types) : IRuleFingerprintSource {
    public Dictionary<string, TypeRules> Types { get; } = types.ToDictionary(t => t.TypeName, StringComparer.Ordinal);

    /// <summary>#2615: the versions this service supports; a test narrows them to play a service on an older release.</summary>
    public RuleVersionSupport Supported { get; set; } = RuleVersionSupport.Current;

    public RuleSet RulesFor(IEnumerable<string>? eventTypes, int semanticsVersion) {
      var covered = new Dictionary<string, string>(StringComparer.Ordinal);
      foreach (var name in eventTypes?.Select(RuleTypeName.Of) ?? Types.Keys) {
        if (Types.TryGetValue(name, out var rules)) {
          covered[name] = rules.Hash(semanticsVersion);
        }
      }
      return new RuleSet(semanticsVersion, Supported.EligibilitySql.Max, covered);
    }
  }

  private static Rules _sourced() => new(new TypeRules(SHARED_NAME), new TypeRules(NOT_SHARED_NAME));

  /// <summary>The origin emits two events and the consumer receives only the first: the second is the loss.</summary>
  private static async Task<Guid> _loseOneAsync(TwoServiceHarness h) {
    var ids = await h.EmitAsync(
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), SHARED, 0, null, PAYLOAD));
    await h.DeliverAsync([ids[0]]);
    return ids[1];
  }

  [Test]
  public async Task TheSameRules_ThePairProceeds_AndTheLossIsRepairedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _sourced(), consumerRules: _sourced());
    var lost = await _loseOneAsync(h);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);

    await Assert.That(h.Tally().RepairRequests).IsGreaterThan(0).Because("the pair agrees, so the audit compares");
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue();
    await Assert.That(h.ConsumerGuard.GetPairs().All(p => p.HaltedSince is null)).IsTrue();
    await Assert.That(h.OriginGuard.GetPairs().All(p => p.HaltedSince is null)).IsTrue();
  }

  [Test]
  public async Task ASharedTypesRulesDiffer_ThePairIsHaltedOnBothSides_WithTheReason_AndResumesOnceTheyMatchAsync() {
    var consumerRules = new Rules(new TypeRules(SHARED_NAME) { Ephemeral = "WhenConsumed;PersistedRow" });
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _sourced(), consumerRules: consumerRules);
    var lost = await _loseOneAsync(h);

    for (var cycle = 1; cycle <= 2; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);
      await h.AuditAsync(TwoServiceAudit.Streams, SHARED);
    }

    await Assert.That(h.Tally()).IsEqualTo(new TwoServiceTally(0, 0, 0, 0))
      .Because("a halted pair compares, reports, requests and redelivers nothing");
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsFalse();
    var origin = h.OriginGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.CONSUMER_NAME);
    await Assert.That(origin.Side).IsEqualTo(IntegrityPairSide.Origin);
    await Assert.That(origin.Verdict.Reason).IsEqualTo(RulePairHaltReason.TypeRules);
    await Assert.That(origin.Verdict.DifferingTypes).IsEquivalentTo([SHARED_NAME]);
    var consumer = h.ConsumerGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME);
    await Assert.That(consumer.Verdict.Reason).IsEqualTo(RulePairHaltReason.TypeRules)
      .Because("the origin answers a halted pair with its own rules, so the consumer names the same types");
    await Assert.That(consumer.Verdict.DifferingTypes).IsEquivalentTo([SHARED_NAME]);
    await Assert.That(consumer.HaltedSince.HasValue).IsTrue();

    // The rules are aligned (the rollout finished): the next audit compares again, with nothing else done.
    consumerRules.Types[SHARED_NAME] = new TypeRules(SHARED_NAME);
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);

    await Assert.That(h.Tally().RepairRequests).IsGreaterThan(0);
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue().Because("the pair resumed on its own and repaired the loss");
    await Assert.That(h.ConsumerGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME).HaltedSince).IsNull();
  }

  /// <summary>
  /// #2377: a restart during a halt keeps the halted-at time, so the alert after <c>PairGuard:HaltedAlertAfter</c> (two
  /// hours) fires two hours after the halt began, not two hours after the restart; resuming closes the kept halt.
  /// </summary>
  [Test]
  public async Task ARestartDuringAHalt_KeepsTheHaltedAt_TheAlertFiresOnSchedule_AndTheResumptionIsKeptAsync() {
    var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero));
    var consumerRules = new Rules(new TypeRules(SHARED_NAME) { Ephemeral = "WhenConsumed;PersistedRow" });
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      consumerClock: clock, originRules: _sourced(), consumerRules: consumerRules);
    var lost = await _loseOneAsync(h);
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);
    var haltedAt = h.ConsumerGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME).HaltedSince;
    await Assert.That(haltedAt).IsEqualTo(clock.GetUtcNow()).Because("positive control: the pair halted");

    clock.Advance(TimeSpan.FromMinutes(90));
    await h.RestartConsumerAsync();
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);

    var afterRestart = h.ConsumerGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME);
    await Assert.That(afterRestart.HaltedSince).IsEqualTo(haltedAt)
      .Because("the halt began before the restart, and the store kept when");
    await Assert.That(afterRestart.Alerted).IsFalse().Because("90 minutes is under the two-hour threshold");

    clock.Advance(TimeSpan.FromMinutes(31));
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);

    await Assert.That(h.ConsumerGuard.GetPairs().Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME).Alerted).IsTrue()
      .Because("two hours after the halt began, although only 61 minutes after the restart");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT COUNT(*) FROM wh_integrity_pair_halts WHERE peer = @peer AND alerted_at IS NOT NULL AND resumed_at IS NULL",
        ("peer", TwoServiceHarness.ORIGIN_NAME)))
      .IsEqualTo(1L);

    consumerRules.Types[SHARED_NAME] = new TypeRules(SHARED_NAME);
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);

    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue().Because("the pair resumed and repaired the loss");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT COUNT(*) FROM wh_integrity_pair_halts WHERE peer = @peer AND resumed_at = @at",
        ("peer", TwoServiceHarness.ORIGIN_NAME), ("at", clock.GetUtcNow())))
      .IsEqualTo(1L).Because("the history keeps when the pair resumed");
  }

  [Test]
  public async Task AConsumerWithNoFingerprint_IsNotAnswered_AndThePairIsHaltedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _sourced(), consumerRules: _sourced());
    var lost = await _loseOneAsync(h);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, stampRules: false, SHARED);
    await h.AuditAsync(TwoServiceAudit.Streams, stampRules: false, SHARED);

    await Assert.That(h.Tally()).IsEqualTo(new TwoServiceTally(0, 0, 0, 0))
      .Because("a consumer on an older release may fold another way, so the origin answers nothing");
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsFalse();
    await Assert.That(h.OriginGuard.GetPairs().Single().Verdict.Reason).IsEqualTo(RulePairHaltReason.NoFingerprint);
  }

  [Test]
  public async Task AnOriginWithNoFingerprint_IsNotCompared_AndThePairIsHaltedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      originRules: _sourced(), consumerRules: _sourced());
    h.OriginPredatesRuleFingerprint = true;
    var lost = await _loseOneAsync(h);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SHARED);
    await h.AuditAsync(TwoServiceAudit.Streams, SHARED);

    await Assert.That(h.Tally()).IsEqualTo(new TwoServiceTally(0, 0, 0, 0))
      .Because("an origin on an older release may fold another way, so the consumer compares nothing");
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsFalse();
    await Assert.That(h.ConsumerGuard.GetPairs().Single().Verdict.Reason).IsEqualTo(RulePairHaltReason.NoFingerprint);
  }

  /// <summary>Owner decision Q3: the fingerprint covers only the types the pair shares.</summary>
  [Test]
  public async Task RulesDifferOnlyForATypeThePairDoesNotShare_ThePairProceedsAsync() {
    var originRules = new Rules(new TypeRules(SHARED_NAME), new TypeRules(NOT_SHARED_NAME) { Terminal = true });
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [],
      consumedEventTypes: [SHARED], originRules: originRules, consumerRules: _sourced());
    var lost = await _loseOneAsync(h);

    await h.RunConsumerAuditAsync(new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.AutoRepairCapped,
      AuditSettleWindowMinutes = 0,
      RepairRequestBackoffSeconds = 0,
      RepairDrainEnabled = false,
      MaxAskSkipMinutes = 0,
    });

    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue()
      .Because("the audit worker stamps the consumed types only, and they agree: the pair proceeds and repairs");
    await Assert.That(originRules.RulesFor(null).CompareWith(_sourced().RulesFor(null)).Reason)
      .IsEqualTo(RulePairHaltReason.TypeRules).Because("positive control: over every type the two would differ");
    await Assert.That(h.OriginGuard.GetPairs().Single().HaltedSince).IsNull();
  }
}
