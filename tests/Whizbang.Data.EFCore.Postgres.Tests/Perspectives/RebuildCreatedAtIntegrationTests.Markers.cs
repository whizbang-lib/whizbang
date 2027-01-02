// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A rebuild over a stream whose superseded event kept its envelope (#2435): the event is still in the stream, so the
/// rebuild applies it, as the newer value and with the marker context set, and the row it writes is the row a rebuild of
/// the whole history wrote: the same data, dated at the stream's first event with no recorded start to fall back on.
/// </summary>
/// <docs>fundamentals/events/body-locator#marker-replay</docs>
public partial class RebuildCreatedAtIntegrationTests {
  [Test]
  public async Task ARebuild_AppliesAMarkerAsTheNewerValue_WithTheMarkerContext_AndGivesTheModelTheLiveRunGaveAsync() {
    var stream = Guid.CreateVersion7();
    await using var sp = _services();
    await _appendAsync(sp, stream, new RebuildBalanceRestatedEvent { StreamId = stream, Account = "a", Balance = 10m }, _mar1);
    await _appendAsync(sp, stream, new RebuildBalanceRestatedEvent { StreamId = stream, Account = "a", Balance = 20m }, _jun5);
    await _registerTableAsync();
    var rebuilder = sp.GetRequiredService<IPerspectiveRebuilder>();
    var whole = await rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);
    await Assert.That(whole.Success).IsTrue().Because(whole.Error ?? "");
    var fromWholeHistory = await _rowAsync(stream);
    await Assert.That(RebuildBalancePerspective.MarkersAppliedTo(stream)).IsEmpty()
      .Because("precondition: while every copy is stored whole, no event is applied as a marker");

    var newer = await _convertAsync(stream);
    var result = await rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(await _rowAsync(stream)).IsEqualTo(fromWholeHistory)
      .Because("a replay gives the same model: the newer value applied at the older position folds to the same row, "
        + "dated at the stream's first event, which is still stored");
    await Assert.That(fromWholeHistory).IsEqualTo((20m, _mar1.UtcDateTime, _jun5.UtcDateTime));
    await Assert.That(RebuildBalancePerspective.MarkersAppliedTo(stream)).IsEquivalentTo([newer])
      .Because("the Apply of the superseded event read the marker context, which names the copy its value came from");
  }

  // Gives the restatement type EnvelopeOnly, stamps the commit order and runs the reaper, which turns the stream's first
  // event into a marker and keeps its row. Returns the newer copy's id.
  private async Task<Guid> _convertAsync(Guid stream) {
    await using (var conn = await _openAsync()) {
      await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, TypeNameFormatter.Format(typeof(RebuildBalanceRestatedEvent)));
    }
    await _executeAsync("SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync("SELECT * FROM wh_reap_superseded_events(5000)");
    await Assert.That(await _scalarAsync(
      "SELECT count(*) FROM wh_event_store WHERE stream_id = @s AND version = 1 AND flags & 1024 <> 0", ("s", stream)))
      .IsEqualTo(1L).Because("the precondition: the stream's first event kept its envelope and gave up its body");
    await using var read = await _openAsync();
    await using var cmd = new Npgsql.NpgsqlCommand("SELECT event_id FROM wh_event_store WHERE stream_id = @s AND version = 2", read);
    cmd.Parameters.AddWithValue("s", stream);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }
}
