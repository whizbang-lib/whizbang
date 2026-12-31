// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Events.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3464 as a deployed environment held it. A stream of 17 received events of types A, B and C, each with its body, that
/// the service stores and whose perspective reads none of: it once read those types and reads others now, so its cursor
/// rests Completed on the stream's last event, with no snapshot, no replay frontier and no position marks. The scheduled
/// re-sequence moves an event of the stream and flags that cursor; the worker replays the stream on every claim, reads
/// nothing, and never ends. Three parts, each on its own: the re-sequence that flags the cursor, the worker that does not
/// finish the replay, and the upgrade that repairs a database already in that state.
/// </summary>
/// <remarks>
/// Real PostgreSQL, the real maintenance step and re-sequencer, and the pipeline above: the real claim loop, worker,
/// coordinator, event store and generated runners. The out-of-order rows are written straight to the event store, as an
/// earlier release stored them: the receive chain now stores a received stream in its origin's order.
/// </remarks>
public partial class ReapedBodyBatchIsolationTests {
  private const int STREAM_LENGTH = 17;
  /// <summary>How many healthy events are applied, one after another, while the flagged stream is there to be claimed.</summary>
  private const int CLAIM_CYCLES = 8;
  /// <summary>The last migration of the release before the fix: a database at it is the one the upgrade repairs.</summary>
  private const int LAST_MIGRATION_BEFORE_THE_FIX = 1836;
  private const string READ_FLOOR_REPAIR = "rewind_read_floor_repaired";
  private const string SETTLED = "status=2 trigger=none last=17 queued=none";

  private static readonly string _orders = TypeNameFormatter.GetPerspectiveName(typeof(OrderPerspective));
  private static readonly string _lateItems = TypeNameFormatter.GetPerspectiveName(typeof(LateCreatedItemPerspective));

  /// <summary>
  /// The scheduled re-sequence moves an event of a stream the perspective reads nothing of: the perspective is not
  /// flagged and nothing is queued for it. A perspective that does read the moved events is flagged, and its replay folds
  /// them in their new order: the creating event first, so every note is kept.
  /// </summary>
  [Test]
  [Timeout(180_000)]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AResequence_OfAStreamAPerspectiveReadsNothingOf_LeavesItsCursor_AndRewindsAPerspectiveThatReadsItAsync(
      bool registered, CancellationToken cancellationToken) {
    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Background, _addLateItems);
    await using var conn = await _openAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    await _associateReadersAsync(conn, cancellationToken);
    var stream = (Guid)TrackedGuid.New();
    var events = await _seedReceivedStreamAsync(conn, stream, registered, inOrder: false, cancellationToken);
    await _restingCursorAsync(conn, stream, _orders, events[^1], cancellationToken);
    // The control reads the moved events: on the same stream when this service registers its types, else on one of its own.
    var controlStream = registered ? stream : (Guid)TrackedGuid.New();
    var controlEvents = registered ? events : await _seedReceivedStreamAsync(conn, controlStream, registered: true, inOrder: false, cancellationToken);
    await _restingCursorAsync(conn, controlStream, _lateItems, controlEvents[^1], cancellationToken);
    await Assert.That(await _cursorStateAsync(conn, stream, _orders, cancellationToken)).IsEqualTo(SETTLED).Because("precondition: at rest");

    await using var services = new ServiceCollection()
      .AddSingleton<IReceivedStreamResequencer>(new PostgresReceivedStreamResequencer(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync))
      .BuildServiceProvider();
    var report = await new ReceivedStreamResequenceStep(NullLogger.Instance).ResequenceAsync(services, cancellationToken);

    await Assert.That(report!.Resequenced.Select(s => s.StreamId)).Contains(stream).Because("precondition: the step moved an event of the stream");
    await Assert.That(await _eventAtAsync(conn, stream, 1, cancellationToken)).IsEqualTo(events[1])
      .Because("precondition: the origin's first event, stored second, is first now");
    var flagged = await _cursorStateAsync(conn, stream, _orders, cancellationToken);
    var generation = await _generationAsync(conn, stream, _orders, cancellationToken);
    var control = await _cursorStateAsync(conn, controlStream, _lateItems, cancellationToken);
    await Assert.That(control).IsEqualTo("status=34 trigger=1 last=17 queued=(status 1, priority 250, stream_version 1)")
      .Because("the control perspective reads the moved events, so it is rewound from the first of them");

