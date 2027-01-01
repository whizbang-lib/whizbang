// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3029: a lap of the position walk that asks its origin nothing (nothing left held, or every row it reads excluded,
/// placed or waiting on its backoff) parks the walk instead of starting another lap. A parked walk is neither read nor
/// written until the origin's held set changes or the earliest backoff of an event it passed comes due. #3016: the same
/// ask is never sent twice in one cycle.
/// </summary>
/// <docs>resilience/stream-integrity#a-walk-with-nothing-to-ask-parks</docs>
public partial class OriginPositionFillSqlTests {
  private static readonly TimeSpan _day = TimeSpan.FromDays(1);
  private static readonly TimeSpan _lap = TimeSpan.FromMinutes(30);

  /// <summary>An event held without a position that its origin answered unknown at the bound, last asked at t0.</summary>
  private static async Task<Guid> _backedOffAsync(NpgsqlConnection conn, Guid origin) {
    var held = await _seedAsync(conn, origin, null, minutesAgo: 50);
    await _fillAsync(conn, origin, [], [], unknown: [held]);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = 3, recorded_at = '{_t0:O}' WHERE event_id = '{held}'");
    return held;
  }

  private static Task<string> _parkedWalkRowAsync(NpgsqlConnection conn, Guid origin) =>
    _textAsync(conn, $"SELECT to_jsonb(w)::text FROM wh_origin_position_walk w WHERE origin_service_id = '{origin}'");

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private Task<OriginPositionAsk?> _askAsync(DateTimeOffset now) =>
    _store().AskAsync(10, 10, _lap, _day, 3, 2.0, now, CancellationToken.None);

  [Test]
  public async Task Ask_ALapThatAsksNothing_ParksTheWalk_WhichWritesNothingUntilANewlyHeldEventWakesItAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _backedOffAsync(conn, origin);

    var parking = await _askAsync(_t0.AddHours(1));
    var parked = await _parkedWalkRowAsync(conn, origin);
    var whileParked = await _askAsync(_t0.AddHours(2));

    await Assert.That(parking!.EventIds).IsEmpty().Because("the one held event waits two days on its backoff");
    await Assert.That(whileParked).IsNull().Because("a walk whose lap asked nothing is parked, not due after the lap pause");
    await Assert.That(await _parkedWalkRowAsync(conn, origin)).IsEqualTo(parked).Because("a parked walk writes nothing");

    var newlyHeld = await _seedAsync(conn, origin, null, minutesAgo: 5);
    var woken = await _askAsync(_t0.AddHours(3));

