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
/// A stream's creating event received without its origin position, after the updates the origin committed after it
/// (#2788). Its origin published it at once, racing its stamp (<c>SequenceIntegrity.None</c>), and published the updates
/// once stamped, so the consumer stores and applies the updates first: the perspective keeps no row for a stream it has
/// not seen created, so it drops them. The ids were minted in one millisecond, so they say nothing about the order.
/// </summary>
/// <remarks>
/// <para>
/// When the late event arrives, the replay places it among its origin's events by its id (#2379), and the cursor's fold
/// must be that replay's order: the receive chain declares a rewind exactly when the replay puts the late event before an
/// event the cursor applied. A later fill of its position then compares the replay order before and after the fill, and
/// rewinds when they differ, which is right only while the cursor's fold is the replay's order (#2544, #2571).
/// </para>
/// <para>
/// Each case is one arrangement of the three ids. Real stores, the real receive chain, claim loop, perspective worker,
/// generated runner and position fill; every wait is on a work row's completion signal.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/rewind#detection</docs>
public partial class PerspectiveRewindLoopTests {
  private static readonly string _lateCreatedPerspective = TypeNameFormatter.GetPerspectiveName(typeof(LateCreatedItemPerspective));

  /// <summary>
  /// The creating event's id sorts above the cursor's last applied update and below the first one. The replay places it
  /// first (before the first update whose id sorts after its own), so the cursor, which applied both updates, applied an
  /// event the replay puts after it: the receive chain declares the rewind, and the rewind folds the creating event
  /// first. Before #2788 the chain compared the id only with the cursor's last applied event, declared nothing, and the
  /// fill that later supplied the position left the replay order (and so the row) as it was: the notes were lost for good.
  /// </summary>
  [Test]
  [NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
  public async Task AnUnpositionedCreatingEvent_WhoseIdSortsBetweenTheAppliedUpdates_IsFoldedFirstByTheRewindItDeclaresAsync() {
    var ct = CancellationToken.None;
    var (created, firstNote, secondNote) = _idsOfOneMillisecond(createdTail: 2, firstNoteTail: 3, secondNoteTail: 1);
    await using var scenario = await _lateCreatingEventAsync(created, firstNote, secondNote, ct);

    await scenario.DeliverTheCreatingEventAsync(ct);

    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second")
      .Because("the creating event the replay places first is folded first, and both notes apply to the row it creates");
    await Assert.That(scenario.Rewinds).IsEqualTo(1).Because("the late event declared one rewind");

    await scenario.FillThePositionsAsync(ct);

    await Assert.That(await scenario.FlaggedAsync(ct)).IsFalse()
      .Because("the position puts the creating event where the replay already placed it: nothing to repair");
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second");
  }

  /// <summary>
  /// The creating event's id sorts below every applied update. It is a straggler by its id as by its position, and the
  /// receive chain has always declared the rewind for it; the rewind folds it first, and the fill changes nothing. This
  /// fails before #2788 too, at the worker: the pipeline applied the stream moments before, so its cursor cache is warm,
  /// the stored flag is not read again, the event is applied live, and the completion leaves the cursor unflagged.
  /// </summary>
  [Test]
  [NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
  public async Task AnUnpositionedCreatingEvent_WhoseIdSortsBelowTheAppliedUpdates_IsFoldedFirstByTheRewindItDeclaresAsync() {
    var ct = CancellationToken.None;
    var (created, firstNote, secondNote) = _idsOfOneMillisecond(createdTail: 1, firstNoteTail: 2, secondNoteTail: 3);
    await using var scenario = await _lateCreatingEventAsync(created, firstNote, secondNote, ct);

    await scenario.DeliverTheCreatingEventAsync(ct);

    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second");
    await Assert.That(scenario.Rewinds).IsEqualTo(1);

    await scenario.FillThePositionsAsync(ct);

    await Assert.That(await scenario.FlaggedAsync(ct)).IsFalse();
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second");
  }

  /// <summary>
  /// Lock-in (passes before #2788): the creating event's id sorts above every applied update. The replay places it last,
  /// as it arrived, so the receive chain declares nothing: with no position, nothing tells the receiver it belongs first,
  /// and <c>SequenceIntegrity.None</c> keeps its latency (no rewind for every event that arrives in order). The row is
  /// created without the notes until the fill supplies the position; that reorders the replay, rewinds the perspective,
  /// and the replay folds the creating event first.
  /// </summary>
  [Test]
  [NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
  public async Task AnUnpositionedCreatingEvent_WhoseIdSortsAboveTheAppliedUpdates_IsFoldedFirstOnceTheFillPlacesItAsync() {
    var ct = CancellationToken.None;
    var (created, firstNote, secondNote) = _idsOfOneMillisecond(createdTail: 3, firstNoteTail: 1, secondNoteTail: 2);
    await using var scenario = await _lateCreatingEventAsync(created, firstNote, secondNote, ct);

    await scenario.DeliverTheCreatingEventAsync(ct);

    await Assert.That(scenario.Rewinds).IsEqualTo(0).Because("the replay places the late event last, as the cursor applied it");
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 0 ")
      .Because("until its position is known the creating event is folded where its id places it, after the notes");

    await scenario.FillThePositionsAsync(ct);

    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second")
      .Because("the fill moves the creating event first in the replay, rewinds the perspective, and the replay folds both notes");
    await Assert.That(scenario.Rewinds).IsEqualTo(1);
    await Assert.That(await scenario.FlaggedAsync(ct)).IsFalse();
  }

  /// <summary>
  /// Three version-7 ids of one millisecond whose order is given by their last digits: what one origin mints for events it
  /// stores together, whose ids are in no order relative to the order it stores them in.
  /// </summary>
  private static (Guid Created, Guid FirstNote, Guid SecondNote) _idsOfOneMillisecond(int createdTail, int firstNoteTail, int secondNoteTail) {
    var prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    Guid of(int tail) => Guid.Parse($"{prefix}8000-{tail:D12}");
    return (of(createdTail), of(firstNoteTail), of(secondNoteTail));
  }

  /// <summary>
  /// The origin emits the creating event, then two notes, in that order (its commit sequences ascend in that order); the
  /// consumer receives the notes with their positions and applies them (no row: the perspective drops them), and the test
  /// then delivers the creating event without its position.
  /// </summary>
  private async Task<LateCreatingEventScenario> _lateCreatingEventAsync(Guid created, Guid firstNote, Guid secondNote, CancellationToken ct) {
    var streamId = (Guid)TrackedGuid.New();
    var rewinds = new RewindCountingLogger();
    var pipeline = _composePipeline(rewinds, snapshots: false);
    var conn = await _openAsync(ct);
    var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var scenario = new LateCreatingEventScenario(pipeline, rewinds, conn, h, streamId, created);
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
    _ = await h.EmitAsync(
      new TwoServiceEmit(streamId, createdType, 0, null, payload(new LateItemCreatedEvent { StreamId = streamId, Name = "item" }), created),
      new TwoServiceEmit(streamId, notedType, 0, null, payload(new LateItemNotedEvent { StreamId = streamId, Text = "first" }), firstNote),
      new TwoServiceEmit(streamId, notedType, 0, null, payload(new LateItemNotedEvent { StreamId = streamId, Text = "second" }), secondNote));
    await Assert.That((await h.DeliverAsync([firstNote, secondNote])).Count).IsEqualTo(2);
    var notes = await _releasedWorkIdsAsync(conn, streamId, pipeline.InstanceProvider.InstanceId, ct);
    await Assert.That(notes.Count).IsEqualTo(2).Because("each note is queued for the perspective");
    await pipeline.StartAsync(ct);
    await _completionOfAllAsync(pipeline, conn, streamId, notes, ct);
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("no row").Because("precondition: a note for a stream with no row is dropped");
    await Assert.That(await _scalarAsync<Guid>(conn,
      $"SELECT last_event_id FROM wh_perspective_cursors WHERE stream_id = @id AND perspective_name = '{_lateCreatedPerspective}'", streamId, ct))
      .IsEqualTo(secondNote).Because("precondition: the cursor applied both notes, although neither wrote a row");
    return scenario;
  }

  /// <summary>One stream of the scenario: the pipeline applying it, the two services, and the late creating event.</summary>
  private sealed class LateCreatingEventScenario(
      Pipeline pipeline, RewindCountingLogger rewinds, NpgsqlConnection conn, TwoServiceHarness h, Guid streamId, Guid created)
      : IAsyncDisposable {
    /// <summary>The rewinds the worker decided on for the stream so far: a cursor flagged for one, or an inversion.</summary>
    public int Rewinds => rewinds.Count;

    /// <summary>Every warning the worker logged so far, in order.</summary>
    public IReadOnlyCollection<string> Logs => rewinds.All;

    /// <summary>Delivers the creating event without its position, then waits for every work row it queued to complete.</summary>
    public async Task DeliverTheCreatingEventAsync(CancellationToken ct) {
      await Assert.That((await h.DeliverAsync([created], withSequence: false)).Count).IsEqualTo(1);
      await Assert.That(await _scalarAsync<bool>(conn,
        "SELECT origin_commit_sequence IS NULL FROM wh_event_store WHERE event_id = @id", created, ct)).IsTrue()
        .Because("precondition: the creating event is held without its origin position");
      await _completionOfAllAsync(pipeline, conn, streamId,
        await _releasedWorkIdsAsync(conn, streamId, pipeline.InstanceProvider.InstanceId, ct), ct);
    }

    /// <summary>One cycle of the consumer's position fill, then waits for every work row it queued to complete.</summary>
    public async Task FillThePositionsAsync(CancellationToken ct) {
      _ = await h.RunConsumerPositionFillAsync();
      await Assert.That(await _scalarAsync<bool>(conn,
        "SELECT origin_commit_sequence IS NOT NULL FROM wh_event_store WHERE event_id = @id", created, ct)).IsTrue()
        .Because("precondition: the origin answered the creating event's position");
      await _completionOfAllAsync(pipeline, conn, streamId,
        await _releasedWorkIdsAsync(conn, streamId, pipeline.InstanceProvider.InstanceId, ct), ct);
    }

    /// <summary>The row as "name notes last-note", or "no row".</summary>
    public async Task<string> RowAsync(CancellationToken ct) {
      await using var command = conn.CreateCommand();
      command.CommandText = "SELECT format('%s %s %s', data->>'Name', data->>'Notes', data->>'LastNote') FROM wh_per_late_created_item WHERE id = @id";
      command.Parameters.AddWithValue("id", streamId);
      return await command.ExecuteScalarAsync(ct) as string ?? "no row";
    }

    /// <summary>Whether the stream's cursor for the perspective is flagged for a rewind.</summary>
    public Task<bool> FlaggedAsync(CancellationToken ct) => _scalarAsync<bool>(conn,
      $"SELECT (status & 32) = 32 FROM wh_perspective_cursors WHERE stream_id = @id AND perspective_name = '{_lateCreatedPerspective}'",
      streamId, ct);

    public async ValueTask DisposeAsync() {
      await h.DisposeAsync();
      await conn.DisposeAsync();
      await pipeline.DisposeAsync();
    }
  }
}