    var controlWork = await _queuedWorkAsync(conn, controlStream, _lateItems, cancellationToken);
    await pipeline.StartAsync(cancellationToken);
    await pipeline.Completed.WaitAsync(items => items.Contains(controlWork), cancellationToken);
    await Assert.That(await _cursorStateAsync(conn, controlStream, _lateItems, cancellationToken)).IsEqualTo(SETTLED);
    await Assert.That(await _notesAsync(conn, controlStream, cancellationToken)).IsEqualTo(_notesOf(registered: true))
      .Because("replayed from the creating event, the item keeps every note");

    await Assert.That(flagged).IsEqualTo(SETTLED)
      .Because($"the perspective reads none of the stream's events, so the re-sequence changed nothing it folds (cursor generation {generation})");
    await Assert.That(generation).IsEqualTo(0L);
  }

  /// <summary>
  /// The state that re-sequence left, set directly, and the real worker over several claims: the stream is replayed at
  /// most once, the flag is cleared and the row completed, and the cursor's position and the read model row are as they
  /// were. Each cycle is one healthy event committed and applied, so the worker has claimed and finished a batch since.
  /// </summary>
  [Test]
  [Timeout(180_000)]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AFlaggedStreamAPerspectiveReadsNothingOf_IsReplayedAtMostOnce_AndIsFinishedAsync(
      bool registered, CancellationToken cancellationToken) {
    var dispatcher = new IntegrityWireDispatcher();
    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Background, services => {
      services.AddSingleton<IDispatcher>(dispatcher);
      // The registered types are the control perspective's, so the worker resolves its runner for the stream's events too.
      _addLateItems(services);
    });
    await using var conn = await _openAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    await _associateReadersAsync(conn, cancellationToken);
    await pipeline.StartAsync(cancellationToken);
    var healthy = (Guid)TrackedGuid.New();
    await _applyOneAsync(pipeline, conn, healthy, 1m, cancellationToken);
    var stream = (Guid)TrackedGuid.New();
    var events = await _seedReceivedStreamAsync(conn, stream, registered, inOrder: true, cancellationToken);
    await _copyOrderRowAsync(conn, healthy, stream, cancellationToken);
    var row = await _orderRowAsync(conn, stream, cancellationToken);

    await _flaggedCursorAsync(conn, stream, _orders, events, cancellationToken);
    await pipeline.Claims.WaitAsync(items => items.Any(c => c.Contains(stream)), cancellationToken);
    for (var cycle = 0; cycle < CLAIM_CYCLES; cycle++) {
      await _applyOneAsync(pipeline, conn, healthy, 2m + cycle, cancellationToken);
    }

    var (started, completed) = _rewindsOf(dispatcher, stream);
    var claims = pipeline.Claims.Snapshot().Count(c => c.Contains(stream));
    var state = await _cursorStateAsync(conn, stream, _orders, cancellationToken);
    var seen = $"{claims} claims, {started.Count} rewinds started and {completed.Count} completed with {completed.Sum(c => c.EventsReplayed)} events "
      + $"replayed; cursor {state}; row {await _attemptsAsync(conn, stream, cancellationToken)}";
    await Assert.That(completed.Count).IsLessThanOrEqualTo(1).Because($"a replay that finds nothing to apply finds nothing the next time either: {seen}");
    await Assert.That(state).IsEqualTo(SETTLED).Because($"the replay had nothing to apply, so the request is finished: {seen}");
    await Assert.That(await _orderRowAsync(conn, stream, cancellationToken)).IsEqualTo(row).Because("the read model row is left as it was");
  }

  /// <summary>
  /// A database at the release before the fix, already in that state, with 660's one-off repair long recorded: the
  /// upgrade's migrations clear the flag and the queued row, with no worker running.
  /// </summary>
  [Test]
  [Timeout(180_000)]
  public async Task AnUpgrade_FinishesTheRewindsWithNothingToReplay_ThatTheEarlierRepairDidNotSeeAsync(CancellationToken cancellationToken) {
    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Background);
    await using var conn = await _openAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    await _associateReadersAsync(conn, cancellationToken);
    // The database goes back to the release before the fix, then holds the state, then is upgraded.
    var provider = new PostgresMigrationProvider();
    var added = provider.GetMigrations().Where(m => _numberOf(m.Name) > LAST_MIGRATION_BEFORE_THE_FIX).ToList();
    foreach (var migration in Enumerable.Reverse(added)) {
      await _execAsync(conn, provider.ReversalOf(migration)!.DownSql!, cancellationToken);
    }
    var stream = (Guid)TrackedGuid.New();
    var events = await _seedReceivedStreamAsync(conn, stream, registered: false, inOrder: true, cancellationToken);
    await _flaggedCursorAsync(conn, stream, _orders, events, cancellationToken);
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_settings WHERE setting_key = $1", cancellationToken, READ_FLOOR_REPAIR))
      .IsEqualTo(1L).Because("precondition: 660's repair ran once and is recorded");

    foreach (var migration in added) {
      await _execAsync(conn, migration.Sql, cancellationToken);
    }

    await Assert.That(await _cursorStateAsync(conn, stream, _orders, cancellationToken)).IsEqualTo(SETTLED)
      .Because($"the upgrade ({added.Count} migration(s)) finishes a rewind that has nothing to replay");
  }

  // ===== The deployed shape =====

  private static void _addLateItems(IServiceCollection services) =>
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(WorkCoordinationDbContext), typeof(LateCreatedItem), "wh_per_late_created_item", new PostgresUpsertStrategy());

  /// <summary>What each perspective reads now: the orders one its own types only, the control the item types.</summary>
  private static async Task _associateReadersAsync(NpgsqlConnection conn, CancellationToken ct) {
    foreach (var (perspective, type) in new[] {
      (_orders, "Contracts.OrderArchived, Contracts"),
      (_lateItems, TypeNameFormatter.Format(typeof(LateItemCreatedEvent))),
      (_lateItems, TypeNameFormatter.Format(typeof(LateItemNotedEvent))),
    }) {
      await _runAsync(conn, """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), $2, 'perspective', $1, 'reaped-body-svc', $2, NOW(), NOW()) ON CONFLICT DO NOTHING
        """, ct, perspective, type);
    }
  }

  /// <summary>The event at a position of the origin's order: the creating event first, then two notes to each priced event.</summary>
  private static (IEvent Payload, string UnregisteredType) _payloadAt(Guid stream, int position) => position switch {
    0 => (new LateItemCreatedEvent { StreamId = stream, Name = "item" }, "Elsewhere.Contracts.ItemCreated, Elsewhere.Contracts"),
    _ when position % 3 == 0 => (new ProductPhysicalCreatedEvent { Id = stream, Name = "p", Price = position }, "Elsewhere.Contracts.ItemPriced, Elsewhere.Contracts"),
    _ => (new LateItemNotedEvent { StreamId = stream, Text = $"note {position}" }, "Elsewhere.Contracts.ItemNoted, Elsewhere.Contracts"),
  };

  private static int _notesOf(bool registered) =>
    registered ? Enumerable.Range(0, STREAM_LENGTH).Count(i => _payloadAt(Guid.Empty, i).Payload is LateItemNotedEvent) : 0;

  /// <summary>
  /// The stream's events, received from one origin, with their bodies, in the order they are stored (by version). Out of
  /// order, the origin's first event is stored second. Unregistered, they are of types this service has no class for.
  /// </summary>
  private static async Task<List<Guid>> _seedReceivedStreamAsync(
      NpgsqlConnection conn, Guid stream, bool registered, bool inOrder, CancellationToken ct) {
    var origin = (Guid)TrackedGuid.New();
    var ids = Enumerable.Range(0, STREAM_LENGTH).Select(_ => (Guid)TrackedGuid.New()).ToList();
    var positions = Enumerable.Range(0, STREAM_LENGTH).ToList();
    if (!inOrder) {
      (positions[0], positions[1]) = (positions[1], positions[0]);
    }
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var stored = new List<Guid>();
    for (var version = 1; version <= STREAM_LENGTH; version++) {
      var position = positions[version - 1];
      var id = ids[position];
      stored.Add(id);
      var (payload, unregisteredType) = _payloadAt(stream, position);
      await _runAsync(conn, """
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at,
                                    commit_sequence, flags, origin_service_id, origin_commit_sequence)
        VALUES ($1, $2, $2, 'Item', $3, $4, NULL, NOW(), nextval('wh_commit_seq'), 0, $5, $6)
        """, ct, id, stream, version, registered ? TypeNameFormatter.Format(payload.GetType()) : unregisteredType, origin, 10L * (position + 1));
      var metadata = new EnvelopeMetadata { MessageId = MessageId.From(id), Hops = [] };
      await _runAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES ($1, $2::jsonb, $3::jsonb)", ct,
        id,
        JsonSerializer.Serialize(payload, jsonOptions.GetTypeInfo(payload.GetType())),
        JsonSerializer.Serialize(metadata, jsonOptions.GetTypeInfo(typeof(EnvelopeMetadata))));
    }
    return stored;
  }

  /// <summary>A cursor at rest on the stream's last event, with no snapshot, frontier, generation or marks.</summary>
  private static Task _restingCursorAsync(NpgsqlConnection conn, Guid stream, string perspective, Guid last, CancellationToken ct) =>
    _runAsync(conn, "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES ($1, $2, $3, 2)", ct,
      stream, perspective, last);

  /// <summary>That cursor as the re-sequence left it: flagged from the event at version 1, which is queued.</summary>
  private static async Task _flaggedCursorAsync(NpgsqlConnection conn, Guid stream, string perspective, List<Guid> events, CancellationToken ct) {
    await using var transaction = await conn.BeginTransactionAsync(ct);
    await _restingCursorAsync(conn, stream, perspective, events[^1], ct);
    await _runAsync(conn, """
      UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = $3, history_changed_at = $3,
        rewind_flagged_at = NOW(), rewind_first_flagged_at = NOW()
      WHERE stream_id = $1 AND perspective_name = $2
      """, ct, stream, perspective, events[0]);
    await _runAsync(conn, """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
                                         created_at, priority, stream_version)
      VALUES (gen_random_uuid(), $1, $2, $3, compute_partition($1, 10000), 1, 0, NOW(), 250, 1)
      """, ct, stream, perspective, events[0]);
    await transaction.CommitAsync(ct);
    await Assert.That(await _generationAsync(conn, stream, perspective, ct)).IsEqualTo(1L).Because("precondition: flagged once");
  }

  /// <summary>Commits one event of the perspective's own and waits until the worker has applied it.</summary>
  private static async Task _applyOneAsync(Pipeline pipeline, NpgsqlConnection conn, Guid stream, decimal amount, CancellationToken ct) {
    var eventId = (await pipeline.CommitAsync(conn, [(stream, amount)], ct))[0];
    // Read before the worker takes it, or already completed and recorded: either way its completion names it.
    var work = await _workIdOrNullAsync(conn, eventId, ct);
    if (work is { } id) {
      try {
        await pipeline.Completed.WaitAsync(items => items.Contains(id), ct);
      } catch (TimeoutException) {
        var warnings = pipeline.Logs.Snapshot().Where(l => l.Level >= LogLevel.Warning).TakeLast(5).Select(l => $"{l.EventId}: {l.Message} {l.Exception}");
        Assert.Fail($"a healthy event of stream {stream} was not applied. Last warnings: {string.Join(" | ", warnings)}");
      }
    }
    await Assert.That(await _readAmountAsync(conn, stream, ct)).IsEqualTo(amount);
  }

  private static async Task<Guid?> _workIdOrNullAsync(NpgsqlConnection conn, Guid eventId, CancellationToken ct) {
    await using var command = new NpgsqlCommand("SELECT event_work_id FROM wh_perspective_events WHERE event_id = $1", conn);
    command.Parameters.AddWithValue(eventId);
    return await command.ExecuteScalarAsync(ct) as Guid?;
  }

  private static (List<PerspectiveRewindStarted> Started, List<PerspectiveRewindCompleted> Completed) _rewindsOf(
      IntegrityWireDispatcher dispatcher, Guid stream) {
    lock (dispatcher.Published) {
      return ([.. dispatcher.Published.OfType<PerspectiveRewindStarted>().Where(e => e.RewoundStreamId == stream)],
        [.. dispatcher.Published.OfType<PerspectiveRewindCompleted>().Where(e => e.RewoundStreamId == stream)]);
    }
  }

  /// <summary>The cursor and what is queued for it, in one line; positions are named by their event's version.</summary>
  private static Task<string> _cursorStateAsync(NpgsqlConnection conn, Guid stream, string perspective, CancellationToken ct) =>
    _textAsync(conn, """
      SELECT format('status=%s trigger=%s last=%s queued=%s', c.status,
        COALESCE((SELECT e.version::text FROM wh_event_store e WHERE e.event_id = c.rewind_trigger_event_id), 'none'),
        (SELECT e.version FROM wh_event_store e WHERE e.event_id = c.last_event_id),
        COALESCE((SELECT string_agg(format('(status %s, priority %s, stream_version %s)', pe.status, pe.priority, pe.stream_version), ' ')
                  FROM wh_perspective_events pe
                  WHERE pe.stream_id = c.stream_id AND pe.perspective_name = c.perspective_name AND pe.processed_at IS NULL), 'none'))
      FROM wh_perspective_cursors c WHERE c.stream_id = $1 AND c.perspective_name = $2
      """, ct, stream, perspective);

  private static Task<string> _attemptsAsync(NpgsqlConnection conn, Guid stream, CancellationToken ct) =>
    _textAsync(conn, """
      SELECT COALESCE((SELECT format('attempts %s, failures %s, error %s', attempts, failures, COALESCE(error, 'none'))
                       FROM wh_perspective_events WHERE stream_id = $1 AND processed_at IS NULL), 'gone')
      """, ct, stream);

  private static Task<long> _generationAsync(NpgsqlConnection conn, Guid stream, string perspective, CancellationToken ct) =>
    _countAsync(conn, "SELECT COALESCE(generation, 0) FROM wh_perspective_cursors WHERE stream_id = $1 AND perspective_name = $2", ct, stream, perspective);

  private static async Task<Guid> _queuedWorkAsync(NpgsqlConnection conn, Guid stream, string perspective, CancellationToken ct) =>
    Guid.Parse(await _textAsync(conn,
      "SELECT event_work_id::text FROM wh_perspective_events WHERE stream_id = $1 AND perspective_name = $2 AND processed_at IS NULL", ct, stream, perspective));

  private static async Task<Guid> _eventAtAsync(NpgsqlConnection conn, Guid stream, int version, CancellationToken ct) =>
    Guid.Parse(await _textAsync(conn, "SELECT event_id::text FROM wh_event_store WHERE stream_id = $1 AND version = $2", ct, stream, version));

  private static async Task<int> _notesAsync(NpgsqlConnection conn, Guid stream, CancellationToken ct) =>
    int.Parse(await _textAsync(conn, "SELECT data ->> 'Notes' FROM wh_per_late_created_item WHERE id = $1", ct, stream), CultureInfo.InvariantCulture);

  private static Task _copyOrderRowAsync(NpgsqlConnection conn, Guid from, Guid to, CancellationToken ct) =>
    _runAsync(conn, """
      INSERT INTO wh_per_order__store (id, data, metadata, scope, created_at, updated_at, version)
      SELECT $2, data, metadata, scope, created_at, updated_at, version FROM wh_per_order__store WHERE id = $1
      """, ct, from, to);

  private static Task<string> _orderRowAsync(NpgsqlConnection conn, Guid stream, CancellationToken ct) =>
    _textAsync(conn, "SELECT to_jsonb(o)::text FROM wh_per_order__store o WHERE o.id = $1", ct, stream);

  private static int _numberOf(string migration) => int.Parse(migration[..migration.IndexOf('_', StringComparison.Ordinal)], CultureInfo.InvariantCulture);

  private static async Task _runAsync(NpgsqlConnection conn, string sql, CancellationToken ct, params object[] args) {
    await using var command = _command(conn, sql, args);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, CancellationToken ct, params object[] args) {
    await using var command = _command(conn, sql, args);
    return (string)(await command.ExecuteScalarAsync(ct))!;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, CancellationToken ct, params object[] args) {
    await using var command = _command(conn, sql, args);
    return (long)(await command.ExecuteScalarAsync(ct))!;
  }

  private static NpgsqlCommand _command(NpgsqlConnection conn, string sql, object[] args) {
    var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(arg is string text ? new NpgsqlParameter { Value = text, NpgsqlDbType = NpgsqlDbType.Text } : new NpgsqlParameter { Value = arg });
    }
    return command;
  }
}
