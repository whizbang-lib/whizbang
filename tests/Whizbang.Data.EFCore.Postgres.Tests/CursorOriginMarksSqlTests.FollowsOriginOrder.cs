// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2933: a stream's order is its events' origin positions (#2801), so an event stored below the cursor is not a straggler
/// when its origin placed it after everything the cursor applied. The rule (_wh_follows_origin_marks, migration 1052) reads
/// the cursor's origin marks: the event follows every applied event of its origin. It counts only when the cursor's event
/// is of that origin too; a replay keeps a local event, and another origin's, where it was stored, so a row stored below
/// one of those stays before it. The immediate completion, the batched completion's gate and the drain fetch all judge by
/// it.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
public partial class CursorOriginMarksSqlTests {
  // ----- the rule itself -----

  /// <summary>
  /// The rule against the replay (ReplayEventOrder over every stored event) for every event of a random stream. It is sound:
  /// it never says an event follows when the replay puts it before an applied event of its origin (that event would be
  /// applied out of order with no rewind), and an applied event never follows. It is nearly exact for a positioned event;
  /// an unpositioned one is placed by positioned events the marks do not hold, so it is judged to follow only where the
  /// marks prove it, and a rewind decides the rest as before. The stream mixes positioned, versioned and bare events of two
  /// origins, stored in a random order; a random subset is applied by one completion, which makes the cursor and its
  /// complete marks.
  /// </summary>
  [Test]
  public async Task TheFollowsRule_AgreesWithTheReplay_ForEveryPendingEventOfTheCursorsOriginAsync() {
    var rng = new Random(2933);
    var (judged, followed, applied, conservative, positionedFollowed, positionedConservative) = (0, 0, 0, 0, 0, 0);
    var unsound = new List<string>();
    for (var run = 0; run < 200; run++) {
      await using var s = await _scenarioAsync();
      var count = rng.Next(3, 7);
      // Each origin's order is its events' rank; a position, a version or neither is drawn per event, each agreeing with
      // the rank as an origin's own stamps do. Ids are drawn at random: they decide only where neither side has a stamp.
      var tails = Enumerable.Range(1, 9).OrderBy(_ => rng.Next()).Take(count).ToArray();
      var events = Enumerable.Range(0, count).Select(i => {
        var origin = rng.Next(4) == 0 ? s.OriginB : s.OriginA;
        var rank = i + 1;
        var kind = rng.Next(4);   // 0 a position, 1 a version, 2 neither, 3 both
        return (Id: s.Id(tails[i]), Origin: origin, Position: kind is 0 or 3 ? rank * 10L : 0L, Version: kind is 1 or 3 ? (long?)rank : null);
      }).ToArray();
      foreach (var e in events.OrderBy(_ => rng.Next())) {
        _ = await s.ReceiveAsync(e.Id, e.Origin, e.Position, e.Version);
      }
      var appliedEvents = events.Where(_ => rng.Next(2) == 0).ToArray();
      if (appliedEvents.Length == 0) {
        appliedEvents = [events[rng.Next(count)]];
      }
      await s.ReportAsync(last: appliedEvents[^1].Id, applied: [.. appliedEvents.Select(e => e.Id)]);

      var order = await s.ReplayOrderAsync();
      foreach (var e in events) {
        var isApplied = appliedEvents.Any(a => a.Id == e.Id);
        var expected = !isApplied && appliedEvents.Where(a => a.Origin == e.Origin).All(a => order.IndexOf(a.Id) < order.IndexOf(e.Id));
        var label = $"run {run}: {string.Join(", ", events.Select(x => $"{_idText(x.Id)[^1]}@{x.Position}/v{x.Version}/{(x.Origin == s.OriginA ? "A" : "B")}{(appliedEvents.Any(a => a.Id == x.Id) ? "*" : "")}"))}; judged {_idText(e.Id)[^1]}";
        var follows = await s.FollowsAsync(e.Id);
        if (follows && !expected) {
          unsound.Add(label);
        } else if (!follows && expected) {
          conservative++;
          positionedConservative += e.Position > 0 ? 1 : 0;
        }
        positionedFollowed += expected && e.Position > 0 ? 1 : 0;
        judged++;
        followed += expected ? 1 : 0;
        applied += isApplied ? 1 : 0;
      }
    }
    Console.WriteLine($"FOLLOWS-FUZZ judged={judged} applied={applied} followed={followed} conservative={conservative} "
      + $"positioned followed={positionedFollowed} positioned conservative={positionedConservative} unsound={unsound.Count}");
    await Assert.That(unsound).IsEmpty()
      .Because($"the rule never says an event follows when the replay puts it before an applied event of its origin: {string.Join(" | ", unsound.Take(5))}");
    await Assert.That(positionedConservative).IsLessThanOrEqualTo(positionedFollowed / 10)
      .Because($"and it says so for nearly every positioned event that does follow ({positionedConservative} judged not to of "
        + $"{positionedFollowed}); an unpositioned one is placed by positioned events the marks do not hold, so it is judged "
        + "to follow only where nothing applied of its origin carries a position or a version");
    await Assert.That(followed).IsGreaterThan(20).Because("a positive control: the mix produces events that follow");
    await Assert.That(judged - followed - applied).IsGreaterThan(20).Because("and pending events that do not");
  }

