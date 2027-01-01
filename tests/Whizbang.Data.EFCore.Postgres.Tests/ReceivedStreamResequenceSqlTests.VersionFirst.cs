// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2994: the received-stream re-sequence finds and stores a stream by the stream order rule in force. Under rule 2 a
/// stream whose creating event was stamped after its update is stored with the creating event first and its perspectives
/// are rewound; a plan made by another rule than the one in force is not applied, so a fleet that mixes two releases
/// stores one order; and a declaring run stops at its cap on rewinds and resumes there.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1203_TheResequenceStoresAStreamByTheRuleInForce.sql</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  private sealed record Versioned(Guid Id, int Version, long? Sequence, long? OriginVersion);

  [Test]
  public async Task Resequence_ACreatingEventStampedAfterItsUpdate_IsLeftByRuleOne_AndStoredFirstWithItsPerspectivesRewoundByRuleTwoAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (created, update, _) = _threeIds();
    // The reported shape: the update at origin version 49 stored first, the creating event at version 1 after it.
    await _seedVersionedAsync(conn, stream, _originA,
      new Versioned(update, 47, 298_355, 49), new Versioned(created, 98, 306_060, 1));
    await _cursorAsync(conn, stream, P1, created);

    var byRuleOne = await _resequencer().ResequenceAsync(_request());
    var orderAfterRuleOne = await _orderAsync(conn, stream);
    await _ruleTwoAsync(conn);
    var byRuleTwo = await _resequencer().ResequenceAsync(_request());

    await Assert.That(byRuleOne.Resequenced).IsEmpty().Because("rule 1 confirms the stored order: the update's commit sequence is the lower");
    await Assert.That(orderAfterRuleOne).IsEquivalentTo([update, created], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(byRuleTwo.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([stream]);
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([created, update], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the creating event, origin version 1, is stored before the update at version 49");
    await Assert.That(await _versionsAsync(conn, stream)).IsEquivalentTo([47, 98], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the versions are permuted, never added or removed");
    await Assert.That(await _cursorStatusAsync(conn, stream, P1) & REWIND_REQUIRED).IsEqualTo(REWIND_REQUIRED);
    await Assert.That(byRuleTwo.Rewinds).IsEqualTo(1);
  }

  /// <summary>
  /// The window against the planner under rule 2, over every stored arrangement of an origin's events. Where every event
  /// of the origin is versioned, or none is, it marks exactly the streams the planner moves: a stream in version order is
  /// no candidate whatever its commit sequences say. Where the origin mixes the two it marks at least them.
  /// </summary>
  [Test]
  public async Task Window_UnderRuleTwo_MarksEveryStreamThePlannerWouldMove_AndNoPureStreamInOrderAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    // Sequences unrelated to the versions (retroactive stamps), and one event published before its stamp.
    (long? Sequence, long? OriginVersion)[][] templates = [
      [(30, 1), (10, 2), (20, 3), (null, 4)],
      // No version: rule 1's order among the origin's events.
      [(10, null), (20, null), (30, null), (null, null)],
      [(30, 1), (10, null), (20, 2), (40, null)],
      [(30, 1), (10, null), (null, 2), (40, 3)],
    ];
    var expected = new Dictionary<Guid, (bool Moved, bool Pure)>();
    foreach (var template in templates) {
      var pure = template.All(t => t.OriginVersion is not null) || template.All(t => t.OriginVersion is null);
      foreach (var versions in _permutations([1, 2, 3, 4])) {
        var stream = _newId();
        var fresh = _ids(4);
        var seeds = template.Select((t, i) => new Versioned(fresh[i], versions[i], t.Sequence, t.OriginVersion)).ToArray();
        await _seedVersionedAsync(conn, stream, _originA, seeds);
        var planned = ReplayOrderMoves.Of(
          [.. seeds.Select(s => new StoredStreamEvent(s.Id, s.Version, _originA, s.Sequence ?? 0) { OriginStreamVersion = s.OriginVersion })],
          StreamOrderRule.VersionFirst);
        expected[stream] = (planned.Count > 0, pure);
      }
    }

    var marked = new Dictionary<Guid, bool>();
    await using (var window = new NpgsqlCommand("SELECT stream_id, out_of_order FROM wh_received_stream_order_window($1, 1000)", conn)) {
      window.Parameters.AddWithValue(Guid.Empty);
      await using var reader = await window.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        marked[reader.GetGuid(0)] = reader.GetBoolean(1);
      }
    }

    await Assert.That(marked.Count).IsEqualTo(96);
    await Assert.That(expected.Count(e => e.Value.Moved)).IsGreaterThan(40).Because("a check over no out-of-order stream proves nothing");
    await Assert.That(expected.Where(e => e.Value.Moved && !marked[e.Key]).Select(e => e.Key)).IsEmpty()
      .Because("a stream the planner would move and the window missed would never be read");
    await Assert.That(expected.Where(e => e.Value.Pure && !e.Value.Moved && marked[e.Key]).Select(e => e.Key)).IsEmpty()
      .Because("a stream whose origin's events are all versioned, or all not, and already in order is no candidate");
    await Assert.That(expected.Count(e => e.Value.Pure && !e.Value.Moved)).IsGreaterThan(1).Because("a positive control");
    await Assert.That(expected.Where(e => !e.Value.Moved && marked[e.Key]).Select(e => e.Key)).IsEmpty()
      .Because("#3132: the window asks the order the planner uses, so no stream in order is marked, mixed or pure");
  }

  /// <summary>
  /// A mixed-version pair stores one order. An instance of an earlier release plans by rule 1 and names no rule when it
  /// applies; this release plans by the rule in force and names it. While rule 1 is in force both store what rule 1
  /// plans; once rule 2 is, the earlier release's plan is not applied, so it cannot store the stream back.
  /// </summary>
  [Test]
  public async Task Apply_APlanMadeByAnotherRuleThanTheOneInForce_ChangesNothing_SoAMixedFleetStoresOneOrderAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (created, update, _) = _threeIds();
    await _seedVersionedAsync(conn, stream, _originA, new Versioned(update, 1, 298_355, 49), new Versioned(created, 2, 306_060, 1));
    StoredStreamEvent[] stored = [
      new(update, 1, _originA, 298_355) { OriginStreamVersion = 49 },
      new(created, 2, _originA, 306_060) { OriginStreamVersion = 1 }];

    // Rule 1 in force: the earlier release and this release plan the same (nothing to move), and a plan this release
    // would make by rule 2 is refused.
    var thisReleaseUnderRuleOne = await _resequencer().ResequenceAsync(_request());
    var earlierReleasePlanUnderRuleOne = ReplayOrderMoves.Of(stored, StreamOrderRule.SequenceFirst);
    var ahead = await _applyByRuleAsync(conn, stream, [created, update], [2, 1], [1, 2], rule: 2);
    var orderUnderRuleOne = await _orderAsync(conn, stream);

    // Rule 2 in force: this release stores the stream in version order.
    await _ruleTwoAsync(conn);
    var thisReleaseUnderRuleTwo = await _resequencer().ResequenceAsync(_request());
    var orderUnderRuleTwo = await _orderAsync(conn, stream);
    // The earlier release, started late, reads the stream as now stored, plans by rule 1 and applies as it always did.
    StoredStreamEvent[] nowStored = [
      new(created, 1, _originA, 306_060) { OriginStreamVersion = 1 },
      new(update, 2, _originA, 298_355) { OriginStreamVersion = 49 }];
    var earlierPlan = ReplayOrderMoves.Of(nowStored, StreamOrderRule.SequenceFirst);
    string behind;
    await using (var tx = await conn.BeginTransactionAsync()) {
      behind = await _applyAsync(conn, tx, stream, [.. earlierPlan.Select(m => m.EventId)],
        [.. earlierPlan.Select(m => (int)m.FromVersion)], [.. earlierPlan.Select(m => (int)m.ToVersion)]);
      await tx.CommitAsync();
    }

    await Assert.That(thisReleaseUnderRuleOne.Resequenced).IsEmpty();
    await Assert.That(earlierReleasePlanUnderRuleOne).IsEmpty().Because("both releases plan by rule 1 while it is in force");
    await Assert.That(ahead).IsEqualTo("rule_changed").Because("a plan by rule 2 is not applied before rule 2 is in force");
    await Assert.That(orderUnderRuleOne).IsEquivalentTo([update, created], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(thisReleaseUnderRuleTwo.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([stream]);
    await Assert.That(orderUnderRuleTwo).IsEquivalentTo([created, update], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(earlierPlan.Count).IsEqualTo(2).Because("precondition: by rule 1 the earlier release would move the stream back");
    await Assert.That(behind).IsEqualTo("rule_changed").Because("a call that names no rule planned by rule 1, which is no longer in force");
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([created, update], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stream stays in the order rule 2 stored it in");
  }

  [Test]
  public async Task Apply_AnEarlierReleasesCall_WhichNamesNoRule_IsAppliedOnlyWhileRuleOneIsInForceAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, _) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA, 2), new Seed(a, 2, _originA, 1));

    string applied;
    await using (var tx = await conn.BeginTransactionAsync()) {
      applied = await _applyAsync(conn, tx, stream, [a, b], [2, 1], [1, 2]);
      await tx.CommitAsync();
    }

    await Assert.That(applied).IsEqualTo("resequenced").Because("under rule 1 an earlier release's call is applied as it always was");
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([a, b], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task Resequence_ADeclaringRun_StopsAtItsCapOnRewinds_AndResumesThereAsync() {
    await using var conn = await _openAsync();
    var streams = _ids(3);
    var ids = _ids(6);
    for (var i = 0; i < 3; i++) {
      await _seedAsync(conn, streams[i], new Seed(ids[(2 * i) + 1], 1, _originA), new Seed(ids[2 * i], 2, _originA));
      await _cursorAsync(conn, streams[i], P1, ids[2 * i]);
      await _cursorAsync(conn, streams[i], P2, ids[2 * i]);
    }

    var none = await _resequencer().ResequenceAsync(_request() with { MaxRewinds = 0 });
    var first = await _resequencer().ResequenceAsync(_request() with { MaxRewinds = 3 });
    var second = await _resequencer().ResequenceAsync(_request() with { MaxRewinds = 1, StartAfterStreamId = first.ResumeAfterStreamId });
    var third = await _resequencer().ResequenceAsync(_request() with { MaxRewinds = 4, StartAfterStreamId = second.ResumeAfterStreamId });

    await Assert.That(none.Resequenced).IsEmpty().Because("a cap of zero declares none, and the walk waits");
    await Assert.That(none.RewindCapReached).IsTrue();
    await Assert.That(none.ResumeAfterStreamId).IsEqualTo(Guid.Empty).Because("it resumes at the first stream");
    await Assert.That(first.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([streams[0]])
      .Because("each stream rewinds two perspectives: the second would pass a cap of three");
    await Assert.That(first.Rewinds).IsEqualTo(2);
    await Assert.That(first.RewindCapReached).IsTrue();
    await Assert.That(first.ResumeAfterStreamId).IsEqualTo(streams[0]);
    await Assert.That(first.Format()).Contains("at the cap on rewinds a pass");
    await Assert.That(second.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([streams[1]])
      .Because("the first stream of a run is taken whole, though it rewinds more than the cap of one");
    await Assert.That(second.RewindCapReached).IsTrue();
    await Assert.That(third.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([streams[2]]);
    await Assert.That(third.RewindCapReached).IsFalse();
    await Assert.That(third.ResumeAfterStreamId).IsNull().Because("the whole store was walked");
    await Assert.That(third.Format()).DoesNotContain("at the cap on rewinds a pass");
  }

  [Test]
  public async Task Resequence_TheCapCountsWhatEarlierBatchesOfTheRunDeclared_AndResumesAtTheStreamThatWouldPassItAsync() {
    await using var conn = await _openAsync();
    var streams = _ids(3);
    var ids = _ids(6);
    for (var i = 0; i < 3; i++) {
      await _seedAsync(conn, streams[i], new Seed(ids[(2 * i) + 1], 1, _originA), new Seed(ids[2 * i], 2, _originA));
      await _cursorAsync(conn, streams[i], P1, ids[2 * i]);
      await _cursorAsync(conn, streams[i], P2, ids[2 * i]);
    }

    // One stream a batch: the second batch starts with nothing done of its own, and the run has declared two rewinds.
    var capped = await _resequencer().ResequenceAsync(_request() with { BatchSize = 1, MaxRewinds = 3 });
    var rest = await _resequencer().ResequenceAsync(
      _request() with { BatchSize = 1, MaxRewinds = 4, StartAfterStreamId = capped.ResumeAfterStreamId });

    await Assert.That(capped.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([streams[0]])
      .Because("only the first stream of a run is taken whatever the cap, not the first of each batch");
    await Assert.That(capped.Rewinds).IsEqualTo(2);
    await Assert.That(capped.RewindCapReached).IsTrue();
    await Assert.That(capped.ResumeAfterStreamId).IsEqualTo(streams[0]).Because("the next run starts at the stream that would have passed the cap");
    await Assert.That(rest.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([streams[1], streams[2]], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(rest.RewindCapReached).IsFalse();
  }

  [Test]
  public async Task DryRun_CountsTheRewindsItWouldDeclare_WhateverTheCap_AndChangesNothingAsync() {
    await using var conn = await _openAsync();
    var streams = _ids(2);
    var ids = _ids(4);
    for (var i = 0; i < 2; i++) {
      await _seedAsync(conn, streams[i], new Seed(ids[(2 * i) + 1], 1, _originA), new Seed(ids[2 * i], 2, _originA));
      await _cursorAsync(conn, streams[i], P1, ids[2 * i]);
    }

    var report = await _resequencer().ResequenceAsync(_request() with { DryRun = true, MaxRewinds = 1 });

    await Assert.That(report.Resequenced.Count).IsEqualTo(2).Because("a dry run reads no cap: it counts everything it would declare");
    await Assert.That(report.Rewinds).IsEqualTo(2);
    await Assert.That(report.RewindCapReached).IsFalse();
    await Assert.That(await _orderAsync(conn, streams[0])).IsEquivalentTo([ids[1], ids[0]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("and changes nothing");
    await Assert.That(await _cursorStatusAsync(conn, streams[0], P1) & REWIND_REQUIRED).IsEqualTo(0);
  }

  [Test]
  public async Task ARunOverACandidateThePlannerLeaves_DryOrCapped_ReportsNothingAsync() {
    // A stream whose ids run against its versions; its sequences are in order, so the planner moves nothing (and since
    // #3132 the window does not mark it), and neither a dry run nor a capped run has anything to count.
    await using var conn = await _openAsync();
    var stream = _newId();
    var (low, high, _) = _threeIds();
    await _seedAsync(conn, stream, new Seed(high, 1, _originA, 1), new Seed(low, 2, _originA, 2));
    await _cursorAsync(conn, stream, P1, low);

    var dry = await _resequencer().ResequenceAsync(_request() with { DryRun = true });
    var capped = await _resequencer().ResequenceAsync(_request() with { MaxRewinds = 5 });

    await Assert.That(dry.Resequenced).IsEmpty();
    await Assert.That(dry.Rewinds).IsEqualTo(0);
    await Assert.That(capped.Resequenced).IsEmpty();
    await Assert.That(capped.RewindCapReached).IsFalse();
    await Assert.That(await _cursorStatusAsync(conn, stream, P1) & REWIND_REQUIRED).IsEqualTo(0);
  }

  /// <summary>
  /// #3250: the shape of the streams a deployment held. One origin, every event positioned with no ties, some events
  /// versioned and some not, the versioned events' commit sequences out of order when read by version. Under rule 2 the
  /// re-sequence stores it once, and then the window no longer marks it and a second pass moves nothing.
  /// </summary>
  [Test]
  public async Task Resequence_UnderRuleTwo_AMixedStreamWhoseVersionedEventsAreOutOfCommitOrder_IsStoredOnce_AndNotMarkedAgainAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var stream = _newId();
    (long Sequence, long? OriginVersion)[] shape = [
      (308_000, null), (309_043, 2), (309_500, null), (310_039, 6), (310_500, null), (311_845, 1), (312_000, null),
      (315_933, 5), (316_000, null), (316_944, 3), (318_000, null), (320_496, 4), (321_000, null), (330_000, null)];
    var ids = _ids(shape.Length);
    // Stored in commit order, as most of the deployment's held streams were.
    await _seedVersionedAsync(conn, stream, _originA,
      [.. shape.Select((e, i) => new Versioned(ids[i], i + 1, e.Sequence, e.OriginVersion))]);
    await _cursorAsync(conn, stream, P1, ids[0]);

    var first = await _resequencer().ResequenceAsync(_request());
    var markedAfter = await _markedStreamsAsync(conn);
    var second = await _resequencer().ResequenceAsync(_request());

    await Assert.That(first.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([stream])
      .Because("precondition: stored in commit order, the stream is out of rule 2's order");
    await Assert.That(markedAfter).IsEmpty().Because("a stream stored in the plan's order is no candidate");
    await Assert.That(second.Resequenced).IsEmpty().Because("so the next pass moves nothing and rewinds nothing");
  }

  /// <summary>
  /// #3250: over generated single-origin streams that mix versioned and unversioned events, with the versions' commit
  /// sequences in any order, one rule 2 pass leaves no stream the window marks.
  /// </summary>
  [Test]
  public async Task Resequence_UnderRuleTwo_GeneratedMixedStreams_ReachAFixedPointInOnePassAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var rng = new Random(3250);
    var streams = new List<Guid>();
    for (var round = 0; round < 40; round++) {
      var count = rng.Next(4, 14);
      var ids = _ids(count);
      var versions = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var sequences = Enumerable.Range(1, count).Select(n => (long)n * 10).OrderBy(_ => rng.Next()).ToArray();
      var stream = _newId();
      streams.Add(stream);
      await _seedVersionedAsync(conn, stream, _originA,
        [.. Enumerable.Range(0, count).Select(i => new Versioned(ids[i], i + 1, sequences[i], rng.Next(3) > 0 ? versions[i] : null))]);
    }

    var first = await _resequencer().ResequenceAsync(_request());
    var markedAfter = await _markedStreamsAsync(conn);

    await Assert.That(first.Resequenced.Count).IsGreaterThan(20).Because("a check over streams already in order proves nothing");
    await Assert.That(markedAfter).IsEmpty().Because("every stream the pass stored is in the order the window asks");
  }

  // The streams the re-sequence window marks: what its next pass would re-sequence.
  private static async Task<List<Guid>> _markedStreamsAsync(NpgsqlConnection conn) {
    var marked = new List<Guid>();
    await using var window = new NpgsqlCommand("SELECT stream_id FROM wh_received_stream_order_window($1, 100000) WHERE out_of_order", conn);
    window.Parameters.AddWithValue(Guid.Empty);
    await using var reader = await window.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      marked.Add(reader.GetGuid(0));
    }
    return marked;
  }

  private static Task _ruleTwoAsync(NpgsqlConnection conn) => _executeAsync(conn,
    "INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('stream_order_rule', '2', 'integer')");

  private static async Task _seedVersionedAsync(NpgsqlConnection conn, Guid stream, Guid origin, params Versioned[] events) {
    await _seedAsync(conn, stream, [.. events.Select(e => new Seed(e.Id, e.Version, origin, e.Sequence))]);
    await _originVersionsAsync(conn, [.. events.Where(e => e.OriginVersion is not null).Select(e => (e.Id, e.OriginVersion!.Value))]);
  }

  private static async Task<string> _applyByRuleAsync(NpgsqlConnection conn, Guid stream, Guid[] events, int[] from, int[] to, int rule) {
    await using var apply = new NpgsqlCommand("SELECT outcome FROM wh_resequence_stream_by_rule($1, $2, $3, $4, NOW(), $5)", conn);
    apply.Parameters.AddWithValue(stream);
    apply.Parameters.Add(new NpgsqlParameter { Value = events, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    apply.Parameters.Add(new NpgsqlParameter { Value = from, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
    apply.Parameters.Add(new NpgsqlParameter { Value = to, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
    apply.Parameters.AddWithValue(rule);
    return (string)(await apply.ExecuteScalarAsync())!;
  }
}
