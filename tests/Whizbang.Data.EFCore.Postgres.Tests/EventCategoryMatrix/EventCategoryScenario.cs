// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.EventCategoryMatrix;

/// <summary>
/// The categories of event every sequencing and integrity feature is held to, each produced through the path that
/// writes it in a running service.
/// </summary>
public enum EventCategory {
  /// <summary>An ordinary event emitted here, through the outbox chain.</summary>
  Emitted,
  /// <summary>Events emitted into a coalesce group (folded into a composite at the producer).</summary>
  CoalescedSingles,
  /// <summary>The children a coalesced composite fans out into on receive.</summary>
  CompositeChildren,
  /// <summary>The children a redelivery bundle fans out into on receive.</summary>
  RedeliveryChildren,
  /// <summary>Collective events (flag 1), applied by predicate through the collective sink.</summary>
  Collective,
  /// <summary>A schedule's occurrences, minted by the database and stored through the outbox chain.</summary>
  Temporal,
  /// <summary>Events dispatched for a later time (ScheduledFor), stored through the outbox chain once due.</summary>
  ScheduledLater,
  /// <summary>Ephemeral events (flag 8).</summary>
  Ephemeral,
  /// <summary>Ephemeral events whose earliest body was reaped after it was applied.</summary>
  EphemeralReaped,
  /// <summary>Superseding events (flag 128) of one key.</summary>
  Superseding,
  /// <summary>A saga run's events, published through the outbox onto the run's own stream.</summary>
  SagaRun,
  /// <summary>A stream archived whole and restored.</summary>
  Restored,
  /// <summary>Events stored under an earlier type name, which an upcaster turns into the type the perspective reads.</summary>
  Upcast,
  /// <summary>A stream a rewind was declared on.</summary>
  Rewound,
  /// <summary>A stream one of whose events was refiled onto another stream (the rest renumbered).</summary>
  Refiled,
  /// <summary>A stream the re-sequence renumbered (each event moved to a new version).</summary>
  Resequenced,
}

/// <summary>A stream of one category as its path stored it.</summary>
/// <param name="Category">The category.</param>
/// <param name="Stream">The stream.</param>
/// <param name="EventIds">Its events, in stream order (by version).</param>
/// <param name="Received">Whether its events were received from another service (the scenario's origin).</param>
public sealed record CategorySample(EventCategory Category, Guid Stream, Guid[] EventIds, bool Received);

/// <summary>
/// One database scenario for the event-category matrix: a probe type associated with a probe perspective, and the paths
/// that store each category of event. Generalized from the #2800 category lock-in, which drove each category through
/// its real path.
/// </summary>
public sealed class EventCategoryScenario : IAsyncDisposable {
  /// <summary>The probe event type every category is stored as (an upcast category's events are stored under <see cref="LEGACY_EVENT_TYPE"/>).</summary>
  public const string EVENT_TYPE = "Contracts.CategoryMatrixProbe, Contracts";
  /// <summary>
  /// The collective category's type: applied by predicate through the collective sink, so no perspective's association
  /// rows name it (the #2800 lock-in's collective scenario, unassociated).
  /// </summary>
  public const string COLLECTIVE_EVENT_TYPE = "Contracts.CategoryMatrixCollectiveProbe, Contracts";
  /// <summary>The earlier type name an upcaster reads into <see cref="EVENT_TYPE"/>.</summary>
  public const string LEGACY_EVENT_TYPE = "Contracts.CategoryMatrixProbeV1, Contracts";
  /// <summary>The probe perspective.</summary>
  public const string PERSPECTIVE = "category_matrix_probe";
  /// <summary>The collective sink's perspective name.</summary>
  public const string COLLECTIVE = "__collective__";
  /// <summary>The flag of a collective event.</summary>
  public const int COLLECTIVE_FLAG = 1;
  /// <summary>The flag of an ephemeral event.</summary>
  public const int EPHEMERAL_FLAG = 8;
  /// <summary>The flag of a superseding event.</summary>
  public const int SUPERSEDING_FLAG = 128;

