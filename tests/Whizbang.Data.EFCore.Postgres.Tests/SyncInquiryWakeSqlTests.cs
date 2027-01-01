// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Tests.PostgresNotifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Audit gap #4 regression lock. <c>resolve_sync_inquiries</c> was inline in the legacy
/// <c>process_work_batch</c>'s transaction (that function has since been removed); the new architecture decouples it. After
/// slice 27 (migration 045) the wake-up NOTIFY is no longer global — it's routed per
/// owner instance via <c>pg_notify('wh_work_i_&lt;instance_id&gt;', payload)</c>, resolved
/// through <c>wh_active_streams</c>. The test wires that resolution explicitly: pin the
/// stream's owner to a known instance and LISTEN on that instance's channel.
/// </summary>
/// <docs>fundamentals/perspectives/sync</docs>
[Category("Shard1")]
public class SyncInquiryWakeSqlTests : EFCoreTestBase {

  [Test]
  public async Task CompletePerspective_EmitsPgNotify_OnPerspectiveChannelAsync() {
    var ownerInstanceId = Guid.NewGuid();
    var streamId = Guid.NewGuid();
    var workId = Guid.NewGuid();
    var eventId = Guid.NewGuid();

    // Use a separate connection to seed + fire complete_perspective.
    await using var fireConn = new NpgsqlConnection(ConnectionString);
    await fireConn.OpenAsync();

    // Pin the stream's owner in wh_active_streams — notify_instance_owners (mig 045)
    // joins on this table to resolve the per-instance channel.
    await using (var ins = fireConn.CreateCommand()) {
      ins.CommandText = @"
        INSERT INTO wh_active_streams (stream_id, assigned_instance_id, lease_expiry, partition_number, last_activity_at)
        VALUES (@stream, @owner, NOW() + INTERVAL '5 minutes', 0, NOW())
        ON CONFLICT (stream_id) DO UPDATE SET assigned_instance_id = EXCLUDED.assigned_instance_id";
      ins.Parameters.AddWithValue("stream", streamId);
      ins.Parameters.AddWithValue("owner", ownerInstanceId);
      await ins.ExecuteNonQueryAsync();
    }

    // Insert a perspective_event so the work_id is real (complete_perspective does a
    // process_perspective_event_completions DELETE underneath; needs a row to act on).
    await using (var ins = fireConn.CreateCommand()) {
      ins.CommandText = @"
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at)
        VALUES (@work, @stream, 'TestPerspective', @eid, 0, 0, NOW())";
      ins.Parameters.AddWithValue("work", workId);
      ins.Parameters.AddWithValue("stream", streamId);
      ins.Parameters.AddWithValue("eid", eventId);
      await ins.ExecuteNonQueryAsync();
    }

    // Open a dedicated LISTEN connection on the owner's per-instance channel.
    await using var listenConn = new NpgsqlConnection(ConnectionString);
    await listenConn.OpenAsync();
    var notifications = new List<string>();
    var firstNotification = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var channel = $"wh_work_i_{ownerInstanceId}";
    listenConn.Notification += (_, args) => {
      if (args.Channel == channel) {
        notifications.Add(args.Payload);
        firstNotification.TrySetResult(args.Payload);
      }
    };
    await using (var listen = listenConn.CreateCommand()) {
      listen.CommandText = $"LISTEN \"{channel}\"";
      await listen.ExecuteNonQueryAsync();
    }

    // complete_perspective fires the NOTIFY only when CURSORS advance — pass a cursor.
    await using (var fire = fireConn.CreateCommand()) {
      fire.CommandText = "SELECT complete_perspective(@cursors::jsonb, @ids, FALSE)";
      fire.Parameters.Add(new NpgsqlParameter("cursors", NpgsqlDbType.Jsonb) {
        Value = $"[{{\"StreamId\":\"{streamId}\",\"PerspectiveName\":\"TestPerspective\",\"LastEventId\":\"{eventId}\",\"Status\":1}}]"
      });
      fire.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = new[] { workId } });
      _ = await fire.ExecuteScalarAsync();
    }
    // 146 (#720): the completion queued its doorbell instead of notifying inside its transaction; the
    // driver rings after the commit, and this raw call models that ring.
    // Rings the way the driver rings: DoorbellRinger loops until a call rings nothing. A single raw
    // call rings one batch and stops, and since migration 206 a second ringer that finds the turn
    // held returns at once trusting the holder to drain, so a raw holder can strand a doorbell (#1344).
    _ = await DoorbellRinger.RingAsync(fireConn, DoorbellRinger.FUNCTION_NAME, null, CancellationToken.None);

    // Npgsql delivers notifications only while the connection reads; the wait returns at the first on the
    // channel, or at its deadline, and never leaves the connection mid-read.
    _ = await PgNotificationWait.TryWaitAsync(
      listenConn, TimeSpan.FromSeconds(15), CancellationToken.None, match: args => args.Channel == channel);

    await Assert.That(firstNotification.Task.IsCompleted).IsTrue()
      .Because($"complete_perspective must emit pg_notify('{channel}', 'perspective') so sync awaiters wake within the LISTEN tick.");
    await Assert.That(notifications).Contains("perspective");
  }
}
