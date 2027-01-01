// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3478: a flagged rewind that is refused, because the stream's history is gone, ends when the flag came from an event
/// the perspective does not read. The runner drops the late event and applies nothing; nothing retired the event on this
/// path, so the flag and its row stayed and every lease asked for the same refused rewind again.
/// </summary>
/// <remarks>
/// Real PostgreSQL and the pipeline of this class: the real claim loop, worker, coordinator, event store and generated
/// runners. Each cycle is one healthy event committed and applied, so the worker has claimed and finished a batch since.
/// </remarks>
public partial class ReapedBodyBatchIsolationTests {
  /// <summary>
  /// A reaped ephemeral stream: its consumed events keep their rows and have no bodies, no snapshot precedes the late
  /// event, and the late event is of a type this service does not register.
  /// </summary>
  [Test]
  [Timeout(180_000)]
  public async Task ARefusedRewindOfAReapedEphemeralStream_FromAnEventThePerspectiveDoesNotRead_IsFinishedAsync(
      CancellationToken cancellationToken) {
    var perspective = TypeNameFormatter.GetPerspectiveName(typeof(RoomPresencePerspective));
    var dispatcher = new IntegrityWireDispatcher();
    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Background, services => {
      services.AddSingleton<IDispatcher>(dispatcher);
      EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
        services, typeof(WorkCoordinationDbContext), typeof(RoomPresence), "wh_per_room_presence", new PostgresUpsertStrategy());
    });
    await using var conn = await _openAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    var entered = TypeNameFormatter.Format(typeof(RoomEnteredEvent));
    await _runAsync(conn, """
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), $2, 'perspective', $1, 'reaped-body-svc', $2, NOW(), NOW())
      """, cancellationToken, perspective, entered);
    await pipeline.StartAsync(cancellationToken);
    var stream = (Guid)TrackedGuid.New();
    var late = await _seedAnEventOfATypeNoOneHereReadsAsync(conn, stream, cancellationToken);
    var consumed = new List<Guid>();
    for (var version = 2; version <= 3; version++) {
      consumed.Add(TrackedGuid.New());
      await _runAsync(conn, """
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at, commit_sequence, flags)
        VALUES ($1, $2, $2, 'Room', $3, $4, NULL, NOW(), nextval('wh_commit_seq'), 1)
        """, cancellationToken, consumed[^1], stream, version, entered);
    }

    await _flaggedCursorAsync(conn, stream, perspective, [late, .. consumed], cancellationToken);

    await _assertTheRefusedRewindEndsAsync(pipeline, dispatcher, conn, stream, perspective, cancellationToken);
  }

  /// <summary>
  /// A stream whose archive was deleted: the perspective has read events after the late one, with their bodies, so the
  /// store holds events it reads, and still the history a replay needs is gone.
  /// </summary>
  [Test]
  [Timeout(180_000)]
  public async Task ARefusedRewindOfAStreamWhoseArchiveWasDeleted_FromAnEventThePerspectiveDoesNotRead_IsFinishedAsync(
      CancellationToken cancellationToken) {
    var dispatcher = new IntegrityWireDispatcher();
    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Background, services => {
      services.AddSingleton<IDispatcher>(dispatcher);
      services.AddSingleton<IArchivedStreamExtents>(new PostgresArchivedStreamExtents(
        new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null)));
    });
    await using var conn = await _openAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    await pipeline.StartAsync(cancellationToken);
    var stream = (Guid)TrackedGuid.New();
    var late = await _seedAnEventOfATypeNoOneHereReadsAsync(conn, stream, cancellationToken);
    await _applyOneAsync(pipeline, conn, stream, 10m, cancellationToken);
    await _applyOneAsync(pipeline, conn, stream, 20m, cancellationToken);
    await _runAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, archive_deleted_at)
      VALUES ($1, 'Order', NOW(), NOW(), 3, NOW())
      ON CONFLICT (stream_id) DO UPDATE SET archive_deleted_at = NOW()
      """, cancellationToken, stream);

    await _runAsync(conn, """
      WITH flagged AS (
        UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = $3, rewind_flagged_at = NOW(),
                                          rewind_first_flagged_at = NOW()
        WHERE stream_id = $1 AND perspective_name = $2
        RETURNING stream_id, perspective_name)
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
                                         created_at, priority, stream_version)
      SELECT gen_random_uuid(), stream_id, perspective_name, $3, compute_partition($1, 10000), 1, 0, NOW(), 250, 1 FROM flagged
      """, cancellationToken, stream, _orders, late);

    await _assertTheRefusedRewindEndsAsync(pipeline, dispatcher, conn, stream, _orders, cancellationToken);
    await Assert.That(await _readAmountAsync(conn, stream, cancellationToken)).IsEqualTo(20m).Because("the row is left as it was");
  }

  private static async Task _assertTheRefusedRewindEndsAsync(
      Pipeline pipeline, IntegrityWireDispatcher dispatcher, NpgsqlConnection conn, Guid stream, string perspective, CancellationToken ct) {
    await pipeline.Claims.WaitAsync(items => items.Any(c => c.Contains(stream)), ct, fromNow: false);
    var healthy = (Guid)TrackedGuid.New();
    for (var cycle = 0; cycle < CLAIM_CYCLES; cycle++) {
      await _applyOneAsync(pipeline, conn, healthy, 1m + cycle, ct);
    }

    var (started, completed) = _rewindsOf(dispatcher, stream);
    var state = await _cursorStateAsync(conn, stream, perspective, ct);
    var seen = $"{started.Count} rewinds started and {completed.Count} completed with {completed.Sum(c => c.EventsReplayed)} events "
      + $"replayed; cursor {state}; row {await _attemptsAsync(conn, stream, ct)}";
    await Assert.That(completed.Count).IsEqualTo(1).Because($"the rewind is asked for once: {seen}");
    await Assert.That(completed[0].EventsReplayed).IsEqualTo(0).Because("the rewind is refused, not run");
    await Assert.That(state).IsEqualTo("status=2 trigger=none last=3 queued=none")
      .Because($"the late event is retired, and the flag and its row finish together: {seen}");
  }
}