  // A fixed instant every run sees as passed: a scheduled row due, a schedule's first occurrence fired.
  private static readonly DateTimeOffset _dueAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private readonly NpgsqlConnection _conn;
  private readonly Func<WorkCoordinationDbContext> _context;
  private readonly string _prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
  private int _streams;

  private EventCategoryScenario(NpgsqlConnection conn, Func<WorkCoordinationDbContext> context) {
    _conn = conn;
    _context = context;
  }

  /// <summary>The service the received categories come from.</summary>
  public Guid Origin { get; } = (Guid)TrackedGuid.New();

  /// <summary>Every category, for a matrix row's data source.</summary>
  public static IEnumerable<EventCategory> AllCategories() => Enum.GetValues<EventCategory>();

  /// <summary>The categories whose events are received from another service.</summary>
  public static bool IsReceived(EventCategory category) =>
    category is EventCategory.CompositeChildren or EventCategory.RedeliveryChildren;

  /// <summary>
  /// A scenario on the database as a running service has it (the indexes built after the migrations are built), with
  /// the probe type associated with the probe perspective.
  /// </summary>
  public static async Task<EventCategoryScenario> StartAsync(string connectionString, Func<WorkCoordinationDbContext> context) {
    await using (var scope = new ServiceCollection().AddScoped(_ => context()).BuildServiceProvider().CreateAsyncScope()) {
      await new FrameworkIndexBuildMaintenanceStep(typeof(WorkCoordinationDbContext)).RunAsync(scope.ServiceProvider, CancellationToken.None);
    }
    var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    var s = new EventCategoryScenario(conn, context);
    await s.AssociateAsync(PERSPECTIVE, EVENT_TYPE);
    return s;
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() => _conn.DisposeAsync();

  /// <summary>Associates <paramref name="type"/> with <paramref name="perspective"/>, as a registered perspective does.</summary>
  public Task AssociateAsync(string perspective, string type) => ExecAsync("""
    INSERT INTO wh_message_associations
      (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
    VALUES (gen_random_uuid(), @t, 'perspective', @p, 'test-svc', @t, NOW(), NOW())
    ON CONFLICT DO NOTHING
    """, ("t", type), ("p", perspective));

  /// <summary>
  /// <paramref name="count"/> ids in the order they are written, each sorting before the one written before it, so a
  /// path that ordered by id would visibly reverse them.
  /// </summary>
  public Guid[] Against(int count) {
    var stream = Interlocked.Increment(ref _streams);
    return [.. Enumerable.Range(0, count).Select(i => Guid.Parse($"{_prefix}{8000 + stream:D4}-{90 - i:D12}"))];
  }

  /// <summary>
  /// Stores a stream of <paramref name="category"/> through its path: <paramref name="count"/> events of the probe
  /// type, the perspective work the path queues left unleased.
  /// </summary>
  public async Task<CategorySample> ProduceAsync(EventCategory category, int count = 3) {
    var stream = (Guid)TrackedGuid.New();
    var ids = Against(count);
    switch (category) {
      case EventCategory.Emitted:
      case EventCategory.SagaRun:
        // A saga run's events are published through the outbox onto the run's own stream (ISagaEventEmitter): the
        // outbox chain stores and queues them as it does any emitted event.
        await EmitAsync(stream, ids);
        break;
      case EventCategory.CoalescedSingles:
        await EmitAsync(stream, ids, coalesceGroup: "matrix-digest");
        break;
      case EventCategory.Collective:
        await EmitAsync(stream, ids, flags: COLLECTIVE_FLAG, type: COLLECTIVE_EVENT_TYPE);
        break;
      case EventCategory.Ephemeral:
        await EmitAsync(stream, ids, flags: EPHEMERAL_FLAG);
        break;
      case EventCategory.EphemeralReaped:
        await EmitAsync(stream, ids, flags: EPHEMERAL_FLAG);
        await ReapFirstBodyAsync(stream, ids[0]);
        break;
      case EventCategory.Superseding:
        await EmitAsync(stream, ids, flags: SUPERSEDING_FLAG, key: "model-a");
        break;
      case EventCategory.Upcast:
        // History under an earlier type name: the outbox chain queues no work for a type the perspective does not name,
        // so the work is queued as a rebuild or a rewind queues it (the read seam adds an upcaster's source types).
        await EmitAsync(stream, ids, type: LEGACY_EVENT_TYPE);
        await QueueAsync(stream, PERSPECTIVE, ids);
        break;
      case EventCategory.ScheduledLater:
        await EmitAsync(stream, ids, scheduledFor: _dueAt);
        break;
      case EventCategory.Temporal:
        ids = await ScheduleAsync(stream, count);
        break;
      case EventCategory.CompositeChildren:
        await ReceiveAsync(_coalescedComposite(stream, ids));
        break;
      case EventCategory.RedeliveryChildren:
        await ReceiveAsync(_redeliveryBundle(stream, ids));
        break;
      case EventCategory.Restored:
        await EmitAsync(stream, ids);
        await ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", stream));
        await ExecAsync("SELECT * FROM wh_archive_stream(@s, NULL, 'postgres-table://wh_event_archive?codec=none&format=1')", ("s", stream));
        await ExecAsync("SELECT * FROM wh_restore_archived_stream(@s)", ("s", stream));
        // A restore queues nothing; work for restored events is queued by the perspective work store.
        await QueueAsync(stream, PERSPECTIVE, ids);
        break;
      case EventCategory.Rewound:
        await EmitAsync(stream, ids);
        await ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s AND event_id = @e", ("s", stream), ("e", ids[0]));
        await ExecAsync("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @l, 2)",
          ("s", stream), ("p", PERSPECTIVE), ("l", ids[0]));
        await ExecAsync("SELECT _wh_rewind_perspectives_from(@s, @p, @t, NOW())",
          ("s", new[] { stream }), ("p", new[] { PERSPECTIVE }), ("t", new[] { ids[0] }));
        break;
      case EventCategory.Refiled:
        var refiled = Against(count + 1);
        await EmitAsync(stream, refiled);
        await ExecAsync("SELECT * FROM wh_refile_events(@e, @t)", ("e", new[] { refiled[1] }), ("t", new[] { (Guid)TrackedGuid.New() }));
        ids = [refiled[0], .. refiled[2..]];
        break;
      case EventCategory.Resequenced:
        ids = await ResequenceAsync(stream, ids);
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(category), category, "a category the scenario does not produce");
    }
    await ReleaseLeasesAsync(stream);
    return new CategorySample(category, stream, await InStreamOrderAsync(stream, ids), IsReceived(category));
  }

