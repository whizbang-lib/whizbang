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
/// #2966: the drill-down's resume cursor was kept per origin and window start, while the types a drill-down walks rotate
/// (<see cref="StreamIntegrityOptions.MaxDrillDownTypesPerAudit"/> of the mismatched types per audit, least recently
/// drilled first). A walk for one set of types stopped by the page budget left the cursor past streams that the next set
/// of types never compared there, and the next set resumed after it. With walks that keep stopping, each set is always
/// handed the cursor the other left, and a stream of one type that sits before it is never compared by any audit: its
/// missing events are never recorded. The cursor is now kept per type, and a walk resumes after the smallest cursor of
/// its types, or from the window's first stream when one of its types has none.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  private const string DRILL_TYPE_A = "Contracts.DrillTypeA";
  private const string DRILL_TYPE_B = "Contracts.DrillTypeB";

  private static (AuditCoordinator Coordinator, CaptureTransport Transport, IntegrityManifestReceptor Receptor) _rotatingFixture() {
    var coordinator = new AuditCoordinator {
      // Both types' roll-ups disagree, so every type-level answer drills down; one type per audit.
      WindowedTypeResult = new WindowedDigestResult {
        Digests = [_typeDigest(DRILL_TYPE_A, 99, 98, 5), _typeDigest(DRILL_TYPE_B, 97, 96, 5)],
        ComputedThrough = CURSOR_THROUGH,
      },
    };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport,
      new StreamIntegrityOptions { MaxManifestPagesPerAudit = 0, MaxDrillDownTypesPerAudit = 1, PublishReportEvents = false },
      tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);
    return (coordinator, transport, receptor);
  }

  private static IntegrityManifest _twoTypeAnswer(AuditCoordinator coordinator) =>
    _manifest(coordinator, [_typeDigest(DRILL_TYPE_A, 41, 42, 5), _typeDigest(DRILL_TYPE_B, 43, 44, 5)], ManifestLevel.Types)
      with { SinceSequence = CURSOR_SINCE, ComputedThrough = CURSOR_THROUGH, ChunkCount = 1 };

  // One page of a walk over one type, stopped by the page budget after `cursor`: a stream this service holds alike (only
  // the paging is under test).
  private static IntegrityManifest _walkPage(AuditCoordinator coordinator, string type, Guid? cursor) {
    var digest = _digest(TrackedGuid.New().Value, 41, 42, 5) with { EventType = type };
    coordinator.ReceivedDigests = [.. coordinator.ReceivedDigests, digest];
    return _walkPage(coordinator, digest, cursor);
  }

  private static IntegrityManifest _walkPage(AuditCoordinator coordinator, StreamDigest digest, Guid? cursor) =>
    _manifest(coordinator, [digest]) with {
      SinceSequence = CURSOR_SINCE,
      ComputedThrough = CURSOR_THROUGH,
      ChunkCount = 1,
      ResumeAfterStreamId = cursor,
      RequestedEventTypes = [digest.EventType],
    };

  [Test]
  public async Task DrillCursor_AWalkOfOneTypeStoppedByTheBudget_DoesNotMoveTheWalkOfAnotherTypeAsync() {
    var (coordinator, transport, receptor) = _rotatingFixture();
    var stoppedAfter = TrackedGuid.New().Value;

    // Audit 1 drills TypeA; its walk stops after the first page.
    await receptor.HandleAsync(_twoTypeAnswer(coordinator));
    await receptor.HandleAsync(_walkPage(coordinator, DRILL_TYPE_A, stoppedAfter));
    // Audit 2 drills TypeB, least recently drilled.
    await receptor.HandleAsync(_twoTypeAnswer(coordinator));

    var asks = _streamAsks(transport);
    await Assert.That(string.Join(" | ", asks.Select(a => a.EventTypes!.Single()))).IsEqualTo($"{DRILL_TYPE_A} | {DRILL_TYPE_B}");
    await Assert.That(asks[1].ResumeAfterStreamId).IsNull()
      .Because("TypeB's streams before where TypeA's walk stopped were never compared: TypeB's walk starts at the window's first stream");
  }

  [Test]
  public async Task DrillCursor_RotatingTypeSets_EachResumeWhereTheirOwnWalkStopped_SoNoStreamIsSkippedForGoodAsync() {
    // The census shape: walks that keep stopping at the budget, with the drilled types rotating every audit. Before, the
    // two walks handed each other their cursors, so TypeB always resumed after TypeA's and TypeA after TypeB's.
    var (coordinator, transport, receptor) = _rotatingFixture();
    var (a1, b1, a2) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);

    await receptor.HandleAsync(_twoTypeAnswer(coordinator));                                   // audit 1: TypeA from the start
    await receptor.HandleAsync(_walkPage(coordinator, DRILL_TYPE_A, a1));
    await receptor.HandleAsync(_twoTypeAnswer(coordinator));                                   // audit 2: TypeB from the start
    await receptor.HandleAsync(_walkPage(coordinator, DRILL_TYPE_B, b1));
    await receptor.HandleAsync(_twoTypeAnswer(coordinator));                                   // audit 3: TypeA after a1
    await receptor.HandleAsync(_walkPage(coordinator, DRILL_TYPE_A, a2));
    await receptor.HandleAsync(_twoTypeAnswer(coordinator));                                   // audit 4: TypeB after b1

    var asks = _streamAsks(transport);
    await Assert.That(string.Join(" | ", asks.Select(a => $"{a.EventTypes!.Single()} after {a.ResumeAfterStreamId?.ToString() ?? "start"}")))
      .IsEqualTo($"{DRILL_TYPE_A} after start | {DRILL_TYPE_B} after start | {DRILL_TYPE_A} after {a1} | {DRILL_TYPE_B} after {b1}")
      .Because("each type's walk covers its window contiguously from the first stream; another type's progress never skips it");
  }
}
