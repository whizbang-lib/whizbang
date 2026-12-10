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
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2788: the cursor keeps, per origin, high-water marks of the events its perspective applied: the highest origin
/// position, the highest id, the highest id among the events that came without a position, and the highest id among those
/// that came with one. With the four, the straggler test is the replay's own rule. The completion writes them
/// in the statement it already runs (the first origin in fixed columns, any other in a jsonb map), a rewind's completion
/// recomputes them from the events it replayed, and the receive chain's straggler test reads them from the cursor row it
/// already joins instead of walking the stream (901). A cursor whose marks were never computed whole keeps 901's walk.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#origin-marks</docs>
[Category("Shard4")]
public partial class CursorOriginMarksSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.OriginMarksProbeEvent";
  private const string OTHER_TYPE = "Whizbang.Tests.OriginMarksUnreadEvent";
  private const string PERSPECTIVE = "origin_marks_probe";
  private const int REWIND_REQUIRED = 32;
  private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();

  [Test]
  public async Task AFirstCompletion_RecordsEachOriginsMarks_TheFirstInColumns_AnotherInTheMap_AndThemCompleteAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(3), s.OriginA, 5);
    var a2 = await s.ReceiveAsync(s.Id(7), s.OriginA, 0);
    var b1 = await s.ReceiveAsync(s.Id(2), s.OriginB, 9);

    await s.CompleteAsync(last: b1, applied: [a1, a2, b1]);

    await Assert.That(await s.MarksAsync()).IsEqualTo($"t {s.OriginA} 5 {s.Id(7)} {s.Id(7)} {s.Id(3)}")
      .Because("origin A: position 5, highest id 7, highest unpositioned id 7, highest positioned id 3");
    await Assert.That(await s.OtherOriginAsync(s.OriginB)).IsEqualTo($"9 {s.Id(2)}  {s.Id(2)}")
      .Because("origin B in the map: position 9, id 2, no unpositioned event, positioned id 2");
  }

  [Test]
  public async Task LaterCompletions_RaiseTheMarks_AndNeverLowerThemAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(5), s.OriginA, 8);
    await s.CompleteAsync(last: a1, applied: [a1]);
    var a2 = await s.ReceiveAsync(s.Id(9), s.OriginA, 0);
    await s.CompleteAsync(last: a2, applied: [a2]);
    var a3 = await s.ReceiveAsync(s.Id(1), s.OriginA, 3);

    await s.CompleteAsync(last: a3, applied: [a3]);

    await Assert.That(await s.MarksAsync()).IsEqualTo($"t {s.OriginA} 8 {s.Id(9)} {s.Id(9)} {s.Id(5)}");
  }

  [Test]
  public async Task AnInstantCompletion_RecordsTheMarksTooAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(4), s.OriginA, 6);

    await s.ReportAsync(last: a1, applied: [a1]);

    await Assert.That(await s.MarksAsync()).IsEqualTo($"t {s.OriginA} 6 {s.Id(4)}  {s.Id(4)}");
  }

  /// <summary>
  /// A cursor made by another writer (here, directly) has no marks computed whole: a live completion does not make them
  /// complete, because it names only the events it applied. A rewind's completion (it names a replay frontier) recomputes
  /// them from the perspective's own events up to the frontier, an event of a type it does not read left out.
  /// </summary>
  [Test]
  public async Task ACursorFromAnotherWriter_StaysIncomplete_UntilARewindRecomputesItFromThePerspectivesEventsAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(2), s.OriginA, 4);
    _ = await s.ReceiveAsync(s.Id(9), s.OriginA, 7, OTHER_TYPE);
    var a3 = await s.ReceiveAsync(s.Id(5), s.OriginA, 0);
    await s.CursorAsync(a1);

    await s.CompleteAsync(last: a3, applied: [a3]);
    await Assert.That((await s.MarksAsync())[..1]).IsEqualTo("f").Because("a live completion names only what it applied");

    await s.CompleteAsync(last: a3, applied: [a3], replayedThrough: await s.CommitSequenceAsync(a3));

    await Assert.That(await s.MarksAsync()).IsEqualTo($"t {s.OriginA} 4 {s.Id(5)} {s.Id(5)} {s.Id(2)}")
      .Because("the rewind replayed every event the perspective reads; the unread type's position 7 and id 9 are not among them");
  }

  // ----- the straggler test on complete marks -----

  [Test]
  public async Task WithCompleteMarks_AnUnpositionedNewcomerBelowTheHighestAppliedId_DeclaresAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(3), s.OriginA, 5);
    var a2 = await s.ReceiveAsync(s.Id(1), s.OriginA, 6);
    await s.CompleteAsync(last: a2, applied: [a1, a2]);

    var late = await s.ReceiveAsync(s.Id(2), s.OriginA, 0);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)late));
  }

  [Test]
  public async Task WithCompleteMarks_AnUnpositionedNewcomerAboveEveryAppliedId_DoesNotDeclareAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(3), s.OriginA, 5);
    await s.CompleteAsync(last: a1, applied: [a1]);

    _ = await s.ReceiveAsync(s.Id(4), s.OriginA, 0);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null));
  }

  [Test]
  public async Task WithCompleteMarks_NoPositionsAtAll_TheIdsDecide_BelowTheHighestDeclaresAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(6), s.OriginA, 0);
    var a2 = await s.ReceiveAsync(s.Id(2), s.OriginA, 0);
    await s.CompleteAsync(last: a2, applied: [a1, a2]);

    var late = await s.ReceiveAsync(s.Id(4), s.OriginA, 0);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)late));
  }

  [Test]
  public async Task WithCompleteMarks_PositionsDisagreeingWithIds_PositionsWinAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(1), s.OriginA, 8);
    await s.CompleteAsync(last: a1, applied: [a1]);

    var late = await s.ReceiveAsync(s.Id(9), s.OriginA, 4);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)late))
      .Because("position 4 comes before the applied position 8, though its id sorts above");
  }

  [Test]
  public async Task WithCompleteMarks_ANewcomerAfterThePositions_DoesNotDeclare_WhateverTheIdsAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(9), s.OriginA, 4);
    await s.CompleteAsync(last: a1, applied: [a1]);

    _ = await s.ReceiveAsync(s.Id(1), s.OriginA, 8);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null));
  }

  /// <summary>
  /// A positioned newcomer after every applied position, below an applied unpositioned id: the replay places the
  /// unpositioned event before the first positioned one whose id sorts after its own, which is an applied one here, so the
  /// newcomer comes after it, and nothing is declared. The positioned-id mark is what tells this case apart.
  /// </summary>
  [Test]
  public async Task WithCompleteMarks_APositionedNewcomer_AfterAnUnpositionedEventTheReplayPlacesEarlier_DoesNotDeclareAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(8), s.OriginA, 2);
    var a2 = await s.ReceiveAsync(s.Id(6), s.OriginA, 0);
    await s.CompleteAsync(last: a2, applied: [a1, a2]);

    _ = await s.ReceiveAsync(s.Id(4), s.OriginA, 5);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because("the replay is 6 (before 8), 8, then the newcomer at position 5");
  }

  /// <summary>The same newcomer when the applied positioned id is lower than the unpositioned one: the replay places the
  /// unpositioned event after the newcomer, so it is a straggler though its position is after every applied one.</summary>
  [Test]
  public async Task WithCompleteMarks_APositionedNewcomer_BeforeAnUnpositionedEventTheReplayPlacesLater_DeclaresAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(1), s.OriginA, 2);
    var a2 = await s.ReceiveAsync(s.Id(6), s.OriginA, 0);
    await s.CompleteAsync(last: a2, applied: [a1, a2]);

    var late = await s.ReceiveAsync(s.Id(4), s.OriginA, 5);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)late))
      .Because("the replay is 1, the newcomer (4), then 6, which the cursor already applied");
  }

  [Test]
  public async Task WithCompleteMarks_AnotherOriginsHigherMarks_DoNotDeclareAsync() {
    await using var s = await _scenarioAsync();
    var b1 = await s.ReceiveAsync(s.Id(9), s.OriginB, 9);
    var a1 = await s.ReceiveAsync(s.Id(1), s.OriginA, 2);
    await s.CompleteAsync(last: a1, applied: [b1, a1]);

    _ = await s.ReceiveAsync(s.Id(5), s.OriginA, 0);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because("origin B's marks are not origin A's; the replay keeps the arrival order between origins");
  }

  /// <summary>
  /// The property: over seeded random streams (one or two origins, events with and without positions, any arrival order),
  /// every event delivered and applied in turn, then one more delivered. The replay is the oracle: the newcomer is a
  /// straggler exactly when the replay folds it before an applied event of its origin. The marks declare exactly then,
  /// never more and never less, and they declare exactly when 901's walk does
  /// wherever the cursor's fold is the replay's order (no earlier delivery was a straggler applied without its rewind):
  /// there the applied events are exactly those at or below the cursor, and the cursor's last event stands for its
  /// origin's last.
  /// </summary>
  [Test]
  public async Task TheMarks_DeclareExactlyWhenTheReplayNeedsIt_AndAs898sWalkDoesAsync() {
    var random = new Random(2788);
    int scenarios = 0, stragglers = 0, comparedWith898 = 0;
    for (var run = 0; run < 120; run++) {
      await using var s = await _scenarioAsync();
      var origins = random.Next(2) == 0 ? new[] { s.OriginA } : [s.OriginA, s.OriginB];
      var count = random.Next(2, 6);
      var tails = Enumerable.Range(1, 9).OrderBy(_ => random.Next()).Take(count).ToArray();
      var events = tails.Select((tail, i) => (Id: s.Id(tail), Origin: origins[random.Next(origins.Length)],
        Position: random.Next(3) == 0 ? 0L : (i + 1) * 10L)).OrderBy(_ => random.Next()).ToArray();
      var foldIsTheReplay = true;
      foreach (var (id, origin, position) in events[..^1]) {
        var stored = await s.ReceiveAsync(id, origin, position);
        // An earlier straggler applied here without its rewind leaves a fold that is not the replay's order, which 901's
        // shortcut (the cursor's last event stands for the origin's last in replay order) assumes.
        foldIsTheReplay &= (await s.FlagAsync()).Flag == 0;
        await s.CompleteAsync(last: stored, applied: [stored]);
      }
      await s.ClearFlagAsync();
      var newcomer = events[^1];
      var walk = await s.WalkWouldDeclareAsync(newcomer.Id, newcomer.Origin, newcomer.Position);
      _ = await s.ReceiveAsync(newcomer.Id, newcomer.Origin, newcomer.Position);

      var declared = (await s.FlagAsync()).Flag == REWIND_REQUIRED;
      var needed = _replayPutsItBeforeAnAppliedEvent(events, newcomer);
      var label = $"run {run}: {string.Join(", ", events.Select(e => $"{_idText(e.Id)[^1]}@{e.Position}/{(e.Origin == s.OriginA ? "A" : "B")}"))}";
      await Assert.That(declared).IsEqualTo(needed).Because($"the marks declare exactly when the replay folds the newcomer before an applied event ({label})");
      if (foldIsTheReplay) {
        await Assert.That(declared).IsEqualTo(walk).Because($"the marks decide as 901's walk does ({label})");
        comparedWith898++;
      }
      scenarios++;
      stragglers += needed ? 1 : 0;
    }
    await Assert.That(scenarios).IsEqualTo(120);
    await Assert.That(stragglers).IsGreaterThan(10).Because("a positive control: the mix produces stragglers");
    await Assert.That(stragglers).IsLessThan(scenarios).Because("and newcomers that are not");
    await Assert.That(comparedWith898).IsGreaterThan(scenarios / 2).Because("most scenarios fold in the replay's order");
  }

  private static string _idText(Guid id) => id.ToString("D");

  /// <summary>The oracle: the replay (ReplayEventOrder) over the stored events, the newcomer stored last.</summary>
  private static bool _replayPutsItBeforeAnAppliedEvent(
      (Guid Id, Guid Origin, long Position)[] events, (Guid Id, Guid Origin, long Position) newcomer) {
    var envelopes = events.Select((e, i) => new MessageEnvelope<IEvent> {
      MessageId = new MessageId(e.Id),
      Payload = new LateItemNotedEvent { StreamId = Guid.Empty, Text = "" },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      LocalStreamVersion = i + 1,
      SourceServiceId = e.Origin,
      SourceCommitSequence = e.Position,
    }).ToList();
    var order = ReplayEventOrder.Order(envelopes, StreamOrderRule.SequenceFirst).Select(e => e.MessageId.Value).ToList();
    var at = order.IndexOf(newcomer.Id);
    return events[..^1].Any(e => e.Origin == newcomer.Origin && order.IndexOf(e.Id) > at);
  }

  // ===== Helpers =====

  private async Task<Scenario> _scenarioAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @t, 'perspective', @p, 'test-svc', @t, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      cmd.Parameters.AddWithValue("t", EVENT_TYPE);
      cmd.Parameters.AddWithValue("p", PERSPECTIVE);
      await cmd.ExecuteNonQueryAsync();
    }
    return new Scenario(this, conn);
  }

  private sealed partial class Scenario(CursorOriginMarksSqlTests test, NpgsqlConnection conn) : IAsyncDisposable {
    public ValueTask DisposeAsync() => conn.DisposeAsync();

    private readonly string _prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    public Guid Stream { get; } = (Guid)TrackedGuid.New();
    public Guid OriginA { get; } = (Guid)TrackedGuid.New();
    public Guid OriginB { get; } = (Guid)TrackedGuid.New();

    /// <summary>A version 7 id of the scenario's millisecond, ordered by its last digit.</summary>
    public Guid Id(int tail) => Guid.Parse($"{_prefix}8000-{tail:D12}");

    /// <summary>One delivery through the real inbox chain, in its own claim (a zero position is none).</summary>
    public async Task<Guid> ReceiveAsync(Guid eventId, Guid origin, long position, string type = EVENT_TYPE) {
      var instance = (Guid)TrackedGuid.New();
      var inbox = $$"""
        [{"MessageId": "{{eventId}}", "HandlerName": "H", "MessageType": "{{type}}", "EnvelopeType": "MessageEnvelope",
          "Envelope": {"p": {"Probe": 1}, "h": []}, "Metadata": {}, "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true,
          "Flags": 0, "SourceServiceId": "{{origin}}", "SourceCommitSequence": {{position}}}]
        """;
      await _execAsync("SELECT * FROM store_inbox_messages(@p::jsonb, @i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("p", inbox), ("i", instance));
      await _execAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @e",
        ("i", instance), ("e", eventId));
      await _execAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
      await _execAsync("SELECT stamp_pending_commit_sequences()");
      return eventId;
    }

    public async Task CompleteAsync(Guid last, Guid[] applied, long? replayedThrough = null) {
      // The applied events' work rows are retired, as the worker's flush retires them, so the cursor can move past them.
      await _execAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE stream_id = @s AND event_id = ANY(@e)",
        ("s", Stream), ("e", applied));
      await using var context = test.CreateDbContext();
      await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json).CompletePerspectiveAsync(
        [_completion(last, applied, replayedThrough)], [], debugMode: false);
    }

    public async Task ReportAsync(Guid last, Guid[] applied) {
      await using var context = test.CreateDbContext();
      await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json).ReportPerspectiveCompletionAsync(
        _completion(last, applied, replayedThrough: null));
    }

    private PerspectiveCursorCompletion _completion(Guid last, Guid[] applied, long? replayedThrough) => new() {
      StreamId = Stream,
      PerspectiveName = PERSPECTIVE,
      LastEventId = last,
      ProcessedEventIds = applied,
      ReplayedThroughCommitSequence = replayedThrough,
      Status = PerspectiveProcessingStatus.Completed,
    };

    public Task CursorAsync(Guid last) => _execAsync(
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @l, 2)",
      ("s", Stream), ("p", PERSPECTIVE), ("l", last));

    public Task ClearFlagAsync() => _execAsync(
      "UPDATE wh_perspective_cursors SET status = 2 WHERE stream_id = @s AND perspective_name = @p", ("s", Stream), ("p", PERSPECTIVE));

    public async Task<long> CommitSequenceAsync(Guid eventId) =>
      (long)(await _scalarAsync("SELECT commit_sequence FROM wh_event_store WHERE event_id = @e", ("e", eventId)))!;

    /// <summary>"complete origin position id unpositioned-id positioned-id" of the fixed columns; f when not complete.</summary>
    public async Task<string> MarksAsync() => (string)(await _scalarAsync("""
      SELECT format('%s %s %s %s %s %s', CASE WHEN marks_complete THEN 't' ELSE 'f' END, mark_origin, mark_position, mark_id,
                    mark_unpositioned_id, mark_positioned_id)
      FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p
      """, ("s", Stream), ("p", PERSPECTIVE)))!;

    /// <summary>"position id unpositioned-id positioned-id" of an origin in the overflow map.</summary>
    public async Task<string> OtherOriginAsync(Guid origin) => (string)(await _scalarAsync("""
      SELECT format('%s %s %s %s', m->>'p', m->>'i', m->>'u', m->>'q')
      FROM wh_perspective_cursors, LATERAL (SELECT mark_other_origins->(@o::text) AS m) x
      WHERE stream_id = @s AND perspective_name = @p
      """, ("s", Stream), ("p", PERSPECTIVE), ("o", origin)))!;

    public async Task<(int Flag, Guid? Trigger)> FlagAsync() {
      await using var cmd = new NpgsqlCommand(
        "SELECT status & 32, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p", conn);
      cmd.Parameters.AddWithValue("s", Stream);
      cmd.Parameters.AddWithValue("p", PERSPECTIVE);
      await using var r = await cmd.ExecuteReaderAsync();
      // Before the pair's first completion there is no cursor, and nothing to flag.
      if (!await r.ReadAsync()) {
        return (0, null);
      }
      Guid? trigger = await r.IsDBNullAsync(1) ? null : r.GetGuid(1);
      return (r.GetInt32(0), trigger);
    }

    /// <summary>901's walk for a newcomer, as a query over the same rows: any event of its origin at or below the cursor
    /// that comes after it (a later position when both have one, else a higher id); positions alone when both the newcomer
    /// and the cursor's last event of the origin have one (853).</summary>
    public async Task<bool> WalkWouldDeclareAsync(Guid id, Guid origin, long position) => (bool)(await _scalarAsync("""
      WITH c AS (SELECT ce.version AS through FROM wh_perspective_cursors pc JOIN wh_event_store ce ON ce.event_id = pc.last_event_id
                 WHERE pc.stream_id = @s AND pc.perspective_name = @p),
      a AS (SELECT x.event_id, x.origin_commit_sequence FROM wh_event_store x, c
            WHERE x.stream_id = @s AND x.origin_service_id = @o AND x.version <= c.through ORDER BY x.version DESC LIMIT 1)
      SELECT COALESCE((SELECT CASE WHEN @pos > 0 AND a.origin_commit_sequence IS NOT NULL THEN @pos < a.origin_commit_sequence
                ELSE EXISTS (SELECT 1 FROM wh_event_store o, c WHERE o.stream_id = @s AND o.origin_service_id = @o AND o.version <= c.through
                  AND CASE WHEN @pos > 0 AND o.origin_commit_sequence IS NOT NULL THEN o.origin_commit_sequence > @pos ELSE o.event_id > @id END)
              END FROM a), FALSE)
      """, ("s", Stream), ("p", PERSPECTIVE), ("o", origin), ("pos", position), ("id", id)))!;

    private async Task<object?> _scalarAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        cmd.Parameters.AddWithValue(name, value);
      }
      return await cmd.ExecuteScalarAsync();
    }

    private async Task _execAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        cmd.Parameters.AddWithValue(name, value);
      }
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) { /* drain */ }
    }
  }
}
