// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2927: an origin aligns a type-level window over the history it sealed into epochs to its epoch grid, for an asker that
/// reads an aligned answer (<see cref="RequestIntegrityManifest.AlignsToEpochs"/>): a sealed epoch keeps the digest of what
/// a cut later removed, the stored events do not, so a window starting or ending inside an epoch reads short against a
/// consumer that still holds the cut history. The grid here: width 100, sealed through 1,000.
/// </summary>
/// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
public partial class IntegrityManifestReceptorTests {
  private static readonly IntegrityEpochGrid _grid = new(100, 1_000);

  [Test]
  public async Task RequestReceptor_AnAskFromASealOffTheGrid_IsAnsweredFromTheEpochBoundary_ToABoundaryAsync() {
    var (coordinator, transport) = await _answerTypeRichAsync(_windowedAsk(since: 16) with { AlignsToEpochs = true },
      typesPerSequence: 0.1, settledHead: 5_000, maxWindow: 500, grid: _grid);

    var answer = _answers(transport).Single();
    await Assert.That((answer.SinceSequence, answer.ComputedThrough)).IsEqualTo(((long?)0L, (long?)500L))
      .Because("[16, 516) starts and ends inside sealed epochs; [0, 500) folds them whole");
    await Assert.That((answer.EpochWidth, answer.EpochSealedEnd)).IsEqualTo(((long?)100L, (long?)1_000L));
    await Assert.That(answer.WindowCapped).IsTrue().Because("the cap still shortened it, at the boundary");
    await Assert.That(coordinator.WindowedTypeSincesSeen).IsEquivalentTo([0L]);
  }

  [Test]
  public async Task RequestReceptor_AnAskThatDoesNotReadAlignedAnswers_IsAnsweredOverTheExactWindowAsync() {
    var (_, transport) = await _answerTypeRichAsync(_windowedAsk(since: 16), typesPerSequence: 0.1, settledHead: 5_000,
      maxWindow: 500, grid: _grid);

    var answer = _answers(transport).Single();
    await Assert.That((answer.SinceSequence, answer.ComputedThrough)).IsEqualTo(((long?)16L, (long?)516L))
      .Because("an asker on an earlier release reads the window it asked for, so it is answered as before");
    await Assert.That(answer.EpochWidth).IsNull();
  }

  [Test]
  public async Task RequestReceptor_AHintedWidthInsideTheGrid_EndsOnABoundaryAsync() {
    var (_, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 16) with { AlignsToEpochs = true, WindowWidthHint = 250 },
      typesPerSequence: 0.1, settledHead: 5_000, maxWindow: 500, grid: _grid);

    var answer = _answers(transport).Single();
    await Assert.That((answer.SinceSequence, answer.ComputedThrough)).IsEqualTo(((long?)0L, (long?)200L))
      .Because("the hinted end 250 lies inside an epoch; the boundary below it is past the start");
    await Assert.That(answer.Shortened).IsTrue();
  }

  [Test]
  public async Task RequestReceptor_AWindowTooRichForOneChunk_ShortensOnlyToEpochBoundaries_AndNoFurtherThanOneAsync() {
    // 4 types per position: [0, 100) alone is 400 digests, one chunk; [0, 200) is 800, two.
    var (coordinator, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0) with { AlignsToEpochs = true },
      typesPerSequence: 4, settledHead: 5_000, maxWindow: 200, grid: _grid);

    var answer = _answers(transport).Single();
    await Assert.That(answer.ComputedThrough).IsEqualTo(100L).Because("halved to the boundary at 100, one sealed epoch");
    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)200L, 100L]);
  }

  [Test]
  public async Task RequestReceptor_ASingleEpochTooRichForOneChunk_IsNotShortenedInsideTheEpochAsync() {
    // [0, 100) holds 800 digests; no boundary lies inside it, so it is answered whole (in two chunks), as a one-position
    // window always was.
    var (coordinator, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0, until: 100) with { AlignsToEpochs = true },
      typesPerSequence: 8, settledHead: 5_000, maxWindow: 500, grid: _grid);

    await Assert.That(_answers(transport)).Count().IsEqualTo(2);
    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)100L]);
  }

  [Test]
  public async Task ManifestReceptor_AnAlignedWindowThatDoesNotMatch_InsideOneSealedEpoch_IsNotNarrowedAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 16, local: [_short4]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 0, through: 100)
      with { EpochWidth = 100, EpochSealedEnd = 1_000 });

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(_narrowingAsks(transport)).IsEmpty()
      .Because("the origin answers no window narrower than its sealed epoch [0, 100): asking again would ask the same");
    var (_, reason, from, until, _) = coordinator.SealStops.Single();
    await Assert.That((reason, from, until)).IsEqualTo((IntegritySealStops.SEALED_EPOCH, 16L, 100L))
      .Because("#3164: the seal stays at the epoch, and the health report says so until it matches");
  }

  [Test]
  public async Task ManifestReceptor_AnAlignedWindowThatDoesNotMatch_AcrossEpochs_IsNarrowedAsBeforeAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 16, local: [_short4]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 0, through: 500)
      with { EpochWidth = 100, EpochSealedEnd = 1_000 });

    var ask = _narrowingAsks(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence)).IsEqualTo((16L, (long?)258L))
      .Because("the range [16, 500) spans epochs; its first half is asked for, and the origin aligns it");
    await Assert.That(ask.AlignsToEpochs).IsTrue();
  }
}
