// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2816: the answering side records, as a consumer's seal on it, only a seal the consumer holds. A walk that goes on past
/// a window that did not verify asks the next window from where that one stopped, so a window's start is not a seal: a
/// consumer whose seal is 0 and whose walk reached its fifth window was recorded as sealed through that window's start.
/// The ask now carries the consumer's seal; an older consumer's ask, which does not, is recorded only from the first
/// window of an audit, which starts at the seal.
/// </summary>
/// <docs>resilience/stream-integrity#a-consumer-reports-the-seal-it-holds</docs>
public partial class IntegrityManifestReceptorTests {
  [Test]
  public async Task RequestReceptor_AWalksFifthWindow_RecordsTheSealTheConsumerHolds_NotTheWindowsStartAsync() {
    var (coordinator, _) = await _answerAsync(
      _windowedAsk(since: 2_000_000) with { WindowNumber = 5, ConsumerSealedThrough = 0 }, computedThrough: 2_001_000);

    await Assert.That(coordinator.ConsumerSealsRecorded).IsEquivalentTo([("auditor-svc", 0L)])
      .Because("the consumer has verified nothing of this origin; a cut waiting on it must not pass 0");
  }

  [Test]
  [Arguments(0)]
  [Arguments(1)]
  public async Task RequestReceptor_AnOlderConsumersFirstWindow_RecordsItsStart_WhichIsTheSealAsync(int windowNumber) {
    var (coordinator, _) = await _answerAsync(_windowedAsk(since: 300) with { WindowNumber = windowNumber }, computedThrough: 1_300);

    await Assert.That(coordinator.ConsumerSealsRecorded).IsEquivalentTo([("auditor-svc", 300L)])
      .Because("an audit's first window starts at the seal, so its start is the seal an older consumer holds");
  }

  [Test]
  public async Task RequestReceptor_AnOlderConsumersContinuationWindow_RecordsNothingAsync() {
    var (coordinator, _) = await _answerAsync(_windowedAsk(since: 2_000_000) with { WindowNumber = 5 }, computedThrough: 2_001_000);

    await Assert.That(coordinator.ConsumerSealsRecorded).IsEmpty()
      .Because("a continuation window starts where the last one stopped, verified or not: it says nothing of the seal");
  }

  [Test]
  public async Task RequestReceptor_ARecheckOrAStreamLevelAsk_RecordsNothingAsync() {
    var (recheck, _) = await _answerAsync(_windowedAsk(since: 300) with { Recheck = true, ConsumerSealedThrough = 300 }, computedThrough: 1_300);
    var (drill, _) = await _answerAsync(
      _windowedAsk(since: 300, until: 1_300, ManifestLevel.Streams) with { ConsumerSealedThrough = 300 }, computedThrough: 1_300);

    await Assert.That(recheck.ConsumerSealsRecorded).IsEmpty();
    await Assert.That(drill.ConsumerSealsRecorded).IsEmpty().Because("only the type-level audit reports a seal");
  }

  [Test]
  public async Task ManifestReceptor_AWalkThatGoesOnPastAnUnverifiedWindow_ReportsTheSealItHolds_NotWhereItStandsAsync() {
    // The seal is 0; window 4 of the walk, [1,500,000, 2,000,000), does not match. The walk asks window 5 from where it
    // stopped, and reports the seal it holds: 0.
    var (coordinator, transport, receptor) = _consumer(seal: 0, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 99, 98, 4)], ComputedThrough = 2_000_000 };

    await receptor.HandleAsync(_cappedAnswer(
      coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 4, since: 1_500_000, through: 2_000_000));

    var next = _requests(transport).Single(r => r.Level == ManifestLevel.Types);
    await Assert.That((next.SinceSequence, next.WindowNumber)).IsEqualTo((2_000_000L, 5));
    await Assert.That(next.ConsumerSealedThrough).IsEqualTo(0L)
      .Because("the walk goes on to compare the history behind an unverified window, which it has not sealed");
  }
}