    await Assert.That(woken!.EventIds).IsEquivalentTo([newlyHeld])
      .Because("an event joining the held set changes the origin's held total, which wakes the walk at once");
  }

  [Test]
  public async Task Ask_AParkedWalk_WakesWhenThePassedEventsBackoffComesDueAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var held = await _backedOffAsync(conn, origin);

    _ = await _askAsync(_t0.AddHours(1));
    var beforeDue = await _askAsync(_t0.AddDays(1));
    var due = await _askAsync(_t0.AddDays(2));

    await Assert.That(beforeDue).IsNull().Because("the backoff of the event the lap passed is not due until two days after t0");
    await Assert.That(due!.EventIds).IsEquivalentTo([held]).Because("the parked walk wakes when that backoff comes due");
  }

  [Test]
  public async Task Ask_AnOriginWithNothingLeftHeld_ParksItsWalk_AndALaterHeldEventWakesItAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var filled = await _seedAsync(conn, origin, null, minutesAgo: 50);
    _ = await _askAsync(_t0);
    await _fillAsync(conn, origin, [filled], [4_242], unknown: []);

    var emptyLap = await _askAsync(_t0.AddHours(1));
    var parked = await _parkedWalkRowAsync(conn, origin);
    var whileParked = await _askAsync(_t0.AddDays(3));

    await Assert.That(emptyLap!.EventIds).IsEmpty();
    await Assert.That(whileParked).IsNull().Because("an origin with nothing held has nothing to ask, so its walk stays parked");
    await Assert.That(await _parkedWalkRowAsync(conn, origin)).IsEqualTo(parked);

    var later = await _seedAsync(conn, origin, null, minutesAgo: 1);
    await Assert.That((await _askAsync(_t0.AddDays(3).AddMinutes(1)))!.EventIds).IsEquivalentTo([later]);
  }

  /// <summary>
  /// #3029, #3045: the checkpoint counts an ephemeral event, so the fill asks its position; answered unknown, it waits on its
  /// backoff like any other. The wake time a walk parks with is the earliest backoff of an event the walk would ask, so an
  /// ephemeral one sets it too, or the walk would never ask it again.
  /// </summary>
  [Test]
  public async Task Ask_AParkedWalk_WakesWhenTheBackoffOfAnEphemeralEventItPassedComesDueAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var ephemeral = await _seedAsync(conn, origin, null, minutesAgo: 50, flags: EPHEMERAL);
    await _fillAsync(conn, origin, [], [], unknown: [ephemeral]);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = 3, recorded_at = '{_t0:O}' WHERE event_id = '{ephemeral}'");

    var parking = await _askAsync(_t0.AddHours(1));
    var beforeDue = await _askAsync(_t0.AddDays(1));
    var due = await _askAsync(_t0.AddDays(2));

    await Assert.That(parking!.EventIds).IsEmpty().Because("the one held event waits two days on its backoff");
    await Assert.That(beforeDue).IsNull().Because("the parked walk waits for the backoff of the ephemeral event it passed");
    await Assert.That(due!.EventIds).IsEquivalentTo([ephemeral])
      .Because("the checkpoint counts an ephemeral event (#3045), so its backoff is a wake time of the walk that passed it");
  }

  /// <summary>
  /// #3029, #3045: the held set a walk parks on is the digests' (maintained by the store's triggers, so reading it costs no
  /// scan), and an ephemeral event held without its position changes none of it. The checkpoint's recount is what reads such
  /// an event short (<c>wh_unsequenced_received_counted_outside_digests</c>), so the count that finds one wakes its origin's
  /// parked walk, which then asks it.
  /// </summary>
  [Test]
  public async Task Count_AnEphemeralEventHeldWhileTheWalkIsParked_WakesTheWalk_WhichAsksItAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _backedOffAsync(conn, origin);
    var parking = await _askAsync(_t0.AddHours(1));
    var ephemeral = await _seedAsync(conn, origin, null, minutesAgo: 5, flags: EPHEMERAL);

    var unwoken = await _askAsync(_t0.AddHours(2));
    var counted = await _countOutsideDigestsAsync(conn, origin);
    var woken = await _askAsync(_t0.AddHours(3));

    await Assert.That(parking!.EventIds).IsEmpty();
    await Assert.That(unwoken).IsNull().Because("an ephemeral event changes no digest total, so the parked walk is not due by itself");
    await Assert.That(counted).IsEqualTo(1);
    await Assert.That(woken!.EventIds).IsEquivalentTo([ephemeral])
      .Because("the recount that found the event the checkpoint counts and no digest folds wakes its origin's parked walk");
  }

  /// <summary>
  /// A count of held events no digest folds that finds none leaves a parked walk parked: it wakes the walk only for an event
  /// the walk would ask.
  /// </summary>
  [Test]
  public async Task Count_FindingNothing_LeavesAParkedWalkParkedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _backedOffAsync(conn, origin);
    _ = await _askAsync(_t0.AddHours(1));
    var parked = await _parkedWalkRowAsync(conn, origin);

    var counted = await _countOutsideDigestsAsync(conn, origin);

    await Assert.That(counted).IsEqualTo(0);
    await Assert.That(await _parkedWalkRowAsync(conn, origin)).IsEqualTo(parked).Because("nothing found, nothing written");
    await Assert.That(await _askAsync(_t0.AddHours(2))).IsNull();
  }

  private static async Task<int> _countOutsideDigestsAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_unsequenced_received_counted_outside_digests(@o, NULL, @t, 10)";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", TYPE);
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>
  /// #3016: a lap pause shorter than one cycle restarts the walk inside the cycle, before the origin's answer to its first
  /// ask has arrived, so the next batch is the same ask. It is dropped before it is sent, and counted.
  /// </summary>
  [Test]
  public async Task Step_TheSameAskTwiceInOneCycle_IsSentOnce_AndTheRepeatIsDroppedAndCountedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var held = await _seedAsync(conn, origin, null, minutesAgo: 50);
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _t0, "origin.requests");
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var dropped = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.duplicate_requests_dropped", dropped));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    var options = new StreamIntegrityOptions { OriginPositionFill = { LapPause = TimeSpan.FromSeconds(1), MaxBatchesPerCycle = 3 } };
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(options))
      // A clock that moves on as it is read, as a real one does while a cycle runs: each lap pause has passed by the next batch.
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_t0) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) })
      .AddSingleton<ITransport>(transport)
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()))
      .AddSingleton<IServiceInstanceProvider>(new IntegrityWireInstance("consumer-svc"))
      .AddSingleton(_consumerDestinations())
      .AddSingleton(tracker)
      .AddSingleton(metrics)
      .BuildServiceProvider();

    _ = await new OriginPositionFillStep(new ListLogger()).FillAsync(services, CancellationToken.None);

    var sent = transport.Published.Where(p => p.EnvelopeType?.Contains(nameof(RequestOriginPositions), StringComparison.Ordinal) == true).ToList();
    await Assert.That(sent.Count).IsEqualTo(1).Because($"the walk restarted inside the cycle and asked about {held} again; the repeat is not sent");
    listener.RecordObservableInstruments();
    await Assert.That(dropped.Sum()).IsEqualTo(2L).Because("each repeat of the cycle's ask is dropped and counted");
  }

  private static TransportConsumerOptions _consumerDestinations() {
    var consumerOptions = new TransportConsumerOptions();
    consumerOptions.Destinations.Add(new TransportDestination("consumer.inbox"));
    return consumerOptions;
  }
}
