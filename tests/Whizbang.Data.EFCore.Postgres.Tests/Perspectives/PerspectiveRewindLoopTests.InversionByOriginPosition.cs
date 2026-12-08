// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Census sequencing finding c1: the worker's inversion detector compares a pending event's LOCAL commit sequence with
/// the cursor's (<c>_findCursorInversionAnchorByCommitSequence</c>), but a stream's events are ordered by their origin
/// position (#2801). An event the consumer stored before another, but that the origin placed after it, is not an
/// inversion when it is pending behind a cursor on that other event: applying it live is applying it in order. On the
/// census 145 rewinds (39,323 events replayed) were of this class: the anchor after the cursor by origin position.
/// </summary>
/// <remarks>
/// <para>
/// The shape: the origin emits Created, then a first note, then a second note. The consumer stores Created, then the SECOND
/// note, then the FIRST (its local commit sequences ascend in that order). The second note's work is held back (leased to
/// a service that stopped) while the worker applies Created and the first note: the cursor is on the first note, with the
/// highest local commit sequence applied. Then the second note's work is released. It is after the cursor by origin
/// position and below it by local commit sequence.
/// </para>
/// <para>
/// Passes only when the worker applies the second note without a rewind (and the row is right). The fold is the same
/// either way, so the row is checked too: a fix that skips the note is caught.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
public partial class PerspectiveRewindLoopTests {
  [Test]
  [NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
  [Arguments(false)]   // its work row waits while the others complete: the completion judges it (903, by local version)
  [Arguments(true)]    // its work row is queued after they complete: the worker's detector judges it (by local commit sequence)
  public async Task AnEventAfterTheCursorByOriginPosition_StoredWithALowerLocalSequence_IsAppliedWithoutARewindAsync(bool queuedLater) {
    var ct = CancellationToken.None;
    var streamId = (Guid)TrackedGuid.New();
    var rewinds = new RewindCountingLogger();
    await using var pipeline = _composePipeline(rewinds, snapshots: false);
    await using var conn = await _openAsync(ct);
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    await pipeline.RegisterAsync(conn, ct);
    foreach (var eventType in new[] { typeof(LateItemCreatedEvent), typeof(LateItemNotedEvent) }) {
      await using var assoc = conn.CreateCommand();
      assoc.CommandText = """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @eventType, 'perspective', @target, 'rewind-loop-svc', @eventType, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      assoc.Parameters.AddWithValue("eventType", TypeNameFormatter.Format(eventType));
      assoc.Parameters.AddWithValue("target", _lateCreatedPerspective);
      await assoc.ExecuteNonQueryAsync(ct);
    }
    var options = JsonContextRegistry.CreateCombinedOptions();
    string payload<T>(T @event) => JsonSerializer.Serialize(@event, options.GetTypeInfo(typeof(T)));
    var createdType = TypeNameFormatter.Format(typeof(LateItemCreatedEvent));
    var notedType = TypeNameFormatter.Format(typeof(LateItemNotedEvent));
    var ids = await h.EmitAsync(
      new TwoServiceEmit(streamId, createdType, 0, null, payload(new LateItemCreatedEvent { StreamId = streamId, Name = "item" })),
      new TwoServiceEmit(streamId, notedType, 0, null, payload(new LateItemNotedEvent { StreamId = streamId, Text = "first" })),
      new TwoServiceEmit(streamId, notedType, 0, null, payload(new LateItemNotedEvent { StreamId = streamId, Text = "second" })));
    var (created, firstNote, secondNote) = (ids[0], ids[1], ids[2]);
    await Assert.That((await h.DeliverAsync([created, secondNote, firstNote])).Count).IsEqualTo(3);
    await Assert.That(await _localSequenceAsync(conn, secondNote, ct)).IsLessThan(await _localSequenceAsync(conn, firstNote, ct))
      .Because("precondition: the consumer stored the second note before the first");

    // Created and the first note are released to the worker; the second note's work stays leased to the stopped writer,
    // or, in the second case, is not queued until they complete (as a writer that queues a stream's work again does).
    if (queuedLater) {
      await _executeAsync(conn, """
        DROP TABLE IF EXISTS test_held_perspective_work;
        CREATE TABLE test_held_perspective_work AS SELECT * FROM wh_perspective_events WHERE event_id = @id;
        DELETE FROM wh_perspective_events WHERE event_id = @id;
        """, secondNote, ct);
    }
    var firstWork = await _releaseAllButAsync(conn, streamId, secondNote, ct);
    await pipeline.StartAsync(ct);
    await _completionOfAllAsync(pipeline, conn, streamId, firstWork, ct);
    await Assert.That(await _scalarAsync<Guid>(conn,
      $"SELECT last_event_id FROM wh_perspective_cursors WHERE stream_id = @id AND perspective_name = '{_lateCreatedPerspective}'", streamId, ct))
      .IsEqualTo(firstNote).Because("precondition: the cursor is on the first note, above the second note's local sequence");
    await Assert.That(rewinds.Count).IsEqualTo(0).Because("precondition: nothing so far was out of order");

    if (queuedLater) {
      await _executeAsync(conn, """
        INSERT INTO wh_perspective_events SELECT * FROM test_held_perspective_work WHERE event_id = @id;
        DROP TABLE test_held_perspective_work;
        """, secondNote, ct);
      await Assert.That(await _scalarAsync<bool>(conn,
        $"SELECT (status & 32) = 32 FROM wh_perspective_cursors WHERE stream_id = @id AND perspective_name = '{_lateCreatedPerspective}'", streamId, ct))
        .IsFalse().Because("precondition: no straggler was queued when the first run completed, so the cursor is not flagged");
    }
    var secondWork = await _releasedWorkIdsAsync(conn, streamId, pipeline.InstanceProvider.InstanceId, ct);
    await _completionOfAllAsync(pipeline, conn, streamId, secondWork, ct);

    await using (var row = conn.CreateCommand()) {
      row.CommandText = "SELECT format('%s %s %s', data->>'Name', data->>'Notes', data->>'LastNote') FROM wh_per_late_created_item WHERE id = @id";
      row.Parameters.AddWithValue("id", streamId);
      await Assert.That(await row.ExecuteScalarAsync(ct) as string ?? "no row").IsEqualTo("item 2 second")
        .Because("the second note is folded after the first, as the origin ordered them");
    }
    await Assert.That(rewinds.Count).IsEqualTo(0)
      .Because("the second note is after the cursor by origin position, the stream's order (#2801); a lower local commit "
        + $"sequence does not make it an inversion (worker log: {string.Join(" | ", rewinds.All)})");
  }

  private static async Task<long> _localSequenceAsync(NpgsqlConnection conn, Guid eventId, CancellationToken ct) =>
    await _scalarAsync<long>(conn, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", eventId, ct);

  /// <summary>Releases the stream's pending work to the claim loop except the held event's, which stays leased to the
  /// stopped writer; answers the released work ids.</summary>
  private static async Task<List<Guid>> _releaseAllButAsync(NpgsqlConnection conn, Guid streamId, Guid held, CancellationToken ct) {
    await using (var release = conn.CreateCommand()) {
      release.CommandText = """
        UPDATE wh_perspective_events SET lease_expiry = NOW() + INTERVAL '1 day' WHERE stream_id = @id AND event_id = @held;
        UPDATE wh_perspective_events SET instance_id = NULL, lease_expiry = NULL
        WHERE stream_id = @id AND processed_at IS NULL AND event_id <> @held;
        DELETE FROM wh_active_streams WHERE stream_id = @id;
        """;
      release.Parameters.AddWithValue("id", streamId);
      release.Parameters.AddWithValue(nameof(held), held);
      await release.ExecuteNonQueryAsync(ct);
    }
    await using var command = conn.CreateCommand();
    command.CommandText = "SELECT event_work_id FROM wh_perspective_events WHERE stream_id = @id AND processed_at IS NULL AND event_id <> @held";
    command.Parameters.AddWithValue("id", streamId);
    command.Parameters.AddWithValue(nameof(held), held);
    var ids = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }
}
