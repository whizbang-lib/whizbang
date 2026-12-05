// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2813 follow-up: an origin shortens a type-level window until its answer fits one chunk, so a type-rich origin's walk
/// takes many short windows. Counting the walk by windows made a consumer's catch-up depend on how many types the origin
/// has; and each shortened window was folded over the whole cap first, so the fold cost grew with every short window.
/// The walk now counts the positions it covered, against MaxAuditWindowsPerAudit times MaxAuditWindowSequences, and the
/// window after a shortened one hints twice its width, so the origin folds about what it answers.
/// </summary>
/// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
public partial class IntegrityManifestReceptorTests {
  private static readonly StreamIntegrityOptions _walkOptions = new() {
    MaxAuditWindowsPerAudit = 5,
    MaxAuditWindowSequences = 1_000,
    PublishReportEvents = true,
  };

  private static (AuditCoordinator Coordinator, CaptureTransport Transport, IntegrityManifestReceptor Receptor) _walker() =>
    _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)], options: _walkOptions);

  private static IntegrityManifest _shortWindow(AuditCoordinator coordinator, int window, long since, long through,
      long? walked, bool shortened = true) =>
    _cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: window, since: since, through: through)
      with { Shortened = shortened, AuditPositionsWalked = walked };

  [Test]
  public async Task AShortenedWindow_IsFollowedByOneHintedAtTwiceItsWidth_CountingThePositionsWalkedAsync() {
    var (coordinator, transport, receptor) = _walker();

    await receptor.HandleAsync(_shortWindow(coordinator, window: 1, since: 100, through: 350, walked: 0));

    var next = _requests(transport).Single();
    await Assert.That((next.SinceSequence, next.WindowNumber)).IsEqualTo((350L, 2));
    await Assert.That(next.WindowWidthHint).IsEqualTo(500L)
      .Because("the origin then folds about what it can answer, not its whole cap, before shortening again");
    await Assert.That(next.AuditPositionsWalked).IsEqualTo(250L);
  }

  [Test]
  public async Task AWindowThatWasNotShortened_AsksTheNextAtTheCap_WithNoHintAsync() {
    var (coordinator, transport, receptor) = _walker();

    await receptor.HandleAsync(_shortWindow(coordinator, window: 1, since: 100, through: 1_100, walked: 0, shortened: false));

    var next = _requests(transport).Single();
    await Assert.That(next.WindowWidthHint).IsNull();
    await Assert.That(next.AuditPositionsWalked).IsEqualTo(1_000L);
  }

  [Test]
  public async Task ManyShortWindows_DoNotSpendTheBudget_WhilePositionsRemainAsync() {
    // The ninth window, past the five-window budget, has covered 3,250 of the 5,000 positions the budget allows.
    var (coordinator, transport, receptor) = _walker();

    await receptor.HandleAsync(_shortWindow(coordinator, window: 9, since: 3_100, through: 3_350, walked: 3_000));

    await Assert.That(_requests(transport).Single().WindowNumber).IsEqualTo(10)
      .Because("a type-rich origin's short windows must not slow its consumers' catch-up");
  }

  [Test]
  public async Task TheWalkStops_OnceItHasCoveredTheBudgetsPositionsAsync() {
    var (coordinator, transport, receptor) = _walker();

    await receptor.HandleAsync(_shortWindow(coordinator, window: 3, since: 4_850, through: 5_100, walked: 4_750));

    await Assert.That(_requests(transport)).IsEmpty().Because("5,000 positions is all one audit folds; the next audit goes on");
  }

  [Test]
  [Arguments(5, false)]
  [Arguments(2, true)]
  public async Task AnAnswerFromAnOriginThatDoesNotEchoThePositions_CountsWindowsAsBeforeAsync(int window, bool continues) {
    var (coordinator, transport, receptor) = _walker();

    await receptor.HandleAsync(_shortWindow(coordinator, window: window, since: 100, through: 350, walked: null, shortened: false));

    await Assert.That(_requests(transport).Count).IsEqualTo(continues ? 1 : 0);
    if (continues) {
      await Assert.That(_requests(transport).Single().AuditPositionsWalked).IsNull()
        .Because("the positions are unknown once an answer did not carry them");
    }
  }

  // ── the origin's side ──

  [Test]
  public async Task RequestReceptor_AHintedAsk_FoldsOnlyTheHintedWidth_AndSaysItWasShortenedAsync() {
    var (coordinator, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0) with { WindowWidthHint = 300, AuditPositionsWalked = 1_200 }, typesPerSequence: 1, settledHead: 5_000);

    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)300L]);
    var answer = _answers(transport).Single();
    await Assert.That((answer.ComputedThrough, answer.WindowCapped, answer.Shortened, answer.AuditPositionsWalked))
      .IsEqualTo(((long?)300L, true, true, (long?)1_200L));
  }

  [Test]
  public async Task RequestReceptor_AHintPastTheCap_FoldsTheCapAsync() {
    var (coordinator, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0) with { WindowWidthHint = 9_000 }, typesPerSequence: 0.1, settledHead: 5_000);

    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)1_000L]);
    await Assert.That(_answers(transport).Single().Shortened).IsFalse().Because("the cap, not the hint, ended the window");
  }

  [Test]
  public async Task RequestReceptor_AHintedWindowThatReachedTheSettledHead_IsNeitherCappedNorShortenedAsync() {
    var (_, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0) with { WindowWidthHint = 300 }, typesPerSequence: 0.1, settledHead: 200);

    var answer = _answers(transport).Single();
    await Assert.That((answer.ComputedThrough, answer.WindowCapped, answer.Shortened)).IsEqualTo(((long?)200L, false, false));
  }

  [Test]
  public async Task RequestReceptor_AWindowShortenedToFitOneChunk_SaysItWasShortenedAsync() {
    var (_, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0), typesPerSequence: 0.713, settledHead: 5_000);

    await Assert.That(_answers(transport).Single().Shortened).IsTrue();
  }

  [Test]
  public async Task RequestReceptor_AHintNearTheLargestSequence_SaturatesAsync() {
    var (coordinator, _) = await _answerTypeRichAsync(
      _windowedAsk(since: long.MaxValue - 10) with { WindowWidthHint = 300 }, typesPerSequence: 0, settledHead: long.MaxValue,
      fold: (since, until) => new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 1, 2, 3)], ComputedThrough = until ?? long.MaxValue });

    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)long.MaxValue])
      .Because("a hint that would pass the largest sequence asks through the settled head, as the cap does");
  }

  [Test]
  public async Task RequestReceptor_AHintOnAStreamLevelAsk_IsIgnoredAsync() {
    var (coordinator, _) = await _answerAsync(
      _windowedAsk(since: 400, until: 900, ManifestLevel.Streams) with { WindowWidthHint = 10 }, computedThrough: 900);

    await Assert.That(coordinator.WindowedUntilSeen).IsEqualTo(900L).Because("a drill-down keeps the window it inherited");
  }

  [Test]
  public async Task RequestReceptor_AHintThatIsNotPositive_IsIgnoredAsync() {
    var (coordinator, _) = await _answerTypeRichAsync(
      _windowedAsk(since: 0) with { WindowWidthHint = 0 }, typesPerSequence: 0.1, settledHead: 5_000);

    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)1_000L]).Because("an empty hint folds the cap");
  }
}
