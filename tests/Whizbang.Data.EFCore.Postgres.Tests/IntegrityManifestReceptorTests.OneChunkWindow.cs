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

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2813: a type-level audit window seals only from an answer that arrives whole, in one chunk, because chunks carry no
/// assembly protocol (a lost, skipped or reordered chunk must never let a partial set seal). An origin with many event
/// types answered its windows in several chunks, so a consumer whose seal fell to 0 never sealed again and never walked
/// past the first window. The origin now shortens a type-level window until its answer fits one chunk, says the window
/// was capped, and the consumer seals it and walks on from its end.
/// </summary>
/// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
public partial class IntegrityManifestReceptorTests {
  /// <summary>One type digest per event type: as many as <paramref name="count"/>, each holding one event.</summary>
  private static List<StreamDigest> _manyTypes(int count, string prefix = "Contracts.Type") =>
    [.. Enumerable.Range(0, count).Select(i => _typeDigest($"{prefix}{i}", i + 1, i + 2, 1))];

  /// <summary>
  /// An origin whose history spreads <paramref name="typesPerSequence"/> distinct types per position evenly from 0, so a
  /// window of n positions answers about n times that many type digests, up to its settled head.
  /// </summary>
  private static async Task<(AuditCoordinator Coordinator, CaptureTransport Transport)> _answerTypeRichAsync(
      RequestIntegrityManifest ask, double typesPerSequence, long settledHead, int maxWindow = 1_000,
      Func<long, long?, WindowedDigestResult?>? fold = null, Whizbang.Core.Routing.RoutingOptions? routing = null,
      IntegrityEpochGrid? grid = null) {
    var coordinator = new AuditCoordinator {
      EpochGrid = grid,
      WindowedTypeFor = fold ?? ((since, until) => {
        var end = Math.Min(until ?? long.MaxValue, settledHead);
        return new WindowedDigestResult { Digests = _manyTypes((int)((end - since) * typesPerSequence)), ComputedThrough = end };
      }),
    };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxAuditWindowSequences = maxWindow }, routing: routing);
    await new IntegrityManifestRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance).HandleAsync(ask);
    return (coordinator, transport);
  }

  private static List<IntegrityManifest> _answers(CaptureTransport transport) =>
    [.. transport.Published.Select(p => _deserializeManifest(p.Envelope))];

  [Test]
  public async Task RequestReceptor_ATypeLevelWindowThatWouldTakeTwoChunks_IsShortenedToOne_AndSaysItWasCappedAsync() {
    // 713 type digests over the capped window [0, 1000): two chunks of at most 500. Half the window holds 356.
    var (coordinator, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0), typesPerSequence: 0.713, settledHead: 5_000);

    var answer = _answers(transport).Single();
    await Assert.That(answer.ChunkCount).IsEqualTo(1).Because("only a whole answer can seal a window");
    await Assert.That(answer.Digests).Count().IsEqualTo(356);
    await Assert.That((answer.SinceSequence, answer.ComputedThrough)).IsEqualTo(((long?)0L, (long?)500L));
    await Assert.That(answer.WindowCapped).IsTrue()
      .Because("more settled history follows the shortened window, so the consumer walks on from its end");
    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)1_000L, 500L]);
  }

  [Test]
  public async Task RequestReceptor_AWindowFarTooRichForOneChunk_IsHalvedUntilItFitsAsync() {
    var (coordinator, transport) = await _answerTypeRichAsync(_windowedAsk(since: 2_000), typesPerSequence: 2, settledHead: 9_000);

    var answer = _answers(transport).Single();
    await Assert.That(answer.Digests).Count().IsEqualTo(500).Because("an answer of exactly one chunk's size fits");
    await Assert.That(answer.ComputedThrough).IsEqualTo(2_250L);
    await Assert.That(coordinator.WindowedTypeUntilsSeen).IsEquivalentTo([(long?)3_000L, 2_500L, 2_250L]);
  }

  [Test]
  public async Task RequestReceptor_AWindowThatReachedTheSettledHead_IsShortenedToo_AndThenSaysItWasCappedAsync() {
    // The window stopped at the settled head (800), not the cap, so it was not capped; shortened, history follows it.
    var (_, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0), typesPerSequence: 0.75, settledHead: 800);

    var answer = _answers(transport).Single();
    await Assert.That((answer.ComputedThrough, answer.WindowCapped, answer.ChunkCount)).IsEqualTo(((long?)400L, true, 1));
  }

  [Test]
  public async Task RequestReceptor_AWindowThatFitsOneChunk_IsAnsweredAsAskedAsync() {
    var (coordinator, transport) = await _answerTypeRichAsync(_windowedAsk(since: 0), typesPerSequence: 0.5, settledHead: 800);

    var answer = _answers(transport).Single();
    await Assert.That((answer.ComputedThrough, answer.WindowCapped)).IsEqualTo(((long?)800L, false));
    await Assert.That(coordinator.WindowedTypeUntilsSeen).Count().IsEqualTo(1).Because("nothing is folded twice");
  }

  [Test]
  public async Task RequestReceptor_OnlyTheTypesTheOriginOwnsCount_TowardsOneChunkAsync() {
    // 700 type digests, of which 400 are of types the origin owns: one chunk once the others are left out.
    var (coordinator, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0), typesPerSequence: 0, settledHead: 1_000,
      fold: (since, until) => new WindowedDigestResult {
        Digests = [.. _manyTypes(400, "App.Contracts.Orders.Type"), .. _manyTypes(300, "App.Contracts.Billing.Type")],
        ComputedThrough = until!.Value,
      },
      routing: new Whizbang.Core.Routing.RoutingOptions().OwnDomains("App.Contracts.Orders"));

    var answer = _answers(transport).Single();
    await Assert.That((answer.ComputedThrough, answer.Digests.Count)).IsEqualTo(((long?)1_000L, 400));
    await Assert.That(coordinator.WindowedTypeUntilsSeen).Count().IsEqualTo(1);
  }

  [Test]
  public async Task RequestReceptor_AnEngineThatCannotFoldTheShorterWindow_AnswersTheWindowItHadAsync() {
    // The shortened fold is refused: the whole answer still goes out, in its chunks. It cannot seal, as before, but every
    // bucket in it is still compared and repaired.
    var (_, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0), typesPerSequence: 0, settledHead: 1_000,
      fold: (since, until) => until == 1_000 ? new WindowedDigestResult { Digests = _manyTypes(713), ComputedThrough = 1_000 } : null);

    var answers = _answers(transport);
    await Assert.That(answers).Count().IsEqualTo(2);
    await Assert.That(answers.All(a => a.ChunkCount == 2 && a.ComputedThrough == 1_000 && a.WindowCapped)).IsTrue();
  }

  [Test]
  public async Task RequestReceptor_AShorterWindowWithNothingSettled_KeepsTheWindowItHadAsync() {
    // An engine that answers the shorter window with nothing settled in it cannot shorten the answer: the window it had
    // goes out, in its chunks, rather than an empty window that would claim coverage it does not have.
    var (_, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0), typesPerSequence: 0, settledHead: 1_000,
      fold: (since, until) => until == 1_000
        ? new WindowedDigestResult { Digests = _manyTypes(713), ComputedThrough = 1_000 }
        : new WindowedDigestResult { Digests = [], ComputedThrough = since });

    var answers = _answers(transport);
    await Assert.That(answers.All(a => a.ChunkCount == 2 && a.ComputedThrough == 1_000)).IsTrue();
  }

  [Test]
  public async Task RequestReceptor_AOnePositionWindowCannotBeShortened_AndGoesOutInItsChunksAsync() {
    var (coordinator, transport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0), typesPerSequence: 0, settledHead: 1,
      fold: (since, until) => new WindowedDigestResult { Digests = _manyTypes(600), ComputedThrough = 1 });

    await Assert.That(_answers(transport)).Count().IsEqualTo(2);
    await Assert.That(coordinator.WindowedTypeUntilsSeen).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AnOriginWithManyTypes_AndAConsumerAtSealZero_SealsTheShortenedWindow_AndWalksOnAsync() {
    // The scenario #2813 was found in: the origin refolded its history from 0, so the consumer's seal fell to 0, and every
    // answer for the first window took two chunks. Now the answer takes one, matches, seals and walks on.
    var (_, originTransport) = await _answerTypeRichAsync(
      _windowedAsk(since: 0) with { WindowNumber = 1, ConsumerSealedThrough = 0 }, typesPerSequence: 0.713, settledHead: 5_000);
    var answer = _answers(originTransport).Single();
    var (consumer, consumerTransport, receptor) = _consumer(
      seal: 0, local: answer.Digests, consumers: new Whizbang.Testing.Workers.PermissiveReceptorRegistryQuery());
    answer = answer with { OriginServiceId = consumer.OriginId, ManifestStreamId = consumer.OriginId };

    await receptor.HandleAsync(answer);

    await Assert.That(consumer.SealAdvancedTo).IsEqualTo(500L).Because("a whole, matching answer seals its window");
    var next = _requests(consumerTransport).Single();
    await Assert.That((next.SinceSequence, next.WindowNumber)).IsEqualTo((500L, 2));
  }
}
