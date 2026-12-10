// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2964: an origin's rewrite of one event type inside a sealed epoch of its own lane moved its generation with a floor
/// that names a position only, so every consumer lowered its seal to that floor, whatever it consumes: one correction of
/// 37 events of one type dropped fifteen consumers' seals from the head to the epoch's start, about ten hours of
/// re-verification each. The origin now records the rewritten types with the generation and answers them
/// (<see cref="IntegrityManifest.RewriteScope"/>); a consumer lowers its seal only to the lowest floor of a type it
/// consumes, or of a rewrite whose types are not known, and otherwise adopts the generation and keeps its seal.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  private const string REWRITTEN_TYPE = "Contracts.AgentMessageSent";
  private const string OTHER_TYPE = "Contracts.TypeX";

  private static IntegrityManifestReceptor _scopedConsumer(AuditCoordinator coordinator, params string[] consumes) =>
    new(_provider(coordinator, new CaptureTransport(), consumers: new ConsumesOnly(consumes))
        .GetRequiredService<IServiceScopeFactory>(),
      NullLogger<IntegrityManifestReceptor>.Instance);

  // The census shape: one type rewritten from the start of epoch 18 (1,800,000), the seal near the head.
  private static IntegrityManifest _rewrittenAnswer(AuditCoordinator coordinator, IntegrityRewriteScope? scope) =>
    _manifest(coordinator, [_digest(TrackedGuid.New().Value, 11, 21, 2)]) with {
      OriginGeneration = 60968,
      RewrittenSinceGeneration = 60967,
      RewrittenFrom = 1_800_000,
      RewriteScope = scope,
    };

  [Test]
  public async Task ManifestReceptor_ARewriteOfATypeItDoesNotConsume_KeepsTheSeal_AndAdoptsTheGenerationAsync() {
    var coordinator = new AuditCoordinator { SealGenerationCoherent = true };

    await _scopedConsumer(coordinator, OTHER_TYPE).HandleAsync(_rewrittenAnswer(coordinator,
      new IntegrityRewriteScope { Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000)] }));

    await Assert.That(coordinator.GenerationGuardSeen).IsEqualTo(60968L);
    await Assert.That(coordinator.GuardRewriteSeen).IsEqualTo(new IntegrityHistoryRewrite(60967, null))
      .Because("nothing this consumer verified was rewritten: the guard adopts the generation and keeps the seal");
  }

  [Test]
  public async Task ManifestReceptor_ARewriteOfATypeItConsumes_LowersTheSealToThatTypesFloorAsync() {
    var coordinator = new AuditCoordinator { SealGenerationCoherent = false };

    await _scopedConsumer(coordinator, OTHER_TYPE, REWRITTEN_TYPE).HandleAsync(_rewrittenAnswer(coordinator,
      new IntegrityRewriteScope { Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000)] }));

    await Assert.That(coordinator.GuardRewriteSeen).IsEqualTo(new IntegrityHistoryRewrite(60967, 1_800_000))
      .Because("#2262's floor still holds for a consumer of the rewritten type: its seal falls to the rewrite point");
  }

  /// <summary>
  /// #3024: a rewrite of a type the origin does not own lowers no seal. A deployed origin held a few events of another
  /// service's types in its own lane and rewrote them, one type at a time, inside sealed epochs; each time, a consumer
  /// whose claims name the other service as the owner (so the comparison ignores the origin's counts for those types,
  /// #2032) still lowered its seal against the origin to the epoch's start, millions of positions below its head.
  /// </summary>
  [Test]
  public async Task ManifestReceptor_ARewriteOfATypeTheOriginDoesNotOwn_KeepsTheSeal_AndAdoptsTheGenerationAsync() {
    var coordinator = new AuditCoordinator {
      SealGenerationCoherent = true,
      Claims = [new IntegrityDomainClaim {
        Domain = "Contracts", OwnerServiceId = TrackedGuid.New().Value, OwnerServiceName = "owner-svc",
      }],
    };

    await _scopedConsumer(coordinator, OTHER_TYPE, REWRITTEN_TYPE).HandleAsync(_rewrittenAnswer(coordinator,
      new IntegrityRewriteScope { Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000)] }));

    await Assert.That(coordinator.GuardRewriteSeen).IsEqualTo(new IntegrityHistoryRewrite(60967, null))
      .Because("the comparison ignores this origin's counts of a type another service owns, so its rewrite of that type "
        + "changes nothing this consumer verified against it");
  }

  [Test]
  public async Task ManifestReceptor_ARewriteOfATypeTheOriginOwns_StillLowersTheSealAsync() {
    var coordinator = new AuditCoordinator { SealGenerationCoherent = false };
    coordinator.Claims = [new IntegrityDomainClaim {
      Domain = "Contracts", OwnerServiceId = coordinator.OriginId, OwnerServiceName = "origin-svc",
    }];

    await _scopedConsumer(coordinator, OTHER_TYPE, REWRITTEN_TYPE).HandleAsync(_rewrittenAnswer(coordinator,
      new IntegrityRewriteScope { Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000)] }));

    await Assert.That(coordinator.GuardRewriteSeen).IsEqualTo(new IntegrityHistoryRewrite(60967, 1_800_000));
  }

  [Test]
  public async Task ManifestReceptor_TheFloorIsTheLowestOfTheConsumedTypes_AndOfAnyRewriteWithoutTypesAsync() {
    var coordinator = new AuditCoordinator { SealGenerationCoherent = false };

    await _scopedConsumer(coordinator, OTHER_TYPE).HandleAsync(_rewrittenAnswer(coordinator,
      new IntegrityRewriteScope {
        UnscopedFrom = 2_500_000,
        Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000), new IntegrityTypeRewrite(OTHER_TYPE, 2_700_000)],
      }));

    await Assert.That(coordinator.GuardRewriteSeen).IsEqualTo(new IntegrityHistoryRewrite(60967, 2_500_000))
      .Because("a rewrite whose types are not known may have touched anything; a type it does not consume never counts");
  }

  [Test]
  public async Task ManifestReceptor_AnAnswerWithoutAScope_FromAnOlderOrigin_LowersToTheWholeFloorAsync() {
    var coordinator = new AuditCoordinator { SealGenerationCoherent = false };

    await _scopedConsumer(coordinator, OTHER_TYPE).HandleAsync(_rewrittenAnswer(coordinator, null));

    await Assert.That(coordinator.GuardRewriteSeen).IsEqualTo(new IntegrityHistoryRewrite(60967, 1_800_000))
      .Because("an origin that predates the scope says nothing about types: every rewrite counts, as before");
  }

  [Test]
  public async Task RequestReceptor_TheAnswerCarriesTheRewritesByType_BesideTheWholeFloorAsync() {
    var scope = new IntegrityRewriteScope { UnscopedFrom = 2_500_000, Types = [new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000)] };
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
    await Assert.That(manifest.RewrittenFrom).IsEqualTo(1_800_000L)
      .Because("a consumer that predates the scope still lowers to the lowest floor of all");
    await Assert.That(manifest.RewriteScope).IsNotNull();
    await Assert.That(manifest.RewriteScope!.UnscopedFrom).IsEqualTo(2_500_000L);
    await Assert.That(manifest.RewriteScope.Types).IsEquivalentTo([new IntegrityTypeRewrite(REWRITTEN_TYPE, 1_800_000)]);
  }
}
