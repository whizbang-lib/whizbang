// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2811: a cursor flagged for rewind with no queued work is rewound. The shape a deployed system held: settled streams
/// whose cursors were flagged by hand (trigger at version 1) with nothing queued for them. A rewind ran only from a drain
/// pair, and a pair forms only from a queued row, so the flags stayed set and the rows unchanged; the startup scan found
/// them, said the consumer loops would rewind them, and in Blocking mode held reads to its cap.
/// </summary>
/// <remarks>
/// To see that a rewind ran, the read model's row is changed by hand before the flag: only a replay of the stream puts the
/// stream's last amount back.
/// </remarks>
public partial class ReapedBodyBatchIsolationTests {
  private const decimal TAMPERED = 999m;

  /// <summary>
  /// The worker is running when the flag is raised by hand. The maintenance pass carries it: the trigger is queued, the
  /// drain rewinds the stream from it, and the cursor is no longer flagged.
  /// </summary>
  [Test]
  [Timeout(180_000)]
  public async Task AFlagRaisedOnASettledStream_IsCarriedByTheMaintenancePass_AndTheStreamIsRewoundAsync(
      CancellationToken cancellationToken) {
    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Background);
    await using var conn = await _openAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    var perspective = TypeNameFormatter.GetPerspectiveName(typeof(OrderPerspective));
    var stream = (Guid)TrackedGuid.New();
    await pipeline.StartAsync(cancellationToken);
    var first = await _settleAsync(pipeline, conn, stream, cancellationToken);

    await _tamperAndFlagByHandAsync(conn, stream, perspective, first, cancellationToken);
    await Assert.That(await _pendingWorkAsync(conn, stream, cancellationToken)).IsEmpty()
      .Because("nothing is queued for the stream: the flag alone asks for the rewind");

    var carried = pipeline.Completed.WaitAsync(items => items.Count > 0, cancellationToken, fromNow: true);
    await using (var scope = pipeline.Services.CreateAsyncScope()) {
      await new FlaggedRewindCarryStep(NullLogger<FlaggedRewindCarryStep>.Instance).RunAsync(scope.ServiceProvider, cancellationToken);
    }
    await carried;

    await Assert.That(await _cursorStatusAsync(conn, stream, perspective, cancellationToken)).IsEqualTo(2)
      .Because("Completed, with the RewindRequired bit cleared by the rewind");
    await Assert.That(await _readAmountAsync(conn, stream, cancellationToken)).IsEqualTo(20m)
      .Because("the rewind replayed the stream: the row holds its last amount again");
  }

  /// <summary>
  /// The flag is raised while no worker runs. A worker starting in Blocking mode finds it, carries it, rewinds the stream
  /// and opens reads with the cursor cleared, not at the wait's cap.
  /// </summary>
  [Test]
  [Timeout(180_000)]
  public async Task AFlagOnASettledStream_FoundByABlockingStartup_IsRewound_AndTheBarrierOpensWithItClearedAsync(
      CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    var perspective = TypeNameFormatter.GetPerspectiveName(typeof(OrderPerspective));
    var stream = (Guid)TrackedGuid.New();
    Guid first;
    await using (var before = _composePipeline(maxFailures: 10, RewindStartupMode.Background)) {
      await before.RegisterAsync(conn, cancellationToken);
      await before.StartAsync(cancellationToken);
      first = await _settleAsync(before, conn, stream, cancellationToken);
    }
    // The first instance is gone: its registration must not keep the stream's partition from the next one.
    await _execAsync(conn, "DELETE FROM wh_service_instances", cancellationToken);
    await _tamperAndFlagByHandAsync(conn, stream, perspective, first, cancellationToken);

    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Blocking);
    await pipeline.RegisterAsync(conn, cancellationToken);
    await pipeline.StartAsync(cancellationToken);

    await Assert.That(pipeline.PerspectiveWorker.StartupScanComplete.IsCompletedSuccessfully).IsTrue()
      .Because("reads open once this worker has rewound the scan-time cursor, well inside the wait's cap");
    // The rewind is the barrier's signal; the queued row it carried completes after the cursor's completion is written.
    await pipeline.Completed.WaitAsync(items => items.Count > 0, cancellationToken);
    await Assert.That(await _cursorStatusAsync(conn, stream, perspective, cancellationToken)).IsEqualTo(2)
      .Because("Completed, with the RewindRequired bit cleared by the rewind");
    await Assert.That(await _readAmountAsync(conn, stream, cancellationToken)).IsEqualTo(20m);
  }

  /// <summary>Commits two order events on the stream and waits until both are applied. Returns the first event's id.</summary>
  private static async Task<Guid> _settleAsync(Pipeline pipeline, NpgsqlConnection conn, Guid stream, CancellationToken ct) {
    var own = await pipeline.CommitAsync(conn, [(stream, 10m), (stream, 20m)], ct);
    var work = new List<Guid>();
    foreach (var eventId in own) {
      work.Add(await _workIdForEventAsync(conn, eventId, ct));
    }
    await pipeline.Completed.WaitAsync(items => work.All(items.Contains), ct);
    await Assert.That(await _readAmountAsync(conn, stream, ct)).IsEqualTo(20m);
    await Assert.That(await _pendingWorkAsync(conn, stream, ct)).IsEmpty().Because("the stream has settled");
    return own[0];
  }

  /// <summary>The row changed by hand, then the cursor flagged by hand from the stream's first event, queueing nothing.</summary>
  private static async Task _tamperAndFlagByHandAsync(NpgsqlConnection conn, Guid stream, string perspective, Guid first, CancellationToken ct) {
    // The read model's name is its read-only contract; its rows live in the store the contract names.
    string store;
    await using (var lookup = conn.CreateCommand()) {
      lookup.CommandText = "SELECT COALESCE((SELECT store_name FROM wh_read_contracts WHERE contract_name = 'wh_per_order'), 'wh_per_order')";
      store = (string)(await lookup.ExecuteScalarAsync(ct))!;
    }
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $$"""
      UPDATE {{store}} SET data = jsonb_set(data, '{Amount}', to_jsonb(@tampered::numeric)) WHERE id = @s;
      UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = @t, rewind_flagged_at = NOW(),
                                        rewind_first_flagged_at = NOW()
      WHERE stream_id = @s AND perspective_name = @p;
      """;
    cmd.Parameters.AddWithValue("tampered", TAMPERED);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("p", perspective);
    cmd.Parameters.AddWithValue("t", first);
    await cmd.ExecuteNonQueryAsync(ct);
    await Assert.That(await _readAmountAsync(conn, stream, ct)).IsEqualTo(TAMPERED);
  }
}