  [Test]
  public async Task TheFollowsRule_IsFalse_ForALocalEvent_AndForAnAppliedEventAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    await s.ReportAsync(last: a1, applied: [a1]);

    await Assert.That(await s.FollowsAsync(a1)).IsFalse().Because("an applied event is not after itself");
    await Assert.That(await s.FollowsAsync(s.Id(9), origin: null)).IsFalse()
      .Because("a local event has no origin order; a replay keeps it where it was stored");
    await Assert.That(await s.FollowsAsync(s.Id(9), origin: s.OriginA, position: 20)).IsTrue()
      .Because("a positive control: a later position of the same origin follows");
  }

  // ----- the immediate completion -----

  [Test]
  public async Task AnInstantCompletion_APendingRowBelowTheCursorThatFollowsItInItsOriginsOrder_IsNoStragglerAsync() {
    await using var s = await _scenarioAsync();
    var created = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    var second = await s.ReceiveAsync(s.Id(3), s.OriginA, 30);   // stored before the first
    var first = await s.ReceiveAsync(s.Id(2), s.OriginA, 20);

    await s.ReportAsync(last: first, applied: [created, first]);

    await Assert.That(await s.CursorEventAsync()).IsEqualTo(first);
    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because($"{second} is below the cursor by version, but after it by origin position: applying it live is in order");
  }

  [Test]
  public async Task AnInstantCompletion_APendingRowBeforeAnAppliedEventOfItsOrigin_IsAStragglerAsync() {
    await using var s = await _scenarioAsync();
    var created = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    var first = await s.ReceiveAsync(s.Id(2), s.OriginA, 20);
    var second = await s.ReceiveAsync(s.Id(3), s.OriginA, 30);

    await s.ReportAsync(last: second, applied: [created, second]);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)first))
      .Because("the first note is before the applied second note by origin position too: a real straggler");
  }

  [Test]
  public async Task AnInstantCompletion_APendingRowBelowACursorOnAnotherOrigin_IsAStragglerAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    var a2 = await s.ReceiveAsync(s.Id(2), s.OriginA, 20);
    var b1 = await s.ReceiveAsync(s.Id(3), s.OriginB, 10);

    await s.ReportAsync(last: b1, applied: [a1, b1]);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)a2))
      .Because("a2 follows every applied event of origin A, but a replay keeps origin B's event where it was stored, after a2");
  }

  // ----- the batched completion's gate -----

  [Test]
  public async Task ABatchedCompletion_APendingRowThatFollowsTheReportedEventInItsOriginsOrder_DoesNotHoldTheCursorAsync() {
    await using var s = await _scenarioAsync();
    var created = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    var second = await s.ReceiveAsync(s.Id(3), s.OriginA, 30);   // stored before the first and still pending
    var first = await s.ReceiveAsync(s.Id(2), s.OriginA, 20);

    await s.CompleteAsync(last: first, applied: [created, first]);

    await Assert.That(await s.CursorEventAsync()).IsEqualTo(first)
      .Because("the pending second note follows the first by origin position, so it is no gap before it");
    await Assert.That((await s.FetchAsync())[second]).IsEqualTo((long?)await s.CommitSequenceAsync(first))
      .Because("the batched write records the cursor's event as the fetch reads it");
  }

  [Test]
  public async Task ABatchedCompletion_APendingRowBeforeAnAppliedEventOfItsOrigin_HoldsTheCursorBeforeItAsync() {
    await using var s = await _scenarioAsync();
    var created = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    _ = await s.ReceiveAsync(s.Id(2), s.OriginA, 20);   // the first note, still pending
    var second = await s.ReceiveAsync(s.Id(3), s.OriginA, 30);

    await s.CompleteAsync(last: second, applied: [created, second]);

    await Assert.That(await s.CursorEventAsync()).IsEqualTo(created)
      .Because("the pending first note is before the second by origin position: the cursor stays before it");
  }

  [Test]
  public async Task ABatchedCompletion_APendingRowBelowAnEventOfAnotherOrigin_HoldsTheCursorBeforeItAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    _ = await s.ReceiveAsync(s.Id(2), s.OriginA, 20);
    var b1 = await s.ReceiveAsync(s.Id(3), s.OriginB, 10);

    await s.CompleteAsync(last: b1, applied: [a1, b1]);

    await Assert.That(await s.CursorEventAsync()).IsEqualTo(a1)
      .Because("a replay keeps origin B's event after a2, where it was stored");
  }

  // ----- the drain fetch -----

  /// <summary>
  /// The fetch names the cursor's commit sequence on a row below it that follows it in its origin's order, the one case
  /// the worker skips; null for a row that does not follow (a real straggler), a row above the cursor, a row below a cursor
  /// on another origin's event, and any row while the cursor's marks are not complete.
  /// </summary>
  [Test]
  public async Task TheDrainFetch_NamesTheCursorsSequence_ForARowBelowItThatFollowsItInItsOriginsOrder_AndNoneOtherwiseAsync() {
    await using var s = await _scenarioAsync();
    var created = await s.ReceiveAsync(s.Id(1), s.OriginA, 10);
    var fourth = await s.ReceiveAsync(s.Id(4), s.OriginA, 40);   // follows the cursor below it
    var second = await s.ReceiveAsync(s.Id(2), s.OriginA, 20);   // before the cursor: a real straggler
    var third = await s.ReceiveAsync(s.Id(3), s.OriginA, 30);
    await s.ReportAsync(last: third, applied: [created, third]);
    var fifth = await s.ReceiveAsync(s.Id(5), s.OriginA, 50);    // above the cursor

    var rows = await s.FetchAsync();

    var cursorSequence = await s.CommitSequenceAsync(third);
    await Assert.That(rows[fourth]).IsEqualTo((long?)cursorSequence).Because("below the cursor, after it in its origin's order");
    await Assert.That(rows[second]).IsNull().Because("before the cursor in its origin's order: a straggler, judged as before");
    await Assert.That(rows[fifth]).IsNull().Because("above the cursor by commit sequence: nothing to judge");

    await using var other = await _scenarioAsync();
    var a1 = await other.ReceiveAsync(other.Id(1), other.OriginA, 10);
    var a2 = await other.ReceiveAsync(other.Id(2), other.OriginA, 20);
    var b1 = await other.ReceiveAsync(other.Id(3), other.OriginB, 10);
    await other.ReportAsync(last: b1, applied: [a1, b1]);
    await Assert.That((await other.FetchAsync())[a2]).IsNull().Because("the cursor's event is another origin's");

    await using var incomplete = await _scenarioAsync();
    _ = await incomplete.ReceiveAsync(incomplete.Id(1), incomplete.OriginA, 10);
    var i3 = await incomplete.ReceiveAsync(incomplete.Id(3), incomplete.OriginA, 30);
    var i2 = await incomplete.ReceiveAsync(incomplete.Id(2), incomplete.OriginA, 20);
    await incomplete.CursorAsync(i2);   // another writer's cursor: no marks computed whole
    await Assert.That((await incomplete.FetchAsync())[i3]).IsNull().Because("marks that are not complete decide nothing");
  }

  private sealed partial class Scenario {
    /// <summary>One delivery through the real inbox chain, with the origin's stream version (null for none).</summary>
    public async Task<Guid> ReceiveAsync(Guid eventId, Guid origin, long position, long? version) {
      var instance = (Guid)TrackedGuid.New();
      var inbox = $$"""
        [{"MessageId": "{{eventId}}", "HandlerName": "H", "MessageType": "{{EVENT_TYPE}}", "EnvelopeType": "MessageEnvelope",
          "Envelope": {"p": {"Probe": 1}, "h": []}, "Metadata": {}, "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true,
          "Flags": 0, "SourceServiceId": "{{origin}}", "SourceCommitSequence": {{position}}, "SourceStreamVersion": {{version ?? 0}}}]
        """;
      await _execAsync("SELECT * FROM store_inbox_messages(@p::jsonb, @i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("p", inbox), ("i", instance));
      await _execAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @e",
        ("i", instance), ("e", eventId));
      await _execAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
      await _execAsync("SELECT stamp_pending_commit_sequences()");
      return eventId;
    }

    /// <summary>The rule for a stored event against the cursor's marks.</summary>
    public async Task<bool> FollowsAsync(Guid eventId) => (bool)(await _scalarAsync("""
      SELECT _wh_follows_origin_marks(e.origin_service_id, e.origin_commit_sequence, e.origin_stream_version, e.event_id,
               c.mark_origin, c.mark_position, c.mark_id, c.mark_unpositioned_id, c.mark_positioned_id, c.mark_other_origins)
      FROM wh_event_store e, wh_perspective_cursors c
      WHERE e.event_id = @e AND c.stream_id = @s AND c.perspective_name = @p
      """, ("e", eventId), ("s", Stream), ("p", PERSPECTIVE)))!;

    /// <summary>The rule for an event that is not stored: its origin (null for a local one) and position given.</summary>
    public async Task<bool> FollowsAsync(Guid eventId, Guid? origin, long position = 0) => (bool)(await _scalarAsync("""
      SELECT _wh_follows_origin_marks(@o, NULLIF(@pos, 0), NULL, @e,
               c.mark_origin, c.mark_position, c.mark_id, c.mark_unpositioned_id, c.mark_positioned_id, c.mark_other_origins)
      FROM wh_perspective_cursors c
      WHERE c.stream_id = @s AND c.perspective_name = @p
      """, ("e", eventId), ("o", (object?)origin ?? DBNull.Value), ("pos", position), ("s", Stream), ("p", PERSPECTIVE)))!;

    public async Task<Guid> CursorEventAsync() => (Guid)(await _scalarAsync(
      "SELECT last_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p", ("s", Stream), ("p", PERSPECTIVE)))!;

    /// <summary>The stream's events in the order a replay folds them (ReplayEventOrder), from their stored columns.</summary>
    public Task<List<Guid>> ReplayOrderAsync() => ReplayOrderAsync(StreamOrderRule.SequenceFirst);

    /// <summary>The stream's events in the order a replay folds them by <paramref name="rule"/> (#2994).</summary>
    public async Task<List<Guid>> ReplayOrderAsync(StreamOrderRule rule) {
      await using var cmd = new NpgsqlCommand("""
        SELECT event_id, version, origin_service_id, COALESCE(origin_commit_sequence, 0), origin_stream_version
        FROM wh_event_store WHERE stream_id = @s
        """, conn);
      cmd.Parameters.AddWithValue("s", Stream);
      var envelopes = new List<MessageEnvelope<IEvent>>();
      await using (var r = await cmd.ExecuteReaderAsync()) {
        while (await r.ReadAsync()) {
          envelopes.Add(new MessageEnvelope<IEvent> {
            MessageId = new MessageId(r.GetGuid(0)),
            Payload = new LateItemNotedEvent { StreamId = Stream, Text = "" },
            Hops = [],
            DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
            LocalStreamVersion = r.GetInt64(1),
            SourceServiceId = r.GetGuid(2),
            SourceCommitSequence = r.GetInt64(3),
            SourceStreamVersion = await r.IsDBNullAsync(4) ? null : r.GetInt64(4),
          });
        }
      }
      return [.. ReplayEventOrder.Order(envelopes, rule).Select(e => e.MessageId.Value)];
    }

    /// <summary>Each fetched row's verdict, by event: the stream's work released and fetched by a new instance.</summary>
    public async Task<Dictionary<Guid, long?>> FetchAsync() {
      await _execAsync("UPDATE wh_perspective_events SET instance_id = NULL, lease_expiry = NULL WHERE stream_id = @s", ("s", Stream));
      await _execAsync("DELETE FROM wh_active_streams WHERE stream_id = @s", ("s", Stream));
      await using var context = test.CreateDbContext();
      var rows = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json)
        .GetStreamEventsAsync((Guid)TrackedGuid.New(), [Stream]);
      return rows.Where(r => r.PerspectiveName == PERSPECTIVE).ToDictionary(r => r.EventId, r => r.FollowsCursorAt);
    }
  }
}
