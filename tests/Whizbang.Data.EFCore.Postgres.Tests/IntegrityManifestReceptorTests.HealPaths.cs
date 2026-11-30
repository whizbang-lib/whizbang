// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2699: a type-level comparison that proves the whole consumed surface (a window from at or below the seal, uncapped,
/// one chunk, every bucket matched; or an origin with nothing settled above such a window's start) heals every type-lane
/// row of the origin through the proven watermark, so a type whose whole history sits below the seal (and so appears in
/// no window's answer) is healed too. #2702: a complete re-check answer heals the per-stream rows whose bucket is absent
/// on both sides, such as a stream holding only ephemeral events.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  private const string ONLY_TYPE_ABOVE_SEAL = "Contracts.TypeU";

  // ===== #2699: a proven surface heals every type lane =====

  [Test]
  public async Task TypeLevel_AFullMatchFromTheSeal_HealsEveryTypeLaneThroughItsWatermark_AndRecordsTheHealsAsync() {
    var (coordinator, _, receptor, heals) = _typeLaneFixture();
    coordinator.Seal = 100;
    coordinator.TypeLaneHealAges = [12.0, 30.0];
    // The final window above the seal carries only type U; type T's whole history is below the seal.
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ComputedThrough = 300 };

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ManifestLevel.Types)));

    await Assert.That(coordinator.TypeLaneHeals).IsEquivalentTo([(coordinator.OriginId, 300L)])
      .Because("everything beneath the seal was verified and the window matched to the settled head: every type lane of "
             + "the origin recorded through the watermark is a gap already closed, the one for a type absent from the answer too");
    await Assert.That(heals()).IsEqualTo(2L).Because("each forgotten row is a heal, counted like every other heal");
  }

  [Test]
  public async Task TypeLevel_AFullMatchTheOriginCapped_HealsNoTypeLaneAsync() {
    var (coordinator, _, receptor, _) = _typeLaneFixture();
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ComputedThrough = 300 };

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ManifestLevel.Types))
      with { WindowCapped = true });

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(300L).Because("precondition: the slice itself is sealed");
    await Assert.That(coordinator.TypeLaneHeals).IsEmpty()
      .Because("a capped window stops short of the settled head, so a row recorded over the whole history may lie past it");
  }

  [Test]
  public async Task TypeLevel_AFullMatchAboveTheSeal_HealsNoTypeLaneAsync() {
    var (coordinator, _, receptor, _) = _typeLaneFixture();
    coordinator.Seal = 50;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ComputedThrough = 300 };

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ManifestLevel.Types)));

    await Assert.That(coordinator.TypeLaneHeals).IsEmpty()
      .Because("the history between the seal and the window's start was not verified");
  }

  [Test]
  public async Task TypeLevel_AFullMatchInSeveralChunks_HealsNoTypeLaneAsync() {
    var (coordinator, _, receptor, _) = _typeLaneFixture();
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ComputedThrough = 300 };

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ManifestLevel.Types))
      with { ChunkCount = 2 });

    await Assert.That(coordinator.TypeLaneHeals).IsEmpty().Because("one chunk of several does not prove the whole window");
  }

  [Test]
  public async Task TypeLevel_AMismatchFromTheSeal_HealsNoTypeLaneAsync() {
    var (coordinator, _, receptor, _) = _typeLaneFixture();
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 5)], ComputedThrough = 300 };

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ManifestLevel.Types)));

    await Assert.That(coordinator.TypeLaneHeals).IsEmpty().Because("a window that does not match proves nothing about the surface");
  }

  [Test]
  public async Task TypeLevel_NothingSettledAboveAWindowFromTheSeal_HealsEveryTypeLaneThroughItsStartAsync() {
    var (coordinator, _, receptor, heals) = _typeLaneFixture();
    coordinator.Seal = 100;
    coordinator.TypeLaneHealAges = [7.0];

    await receptor.HandleAsync(_manifest(coordinator, [], ManifestLevel.Types)
      with { SinceSequence = 100, ComputedThrough = 100, ChunkCount = 1, NothingSettledAbove = true });

    await Assert.That(coordinator.TypeLaneHeals).IsEquivalentTo([(coordinator.OriginId, 100L)])
      .Because("everything the origin settled is at or below the seal, which certifies it");
    await Assert.That(heals()).IsEqualTo(1L);
  }

  [Test]
  public async Task TypeLevel_NothingSettledAboveAWindowAboveTheSeal_HealsNoTypeLaneAsync() {
    var (coordinator, _, receptor, _) = _typeLaneFixture();
    coordinator.Seal = 50;

    await receptor.HandleAsync(_manifest(coordinator, [], ManifestLevel.Types)
      with { SinceSequence = 100, ComputedThrough = 100, ChunkCount = 1, NothingSettledAbove = true });

    await Assert.That(coordinator.TypeLaneHeals).IsEmpty()
      .Because("the history between the seal and the window's start was not verified");
  }

  // A store that cannot heal answers null, and no metrics are registered: nothing is recorded and nothing fails.
  [Test]
  public async Task TypeLevel_AProvenSurfaceOnAStoreThatCannotHeal_RecordsNothingAsync() {
    var coordinator = new AuditCoordinator { Seal = 100, TypeLaneHealAges = null };
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions { PublishReportEvents = false });
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ComputedThrough = 300 };

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest(ONLY_TYPE_ABOVE_SEAL, 4, 5, 6)], ManifestLevel.Types)));

    await Assert.That(coordinator.TypeLaneHeals).Count().IsEqualTo(1).Because("the heal is asked for");
    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(300L).Because("the seal advances whatever the heal answered");
  }

  // ===== #2702: a bucket absent on both sides is healed =====

  [Test]
  public async Task Recheck_ACompleteAnswer_HealsTheRowsWhoseBucketIsAbsentOnBothSides_AndCountsThemAsync() {
    var (coordinator, _, _, receptor, cleared) = _recheckFixture();
    var named = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(named, 0x1, 0x1, 1)];
    coordinator.AbsentHealAges = [3.0];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(named, 0x1, 0x1, 1)]))
      with { Recheck = true, RequestedEventTypes = ["Contracts.TypeX"] });

    await Assert.That(coordinator.AbsentHeals).Count().IsEqualTo(1);
    var heal = coordinator.AbsentHeals[0];
    await Assert.That(heal.Origin).IsEqualTo(coordinator.OriginId);
    await Assert.That(heal.Types).IsEquivalentTo(["Contracts.TypeX"]);
    await Assert.That(heal.Since).IsEqualTo(100L);
    await Assert.That(heal.Through).IsEqualTo(300L);
    await Assert.That(heal.Present).IsEquivalentTo([named])
      .Because("a stream the origin named is not absent, whatever the comparison then finds");
    await Assert.That(cleared()).IsEqualTo(1L).Because("the re-check counts every row it cleared, these too");
  }

  [Test]
  public async Task Recheck_ACompleteAnswerWithNoDigests_HealsTheAbsentRows_AndComparesNothingAsync() {
    var (coordinator, transport, _, receptor, cleared) = _recheckFixture();
    coordinator.AbsentHealAges = [3.0, 4.0];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, []))
      with { Recheck = true, RequestedEventTypes = ["Contracts.TypeX"] });

    await Assert.That(coordinator.AbsentHeals).Count().IsEqualTo(1)
      .Because("an answer naming no stream of the type says every bucket of it in the window is empty at the origin");
    await Assert.That(coordinator.AbsentHeals[0].Present).IsEmpty();
    await Assert.That(coordinator.ForChunkCalls).IsEqualTo(0).Because("there is nothing to fold or compare");
    await Assert.That(cleared()).IsEqualTo(2L);
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task Recheck_AnUnwindowedCompleteAnswer_HealsTheRowsWithNoWindowAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();

    await receptor.HandleAsync(_manifest(coordinator, [], recomputed: true)
      with { Recheck = true, ChunkCount = 1, RequestedEventTypes = ["Contracts.TypeX"] });

    await Assert.That(coordinator.AbsentHeals).Count().IsEqualTo(1);
    await Assert.That(coordinator.AbsentHeals[0].Since).IsNull();
    await Assert.That(coordinator.AbsentHeals[0].Through).IsNull()
      .Because("an answer over the whole history covers the rows compared over the whole history");
  }

  [Test]
  public async Task Recheck_AnswerThatIsNotComplete_HealsNothingAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var named = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(named, 0x1, 0x1, 1)];
    var answer = _windowed(_manifest(coordinator, [_digest(named, 0x1, 0x1, 1)]))
      with { Recheck = true, RequestedEventTypes = ["Contracts.TypeX"] };

    await receptor.HandleAsync(answer with { ChunkCount = 2 });
    await receptor.HandleAsync(answer with { ResumeAfterStreamId = named });

    await Assert.That(coordinator.AbsentHeals).IsEmpty()
      .Because("a stream absent from one chunk or one page may be named by another");
  }

  [Test]
  public async Task Recheck_AnAnswerThatDoesNotNameItsTypes_HealsNothingAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [])) with { Recheck = true });

    await Assert.That(coordinator.AbsentHeals).IsEmpty()
      .Because("an origin that predates the echoed types cannot say which types its silence is about");
  }

  [Test]
  public async Task Recheck_AnOrdinaryAnswer_HealsNothingByAbsenceAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var named = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(named, 0x1, 0x1, 1)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(named, 0x1, 0x1, 1)]))
      with { RequestedEventTypes = ["Contracts.TypeX"] });

    await Assert.That(coordinator.AbsentHeals).IsEmpty().Because("only a re-check answers for the rows it was asked about");
  }

  [Test]
  public async Task Recheck_TypesThisServiceDoesNotCompare_AreLeftOutOfTheHealAsync() {
    var coordinator = new AuditCoordinator {
      Claims = [new IntegrityDomainClaim {
        Domain = "app.contracts.billing",
        OwnerServiceId = TrackedGuid.New().Value,
        OwnerServiceName = "billing-svc",
      }],
    };
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions { PublishReportEvents = false },
      consumers: new ConsumesOnly("Contracts.TypeX", "App.Contracts.Billing.Raised, App.Contracts"));
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [])) with {
      Recheck = true,
      RequestedEventTypes = ["Contracts.TypeX", "Contracts.NotConsumed", "App.Contracts.Billing.Raised, App.Contracts"],
    });

    await Assert.That(coordinator.AbsentHeals).Count().IsEqualTo(1);
    await Assert.That(coordinator.AbsentHeals[0].Types).IsEquivalentTo(["Contracts.TypeX"])
      .Because("a type this service does not keep, or one the origin is not authoritative for, is never compared here");
  }

  [Test]
  public async Task Recheck_WhenNoAskedTypeIsCompared_AsksNoHeal_AndAStoreThatCannotHealRecordsNothingAsync() {
    var coordinator = new AuditCoordinator { AbsentHealAges = null };
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions { PublishReportEvents = false },
      consumers: new ConsumesOnly("Contracts.TypeX"));
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [])) with { Recheck = true, RequestedEventTypes = ["Contracts.Other"] });
    await receptor.HandleAsync(_windowed(_manifest(coordinator, [])) with { Recheck = true, RequestedEventTypes = ["Contracts.TypeX"] });

    await Assert.That(coordinator.AbsentHeals).Count().IsEqualTo(1)
      .Because("the first answer asks about no type this service compares; the second is asked, and answered null");
  }
}
