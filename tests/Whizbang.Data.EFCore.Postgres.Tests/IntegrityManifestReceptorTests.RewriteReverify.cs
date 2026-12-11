// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3024: the audit that learns of an origin's rewrite starts re-verifying in the same cycle (owner's decision,
/// 2026-12-10). The answer the generation guard skips was asked from the old seal; the walk asks again from the seal the
/// guard lowered, naming the generation it adopted, and charges the skipped window to its budget, so the re-ask is bounded
/// by the same budget every walk is.
/// </summary>
/// <docs>resilience/stream-integrity#the-audit-that-learns-of-a-rewrite-re-verifies-at-once</docs>
public partial class IntegrityManifestReceptorTests {
  private static (AuditCoordinator Coordinator, CaptureTransport Transport, IntegrityManifestReceptor Receptor) _rewritten(long loweredTo) {
    var fixture = _consumer(seal: loweredTo, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)], options: _walkOptions);
    fixture.Coordinator.SealGenerationCoherent = false;
    return fixture;
  }

  private static IntegrityManifest _skippedWindow(AuditCoordinator coordinator, long since, long through, long? walked, int window = 1) =>
    _cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: window, since: since, through: through)
      with { OriginGeneration = 21, RewrittenSinceGeneration = 20, RewrittenFrom = 300, AuditPositionsWalked = walked };

  [Test]
  public async Task AnAuditWindowTheGuardSkips_IsAskedAgainFromTheLoweredSeal_InTheSameDeliveryAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 300);

    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_000, through: 4_250, walked: 0));

    var again = _requests(transport).Single();
    await Assert.That(again.SinceSequence).IsEqualTo(300L)
      .Because("re-verification starts in the audit that learned of the rewrite, not in the next one");
    await Assert.That(again.KnownOriginGeneration).IsEqualTo(21L)
      .Because("the guard adopted the new generation, so the re-ask's answer passes it");
    await Assert.That(again.AuditPositionsWalked).IsEqualTo(250L)
      .Because("the skipped window was folded by the origin, so it counts against the audit's budget");
    await Assert.That(again.WindowNumber).IsEqualTo(2);
    await Assert.That((again.Level, again.Windowed, again.NarrowingUntil)).IsEqualTo((ManifestLevel.Types, true, (long?)null));
  }

  [Test]
  public async Task AnAuditWindowTheGuardSkips_AfterTheBudgetIsSpent_IsNotAskedAgainAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 300);

    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_850, through: 5_100, walked: 4_750, window: 3));

    await Assert.That(_requests(transport)).IsEmpty()
      .Because("the walk's budget bounds every ask an audit makes, the re-verification included; the next audit goes on");
  }

  [Test]
  public async Task AnAnswerOfAnOriginThatEchoesNoWalk_CountsTheSkippedWindowByNumberAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 300);

    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_000, through: 4_250, walked: null, window: 5));

    await Assert.That(_requests(transport)).IsEmpty()
      .Because("an origin that echoes no positions is walked by windows, and the fifth is the last of five");
  }

  [Test]
  public async Task AQuietAnswerTheGuardSkips_IsAskedAgainFromTheLoweredSeal_ChargingNothingAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 0);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [], capped: false, since: 4_000, through: 4_000)
      with { OriginGeneration = 21, NothingSettledAbove = true, AuditPositionsWalked = 0 });

    var again = _requests(transport).Single();
    await Assert.That((again.SinceSequence, again.AuditPositionsWalked)).IsEqualTo((0L, (long?)0L))
      .Because("an answer that folded nothing spends nothing");
  }

  [Test]
  public async Task ANarrowingOrRecheckAnswerTheGuardSkips_IsNotAskedAgainAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 300);

    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_000, through: 4_250, walked: 0) with { NarrowingUntil = 4_250 });
    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_000, through: 4_250, walked: 0) with { Recheck = true });

    await Assert.That(_requests(transport)).IsEmpty()
      .Because("only the audit's own walk re-verifies from the seal; a narrowing or a re-check belongs to a window the walk asks again");
  }

  [Test]
  public async Task AStreamLevelAnswerTheGuardSkips_IsNotAskedAgainAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 300);

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(Whizbang.Core.ValueObjects.TrackedGuid.New().Value, 11, 21, 2)]))
      with { OriginGeneration = 21 });

    await Assert.That(_requests(transport)).IsEmpty().Because("a drill-down is re-asked by the type-level walk that names it");
  }

  [Test]
  public async Task AnUnwindowedTypeAnswerTheGuardSkips_IsNotAskedAgainAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 300);

    await receptor.HandleAsync(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], ManifestLevel.Types)
      with { OriginGeneration = 21 });

    await Assert.That(_requests(transport)).IsEmpty().Because("only a windowed walk goes on from the seal");
  }

  [Test]
  public async Task AWindowedAnswerThatNamesNoStart_ChargesNothing_AndIsAskedAgainAsync() {
    var (coordinator, transport, receptor) = _rewritten(loweredTo: 300);

    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_000, through: 4_250, walked: 0) with { SinceSequence = null });

    await Assert.That(_requests(transport).Single().AuditPositionsWalked).IsEqualTo(0L)
      .Because("a window whose start is not named has no width to charge");
  }

  [Test]
  public async Task AnAuditWindowTheGuardSkips_OnAServiceThatConsumesNothing_IsNotAskedAgainAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 300, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)],
      options: _walkOptions, consumers: new KeepsButListsNoConsumedType());
    coordinator.SealGenerationCoherent = false;

    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_000, through: 4_250, walked: 0));

    await Assert.That(_requests(transport)).IsEmpty()
      .Because("an ask for no type is answered quiet and would seal what it never compared; the audit asks nothing then "
        + "either, so there is no walk to go on with");
  }

  [Test]
  public async Task AnAuditWindowTheGuardSkips_OnAServiceThatOnlyAbsorbs_IsAskedAgainAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 300, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)],
      routing: new Whizbang.Core.Routing.RoutingOptions().AbsorbNamespaces("Contracts"), options: _walkOptions,
      consumers: new KeepsButListsNoConsumedType());
    coordinator.SealGenerationCoherent = false;

    await receptor.HandleAsync(_skippedWindow(coordinator, since: 4_000, through: 4_250, walked: 0));

    await Assert.That(_requests(transport).Single().EventNamespaces).IsEquivalentTo(["contracts"])
      .Because("a service that absorbs a namespace is audited over it, so its walk goes on");
  }

  /// <summary>A registry that keeps every inbound type (so the answer is compared) but lists no consumed event type.</summary>
  private sealed class KeepsButListsNoConsumedType : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => true;
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [];
  }
}
