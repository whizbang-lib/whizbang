// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A row stored while its partition changes owner names the former owner as its intake owner, and no claimer reads another
/// owner's range (#3440). The maintainer's sweep re-stamps it however long after the flip it first runs: a flip stays open
/// until one sweep has run a grace after it, and a row whose flip nobody remembers is found by a bounded check.
/// </summary>
/// <remarks>
/// The race is real: the store runs in a transaction that is still open when the flip commits. What is simulated is only
/// how long ago it happened, by moving the stored times back on the database's clock.
/// </remarks>
/// <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1960_AFlipStaysOpenUntilASweepHasReStampedIt.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class IntakeRestampSqlTests : EFCoreTestBase {
  private const string OUTBOX = "wh_outbox";
  private const string INBOX = "wh_inbox_state";
  private const string PERSPECTIVE_WORK = "wh_perspective_events";
  private const string SWEEP = "SELECT wh_release_lapsed_leases(INTERVAL '10 minutes')";

  /// <summary>An instance that owns no partition and left no record of a flip.</summary>
  private static readonly Guid _gone = new("00000000-0000-0000-0000-0000000000ff");

  // --- a flip stays open until a sweep has run a grace after it ------------------------------------------------

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE_WORK)]
  public async Task AStoreThatCommitsAfterAFlip_IsReStampedAndClaimed_HoweverLateTheFirstSweepRunsAsync(string table) {
    await using var conn = await OpenAsync(ConnectionString);
    await BuildIntakeIndexesAsync(conn);
    var (raced, _) = await _raceAStoreWithTheFlipAsync(conn, table);
    await _moveBackAsync(conn, "3 hours");
    var before = await _ownerAsync(conn, table, raced);
    await ClaimAsync(conn, B);
    var takenBefore = await _holderAsync(conn, table, raced);

    await using var context = CreateDbContext();
    _ = await _coordinator(context).ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10));

    await Assert.That(before).IsEqualTo(A).Because("the store read A, and the flip could not see a row not yet committed");
    await Assert.That(takenBefore).IsNull().Because("the partition's owner does not read a row that names another");
    await Assert.That(await _ownerAsync(conn, table, raced)).IsEqualTo(B)
      .Because("no sweep had run since the flip, so the flip is still open, three hours later");
    await ClaimAsync(conn, B);
    await Assert.That(await _holderAsync(conn, table, raced)).IsEqualTo(B).Because("the partition's owner now reads it, and takes it");
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE_WORK)]
  public async Task AnOpenFlip_ReachesItsRow_WithoutTheBoundedCheckFindingItAsync(string table) {
    // The bounded check reads one row, an older one A still owns, so only the flip's own record leads to the raced row.
    await using var conn = await OpenAsync(ConnectionString);
    var (raced, older) = await _raceAStoreWithTheFlipAsync(conn, table);
    await _moveBackAsync(conn, "3 hours");
    await _settingAsync(conn, "intake_check_rows", "1");

    await ExecAsync(conn, SWEEP);

    await Assert.That(await _ownerAsync(conn, table, raced)).IsEqualTo(B);
    await Assert.That(await _ownerAsync(conn, table, older)).IsEqualTo(A).Because("A still owns that row's partition");
  }

  [Test]
  public async Task AFlip_StaysOpenThroughASweepWithinTheGrace_AndIsSettledByTheFirstOneAfterItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    _ = await _storeAsync(conn, OUTBOX, await StreamOnAsync(conn, odd: false));
    var odd = await StreamOnAsync(conn, odd: true);
    await PublishAsync(conn, role, [A, B]);
    await _settingAsync(conn, "intake_check_rows", "1");
    await using var storer = await OpenAsync(ConnectionString);
    await using var store = await storer.BeginTransactionAsync();
    var raced = await _storeAsync(storer, OUTBOX, odd, store);
    await HandOverAllAsync(conn, A);

    await ExecAsync(conn, SWEEP);
    var openAfterTheFirst = await _openAsync(conn, A);
    await store.CommitAsync();
    await _moveBackAsync(conn, "3 hours");
    await ExecAsync(conn, SWEEP);

    await Assert.That(openAfterTheFirst).IsTrue()
      .Because("a store that read the former owner may still be uncommitted when a sweep runs within the grace");
    await Assert.That(await _ownerAsync(conn, OUTBOX, raced)).IsEqualTo(B);
    await Assert.That(await _openAsync(conn, A)).IsFalse().Because("one sweep has run a grace after the flip");
  }

  [Test]
  public async Task AFlipOlderThanADay_IsReStampedBeforeItsRecordIsRemovedAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var (raced, _) = await _raceAStoreWithTheFlipAsync(conn, OUTBOX);
    await _moveBackAsync(conn, "2 days");
    await _settingAsync(conn, "intake_check_rows", "1");

    await ExecAsync(conn, SWEEP);

    await Assert.That(await _ownerAsync(conn, OUTBOX, raced)).IsEqualTo(B);
    await Assert.That(await ScalarAsync<long>(conn, "SELECT count(*) FROM wh_partition_flips")).IsEqualTo(0L)
      .Because("a settled record is removed a day after its flip");
  }

  // --- a row a live instance is working on ----------------------------------------------------------------------

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE_WORK)]
  public async Task ARowUnderALiveLease_IsLeftToItsHolder_AndReStampedOnceTheLeaseIsOverAsync(string table) {
    await using var conn = await OpenAsync(ConnectionString);
    var (raced, _) = await _raceAStoreWithTheFlipAsync(conn, table);
    await _moveBackAsync(conn, "3 hours");
    await ExecAsync(conn, $"UPDATE {table} SET instance_id = @a, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE {_key(table)} = @id", ("a", A), ("id", raced));

    await ExecAsync(conn, SWEEP);
    var whileWorking = await _ownerAsync(conn, table, raced);
    var kept = await _openAsync(conn, A) || await _dueAsync(conn, A);
    await ExecAsync(conn, $"UPDATE {table} SET instance_id = NULL, lease_expiry = NULL WHERE {_key(table)} = @id", ("id", raced));
    await ExecAsync(conn, SWEEP);

    await Assert.That(whileWorking).IsEqualTo(A).Because("its holder is working on it");
    await Assert.That(kept).IsTrue().Because("the re-stamp is not finished while it passed over a row");
    await Assert.That(await _ownerAsync(conn, table, raced)).IsEqualTo(B).Because("nobody holds it now");
  }

  // --- rows already stranded, with no record of the flip ----------------------------------------------------------

  [Test]
  [Arguments(OUTBOX, 150, true, true)]
  [Arguments(OUTBOX, 150, true, false)]
  [Arguments(PERSPECTIVE_WORK, 150, true, true)]
  [Arguments(PERSPECTIVE_WORK, 150, true, false)]
  [Arguments(INBOX, 50, true, true)]
  [Arguments(INBOX, 150, true, true)]
  [Arguments(INBOX, 150, true, false)]
  [Arguments(INBOX, 250, true, true)]
  [Arguments(INBOX, 450, true, true)]
  [Arguments(INBOX, 150, false, true)]
  public async Task ARowWhoseFormerOwnerHasNoFlipRecord_IsRecoveredAsync(string table, int priority, bool isEvent, bool indexed) {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    if (indexed) {
      await BuildIntakeIndexesAsync(conn);
    }
    var stranded = await _storeAsync(conn, table, await StreamOnAsync(conn, odd: true));
    await ExecAsync(conn, $"UPDATE {table} SET intake_owner = @g, priority = @p WHERE {_key(table)} = @id", ("g", _gone), ("p", priority), ("id", stranded));
    if (table == INBOX) {
      await ExecAsync(conn, "UPDATE wh_inbox_state SET is_event = @e WHERE message_id = @id", ("e", isEvent), ("id", stranded));
    }
    await ExecAsync(conn, "DELETE FROM wh_partition_flips");

    await using var context = CreateDbContext();
    _ = await _coordinator(context).ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10));

    await Assert.That(await _ownerAsync(conn, table, stranded)).IsEqualTo(B);
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE_WORK)]
  public async Task ARowNamingALiveFormerOwner_WithNoFlipRecord_IsRecoveredAsync(string table) {
    await using var conn = await OpenAsync(ConnectionString);
    var (raced, older) = await _raceAStoreWithTheFlipAsync(conn, table);
    await _moveBackAsync(conn, "2 days");
    await ExecAsync(conn, "DELETE FROM wh_partition_flips");

    await ExecAsync(conn, SWEEP);

    await Assert.That(await _ownerAsync(conn, table, raced)).IsEqualTo(B);
    await Assert.That(await _ownerAsync(conn, table, older)).IsEqualTo(A);
  }

  [Test]
  public async Task AGoneOwnersRow_BehindMoreRowsThanTheCheckReads_IsFoundThroughTheOwnerIndexAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await BuildIntakeIndexesAsync(conn);
    await _settingAsync(conn, "intake_check_rows", "1");
    for (var i = 0; i < 3; i++) {
      _ = await _storeAsync(conn, OUTBOX, await StreamOnAsync(conn, odd: false));
    }
    var stranded = await _storeAsync(conn, OUTBOX, await StreamOnAsync(conn, odd: true));
    await ExecAsync(conn, "UPDATE wh_outbox SET intake_owner = @g WHERE message_id = @id; DELETE FROM wh_partition_flips", ("g", _gone), ("id", stranded));

    await ExecAsync(conn, SWEEP);

    await Assert.That(await _ownerAsync(conn, OUTBOX, stranded)).IsEqualTo(B);
  }

  [Test]
  public async Task TheCheck_GoesOnWhereItStopped_SoItReachesEveryRow_AndStartsAgainAtTheEndAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await _settingAsync(conn, "intake_check_rows", "2");
    for (var i = 0; i < 4; i++) {
      _ = await _storeAsync(conn, OUTBOX, await StreamOnAsync(conn, odd: false));
    }
    var stranded = await _storeAsync(conn, OUTBOX, await StreamOnAsync(conn, odd: true));
    await ExecAsync(conn, "UPDATE wh_outbox SET intake_owner = @g WHERE message_id = @id; DELETE FROM wh_partition_flips", ("g", _gone), ("id", stranded));

    var owners = new List<Guid?>();
    for (var i = 0; i < 3; i++) {
      await ExecAsync(conn, SWEEP);
      owners.Add(await _ownerAsync(conn, OUTBOX, stranded));
    }
    var again = await _storeAsync(conn, OUTBOX, await StreamOnAsync(conn, odd: true));
    await ExecAsync(conn, "UPDATE wh_outbox SET intake_owner = @g, message_id = '00000000-0000-7000-8000-000000000001' WHERE message_id = @id", ("g", _gone), ("id", again));
    await ExecAsync(conn, SWEEP);

    await Assert.That(owners).IsEquivalentTo(new Guid?[] { _gone, _gone, B }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each sweep reads two rows of five, in id order");
    await Assert.That(await _ownerAsync(conn, OUTBOX, new Guid("00000000-0000-7000-8000-000000000001"))).IsEqualTo(B)
      .Because("after the last row the next sweep starts at the first again");
  }

  [Test]
  public async Task AnotherSessionsRow_IsNotWaitedFor_AndTheNextSweepReStampsItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var (raced, _) = await _raceAStoreWithTheFlipAsync(conn, OUTBOX);
    await _moveBackAsync(conn, "3 hours");
    await using var holder = await OpenAsync(ConnectionString);
    await using var hold = await holder.BeginTransactionAsync();
    await ExecAsync(holder, "SELECT 1 FROM wh_outbox WHERE message_id = @id FOR UPDATE", ("id", raced));
    await ExecAsync(conn, "SET lock_timeout = '10s'");

    await ExecAsync(conn, SWEEP);
    var whileHeld = await _ownerAsync(conn, OUTBOX, raced);
    await hold.RollbackAsync();
    await ExecAsync(conn, SWEEP);

    await Assert.That(whileHeld).IsEqualTo(A);
    await Assert.That(await _ownerAsync(conn, OUTBOX, raced)).IsEqualTo(B).Because("the flip was not settled by a sweep that passed over a row");
  }

  [Test]
  public async Task AFlipInProgress_IsNotWaitedForAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await using var flipper = await OpenAsync(ConnectionString);
    await using var flip = await flipper.BeginTransactionAsync();
    await ExecAsync(flipper, "UPDATE wh_partition_flips SET flipped_at = clock_timestamp() WHERE old_owner_instance_id = @a", ("a", A));
    await ExecAsync(conn, "SET lock_timeout = '10s'");

    await ExecAsync(conn, SWEEP);
    await flip.CommitAsync();

    await Assert.That(await _openAsync(conn, A)).IsTrue().Because("the flip recorded since is re-stamped by the next sweep");
  }

  // --- cost -----------------------------------------------------------------------------------------------------

  [Test]
  [Timeout(600000)]
  public async Task ASweepWithNothingStranded_DoesNotReadTheBacklogAsync(CancellationToken cancellationToken) {
    const int backlog = 20_000;
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await BuildIntakeIndexesAsync(conn);
    await _fillAsync(conn, backlog);
    await _settingAsync(conn, "intake_check_rows", "50");
    await ExecAsync(conn, "UPDATE wh_partition_flips SET flipped_at = NOW() - INTERVAL '1 hour', restamped_to = NOW()");
    await ExecAsync(conn, "VACUUM (ANALYZE) wh_outbox, wh_inbox_state, wh_perspective_events, wh_partition_ownership");
    await ExecAsync(conn, "LOAD 'auto_explain'; SET auto_explain.log_analyze = on");

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, () => ExecAsync(conn, SWEEP));

    foreach (var table in new[] { OUTBOX, INBOX, PERSPECTIVE_WORK }) {
      var read = _rowsRead(plans, table);
      Console.WriteLine($"#3440 {table}: {read} of {backlog} rows read by a sweep with nothing stranded");
      await Assert.That(read).IsGreaterThan(0L).Because("the check reads its bound");
      await Assert.That(read).IsLessThanOrEqualTo(100L)
        .Because($"the sweep reads the check's 50 rows and one row per owner and index of {table}, never its backlog of {backlog}");
    }
  }

  // --- helpers ----------------------------------------------------------------------------------------------------

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext context) =>
    new(context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  /// <summary>
  /// A store on a partition handed from A to B, its transaction open across the flip, and an older row on a partition A
  /// keeps. Both name A.
  /// </summary>
  private async Task<(Guid Raced, Guid Older)> _raceAStoreWithTheFlipAsync(NpgsqlConnection conn, string table) {
    var role = await MapModeAsync(conn);
    var older = await _storeAsync(conn, table, await StreamOnAsync(conn, odd: false));
    var odd = await StreamOnAsync(conn, odd: true);
    await PublishAsync(conn, role, [A, B]);
    await using var storer = await OpenAsync(ConnectionString);
    await using var store = await storer.BeginTransactionAsync();
    var raced = await _storeAsync(storer, table, odd, store);

    await HandOverAllAsync(conn, A);
    await store.CommitAsync();
    return (raced, older);
  }

  /// <summary>Makes everything stored so far, the flips included, that much older on the database's clock.</summary>
  private static Task _moveBackAsync(NpgsqlConnection conn, string interval) => ExecAsync(conn, $"""
    UPDATE wh_partition_flips SET flipped_at = flipped_at - INTERVAL '{interval}', restamped_to = restamped_to - INTERVAL '{interval}';
    UPDATE wh_outbox SET created_at = created_at - INTERVAL '{interval}';
    UPDATE wh_inbox_state SET received_at = received_at - INTERVAL '{interval}';
    UPDATE wh_perspective_events SET created_at = created_at - INTERVAL '{interval}';
    """);

  private static Task _settingAsync(NpgsqlConnection conn, string key, string value) => ExecAsync(conn, """
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES (@k, @v, 'integer', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
    """, ("k", key), ("v", value));

  private static string _key(string table) => table == PERSPECTIVE_WORK ? "event_work_id" : "message_id";

  private static async Task<Guid?> _ownerAsync(NpgsqlConnection conn, string table, Guid id) =>
    await ScalarAsync<object>(conn, $"SELECT intake_owner FROM {table} WHERE {_key(table)} = @id", ("id", id)) is Guid owner ? owner : null;

  private static async Task<Guid?> _holderAsync(NpgsqlConnection conn, string table, Guid id) =>
    await ScalarAsync<object>(conn, $"SELECT instance_id FROM {table} WHERE {_key(table)} = @id", ("id", id)) is Guid holder ? holder : null;

  /// <summary>Whether no finished re-stamp covers the instance's last flip yet.</summary>
  private static Task<bool> _openAsync(NpgsqlConnection conn, Guid owner) => ScalarAsync<bool>(conn,
    "SELECT COALESCE(restamped_to, '-infinity') < flipped_at FROM wh_partition_flips WHERE old_owner_instance_id = @o", ("o", owner));

  private static Task<bool> _dueAsync(NpgsqlConnection conn, Guid owner) => ScalarAsync<bool>(conn,
    "SELECT restamp_due_to IS NOT NULL FROM wh_partition_flips WHERE old_owner_instance_id = @o", ("o", owner));

  /// <summary>Stores one row through the table's store function, in the given transaction, returning its key.</summary>
  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, string table, Guid stream, NpgsqlTransaction? transaction = null) {
    if (table == INBOX) {
      return await StoreAsync(conn, stream, transaction);
    }
    var id = (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = transaction;
    if (table == OUTBOX) {
      cmd.CommandText = "SELECT count(*) FROM store_outbox_messages(@p::jsonb, NULL, NULL, NOW(), 10000)";
      cmd.Parameters.AddWithValue("p", $$"""
        [{"MessageId":"{{id}}","Destination":"test-topic","MessageType":"TestMessage","EnvelopeType":"MessageEnvelope",
          "Envelope":{"p":{"n":1} },"Metadata":{},"Scope":null,"StreamId":"{{stream}}","IsEvent":false}]
        """);
      _ = await cmd.ExecuteScalarAsync();
      return id;
    }
    cmd.CommandText = """
      SELECT count(*) FROM store_perspective_events(@p::jsonb, NULL, NULL, NOW(), 10000);
      SELECT event_work_id FROM wh_perspective_events WHERE event_id = @e;
      """;
    cmd.Parameters.AddWithValue("p", $$"""[{"StreamId":"{{stream}}","PerspectiveName":"{{PERSPECTIVE}}","EventId":"{{id}}"}]""");
    cmd.Parameters.AddWithValue("e", id);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.NextResultAsync();
    await reader.ReadAsync();
    return reader.GetGuid(0);
  }

  /// <summary>The intake indexes, as the maintenance step builds them after the migrations.</summary>
  internal static async Task BuildIntakeIndexesAsync(NpgsqlConnection conn) {
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table is OUTBOX or INBOX or PERSPECTIVE_WORK)) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
  }

  /// <summary>A backlog on each queue, every row naming its partition's owner; the inbox's spread over its lanes.</summary>
  private static async Task _fillAsync(NpgsqlConnection conn, int rows) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandTimeout = 300;
    cmd.CommandText = """
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number, intake_owner)
      SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0, NOW(), gen_random_uuid(), o.partition_number, o.owner_instance_id
      FROM generate_series(1, @n) g JOIN wh_partition_ownership o ON o.partition_number = g % 10000;
      WITH messages AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
        SELECT gen_random_uuid(), 'TestHandler', 'TestEvent', '{}', '{}', NOW(), gen_random_uuid() FROM generate_series(1, @n)
        RETURNING message_id, stream_id, received_at),
      numbered AS (SELECT m.*, row_number() OVER () AS g FROM messages m)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, intake_owner)
      SELECT m.message_id, m.stream_id, m.received_at, (ARRAY[50, 150, 250, 450])[1 + m.g % 4], m.g % 5 <> 0, 1, 0, o.partition_number, o.owner_instance_id
      FROM numbered m JOIN wh_partition_ownership o ON o.partition_number = m.g % 10000;
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, intake_owner)
      SELECT gen_random_uuid(), gen_random_uuid(), 'Test.Perspective', gen_random_uuid(), o.partition_number, 0, 0, NOW(), o.owner_instance_id
      FROM generate_series(1, @n) g JOIN wh_partition_ownership o ON o.partition_number = g % 10000;
      """;
    cmd.Parameters.AddWithValue("n", rows);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The rows every scan of the table read, those its filters passed over included.</summary>
  private static long _rowsRead(List<JsonElement> plans, string table) =>
    (long)plans.SelectMany(p => WorkTableLockOrder.Nodes(p.GetProperty("Plan")))
      .Where(n => n.TryGetProperty("Relation Name", out var r) && r.GetString() == table && n.TryGetProperty("Actual Loops", out _))
      .Sum(n => n.GetProperty("Actual Loops").GetDouble()
        * (n.GetProperty("Actual Rows").GetDouble()
          + (n.TryGetProperty("Rows Removed by Filter", out var f) ? f.GetDouble() : 0)
          + (n.TryGetProperty("Rows Removed by Index Recheck", out var x) ? x.GetDouble() : 0)));
}
