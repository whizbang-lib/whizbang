// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3132 (#3135 audit): whether an applied fan-out follows the one the sink applies late is decided by the one order,
/// <c>wh_received_stream_order</c>, of the key stream's events of the fan-out's types: the read the rows' replay folds and
/// orders by <see cref="ReplayEventOrder"/>. It was a comparison of the two events alone, which cannot see that an event
/// without a position goes before the first of its origin's positioned events whose running maximum passes it.
/// </summary>
/// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1393_AFanOutAppliedLateFollowsTheOneOrder.sql</code-under-test>
public partial class FanOutLateApplyRewindSqlTests {
  /// <summary>
  /// The audit's input: b (position 2, the lowest id) and a (position 1, the highest id, another type the perspective
  /// fans out) applied, then the unpositioned rename between them by id applied late. The replay folds the late rename
  /// first (a's id is above its own), then a, then b: both follow it, and b was committed first, so the row is rewound from
  /// its last own event before b. Compared with each alone, b did not follow it, and the rewind started after b.
  /// </summary>
  [Test]
  public async Task AnUnpositionedFanOutAppliedLate_IsFollowedByEveryFanOutTheReplayPutsAfterIt_SoTheRowRewindsFromBeforeTheEarliestAsync() {
    var (customer, producer, order) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var rewinds = _withShippedFanOut();
    var first = await _appendAsync(order, _shipped(order, "Packed"));
    var b = await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "b" }, _mintedAt(1));
    await _originAsync(b, producer, 2);
    await _appendAsync(order, _shipped(order, "Shipped"));
    var a = await _appendAsync(customer, _shipped(customer, "a"), _mintedAt(9));
    await _originAsync(a, producer, 1);
    var late = await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "late" }, _mintedAt(5));
    await _originAsync(late, producer, null);
    await _rowAsync(order, customer, TENANT);

    var rewound = await rewinds.RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, customer, TENANT, late, CancellationToken.None);

    await Assert.That(rewound).IsEqualTo(1);
    await Assert.That(await _flaggedAsync()).IsEquivalentTo(new Dictionary<Guid, Guid> { [order] = first })
      .Because("b follows the late rename in the replay's order, and the row took its own second event after b");
  }

  /// <summary>
  /// Generated key streams (fan-outs of two types the perspective folds and one it does not, from the producer and from
  /// another, with and without positions and versions, ids minted anywhere), each followed by an event applied late, and
  /// one row that took an own event between every two of them. The row is rewound from its own event just before the
  /// earliest-committed applied fan-out from the producer that the replay folds after the late one, and not at all when
  /// none does: the expectation is <see cref="ReceivedStreamOrder"/>'s order of the same read.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task OverGeneratedKeyStreams_TheRowIsRewoundFromBeforeTheEarliestFanOutTheReplayFoldsAfterTheLateOneAsync(bool ruleTwo) {
    if (ruleTwo) {
      await _executeAsync("INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('stream_order_rule', '2', 'integer')");
    }
    var rule = ruleTwo ? StreamOrderRule.VersionFirst : StreamOrderRule.SequenceFirst;
    var rng = new Random(ruleTwo ? 31352 : 31351);
    var rewinds = _withShippedFanOut();
    var (rewoundCases, untouchedCases) = (0, 0);
    for (var round = 0; round < 16; round++) {
      var (customer, producer, otherProducer, order) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
      List<Guid> own = [await _appendAsync(order, _shipped(order, "r0"))];
      var keys = new List<(Guid Id, Guid Origin, bool FoldedType)>();
      var count = rng.Next(2, 6);
      for (var i = 0; i < count; i++) {
        var id = _generatedId(rng);
        var kind = rng.Next(3);
        Guid appended = kind switch {
          0 => await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "k" + i }, id),
          1 => await _appendAsync(customer, _shipped(customer, "k" + i), id),
          _ => await _appendAsync(customer, new FanOutReplayOrderMoved { OrderId = customer, CustomerId = customer, CustomerName = "k" + i }, id),
        };
        var origin = rng.Next(4) == 0 ? otherProducer : producer;
        await _positionAsync(appended, origin, rng);
        keys.Add((appended, origin, kind != 2));
        own.Add(await _appendAsync(order, _shipped(order, "r" + (i + 1))));
      }
      var late = await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "late" }, _generatedId(rng));
      await _positionAsync(late, producer, rng);
      await _rowAsync(order, customer, TENANT);

      var ordered = await _replayOrderAsync(customer, rule);
      var followers = keys.Select((k, i) => (k, i))
        .Where(x => x.k.FoldedType && x.k.Origin == producer && ordered[x.k.Id] > ordered[late])
        .Select(x => x.i).ToList();
      Dictionary<Guid, Guid> expected = followers.Count == 0 ? [] : new() { [order] = own[followers.Min()] };

      _ = await rewinds.RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, customer, TENANT, late, CancellationToken.None);

      await Assert.That(await _flaggedAsync()).IsEquivalentTo(expected).Because($"round {round} ({rule})");
      await _executeAsync($"UPDATE wh_perspective_cursors SET status = status & ~32, rewind_trigger_event_id = NULL WHERE stream_id = '{order}'");
      (rewoundCases, untouchedCases) = followers.Count > 0 ? (rewoundCases + 1, untouchedCases) : (rewoundCases, untouchedCases + 1);
    }

    await Assert.That(rewoundCases).IsGreaterThan(2).Because("a positive control");
    await Assert.That(untouchedCases).IsGreaterThan(2).Because("a negative control");
  }

  private PostgresFanOutLateApplyRewinds _withShippedFanOut() {
    var shipped = new PerspectiveFanOutEntry(
      typeof(FanOutReplayOrderPerspective), typeof(FanOutReplayOrder), typeof(FanOutReplayOrderShipped), "CustomerId", "customer_id",
      FanOutReplayOrderFanOut.Renamed.Invoker, FanOutReplayOrderFanOut.Renamed.KeySelector, FanOutReplayOrderFanOut.TABLE);
    return new PostgresFanOutLateApplyRewinds(_database(), new FixedTime()) { FanOuts = [FanOutReplayOrderFanOut.Renamed, shipped] };
  }

  // A UUIDv7 the store accepts, from the seeded generator alone: a millisecond in a fixed range (so ids sort anywhere
  // against each other and against their commit order), the version and variant bits, and random bits.
  private static Guid _generatedId(Random rng) {
    var millisecond = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() + rng.Next(0, 10_000_000);
    var random = new byte[11];
    rng.NextBytes(random);
    var hex = millisecond.ToString("x12", System.Globalization.CultureInfo.InvariantCulture)
      + "7" + Convert.ToHexString(random, 0, 2)[1..]
      + "89ab"[random[2] & 3] + Convert.ToHexString(random, 3, 8)[1..];
    return Guid.ParseExact(hex, "N");
  }

  // An origin, and an origin position and stream version each present or missing.
  private async Task _positionAsync(Guid eventId, Guid origin, Random rng) {
    var sequence = rng.Next(3) == 0 ? "NULL" : rng.Next(1, 12).ToString(System.Globalization.CultureInfo.InvariantCulture);
    var version = rng.Next(2) == 0 ? "NULL" : rng.Next(1, 12).ToString(System.Globalization.CultureInfo.InvariantCulture);
    await _executeAsync($"UPDATE wh_event_store SET origin_service_id = '{origin}', origin_commit_sequence = {sequence}, "
      + $"origin_stream_version = {version} WHERE event_id = '{eventId}'");
  }

  // Each key-stream event of the folded types at the version the replay's order deals it into (ReceivedStreamOrder).
  private async Task<Dictionary<Guid, long>> _replayOrderAsync(Guid customer, StreamOrderRule rule) {
    var folded = new[] { typeof(FanOutReplayCustomerRenamed), typeof(FanOutReplayOrderShipped) }
      .Select(Whizbang.Core.TypeNameFormatter.Format).ToArray();
    var stream = new List<StoredStreamEvent>();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT event_id, version, COALESCE(origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid), "
      + "COALESCE(origin_commit_sequence, 0), origin_stream_version FROM wh_event_store WHERE stream_id = $1 AND event_type = ANY($2)", conn);
    cmd.Parameters.AddWithValue(customer);
    cmd.Parameters.AddWithValue(folded);
    await using (var reader = await cmd.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        stream.Add(new StoredStreamEvent(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetInt64(3)) {
          OriginStreamVersion = reader.IsDBNull(4) ? null : reader.GetInt64(4),
        });
      }
    }
    var ordered = stream.ToDictionary(e => e.EventId, e => e.Version);
    foreach (var move in ReceivedStreamOrder.Resequence(stream, rule)) {
      ordered[move.EventId] = move.ToVersion;
    }
    return ordered;
  }
}
