// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3256: each stream a re-sequence stores names the perspectives whose cursors it flags (or, in a dry run, would flag),
/// so the scheduled step counts and logs the rewinds a sweep causes per perspective. The collective sink is never one.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#what-it-costs</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresReceivedStreamResequencer.cs</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AReSequencedStream_NamesThePerspectivesItRewinds_ButNotTheCollectiveSinkAsync(bool dryRun) {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, c) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA), new Seed(c, 2, _originA), new Seed(a, 3, _originA));
    await _cursorAsync(conn, stream, P2, a);
    await _cursorAsync(conn, stream, P1, a);
    await _cursorAsync(conn, stream, COLLECTIVE_SINK, a);

    var report = await _resequencer().ResequenceAsync(_request() with { DryRun = dryRun });

    var resequenced = report.Resequenced.Single(s => s.StreamId == stream);
    await Assert.That(resequenced.RewoundPerspectives).IsEquivalentTo([P1, P2], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("in name order, one per cursor the re-sequence flags");
    await Assert.That(resequenced.PerspectivesRewound).IsEqualTo(2);
  }

  [Test]
  public async Task AReSequencedStreamWithNoPerspectiveCursor_NamesNoneAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, c) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA), new Seed(c, 2, _originA), new Seed(a, 3, _originA));

    var report = await _resequencer().ResequenceAsync(_request());

    var resequenced = report.Resequenced.Single(s => s.StreamId == stream);
    await Assert.That(resequenced.RewoundPerspectives).IsEmpty();
    await Assert.That(resequenced.PerspectivesRewound).IsEqualTo(0);
  }
}
