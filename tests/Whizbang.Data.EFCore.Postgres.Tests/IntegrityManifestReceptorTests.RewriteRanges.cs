// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3024: an origin's answer carries the ranges its rewrites reached, per type (<see cref="IntegrityRewriteScope.Ranges"/>).
/// A consumer hands its guard the ranges it counts: those of the types it compares against this origin, and those whose
/// types are not known. The guard subtracts them from what the consumer verified, and keeps the rest; an answer without
/// ranges (an origin on an older release) is guarded by the floor, as before. After the seal takes back what was kept, the
/// audit's walk goes on from the seal, not from the end of the window it just compared.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  private const string UNCONSUMED_TYPE = "Contracts.TypeY";

  private static IntegrityRewriteScope _rangedScope() => new() {
    UnscopedFrom = 2_500_000,
    Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000), new IntegrityTypeRewrite(UNCONSUMED_TYPE, 2_700_000)],
    Ranges = [
      new IntegrityRewriteRange(null, 2_500_000, 2_500_010),
      new IntegrityRewriteRange(REWRITTEN_TYPE, 1_800_000, 1_800_010),
      new IntegrityRewriteRange(UNCONSUMED_TYPE, 2_700_000, null),
    ],
  };

  [Test]
  public async Task ManifestReceptor_TheRangesOfTheTypesItConsumes_AndOfUnknownTypes_AreHandedToTheGuardAsync() {
    var coordinator = new AuditCoordinator { SealGenerationCoherent = false };

    await _scopedConsumer(coordinator, OTHER_TYPE, REWRITTEN_TYPE).HandleAsync(_rewrittenAnswer(coordinator, _rangedScope()));

    await Assert.That(coordinator.GuardRewriteSeen!.SinceGeneration).IsEqualTo(60967L);
    await Assert.That(coordinator.GuardRewriteSeen.RewrittenFrom).IsEqualTo(1_800_000L)
      .Because("the floor a release that guards by floor alone would use stays the lowest range counted");
    await Assert.That(coordinator.GuardRewriteSeen.Ranges).IsNotNull();
    await Assert.That(coordinator.GuardRewriteSeen.Ranges).IsEquivalentTo([
      new IntegrityRewriteRange(null, 2_500_000, 2_500_010),
      new IntegrityRewriteRange(REWRITTEN_TYPE, 1_800_000, 1_800_010),
    ]).Because("a range of a type this service does not consume changed nothing it verified");
  }

  [Test]
  public async Task ManifestReceptor_TheRangesOfATypeTheOriginDoesNotOwn_AreNotHandedToTheGuardAsync() {
    var coordinator = new AuditCoordinator {
      SealGenerationCoherent = true,
      Claims = [new IntegrityDomainClaim {
        Domain = "Contracts", OwnerServiceId = TrackedGuid.New().Value, OwnerServiceName = "owner-svc",
      }],
    };

    await _scopedConsumer(coordinator, REWRITTEN_TYPE, OTHER_TYPE, UNCONSUMED_TYPE)
      .HandleAsync(_rewrittenAnswer(coordinator, _rangedScope()));

    await Assert.That(coordinator.GuardRewriteSeen!.Ranges).IsEquivalentTo([new IntegrityRewriteRange(null, 2_500_000, 2_500_010)])
      .Because("the comparison ignores this origin's counts of a type another service owns, so its rewrite of one is not counted");
  }

  [Test]
  public async Task ManifestReceptor_AnAnswerWithoutRanges_FromAnOlderOrigin_IsGuardedByTheFloorAsync() {
    var coordinator = new AuditCoordinator { SealGenerationCoherent = false };

    await _scopedConsumer(coordinator, OTHER_TYPE, REWRITTEN_TYPE).HandleAsync(_rewrittenAnswer(coordinator,
      new IntegrityRewriteScope { Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000)] }));

    await Assert.That(coordinator.GuardRewriteSeen).IsEqualTo(new IntegrityHistoryRewrite(60967, 1_800_000))
      .Because("an origin that predates the ranges says nothing of where a rewrite ended: the seal falls to the floor");
    await Assert.That(coordinator.GuardRewriteSeen!.Ranges).IsNull();
  }

  [Test]
  public async Task RequestReceptor_TheAnswerCarriesTheRangesItsRewritesReachedAsync() {
    var scope = _rangedScope();
    var coordinator = new AuditCoordinator {
      OriginGeneration = 60968,
      OwnDigests = [_digest(TrackedGuid.New().Value, 11, 21, 2)],
      HistoryRewrite = new IntegrityHistoryRewrite(60967, 1_800_000) { Scope = scope },
    };
    var transport = new CaptureTransport();

    await _requestReceptor(coordinator, transport).HandleAsync(new RequestIntegrityManifest {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      RequesterService = "auditor-svc",
      Topic = "inbox",
      KnownOriginGeneration = 60967,
    });

    var manifest = _deserializeManifest(transport.Published.Single().Envelope);
    await Assert.That(manifest.RewriteScope!.Ranges).IsNotNull();
    await Assert.That(manifest.RewriteScope.Ranges).IsEquivalentTo(scope.Ranges!)
      .Because("the ranges travel with the answer, through the wire's serialization");
  }

  [Test]
  public async Task ManifestReceptor_AWalkWhoseSealTookItsKeptRanges_GoesOnFromTheSealAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)]);
    coordinator.SealAfterAdvance = 9_000;   // [100, 1100) matched, and the seal took the verified history kept above it

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)]));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(1_100L);
    await Assert.That(_requests(transport).Single().SinceSequence).IsEqualTo(9_000L)
      .Because("what lies below the seal is verified against the current generation: asking for it again spends the walk's "
        + "budget on history no rewrite reached");
  }
}
