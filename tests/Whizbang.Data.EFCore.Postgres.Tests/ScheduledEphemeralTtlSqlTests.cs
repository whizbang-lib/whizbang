// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// 1831 (#3407): the time to live of a scheduled ephemeral event starts when the event is due
/// (<c>scheduled_for</c>), not when it is stored, so an event scheduled further ahead than its time to live is not
/// reapable before it is delivered. <c>wh_settings.ephemeral_ttl_starts_when_stored</c> puts the start back at the
/// store time. An event with no <c>scheduled_for</c>, or one already due, is dated from its store time as before.
/// </summary>
/// <remarks>
/// Every time is the database's: the store time is passed to <c>store_outbox_messages</c> as an offset of the
/// database's <c>NOW()</c>, and so is <c>scheduled_for</c>, so the host's clock decides nothing.
/// </remarks>
/// <docs>fundamentals/events/ephemeral-events#a-scheduled-events-time-to-live</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1831_AScheduledEphemeralEventsTimeToLiveStartsWhenItIsDue.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1831_AScheduledEphemeralEventsTimeToLiveStartsWhenItIsDue.down.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ScheduledEphemeralTtlSqlTests : EFCoreTestBase {
  private const int EPHEMERAL = 8;
  private const string TYPE = "Whizbang.Tests.ScheduledReminder";
  private const string MIGRATION = "1831_AScheduledEphemeralEventsTimeToLiveStartsWhenItIsDue";

  [Test]
  public async Task AnEventScheduledBeyondItsTimeToLive_IsNotReapedBeforeItIsDueAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, "UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'ephemeral_rewind_grace_seconds'");
    var eventId = TrackedGuid.New().Value;

    // Stored ten minutes ago with a one-minute time to live, due two hours from now.
    await _storeAsync(conn, eventId, ttlSeconds: 60, storedAgo: "10 minutes", dueIn: "2 hours");
    await _executeAsync(conn, "SELECT count(*) FROM perform_maintenance()");

    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_body WHERE event_id = @id", eventId)).IsEqualTo(1L)
      .Because("the event is not due yet: its time to live has not started");
    await Assert.That(await _scalarAsync<bool>(conn, """
      SELECT (b.metadata->>'ephemeral_expires_at')::timestamptz = o.scheduled_for + INTERVAL '60 seconds'
      FROM wh_event_body b JOIN wh_outbox o ON o.message_id = b.event_id WHERE b.event_id = @id
      """, eventId)).IsTrue().Because("the expiry is scheduled_for plus the time to live");
  }

  [Test]
  public async Task WithTheStartSetToTheStoreTime_AScheduledEventExpiresFromWhenItWasStoredAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('ephemeral_ttl_starts_when_stored', 'true', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var eventId = TrackedGuid.New().Value;

    await _storeAsync(conn, eventId, ttlSeconds: 60, storedAgo: "10 minutes", dueIn: "2 hours");

    await Assert.That(await _scalarAsync<bool>(conn, """
      SELECT (b.metadata->>'ephemeral_expires_at')::timestamptz = s.created_at + INTERVAL '60 seconds'
      FROM wh_event_body b JOIN wh_event_store s ON s.event_id = b.event_id WHERE b.event_id = @id
      """, eventId)).IsTrue();
  }

  [Test]
  public async Task AnEventWithNoScheduledFor_ExpiresFromWhenItWasStoredAsync() {
    await using var conn = await _openAsync();
    var eventId = TrackedGuid.New().Value;

    await _storeAsync(conn, eventId, ttlSeconds: 60, storedAgo: "10 minutes", dueIn: null);

    await Assert.That(await _scalarAsync<bool>(conn, """
      SELECT (b.metadata->>'ephemeral_expires_at')::timestamptz = s.created_at + INTERVAL '60 seconds'
      FROM wh_event_body b JOIN wh_event_store s ON s.event_id = b.event_id WHERE b.event_id = @id
      """, eventId)).IsTrue();
  }

  [Test]
  public async Task AnEventAlreadyDueWhenStored_ExpiresFromWhenItWasStoredAsync() {
    await using var conn = await _openAsync();
    var eventId = TrackedGuid.New().Value;

    // scheduled_for an hour before the store time: the event exists for its consumers from the moment it is stored.
    await _storeAsync(conn, eventId, ttlSeconds: 60, storedAgo: "10 minutes", dueIn: "-70 minutes");

    await Assert.That(await _scalarAsync<bool>(conn, """
      SELECT (b.metadata->>'ephemeral_expires_at')::timestamptz = s.created_at + INTERVAL '60 seconds'
      FROM wh_event_body b JOIN wh_event_store s ON s.event_id = b.event_id WHERE b.event_id = @id
      """, eventId)).IsTrue();
  }

  [Test]
  public async Task AScheduledEventWithNoTimeToLive_CarriesNoExpiryAsync() {
    await using var conn = await _openAsync();
    var eventId = TrackedGuid.New().Value;

    await _storeAsync(conn, eventId, ttlSeconds: null, storedAgo: "10 minutes", dueIn: "2 hours");

    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT metadata ? 'ephemeral_expires_at' FROM wh_event_body WHERE event_id = @id", eventId)).IsFalse();
  }

  [Test]
  public async Task TheReverseScript_DatesAScheduledEventFromItsStoreTimeAgain_AndAppliedAgainFromItsDueTimeAsync() {
    await using var conn = await _openAsync();
    const string fromStoreTime = """
      SELECT (b.metadata->>'ephemeral_expires_at')::timestamptz = s.created_at + INTERVAL '60 seconds'
      FROM wh_event_body b JOIN wh_event_store s ON s.event_id = b.event_id WHERE b.event_id = @id
      """;
    var reversed = TrackedGuid.New().Value;
    var appliedAgain = TrackedGuid.New().Value;

    await _executeAsync(conn, _script("MigrationReversals." + MIGRATION + ".down.sql"));
    await _storeAsync(conn, reversed, ttlSeconds: 60, storedAgo: "10 minutes", dueIn: "2 hours");
    await _executeAsync(conn, _script("Migrations." + MIGRATION + ".sql"));
    await _storeAsync(conn, appliedAgain, ttlSeconds: 60, storedAgo: "10 minutes", dueIn: "2 hours");

    await Assert.That(await _scalarAsync<bool>(conn, fromStoreTime, reversed)).IsTrue()
      .Because("the release before 1831 dates every expiry from the store time");
    await Assert.That(await _scalarAsync<bool>(conn, fromStoreTime, appliedAgain)).IsFalse();
  }

  private static string _script(string resource) {
    using var stream = typeof(PostgresMigrationProvider).Assembly.GetManifestResourceStream("Whizbang.Data.Postgres." + resource)
      ?? throw new InvalidOperationException($"{resource} is embedded");
    using var reader = new StreamReader(stream);
    return MigrationConstants.Apply(reader.ReadToEnd().Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  // Stores one ephemeral event through store_outbox_messages, the path the dispatcher's outbox write takes, at a store
  // time and a scheduled_for both offset from the database's NOW().
  private static async Task _storeAsync(NpgsqlConnection conn, Guid eventId, int? ttlSeconds, string storedAgo, string? dueIn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM store_outbox_messages(
        jsonb_build_array(jsonb_strip_nulls(jsonb_build_object(
          'MessageId', @id, 'Destination', 'out-topic', 'MessageType', @type,
          'Envelope', jsonb_build_object('p', jsonb_build_object('n', 1), 'id', @id, 'h', '[]'::jsonb),
          'Metadata', CASE WHEN @ttl::int IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('ett', @ttl::int) END,
          'StreamId', @stream, 'IsEvent', true, 'Flags', @flags,
          'ScheduledFor', (NOW() + @due::interval)::text))),
        @instance, NOW() + INTERVAL '5 minutes', NOW() - @ago::interval, 10000)
      """;
    cmd.Parameters.AddWithValue("id", eventId);
    cmd.Parameters.AddWithValue("type", TYPE);
    cmd.Parameters.Add(new NpgsqlParameter("ttl", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)ttlSeconds ?? DBNull.Value });
    cmd.Parameters.AddWithValue("stream", TrackedGuid.New().Value);
    cmd.Parameters.AddWithValue("flags", EPHEMERAL);
    cmd.Parameters.Add(new NpgsqlParameter("due", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)dueIn ?? DBNull.Value });
    cmd.Parameters.AddWithValue("ago", storedAgo);
    cmd.Parameters.AddWithValue("instance", TrackedGuid.New().Value);
    _ = await cmd.ExecuteScalarAsync();
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, Guid id) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue(nameof(id), id);
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
