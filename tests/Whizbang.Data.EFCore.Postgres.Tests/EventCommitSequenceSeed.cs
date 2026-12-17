// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3193: events stored through the store's own path and stamped, and an event held only by an object archive's position
/// index, for the commit-sequence lookup's tests.
/// </summary>
internal static class EventCommitSequenceSeed {
  /// <summary>Appends <paramref name="count"/> events to a new stream through the store's path, then stamps them.</summary>
  public static async Task<(Guid Stream, Guid[] Ids)> SeedAsync(string connectionString, int count) {
    var stream = Guid.CreateVersion7();
    var ids = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).Order().ToArray();
    foreach (var id in ids) {
      var request = $$"""
        {
          "instance_id": "{{Guid.CreateVersion7()}}", "service_name": "test", "host_name": "h", "process_id": 1,
          "new_outbox_messages": [{
            "MessageId": "{{id}}", "Destination": "out", "MessageType": "Whizbang.Tests.LedgerEntry", "EnvelopeType": null,
            "Envelope": {"Payload": {"OrderId": 42}, "MessageId": "{{id}}", "Hops": []},
            "Metadata": null, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
          }]
        }
        """;
      await ExecuteAsync(connectionString, "SELECT commit_handler_result(@r::jsonb)", ("r", request));
    }
    await ExecuteAsync(connectionString, "SELECT stamp_pending_commit_sequences()");
    return (stream, ids);
  }

  /// <summary>
  /// An event an object archive holds and the hot store does not: its stream's ledger row, the object's manifest row and
  /// the event's row in the position index, which records the stamp it was archived with.
  /// </summary>
  public static async Task<Guid> IndexAnObjectArchivedEventAsync(string connectionString, long stamp) {
    var (stream, _) = await SeedAsync(connectionString, 1);
    var archived = Guid.CreateVersion7();
    await ExecuteAsync(connectionString, """
      INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation)
      VALUES (@s, 100, 100, 1, 'object-1', 1, 'sha', 0)
      """, ("s", stream));
    await ExecuteAsync(connectionString, """
      INSERT INTO wh_archived_event_positions (event_id, stream_id, first_version, commit_sequence, tenant_scope, event_type)
      VALUES (@id, @s, 100, @c, NULL, 'Whizbang.Tests.LedgerEntry')
      """, ("id", archived), ("s", stream), ("c", stamp));
    return archived;
  }

  /// <summary>The stamp the hot store holds for <paramref name="eventId"/>.</summary>
  public static async Task<long?> StampOfAsync(string connectionString, Guid eventId) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT commit_sequence FROM wh_event_store WHERE event_id = @e", conn);
    cmd.Parameters.AddWithValue("e", eventId);
    return await cmd.ExecuteScalarAsync() as long?;
  }

  public static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
