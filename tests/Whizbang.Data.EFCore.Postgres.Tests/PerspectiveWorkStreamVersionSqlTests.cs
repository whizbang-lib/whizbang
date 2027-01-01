// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2800: queued perspective work carries the version its event holds in the stream (<c>stream_version</c>), written in
/// the same statement that queues it, and kept when the stream is renumbered. The claim orders and blocks a stream's
/// work by it, so every path that queues or renumbers is held to it here: the outbox and inbox chains, the perspective
/// work store, the rewind's re-queue, the received-stream re-sequence and the refile. Every case is arranged so the ids
/// sort against the stream's order.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/922_QueuedPerspectiveWorkCarriesItsStreamVersion.sql</code-under-test>
[Category("Shard4")]
public class PerspectiveWorkStreamVersionSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.QueuedVersionProbeEvent";
  private const string PERSPECTIVE = "queued_version_probe";

  [Test]
  public async Task TheOutboxChain_QueuesEachEventsWork_AtTheVersionTheEventIsStoredAtAsync() {
    await using var s = await _scenarioAsync();
    await s.AppendAsync(3);

    var queued = await s.QueuedVersionsAsync();
    await Assert.That(queued).Count().IsEqualTo(3).Because("precondition: the chain queued each event's work");
    await Assert.That(queued).IsEquivalentTo(await s.StoredVersionsAsync())
      .Because("each queued row carries its event's version, written by the insert that queues it");
  }

  [Test]
  public async Task TheInboxChain_QueuesEachReceivedEventsWork_AtTheVersionTheEventIsStoredAtAsync() {
    await using var s = await _scenarioAsync();
    await s.ReceiveAsync(s.Id(9), s.Id(5), s.Id(1));

    var queued = await s.QueuedVersionsAsync();
    await Assert.That(queued).Count().IsEqualTo(3);
    await Assert.That(queued).IsEquivalentTo(await s.StoredVersionsAsync())
      .Because("the receive chain queues each received event's work with the version it stored the event at");
  }

  [Test]
  public async Task ThePerspectiveWorkStore_QueuesAStoredEvent_AtItsVersion_AndAnUnknownOneWithoutAnyAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(2);
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", s.Stream));
    var unknown = s.Id(7);

    await s.StoreWorkAsync(ids[1], unknown);

    var queued = await s.QueuedVersionsAsync();
    await Assert.That(queued[ids[1]]).IsEqualTo((await s.StoredVersionsAsync())[ids[1]])
      .Because("the store reads the event's version and queues the work with it");
    await Assert.That(queued[unknown]).IsNull()
      .Because("an event the store does not hold has no version; its work is queued without one, as an older instance's is");
  }

  // #3028 I3: a local event queued behind its cursor changes the history the rewind replays; the cursor records where,
  // replacing a change point a cleared flag left, and keeping the earliest while its flag is set.
  [Test]
  public async Task ALocalEventQueuedBehindItsCursor_RecordsWhereTheHistoryChanged_ReplacingOneAClearedFlagLeftAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(3);
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", s.Stream));
    await s.ExecAsync($"""
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, history_changed_at)
      VALUES (@s, '{PERSPECTIVE}', @last, 2, @last)
      ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = @last, status = 2, history_changed_at = @last
      """, ("s", s.Stream), ("last", ids[2]));

    await s.StoreWorkAsync(ids[0]);
    var first = await s.ChangedAtAsync();
    await s.StoreWorkAsync(ids[1]);

    await Assert.That(first).IsEqualTo(ids[0])
      .Because("the late event is where the history changed; the change point a cleared flag left means nothing");
    await Assert.That(await s.ChangedAtAsync()).IsEqualTo(ids[0])
      .Because("a later late event does not move the change point while the flag is set");
  }

  [Test]
  public async Task ARewind_QueuesItsTrigger_AtTheTriggersVersionAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(3);
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", s.Stream));
    await s.ExecAsync("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @l, 2)",
      ("s", s.Stream), ("p", PERSPECTIVE), ("l", ids[2]));

    await s.ExecAsync("SELECT _wh_rewind_perspectives_from(@s, @p, @t, NOW())",
      ("s", new[] { s.Stream }), ("p", new[] { PERSPECTIVE }), ("t", new[] { ids[1] }));

    var queued = await s.QueuedVersionsAsync();
    await Assert.That(queued.Keys).IsEquivalentTo([ids[1]]).Because("precondition: the rewind queues its trigger");
    await Assert.That(queued[ids[1]]).IsEqualTo((await s.StoredVersionsAsync())[ids[1]]);
  }

  [Test]
  public async Task ARewindFromAboveAFlagAlreadySet_QueuesTheTriggerItKeeps_AtThatTriggersVersionAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(3);
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", s.Stream));
    await s.ExecAsync("""
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, rewind_trigger_event_id)
      VALUES (@s, @p, @l, 34, @t)
      """, ("s", s.Stream), ("p", PERSPECTIVE), ("l", ids[2]), ("t", ids[0]));

    await s.ExecAsync("SELECT _wh_rewind_perspectives_from(@s, @p, @t, NOW())",
      ("s", new[] { s.Stream }), ("p", new[] { PERSPECTIVE }), ("t", new[] { ids[1] }));

    var queued = await s.QueuedVersionsAsync();
    await Assert.That(queued.Keys).IsEquivalentTo([ids[0]]).Because("precondition: the lower trigger already set is kept and queued");
    await Assert.That(queued[ids[0]]).IsEqualTo((await s.StoredVersionsAsync())[ids[0]])
      .Because("the queued trigger is the one the cursor keeps, at that trigger's version, not the one asked for");
  }

  [Test]
  public async Task ARewind_MakesAnAppliedTriggerPendingAgain_AtItsVersionAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(3);
    // Debug mode keeps an applied row; this one was queued by an older instance, without a version.
    await s.ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW(), stream_version = NULL WHERE stream_id = @s",
      ("s", s.Stream));
    await s.ExecAsync("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @l, 2)",
      ("s", s.Stream), ("p", PERSPECTIVE), ("l", ids[2]));

    await s.ExecAsync("SELECT _wh_rewind_perspectives_from(@s, @p, @t, NOW())",
      ("s", new[] { s.Stream }), ("p", new[] { PERSPECTIVE }), ("t", new[] { ids[1] }));

    var pending = await s.PendingVersionsAsync();
    await Assert.That(pending.Keys).IsEquivalentTo([ids[1]]).Because("precondition: the applied trigger is pending again");
    await Assert.That(pending[ids[1]]).IsEqualTo((await s.StoredVersionsAsync())[ids[1]]);
  }

  [Test]
  public async Task TheResequence_RequeuesAnAppliedTrigger_AtItsNewVersionAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(3);
    var before = await s.StoredVersionsAsync();
    var from = ids.Select(i => (int)before[i]!.Value).ToArray();
    await s.ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE stream_id = @s", ("s", s.Stream));
    await s.ExecAsync("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @l, 2)",
      ("s", s.Stream), ("p", PERSPECTIVE), ("l", ids[2]));

    await s.ExecAsync("SELECT * FROM wh_resequence_stream(@s, @e, @f, @t, NOW())",
      ("s", s.Stream), ("e", ids), ("f", from), ("t", from.Reverse().ToArray()));

    var pending = await s.PendingVersionsAsync();
    await Assert.That(pending.Keys).IsEquivalentTo([ids[2]]).Because("precondition: the stream's new first event is the replay's trigger");
    await Assert.That(pending[ids[2]]).IsEqualTo((await s.StoredVersionsAsync())[ids[2]])
      .Because("the trigger made pending again carries its new version");
  }

  [Test]
  public async Task TheResequence_MovesTheQueuedCopies_WithTheVersionsItRenumbersAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(3);
    var before = await s.StoredVersionsAsync();
    var from = ids.Select(i => (int)before[i]!.Value).ToArray();

    await s.ExecAsync("SELECT * FROM wh_resequence_stream(@s, @e, @f, @t, NOW())",
      ("s", s.Stream), ("e", ids), ("f", from), ("t", from.Reverse().ToArray()));

    var stored = await s.StoredVersionsAsync();
    await Assert.That(stored[ids[0]]).IsEqualTo(before[ids[2]]).Because("precondition: the stream was renumbered");
    await Assert.That(await s.QueuedVersionsAsync()).IsEquivalentTo(stored)
      .Because("the queued work follows its events to their new versions, or the claim orders by the old ones");
  }

  [Test]
  public async Task TheRefile_RenumbersTheQueuedCopiesOfTheEventsItLeavesBehindAsync() {
    await using var s = await _scenarioAsync();
    var ids = await s.AppendAsync(3);
    var target = (Guid)TrackedGuid.New();

    await s.ExecAsync("SELECT * FROM wh_refile_events(@e, @t)", ("e", new[] { ids[1] }), ("t", new[] { target }));

    var stored = await s.StoredVersionsAsync();
    var queued = await s.QueuedVersionsAsync();
    await Assert.That(queued.Keys).IsEquivalentTo([ids[0], ids[2]]).Because("precondition: the moved event's work is dropped");
    await Assert.That(stored[ids[2]]).IsEqualTo(stored[ids[0]] + 1).Because("precondition: the stream left behind is renumbered");
    await Assert.That(queued).IsEquivalentTo(stored)
      .Because("the work of an event the refile renumbers follows it to its new version");
  }

  // ===== Helpers =====

  private async Task<Scenario> _scenarioAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var s = new Scenario(conn);
    await s.ExecAsync("""
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @t, 'perspective', @p, 'test-svc', @t, NOW(), NOW())
      ON CONFLICT DO NOTHING
      """, ("t", EVENT_TYPE), ("p", PERSPECTIVE));
    return s;
  }

  private sealed class Scenario(NpgsqlConnection conn) : IAsyncDisposable {
    public ValueTask DisposeAsync() => conn.DisposeAsync();

    private readonly string _prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    public Guid Stream { get; } = (Guid)TrackedGuid.New();
    public Guid Origin { get; } = (Guid)TrackedGuid.New();

    /// <summary>A version 7 id of the scenario's millisecond, ordered by its last digit.</summary>
    public Guid Id(int tail) => Guid.Parse($"{_prefix}8000-{tail:D12}");

    /// <summary>
    /// Appends <paramref name="count"/> events through the outbox chain, emitted in order, their ids sorting backward;
    /// returns them in emission order.
    /// </summary>
    public async Task<Guid[]> AppendAsync(int count) {
      var instance = (Guid)TrackedGuid.New();
      var ids = Enumerable.Range(0, count).Select(i => Id(9 - i)).ToArray();
      for (var i = 0; i < count; i++) {
        await ExecAsync("""
          INSERT INTO wh_outbox
            (message_id, destination, message_type, envelope_type, event_data, metadata,
             status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, created_at)
          VALUES (@id, 'test-dest', @type, 'env', '{"p":{}}'::jsonb, '{}'::jsonb,
                  1, 0, @inst, NOW() + INTERVAL '5 minutes', 0, @sid, true, NOW() + make_interval(secs => @n))
          """, ("id", ids[i]), ("type", EVENT_TYPE), ("inst", instance), ("sid", Stream), ("n", (double)i));
      }
      await ExecAsync("SELECT _emit_event_store_chain(@ids, @inst, NOW() + INTERVAL '5 minutes', NOW(), 10000)",
        ("ids", ids), ("inst", instance));
      return ids;
    }

    /// <summary>One delivery through store_inbox_messages and the inbox chain, the origin's versions in argument order.</summary>
    public async Task ReceiveAsync(params Guid[] ids) {
      var instance = (Guid)TrackedGuid.New();
      var inbox = "[" + string.Join(",", ids.Select((id, i) => $$"""
        {"MessageId": "{{id}}", "HandlerName": "H", "MessageType": "{{EVENT_TYPE}}", "EnvelopeType": "MessageEnvelope",
          "Envelope": {"p": {"Probe": 1}, "h": []}, "Metadata": {}, "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true,
          "Flags": 0, "SourceServiceId": "{{Origin}}", "SourceCommitSequence": 0,
          "SourceStreamVersion": {{(i + 1).ToString(CultureInfo.InvariantCulture)}}}
        """)) + "]";
      await ExecAsync("SELECT * FROM store_inbox_messages(@p::jsonb, NULL::uuid, NULL::timestamptz, NOW(), 4)", ("p", inbox));
      await ExecAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@e)",
        ("i", instance), ("e", ids));
      await ExecAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
    }

    /// <summary>Stores perspective work for <paramref name="events"/> on the scenario's stream through store_perspective_events.</summary>
    public Task StoreWorkAsync(params Guid[] events) {
      var json = "[" + string.Join(",", events.Select(e =>
        $$"""{"StreamId":"{{Stream}}","PerspectiveName":"{{PERSPECTIVE}}","EventId":"{{e}}"}""")) + "]";
      return ExecAsync("SELECT * FROM store_perspective_events(@p::jsonb, NULL::uuid, NULL::timestamptz, NOW(), 4)", ("p", json));
    }

    /// <summary>Where the perspective's cursor of the stream says its history changed (#3028 I3).</summary>
    public async Task<Guid?> ChangedAtAsync() {
      await using var cmd = new NpgsqlCommand(
        $"SELECT history_changed_at FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = '{PERSPECTIVE}'", conn);
      cmd.Parameters.AddWithValue("s", Stream);
      return await cmd.ExecuteScalarAsync() as Guid?;
    }

    public Task<Dictionary<Guid, long?>> StoredVersionsAsync() =>
      _versionsAsync("SELECT event_id, version::bigint FROM wh_event_store WHERE stream_id = @s");

    public Task<Dictionary<Guid, long?>> PendingVersionsAsync() =>
      _versionsAsync($"SELECT event_id, stream_version FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = '{PERSPECTIVE}' AND processed_at IS NULL");

    public Task<Dictionary<Guid, long?>> QueuedVersionsAsync() =>
      _versionsAsync($"SELECT event_id, stream_version FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = '{PERSPECTIVE}'");

    private async Task<Dictionary<Guid, long?>> _versionsAsync(string sql) {
      var versions = new Dictionary<Guid, long?>();
      await using var cmd = new NpgsqlCommand(sql, conn);
      cmd.Parameters.AddWithValue("s", Stream);
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        versions[r.GetGuid(0)] = await r.IsDBNullAsync(1) ? null : r.GetInt64(1);
      }
      return versions;
    }

    public async Task ExecAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        if (value is Guid[] guids) {
          cmd.Parameters.AddWithValue(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid, guids);
        } else {
          cmd.Parameters.AddWithValue(name, value);
        }
      }
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) { /* drain */ }
    }
  }
}
