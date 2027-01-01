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
/// #2927: an origin announces the streams it cut before cuts carried their digest, with the version each cut reached, and
/// a consumer leaves its own events of those streams at or below the floor out of the folds it compares with that answer.
/// Without an announcement nothing is left out, so the surplus stays visible.
/// </summary>
/// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
public partial class IntegrityManifestReceptorTests {
  // ===== the origin announces =====

  [Test]
  public async Task RequestReceptor_ATypeLevelAnswer_AnnouncesEveryUncarriedCutAsync() {
    var floors = new[] { new StreamCutFloor(TrackedGuid.New().Value, 50), new StreamCutFloor(TrackedGuid.New().Value, 9) };
    var (coordinator, transport) = await _answerWithFloorsAsync(_windowedAsk(since: 0), floors, [_typeDigest("Contracts.TypeX", 1, 2, 3)]);

    await Assert.That(coordinator.CutFloorAsks).IsEquivalentTo([(IReadOnlyList<Guid>?)null])
      .Because("a type roll-up folds every stream of its types, so every cut applies");
    await Assert.That(_deserializeManifest(transport.Published.Single().Envelope).CutFloors).IsEquivalentTo(floors);
  }

  [Test]
  public async Task RequestReceptor_AStreamLevelAnswer_AnnouncesTheCutsOfTheStreamsEachPageNamesAsync() {
    var (cut, other, unnamed) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var (coordinator, transport) = await _answerWithFloorsAsync(
      _windowedAsk(since: 0, level: ManifestLevel.Streams),
      [new StreamCutFloor(cut, 50), new StreamCutFloor(unnamed, 7)],
      [_digest(cut, 1, 2, 3), _digest(other, 4, 5, 6)]);

    await Assert.That(coordinator.CutFloorAsks.Single()).IsEquivalentTo([cut, other]);
    await Assert.That(_deserializeManifest(transport.Published.Single().Envelope).CutFloors)
      .IsEquivalentTo([new StreamCutFloor(cut, 50)]).Because("a page carries the cuts of the streams it names");
  }

  [Test]
  public async Task RequestReceptor_AnAnswerWithNoCutThatApplies_AnnouncesNothing_AndAnEmptyPageAsksNoneAsync() {
    var (typeCoordinator, typeTransport) = await _answerWithFloorsAsync(_windowedAsk(since: 0), [], [_typeDigest("Contracts.TypeX", 1, 2, 3)]);
    var (pageCoordinator, _) = await _answerWithFloorsAsync(
      _windowedAsk(since: 0, until: 900, ManifestLevel.Streams) with { Recheck = true, StreamIds = [TrackedGuid.New().Value] },
      [new StreamCutFloor(TrackedGuid.New().Value, 3)], [], forStreams: true);

    await Assert.That(_deserializeManifest(typeTransport.Published.Single().Envelope).CutFloors).IsNull()
      .Because("as from an origin that predates the field");
    await Assert.That(typeCoordinator.CutFloorAsks).Count().IsEqualTo(1);
    await Assert.That(pageCoordinator.CutFloorAsks).IsEmpty().Because("a page that names no stream has no cut to announce");
  }

  // ===== the consumer leaves the prefix out =====

