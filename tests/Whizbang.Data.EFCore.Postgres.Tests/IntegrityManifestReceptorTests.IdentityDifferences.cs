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
/// #3010: a windowed stream that holds as many events as the origin's under other identities (an equal count, a different
/// fold) is a difference no redelivery changes. Seen the same way by a second audit, it is recorded once as a difference
/// no repair changes and left out of the compare's report, so its window is not drilled every audit. Seen once, or with
/// digests that moved since (a lane return or a fill resolving it), it is reported as before.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  private (AuditCoordinator Coordinator, CaptureDispatcher Dispatcher, IntegrityManifestReceptor Receptor) _identityConsumer(
      Guid identity, long localLo) {
    var coordinator = new AuditCoordinator {
      WindowedStreamResult = new WindowedDigestResult { Digests = [_digest(identity, localLo, 98, 2)], ComputedThrough = 300 },
    };
    var dispatcher = new CaptureDispatcher();
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions { PublishReportEvents = true, DivergenceReportCooldownMinutes = 0 },
      dispatcher, tracker: new IntegrityGapTracker());
    return (coordinator, dispatcher, new IntegrityManifestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance));
  }

  private static IntegrityManifest _windowedStreams(AuditCoordinator coordinator, params StreamDigest[] digests) =>
    _manifest(coordinator, [.. digests]) with { SinceSequence = 100, ComputedThrough = 300, ChunkCount = 1 };

  [Test]
  public async Task ManifestReceptor_AnEqualCountDifferenceSeenTheSameWayTwice_IsRecordedOnce_AndNotReportedAgainAsync() {
    var identity = TrackedGuid.New().Value;
    var deficit = TrackedGuid.New().Value;
    var (coordinator, dispatcher, receptor) = _identityConsumer(identity, 99);
    var manifest = _windowedStreams(coordinator, _digest(identity, 11, 21, 2), _digest(deficit, 31, 41, 1));

    await receptor.HandleAsync(manifest);
    var firstReports = dispatcher.Published.OfType<IntegrityDivergenceDetected>().Count(r => r.AuditedStreamId == identity);
    await receptor.HandleAsync(manifest);
    await receptor.HandleAsync(manifest);

    await Assert.That(firstReports).IsEqualTo(1).Because("seen once it is reported: the engine may still resolve it");
    await Assert.That(coordinator.IdentityDifferenceCalls).IsEqualTo(3).Because("each windowed compare offers its equal-count buckets");
    await Assert.That(coordinator.IdentityDifferencesRecorded.Select(k => k.StreamId)).IsEquivalentTo([identity])
      .Because("seen the same way again, it is settled; the deficit beside it is repaired, never offered as one");
    await Assert.That(dispatcher.Published.OfType<IntegrityDivergenceDetected>().Count(r => r.AuditedStreamId == identity)).IsEqualTo(1)
      .Because("recorded, it is left out of the report, so it is not warned about every audit");
  }

  [Test]
  public async Task ManifestReceptor_AnEqualCountDifferenceWhoseDigestsMoved_IsNotRecordedAsync() {
    var identity = TrackedGuid.New().Value;
    var (coordinator, _, receptor) = _identityConsumer(identity, 99);

    await receptor.HandleAsync(_windowedStreams(coordinator, _digest(identity, 11, 21, 2)));
    coordinator.WindowedStreamResult = new WindowedDigestResult { Digests = [_digest(identity, 77, 98, 2)], ComputedThrough = 300 };
    await receptor.HandleAsync(_windowedStreams(coordinator, _digest(identity, 11, 21, 2)));

    await Assert.That(coordinator.IdentityDifferencesRecorded).IsEmpty()
      .Because("a difference that moved between audits is one the engine is still resolving");
  }

  [Test]
  public async Task ManifestReceptor_AWholeHistoryEqualCountDifference_IsNeverOfferedAsync() {
    var stream = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator { ReceivedDigests = [_digest(stream, 99, 98, 2)] };
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions(), new CaptureDispatcher(), tracker: new IntegrityGapTracker());
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)]));
    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)]));

    await Assert.That(coordinator.IdentityDifferenceCalls).IsEqualTo(0).Because("a whole-history answer has no window to learn");
  }
}