  /// <summary>Emits <paramref name="ids"/> in that order onto <paramref name="stream"/> through the outbox chain.</summary>
  public async Task EmitAsync(Guid stream, Guid[] ids, int flags = 0, string? key = null, string? coalesceGroup = null, string type = EVENT_TYPE,
      DateTimeOffset? scheduledFor = null) {
    var instance = (Guid)TrackedGuid.New();
    for (var i = 0; i < ids.Length; i++) {
      await ExecAsync("""
        INSERT INTO wh_outbox
          (message_id, destination, message_type, envelope_type, event_data, metadata,
           status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at, coalesce_group,
           scheduled_for)
        VALUES (@id, 'probe-topic', @type, 'env', '{"p":{}}'::jsonb,
                CASE WHEN @key::text IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('sk', @key::text) END,
                1, 0, @inst, NOW() + INTERVAL '5 minutes', 0, @sid, true, @flags, NOW() + make_interval(secs => @n), @group,
                @scheduled)
        """, ("id", ids[i]), ("type", type), ("key", (object?)key ?? DBNull.Value), ("inst", instance), ("sid", stream),
        ("flags", flags), ("n", (double)i), ("group", (object?)coalesceGroup ?? DBNull.Value),
        ("scheduled", scheduledFor is { } at ? at : DBNull.Value));
    }
    await ExecAsync("SELECT _emit_event_store_chain(@ids, NULL::uuid, NULL::timestamptz, NOW(), 10000)", ("ids", ids));
  }

