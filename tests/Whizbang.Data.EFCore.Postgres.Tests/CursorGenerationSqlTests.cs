// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2788: the perspective cursor's generation. A writer that asks for a rewind (sets the flag, names a trigger, restamps
/// the flag times or clears the replay frontier) raises it; a completion that settles a rewind, or advances an ordinary
/// position, does not. The worker reads the generation with the cursor, sees it on every row it fetches, and stamps the one
/// it read on its completion: a completion whose generation is stale leaves the cursor as it is, flag and position
/// included, so a rewind asked for while the worker applied the stream is never cleared by that worker.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
[Category("Shard4")]
public class CursorGenerationSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = "cursor_generation_probe";
  private const string OTHER_PERSPECTIVE = "cursor_generation_probe_without_cursor";
  private const int REWIND_REQUIRED = 32;

  [Test]
  public async Task ARewindAskedFor_RaisesTheGeneration_AndAnOrdinaryOrSettlingWriteDoesNotAsync() {
    var (stream, e) = await _streamAsync(3);
    await _cursorAsync(stream, e[0]);

    await _execAsync($"UPDATE wh_perspective_cursors SET last_event_id = '{e[1]}', status = 2 WHERE stream_id = '{stream}'");
    await Assert.That(await _generationAsync(stream)).IsEqualTo(0L).Because("an ordinary completion moves the position only");

    await _execAsync($"UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = '{e[2]}', "
      + $"rewind_flagged_at = now(), rewind_first_flagged_at = now() WHERE stream_id = '{stream}'");
    await Assert.That(await _generationAsync(stream)).IsEqualTo(1L).Because("a rewind was asked for");

    await _execAsync($"UPDATE wh_perspective_cursors SET rewind_trigger_event_id = '{e[1]}' WHERE stream_id = '{stream}'");
    await Assert.That(await _generationAsync(stream)).IsEqualTo(2L).Because("an earlier trigger is a new ask");

    await _execAsync($"UPDATE wh_perspective_cursors SET rewind_flagged_at = now() + interval '1 second' WHERE stream_id = '{stream}'");
    await Assert.That(await _generationAsync(stream)).IsEqualTo(3L).Because("a declaration restamps the flag time");

    await _execAsync($"UPDATE wh_perspective_cursors SET status = 2 WHERE stream_id = '{stream}'");
    await Assert.That(await _generationAsync(stream)).IsEqualTo(3L).Because("settling a rewind asks for nothing");

    await _execAsync($"UPDATE wh_perspective_cursors SET replayed_through_commit_sequence = 5 WHERE stream_id = '{stream}'");
    await Assert.That(await _generationAsync(stream)).IsEqualTo(3L).Because("a completed replay records its frontier");

    await _execAsync($"UPDATE wh_perspective_cursors SET replayed_through_commit_sequence = NULL WHERE stream_id = '{stream}'");
    await Assert.That(await _generationAsync(stream)).IsEqualTo(4L).Because("clearing the frontier asks for a replay");
  }

  [Test]
  public async Task ACursorInsertedFlagged_StartsAtGenerationOne_AndAnUnflaggedOneAtZeroAsync() {
    var (stream, e) = await _streamAsync(2);
    await _cursorAsync(stream, e[0]);
    await _execAsync("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, rewind_trigger_event_id) "
      + $"VALUES ('{stream}', '{OTHER_PERSPECTIVE}', '{e[0]}', {2 | REWIND_REQUIRED}, '{e[1]}')");

    await Assert.That(await _generationAsync(stream)).IsEqualTo(0L);
    await Assert.That(await _generationAsync(stream, OTHER_PERSPECTIVE)).IsEqualTo(1L)
      .Because("a worker that read no cursor holds generation 0, and a cursor created to ask for a rewind is past it");
  }

  /// <summary>
  /// The guard: the trigger that raises the generation watches every rewind column the table has, derived from the
  /// table itself (the status flag and every column named <c>rewind_*</c> or <c>replayed_*</c>), so a rewind column
  /// added later without the trigger watching it fails here.
  /// </summary>
  [Test]
  public async Task TheGenerationTrigger_WatchesEveryRewindColumnOfTheTableAsync() {
    await using var conn = await _openAsync();
    var columns = await _listAsync(conn, """
      SELECT column_name FROM information_schema.columns
      WHERE table_schema = current_schema() AND table_name = 'wh_perspective_cursors'
        AND (column_name = 'status' OR column_name LIKE 'rewind\_%' OR column_name LIKE 'replayed\_%')
      ORDER BY column_name
      """);
    var definitions = await _listAsync(conn, """
      SELECT pg_get_triggerdef(t.oid) FROM pg_trigger t
      WHERE t.tgrelid = 'wh_perspective_cursors'::regclass AND NOT t.tgisinternal
        AND pg_get_triggerdef(t.oid) LIKE '%_wh_raise_cursor_generation%'
      """);

    await Assert.That(columns.Count).IsGreaterThanOrEqualTo(5).Because("precondition: the flag, the trigger, two flag times, the frontier");
    await Assert.That(definitions.Count).IsEqualTo(2).Because("one trigger for an update, one for an insert");
    var update = definitions.Single(d => d.Contains("BEFORE UPDATE", StringComparison.Ordinal));
    await Assert.That(columns.Where(c => !update.Contains(c, StringComparison.Ordinal)).ToList()).IsEmpty()
      .Because("the update trigger's WHEN names every rewind column: " + update);
  }

  [Test]
  public async Task ABatchedCompletion_WithAStaleGeneration_LeavesTheNewerRewindAndThePosition_ACurrentOneIsWrittenAsync() {
    var (stream, e) = await _streamAsync(3);
    await _cursorAsync(stream, e[0]);
    await _declareAsync(stream, e[2]);

    await _coordinatorCompleteAsync(_completion(stream, e[1], generation: 0));

    await Assert.That(await _cursorStateAsync(stream)).IsEqualTo($"{e[0]} {2 | REWIND_REQUIRED} {e[2]}")
      .Because("the worker applied the stream before the rewind was asked for; its completion must not clear it");

    await _coordinatorCompleteAsync(_completion(stream, e[1], generation: 1));

    await Assert.That(await _cursorStateAsync(stream)).IsEqualTo($"{e[1]} 2 ")
      .Because("a worker that read the current generation (it ran the rewind) settles the flag");
  }

  [Test]
  public async Task AnInstantCompletion_WithAStaleGeneration_LeavesTheNewerRewindAndThePosition_ACurrentOneIsWrittenAsync() {
    var (stream, e) = await _streamAsync(3);
    await _cursorAsync(stream, e[0]);
    await _declareAsync(stream, e[2]);

    await _coordinatorReportAsync(_completion(stream, e[1], generation: 0));

    await Assert.That(await _cursorStateAsync(stream)).IsEqualTo($"{e[0]} {2 | REWIND_REQUIRED} {e[2]}");

    await _coordinatorReportAsync(_completion(stream, e[2], generation: 1));

    await Assert.That(await _cursorStateAsync(stream)).IsEqualTo($"{e[2]} 2 ")
      .Because("a run that read the current generation and reached the trigger settles the flag (#2366 keeps it until then)");
  }

  /// <summary>Lock-in: a completion that names no generation (an older instance in a rolling deploy) is written as before.</summary>
  [Test]
  public async Task ACompletionWithoutAGeneration_IsWrittenAsBeforeAsync() {
    var (stream, e) = await _streamAsync(3);
    await _cursorAsync(stream, e[0]);

    await _coordinatorCompleteAsync(_completion(stream, e[1], generation: null));

    await Assert.That(await _cursorStateAsync(stream)).IsEqualTo($"{e[1]} 2 ");
  }

  [Test]
  public async Task TheDrainFetch_CarriesEachRowsCursorGeneration_AndNoneForAPairWithoutACursorAsync() {
    var (stream, e) = await _streamAsync(2);
    await _cursorAsync(stream, e[0]);
    await _declareAsync(stream, e[1]);
    await _queueAsync(stream, e[1], PERSPECTIVE);
    await _queueAsync(stream, e[1], OTHER_PERSPECTIVE);

    await using var context = CreateDbContext();
    var rows = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json)
      .GetStreamEventsAsync((Guid)TrackedGuid.New(), [stream]);

    await Assert.That(rows.Single(r => r.PerspectiveName == PERSPECTIVE).CursorGeneration).IsEqualTo(1L);
    await Assert.That(rows.Single(r => r.PerspectiveName == OTHER_PERSPECTIVE).CursorGeneration).IsNull();
  }

  [Test]
  public async Task TheCursorReads_CarryTheGenerationAsync() {
    var (stream, e) = await _streamAsync(2);
    await _cursorAsync(stream, e[0]);
    await _declareAsync(stream, e[1]);

    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json);

    await Assert.That((await coordinator.GetPerspectiveCursorAsync(stream, PERSPECTIVE))!.Generation).IsEqualTo(1L);
    await Assert.That((await coordinator.GetPerspectiveCursorsBatchAsync([stream])).Single().Generation).IsEqualTo(1L);
  }

  // ===== Helpers =====

  private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();

  private static PerspectiveCursorCompletion _completion(Guid stream, Guid last, long? generation) => new() {
    StreamId = stream,
    PerspectiveName = PERSPECTIVE,
    LastEventId = last,
    Status = PerspectiveProcessingStatus.Completed,
    Generation = generation,
  };

  private async Task _coordinatorCompleteAsync(PerspectiveCursorCompletion completion) {
    await using var context = CreateDbContext();
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json).CompletePerspectiveAsync([completion], [], debugMode: false);
  }

  private async Task _coordinatorReportAsync(PerspectiveCursorCompletion completion) {
    await using var context = CreateDbContext();
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json).ReportPerspectiveCompletionAsync(completion);
  }

  /// <summary>A stream of <paramref name="count"/> stored and stamped events.</summary>
  private async Task<(Guid Stream, Guid[] Events)> _streamAsync(int count) {
    var stream = (Guid)TrackedGuid.New();
    var ids = new Guid[count];
    for (var i = 0; i < count; i++) {
      ids[i] = (Guid)TrackedGuid.New();
      await using var context = CreateDbContext();
      await new EFCoreEventStore<WorkCoordinationDbContext>(context, _json).AppendAsync(stream, new MessageEnvelope<LateItemNotedEvent> {
        MessageId = new MessageId(ids[i]),
        Payload = new LateItemNotedEvent { StreamId = stream, Text = $"note {i}" },
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [],
      });
    }
    await _execAsync("SELECT stamp_pending_commit_sequences()");
    return (stream, ids);
  }

  private Task _cursorAsync(Guid stream, Guid last) => _execAsync(
    $"INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES ('{stream}', '{PERSPECTIVE}', '{last}', 2)");

  /// <summary>A rewind asked for from <paramref name="trigger"/>, as the receive chain declares one.</summary>
  private Task _declareAsync(Guid stream, Guid trigger) => _execAsync(
    $"UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = '{trigger}', rewind_flagged_at = now(), "
    + $"rewind_first_flagged_at = COALESCE(rewind_first_flagged_at, now()) WHERE stream_id = '{stream}' AND perspective_name = '{PERSPECTIVE}'");

  private Task _queueAsync(Guid stream, Guid eventId, string perspective) => _execAsync(
    "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at) "
    + $"VALUES ('{(Guid)TrackedGuid.New()}', '{stream}', '{perspective}', '{eventId}', 0, 1, 0, now() - interval '1 minute')");

  private async Task<long> _generationAsync(Guid stream, string perspective = PERSPECTIVE) {
    await using var conn = await _openAsync();
    await using var cmd = new NpgsqlCommand(
      $"SELECT generation FROM wh_perspective_cursors WHERE stream_id = '{stream}' AND perspective_name = '{perspective}'", conn);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The cursor as "last-event status trigger".</summary>
  private async Task<string> _cursorStateAsync(Guid stream) {
    await using var conn = await _openAsync();
    await using var cmd = new NpgsqlCommand(
      $"SELECT format('%s %s %s', last_event_id, status, rewind_trigger_event_id) FROM wh_perspective_cursors WHERE stream_id = '{stream}' AND perspective_name = '{PERSPECTIVE}'",
      conn);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<List<string>> _listAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    await using var reader = await cmd.ExecuteReaderAsync();
    var values = new List<string>();
    while (await reader.ReadAsync()) {
      values.Add(reader.GetString(0));
    }
    return values;
  }

  private async Task _execAsync(string sql) {
    await using var conn = await _openAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }
}