  [Test]
  public async Task TypeLevel_AnAnnouncedCut_LeavesThisServicesPrefixOutOfTheRollUp_AndTheWindowSealsAsync() {
    var (coordinator, receptor) = _cutConsumer();
    var stream = TrackedGuid.New().Value;
    coordinator.Seal = 100;
    // Here: the origin's events (0x4, 0x5, 2) plus the prefix the origin cut (0x3, 0x9, 5), folded per stream.
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 0x4 ^ 0x3, 0x5 ^ 0x9, 7)], ComputedThrough = 300 };
    coordinator.CutPrefix = new IntegrityCutPrefix(
      [_digest(stream, 0x1, 0x8, 3) with { IdLo = 1, IdHi = 1 }, _digest(TrackedGuid.New().Value, 0x2, 0x1, 2) with { IdLo = 2, IdHi = 2 }],
      [_digest(stream, 0x6, 0x6, 1)]);
    var answer = _windowed(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 0x4, 0x5, 2)], ManifestLevel.Types))
      with { CutFloors = [new StreamCutFloor(stream, 50)] };

    await receptor.HandleAsync(answer);

    var (origin, floors, since, until) = coordinator.CutPrefixAsks.Single();
    await Assert.That((origin, since, until)).IsEqualTo((coordinator.OriginId, (long?)100L, (long?)300L))
      .Because("the prefix is folded over the compared window");
    await Assert.That(floors).IsEquivalentTo([new StreamCutFloor(stream, 50)]);
    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(300L)
      .Because("without the prefix both sides hold the same, so the window matches and seals");
  }

  [Test]
  public async Task StreamLevel_AnAnnouncedCut_LeavesThePrefixOut_SoOnlyAGapAboveItIsADeficitAsync() {
    var (coordinator, receptor) = _cutConsumer();
    var (whole, gap, uncut) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    // whole: here (0x7, 0x7, 4) = the origin's (0x5, 0x6, 2) plus the prefix (0x2, 0x1, 2).
    // gap: here (0x9, 0x9, 3) = the origin's events but one (0x8, 0x8, 1) plus the prefix (0x1, 0x1, 2); the origin has 2.
    coordinator.ReceivedDigests = [_digest(whole, 0x7, 0x7, 4), _digest(gap, 0x9, 0x9, 3), _digest(uncut, 0x3, 0x3, 1)];
    coordinator.CutPrefix = new IntegrityCutPrefix(
      [_digest(whole, 0x2, 0x1, 2), _digest(gap, 0x1, 0x1, 2), _digest(TrackedGuid.New().Value, 0x1, 0x1, 1)], []);
    var answer = _windowed(_manifest(coordinator,
      [_digest(whole, 0x5, 0x6, 2), _digest(gap, 0xF, 0xF, 2), _digest(uncut, 0x3, 0x3, 1)]))
      with { CutFloors = [new StreamCutFloor(whole, 50), new StreamCutFloor(gap, 50), new StreamCutFloor(TrackedGuid.New().Value, 1)] };

    await receptor.HandleAsync(answer);

    await Assert.That(coordinator.CutPrefixAsks.Single().Floors.Select(f => f.StreamId)).IsEquivalentTo([whole, gap])
      .Because("only the cuts of the page's streams apply");
    var reported = coordinator.StampedDigests.SelectMany(d => d).Select(o => o.Key.StreamId).ToList();
    await Assert.That(reported).IsEquivalentTo([gap])
      .Because("the cut stream held whole compares equal once the prefix is out; the one missing an event above it is a deficit");
  }

  [Test]
  public async Task StreamLevel_APrefixThatIsAllOfABucketHeldWithoutSequence_LeavesNothingHeldThereAsync() {
    var (coordinator, receptor) = _cutConsumer();
    var stream = TrackedGuid.New().Value;
    // The window holds one placed event (0x1); the sequence-less fold (0x4, 1 event) is all prefix.
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.UnsequencedDigests = [_digest(stream, 0x4, 0x4, 1)];
    coordinator.CutPrefix = new IntegrityCutPrefix([], [_digest(stream, 0x4, 0x4, 1)]);
    var answer = _windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])) with { CutFloors = [new StreamCutFloor(stream, 9)] };

    await receptor.HandleAsync(answer);

    await Assert.That(coordinator.UndecidedForgets).IsEmpty()
      .Because("with the prefix out nothing is held without a sequence, so the bucket is a plain deficit, not undecided");
    await Assert.That(coordinator.StampedDigests.SelectMany(d => d).Single().Key.StreamId).IsEqualTo(stream);
  }

  [Test]
  public async Task StreamLevel_WhenThePrefixCannotBeFolded_NothingIsLeftOut_AndTheSurplusStaysAsync() {
    var (coordinator, receptor) = _cutConsumer();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x7, 0x7, 4)];
    coordinator.CutPrefix = null;

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x5, 0x6, 2)]))
      with { CutFloors = [new StreamCutFloor(stream, 50)] });

    await Assert.That(coordinator.CutPrefixAsks).Count().IsEqualTo(1);
    await Assert.That(coordinator.StampedDigests.SelectMany(d => d)).IsEmpty()
      .Because("a surplus is recorded but never stamped for repair; it is not counted as matched either");
  }

  private static async Task<(AuditCoordinator Coordinator, CaptureTransport Transport)> _answerWithFloorsAsync(
      RequestIntegrityManifest ask, StreamCutFloor[] floors, List<StreamDigest> digests, bool forStreams = false) {
    var coordinator = new AuditCoordinator {
      CutFloors = floors,
      WindowedTypeResult = new WindowedDigestResult { Digests = digests, ComputedThrough = 900 },
      WindowedStreamResult = new WindowedDigestResult { Digests = digests, ComputedThrough = 900 },
      ForStreamsResult = forStreams ? new WindowedDigestResult { Digests = digests, ComputedThrough = 900 } : null,
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxAuditWindowSequences = 1_000 });
    var receptor = new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);
    await receptor.HandleAsync(ask);
    return (coordinator, transport);
  }

  private static (AuditCoordinator Coordinator, IntegrityManifestReceptor Receptor) _cutConsumer() {
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var sp = _provider(coordinator, new CaptureTransport(),
      new StreamIntegrityOptions { PublishReportEvents = false }, tracker: tracker);
    return (coordinator, new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance));
  }
}
