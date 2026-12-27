// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Events.System;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3354: the framework writes each of its own ephemeral events to a stream of its own, so for every occurrence one
/// pointer was the newest of its stream and the prune kept it for good. Such a stream now leaves the store whole, once
/// nothing rests on it; a stream an application may append to again keeps its newest pointer, which is what its next
/// version is numbered from.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events#a-framework-stream-leaves-whole</docs>
[Category("Shard3")]
public class EphemeralLastPointerPruneSqlTests : EFCoreTestBase {
  private const int EPHEMERAL = 8;
  private const string REWIND_STARTED = "Whizbang.Core.Events.System.PerspectiveRewindStarted, Whizbang.Core";
  private const string REWIND_COMPLETED = "Whizbang.Core.Events.System.PerspectiveRewindCompleted, Whizbang.Core";
  private const string REBUILD_COMPLETED = "Whizbang.Core.Events.System.PerspectiveRebuildCompleted, Whizbang.Core";
  private const string APPLICATION_TYPE = "Whizbang.Tests.LastPointerSession";
  private const string DURABLE_TYPE = "Whizbang.Tests.LastPointerDurable";
  private const int ANCIENT = 200;

  // ===== what leaves whole =====

  [Test]
  public async Task Prune_AOneEventFrameworkStream_PastTheRetention_LeavesWholeAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REBUILD_COMPLETED);
    await _laterEventAsync(connection);

    var (rows, status) = await _pruneAsync(connection);

    await Assert.That(status).IsEqualTo("ok");
    await Assert.That(rows).IsEqualTo(1L).Because("the stream holds one reaped pointer past the retention and nothing rests on it");
    await Assert.That(await _versionsAsync(connection, stream)).IsEmpty();
  }

  [Test]
  public async Task Prune_ATwoEventFrameworkStream_LeavesWholeInOneCallAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REWIND_STARTED);
    await _ancientAsync(connection, stream, REWIND_COMPLETED);
    await _laterEventAsync(connection);

    var (rows, status) = await _pruneAsync(connection);

    await Assert.That(status).IsEqualTo("ok");
    await Assert.That(rows).IsEqualTo(2L).Because("a call that waited for the next interval to take the second pointer would hold it a month");
    await Assert.That(await _versionsAsync(connection, stream)).IsEmpty();
  }

  [Test]
  public async Task Prune_EveryFrameworkOwnStreamType_LeavesWholeAsync() {
    var connection = await _enabledStoreAsync();
    var streams = new List<Guid>();
    foreach (var type in _ownStreamTypes()) {
      var stream = Guid.NewGuid();
      await _ancientAsync(connection, stream, type + ", Whizbang.Core");
      streams.Add(stream);
    }
    await _laterEventAsync(connection);

    var (rows, _) = await _pruneAsync(connection);

    await Assert.That(rows).IsEqualTo((long)streams.Count);
    foreach (var stream in streams) {
      await Assert.That(await _versionsAsync(connection, stream)).IsEmpty();
    }
  }

  // The rule names the types in SQL, so a framework event added later must be added to it: found here, by the interface
  // that says the event is written to a stream of its own, and by the two control messages stored under their own id.
  [Test]
  public async Task TheOwnStreamTypes_NameEveryFrameworkEventWrittenToAStreamOfItsOwnAsync() {
    var declared = typeof(IEphemeralSystemEvent).Assembly.GetTypes()
      .Where(t => typeof(IEphemeralSystemEvent).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false })
      .Append(typeof(IntegrityCheckpoint)).Append(typeof(IntegrityManifest))
      .Select(t => t.FullName!);

    await Assert.That(_ownStreamTypes()).IsEquivalentTo(declared.ToList());
  }

  // ===== what keeps its newest pointer =====

  [Test]
  [Arguments("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at) VALUES (@s, 'P', @e, 2, NOW())", "a cursor rests on it")]
  [Arguments("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, 'P', NULL, 0)", "a cursor of the stream has yet to apply anything")]
  [Arguments("INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, created_at) VALUES (@s, 'P', @e, '{}'::jsonb, 1, NOW())", "a snapshot rests on it")]
  [Arguments("INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at) VALUES (gen_random_uuid(), @s, 'P', @e, 1, 0, NOW())", "perspective work is pending")]
  [Arguments("INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@e, '{}'::jsonb, '{}'::jsonb)", "its body is still stored")]
  [Arguments("INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version) VALUES (@s, 'T', NOW(), NOW(), 1)", "the lifecycle ledger knows the stream")]
  [Arguments("INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at) VALUES (@s, '*', NOW())", "the stream carries a purge marker")]
  [Arguments("UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = @e", "it awaits its commit sequence")]
  [Arguments("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '5 days' WHERE event_id = @e", "it is inside the retention")]
  [Arguments("UPDATE wh_event_store SET flags = 0 WHERE event_id = @e", "it is a durable event")]
  public async Task Prune_AFrameworkStreamSomethingRestsOn_KeepsItsNewestPointerAsync(string rest, string because) {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    var id = await _ancientAsync(connection, stream, REBUILD_COMPLETED);
    await _laterEventAsync(connection);
    await _execAsync(connection, rest, ("s", stream), ("e", id));

    var (rows, status) = await _pruneAsync(connection);

    await Assert.That(status).IsEqualTo("ok");
    await Assert.That(rows).IsEqualTo(0L).Because(because);
    await Assert.That(await _versionsAsync(connection, stream)).IsEquivalentTo([1]);
  }

  [Test]
  public async Task Prune_AFrameworkEventStillInTheOutboxOrTheInbox_KeepsItsPointerAsync() {
    var connection = await _enabledStoreAsync();
    var inOutbox = Guid.NewGuid();
    var inInbox = Guid.NewGuid();
    await _ancientAsync(connection, inOutbox, REBUILD_COMPLETED, sent: false);
    var received = await _ancientAsync(connection, inInbox, REBUILD_COMPLETED);
    await _execAsync(connection,
      "INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, stream_id, received_at) VALUES (@e, 'h', @t, '{}'::jsonb, '{}'::jsonb, @s, NOW())",
      ("e", received), ("t", REBUILD_COMPLETED), ("s", inInbox));
    await _laterEventAsync(connection);

    var (rows, _) = await _pruneAsync(connection);

    await Assert.That(rows).IsEqualTo(0L).Because("a message that has yet to leave its queue is pending work of the event");
    await Assert.That(await _versionsAsync(connection, inOutbox)).IsEquivalentTo([1]);
    await Assert.That(await _versionsAsync(connection, inInbox)).IsEquivalentTo([1]);
  }

  [Test]
  public async Task Prune_AFrameworkStreamWithADurableEventBelow_KeepsItsNewestPointerAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    var durable = await _ancientAsync(connection, stream, REWIND_STARTED);
    await _ancientAsync(connection, stream, REWIND_COMPLETED);
    await _laterEventAsync(connection);
    await _execAsync(connection, "UPDATE wh_event_store SET flags = 0 WHERE event_id = @e", ("e", durable));

    var (rows, _) = await _pruneAsync(connection);

    await Assert.That(rows).IsEqualTo(0L);
    await Assert.That(await _versionsAsync(connection, stream)).IsEquivalentTo([1, 2]);
  }

  [Test]
  public async Task Prune_AFrameworkStreamWithAnEventInsideTheRetention_KeepsThatEventAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REWIND_STARTED);
    await _ancientAsync(connection, stream, REWIND_COMPLETED, days: 5);
    await _laterEventAsync(connection);

    var (rows, _) = await _pruneAsync(connection);

    await Assert.That(rows).IsEqualTo(1L);
    await Assert.That(await _versionsAsync(connection, stream)).IsEquivalentTo([2]);
  }

  [Test]
  [Arguments("ephemeral_deep_maintenance_enabled", "false", "disabled")]
  [Arguments("debug_mode", "true", "skipped (debug_mode=true)")]
  public async Task Prune_SwitchedOff_KeepsAFrameworkStreamAsync(string key, string value, string expected) {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REBUILD_COMPLETED);
    await _laterEventAsync(connection);
    await _settingAsync(connection, key, value);

    var (rows, status) = await _pruneAsync(connection);

    await Assert.That(status).IsEqualTo(expected);
    await Assert.That(rows).IsEqualTo(0L);
    await Assert.That(await _versionsAsync(connection, stream)).IsEquivalentTo([1]);
  }

  // ===== versions =====

  // An application may append to an ephemeral stream again however long it was quiet. A receiver orders an origin's events
  // of a stream by the origin's versions, so a stream numbered from 1 again would place its new event before the ones a
  // cursor there already applied, and rewind it. The newest pointer is what the next version is numbered from.
  [Test]
  public async Task Prune_AnApplicationStream_KeepsItsNewestPointer_AndItsNextVersionContinuesAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    for (var i = 0; i < 3; i++) {
      await _ancientAsync(connection, stream, APPLICATION_TYPE);
    }
    await _laterEventAsync(connection);

    var (rows, _) = await _pruneAsync(connection);
    await _commitAsync(connection, Guid.NewGuid(), stream, APPLICATION_TYPE, EPHEMERAL);

    await Assert.That(rows).IsEqualTo(2L);
    await Assert.That(await _versionsAsync(connection, stream)).IsEquivalentTo([3, 4])
      .Because("the append is numbered from the pointer the prune kept, never from 1 again");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AnAppendAfterAFrameworkStreamLeft_IsStoredOnce_AtItsFirstVersion_AndDigestedNowhereAsync(bool throughTheOutbox) {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    var id = await _ancientAsync(connection, stream, REBUILD_COMPLETED);
    await _laterEventAsync(connection);
    await _pruneAsync(connection);

    // The same event again (a redelivery past every deduplication window), and once more.
    for (var i = 0; i < 2; i++) {
      if (throughTheOutbox) {
        await _commitAsync(connection, id, stream, REBUILD_COMPLETED, EPHEMERAL);
      } else {
        await _execAsync(connection,
          "SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM wh_event_store WHERE event_id = @e) THEN wh_append_event(@e, @s, @s, 'T', @t, '{}'::jsonb, '{}'::jsonb, NULL, NOW(), 8) END",
          ("e", id), ("s", stream), ("t", REBUILD_COMPLETED));
      }
    }

    await Assert.That(await _versionsAsync(connection, stream)).IsEquivalentTo([1]).Because("stored once, with no version to collide with");
    await Assert.That(await _countAsync(connection, "SELECT count(*) FROM wh_stream_digests WHERE stream_id = @s", ("s", stream))).IsEqualTo(0L);
    await Assert.That(await _countAsync(connection, "SELECT count(*) FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream))).IsEqualTo(0L);
  }

  // ===== integrity =====

  [Test]
  public async Task Prune_AWholeStream_ChangesNoDigest_NoSealedEpoch_AndNoHeadAsync() {
    var connection = await _enabledStoreAsync();
    await _settingAsync(connection, "integrity_epoch_width", "2");
    for (var i = 0; i < 3; i++) {
      await _ancientAsync(connection, Guid.NewGuid(), REBUILD_COMPLETED);
      await _commitAsync(connection, Guid.NewGuid(), Guid.NewGuid(), DURABLE_TYPE, 0);
    }
    await _laterEventAsync(connection);
    await _execAsync(connection, "SELECT * FROM wh_close_digest_epochs(NOW() + INTERVAL '2 days', 300, 100)");
    var before = await _integrityAsync(connection);

    var (rows, _) = await _pruneAsync(connection);
    await _execAsync(connection, "SELECT refold_digest_epochs('00000000-0000-0000-0000-000000000000'::uuid, 0, 100)");

    await Assert.That(rows).IsEqualTo(3L);
    await Assert.That(await _countAsync(connection, "SELECT count(*) FROM wh_digest_epochs")).IsGreaterThan(0L).Because("precondition: epochs are sealed");
    await Assert.That(await _integrityAsync(connection)).IsEqualTo(before);
  }

  // The head of a lane is a position others rely on: the settled maximum an origin answers with, the watermark a checkpoint
  // starts from. An ephemeral pointer counts in neither digest, but it can be the row that holds the highest position.
  [Test]
  public async Task Prune_ThePointerHoldingTheLocalHead_StaysUntilALaterEventSettlesAsync() {
    var connection = await _enabledStoreAsync();
    var below = Guid.NewGuid();
    var head = Guid.NewGuid();
    await _ancientAsync(connection, below, REBUILD_COMPLETED);
    await _ancientAsync(connection, head, REBUILD_COMPLETED);

    var (rows, _) = await _pruneAsync(connection);
    await Assert.That(rows).IsEqualTo(1L).Because("only the pointer below the head goes");
    await Assert.That(await _versionsAsync(connection, head)).IsEquivalentTo([1]);

    // An event that has not settled yet does not carry the settled maximum.
    await _commitAsync(connection, Guid.NewGuid(), Guid.NewGuid(), DURABLE_TYPE, 0);
    await _dueAgainAsync(connection);
    await Assert.That((await _pruneAsync(connection)).Rows).IsEqualTo(0L);

    await _laterEventAsync(connection);
    await _dueAgainAsync(connection);
    await Assert.That((await _pruneAsync(connection)).Rows).IsEqualTo(1L);
    await Assert.That(await _versionsAsync(connection, head)).IsEmpty();
  }

  [Test]
  public async Task Prune_ThePointerHoldingAnOriginsHead_StaysUntilALaterEventOfThatOriginAsync() {
    var connection = await _enabledStoreAsync();
    var origin = Guid.NewGuid();
    var below = Guid.NewGuid();
    var head = Guid.NewGuid();
    await _receivedAsync(connection, await _ancientAsync(connection, below, REBUILD_COMPLETED), origin, 10);
    await _receivedAsync(connection, await _ancientAsync(connection, head, REBUILD_COMPLETED), origin, 11);
    await _laterEventAsync(connection);

    await Assert.That((await _pruneAsync(connection)).Rows).IsEqualTo(1L);
    await Assert.That(await _versionsAsync(connection, below)).IsEmpty();
    await Assert.That(await _versionsAsync(connection, head)).IsEquivalentTo([1])
      .Because("the local events above it are not the origin's: its lane's highest position would fall to 10");

    await _receivedAsync(connection, await _laterEventAsync(connection), origin, 12);
    await _dueAgainAsync(connection);
    await Assert.That((await _pruneAsync(connection)).Rows).IsEqualTo(1L);
    await Assert.That(await _versionsAsync(connection, head)).IsEmpty();
  }

  // ===== companions =====

  [Test]
  public async Task Prune_AWholeStream_LeavesNoRowBehindInAnyTableKeyedByStreamAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REWIND_STARTED);
    await _ancientAsync(connection, stream, REWIND_COMPLETED);
    await _laterEventAsync(connection);

    await _pruneAsync(connection);

    var tables = new List<string>();
    await using (var cmd = connection.CreateCommand()) {
      cmd.CommandText = "SELECT c.table_name FROM information_schema.columns c JOIN information_schema.tables t USING (table_schema, table_name) "
        + "WHERE c.table_schema = current_schema() AND c.column_name = 'stream_id' AND c.data_type = 'uuid' AND t.table_type = 'BASE TABLE' AND c.table_name LIKE 'wh\\_%'";
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        tables.Add(reader.GetString(0));
      }
    }
    await Assert.That(tables).Contains("wh_apply_fold_watermarks").Because("precondition: the tables were found");
    var left = new List<string>();
    foreach (var table in tables) {
      if (await _countAsync(connection, $"SELECT count(*) FROM {table} WHERE stream_id = @s", ("s", stream)) > 0) {
        left.Add(table);
      }
    }
    // wh_active_streams is the claim's pin of the stream; the maintenance cycle removes it once the stream is idle.
    left.Remove("wh_active_streams");
    await Assert.That(left).IsEmpty();
    await Assert.That(await _countAsync(connection, "SELECT COALESCE(sum(stream_count), 0)::bigint FROM wh_apply_paths WHERE path = @p",
        ("p", new[] { REWIND_STARTED, REWIND_COMPLETED }))).IsEqualTo(1L)
      .Because("the stream's shape is folded, whole, before its pointers go");
  }

  [Test]
  public async Task Prune_AWholeStreamFoldedEarlier_IsNotCountedAgainAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REBUILD_COMPLETED);
    await _ancientAsync(connection, Guid.NewGuid(), REBUILD_COMPLETED);
    await _laterEventAsync(connection);
    await _execAsync(connection, "SELECT fold_stream_apply_paths(ARRAY[@s])", ("s", stream));

    await _pruneAsync(connection);

    await Assert.That(await _countAsync(connection, "SELECT COALESCE(sum(stream_count), 0)::bigint FROM wh_apply_paths WHERE path = @p",
      ("p", new[] { REBUILD_COMPLETED }))).IsEqualTo(2L).Because("one stream was folded before the prune, the other by it");
    await Assert.That(await _countAsync(connection, "SELECT count(*) FROM wh_apply_fold_watermarks")).IsEqualTo(0L);
  }

  // ===== batches =====

  [Test]
  public async Task Prune_ABacklogOfWholeStreams_DrainsInBoundedBatches_OldestFirstAsync() {
    var connection = await _enabledStoreAsync();
    for (var i = 0; i < 5; i++) {
      await _ancientAsync(connection, Guid.NewGuid(), REBUILD_COMPLETED, days: ANCIENT - i);
    }
    await _laterEventAsync(connection);
    await _settingAsync(connection, "ephemeral_pointer_prune_batch_size", "2");

    var calls = new List<(long, string)>();
    for (var i = 0; i < 4; i++) {
      calls.Add(await _pruneAsync(connection));
    }

    List<(long, string)> expected = [(2L, "ok (more due, next cycle)"), (2L, "ok (more due, next cycle)"), (1L, "ok"), (0L, "not due")];
    await Assert.That(calls).IsEquivalentTo(expected);
  }

  [Test]
  public async Task Prune_TheLastPointersACallHasNoRoomFor_AreTakenByTheNextAsync() {
    var connection = await _enabledStoreAsync();
    Guid[] streams = [Guid.NewGuid(), Guid.NewGuid()];
    foreach (var stream in streams) {
      await _ancientAsync(connection, stream, REWIND_STARTED);
      await _ancientAsync(connection, stream, REWIND_COMPLETED);
    }
    await _laterEventAsync(connection);
    await _settingAsync(connection, "ephemeral_pointer_prune_batch_size", "3");

    var first = await _pruneAsync(connection);
    var second = await _pruneAsync(connection);

    await Assert.That(first).IsEqualTo((3L, "ok (more due, next cycle)")).Because("both older pointers and one of the two last ones: never more than the batch");
    await Assert.That(second).IsEqualTo((1L, "ok"));
  }

  // The pointers that stay (an application stream's newest) are read by every walk past them. The limit was on the pointers
  // that pass the rule, so a store whose pointers mostly stay had every one of them read, on every call.
  [Test]
  public async Task Prune_PointersThatStay_AreReadInBoundedWindows_AndTheDrainGoesOnAfterThemAsync() {
    var connection = await _enabledStoreAsync();
    for (var i = 0; i < 9; i++) {
      await _ancientAsync(connection, Guid.NewGuid(), APPLICATION_TYPE, days: ANCIENT + 1);
    }
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REBUILD_COMPLETED);
    await _laterEventAsync(connection);
    await _settingAsync(connection, "ephemeral_pointer_prune_batch_size", "2");

    var first = await _pruneAsync(connection);
    var pending = await _countAsync(connection,
      "SELECT pending FROM wh_pending_reclamation(1) WHERE task_name = 'prune_ancient_ephemeral_pointers'");
    var second = await _pruneAsync(connection);

    await Assert.That(first).IsEqualTo((0L, "ok (more due, next cycle)")).Because("four windows of two read eight of the nine that stay");
    await Assert.That(pending).IsEqualTo(1L).Because("the count reads from where the drain goes on: two pointers, one of which would go");
    await Assert.That(second).IsEqualTo((1L, "ok"));
    await Assert.That(await _versionsAsync(connection, stream)).IsEmpty();
    await Assert.That(await _countAsync(connection, "SELECT count(*) FROM wh_settings WHERE setting_key = 'ephemeral_pointer_prune_resume_after'"))
      .IsEqualTo(0L).Because("the drain reached the horizon, so the next one starts from the oldest pointer");
  }

  [Test]
  public async Task Pending_CountsAStreamThatWouldLeaveWhole_AndNotOneThatWouldStayAsync() {
    var connection = await _enabledStoreAsync();
    await _ancientAsync(connection, Guid.NewGuid(), REBUILD_COMPLETED);
    await _ancientAsync(connection, Guid.NewGuid(), APPLICATION_TYPE);
    var rested = Guid.NewGuid();
    await _ancientAsync(connection, rested, REBUILD_COMPLETED);
    await _execAsync(connection,
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES (@s, 'P', 0)", ("s", rested));

    await Assert.That(await _countAsync(connection,
      "SELECT pending FROM wh_pending_reclamation(100) WHERE task_name = 'prune_ancient_ephemeral_pointers'")).IsEqualTo(1L);
  }

  // #3349: a choice that read a stream in full to say whether it may go would read this one once per pointer. The newest
  // pointer is judged by the two ends of its stream.
  [Test]
  public async Task Prune_AHugeFrameworkStream_IsNotReadInFullToJudgeItsNewestPointerAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _execAsync(connection, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, flags, commit_sequence)
      SELECT gen_random_uuid(), @s, @s, 'T', @t, n, NOW() - INTERVAL '5 days', 8, 1000000 + n FROM generate_series(1, 20000) n
      """, ("s", stream), ("t", REBUILD_COMPLETED));
    await _execAsync(connection, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '200 days' WHERE stream_id = @s AND version = 20000", ("s", stream));
    await _execAsync(connection, "ANALYZE wh_event_store");
    await _execAsync(connection, "BEGIN");
    var before = await _tuplesReadAsync(connection);

    var (rows, _) = await _pruneAsync(connection);

    var read = await _tuplesReadAsync(connection) - before;
    await _execAsync(connection, "ROLLBACK");
    await Assert.That(rows).IsEqualTo(0L);
    await Assert.That(read).IsLessThan(200L).Because("one pointer is past the retention, and its stream is judged by its two ends");
  }

  // A rollback puts the earlier rule back in place, and an upgrade after it goes on as if it had never been.
  [Test]
  public async Task TheReversal_KeepsEveryNewestPointerAgain_AndLeavesNothingOfTheDrainAsync() {
    var connection = await _enabledStoreAsync();
    var stream = Guid.NewGuid();
    await _ancientAsync(connection, stream, REBUILD_COMPLETED);
    await _laterEventAsync(connection);
    await _settingAsync(connection, "ephemeral_pointer_prune_resume_after", "2020-01-01T00:00:00Z|" + Guid.Empty);

    await _execAsync(connection, _migration("MigrationReversals." + MIGRATION + ".down.sql"));
    var reversed = await _pruneAsync(connection);
    var state = await _countAsync(connection, "SELECT count(*) FROM wh_settings WHERE setting_key = 'ephemeral_pointer_prune_resume_after'");
    await _execAsync(connection, _migration("Migrations." + MIGRATION + ".sql"));
    await _dueAgainAsync(connection);

    await Assert.That(reversed).IsEqualTo((0L, "ok")).Because("the earlier rule keeps the newest pointer of every stream");
    await Assert.That(state).IsEqualTo(0L);
    await Assert.That(await _pruneAsync(connection)).IsEqualTo((1L, "ok"));
  }

  // ===== seeding =====

  private const string MIGRATION = "1740_AFrameworkStreamOfReapedPointersLeavesWhole";

  private static string _migration(string name) {
    using var stream = typeof(PostgresMigrationProvider).Assembly.GetManifestResourceStream("Whizbang.Data.Postgres." + name)
      ?? throw new InvalidOperationException($"{name} is embedded");
    using var reader = new StreamReader(stream);
    return MigrationConstants.Apply(reader.ReadToEnd().Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }

  private static IReadOnlyList<string> _ownStreamTypes() {
    var value = MigrationConstants.Tokens["__EPHEMERAL_OWN_STREAM_TYPES__"];
    var list = value[(value.IndexOf('[', StringComparison.Ordinal) + 1)..value.LastIndexOf(']')];
    return [.. list.Split(',').Select(n => n.Trim().Trim('\''))];
  }

  private async Task<NpgsqlConnection> _enabledStoreAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    _opened.Add(connection);
    await _settingAsync(connection, "ephemeral_deep_maintenance_enabled", "true");
    return connection;
  }

  private readonly List<NpgsqlConnection> _opened = [];

  [After(Test)]
  public async Task CloseConnectionsAsync() {
    foreach (var connection in _opened) {
      await connection.DisposeAsync();
    }
  }

  private static async Task _commitAsync(NpgsqlConnection connection, Guid eventId, Guid streamId, string eventType, int flags) {
    await _execAsync(connection, "SELECT commit_handler_result(@req::jsonb)", ("req", $$"""
      {
        "instance_id": "{{Guid.NewGuid()}}", "service_name": "test", "host_name": "test-host", "process_id": 1,
        "new_outbox_messages": [{
          "MessageId": "{{eventId}}", "Destination": "out-topic", "MessageType": "{{eventType}}", "EnvelopeType": null,
          "Envelope": {"Payload": {"OrderId": 42}, "MessageId": "{{eventId}}", "Hops": []},
          "Metadata": {}, "Scope": null, "StreamId": "{{streamId}}", "IsEvent": true, "Flags": {{flags}}
        }]
      }
      """));
    await _execAsync(connection, "SELECT stamp_pending_commit_sequences(1000)");
  }

  /// <summary>An ephemeral event as it stands once sent, reaped and <paramref name="days"/> old. Returns its id.</summary>
  private static async Task<Guid> _ancientAsync(NpgsqlConnection connection, Guid stream, string type, int days = ANCIENT, bool sent = true) {
    var id = Guid.NewGuid();
    await _commitAsync(connection, id, stream, type, EPHEMERAL);
    await _execAsync(connection, "DELETE FROM wh_event_body WHERE event_id = @e", ("e", id));
    if (sent) {
      await _execAsync(connection, "DELETE FROM wh_outbox WHERE message_id = @e", ("e", id));
    }
    await _execAsync(connection,
      $"UPDATE wh_event_store SET created_at = NOW() - INTERVAL '{days.ToString(CultureInfo.InvariantCulture)} days' WHERE event_id = @e", ("e", id));
    return id;
  }

  /// <summary>A settled event above every seeded one, as a running service always has: the head no pointer then holds.</summary>
  private static async Task<Guid> _laterEventAsync(NpgsqlConnection connection) {
    var id = Guid.NewGuid();
    await _commitAsync(connection, id, Guid.NewGuid(), DURABLE_TYPE, 0);
    await _execAsync(connection, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 day' WHERE event_id = @e", ("e", id));
    return id;
  }

  private static Task _receivedAsync(NpgsqlConnection connection, Guid eventId, Guid origin, long position) =>
    _execAsync(connection, "UPDATE wh_event_store SET origin_service_id = @o, origin_commit_sequence = @p WHERE event_id = @e",
      ("o", origin), ("p", position), ("e", eventId));

  private static Task _dueAgainAsync(NpgsqlConnection connection) =>
    _settingAsync(connection, "ephemeral_pointer_prune_last_run", "1970-01-01T00:00:00Z");

  private static Task _settingAsync(NpgsqlConnection connection, string key, string value) =>
    _execAsync(connection,
      "INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES (@k, @v, 'string', 't') " +
      "ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value", ("k", key), ("v", value));

  private static async Task<(long Rows, string Status)> _pruneAsync(NpgsqlConnection connection) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT rows_pruned, status FROM prune_ancient_ephemeral_pointers()";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetString(1));
  }

  private static async Task<List<int>> _versionsAsync(NpgsqlConnection connection, Guid stream) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT version FROM wh_event_store WHERE stream_id = @s ORDER BY version";
    cmd.Parameters.AddWithValue("s", stream);
    var versions = new List<int>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      versions.Add(reader.GetInt32(0));
    }
    return versions;
  }

  /// <summary>Every digest bucket, every sealed epoch, every lane's frontier and settled maximum, and the store's head.</summary>
  private static async Task<string> _integrityAsync(NpgsqlConnection connection) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = """
      SELECT concat_ws(' | ',
        (SELECT string_agg(d::text, ',' ORDER BY d::text) FROM wh_stream_digests d),
        (SELECT string_agg((to_jsonb(e) - 'updated_at' - 'folded_at' - 'closed_at' - 'computed_at')::text, ',' ORDER BY to_jsonb(e)::text) FROM wh_digest_epochs e),
        (SELECT string_agg(f.origin_service_id || ':' || f.closed_through_epoch, ',') FROM wh_digest_epoch_frontiers f),
        integrity_settled_max(NULL, NOW(), 300),
        (SELECT max(commit_sequence) FROM wh_event_store))
      """;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Event store rows this transaction has fetched, by index or by scan.</summary>
  private static Task<long> _tuplesReadAsync(NpgsqlConnection connection) => _countAsync(connection,
    "SELECT COALESCE(seq_tup_read, 0) + COALESCE(idx_tup_fetch, 0) FROM pg_stat_xact_user_tables WHERE relid = 'wh_event_store'::regclass");

  private static async Task<long> _countAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      // Npgsql refuses a named parameter the statement does not use only on the server's side; the shared seeds name both.
      if (sql.Contains("@" + name, StringComparison.Ordinal)) {
        cmd.Parameters.AddWithValue(name, value);
      }
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
