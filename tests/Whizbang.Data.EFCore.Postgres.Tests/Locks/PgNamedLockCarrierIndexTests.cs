// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Notifications;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.EFCore.Postgres.Tests.Locks;

/// <summary>
/// #3185: passive renewal finds a pending inbox or outbox row that carries a grant by the position the database gave the
/// row (its arrival or emission position), from the position the grant recorded, through a partial index of the rows that
/// carry any grant; never by the time the row records, which is the writing host's clock. Until those indexes are valid,
/// and for a holding granted before the grant recorded the positions, the probe keeps the time bound it had.
/// </summary>
/// <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
[Category("Shard2")]
public class PgNamedLockCarrierIndexTests : EFCoreTestBase {
  private const string INBOX_INDEX = "idx_inbox_lock_carriers";
  private const string OUTBOX_INDEX = "idx_outbox_lock_carriers";
  private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

  private PgOperatingStateStore _store() => new(
    Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(), new DriverConnectionStringFallback(ConnectionString));

  private static LockDefinition _exclusive(string name) => new(name + "-" + ((Guid)TrackedGuid.New()).ToString("N")[^6..], LockKind.Exclusive, 10);

  private static LockAcquireCall _call(LockDefinition definition) =>
    new([new LockRequest(definition, "tenant-1", "k1", LockMode.Exclusive, 1, _lease)], (Guid)TrackedGuid.New(), LockHolderKind.Operation, null);

  private static async Task<long> _grantAsync(PgOperatingStateStore store, string name) =>
    (await store.AcquireAsync(_call(_exclusive(name)), default)).Grants[0].Token;

  private static string _carrying(long token) =>
    "jsonb_build_object('MessageId', gen_random_uuid(), 'Hops', jsonb_build_array(jsonb_build_object('md', "
    + "jsonb_build_object('whizbang.locks', jsonb_build_array(jsonb_build_object('t', " + token + "::BIGINT, 'l', 'x'))))))";

  // A grant no holding here has: rows carrying it are in the carrier indexes, and carry nothing the tests grant.
  private const long OTHER_GRANT = 9_000_000_001;

  private const string ORDINARY = "jsonb_build_object('MessageId', gen_random_uuid(), 'Hops', jsonb_build_array(jsonb_build_object('md', '{}'::jsonb)))";

