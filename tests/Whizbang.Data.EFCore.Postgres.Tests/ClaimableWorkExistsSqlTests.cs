// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// <c>wh_claimable_work_exists</c> (#2958): whether an instance could take work of one queue now. The pull sources ask it;
/// these cases pin the parts of its answer the pull sources do not reach: the caller's own idle admission, another
/// holder's lapsed lease when asked for, coalesce-pending and processed rows, a lease of its own in a partition that
/// moved away, and the bound on how many candidates a tick examines.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#pull-sources</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1110_AWakeAsksForWorkTheInstanceCouldTakeNow.sql</code-under-test>
[Category("Shard3")]
public class ClaimableWorkExistsSqlTests : EFCoreTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const short OUTBOX = 0;
  private const short INBOX = 1;
  private const short PERSPECTIVE = 2;
  private const int MINE = 2;
  private const int PEERS = 1;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");

  [Test]
  public async Task TheHelper_IsStableAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await _scalarAsync<string>(conn,
      "SELECT provolatile::text FROM pg_proc WHERE proname = 'wh_claimable_work_exists'")).IsEqualTo("s")
      .Because("it reads and writes nothing");
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task InMapMode_AWindowFullOfAPeersRows_IsTakenAsWork_SoATickStaysBoundedAsync(short queue) {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    for (var i = 0; i < 499; i++) {
      await _rowAsync(conn, queue, PEERS);
    }
    var belowTheWindow = await _existsAsync(conn, queue);
    await _rowAsync(conn, queue, PEERS);

    await Assert.That(belowTheWindow).IsFalse().Because("499 rows of B's, every one examined, none A's");
    await Assert.That(await _existsAsync(conn, queue)).IsTrue()
      .Because("500 candidates examined without one of A's: the answer is taken as yes rather than read further, "
        + "an extra wake the claim settles, never a missed one");
  }

  /// <summary>
  /// A candidate that names neither partition nor stream is claimable in either ownership mode: the row filter answers
  /// such a row for work without a stream, and as its "undecided" row when it could not settle a question within its
  /// bound. Work without a partition is anyone's (wh_i_own answers 0), and no instance holds a stream that is not named.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ACandidateWithNeitherPartitionNorStream_IsWork_InEitherModeAsync(bool byMap) {
    await using var conn = await _openAsync();
    if (byMap) {
      await _twoOwnerMapAsync(conn);
    }
    await _execAsync(conn, """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@id, 'TestHandler', 'TestMessage', '{}', '{}', NOW() - INTERVAL '1 minute', NULL, FALSE, 150)
        RETURNING message_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT m.message_id, NULL, m.received_at, 150, FALSE, 0, 0, NULL FROM m
      """, ("id", (Guid)TrackedGuid.New()));

    await Assert.That(await _existsAsync(conn, INBOX)).IsTrue()
      .Because("a candidate with no partition and no stream must never be dropped by the ownership test: "
        + "dropping it would answer no where the claim would take a row");
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task ItsOwnLapsedLease_NotYetDue_IsNoWorkAsync(short queue) {
    await using var conn = await _openAsync();
    await _rowAsync(conn, queue, MINE, holder: _a, leaseSeconds: -1);
    await _execAsync(conn, $"UPDATE {_table(queue)} SET scheduled_for = NOW() + INTERVAL '1 day'");

    await Assert.That(await _existsAsync(conn, queue, peerLapsedLeases: true)).IsFalse()
      .Because("the acquisitions' expired lanes take only rows that are due");
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task NothingPending_IsNoWorkAsync(short queue) {
    await using var conn = await _openAsync();

    await Assert.That(await _existsAsync(conn, queue)).IsFalse();
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task AProcessedRow_IsNoWorkAsync(short queue) {
    await using var conn = await _openAsync();
    await _rowAsync(conn, queue, MINE);
    await _execAsync(conn, $"UPDATE {_table(queue)} SET processed_at = NOW()");

    await Assert.That(await _existsAsync(conn, queue)).IsFalse();
  }

  [Test]
  public async Task ACoalescePendingOutboxRow_IsNoWork_ItWaitsForTheCoalesceWorkerAsync() {
    await using var conn = await _openAsync();
    await _rowAsync(conn, OUTBOX, MINE);
    await _execAsync(conn, "UPDATE wh_outbox SET coalesce_group = 'group'");

    await Assert.That(await _existsAsync(conn, OUTBOX)).IsFalse();
  }

  [Test]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task AFreshIdleBandRow_CountsOnlyWhenTheCallerAdmitsTheBandAsync(short queue) {
    await using var conn = await _openAsync();
    await _rowAsync(conn, queue, MINE, priority: 450);

    var byTimeBound = await _existsAsync(conn, queue);
    var withheld = await _existsAsync(conn, queue, idleAdmitted: false);
    var admitted = await _existsAsync(conn, queue, idleAdmitted: true);

    await Assert.That(byTimeBound).IsFalse().Because("a minute old is inside the 30-minute trickle bound");
    await Assert.That(withheld).IsFalse();
    await Assert.That(admitted).IsTrue().Because("a settled service admits the band at once (167)");
  }

  [Test]
  public async Task APerspectiveIdleBandEventPastItsTrickleBound_CountsAsync() {
    await using var conn = await _openAsync();
    await _rowAsync(conn, PERSPECTIVE, MINE, priority: 450);
    await _execAsync(conn, "UPDATE wh_perspective_events SET created_at = NOW() - INTERVAL '31 minutes'");

    await Assert.That(await _existsAsync(conn, PERSPECTIVE)).IsTrue();
  }

  [Test]
  public async Task AnInboxCommandAboveTheIdleBound_IsNotIdleBandWorkAsync() {
    await using var conn = await _openAsync();
    await _rowAsync(conn, INBOX, MINE, priority: 450, isEvent: false);

    await Assert.That(await _existsAsync(conn, INBOX)).IsTrue()
      .Because("the idle band is events only (167); a command keeps its lane whatever its number");
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task APeersLapsedLease_CountsOnlyWhenAskedForAsync(short queue) {
    await using var conn = await _openAsync();
    await _rowAsync(conn, queue, MINE, holder: _b, leaseSeconds: -1);

    var notAsked = await _existsAsync(conn, queue);
    var asked = await _existsAsync(conn, queue, peerLapsedLeases: true);

    await Assert.That(notAsked).IsFalse();
    await Assert.That(asked).IsTrue().Because("the claim's acquisitions take another holder's lapsed lease");
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task APeersLiveLease_IsNeverWorkAsync(short queue) {
    await using var conn = await _openAsync();
    await _rowAsync(conn, queue, MINE, holder: _b, leaseSeconds: 300);

    await Assert.That(await _existsAsync(conn, queue, peerLapsedLeases: true)).IsFalse();
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task InMapMode_ItsOwnLapsedLease_CountsOnlyInAPartitionItStillOwnsAsync(short queue) {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _rowAsync(conn, queue, PEERS, holder: _a, leaseSeconds: -1);
    var movedAway = await _existsAsync(conn, queue);
    await _rowAsync(conn, queue, MINE, holder: _a, leaseSeconds: -1);

    await Assert.That(movedAway).IsFalse().Because("the partition is B's now; only B may take the row (wh_i_own)");
    await Assert.That(await _existsAsync(conn, queue)).IsTrue();
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task InMapMode_APeersLapsedLease_CountsOnlyInThePartitionsItOwnsAsync(short queue) {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _rowAsync(conn, queue, PEERS, holder: _b, leaseSeconds: -1);
    var peers = await _existsAsync(conn, queue, peerLapsedLeases: true);
    await _rowAsync(conn, queue, MINE, holder: _b, leaseSeconds: -1);

    await Assert.That(peers).IsFalse();
    await Assert.That(await _existsAsync(conn, queue, peerLapsedLeases: true)).IsTrue();
  }

  [Test]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task InMapMode_AnAdmittedIdleBandRow_CountsOnlyInThePartitionsItOwnsAsync(short queue) {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _rowAsync(conn, queue, PEERS, priority: 450);
    var peers = await _existsAsync(conn, queue, idleAdmitted: true);
    await _rowAsync(conn, queue, MINE, priority: 450);

    await Assert.That(peers).IsFalse();
    await Assert.That(await _existsAsync(conn, queue, idleAdmitted: true)).IsTrue();
  }

  [Test]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task AnAdmittedIdleBandRow_OnALiveInstancesStream_IsNoWorkAsync(short queue) {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    await _execAsync(conn, "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, 'pooled')", ("inst", _b));
    await _execAsync(conn, """
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES (@stream, 2, @owner, NOW(), NOW() + INTERVAL '5 minutes')
      """, ("stream", stream), ("owner", _b));
    await _rowAsync(conn, queue, MINE, priority: 450, stream: stream);

    await Assert.That(await _existsAsync(conn, queue, idleAdmitted: true)).IsFalse();
  }

  // --- helpers ------------------------------------------------------------------------------------

  private static string _table(short queue) => queue switch {
    OUTBOX => "wh_outbox",
    INBOX => "wh_inbox_state",
    _ => "wh_perspective_events",
  };

  private static Task<bool> _existsAsync(NpgsqlConnection conn, short queue, bool? idleAdmitted = null, bool peerLapsedLeases = false) =>
    _scalarAsync<bool>(conn, "SELECT wh_claimable_work_exists(@queue, @a, NOW(), @idle::boolean, @peers)",
      ("queue", queue), ("a", _a), ("idle", (object?)idleAdmitted ?? DBNull.Value), ("peers", peerLapsedLeases));

  /// <summary>One pending row of the queue, unowned unless a holder is named (lease ending that many seconds from now).</summary>
  private static Task _rowAsync(NpgsqlConnection conn, short queue, int partition, Guid? holder = null, int leaseSeconds = 0,
      int priority = 150, bool isEvent = true, Guid? stream = null) {
    var parameters = new (string, object)[] {
      ("id", (Guid)TrackedGuid.New()), ("stream", stream ?? (Guid)TrackedGuid.New()), ("partition", partition),
      ("holder", (object?)holder ?? DBNull.Value), ("lease", (double)leaseSeconds), ("priority", priority), ("isEvent", isEvent),
    };
    return queue switch {
      OUTBOX => _execAsync(conn, """
        INSERT INTO wh_outbox
          (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number,
           instance_id, lease_expiry, priority)
        VALUES (@id, 'test-topic', 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, @partition,
                @holder::uuid, CASE WHEN @holder::uuid IS NULL THEN NULL ELSE NOW() + make_interval(secs => @lease) END, @priority)
        """, parameters),
      INBOX => _execAsync(conn, """
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
          VALUES (@id, 'TestHandler', 'TestMessage', '{}', '{}', NOW() - INTERVAL '1 minute', @stream, @isEvent, @priority)
          RETURNING message_id, stream_id, received_at
        )
        INSERT INTO wh_inbox_state
          (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id, lease_expiry)
        SELECT m.message_id, m.stream_id, m.received_at, @priority, @isEvent, 0, 0, @partition, @holder::uuid,
               CASE WHEN @holder::uuid IS NULL THEN NULL ELSE NOW() + make_interval(secs => @lease) END
        FROM m
        """, parameters),
      _ => _execAsync(conn, """
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at,
           instance_id, lease_expiry, priority)
        VALUES (@id, @stream, 'Claimable.Perspective', gen_random_uuid(), @partition, 0, 0, NOW() - INTERVAL '1 minute',
                @holder::uuid, CASE WHEN @holder::uuid IS NULL THEN NULL ELSE NOW() + make_interval(secs => @lease) END, @priority)
        """, parameters),
    };
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>A owns the even partitions and B the odd ones, with ownership by map on.</summary>
  private static async Task _twoOwnerMapAsync(NpgsqlConnection conn) {
    foreach (var instance in (Guid[])[_a, _b]) {
      await _execAsync(conn, "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')",
        ("inst", instance), ("metadata", SUPPORTS_MAP));
    }
    var epoch = Convert.ToInt64(await _scalarAsync<object>(conn,
      "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'",
      ("role", PartitionAssignerOptions.ROLE), ("a", _a)), CultureInfo.InvariantCulture);
    await _publishAsync(conn, epoch, [_a]);
    var answer = await _scalarAsync<string>(conn, "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)",
      ("role", PartitionAssignerOptions.ROLE), ("a", _a), ("epoch", epoch));
    if (answer != "opened") {
      throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
    }
    await _publishAsync(conn, epoch, [_a, _b]);
  }

  private static async Task _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) {
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '90 seconds')";
      cmd.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      cmd.Parameters.AddWithValue("a", _a);
      cmd.Parameters.AddWithValue(nameof(epoch), epoch);
      cmd.Parameters.Add(new NpgsqlParameter(nameof(members), NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = members });
      await cmd.ExecuteNonQueryAsync();
    }
    await _execAsync(conn, """
      UPDATE wh_partition_ownership
      SET owner_instance_id = next_owner_instance_id, epoch = epoch + 1, state = 'active',
          next_owner_instance_id = NULL, handover_deadline = NULL
      WHERE state = 'handing_over'
      """);
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
