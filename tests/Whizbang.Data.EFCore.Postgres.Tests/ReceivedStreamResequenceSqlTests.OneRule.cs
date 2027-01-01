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
/// #3132: a received stream's order is decided by one implementation in each language. The window that marks a stream
/// for the re-sequence and the plan that re-sequences it both read <c>wh_received_stream_order</c>, so a stream is marked
/// exactly when the plan would move one of its events; the replay's order in C# (<see cref="ReplayEventOrder"/>) is held
/// to the SQL by a property test over generated streams. Before,
/// the window marked a rule 1 stream whose ids ran against their commit order, which the plan never moves: a derived id
/// keeps its cause's timestamp, so such a stream was marked on every pass, for good.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#finding-the-streams</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1391_TheResequenceWindowAsksTheOrderItself.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresReceivedStreamResequencer.cs</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  private const string ORIGIN_SERVICE = "OriginService";
  private const string CASCADE_HANDLER = "CascadeHandler";
  private const string CASCADED_TYPE = "Test.Cascaded, Test";
  private const string TYPE_A = "Test.EventA, Test";
  private const string TYPE_B = "Test.EventB, Test";
  private const string COMPOSITE_TYPE = "Test.Composite, Test";

  [Test]
  public async Task Window_ARuleOneStreamInCommitOrder_WithADerivedIdAtItsTail_IsNotMarked_AndTwoPassesMoveNothingAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (first, second, third) = _threeIds();
    // The cascade a replay appended: its id derived from the stream's first event, so it sorts just after that event's
    // id, below every later one, while its commit sequence puts it at the tail.
    var derived = EmissionIdentity.Derive(first, ORIGIN_SERVICE, CASCADE_HANDLER, CASCADED_TYPE, 0);
    await _seedAsync(conn, stream,
      new Seed(first, 1, _originA, 10), new Seed(second, 2, _originA, 20), new Seed(third, 3, _originA, 30),
      new Seed(derived, 4, _originA, 40));
    await _cursorAsync(conn, stream, P1, derived);
    await _snapshotAsync(conn, stream, P1, third, 3);

    await Assert.That(string.CompareOrdinal(derived.ToString("D"), second.ToString("D"))).IsLessThan(0)
      .Because("precondition: the derived id sorts below the events committed before it");
    await Assert.That(await _markedAsync(conn, stream)).IsFalse()
      .Because("the stream is in its origin's commit order; an id says nothing about where an event goes");

    var firstPass = await _resequencer().ResequenceAsync(_request());
    var secondPass = await _resequencer().ResequenceAsync(_request());

    await Assert.That(firstPass.Resequenced).IsEmpty();
    await Assert.That(secondPass.Resequenced).IsEmpty();
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([first, second, third, derived],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(await _cursorStatusAsync(conn, stream, P1) & REWIND_REQUIRED).IsEqualTo(0);
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_perspective_snapshots WHERE stream_id = $1", stream))
      .IsEqualTo(1L).Because("nothing moved, so nothing is invalidated");
  }

  [Test]
  public async Task Window_AStreamOutOfItsOriginsOrder_IsMarked_FixedInOnePass_AndNotMarkedAgainAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (first, second, third) = _threeIds();
    var derived = EmissionIdentity.Derive(first, ORIGIN_SERVICE, CASCADE_HANDLER, CASCADED_TYPE, 0);
    // Stored against the origin's commit order; once in it, the derived id still sorts against its neighbors.
    await _seedAsync(conn, stream,
      new Seed(second, 1, _originA, 20), new Seed(first, 2, _originA, 10), new Seed(derived, 3, _originA, 40),
      new Seed(third, 4, _originA, 30));

    var markedBefore = await _markedAsync(conn, stream);
    var firstPass = await _resequencer().ResequenceAsync(_request());
    var markedAfter = await _markedAsync(conn, stream);
    var secondPass = await _resequencer().ResequenceAsync(_request());

    await Assert.That(markedBefore).IsTrue();
    await Assert.That(firstPass.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([stream]);
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([first, second, third, derived],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("one pass stores the origin's commit order");
    await Assert.That(markedAfter).IsFalse().Because("the stream is in the order the window asks about");
    await Assert.That(secondPass.Resequenced).IsEmpty();
  }

  /// <summary>
  /// The order in SQL against the order in C#, over generated streams: mixed origins and local events, commit sequences
  /// and origin stream versions each present or missing (ties included), ids minted out of commit order and ids derived
  /// from an earlier event of the stream, under both rules. The plan the SQL makes is the plan C# makes, and the window
  /// marks a stream exactly when that plan moves one of its events. A read of one event type is ordered as C# orders
  /// that read, which is not always the whole stream's order cut down to it.
  /// </summary>
  [Test]
  public async Task TheOrder_InSqlAndInCSharp_AgreeOverGeneratedStreams_UnderBothRulesAsync() {
    await using var conn = await _openAsync();
    var rng = new Random(3132);
    var streams = new Dictionary<Guid, List<StoredStreamEvent>>();
    for (var round = 0; round < 300; round++) {
      var stream = _generatedId(rng);
      streams[stream] = _generatedStream(rng);
    }
    await _seedGeneratedAsync(conn, streams);

    foreach (var rule in new[] { StreamOrderRule.SequenceFirst, StreamOrderRule.VersionFirst }) {
      var expected = streams.ToDictionary(s => s.Key, s => ReplayOrderMoves.Of(s.Value, rule));
      var planned = await _sqlPlansAsync(conn, [.. streams.Keys], rule);
      var expectedOfA = streams.ToDictionary(s => s.Key, s => ReplayOrderMoves.Of([.. s.Value.Where(e => _typeOf(e) == TYPE_A)], rule));
      var plannedOfA = await _sqlPlansAsync(conn, [.. streams.Keys], rule, [TYPE_A]);
      if (rule == StreamOrderRule.VersionFirst) {
        await _ruleTwoAsync(conn);
      }
      var marked = await _windowAsync(conn);

      var disagreements = expected
        .Where(e => !_sameMoves(e.Value, planned.GetValueOrDefault(e.Key) ?? []))
        .Select(e => $"{e.Key}: C# [{_format(e.Value)}] SQL [{_format(planned.GetValueOrDefault(e.Key) ?? [])}]")
        .ToList();
      await Assert.That(disagreements).IsEmpty()
        .Because($"under {rule} the SQL and the C# place every event in the same slot: " + string.Join(" | ", disagreements.Take(5)));
      var subsetDisagreements = expectedOfA
        .Where(e => !_sameMoves(e.Value, plannedOfA.GetValueOrDefault(e.Key) ?? []))
        .Select(e => $"{e.Key}: C# [{_format(e.Value)}] SQL [{_format(plannedOfA.GetValueOrDefault(e.Key) ?? [])}]")
        .ToList();
      await Assert.That(subsetDisagreements).IsEmpty()
        .Because($"under {rule} a read of one type is ordered alike: " + string.Join(" | ", subsetDisagreements.Take(5)));
      await Assert.That(expectedOfA.Count(e => e.Value.Count > 0)).IsGreaterThan(20).Because("a positive control for the subset");
      await Assert.That(expected.Where(e => marked[e.Key] != (e.Value.Count > 0)).Select(e => e.Key)).IsEmpty()
        .Because($"under {rule} the window marks exactly the streams the plan moves");
      await Assert.That(expected.Count(e => e.Value.Count > 0)).IsGreaterThan(50).Because("a positive control");
      await Assert.That(expected.Count(e => e.Value.Any(m => streams[e.Key].Any(c => c.EventId == m.EventId && c.CompositeId is not null))))
        .IsGreaterThan(20).Because("#3216: composite children without a position are among the events the order moves");
      await Assert.That(expected.Count(e => e.Value.Count == 0 && _idsRunAgainstTheStoredOrder(streams[e.Key]))).IsGreaterThan(5)
        .Because("streams in order whose ids run against it are the case the window used to mark");
    }
  }

  private static bool _idsRunAgainstTheStoredOrder(List<StoredStreamEvent> stream) =>
    stream.Where(e => e.OriginServiceId != Guid.Empty).GroupBy(e => e.OriginServiceId)
      .Any(g => {
        var byVersion = g.OrderBy(e => e.Version).Select(e => e.EventId.ToString("D")).ToList();
        return !byVersion.SequenceEqual(byVersion.Order(StringComparer.Ordinal));
      });

  private static bool _sameMoves(IReadOnlyList<ResequencedEvent> left, IReadOnlyList<ResequencedEvent> right) =>
    left.Count == right.Count && left.ToHashSet().SetEquals(right);

  private static string _format(IReadOnlyList<ResequencedEvent> moves) =>
    string.Join(", ", moves.OrderBy(m => m.ToVersion).Select(m => $"{m.EventId}:{m.FromVersion}->{m.ToVersion}"));

  private static List<StoredStreamEvent> _generatedStream(Random rng) {
    var count = rng.Next(2, 13);
    var start = rng.Next(2);
    var versions = Enumerable.Range(start, count).OrderBy(_ => rng.Next()).ToArray();
    var stream = new List<StoredStreamEvent>(count);
    for (var i = 0; i < count; i++) {
      var origin = rng.Next(5) switch { 0 => Guid.Empty, 1 => _originB, _ => _originA };
      // An id minted anywhere in time, or derived from an earlier event of the stream (it sorts next to its cause).
      var id = stream.Count > 0 && rng.Next(3) == 0
        ? EmissionIdentity.Derive(stream[rng.Next(stream.Count)].EventId, ORIGIN_SERVICE, CASCADE_HANDLER, CASCADED_TYPE, rng.Next(4))
        : _generatedId(rng);
      if (stream.Any(e => e.EventId == id)) {
        id = _generatedId(rng);
      }
      long sequence = origin == Guid.Empty || rng.Next(4) == 0 ? 0 : rng.Next(1, 40);
      long? originVersion = origin == Guid.Empty || rng.Next(3) == 0 ? null : rng.Next(1, 20);
      // #3216: a received composite's child: no position, its id derived from a composite that is an emission of an event of
      // the stream (so it shares that event's 80 bits) or of a message outside it, its first hop naming the composite.
      Guid? composite = null;
      if (origin != Guid.Empty && rng.Next(4) == 0) {
        var cause = stream.Count > 0 && rng.Next(2) == 0 ? stream[rng.Next(stream.Count)].EventId : _generatedId(rng);
        composite = EmissionIdentity.Derive(cause, ORIGIN_SERVICE, CASCADE_HANDLER, COMPOSITE_TYPE, rng.Next(4));
        var child = CompositeChildIdentity.ForChild(composite.Value, rng.Next(3), ReplayOrderMoves.ChildTypeName);
        if (stream.All(e => e.EventId != child)) {
          (id, sequence, originVersion) = (child, 0, null);
        } else {
          composite = null;
        }
      }
      stream.Add(new StoredStreamEvent(id, versions[i], origin, sequence) { OriginStreamVersion = originVersion, CompositeId = composite });
    }
    return stream;
  }

  // A UUIDv7 from the seeded generator alone: a millisecond anywhere in a fixed range (so ids sort anywhere against their
  // commit order), the version and variant bits, and random bits.
  private static Guid _generatedId(Random rng) {
    var millisecond = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() + rng.Next(0, 10_000_000);
    var random = new byte[11];
    rng.NextBytes(random);
    var hex = millisecond.ToString("x12", System.Globalization.CultureInfo.InvariantCulture)
      + "7" + Convert.ToHexString(random, 0, 2)[1..]
      + "89ab"[random[2] & 3] + Convert.ToHexString(random, 3, 8)[1..];
    return Guid.ParseExact(hex, "N");
  }

  private static async Task _seedGeneratedAsync(NpgsqlConnection conn, Dictionary<Guid, List<StoredStreamEvent>> streams) {
    var rows = streams.SelectMany(s => s.Value.Select(e => (Stream: s.Key, Event: e))).ToList();
    await using var insert = new NpgsqlCommand("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, flags,
                                  origin_service_id, origin_commit_sequence, origin_stream_version, commit_sequence)
      SELECT r.event_id, r.stream_id, r.stream_id, 'Test', r.event_type, r.version, NOW(), 0,
             NULLIF(r.origin, '00000000-0000-0000-0000-000000000000'::uuid), NULLIF(r.sequence, 0), r.origin_version,
             nextval('wh_commit_seq')
      FROM unnest($1::uuid[], $2::uuid[], $3::int[], $4::uuid[], $5::bigint[], $6::bigint[], $7::text[])
        AS r(event_id, stream_id, version, origin, sequence, origin_version, event_type)
      """, conn);
    insert.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => r.Event.EventId).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    insert.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => r.Stream).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    insert.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => (int)r.Event.Version).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
    insert.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => r.Event.OriginServiceId).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    insert.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => r.Event.OriginCommitSequence).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
    insert.Parameters.Add(new NpgsqlParameter {
      Value = rows.Select(r => r.Event.OriginStreamVersion is { } v ? (object)v : DBNull.Value).ToArray(),
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint,
    });
    insert.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => _typeOf(r.Event)).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
    await insert.ExecuteNonQueryAsync();
    // #3216: each composite child's body, its stored metadata's first hop naming the composite (the slim form keeps it).
    var children = rows.Where(r => r.Event.CompositeId is not null).ToList();
    await using var bodies = new NpgsqlCommand("""
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      SELECT c.event_id, '{}'::jsonb, jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('ca', c.composite)))
      FROM unnest($1::uuid[], $2::uuid[]) AS c(event_id, composite)
      """, conn);
    bodies.Parameters.Add(new NpgsqlParameter { Value = children.Select(r => r.Event.EventId).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    bodies.Parameters.Add(new NpgsqlParameter { Value = children.Select(r => r.Event.CompositeId!.Value).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    await bodies.ExecuteNonQueryAsync();
  }

  /// <summary>A generated event's type, fixed by its id so the seed and the expectation agree; a composite's child is
  /// stored under the type its id was derived with (#3216).</summary>
  private static string _typeOf(StoredStreamEvent e) {
    if (e.CompositeId is not null) {
      return ReplayOrderMoves.ChildTypeName;
    }
    return e.EventId.ToByteArray()[15] % 2 == 0 ? TYPE_A : TYPE_B;
  }

  /// <summary>The moves <c>wh_received_stream_order</c> makes for each stream under <paramref name="rule"/>, of the types given.</summary>
  private static async Task<Dictionary<Guid, List<ResequencedEvent>>> _sqlPlansAsync(
      NpgsqlConnection conn, Guid[] streams, StreamOrderRule rule, string[]? types = null) {
    var plans = new Dictionary<Guid, List<ResequencedEvent>>();
    await using var command = new NpgsqlCommand("""
      SELECT s, o.event_id, o.stored_version, o.ordered_version
      FROM unnest($1::uuid[]) AS s
      CROSS JOIN LATERAL wh_received_stream_order(s, $2, $3) o
      WHERE o.ordered_version <> o.stored_version
      """, conn);
    command.Parameters.Add(new NpgsqlParameter { Value = streams, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    command.Parameters.AddWithValue(rule == StreamOrderRule.VersionFirst);
    command.Parameters.Add(new NpgsqlParameter { Value = (object?)types ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      var stream = reader.GetGuid(0);
      if (!plans.TryGetValue(stream, out var moves)) {
        plans[stream] = moves = [];
      }
      moves.Add(new ResequencedEvent(reader.GetGuid(1), reader.GetInt64(2), reader.GetInt64(3)));
    }
    return plans;
  }

  private static async Task<Dictionary<Guid, bool>> _windowAsync(NpgsqlConnection conn) {
    var marked = new Dictionary<Guid, bool>();
    await using var window = new NpgsqlCommand("SELECT stream_id, out_of_order FROM wh_received_stream_order_window($1, 100000)", conn);
    window.Parameters.AddWithValue(Guid.Empty);
    await using var reader = await window.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      marked[reader.GetGuid(0)] = reader.GetBoolean(1);
    }
    return marked;
  }

  private static async Task<bool> _markedAsync(NpgsqlConnection conn, Guid stream) {
    await using var window = new NpgsqlCommand(
      "SELECT out_of_order FROM wh_received_stream_order_window($1, 1000) WHERE stream_id = $2", conn);
    window.Parameters.AddWithValue(Guid.Empty);
    window.Parameters.AddWithValue(stream);
    return (bool)(await window.ExecuteScalarAsync())!;
  }
}
