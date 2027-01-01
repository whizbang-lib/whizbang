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
/// #3044: a type-level audit ask carries the streams of the origin whose start the asker cannot settle alone; the origin
/// answers where it holds each from and how far it cut each, on every chunk; the asker records the answer before it
/// compares anything, and reads an answer without the field (an origin that predates it) as one that cannot answer.
/// </summary>
/// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
public partial class IntegrityManifestReceptorTests {
  // ===== the origin answers =====

  [Test]
  public async Task RequestReceptor_AnAskWithStartQuestions_AnswersEachStream_OnTheAnswerAsync() {
    var (a, b) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var answers = new[] { new StreamStartAnswer(a, 1, null), new StreamStartAnswer(b, 3, 2) };
    var (coordinator, transport) = await _answerWithStartsAsync(_windowedAsk(since: 0) with { StreamStartQuestions = [a, b] }, answers);

    await Assert.That(coordinator.StreamStartAsks.Single()).IsEquivalentTo([a, b]);
    await Assert.That(_deserializeManifest(transport.Published.Single().Envelope).StreamStarts).IsEquivalentTo(answers);
  }

  [Test]
  public async Task RequestReceptor_AnAskWithMoreQuestionsThanTheBound_AnswersTheBoundAsync() {
    var questions = Enumerable.Range(0, RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS + 3).Select(_ => TrackedGuid.New().Value).ToList();
    var (coordinator, _) = await _answerWithStartsAsync(_windowedAsk(since: 0) with { StreamStartQuestions = questions }, []);

    await Assert.That(coordinator.StreamStartAsks.Single().Count).IsEqualTo(RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS)
      .Because("one answer never grows with the questions; the rest are asked again");
  }

  [Test]
  public async Task RequestReceptor_AnAskWithoutQuestions_AnswersNoStartsAsync() {
    var (coordinator, transport) = await _answerWithStartsAsync(_windowedAsk(since: 0) with { StreamStartQuestions = [] }, []);

    await Assert.That(coordinator.StreamStartAsks).IsEmpty();
    await Assert.That(_deserializeManifest(transport.Published.Single().Envelope).StreamStarts).IsNull()
      .Because("nothing was asked, so nothing is answered, as from an origin that predates the field");
  }

  // ===== the asker records the answer =====

  [Test]
  public async Task TypeLevelAnswer_HandsItsStartsToTheStore_UnderTheAskItAnswersAsync() {
    var (coordinator, receptor) = _cutConsumer();
    var request = TrackedGuid.New().Value;
    var starts = new[] { new StreamStartAnswer(TrackedGuid.New().Value, 1, null) };
    coordinator.StreamStartSettlements = [
      new StreamStartSettlement(starts[0].StreamId, StreamStartOutcome.NotTruncated, 0),
      new StreamStartSettlement(TrackedGuid.New().Value, StreamStartOutcome.Truncated, 4),
      new StreamStartSettlement(TrackedGuid.New().Value, StreamStartOutcome.OriginLacksItToo, null),
    ];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [], ManifestLevel.Types)) with { RequestId = request, StreamStarts = starts });

    var (origin, asked, answers) = coordinator.StreamStartSettles.Single();
    await Assert.That((origin, asked)).IsEqualTo((coordinator.OriginId, request));
    await Assert.That(answers).IsEquivalentTo(starts);
  }

  [Test]
  public async Task TypeLevelAnswer_WithoutTheField_IsHandedOnAsOneThatCannotAnswerAsync() {
    var (coordinator, receptor) = _cutConsumer();
    coordinator.StreamStartSettlements = [new StreamStartSettlement(TrackedGuid.New().Value, StreamStartOutcome.OriginCannotAnswer, null)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [], ManifestLevel.Types)) with { RequestId = TrackedGuid.New().Value });

    await Assert.That(coordinator.StreamStartSettles.Single().Answers).IsNull()
      .Because("an origin that predates the question answers without the field; the store leaves the starts open, never guessing");
  }

  [Test]
  public async Task AnswersThatNoAuditAskCarried_SettleNothingAsync() {
    var (coordinator, receptor) = _cutConsumer();
    var types = _windowed(_manifest(coordinator, [], ManifestLevel.Types));

    await receptor.HandleAsync(types);                                                                      // no request id
    await receptor.HandleAsync(types with { RequestId = TrackedGuid.New().Value, Recheck = true });         // a re-check
    await receptor.HandleAsync(types with { RequestId = TrackedGuid.New().Value, PairHalted = true });      // a halted pair
    await receptor.HandleAsync(_windowed(_manifest(coordinator, [])) with { RequestId = TrackedGuid.New().Value }); // a stream page

    await Assert.That(coordinator.StreamStartSettles).IsEmpty()
      .Because("only a type-level audit answer of an admitted pair answers the questions its ask carried");
  }

  private static async Task<(AuditCoordinator Coordinator, CaptureTransport Transport)> _answerWithStartsAsync(
      RequestIntegrityManifest ask, StreamStartAnswer[] answers) {
    var coordinator = new AuditCoordinator {
      StreamStartAnswers = answers,
      WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 1, 2, 3)], ComputedThrough = 900 },
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxAuditWindowSequences = 1_000 });
    var receptor = new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);
    await receptor.HandleAsync(ask);
    return (coordinator, transport);
  }
}
