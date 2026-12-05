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
/// #2815: a ledger row's window can be far wider than the slice an origin answers at once (its audit window cap), and the
/// idle re-check asked over the row's whole window, got the first slice back, and never looked further. A deficit whose
/// repair had landed past the first slice therefore stayed open for good. A re-check answer now proves only its slice:
/// a row proven there whose window runs past the slice moves its window on to the rest, so the next re-check asks for
/// what is left and the row is walked to its end; a row proven over its whole window is healed. A stream the page did
/// not name, inside the stream bounds the answer states, holds nothing at the origin in the slice.
/// </summary>
/// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
public partial class IntegrityManifestReceptorTests {
  private static IntegrityManifest _recheckSlice(AuditCoordinator coordinator, System.Collections.Generic.List<StreamDigest> digests,
      long since = 0, long through = 500_000, bool capped = true, Guid? pageAfter = null) =>
    _manifest(coordinator, digests) with {
      Recheck = true,
      SinceSequence = since,
      ComputedThrough = through,
      ChunkCount = 1,
      WindowCapped = capped,
      RequestedEventTypes = ["Contracts.TypeX"],
      PageAfterStreamId = pageAfter,
    };

  [Test]
  public async Task Recheck_ASliceOfAWideRow_ProvesTheSlice_InsteadOfHealingTheRowAsync() {
    // The row's window is [0, 4,272,641); the origin answered its first 500,000 positions. The stream matched there, which
    // says nothing of the deficit beyond: the slice is proven, and the row is not healed by it.
    var (coordinator, _, ledger, receptor, cleared) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], Advanced: 1);

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)], pageAfter: Guid.Empty));

    var proof = coordinator.RecheckProofs.Single();
    await Assert.That((proof.OriginServiceId, proof.Since, proof.Through)).IsEqualTo((coordinator.OriginId, 0L, 500_000L));
    await Assert.That(proof.Matched).IsEquivalentTo([new IntegrityRepairLedger.DivergenceKey(coordinator.OriginId, "tenant-a", "Contracts.TypeX", stream)]);
    await Assert.That(proof.UnnamedTypes).IsEquivalentTo(["Contracts.TypeX"]);
    await Assert.That((proof.PageAfterStreamId, proof.PageThroughStreamId)).IsEqualTo(((Guid?)Guid.Empty, (Guid?)null));
    await Assert.That(proof.PresentStreams).IsEquivalentTo([stream]);
    await Assert.That(ledger.Count).IsEqualTo(1).Because("the store decides from the row's window; nothing is healed beside it");
    await Assert.That(coordinator.AbsentHeals).IsEmpty().Because("the page's bounds judge the streams it did not name");
    await Assert.That(cleared()).IsEqualTo(0L);
  }

  [Test]
  public async Task Recheck_ARowProvenOverItsWholeWindow_IsCountedAsClearedAsync() {
    var (coordinator, _, _, receptor, cleared) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([4.0, 9.0], Advanced: 0);

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)], capped: false, pageAfter: Guid.Empty));

    await Assert.That(cleared()).IsEqualTo(2L).Because("the rows the store forgot are the re-check's heals");
  }

  [Test]
  public async Task Recheck_AnEmptyPageWithItsBounds_ProvesTheStreamsItDidNotName_AndFollowsItsCursorAsync() {
    // The deficit's stream has no event in this slice at the origin: the page names nothing of it.
    var (coordinator, transport, _, receptor, cleared) = _recheckFixture();
    var cursor = TrackedGuid.New().Value;
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([2.0], Advanced: 3);

    await receptor.HandleAsync(_recheckSlice(coordinator, [], pageAfter: Guid.Empty) with { ResumeAfterStreamId = cursor });

    var proof = coordinator.RecheckProofs.Single();
    await Assert.That(proof.Matched).IsEmpty();
    await Assert.That((proof.PageAfterStreamId, proof.PageThroughStreamId)).IsEqualTo(((Guid?)Guid.Empty, (Guid?)cursor));
    await Assert.That(proof.PresentStreams).IsEmpty();
    await Assert.That(cleared()).IsEqualTo(1L);
    var next = _requests(transport).Single();
    await Assert.That((next.Recheck, next.ResumeAfterStreamId)).IsEqualTo((true, (Guid?)cursor))
      .Because("the rest of the slice's pages still follow");
  }

  [Test]
  public async Task Recheck_AnEmptyLastPageWithItsBounds_ProvesItAndStopsAsync() {
    var (coordinator, transport, _, receptor, _) = _recheckFixture();
    var after = TrackedGuid.New().Value;
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], 0);

    await receptor.HandleAsync(_recheckSlice(coordinator, [], pageAfter: after));

    await Assert.That(coordinator.RecheckProofs.Single().PageAfterStreamId).IsEqualTo(after);
    await Assert.That(coordinator.AbsentHeals).IsEmpty();
    await Assert.That(transport.Published).IsEmpty();
    await Assert.That(coordinator.ForChunkCalls).IsEqualTo(0).Because("there is nothing to fold");
  }

  [Test]
  public async Task Recheck_AnEmptyBoundedPage_OnAStoreThatCannotProve_HealsAsBeforeAsync() {
    var (coordinator, _, _, receptor, cleared) = _recheckFixture();
    coordinator.AbsentHealAges = [3.0];

    await receptor.HandleAsync(_recheckSlice(coordinator, [], capped: false, pageAfter: Guid.Empty));

    await Assert.That(coordinator.RecheckProofs).Count().IsEqualTo(1);
    await Assert.That(coordinator.AbsentHeals).Count().IsEqualTo(1)
      .Because("a store that cannot prove a slice falls back to the absent-on-both-sides heal");
    await Assert.That(cleared()).IsEqualTo(1L);
  }

  [Test]
  public async Task Recheck_AStoreThatCannotProve_HealsTheMatchedBucketsAsBeforeAsync() {
    var (coordinator, _, ledger, receptor, cleared) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)], pageAfter: Guid.Empty));

    await Assert.That(coordinator.RecheckProofs).Count().IsEqualTo(1);
    await Assert.That(ledger.Count).IsEqualTo(0);
    await Assert.That(cleared()).IsEqualTo(1L);
  }

  [Test]
  public async Task Recheck_AnAnswerWithoutItsPageBounds_ProvesOnlyItsMatchedBucketsAsync() {
    // An origin that predates the bounds: a stream it did not name may lie on another page, so only matches are proven,
    // and a complete answer still heals by absence as before.
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], 0);

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)]));

    var proof = coordinator.RecheckProofs.Single();
    await Assert.That(proof.UnnamedTypes).IsEmpty();
    await Assert.That(proof.Matched).Count().IsEqualTo(1);
    await Assert.That(coordinator.AbsentHeals).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Recheck_OneChunkOfSeveral_ProvesOnlyItsMatchedBucketsAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], 0);

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)], pageAfter: Guid.Empty) with { ChunkCount = 2 });

    await Assert.That(coordinator.RecheckProofs.Single().UnnamedTypes).IsEmpty()
      .Because("a stream missing from one chunk may be in another");
  }

  [Test]
  public async Task Recheck_ASliceWithNothingMatchedAndNoBounds_AsksNoProofAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x9, 0x9, 1)];

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 2)]));

    await Assert.That(coordinator.RecheckProofs).IsEmpty().Because("there is nothing to prove");
  }

  [Test]
  public async Task Recheck_AnUnwindowedAnswer_OrAnAudit_AsksNoProofAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 0x1, 0x1, 1)], recomputed: true) with { Recheck = true, ChunkCount = 1 });
    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)], pageAfter: Guid.Empty) with { Recheck = false });

    await Assert.That(coordinator.RecheckProofs).IsEmpty()
      .Because("a whole-history answer covers its rows whole, and an audit's drill-down heals as it always has");
  }

  [Test]
  public async Task RequestReceptor_AWindowedStreamPage_StatesTheStreamItStartsAfterAsync() {
    var after = TrackedGuid.New().Value;
    var (_, first) = await _answerAsync(_windowedAsk(since: 0, until: 500, ManifestLevel.Streams), computedThrough: 500);
    var (_, later) = await _answerAsync(
      _windowedAsk(since: 0, until: 500, ManifestLevel.Streams) with { ResumeAfterStreamId = after }, computedThrough: 500);
    var (_, types) = await _answerAsync(_windowedAsk(since: 0), computedThrough: 500);

    await Assert.That(_deserializeManifest(first.Published.Single().Envelope).PageAfterStreamId).IsEqualTo(Guid.Empty)
      .Because("a window's first page starts before every stream");
    await Assert.That(_deserializeManifest(later.Published.Single().Envelope).PageAfterStreamId).IsEqualTo(after);
    await Assert.That(_deserializeManifest(types.Published.Single().Envelope).PageAfterStreamId).IsNull()
      .Because("a type-level answer has no stream pages");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Recheck_APageWithBoundsThatNamesNoTypes_JudgesNoUnnamedRowAsync(bool emptyList) {
    // Without the asked types the page cannot say which types its silence is about.
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], 0);

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)], pageAfter: Guid.Empty)
      with { RequestedEventTypes = emptyList ? [] : null });

    await Assert.That(coordinator.RecheckProofs.Single().UnnamedTypes).IsEmpty();
  }

  [Test]
  public async Task Recheck_TypesThisServiceDoesNotCompare_AreNotJudgedByTheirSilenceAsync() {
    var coordinator = new AuditCoordinator { RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], 0) };
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions { PublishReportEvents = false },
      consumers: new ConsumesOnly("Contracts.TypeX"));
    var receptor = new IntegrityManifestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_recheckSlice(coordinator, [], pageAfter: Guid.Empty)
      with { RequestedEventTypes = ["Contracts.TypeX", "Contracts.NotConsumed"] });

    await Assert.That(coordinator.RecheckProofs.Single().UnnamedTypes).IsEquivalentTo(["Contracts.TypeX"]);
  }

  [Test]
  public async Task Recheck_ASliceFromTheStart_WithNoStartStated_ProvesFromZeroAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], 0);

    await receptor.HandleAsync(_recheckSlice(coordinator, [], pageAfter: Guid.Empty) with { SinceSequence = null });

    await Assert.That(coordinator.RecheckProofs.Single().Since).IsEqualTo(0L);
  }

  [Test]
  public async Task Recheck_ABoundedPageWithMorePages_OnAStoreThatCannotProve_HealsItsMatchesButNothingByAbsenceAsync() {
    var (coordinator, _, ledger, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(stream, 0x1, 0x1, 1)], pageAfter: Guid.Empty)
      with { ResumeAfterStreamId = stream });

    await Assert.That(ledger.Count).IsEqualTo(0).Because("the matched bucket heals as before");
    await Assert.That(coordinator.AbsentHeals).IsEmpty().Because("a stream missing from this page may be on the next");
  }

  [Test]
  public async Task Recheck_AnEmptyBoundedPage_WithNoMetricsRegistered_StillProvesItAsync() {
    var coordinator = new AuditCoordinator { RecheckProofOutcome = new IntegrityRecheckWindowOutcome([1.0], 0) };
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions { PublishReportEvents = false });
    var receptor = new IntegrityManifestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_recheckSlice(coordinator, [], pageAfter: Guid.Empty));

    await Assert.That(coordinator.RecheckProofs).Count().IsEqualTo(1).Because("a host without metrics counts nothing, and proves the same");
  }

  // ── #2815 follow-up: a re-check names its rows' streams, so every row is reached in one page ──

  [Test]
  public async Task RequestReceptor_ARecheckNamingItsStreams_IsAnsweredForThoseStreamsAlone_InOnePageAsync() {
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      ForStreamsResult = new WindowedDigestResult { Digests = [_digest(first, 1, 2, 3)], ComputedThrough = 1_400 },
      WindowedStreamResult = new WindowedDigestResult { Digests = [_digest(TrackedGuid.New().Value, 1, 2, 3)], ComputedThrough = 1_400 },
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxAuditWindowSequences = 1_000 });
    var receptor = new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(_windowedAsk(since: 400, until: 5_000, ManifestLevel.Streams) with {
      Recheck = true,
      StreamIds = [first, second],
    });

    await Assert.That((coordinator.ForStreamsAsks.Single().Since, coordinator.ForStreamsAsks.Single().Until))
      .IsEqualTo((400L, (long?)1_400L)).Because("the window is clamped at the origin's cap as every windowed answer is");
    await Assert.That(coordinator.ForStreamsAsks.Single().Streams).IsEquivalentTo([first, second]);
    await Assert.That(coordinator.WindowedSinceSeen).IsNull().Because("the type's paged window is not read at all");
    var answer = _deserializeManifest(transport.Published.Single().Envelope);
    await Assert.That(answer.Digests.Select(d => d.StreamId)).IsEquivalentTo([first]);
    await Assert.That(answer.RequestedStreamIds).IsEquivalentTo([first, second])
      .Because("the asker reads silence about a named stream as nothing held there");
    await Assert.That((answer.ResumeAfterStreamId, answer.PageAfterStreamId, answer.ComputedThrough, answer.WindowCapped))
      .IsEqualTo(((Guid?)null, (Guid?)Guid.Empty, (long?)1_400L, true)).Because("one page, still capped at the origin's window cap");
  }

  [Test]
  public async Task RequestReceptor_ARecheckNamingItsStreams_OnAnEngineThatCannotFoldByStream_IsAnsweredPagedAsync() {
    var coordinator = new AuditCoordinator {
      WindowedStreamResult = new WindowedDigestResult { Digests = [_digest(TrackedGuid.New().Value, 1, 2, 3)], ComputedThrough = 900 },
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport);
    var receptor = new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(_windowedAsk(since: 400, until: 900, ManifestLevel.Streams) with {
      Recheck = true,
      StreamIds = [TrackedGuid.New().Value],
    });

    await Assert.That(coordinator.ForStreamsAsks).Count().IsEqualTo(1);
    var answer = _deserializeManifest(transport.Published.Single().Envelope);
    await Assert.That(answer.RequestedStreamIds).IsNull().Because("the answer covered every stream of the type, paged, as before");
    await Assert.That(coordinator.WindowedSinceSeen).IsEqualTo(400L);
  }

  [Test]
  public async Task RequestReceptor_AnAskNamingStreams_ThatIsNoWindowedStreamLevelAsk_IgnoresThemAsync() {
    var (types, _) = await _answerAsync(_windowedAsk(since: 400) with { StreamIds = [TrackedGuid.New().Value] }, computedThrough: 900);
    var (empty, _) = await _answerAsync(
      _windowedAsk(since: 400, until: 900, ManifestLevel.Streams) with { Recheck = true, StreamIds = [] }, computedThrough: 900);

    await Assert.That(types.ForStreamsAsks).IsEmpty().Because("a type-level answer has no streams to name");
    await Assert.That(empty.ForStreamsAsks).IsEmpty().Because("naming no stream asks for every stream, as before");
  }

  [Test]
  public async Task Recheck_AnAnswerForNamedStreams_JudgesOnlyThoseStreamsByItsSilenceAsync() {
    var (coordinator, _, _, receptor, _) = _recheckFixture();
    var named = TrackedGuid.New().Value;
    var silent = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(named, 0x1, 0x1, 1)];
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], 0);

    await receptor.HandleAsync(_recheckSlice(coordinator, [_digest(named, 0x1, 0x1, 1)], pageAfter: Guid.Empty)
      with { RequestedStreamIds = [named, silent] });

    await Assert.That(coordinator.RecheckProofs.Single().OnlyStreams).IsEquivalentTo([named, silent]);
  }
}
