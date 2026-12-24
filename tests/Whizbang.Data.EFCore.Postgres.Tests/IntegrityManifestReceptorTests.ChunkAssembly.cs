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
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3293: a sealed epoch whose type-level answer holds more digests than one chunk goes out in several chunks, because the
/// origin shortens a window no further than one epoch, and the consumer certified a window only from a one-chunk answer: the
/// seal stopped at that epoch for good, with no reason recorded. Each chunk of such an answer now names the answer, its place
/// in it and the count; the consumer records every chunk that matched and certifies the window once all of that one answer's
/// chunks matched (chunk assembly keyed by the answer, chosen over a split by type subsets: simpler, and safe under a rolling
/// deploy because either side on an earlier release falls back to one-chunk certification). A window that still cannot be
/// certified records its own seal stop.
/// </summary>
/// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
public partial class IntegrityManifestReceptorTests {
  private const string ASSEMBLED_TYPE = "Contracts.TypeX";

  /// <summary>One type digest per tenant: <paramref name="count"/> buckets of the consumed type.</summary>
  private static List<StreamDigest> _tenantBuckets(int count) =>
    [.. Enumerable.Range(0, count).Select(i => _typeDigest(ASSEMBLED_TYPE, i + 10, i + 20, 1) with { TenantScope = $"tenant-{i}" })];

  /// <summary>The answer an origin on this release sends for one window: its digests in <paramref name="chunks"/> chunks,
  /// each naming the answer, its place and the whole answer's digest count.</summary>
  private static List<IntegrityManifest> _chunkedAnswer(
      AuditCoordinator coordinator, List<StreamDigest> digests, int chunks, long since = 0, long through = 100, Guid? answerId = null) {
    var id = answerId ?? TrackedGuid.New();
    var per = (digests.Count + chunks - 1) / chunks;
    return [.. Enumerable.Range(0, chunks).Select(i =>
      _cappedAnswer(coordinator, [.. digests.Skip(i * per).Take(per)], windowNumber: 1, since: since, through: through, chunks: chunks)
        with { AnswerId = id, ChunkIndex = i, AnswerDigestCount = digests.Count })];
  }

