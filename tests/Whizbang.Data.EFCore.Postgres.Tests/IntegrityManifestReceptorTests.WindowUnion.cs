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
/// #2861: a ledger row covers every window its bucket diverged in. A windowed audit stamps its window with the origin's
/// digest of it, so a row whose window is that one comparison's can be proven again over it, and an audit window in
/// which the bucket matches proves that window only: the row is healed, or narrowed, by what the window covered, never
/// removed for a gap the window did not compare.
/// </summary>
/// <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
public partial class IntegrityManifestReceptorTests {
  [Test]
  public async Task ManifestReceptor_DrainMode_StampsEachDeficitWithTheOriginsDigestOfTheWindowAsync() {
    var coordinator = new AuditCoordinator();
    var stream = TrackedGuid.New().Value;
    coordinator.WindowedStreamResult = new WindowedDigestResult { Digests = [], ComputedThrough = 300 };
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { PublishReportEvents = false }, tracker: tracker);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)]) with {
      SinceSequence = 100,
      ComputedThrough = 300,
      ChunkCount = 1,
    });

    var stamped = coordinator.StampedDigests.Single().Single();
    await Assert.That(stamped.Key.StreamId).IsEqualTo(stream);
    await Assert.That((stamped.OriginLo, stamped.OriginHi)).IsEqualTo((11L, 21L))
      .Because("the row records the origin's digest of the window it was stamped with");
    await Assert.That((coordinator.StampedWindows.Single().From, coordinator.StampedWindows.Single().Until)).IsEqualTo((100L, 300L));
    await Assert.That(coordinator.StampedReportedAt.Single().HasValue).IsTrue()
      .Because("the stamp tells a row this comparison recorded from one a whole-history comparison recorded earlier");
  }

  [Test]
  public async Task ManifestReceptor_AnAuditWindowInWhichABucketMatches_ProvesThatWindow_InsteadOfHealingTheRowAsync() {
    // The bucket is short in an earlier window; in this one it matches. The match proves this window only.
    var (coordinator, _, ledger, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.RecheckProofOutcome = new IntegrityRecheckWindowOutcome([], Advanced: 0);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 0x1, 0x1, 1)]) with {
      SinceSequence = 500_000,
      ComputedThrough = 750_000,
      ChunkCount = 1,
    });

    var proof = coordinator.RecheckProofs.Single();
    await Assert.That((proof.Since, proof.Through)).IsEqualTo((500_000L, 750_000L));
    await Assert.That(proof.Matched).IsEquivalentTo([new IntegrityRepairLedger.DivergenceKey(coordinator.OriginId, "tenant-a", "Contracts.TypeX", stream)]);
    await Assert.That(proof.UnnamedTypes).IsEmpty().Because("an audit page judges no stream it did not name");
    await Assert.That(ledger.Count).IsEqualTo(1).Because("the store judges the row by its window; nothing heals it beside that");
  }

  [Test]
  public async Task ManifestReceptor_AnUndecidedBucketInAWindow_IsForgottenByTheStore_OnlyWithinTheWindowAsync() {
    // The window cannot decide the bucket; the row may hold a gap in another window, which this one says nothing of.
    var (coordinator, _, ledger, receptor, cleared) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [_digest(stream, 0x1, 0x1, 1)];
    coordinator.UnsequencedDigests = [_digest(stream, 0x4, 0x4, 1)];
    coordinator.UndecidedForgetAges = [3.0];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])) with { Recheck = true });

    var (origin, since, through, keys) = coordinator.UndecidedForgets.Single();
    await Assert.That(origin).IsEqualTo(coordinator.OriginId);
    await Assert.That(through).IsGreaterThan(since);
    await Assert.That(keys).IsEquivalentTo([new IntegrityRepairLedger.DivergenceKey(coordinator.OriginId, "tenant-a", "Contracts.TypeX", stream)]);
    await Assert.That(ledger.Count).IsEqualTo(1).Because("the store forgets by the row's window; nothing removes the row beside it");
    await Assert.That(cleared()).IsEqualTo(1L).Because("the rows the store forgot are the re-check's");
  }
}