  /// <summary>Claims <paramref name="count"/> occurrences of a minute schedule on <paramref name="stream"/>.</summary>
  public async Task<Guid[]> ScheduleAsync(Guid stream, int count) {
    var schedule = (Guid)TrackedGuid.New();
    var instance = (Guid)TrackedGuid.New();
    var first = _dueAt;
    await ExecAsync("""
      INSERT INTO wh_schedules
        (schedule_id, stream_id, partition_number, recurrence_kind, interval_ms, timezone, next_fire_at, occurrence_count,
         status, event_type, event_data, misfire_policy)
      VALUES (@id, @s, 0, 1, 60000, 'UTC', @next, 0, 0, @t, '{}'::jsonb, 0)
      """, ("id", schedule), ("s", stream), ("next", first), ("t", EVENT_TYPE));
    for (var i = 0; i < count; i++) {
      await ExecAsync("""
        SELECT count(*) FROM wh_claim_due_schedules(
          p_instance_id => @i, p_lease_expiry => @lease, p_partition_count => 10000, p_limit => 100, p_now => @now)
        """, ("i", instance), ("lease", first.AddMinutes(i + 5)), ("now", first.AddMinutes(i).AddSeconds(1)));
    }
    return [.. (await StoredVersionsAsync(stream)).Keys];
  }

