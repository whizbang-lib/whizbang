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
/// #2979, characterization: what a type-level windowed answer over one origin epoch that starts ABOVE the consumer's seal
/// does to the walk, the narrowing and the seal. Placement by digest would ask the origin for exactly such a window, so
/// these record what that ask costs and what it can never do. A window above the seal never seals and never narrows (only a
/// window starting at or below the seal can prove history beneath it); an uncapped one never walks on. Asked as an audit
/// window, a mismatch still drills down and records a failed outcome; asked as a re-check, it does nothing but compare.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
public partial class IntegrityManifestReceptorTests {
  private const long ABOVE_SEAL = 100;
  private const long EPOCH_FROM = 500;
  private const long EPOCH_UNTIL = 600;

  private static IntegrityManifest _epochAnswer(AuditCoordinator coordinator, StreamDigest origin, bool recheck) =>
    _cappedAnswer(coordinator, [origin], capped: false, windowNumber: 1, since: EPOCH_FROM, through: EPOCH_UNTIL)
      with { Recheck = recheck, EpochWidth = EPOCH_UNTIL - EPOCH_FROM };

  private static (AuditCoordinator Coordinator, CaptureTransport Transport, IntegrityManifestReceptor Receptor) _aboveSealConsumer(StreamDigest local) {
    var fixture = _consumer(seal: ABOVE_SEAL, local: [local]);
    fixture.Coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [local], ComputedThrough = EPOCH_UNTIL };
    return fixture;
  }

  [Test]
  public async Task AnEpochAboveTheSealThatMatches_NeitherSeals_NorNarrows_NorWalksOnAsync() {
    var (coordinator, transport, receptor) = _aboveSealConsumer(_origin5);

    await receptor.HandleAsync(_epochAnswer(coordinator, _origin5, recheck: false));

    await Assert.That(coordinator.SealAdvancedTo).IsNull()
      .Because("sealing a window above the seal would certify the history between the seal and the window unverified");
    await Assert.That(_requests(transport)).IsEmpty().Because("no narrowing (it starts above the seal) and no walk (it is not capped)");
    await Assert.That(coordinator.CompareOutcomes).IsEmpty().Because("a match above the seal says nothing of the window the audit asks");
  }

  [Test]
  public async Task AnEpochAboveTheSealThatDoesNotMatch_AskedAsAnAuditWindow_DrillsDown_AndRecordsAFailedOutcomeAsync() {
    var (coordinator, transport, receptor) = _aboveSealConsumer(_short4);

    await receptor.HandleAsync(_epochAnswer(coordinator, _origin5, recheck: false));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(_narrowingAsks(transport)).IsEmpty().Because("narrowing starts from the seal; a window above it narrows nothing");
    var drill = _requests(transport).Single();
    await Assert.That((drill.Level, drill.SinceSequence, drill.UntilSequence)).IsEqualTo((ManifestLevel.Streams, EPOCH_FROM, (long?)EPOCH_UNTIL))
      .Because("an audit window that disagrees drills down over itself, wherever it starts");
    await Assert.That(coordinator.CompareOutcomes.Select(o => o.FullMatch)).IsEquivalentTo([false])
      .Because("so the next audit asks again instead of skipping on a remembered match");
  }

  [Test]
  public async Task AnEpochAboveTheSealThatDoesNotMatch_AskedAsARecheck_OnlyComparesAsync() {
    var (coordinator, transport, receptor) = _aboveSealConsumer(_short4);

    await receptor.HandleAsync(_epochAnswer(coordinator, _origin5, recheck: true));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(_requests(transport)).IsEmpty().Because("a re-check never seals, narrows, drills down or asks for a repair");
    await Assert.That(coordinator.CompareOutcomes).IsEmpty();
  }
}
