// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #3103: a rebuild never loses the row of a stream it failed to replay. A blue-green rebuild swapped a shadow table that
/// held no row for such a stream, so the swap removed its live row; a rebuild in place or of named streams writes a row
/// only once its fold succeeds, so a failed stream's row stays as it was.
/// </summary>
public partial class BlueGreenRebuildIntegrationTests {
  [Test]
  public async Task Swap_WithAFailedStream_KeepsThatStreamsLiveRowAsync() {
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    await using var sp = _services(() => Task.CompletedTask, _ => Task.CompletedTask, failStream: s => s == streams[1]);
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = streams[0], Amount = 100m });
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = streams[1], Amount = 200m });
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = streams[2], Amount = 300m });
    await _seedStaleLiveRowsAsync(streams);
    await _registerTableAsync();

    var result = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.StreamsFailed).IsEqualTo(1);
    await Assert.That(await _liveBalancesAsync()).IsEquivalentTo(new Dictionary<Guid, decimal> {
      [streams[0]] = 100m,
      [streams[1]] = STALE,
      [streams[2]] = 300m,
    }).Because("the stream that failed to replay keeps its live row through the swap; the others are rebuilt");
    await Assert.That(result.Error).Contains("Their live rows were kept unchanged in the rebuilt table");
  }

  [Test]
  public async Task InPlace_WithAFailedStream_KeepsThatStreamsRowAsync() {
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid() };
    await using var sp = _services(() => Task.CompletedTask, _ => Task.CompletedTask, failStream: s => s == streams[1]);
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = streams[0], Amount = 100m });
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = streams[1], Amount = 200m });
    await _seedStaleLiveRowsAsync(streams);

    var inPlace = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildInPlaceAsync(PERSPECTIVE);
    var selected = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(PERSPECTIVE, [streams[1]]);

    await Assert.That((inPlace.StreamsFailed, selected.StreamsFailed)).IsEqualTo((1, 1));
    await Assert.That(await _liveBalancesAsync()).IsEquivalentTo(new Dictionary<Guid, decimal> {
      [streams[0]] = 100m,
      [streams[1]] = STALE,
    }).Because("a rebuild in place, or of named streams, never removes the row of a stream whose fold failed");
  }
}
