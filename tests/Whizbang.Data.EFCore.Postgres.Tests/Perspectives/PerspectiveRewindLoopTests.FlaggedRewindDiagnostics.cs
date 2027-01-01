// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Census sequencing finding (the "Inversion diagnostics" line): the worker writes "Inversion diagnostics ... pendingSeq=
/// ... cursorSeq=..." for EVERY rewind of a drain pair, including a rewind the receive chain flagged, where nothing was
/// compared: pendingSeq is only the trigger's local commit sequence. On the census 6,118 of 7,099 rewinds were flagged
/// rewinds, every one logged as an inversion with sequence numbers, which made the real inversions (980) unreadable.
/// </summary>
/// <remarks>
/// The rewind here is a flagged one (the receive chain declared it for an unpositioned creating event whose replay place
/// is before the applied updates), which the test checks first. Passes only when that rewind's log says it was flagged and
/// writes no inversion comparison.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.DrainGroups.cs</code-under-test>
public partial class PerspectiveRewindLoopTests {
  [Test]
  [NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
  public async Task AFlaggedRewind_IsLoggedAsFlagged_NotAsAnInversionWithSequenceNumbersAsync() {
    var ct = CancellationToken.None;
    var (created, firstNote, secondNote) = _idsOfOneMillisecond(createdTail: 2, firstNoteTail: 3, secondNoteTail: 1);
    await using var scenario = await _lateCreatingEventAsync(created, firstNote, secondNote, ct);

    await scenario.DeliverTheCreatingEventAsync(ct);

    var logs = scenario.Logs.ToList();
    await Assert.That(scenario.Rewinds).IsEqualTo(1).Because("precondition: the late event declared one rewind");
    await Assert.That(logs.Count(l => l.Contains("is flagged for a rewind", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("precondition: the rewind was a flagged one, declared by the receive chain");
    await Assert.That(logs.Where(l => l.Contains("Inversion diagnostics", StringComparison.Ordinal)).ToList()).IsEmpty()
      .Because("a flagged rewind compared nothing: logging it as an inversion with pendingSeq and cursorSeq misreports it "
        + $"(worker log: {string.Join(" | ", logs)})");
  }
}
