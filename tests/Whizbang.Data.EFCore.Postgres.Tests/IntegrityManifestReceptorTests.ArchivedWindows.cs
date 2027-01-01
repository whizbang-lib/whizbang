// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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
/// #3034: a stream-level window counts the history each side holds only in its archive, by the asker's choice and the
/// origin's echo, so a pair where either side is on an earlier release compares live history only, as before. The
/// consumer asks only when it counts its own archived history the same way, and folds it only when the origin's answer
/// says it counted the origin's; a stream it cannot fold by window is compared by neither side.
/// </summary>
/// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
public partial class IntegrityManifestReceptorTests {
  private static (AuditCoordinator Coordinator, CaptureTransport Transport, IntegrityManifestReceptor Receptor) _archivedDrillFixture(
      bool counts) {
    var coordinator = new AuditCoordinator {
      CountsArchivedHistoryInWindows = counts,
      WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 99, 42, 4)], ComputedThrough = 300 },
    };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxDrillDownTypesPerAudit = 1 }, tracker: tracker,
      consumers: new ConsumesOnly("Contracts.TypeX"));
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    return (coordinator, transport,
      new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance));
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ADrillDown_AsksTheOriginToCountArchivedHistory_OnlyWhenThisStoreCountsItsOwnAsync(bool counts) {
    var (coordinator, transport, receptor) = _archivedDrillFixture(counts);

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], ManifestLevel.Types)));

    var drill = _requests(transport).Single(r => r.Level == ManifestLevel.Streams);
    await Assert.That(drill.CountsArchivedHistory).IsEqualTo(counts)
      .Because("an ask the asker could not compare the same way would read every stream it archived as missing");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task TheCursorFollow_KeepsTheWalksChoice_ToCountArchivedHistoryAsync(bool counted) {
    var stream = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      ReceivedDigests = [_digest(stream, 41, 42, 5)],
      CountsArchivedHistoryInWindows = true,
      ArchivedChunkFold = new ArchivedChunkFold([_digest(stream, 41, 42, 5)], []),
    };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport, tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 41, 42, 5)])) with {
      ResumeAfterStreamId = TrackedGuid.New().Value,
      RequestedEventTypes = ["Contracts.TypeX"],
      CountsArchivedHistory = counted,
    });

    await Assert.That(_requests(transport).Single().CountsArchivedHistory).IsEqualTo(counted)
      .Because("the pages of one walk compare one way");
  }

  [Test]
  public async Task TheOrigin_AskedToCountArchivedHistory_FoldsItAndSaysSoAsync() {
    var (coordinator, transport) = await _archivedAnswerAsync(asked: true, supported: true);

    await Assert.That(coordinator.WindowedArchivedCalls).IsEqualTo(1);
    var answer = _deserializeManifest(transport.Published.Single().Envelope);
    await Assert.That(answer.CountsArchivedHistory).IsTrue();
    await Assert.That(answer.Digests.Single().DigestLo).IsEqualTo(7L).Because("the archived fold is what is answered");
  }

  [Test]
  public async Task TheOrigin_ThatCannotCountArchivedHistory_AnswersLiveHistory_AndSaysNothingAsync() {
    var (coordinator, transport) = await _archivedAnswerAsync(asked: true, supported: false);

    await Assert.That(coordinator.WindowedArchivedCalls).IsEqualTo(1);
    var answer = _deserializeManifest(transport.Published.Single().Envelope);
    await Assert.That(answer.CountsArchivedHistory).IsFalse()
      .Because("without the echo the asker compares live history only, as before");
    await Assert.That(answer.Digests.Single().DigestLo).IsEqualTo(1L);
  }

  [Test]
  public async Task TheOrigin_NotAskedToCountArchivedHistory_AnswersLiveHistory_AsBeforeAsync() {
    var (coordinator, transport) = await _archivedAnswerAsync(asked: false, supported: true);

    await Assert.That(coordinator.WindowedArchivedCalls).IsEqualTo(0)
      .Because("an asker on an earlier release would read the archived history as a surplus it never holds");
    await Assert.That(_deserializeManifest(transport.Published.Single().Envelope).CountsArchivedHistory).IsFalse();
  }

  private static async Task<(AuditCoordinator Coordinator, CaptureTransport Transport)> _archivedAnswerAsync(bool asked, bool supported) {
    var coordinator = new AuditCoordinator {
      WindowedStreamResult = new WindowedDigestResult { Digests = [_digest(TrackedGuid.New().Value, 1, 2, 3)], ComputedThrough = 300 },
      WindowedArchivedResult = supported
        ? new WindowedDigestResult { Digests = [_digest(TrackedGuid.New().Value, 7, 8, 4)], ComputedThrough = 300 }
        : null,
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxAuditWindowSequences = 1_000 });
    var receptor = new IntegrityManifestRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);
    await receptor.HandleAsync(_windowedAsk(since: 100, until: 300, level: ManifestLevel.Streams) with { CountsArchivedHistory = asked });
    return (coordinator, transport);
  }

  [Test]
  public async Task TheConsumer_GivenAnAnswerCountingArchivedHistory_FoldsItsOwn_AndComparesNoStreamItCannotFoldAsync() {
    var archived = TrackedGuid.New().Value;
    var unfoldable = TrackedGuid.New().Value;
    var missing = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      CountsArchivedHistoryInWindows = true,
      // Live, this store holds nothing of the three: the plain fold would read all three as missing.
      ReceivedDigests = [],
      ArchivedChunkFold = new ArchivedChunkFold([_digest(archived, 11, 21, 2)], [unfoldable]),
    };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { PublishReportEvents = false }, tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(archived, 11, 21, 2), _digest(unfoldable, 5, 6, 2), _digest(missing, 3, 4, 1)])
      with { SinceSequence = 100, ComputedThrough = 300, ChunkCount = 1, CountsArchivedHistory = true });

    await Assert.That(coordinator.ArchivedChunkCalls.Single()).IsEqualTo((100L, 300L));
    await Assert.That(coordinator.ForChunkCalls).IsEqualTo(0);
    var stamped = coordinator.StampedWindows.SelectMany(w => w.Keys).Select(k => k.StreamId).ToList();
    await Assert.That(stamped).IsEquivalentTo([missing])
      .Because("the archived stream matches on its archived history, and the one neither side can fold is not compared");
  }

  [Test]
  public async Task TheConsumer_GivenAnAnswerThatCountsNoArchivedHistory_FoldsLiveHistory_AsBeforeAsync() {
    var stream = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      CountsArchivedHistoryInWindows = true,
      ReceivedDigests = [_digest(stream, 11, 21, 2)],
    };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { PublishReportEvents = false }, tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)])
      with { SinceSequence = 100, ComputedThrough = 300, ChunkCount = 1 });

    await Assert.That(coordinator.ArchivedChunkCalls).IsEmpty();
    await Assert.That(coordinator.ForChunkCalls).IsEqualTo(1);
  }

  [Test]
  public async Task TheConsumer_ThatCannotFoldItsArchivedHistory_FoldsLiveHistory_AsBeforeAsync() {
    var stream = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator { CountsArchivedHistoryInWindows = true, ReceivedDigests = [_digest(stream, 11, 21, 2)] };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { PublishReportEvents = false }, tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)])
      with { SinceSequence = 100, ComputedThrough = 300, ChunkCount = 1, CountsArchivedHistory = true });

    await Assert.That(coordinator.ArchivedChunkCalls.Count).IsEqualTo(1);
    await Assert.That(coordinator.ForChunkCalls).IsEqualTo(1).Because("an engine that cannot fold it compares as before");
  }
}
