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
/// #2929: a bucket a window leaves undecided because this service holds some of its events without the origin's sequence
/// is decided by its stream's whole history. Every such event counts in every window, so no window can tell a genuine gap
/// from them: the consumer asks the origin for the named streams' whole history, which the origin's window cap does not
/// shorten, once per stream per audit interval.
/// </summary>
/// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
public partial class IntegrityManifestReceptorTests {
  [Test]
  public async Task ManifestReceptor_ABucketUndecidedByHeldEvents_AsksForItsStreamsWholeHistory_OncePerIntervalAsync() {
    var (coordinator, transport, receptor, stream) = _wholeStreamsFixture(knowsTheOrigin: true);
    var answer = _windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)]));

    await receptor.HandleAsync(answer);
    await receptor.HandleAsync(answer);

    var asks = transport.Published.Where(p => p.EnvelopeType?.Contains(nameof(RequestIntegrityManifest)) == true).ToList();
    await Assert.That(asks).Count().IsEqualTo(1)
      .Because("the second window that leaves the stream undecided comes inside the interval, so it asks nothing again");
    var ask = _deserializeRequest(asks[0].Envelope);
    await Assert.That(ask.WholeStreams).IsTrue();
    await Assert.That(ask.StreamIds).IsEquivalentTo([stream]);
    await Assert.That((ask.Level, ask.Windowed, ask.SinceSequence, ask.UntilSequence))
      .IsEqualTo((ManifestLevel.Streams, true, 0L, (long?)null)).Because("the stream's whole history, to the origin's settled head");
    await Assert.That(ask.EventTypes).IsEquivalentTo(["Contracts.TypeX"]);
    await Assert.That(ask.Recheck).IsFalse().Because("its answer is compared as any drill-down page, and a deficit is recorded");
    await Assert.That(asks[0].Destination.Address).IsEqualTo("origin.requests").Because("directed to the origin, as every ask");
  }

  [Test]
  public async Task ManifestReceptor_ABucketUndecidedByHeldEvents_WithoutTheOriginsAddress_AsksNothingAsync() {
    var (coordinator, transport, receptor, stream) = _wholeStreamsFixture(knowsTheOrigin: false);

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])));

    await Assert.That(transport.Published.Where(p => p.EnvelopeType?.Contains(nameof(RequestIntegrityManifest)) == true))
      .IsEmpty().Because("directed or not at all: without the origin's address the next audit asks again");
  }

  [Test]
  public async Task ManifestReceptor_ABucketUndecidedByHeldEvents_WithoutAServiceName_AsksNothingAsync() {
    var coordinator = new AuditCoordinator();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.UnsequencedDigests = [_digest(stream, 0x4, 0x4, 1)];
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { PublishReportEvents = false }, tracker: tracker,
      withInstanceProvider: false);
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])));

    await Assert.That(transport.Published.Where(p => p.EnvelopeType?.Contains(nameof(RequestIntegrityManifest)) == true))
      .IsEmpty().Because("without this service's name there is no one to answer");
  }

  [Test]
  [Arguments(true, true)]     // named streams' whole history: not capped
  [Arguments(false, true)]    // a named-stream ask of a window: capped, as before
  [Arguments(true, false)]    // whole streams naming no stream: the type's window, paged and capped
  public async Task RequestReceptor_AWholeStreamsAsk_IsNotShortenedByTheWindowCap_OnlyForNamedStreamsAsync(
      bool wholeStreams, bool named) {
    var stream = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      ForStreamsResult = new WindowedDigestResult { Digests = [_digest(stream, 1, 2, 3)], ComputedThrough = 9_000 },
      WindowedStreamResult = new WindowedDigestResult { Digests = [_digest(stream, 1, 2, 3)], ComputedThrough = 1_400 },
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxAuditWindowSequences = 1_000 });
    var receptor = new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(_windowedAsk(since: 400, level: ManifestLevel.Streams) with {
      WholeStreams = wholeStreams,
      StreamIds = named ? [stream] : [],
    });

    var answer = _deserializeManifest(transport.Published.Single().Envelope);
    if (wholeStreams && named) {
      await Assert.That(coordinator.ForStreamsAsks.Single().Until).IsEqualTo(long.MaxValue)
        .Because("a fold of named streams costs their events, not the window's width, so the cap does not apply");
      await Assert.That((answer.ComputedThrough, answer.WindowCapped)).IsEqualTo(((long?)9_000L, false))
        .Because("the answer reaches the origin's settled head, uncapped");
    } else if (named) {
      await Assert.That(coordinator.ForStreamsAsks.Single().Until).IsEqualTo(1_400L).Because("a window is capped, as before");
    } else {
      await Assert.That(coordinator.WindowedUntilSeen).IsEqualTo(1_400L).Because("naming no stream, the whole window is capped");
    }
  }

  [Test]
  public async Task RequestReceptor_AWholeStreamsTypeLevelAsk_IsStillCappedAsync() {
    var (coordinator, _) = await _answerAsync(
      _windowedAsk(since: 400) with { WholeStreams = true, StreamIds = [TrackedGuid.New().Value] }, computedThrough: 1_400);

    await Assert.That(coordinator.WindowedUntilSeen).IsEqualTo(1_400L)
      .Because("a type-level window folds every stream of its types, which only the cap bounds");
  }

  private static (AuditCoordinator Coordinator, CaptureTransport Transport, IntegrityManifestReceptor Receptor, Guid Stream)
      _wholeStreamsFixture(bool knowsTheOrigin) {
    var coordinator = new AuditCoordinator();
    var stream = TrackedGuid.New().Value;
    // One event placed in the window and one held without the origin's sequence: two held, the origin's two, folds differ.
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.UnsequencedDigests = [_digest(stream, 0x4, 0x4, 1)];
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    if (knowsTheOrigin) {
      tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    }
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { PublishReportEvents = false }, tracker: tracker);
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);
    return (coordinator, transport, receptor, stream);
  }
}