  private async Task<object?> _scalarAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return await cmd.ExecuteScalarAsync();
  }

  // The rows a host writes, recording the time the caller gives them (`at`), as store_outbox_messages and store_inbox_messages record p_now.
  private static string _outboxRows(string metadata, int count, string at) =>
    "INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, created_at) "
    + $"SELECT gen_random_uuid(), 'd', 'T', '{{}}', {metadata}, {at} FROM generate_series(1, {count})";

  private static string _inboxRows(string metadata, int count, string at) =>
    "INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at) "
    + $"SELECT gen_random_uuid(), 'h', 'T', '{{}}', {metadata}, {at} FROM generate_series(1, {count})";

  private const string FIVE_SECONDS_BEFORE_THE_GRANT =
    "(SELECT h.acquired_at - interval '5 seconds' FROM wh_lock_holdings h ORDER BY h.token DESC LIMIT 1)";

  // Only the lease runs out: the holdings keep the time they were granted at.
  private Task _lapseAsync() => _scalarAsync("UPDATE wh_lock_holdings SET lease_expires_at = now() - interval '1 second'");

  private async Task _buildCarrierIndexesAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Name is INBOX_INDEX or OUTBOX_INDEX)) {
      _ = await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
  }

  private static async Task<Dictionary<long, string>> _reapAsync(PgOperatingStateStore store) =>
    (await store.ReapAsync(100, TimeSpan.FromSeconds(30), default)).Holdings.ToDictionary(h => h.Token, h => h.Reason);

  /// <summary>
  /// #3185: a pending outbox row and a pending inbox row carry their holdings' grants, each written after the grant by a
  /// host whose clock runs five seconds behind the database's: the time each row records (the caller's p_now) is before
  /// the grant time the database recorded. Nothing else carries either grant.
  /// </summary>
  [Test]
  public async Task AnExpiredHolding_CarriedByARowAHostBehindTheDatabaseWrote_IsRenewed_NotVacatedAsync() {
    var store = _store();
    await _buildCarrierIndexesAsync();
    var byOutbox = await _grantAsync(store, "outbox-skew");
    _ = await _scalarAsync(_outboxRows(_carrying(byOutbox), 1, FIVE_SECONDS_BEFORE_THE_GRANT));
    var byInbox = await _grantAsync(store, "inbox-skew");
    _ = await _scalarAsync(_inboxRows(_carrying(byInbox), 1, FIVE_SECONDS_BEFORE_THE_GRANT));
    await _lapseAsync();

    var reasons = await _reapAsync(store);

    await Assert.That($"outbox {reasons[byOutbox]}, inbox {reasons[byInbox]}")
      .IsEqualTo($"outbox {LockReasons.RENEWED}, inbox {LockReasons.RENEWED}");
  }

  /// <summary>
  /// #3185: until the carrier indexes are valid (they are built after the migrations, on the maintainer's turn), and for a
  /// holding granted before its grant recorded the positions (a rolling deploy), a row is found by the time it records
  /// since the grant, as before, and nothing is read without an index.
  /// </summary>
  [Test]
  public async Task WithoutTheCarrierIndexes_OrForAHoldingGrantedBeforeThePositions_TheProbeKeepsItsTimeBoundAsync() {
    var store = _store();
    var beforeTheIndexes = await _grantAsync(store, "before-indexes");
    _ = await _scalarAsync(_outboxRows(_carrying(beforeTheIndexes), 1, "now()"));
    var legacy = await _grantAsync(store, "legacy");
    _ = await _scalarAsync("UPDATE wh_lock_holdings SET inbox_arrived_through = NULL, outbox_emitted_through = NULL WHERE token = @t",
      ("t", legacy));
    _ = await _scalarAsync(_inboxRows(_carrying(legacy), 1, "now()"));
    var nothing = await _grantAsync(store, "nothing");
    await _lapseAsync();
    var carriedBeforeTheIndexes = await _scalarAsync("SELECT _wh_lock_carried(token, acquired_at) FROM wh_lock_holdings WHERE token = @t",
      ("t", beforeTheIndexes));
    await _buildCarrierIndexesAsync();

    var reasons = await _reapAsync(store);

    await Assert.That(carriedBeforeTheIndexes is true).IsTrue().Because("no carrier index yet: the time bound finds the row");
    await Assert.That(reasons[beforeTheIndexes]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[legacy]).IsEqualTo(LockReasons.RENEWED).Because("a holding with no recorded position keeps the time bound");
    await Assert.That(reasons[nothing]).IsEqualTo(LockReasons.EXPIRED);
  }

  /// <summary>
  /// #3185: the carrier indexes hold only the rows whose metadata carries a grant, so an ordinary write adds no entry to
  /// them; it pays only the evaluation of the index's predicate. Counted by walking each whole index (the index entries it
  /// returns), with the sequential and bitmap scans that could stand in for it turned off.
  /// </summary>
  [Test]
  public async Task TheCarrierIndexes_HoldOnlyRowsThatCarryAGrant_SoAnOrdinaryWriteAddsNoEntryAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _buildCarrierIndexesAsync();
    await _execAsync(conn, _outboxRows(ORDINARY, 50, "now()") + "; " + _outboxRows("'{}'::jsonb", 10, "now()") + "; "
      + _outboxRows(_carrying(OTHER_GRANT), 3, "now()") + "; "
      + _inboxRows(ORDINARY, 50, "now()") + "; " + _inboxRows("'{}'::jsonb", 10, "now()") + "; "
      + _inboxRows(_carrying(OTHER_GRANT), 4, "now()"));
    var predicate = ConcurrentIndexBuild.FrameworkIndexes.Single(i => i.Name == OUTBOX_INDEX).Predicate;

    await _execAsync(conn, "BEGIN; SET LOCAL enable_seqscan = off; SET LOCAL enable_bitmapscan = off");
    var before = await _readAsync(conn);
    await _execAsync(conn, $"""
      SELECT count(*) FROM wh_outbox WHERE {predicate} AND emission_position > 0;
      SELECT count(*) FROM wh_inbox WHERE {predicate} AND arrival_position > 0;
      """);
    var after = await _readAsync(conn);
    await _execAsync(conn, "ROLLBACK");

    await Assert.That(after[$"wh_outbox {OUTBOX_INDEX}"] - before[$"wh_outbox {OUTBOX_INDEX}"]).IsEqualTo(3L)
      .Because("the outbox carrier index holds the 3 rows that carry a grant, and none of the 60 that do not");
    await Assert.That(after[$"wh_inbox {INBOX_INDEX}"] - before[$"wh_inbox {INBOX_INDEX}"]).IsEqualTo(4L)
      .Because("the inbox carrier index holds the 4 rows that carry a grant, and none of the 60 that do not");
  }

  private const int WRITTEN_BEFORE_THE_GRANT = 10_000;
  private const int WRITTEN_SINCE_THE_GRANT = 3;
  // Planning a walk may read the lowest and highest entry of an index it considers (measured in the commit report).
  private const int PLANNER_ENDPOINT_READS = 4;

  /// <summary>
  /// #3185: the inbox and outbox probes read the carrier index from the grant's position and never a row written before
  /// the grant: each table holds a backlog from before the grant (half of it carrying other grants, so it is in the carrier
  /// index), and a few rows since, none carrying this grant, so each walk runs to its end and finds nothing.
  /// </summary>
  /// <remarks>
  /// Measured inside the call's own transaction (index entries returned, and rows read by sequential scans, on each
  /// table), which does not depend on the machine, so the ceiling is absolute.
  /// </remarks>
  [Test]
  public async Task TheInboxAndOutboxProbes_ReadOnlyTheCarriersWrittenSinceTheGrantAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    const int HALF = WRITTEN_BEFORE_THE_GRANT / 2;
    await _execAsync(conn, "ALTER TABLE wh_outbox SET (autovacuum_enabled = false); ALTER TABLE wh_inbox SET (autovacuum_enabled = false); "
      + _outboxRows(ORDINARY, HALF, "now()") + "; " + _outboxRows(_carrying(OTHER_GRANT), HALF, "now()") + "; "
      + _inboxRows(ORDINARY, HALF, "now()") + "; " + _inboxRows(_carrying(OTHER_GRANT), HALF, "now()"));
    await _buildCarrierIndexesAsync();
    await _execAsync(conn, "ANALYZE wh_outbox; ANALYZE wh_inbox");
    var store = _store();
    var held = await _grantAsync(store, "bounded");
    await _execAsync(conn, _outboxRows(_carrying(held + 1000), WRITTEN_SINCE_THE_GRANT, "now()") + "; "
      + _outboxRows(ORDINARY, WRITTEN_SINCE_THE_GRANT, "now()") + "; "
      + _inboxRows(_carrying(held + 1000), WRITTEN_SINCE_THE_GRANT, "now()") + "; "
      + _inboxRows(ORDINARY, WRITTEN_SINCE_THE_GRANT, "now()"));
    await _lapseAsync();

    await _execAsync(conn, "BEGIN");
    var before = await _readAsync(conn);
    await using (var probe = new NpgsqlCommand("SELECT _wh_lock_carried(h.token, h.acquired_at) FROM wh_lock_holdings h WHERE h.token = @t", conn)) {
      probe.Parameters.AddWithValue("t", held);
      await Assert.That(await probe.ExecuteScalarAsync() is false).IsTrue().Because("nothing carries the grant");
    }
    var after = await _readAsync(conn);
    await _execAsync(conn, "ROLLBACK");
    var read = after.ToDictionary(kv => kv.Key, kv => kv.Value - before.GetValueOrDefault(kv.Key));
    var described = string.Join(", ", read.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key} {kv.Value}"));
    Console.WriteLine($"carried probe over {WRITTEN_BEFORE_THE_GRANT} rows per table before the grant: {described}");

    await Assert.That(read.Where(kv => kv.Key.StartsWith("seq ", StringComparison.Ordinal)).Sum(kv => kv.Value)).IsEqualTo(0L)
      .Because($"no inbox or outbox is read end to end ({described})");
    foreach (var (table, index) in new[] { ("wh_inbox", INBOX_INDEX), ("wh_outbox", OUTBOX_INDEX) }) {
      await Assert.That(read.GetValueOrDefault($"{table} {index}")).IsEqualTo((long)WRITTEN_SINCE_THE_GRANT)
        .Because($"the walk reads the {WRITTEN_SINCE_THE_GRANT} carriers written to {table} since the grant ({described})");
      await Assert.That(read.Where(kv => kv.Key.StartsWith(table + " ", StringComparison.Ordinal)).Sum(kv => kv.Value))
        .IsLessThanOrEqualTo(WRITTEN_SINCE_THE_GRANT + PLANNER_ENDPOINT_READS)
        .Because($"never the {WRITTEN_BEFORE_THE_GRANT} rows of {table} written before it ({described})");
    }
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  // Index entries returned by each index of the two tables (by table), and rows read by sequential scans of each table
  // (seq), so far in this transaction.
  private static async Task<Dictionary<string, long>> _readAsync(NpgsqlConnection conn) {
    var read = new Dictionary<string, long>(StringComparer.Ordinal);
    await using var cmd = new NpgsqlCommand("""
      SELECT i.indrelid::regclass::text || ' ' || i.indexrelid::regclass::text, pg_stat_get_xact_tuples_returned(i.indexrelid)
      FROM pg_index i WHERE i.indrelid IN ('wh_inbox'::regclass, 'wh_outbox'::regclass)
      UNION ALL
      SELECT 'seq ' || t::regclass::text, pg_stat_get_xact_tuples_returned(t)
      FROM unnest(ARRAY['wh_inbox'::regclass, 'wh_outbox'::regclass]) t
      """, conn);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      read[reader.GetString(0)] = reader.GetInt64(1);
    }
    return read;
  }
}
