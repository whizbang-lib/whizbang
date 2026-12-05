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

  /// <summary>A service's rules for the shared type, hashed in each version's form, over the versions it supports.</summary>
  private sealed class Rules(RuleVersionSupport supported) : IRuleFingerprintSource {
    public RuleVersionSupport Supported => supported;

    public RuleSet RulesFor(IEnumerable<string>? eventTypes, int semanticsVersion) {
      var covered = new Dictionary<string, string>(StringComparer.Ordinal);
      if (eventTypes?.Select(RuleTypeName.Of).Contains(SHARED_NAME) != false) {
        covered[SHARED_NAME] = new TypeRules(SHARED_NAME).Hash(semanticsVersion);
      }
      return new RuleSet(semanticsVersion, supported.EligibilitySql.Max, covered);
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
    var origin = h.OriginGuard.Pairs.Single(p => p.Peer == TwoServiceHarness.CONSUMER_NAME);
    var consumer = h.ConsumerGuard.Pairs.Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME);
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
    var paused = h.OriginGuard.Pairs.Single(p => p.Peer == TwoServiceHarness.CONSUMER_NAME);
    await Assert.That(paused.Verdict.Reason).IsEqualTo(RulePairHaltReason.NoSharedVersion);
    await Assert.That(h.ConsumerGuard.Pairs.Single(p => p.Peer == TwoServiceHarness.ORIGIN_NAME).Verdict.Negotiated)
      .IsEqualTo(new RuleVersion(semantics, sql)).Because("the origin's halted answer carried its version, and the consumer learned it");

    await _auditBothLevelsAsync(h);

    await Assert.That(await h.ConsumerHoldsAsync(ids[1])).IsTrue().Because("the next ask is stamped under the learned version");
    await Assert.That(h.Tally().Restored).IsEqualTo(1);
    await _assertAgreedUnderAsync(h, new RuleVersion(semantics, sql));
  }
}
