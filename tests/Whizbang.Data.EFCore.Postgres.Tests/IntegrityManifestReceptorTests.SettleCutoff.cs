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
/// A whole-history stream-level answer carries the settle cutoff the origin folded against
/// (<see cref="IntegrityManifest.SettledBefore"/>), and the asker folds against that cutoff, not against the settle window
/// measured again at the later moment it compares.
/// </summary>
/// <docs>resilience/stream-integrity#both-sides-leave-out-the-same-unsettled-events</docs>
public partial class IntegrityManifestReceptorTests {
  [Test]
  public async Task RequestReceptor_AWholeHistoryStreamRecompute_CarriesTheCutoffItFoldedAgainstAsync() {
    var cutoff = new DateTimeOffset(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);
    var coordinator = new AuditCoordinator { OwnDigests = [_digest(TrackedGuid.New().Value, 11, 21, 2)], SettledCutoff = cutoff };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport);

    await new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<IntegrityManifestRequestReceptor>.Instance).HandleAsync(_recheckAsk(null, null) with { UseRecompute = true });

    var answer = transport.Published.ConvertAll(p => _answerOf(p.Envelope)).Single();
    await Assert.That(answer.Recomputed).IsTrue();
    await Assert.That(answer.SettledBefore).IsEqualTo(cutoff).Because("the asker must leave out exactly what the origin left out");
  }

  [Test]
  public async Task ManifestReceptor_AWholeHistoryRecomputedAnswer_IsFoldedAgainstTheOriginsCutoff_AndOneWithoutAsBeforeAsync() {
    var coordinator = new AuditCoordinator();
    var stream = TrackedGuid.New().Value;
    coordinator.ReceivedDigests = [_digest(stream, 11, 21, 2)];
    var sp = _provider(coordinator, new CaptureTransport());
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);
    var cutoff = new DateTimeOffset(2026, 12, 8, 3, 3, 6, TimeSpan.Zero);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)]) with {
      Level = ManifestLevel.Streams,
      ComputedThrough = null,
      SinceSequence = null,
      Recomputed = true,
      SettledBefore = cutoff,
    });
    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)]) with {
      Level = ManifestLevel.Streams,
      ComputedThrough = null,
      SinceSequence = null,
      Recomputed = true,
    });

    await Assert.That(coordinator.ForChunkCutoffsSeen).IsEquivalentTo([cutoff])
      .Because("the answer's cutoff, not the settle window measured again now");
    await Assert.That(coordinator.ForChunkSettlesSeen.Count).IsEqualTo(1)
      .Because("an answer from an origin that predates the cutoff is folded with the settle window, as before");

    coordinator.ForChunkCutoffUnsupported = true;
    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)]) with {
      Level = ManifestLevel.Streams,
      ComputedThrough = null,
      SinceSequence = null,
      Recomputed = true,
      SettledBefore = cutoff,
    });
    await Assert.That(coordinator.ForChunkSettlesSeen.Count).IsEqualTo(2)
      .Because("an engine that cannot fold at the cutoff folds with its own settle window, as before");
  }
}
