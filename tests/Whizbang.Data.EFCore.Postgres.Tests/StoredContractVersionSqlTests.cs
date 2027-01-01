// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3372: an event that reaches the store through the outbox or the inbox, as nearly all do, keeps the version its payload was
/// written as. Without it a stored event of a later version is taken for one of the first, and converted as one. Each chain
/// builds the stored metadata itself, in SQL, from the envelope; the store's own appends are covered by
/// <see cref="EFCoreEventStoreContractStampTests"/>.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/2001_AStoredEventKeepsTheVersionItWasWrittenAs.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class StoredContractVersionSqlTests : EFCoreTestBase {
  private const string STAMP = """{"k": "sales/order", "v": 4}""";
  private const string TYPE = "MyApp.Orders.OrderPlaced, MyApp";

  [Test]
  [Arguments("Full", false)]
  [Arguments("Slim", false)]
  [Arguments("Slim", true)]
  [Arguments("Linked", true)]
  public async Task TheOutboxChain_KeepsTheVersionAPayloadWasWrittenAsAsync(string form, bool trimmed) {
    await using var conn = await _openAsync(form, trimmed);
    var instance = (Guid)TrackedGuid.New();
    var stamped = await _outboxAsync(conn, instance, STAMP);
    var unstamped = await _outboxAsync(conn, instance, null);

    await _executeAsync(conn, "SELECT _emit_event_store_chain(@ids, @inst, NOW() + INTERVAL '5 minutes', NOW(), 10000)", ("ids", new[] { stamped, unstamped }), ("inst", instance));

    await _isKeptAsync(conn, stamped, unstamped);
  }

  [Test]
  [Arguments("Full", false)]
  [Arguments("Slim", false)]
  [Arguments("Slim", true)]
  [Arguments("Linked", true)]
  public async Task TheReceiveChain_KeepsTheVersionAPayloadWasWrittenAsAsync(string form, bool trimmed) {
    await using var conn = await _openAsync(form, trimmed);
    var instance = (Guid)TrackedGuid.New();
    var stamped = await _inboxAsync(conn, instance, STAMP);
    var unstamped = await _inboxAsync(conn, instance, null);

    await _executeAsync(conn, "SELECT _wh_emit_received_events(@inst, NOW() + INTERVAL '5 minutes', NOW())", ("inst", instance));

    await _isKeptAsync(conn, stamped, unstamped);
  }

  private static async Task _isKeptAsync(NpgsqlConnection conn, Guid stamped, Guid unstamped) {
    await Assert.That(await _metadataAsync(conn, unstamped)).IsNotNull().And.DoesNotContain("\"cv\"").Because("an event that says no version stores nothing new");
    var contract = MessageContractStamp.InText(await _metadataAsync(conn, stamped));
    await Assert.That(contract).IsEqualTo(new MessageContractStamp { Key = "sales/order", Version = 4 });
  }

  private static async Task<string?> _metadataAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT metadata::text FROM wh_event_body WHERE event_id = @id";
    cmd.Parameters.AddWithValue(nameof(id), id);
    return await cmd.ExecuteScalarAsync() as string;
  }

  private static async Task<Guid> _outboxAsync(NpgsqlConnection conn, Guid instance, string? stamp) {
    var id = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata,
         status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
      VALUES (@id, 'orders', @type, 'env', @envelope::jsonb, '{}', 1, 0, @inst, NOW() + INTERVAL '5 minutes', 0, @id, true, 0, NOW())
      """, ("id", id), ("type", TYPE), ("envelope", _envelope(id, stamp)), ("inst", instance));
    return id;
  }

  private static async Task<Guid> _inboxAsync(NpgsqlConnection conn, Guid instance, string? stamp) {
    var id = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event)
        VALUES (@id, 'TestHandler', @type, @envelope::jsonb, '{}', NOW(), @id, true)
        RETURNING message_id, stream_id, received_at, priority, is_event
      )
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id, lease_expiry)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0, @inst, NOW() + INTERVAL '5 minutes' FROM m
      """, ("id", id), ("type", TYPE), ("envelope", _envelope(id, stamp)), ("inst", instance));
    return id;
  }

  private static string _envelope(Guid id, string? stamp) =>
    $$"""{"id": "{{id}}", "p": {"n": 1}, "h": [{"ts": "2026-03-01T10:00:00Z"}]{{(stamp is null ? "" : $", \"cv\": {stamp}")}}}""";

  private async Task<NpgsqlConnection> _openAsync(string form, bool trimmed) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _settingAsync(conn, "metadata_write_form", form);
    await _settingAsync(conn, "metadata_trim_row_values", trimmed ? "true" : "false");
    return conn;
  }

  private static Task _settingAsync(NpgsqlConnection conn, string key, string value) =>
    _executeAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES (@k, @v, 'string')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, ("k", key), ("v", value));

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