  /// <summary>Stores <paramref name="children"/> as the receive path does, then runs the inbox chain over them.</summary>
  public async Task ReceiveAsync(InboxMessage[] children) {
    await using (var context = _context()) {
      await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions())
        .StoreInboxMessagesAsync(children, partitionCount: 4);
    }
    var instance = (Guid)TrackedGuid.New();
    await ExecAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@e)",
      ("i", instance), ("e", children.Select(c => c.MessageId).ToArray()));
    await ExecAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
  }

  /// <summary>
  /// Emits <paramref name="ids"/> and renumbers the stream through the re-sequence, reversing it. Returns the events in
  /// their new stream order.
  /// </summary>
  public async Task<Guid[]> ResequenceAsync(Guid stream, Guid[] ids) {
    // Emitted with ids in the stream's order here, so the re-sequence's new order is the one the ids sort against.
    var emitted = ids.Reverse().ToArray();
    await EmitAsync(stream, emitted);
    var before = await StoredVersionsAsync(stream);
    var from = emitted.Select(i => (int)before[i]!.Value).ToArray();
    await ExecAsync("SELECT * FROM wh_resequence_stream(@s, @e, @f, @t, NOW())",
      ("s", stream), ("e", emitted), ("f", from), ("t", from.Reverse().ToArray()));
    return ids;
  }

  /// <summary>Queues <paramref name="ids"/> for <paramref name="perspective"/> through the perspective work store.</summary>
  public Task QueueAsync(Guid stream, string perspective, Guid[] ids) {
    var json = "[" + string.Join(",", ids.Select(e =>
      $$"""{"StreamId":"{{stream}}","PerspectiveName":"{{perspective}}","EventId":"{{e}}"}""")) + "]";
    return ExecAsync("SELECT * FROM store_perspective_events(@p::jsonb, NULL::uuid, NULL::timestamptz, NOW(), 4)", ("p", json));
  }

  /// <summary>Applies <paramref name="first"/>, snapshots past it and lets maintenance reap its body.</summary>
  public async Task ReapFirstBodyAsync(Guid stream, Guid first) {
    await ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE stream_id = @s AND event_id = @e", ("s", stream), ("e", first));
    await ExecAsync("UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'ephemeral_rewind_grace_seconds'");
    await ExecAsync("SELECT stamp_pending_commit_sequences()");
    await ExecAsync("""
      INSERT INTO wh_perspective_snapshots
        (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, snapshot_commit_sequence, snapshot_version)
      SELECT es.stream_id, @p, es.event_id, '{}'::jsonb, 1, es.commit_sequence, es.version FROM wh_event_store es WHERE es.event_id = @e
      """, ("p", PERSPECTIVE), ("e", first));
    await ExecAsync("SELECT * FROM perform_maintenance()");
  }

  /// <summary>Lets the stream's queued work go, as a lease that ran out does, so the claim may take it.</summary>
  public Task ReleaseLeasesAsync(Guid stream) => ExecAsync(
    "UPDATE wh_perspective_events SET instance_id = NULL, lease_expiry = NULL WHERE stream_id = @s", ("s", stream));

  /// <summary>The stored version of each of the stream's events.</summary>
  public Task<Dictionary<Guid, long?>> StoredVersionsAsync(Guid stream) =>
    VersionsAsync("SELECT event_id, version::bigint FROM wh_event_store WHERE stream_id = @s", stream);

  /// <summary>Rows of (id, nullable long) keyed by the id, for a query over <c>@s</c> (and <c>@p</c> when given).</summary>
  public async Task<Dictionary<Guid, long?>> VersionsAsync(string sql, Guid stream, string? perspective = null) {
    var versions = new Dictionary<Guid, long?>();
    await using var cmd = new NpgsqlCommand(sql, _conn);
    cmd.Parameters.AddWithValue("s", stream);
    if (perspective is not null) {
      cmd.Parameters.AddWithValue("p", perspective);
    }
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) {
      versions[r.GetGuid(0)] = await r.IsDBNullAsync(1) ? null : r.GetInt64(1);
    }
    return versions;
  }

  /// <summary>One scalar of the query, or the default when it returns no row or NULL.</summary>
  public async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] args) {
    await using var cmd = Command(sql, args);
    var value = await cmd.ExecuteScalarAsync();
    return value is null or DBNull ? default : (T)value;
  }

  /// <summary>Runs the statement and drains what it returns.</summary>
  public async Task ExecAsync(string sql, params (string Name, object Value)[] args) {
    await using var cmd = Command(sql, args);
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) { /* drain */ }
  }

  /// <summary>A command on the scenario's connection with <paramref name="args"/> bound by name.</summary>
  public NpgsqlCommand Command(string sql, params (string Name, object Value)[] args) {
    var cmd = new NpgsqlCommand(sql, _conn);
    foreach (var (name, value) in args) {
      switch (value) {
        case Guid[] guids:
          cmd.Parameters.AddWithValue(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid, guids);
          break;
        case string[] texts:
          cmd.Parameters.AddWithValue(name, NpgsqlDbType.Array | NpgsqlDbType.Text, texts);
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

  private async Task<Guid[]> InStreamOrderAsync(Guid stream, Guid[] ids) {
    var versions = await StoredVersionsAsync(stream);
    return [.. ids.Where(versions.ContainsKey).OrderBy(i => versions[i])];
  }

  private InboxMessage[] _coalescedComposite(Guid stream, Guid[] ids) {
    var composite = (CoalescedEventsComposite)CoalesceShipWorker.BuildDefaultComposite(new CoalesceFoldBatch {
      Group = "matrix-digest",
      Singles = [.. ids.Select((id, i) => _single(id, stream, version: i + 1))],
      Atomicity = FanoutAtomicity.Independent,
    });
    return _expand(composite);
  }

  private InboxMessage[] _redeliveryBundle(Guid stream, Guid[] ids) => _expand(new RedeliveryComposite {
    StreamId = stream,
    OriginServiceId = Origin,
    InnerPayloads = [.. ids.Select(_ => JsonElement.Parse("""{"reference":"R-1"}"""))],
    InnerTypeNames = [.. ids.Select(_ => EVENT_TYPE)],
    InnerEventIds = [.. ids],
    InnerStreamIds = [.. ids.Select(_ => stream)],
    InnerCommitSequences = [.. ids.Select((_, i) => (long)(i + 1))],
  });

  private InboxMessage[] _expand(ICompositeEvent composite) {
    using var provider = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()))
      .BuildServiceProvider();
    var fanout = CompositeInboxFanout.TryExpand(composite, _delivery(Origin), provider);
    if (fanout.Outcome != CompositeInboxFanout.FanoutOutcome.Expanded) {
      throw new InvalidOperationException($"precondition: the composite expands ({fanout.Outcome})");
    }
    return [.. fanout.Children];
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
    Hops = [],
    SourceServiceId = origin,
  };
}