  [Test]
  public async Task ManifestReceptor_AnAnswerInSeveralChunks_WhoseEveryChunkMatched_IsCertifiedOnce_FromItsLastChunk_AndWalksOnAsync() {
    var digests = _tenantBuckets(7);
    var (coordinator, transport, receptor) = _consumer(seal: 0, local: digests);
    var chunks = _chunkedAnswer(coordinator, digests, chunks: 3);

    await receptor.HandleAsync(chunks[2]);
    await receptor.HandleAsync(chunks[0]);
    await Assert.That(coordinator.SealAdvancedTo).IsNull().Because("two of three chunks are not the whole answer");
    await Assert.That(_requests(transport).Where(r => r.Level == ManifestLevel.Types)).IsEmpty()
      .Because("the walk goes on once per answer, from the chunk that completes it");
    await receptor.HandleAsync(chunks[1]);

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(100L)
      .Because("every chunk of the one answer matched, in whatever order they came: the epoch is certified");
    await Assert.That(coordinator.AnswerChunks.Select(c => c.Index)).IsEquivalentTo([2, 0, 1]);
    var next = _requests(transport).Single(r => r.Level == ManifestLevel.Types);
    await Assert.That((next.SinceSequence, next.WindowNumber)).IsEqualTo((100L, 2))
      .Because("the walk goes on past the certified epoch in the same audit");
    await Assert.That(coordinator.SealStops).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_AChunkThatDoesNotMatch_KeepsTheEpochUncertified_ThoughEveryOtherChunkMatchedAsync() {
    var digests = _tenantBuckets(6);
    List<StreamDigest> local = [.. digests.Take(5), digests[5] with { EventCount = 0, DigestLo = 1, DigestHi = 1 }];
    var (coordinator, _, receptor) = _consumer(seal: 0, local: local);

    foreach (var chunk in _chunkedAnswer(coordinator, digests, chunks: 2)) {
      await receptor.HandleAsync(chunk);
    }

    await Assert.That(coordinator.SealAdvancedTo).IsNull()
      .Because("a genuinely mismatching chunk is never recorded as matched, so its answer never completes");
    await Assert.That(coordinator.AnswerChunks.Select(c => c.Index)).IsEquivalentTo([0]);
  }

  [Test]
  public async Task ManifestReceptor_AChunkComparedTwice_DoesNotStandInForAMissingOneAsync() {
    var digests = _tenantBuckets(6);
    var (coordinator, _, receptor) = _consumer(seal: 0, local: digests);
    var chunks = _chunkedAnswer(coordinator, digests, chunks: 2);

    await receptor.HandleAsync(chunks[0]);
    await receptor.HandleAsync(chunks[0]);

    await Assert.That(coordinator.SealAdvancedTo).IsNull().Because("a chunk the transport delivered twice counts once");
  }

  [Test]
  public async Task ManifestReceptor_ChunksOfTwoAnswersForOneWindow_NeverCompleteEachOther_AndTheLaterOneStopsTheSealAsync() {
    // The first answer's second chunk was never compared here (declined at the compare gate, or compared by an instance on
    // an earlier release, which records nothing): the next audit's answer finds it incomplete.
    var digests = _tenantBuckets(6);
    var (coordinator, _, receptor) = _consumer(seal: 0, local: digests);
    var first = _chunkedAnswer(coordinator, digests, chunks: 2);
    var second = _chunkedAnswer(coordinator, digests, chunks: 2);

    await receptor.HandleAsync(first[0]);
    await Assert.That(coordinator.SealStops).IsEmpty().Because("an answer still coming in is not yet a stop");
    await receptor.HandleAsync(second[1]);

    await Assert.That(coordinator.SealAdvancedTo).IsNull()
      .Because("chunks of two answers may hold different folds; each answer is assembled on its own");
    var (_, reason, from, until, _) = coordinator.SealStops.Single();
    await Assert.That((reason, from, until)).IsEqualTo((IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK, 0L, 100L))
      .Because("an earlier answer for the epoch was never certified, so the stop names the epoch and why");
  }

  [Test]
  public async Task ManifestReceptor_AnAnswerFromAnOriginThatPredatesAssembly_IsNotCertified_AndStopsTheSealForItsOwnReasonAsync() {
    var digests = _tenantBuckets(6);
    var (coordinator, _, receptor) = _consumer(seal: 0, local: digests);

    foreach (var chunk in _chunkedAnswer(coordinator, digests, chunks: 2)) {
      await receptor.HandleAsync(chunk with { AnswerId = null, ChunkIndex = null, AnswerDigestCount = null });
    }

    await Assert.That(coordinator.SealAdvancedTo).IsNull()
      .Because("mixed versions: chunks that name no answer are certified from one chunk only, as before");
    await Assert.That(coordinator.AnswerChunks).IsEmpty();
    await Assert.That(coordinator.SealStops.Select(s => (s.Reason, s.From, s.Until)).Distinct())
      .IsEquivalentTo([(IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK, 0L, 100L)])
      .Because("where nothing was recorded before, the stop now says the epoch's answer is over one chunk");
  }

  [Test]
  public async Task ManifestReceptor_AChunkPlacedOutsideItsCountOrNowhere_IsNotAssembled_AndStopsTheSealAsync() {
    var digests = _tenantBuckets(6);
    var (coordinator, _, receptor) = _consumer(seal: 0, local: digests);
    var chunks = _chunkedAnswer(coordinator, digests, chunks: 2);

    await receptor.HandleAsync(chunks[0] with { ChunkIndex = 2 });
    await receptor.HandleAsync(chunks[1] with { ChunkIndex = -1 });
    await receptor.HandleAsync(chunks[1] with { ChunkIndex = null });

    await Assert.That(coordinator.AnswerChunks).IsEmpty().Because("a place outside the answer's count names no chunk of it");
    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(coordinator.SealStops.Select(s => s.Reason).Distinct()).IsEquivalentTo([IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK]);
  }

  [Test]
  public async Task ManifestReceptor_AnUncertifiableAnswerAboveTheSeal_RecordsNoStopAsync() {
    // The window starts above the seal: whatever stops the seal lies below it, and this window is not it.
    var digests = _tenantBuckets(6);
    var (coordinator, _, receptor) = _consumer(seal: 0, local: digests);

    foreach (var chunk in _chunkedAnswer(coordinator, digests, chunks: 2, since: 100, through: 200)) {
      await receptor.HandleAsync(chunk with { AnswerId = null, ChunkIndex = null });
    }

    await Assert.That(coordinator.SealStops).IsEmpty();
    await Assert.That(coordinator.KeptRanges).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_AnUncertifiableAnswerWhollyBelowTheSeal_RecordsNoStopAsync() {
    // A window the seal already passed (sealed history compared again): nothing in it stops the seal.
    var digests = _tenantBuckets(6);
    var (coordinator, _, receptor) = _consumer(seal: 100, local: digests);

    foreach (var chunk in _chunkedAnswer(coordinator, digests, chunks: 2, since: 0, through: 100)) {
      await receptor.HandleAsync(chunk with { AnswerId = null, ChunkIndex = null });
    }

    await Assert.That(coordinator.SealStops).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_AnAssembledAnswerAboveTheSeal_IsKeptBesideTheSealAsync() {
    var digests = _tenantBuckets(6);
    var (coordinator, _, receptor) = _consumer(seal: 0, local: digests);

    foreach (var chunk in _chunkedAnswer(coordinator, digests, chunks: 2, since: 100, through: 200)) {
      await receptor.HandleAsync(chunk with { OriginGeneration = 7 });
    }

    await Assert.That(coordinator.SealAdvancedTo).IsNull().Because("a window above the seal never seals the history beneath it");
    await Assert.That(coordinator.KeptRanges).IsEquivalentTo([(7L, 100L, 200L)])
      .Because("an assembled answer verified its window as a one-chunk answer does, so it is kept beside the seal (#3051)");
  }

  [Test]
  public async Task ManifestReceptor_AWindowUnderTheBound_InOneChunk_SealsAsBefore_AndRecordsNoChunkAsync() {
    var digests = _tenantBuckets(3);
    var (coordinator, _, receptor) = _consumer(seal: 0, local: digests);

    await receptor.HandleAsync(_cappedAnswer(coordinator, digests, windowNumber: 1, since: 0, through: 100));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(100L).Because("control: a one-chunk answer seals on its own, as before");
    await Assert.That(coordinator.AnswerChunks).IsEmpty();
  }

  [Test]
  public async Task RequestReceptor_ASingleEpochTooRichForOneChunk_NamesItsAnswer_AndEachChunksPlaceInItAsync() {
    var (_, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0, until: 100) with { AlignsToEpochs = true },
      typesPerSequence: 8, settledHead: 5_000, maxWindow: 500, grid: new IntegrityEpochGrid(100, 1_000));

    var answers = _answers(transport);
    await Assert.That(answers).Count().IsEqualTo(2);
    await Assert.That(answers.Select(a => a.AnswerId).Distinct().Single().HasValue).IsTrue()
      .Because("every chunk of the one answer names it");
    await Assert.That(answers.Select(a => a.ChunkIndex)).IsEquivalentTo([(int?)0, 1]);
    await Assert.That(answers.All(a => a.AnswerDigestCount == 800 && a.ChunkCount == 2)).IsTrue()
      .Because("each chunk says how many digests the whole answer holds, so a stop can say how far over one chunk it is");
  }

  [Test]
  public async Task RequestReceptor_TheSameAskAnsweredTwice_NamesTwoAnswersAsync() {
    var ask = _windowedAsk(since: 0, until: 100) with { AlignsToEpochs = true };
    var grid = new IntegrityEpochGrid(100, 1_000);
    var (_, first) = await _answerTypeRichAsync(ask, typesPerSequence: 8, settledHead: 5_000, maxWindow: 500, grid: grid);
    var (_, second) = await _answerTypeRichAsync(ask, typesPerSequence: 8, settledHead: 5_000, maxWindow: 500, grid: grid);

    var ids = _answers(first).Concat(_answers(second)).Select(a => a.AnswerId).Distinct().ToList();
    await Assert.That(ids).Count().IsEqualTo(2)
      .Because("an id per answer, not per request: an ask the inbox delivered twice is answered twice, maybe from two folds");
    await Assert.That(ids.All(id => id is not null)).IsTrue();
  }

  [Test]
  public async Task RequestReceptor_AnAnswerInOneChunk_NamesNoAnswerAsync() {
    var (_, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0), typesPerSequence: 0.5, settledHead: 800);

    var answer = _answers(transport).Single();
    await Assert.That((answer.AnswerId, answer.ChunkIndex, answer.AnswerDigestCount)).IsEqualTo(((Guid?)null, (int?)null, (int?)null))
      .Because("a one-chunk answer is certified on its own; it has nothing to assemble");
  }

  [Test]
  public async Task RequestReceptor_AStreamLevelPageInSeveralChunks_NamesNoAnswerAsync() {
    var coordinator = new AuditCoordinator {
      WindowedStreamResult = new WindowedDigestResult {
        Digests = [.. Enumerable.Range(0, 3).Select(_ => _digest(TrackedGuid.New().Value, 1, 2, 1))],
        ComputedThrough = 100,
      },
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxDigestsPerManifest = 1 });
    await new IntegrityManifestRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance)
      .HandleAsync(_windowedAsk(since: 0, level: ManifestLevel.Streams));

    var answers = _answers(transport);
    await Assert.That(answers).Count().IsEqualTo(3);
    await Assert.That(answers.All(a => a.AnswerId is null && a.ChunkIndex is null)).IsTrue()
      .Because("only a windowed type-level answer certifies a window; a stream-level page is followed by its cursor");
  }
}
