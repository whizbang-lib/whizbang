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
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2723: a type-lane row holds one window. A bulk-sized deficit a comparison reports in a window re-arms a type lane
/// repair gave up on for another window, before the repair is granted, so the gap is asked for. And a re-check of a type
/// lane over the type's whole history heals each type whose roll-up matches, whatever the seal and the other types, and
/// asks for nothing: it is a compare, never a drill-down or a repair.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  [Test]
  public async Task TypeLevel_ABulkDeficit_ReArmsTheTypeLaneForTheWindowItIsShortIn_BeforeAskingAsync() {
    var coordinator = new AuditCoordinator {
      WindowedTypeResult = new WindowedDigestResult { Digests = [], ComputedThrough = 5000 },
      RearmAnswer = 1,
    };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport,
      new StreamIntegrityOptions {
        RepairMode = IntegrityRepairMode.AutoRepairCapped,
        PublishReportEvents = false,
        BulkBackfillThresholdEvents = 1000,
        MaxRepairAttemptsPerBucket = 5,
      }, tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", DateTimeOffset.UtcNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_typeDigest("Contracts.BigType", 41, 42, 1083)], ManifestLevel.Types) with {
      SinceSequence = 4000,
      ComputedThrough = 5000,
      ChunkCount = 1,
    });

    var (origin, keys, from, until, maxAttempts) = coordinator.Rearms.Single();
    await Assert.That(origin).IsEqualTo(coordinator.OriginId);
    await Assert.That(keys).IsEquivalentTo([new IntegrityRepairLedger.DivergenceKey(coordinator.OriginId, "tenant-a", "Contracts.BigType", Guid.Empty)]);
    await Assert.That((from, until)).IsEqualTo(((long?)4000, 5000L))
      .Because("the type lane is re-armed for the window this comparison found short, whatever window it held");
    await Assert.That(maxAttempts).IsEqualTo(5);
  }

  [Test]
  public async Task TypeLevel_ADeficitBelowTheBulkThreshold_ReArmsNothingAsync() {
    var coordinator = new AuditCoordinator {
      WindowedTypeResult = new WindowedDigestResult { Digests = [], ComputedThrough = 5000 },
    };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport,
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, PublishReportEvents = false, BulkBackfillThresholdEvents = 1000 },
      tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", DateTimeOffset.UtcNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_typeDigest("Contracts.SmallType", 41, 42, 10)], ManifestLevel.Types) with {
      SinceSequence = 4000,
      ComputedThrough = 5000,
      ChunkCount = 1,
    });

    await Assert.That(coordinator.Rearms).IsEmpty().Because("a small deficit drills down per stream; no type lane is asked for it");
  }

  [Test]
  public async Task TypeLevel_ARecheckOverTheWholeHistory_HealsEachMatchingTypeLane_AndAsksForNothingAsync() {
    var transport = new CaptureTransport();
    var coordinator = new AuditCoordinator { Seal = 0 };
    var ledger = new IntegrityRepairLedger();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport,
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, PublishReportEvents = false, BulkBackfillThresholdEvents = 1000 },
      tracker: tracker, ledger: ledger);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", DateTimeOffset.UtcNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);
    await _seedTypeLaneAsync(ledger, coordinator.OriginId, "Contracts.Healed");
    await _seedTypeLaneAsync(ledger, coordinator.OriginId, "Contracts.StillShort");
    coordinator.ReceivedTypeDigests = [_typeDigest("Contracts.Healed", 41, 42, 5), _typeDigest("Contracts.StillShort", 1, 1, 1)];

    await receptor.HandleAsync(_manifest(coordinator,
      [_typeDigest("Contracts.Healed", 41, 42, 5), _typeDigest("Contracts.StillShort", 7, 7, 5_000)], ManifestLevel.Types) with {
      Recheck = true,
    });

    await Assert.That(await _hasTypeLaneAsync(ledger, coordinator.OriginId, "Contracts.Healed")).IsFalse()
      .Because("the type's roll-up over its whole history matches: its gap has closed, whatever the seal");
    await Assert.That(await _hasTypeLaneAsync(ledger, coordinator.OriginId, "Contracts.StillShort")).IsTrue()
      .Because("the other type's disagreement is its own");
    await Assert.That(transport.Published).IsEmpty()
      .Because("a re-check is a compare: no drill-down over the whole history, and no repair");
  }
}
