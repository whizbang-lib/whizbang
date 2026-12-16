// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// Where a recapture decides an apply again (#3028 addendum A.6, A.7): an apply that passed the record while it was archived,
/// dropped or evicted is decided at the record's return under the target's treatment of that state, or left out under Skip;
/// any other apply, and one whose return the replay does not fold, at its commit-order cut.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStamps.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveCoverageBits.cs</code-under-test>
[Category("Unit")]
[Category("Shard3")]
public class CollectiveAbsenceEpisodeTests {
  private static readonly Guid _returned = Guid.CreateVersion7();
  private static readonly Guid _inFlight = Guid.CreateVersion7();

  // Archived (kind 2) and evicted (kind 4): left at 10 with one collective in flight, back at 30 at _returned.
  private static readonly CollectiveAbsenceEpisode[] _episodes = [
    new(2, 10, [_inFlight], 30, _returned),
    new(4, 40, [], 50, _returned),
  ];

  // Coverage bits: soft deleted 0-1, archived 2-3, evicted 4-5; 2 defers, 3 skips.
  private const short ARCHIVED_SKIP = 3 << 2;
  private const short ARCHIVED_DEFER = 2 << 2;
  private const short EVICTED_SKIP = 3 << 4;

  private static int? _cutAt(Guid id) => id == _returned ? 7 : null;

  [Test]
  public async Task AnApplyThatPassedTheRecordWhileAway_IsPlacedAtTheReturn_OrLeftOutUnderSkipAsync() {
    var other = Guid.CreateVersion7();

    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, other, 20, ARCHIVED_SKIP, _cutAt)).IsEqualTo((7, true))
      .Because("committed while the record was archived, and Skip never applies it there");
    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, other, 20, ARCHIVED_DEFER, _cutAt)).IsEqualTo((7, false))
      .Because("Defer decides it at the return");
    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, _inFlight, 5, ARCHIVED_SKIP, _cutAt)).IsEqualTo((7, true))
      .Because("committed before the record left, but still in flight then");
    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, other, 45, EVICTED_SKIP, _cutAt)).IsEqualTo((7, true))
      .Because("the evicted episode reads the evicted bits");
    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, other, 45, ARCHIVED_SKIP, _cutAt)).IsEqualTo((3, false))
      .Because("a coverage that names no treatment of the state keeps the commit-order cut");
  }

  [Test]
  public async Task AnApplyNoEpisodeCovers_OrWhoseReturnIsNotFolded_KeepsItsCutAsync() {
    var other = Guid.CreateVersion7();
    CollectiveAbsenceEpisode[] unfolded = [new(2, 10, [], 30, Guid.CreateVersion7())];

    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, other, 5, ARCHIVED_SKIP, _cutAt)).IsEqualTo((3, false))
      .Because("committed before the record left, and not in flight");
    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, other, 35, ARCHIVED_SKIP, _cutAt)).IsEqualTo((3, false))
      .Because("committed after the record came back");
    await Assert.That(CollectiveAbsenceEpisode.Place(_episodes, 3, other, null, ARCHIVED_SKIP, _cutAt)).IsEqualTo((3, false))
      .Because("a collective with no commit sequence cannot be placed in an episode");
    await Assert.That(CollectiveAbsenceEpisode.Place(unfolded, 3, other, 20, ARCHIVED_SKIP, _cutAt)).IsEqualTo((3, true))
      .Because("left out all the same; a return the replay does not fold keeps the cut");
    await Assert.That(CollectiveCoverageBits.AbsentRows(EVICTED_SKIP, 3)).IsEqualTo(AbsentRowTreatment.Inherit)
      .Because("a dropped record reads the archived bits");
  }
}
