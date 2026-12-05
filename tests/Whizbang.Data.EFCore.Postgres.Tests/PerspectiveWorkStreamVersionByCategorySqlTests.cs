// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2800, for every category of event: queued perspective work carries the stream version its event is stored at, and
/// the claim takes a stream's work in that order. Each case drives its category through the path that queues it (the
/// outbox chain for an emitted, collective, ephemeral, superseding, coalesced or saga run-stream event and a schedule's
/// occurrence; the inbox chain for the children a coalesced composite or a redelivery bundle fans out into on receive;
/// the perspective work store for events restored from an archive; the rewind, the refile and the re-sequence), with
/// ids that sort against the stream's order where the path lets the test choose them, so a claim by id would fail.
/// </summary>
/// <remarks>
/// These are lock-in tests: 922 (every path writes the version) and 923 (the claim reads it) made each pass when they
/// landed, before these cases were written. Each still fails if its category's path stops writing the version, or the
/// claim stops ordering by it.
/// </remarks>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/922_QueuedPerspectiveWorkCarriesItsStreamVersion.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/923_APerspectiveClaimFollowsItsStreamsVersions.sql</code-under-test>
[Category("Shard4")]
public class PerspectiveWorkStreamVersionByCategorySqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Contracts.QueuedVersionCategoryProbe, Contracts";
  private const string PERSPECTIVE = "queued_version_category_probe";
  private const string COLLECTIVE = "__collective__";
  private const int COLLECTIVE_FLAG = 1;
  private const int EPHEMERAL_FLAG = 8;
  private const int SUPERSEDING_FLAG = 128;

  // ===== Emitted on this service: the outbox chain =====

  [Test]
  public async Task CoalescedSingles_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    await s.EmitAsync(s.Against(3), coalesceGroup: "probe-digest");

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task CollectiveEvents_TheirSinkRowsAreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    await using var s = await _scenarioAsync(associated: false);
    await s.EmitAsync(s.Against(3), flags: COLLECTIVE_FLAG);

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(COLLECTIVE, 3);
  }

  [Test]
  public async Task ACollectiveSinkRowAnOlderInstanceQueuesWithoutAVersion_IsGivenItByTheTrigger_LockInAsync() {
    await using var s = await _scenarioAsync(associated: false);
    var ids = s.Against(2);
    await s.EmitAsync(ids, flags: COLLECTIVE_FLAG);
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", s.Stream));

    // An older instance's insert names no stream_version; 215's trigger fills it for a sink row.
    foreach (var id in ids) {
      await s.ExecAsync("""
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
        VALUES (gen_random_uuid(), @s, @p, @e, 0, 1, 0, NOW())
        """, ("s", s.Stream), ("p", COLLECTIVE), ("e", id));
    }

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(COLLECTIVE, 2);
  }

  [Test]
  public async Task EphemeralEvents_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    await s.EmitAsync(s.Against(3), flags: EPHEMERAL_FLAG);

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task EphemeralEvents_OnceAnEarlierBodyIsReaped_TheRestAreClaimedInVersionOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    var ids = s.Against(3);
    await s.EmitAsync(ids, flags: EPHEMERAL_FLAG);
    await s.ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE stream_id = @s AND event_id = @e",
      ("s", s.Stream), ("e", ids[0]));
    await s.ExecAsync("UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'ephemeral_rewind_grace_seconds'");
    // The reap waits for the consuming perspective's snapshot at or past the event (its rewind floor).
    await s.ExecAsync("SELECT stamp_pending_commit_sequences()");
    await s.ExecAsync("""
      INSERT INTO wh_perspective_snapshots
        (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, snapshot_commit_sequence, snapshot_version)
      SELECT es.stream_id, @p, es.event_id, '{}'::jsonb, 1, es.commit_sequence, es.version FROM wh_event_store es WHERE es.event_id = @e
      """, ("p", PERSPECTIVE), ("e", ids[0]));
    await s.ExecAsync("SELECT * FROM perform_maintenance()");
    await Assert.That(await s.ScalarAsync<long>("SELECT count(*) FROM wh_event_body WHERE event_id = @e", ("e", ids[0])))
      .IsEqualTo(0L).Because("precondition: the applied ephemeral event's body was reaped");

    var claimed = await s.ClaimVersionsAsync(1);

    await Assert.That(claimed).IsEquivalentTo([2L])
      .Because("the version after the reaped one is the stream's head; by id the claim would take version 3");
  }

  [Test]
  public async Task SupersedingEvents_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    await s.EmitAsync(s.Against(3), flags: SUPERSEDING_FLAG, key: "model-a");

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task SagaRunStreamEvents_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    // A saga run's events are published through the outbox onto the run's own stream (ISagaEventEmitter): the outbox
    // chain stores and queues them as it does any emitted event, so the run stream's case is the chain's.
    await using var s = await _scenarioAsync();
    await s.EmitAsync(s.Against(3));

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task TemporalOccurrences_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    // A schedule's occurrence is minted by wh_claim_due_schedules and stored through the outbox chain. Its id is minted
    // by the database, so the ids here follow the versions: the case holds the version and the order, not an id inversion.
    await using var s = await _scenarioAsync();
    var schedule = (Guid)TrackedGuid.New();
    var instance = (Guid)TrackedGuid.New();
    var first = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);   // a fixed instant every run sees as passed
    await s.ExecAsync("""
      INSERT INTO wh_schedules
        (schedule_id, stream_id, partition_number, recurrence_kind, interval_ms, timezone, next_fire_at, occurrence_count,
         status, event_type, event_data, misfire_policy)
      VALUES (@id, @s, 0, 1, 60000, 'UTC', @next, 0, 0, @t, '{}'::jsonb, 0)
      """, ("id", schedule), ("s", s.Stream), ("next", first), ("t", EVENT_TYPE));
    for (var i = 0; i < 3; i++) {
      await s.ExecAsync("""
        SELECT count(*) FROM wh_claim_due_schedules(
          p_instance_id => @i, p_lease_expiry => @lease, p_partition_count => 10000, p_limit => 100, p_now => @now)
        """, ("i", instance), ("lease", first.AddMinutes(i + 5)), ("now", first.AddMinutes(i).AddSeconds(1)));
    }
    await s.ReleaseLeasesAsync();

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  // ===== Received: the inbox chain =====

  [Test]
  public async Task ACoalescedCompositesChildren_FannedOutOnReceive_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    var ids = s.Against(3);
    var composite = (CoalescedEventsComposite)CoalesceShipWorker.BuildDefaultComposite(new CoalesceFoldBatch {
      Group = "probe-digest",
      Singles = [.. ids.Select((id, i) => _single(id, s.Stream, version: i + 1))],
      Atomicity = FanoutAtomicity.Independent,
    });

    var fanout = CompositeInboxFanout.TryExpand(composite, _delivery(s.Origin), _provider());
    await Assert.That(fanout.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    await s.ReceiveAsync(CreateDbContext(), [.. fanout.Children]);

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task ARedeliveryBundlesChildren_FannedOutOnReceive_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    var ids = s.Against(3);
    var bundle = new RedeliveryComposite {
      StreamId = s.Stream,
      OriginServiceId = s.Origin,
      InnerPayloads = [.. ids.Select(_ => JsonElement.Parse("""{"reference":"R-1"}"""))],
      InnerTypeNames = [.. ids.Select(_ => EVENT_TYPE)],
      InnerEventIds = [.. ids],
      InnerStreamIds = [.. ids.Select(_ => s.Stream)],
      InnerCommitSequences = [1, 2, 3],
    };

    var fanout = CompositeInboxFanout.TryExpand(bundle, _delivery(s.Origin), _provider());
    await Assert.That(fanout.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    await s.ReceiveAsync(CreateDbContext(), [.. fanout.Children]);

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  // ===== Restored, rewound, refiled, re-sequenced =====

  [Test]
  public async Task EventsRestoredFromAnArchive_AreQueuedAtTheirVersions_AndClaimedInThatOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    var ids = s.Against(3);
    await s.EmitAsync(ids);
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", s.Stream));
    await Assert.That(await s.ScalarAsync<string>(
        "SELECT archive_status FROM wh_archive_stream(@s, NULL, 'postgres-table://wh_event_archive?codec=none&format=1')", ("s", s.Stream)))
      .IsEqualTo("archived").Because("precondition: the stream is archived whole");
    await s.ExecAsync("SELECT * FROM wh_restore_archived_stream(@s)", ("s", s.Stream));

    // A restore queues nothing; work for restored events is queued by the perspective work store (a rebuild or a
    // dead letter's recovery).
    var json = "[" + string.Join(",", ids.Select(e =>
      $$"""{"StreamId":"{{s.Stream}}","PerspectiveName":"{{PERSPECTIVE}}","EventId":"{{e}}"}""")) + "]";
    await s.ExecAsync("SELECT * FROM store_perspective_events(@p::jsonb, NULL::uuid, NULL::timestamptz, NOW(), 4)", ("p", json));

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task ARewindsReQueuedTrigger_IsClaimedBeforeTheLaterWorkOfItsStream_LockInAsync() {
    await using var s = await _scenarioAsync();
    var ids = s.Against(3);
    await s.EmitAsync(ids);
    // The trigger was applied and its row removed; the later events are still queued.
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s AND event_id = @e", ("s", s.Stream), ("e", ids[0]));
    await s.ExecAsync("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @l, 2)",
      ("s", s.Stream), ("p", PERSPECTIVE), ("l", ids[0]));

    await s.ExecAsync("SELECT _wh_rewind_perspectives_from(@s, @p, @t, NOW())",
      ("s", new[] { s.Stream }), ("p", new[] { PERSPECTIVE }), ("t", new[] { ids[0] }));

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task TheWorkOfAStreamARefileRenumbers_IsClaimedInItsNewVersionOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    var ids = s.Against(4);
    await s.EmitAsync(ids);

    await s.ExecAsync("SELECT * FROM wh_refile_events(@e, @t)", ("e", new[] { ids[1] }), ("t", new[] { (Guid)TrackedGuid.New() }));

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  [Test]
  public async Task TheWorkOfAStreamTheResequenceReorders_IsClaimedInItsNewVersionOrder_LockInAsync() {
    await using var s = await _scenarioAsync();
    // Emitted with ids in the stream's order here, so the re-sequence's new order is the one the ids sort against.
    var ids = s.Against(3).Reverse().ToArray();
    await s.EmitAsync(ids);
    var before = await s.StoredVersionsAsync();
    var from = ids.Select(i => (int)before[i]!.Value).ToArray();

    await s.ExecAsync("SELECT * FROM wh_resequence_stream(@s, @e, @f, @t, NOW())",
      ("s", s.Stream), ("e", ids), ("f", from), ("t", from.Reverse().ToArray()));

    await s.AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(PERSPECTIVE, 3);
  }

  // ===== Helpers =====

  /// <summary>
  /// A scenario on the queue as a running service has it (the indexes built after the migrations are built), with the
  /// probe type associated with the probe perspective unless <paramref name="associated"/> is false.
  /// </summary>
  private async Task<Scenario> _scenarioAsync(bool associated = true) {
    await using (var scope = new ServiceCollection().AddScoped(_ => CreateDbContext()).BuildServiceProvider().CreateAsyncScope()) {
      await new FrameworkIndexBuildMaintenanceStep(typeof(WorkCoordinationDbContext)).RunAsync(scope.ServiceProvider, CancellationToken.None);
    }
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var s = new Scenario(conn);
    if (associated) {
      await s.ExecAsync("""
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @t, 'perspective', @p, 'test-svc', @t, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """, ("t", EVENT_TYPE), ("p", PERSPECTIVE));
    }
    return s;
  }

  private static OutboxMessage _single(Guid id, Guid stream, long version) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(id),
      Payload = JsonElement.Parse("""{"Name":"single"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    return new OutboxMessage {
      MessageId = id,
      Destination = "records",
      Envelope = envelope,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
      EnvelopeType = EnvelopeTypeNameHelper.Format(EVENT_TYPE),
      StreamId = stream,
      IsEvent = true,
      MessageType = EVENT_TYPE,
      SourceStreamVersion = version,
    };
  }

  private static MessageEnvelope<JsonElement> _delivery(Guid origin) => new() {
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    MessageId = MessageId.New(),
    Payload = JsonElement.Parse("{}"),
    // The children's streams come from the composite (InnerStreamIds); the delivery only names the origin.
    Hops = [],
    SourceServiceId = origin,
  };

  private static ServiceProvider _provider() =>
    new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()))
      .BuildServiceProvider();

  private sealed class Scenario(NpgsqlConnection conn) : IAsyncDisposable {
    public ValueTask DisposeAsync() => conn.DisposeAsync();

    private readonly string _prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    public Guid Stream { get; } = (Guid)TrackedGuid.New();
    public Guid Origin { get; } = (Guid)TrackedGuid.New();

    /// <summary><paramref name="count"/> ids in the order they are written, each sorting before the one written before it.</summary>
    public Guid[] Against(int count) => [.. Enumerable.Range(0, count).Select(i => Guid.Parse($"{_prefix}8000-{90 - i:D12}"))];

    /// <summary>Emits <paramref name="ids"/> in that order through the outbox chain, the work left unleased for the claim.</summary>
    public async Task EmitAsync(Guid[] ids, int flags = 0, string? key = null, string? coalesceGroup = null) {
      var instance = (Guid)TrackedGuid.New();
      for (var i = 0; i < ids.Length; i++) {
        await ExecAsync("""
          INSERT INTO wh_outbox
            (message_id, destination, message_type, envelope_type, event_data, metadata,
             status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at, coalesce_group)
          VALUES (@id, 'probe-topic', @type, 'env', '{"p":{}}'::jsonb,
                  CASE WHEN @key::text IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('sk', @key::text) END,
                  1, 0, @inst, NOW() + INTERVAL '5 minutes', 0, @sid, true, @flags, NOW() + make_interval(secs => @n), @group)
          """, ("id", ids[i]), ("type", EVENT_TYPE), ("key", (object?)key ?? DBNull.Value), ("inst", instance), ("sid", Stream),
          ("flags", flags), ("n", (double)i), ("group", (object?)coalesceGroup ?? DBNull.Value));
      }
      await ExecAsync("SELECT _emit_event_store_chain(@ids, NULL::uuid, NULL::timestamptz, NOW(), 10000)", ("ids", ids));
    }

    /// <summary>Stores <paramref name="children"/> as the receive path does, then runs the inbox chain over them.</summary>
    public async Task ReceiveAsync(WorkCoordinationDbContext context, InboxMessage[] children) {
      await using (context) {
        await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions())
          .StoreInboxMessagesAsync(children, partitionCount: 4);
      }
      var instance = (Guid)TrackedGuid.New();
      await ExecAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@e)",
        ("i", instance), ("e", children.Select(c => c.MessageId).ToArray()));
      await ExecAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
      await ReleaseLeasesAsync();
    }

    /// <summary>Lets the stream's queued work go, as a lease that ran out does, so the claim may take it.</summary>
    public Task ReleaseLeasesAsync() => ExecAsync(
      "UPDATE wh_perspective_events SET instance_id = NULL, lease_expiry = NULL WHERE stream_id = @s", ("s", Stream));

    public async Task<Dictionary<Guid, long?>> StoredVersionsAsync() =>
      await _versionsAsync("SELECT event_id, version::bigint FROM wh_event_store WHERE stream_id = @s", null);

    public async Task<Dictionary<Guid, long?>> QueuedVersionsAsync(string perspective) =>
      await _versionsAsync(
        "SELECT event_id, stream_version FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = @p AND processed_at IS NULL",
        perspective);

    /// <summary>The stored versions of the events the claim leases, taking at most <paramref name="maxRows"/> rows.</summary>
    public async Task<List<long>> ClaimVersionsAsync(int maxRows) {
      var versions = new List<long>();
      await using var cmd = new NpgsqlCommand("""
        SELECT es.version::bigint
        FROM claim_orphaned_perspective_events(@i, NOW() + INTERVAL '5 minutes', NOW(), 10, 0, 1, @r, FALSE, NULL) c
        JOIN wh_perspective_events pe ON pe.event_work_id = c.event_work_id
        JOIN wh_event_store es ON es.event_id = pe.event_id
        ORDER BY 1
        """, conn);
      cmd.Parameters.AddWithValue("i", (Guid)TrackedGuid.New());
      cmd.Parameters.AddWithValue("r", maxRows);
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        versions.Add(r.GetInt64(0));
      }
      return versions;
    }

    /// <summary>
    /// The two behaviors every category is held to: the queued rows of <paramref name="perspective"/> carry their events'
    /// stored versions, and a claim of all but one row takes the lowest versions, never the newest one's row.
    /// </summary>
    public async Task AssertQueuedAtTheirVersionsAndClaimedInOrderAsync(string perspective, int expected) {
      var stored = await StoredVersionsAsync();
      var queued = await QueuedVersionsAsync(perspective);
      await Assert.That(queued).Count().IsEqualTo(expected).Because($"precondition: {expected} rows of {perspective} are queued");
      foreach (var (eventId, version) in queued) {
        await Assert.That(version.HasValue).IsTrue().Because("a queued row of this release carries a version");
        await Assert.That(version).IsEqualTo(stored[eventId])
          .Because("a queued row carries the version its event is stored at");
      }
      var head = queued.Values.Select(v => v!.Value).Order().Take(expected - 1).ToList();

      var claimed = await ClaimVersionsAsync(expected - 1);

      await Assert.That(claimed).IsEquivalentTo(head)
        .Because("the claim takes the stream's work from its head in version order, never the last version first");
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] args) {
      await using var cmd = _command(sql, args);
      return (T)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task ExecAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = _command(sql, args);
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) { /* drain */ }
    }

    private async Task<Dictionary<Guid, long?>> _versionsAsync(string sql, string? perspective) {
      var versions = new Dictionary<Guid, long?>();
      await using var cmd = new NpgsqlCommand(sql, conn);
      cmd.Parameters.AddWithValue("s", Stream);
      if (perspective is not null) {
        cmd.Parameters.AddWithValue("p", perspective);
      }
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        versions[r.GetGuid(0)] = await r.IsDBNullAsync(1) ? null : r.GetInt64(1);
      }
      return versions;
    }

    private NpgsqlCommand _command(string sql, (string Name, object Value)[] args) {
      var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        switch (value) {
          case Guid[] guids:
            cmd.Parameters.AddWithValue(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid, guids);
            break;
          case DateTimeOffset at:
            cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = at });
            break;
          default:
            cmd.Parameters.AddWithValue(name, value);
            break;
        }
      }
      return cmd;
    }
  }
}
