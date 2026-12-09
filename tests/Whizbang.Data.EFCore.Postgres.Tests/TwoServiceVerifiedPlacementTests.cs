// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2979 across two services (<see cref="TwoServiceHarness"/>): an origin purged short-lived streams by policy before
/// migration 1175 kept per-event positions. The consumer had received some of their events without the origin's position,
/// so the origin answers "unknown" for them for good while its carried digest still counts them, and every audit window
/// they belong to stays undecided: the seal stops there. Verified placement proves the stream by the origin's stored
/// bucket, bounds each such event between its positioned neighbours, asks the origin's digest of the one epoch it belongs
/// to, and places it only when that digest verifies.
/// </summary>
/// <remarks>
/// The origin and the consumer seal epochs 10 positions wide, and each audit window covers one epoch, so an event held
/// without a position in one epoch cannot complete the window of another, as in a long history.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1176_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/VerifiedPlacementStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/VerifiedPlacementSettlement.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceVerifiedPlacementTests : EFCoreTestBase {
  private const string STARTED = "TwoService.Contracts.SagaItemStarted, TwoService.Contracts";
  private const string COMPLETED = "TwoService.Contracts.SagaItemCompleted, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const string REASON = "Nothing was appended to the stream for its type's IdleTtl, and its end-of-life action purges it";
  private const long WIDTH = 10;
  private static readonly DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync() {
    var metrics = _metrics();
    await using var h = await _harnessAsync(metrics);
    var history = await _historyAsync(h, undeliveredInTheEpoch: false);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, STARTED, COMPLETED);
    await Assert.That(await h.SealAsync()).IsLessThanOrEqualTo(2 * WIDTH)
      .Because("precondition: the epoch holding the event the origin can no longer position stays undecided, and holds the seal");

    var proving = await h.RunConsumerVerifiedPlacementAsync();
    await Assert.That(proving).IsEqualTo(new VerifiedPlacementCycle(1, 0, "done"))
      .Because("the streams are not proven yet, so the cycle asks the origin for its stored buckets of the type first");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_verified_placement_proofs WHERE stream_id = ANY(@s)", ("s", new[] { history.Placed, history.Spanning })))
      .IsEqualTo(2L).Because("the origin's carried bucket of each purged stream equals what the consumer holds of it");

    var verifying = await h.RunConsumerVerifiedPlacementAsync();
    await Assert.That(verifying).IsEqualTo(new VerifiedPlacementCycle(0, 1, "done"))
      .Because("one epoch holds an event between positioned neighbours of it; the other event's neighbours span two epochs");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_verified_placements WHERE event_id = @e AND epoch_id = 2 AND reason <> ''", ("e", history.Held)))
      .IsEqualTo(1L).Because("the origin's digest of the epoch equals the consumer's fold with the event placed");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_event_store WHERE event_id = @e AND origin_commit_sequence IS NULL", ("e", history.Held)))
      .IsEqualTo(1L).Because("a placement never writes an invented origin position: replay order follows real ones");
    await Assert.That(_counted(metrics)).IsEquivalentTo(new Dictionary<string, long> { ["events_placed"] = 1, ["placed"] = 1 });

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, STARTED, COMPLETED);
    await Assert.That(await h.SealAsync()).IsGreaterThanOrEqualTo(3 * WIDTH)
      .Because("the placed epoch now verifies, so the seal passes it");
  }

  [Test]
  public async Task AnEpochTheConsumerIsShortIn_IsNotPlaced_AndStaysReportedAsync() {
    var metrics = _metrics();
    await using var h = await _harnessAsync(metrics);
    var history = await _historyAsync(h, undeliveredInTheEpoch: true);
    _ = await h.RunConsumerVerifiedPlacementAsync();

    var verifying = await h.RunConsumerVerifiedPlacementAsync();

    await Assert.That(verifying.VerificationAsks).IsEqualTo(1);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_verified_placements"))
      .IsEqualTo(0L).Because("the epoch also holds an event the consumer never received, so placing the held one cannot verify it");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_verified_placement_asks WHERE epoch_id = 2 AND outcome = 'not_verified' AND @e = ANY(event_ids)",
        ("e", history.Held)))
      .IsEqualTo(1L).Because("the epoch stays unsettled and reported, never sealed over");
    await Assert.That(_counted(metrics)).IsEquivalentTo(new Dictionary<string, long> { ["not_verified"] = 1 });
    await Assert.That((await h.RunConsumerVerifiedPlacementAsync()).VerificationAsks).IsEqualTo(0)
      .Because("an epoch that did not verify is not asked again until the retry interval has passed");
  }

  // ── the history both tests start from ─────────────────────────────

  private sealed record History(Guid Placed, Guid Spanning, Guid Held);

  /// <summary>Two services that audit one epoch per window, the consumer on a fixed clock.</summary>
  private Task<TwoServiceHarness> _harnessAsync(StreamIntegrityMetrics metrics) =>
    TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [STARTED, COMPLETED],
      consumerClock: new IntegrityServiceNode.FixedClock(_now), consumerMetrics: metrics,
      configure: o => o.MaxAuditWindowSequences = (int)WIDTH);

  /// <summary>
  /// The origin's history, epoch width 10: fillers, then a stream with positions 21 and 23 around an event at 22 the
  /// consumer received without its position (epoch 2), a second stream with 31 (epoch 3) and 42 around an unpositioned
  /// event at 41 (epoch 4), and fillers up to 52. Both epochs are sealed on both sides, both streams are then purged by
  /// policy as before 1175 (no position kept), and the consumer is answered unknown for both held events to the bound.
  /// With <paramref name="undeliveredInTheEpoch"/>, the origin also wrote an event of the type at 24 the consumer never
  /// received.
  /// </summary>
  private static async Task<History> _historyAsync(TwoServiceHarness h, bool undeliveredInTheEpoch) {
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      await TwoServiceHarness.ExecuteAsync(store, """
        INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
        ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
        """);
    }
    var fillers = TrackedGuid.New().Value;
    var placed = TrackedGuid.New().Value;
    var spanning = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var withoutPosition = new List<Guid>();

    await _fillToAsync(h, fillers, 20, delivered);
    delivered.Add(await _emitAsync(h, placed, COMPLETED, 21));
    var held = await _emitAsync(h, placed, COMPLETED, 22);
    withoutPosition.Add(held);
    delivered.Add(await _emitAsync(h, placed, COMPLETED, 23));
    if (undeliveredInTheEpoch) {
      _ = await _emitAsync(h, fillers, COMPLETED, 24);
    }
    await _fillToAsync(h, fillers, 30, delivered);
    delivered.Add(await _emitAsync(h, spanning, COMPLETED, 31));
    await _fillToAsync(h, fillers, 40, delivered);
    withoutPosition.Add(await _emitAsync(h, spanning, COMPLETED, 41));
    delivered.Add(await _emitAsync(h, spanning, COMPLETED, 42));
    await _fillToAsync(h, fillers, 52, delivered);

    _ = await h.DeliverAsync(delivered);
    _ = await h.DeliverAsync(withoutPosition, withSequence: false);
    await h.CheckpointAsync();
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      await TwoServiceHarness.ExecuteAsync(store, "SELECT close_digest_epochs(NOW(), 0, 100)");
    }

    // Purged by policy before 1175: the digest is carried, and no position is kept.
    await TwoServiceHarness.ExecuteAsync(h.Origin,
      "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'stream-disposition', @r)",
      ("s", new[] { placed, spanning }), ("p", (Guid)TrackedGuid.New()), ("r", REASON));
    await TwoServiceHarness.ExecuteAsync(h.Origin, "DELETE FROM wh_purged_event_positions");

    _ = await h.RunConsumerPositionFillAsync();
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_origin_position_unknown"))
      .IsEqualTo(2L).Because("precondition: the origin answers unknown for both held events");
    // Asked again once a day, the origin answers unknown each time: the bound is reached.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_origin_position_unknown SET answers = 3");
    return new History(placed, spanning, held);
  }

  /// <summary>Emits one event of the stream and checks the position the origin gave it.</summary>
  private static async Task<Guid> _emitAsync(TwoServiceHarness h, Guid stream, string type, long position) {
    var id = (await h.EmitAsync(new TwoServiceEmit(stream, type, 0, null, PAYLOAD)))[0];
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", id)))
      .IsEqualTo(position).Because("precondition: the history sits where the test places it");
    return id;
  }

  /// <summary>Emits filler events until the origin's head is <paramref name="head"/>; they are delivered with positions.</summary>
  private static async Task _fillToAsync(TwoServiceHarness h, Guid stream, long head, List<Guid> delivered) {
    while (await TwoServiceHarness.CountAsync(h.Origin, "SELECT COALESCE(MAX(commit_sequence), 0) FROM wh_event_store") < head) {
      delivered.Add((await h.EmitAsync(new TwoServiceEmit(stream, STARTED, 0, null, PAYLOAD)))[0]);
    }
  }

  private static StreamIntegrityMetrics _metrics() => new(new WhizbangMetrics(
    meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  /// <summary>The placement instruments: events placed, and each settled answer by its outcome.</summary>
  private static Dictionary<string, long> _counted(StreamIntegrityMetrics metrics) {
    var counts = new Dictionary<string, long>(StringComparer.Ordinal);
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument, metrics.EventsPlacedByVerification.Instrument)
            || ReferenceEquals(instrument, metrics.PlacementVerifications.Instrument)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => {
      if (ReferenceEquals(instrument, metrics.EventsPlacedByVerification.Instrument)) {
        counts["events_placed"] = value;
        return;
      }
      foreach (var tag in tags) {
        if (tag.Key == "outcome") {
          counts[(string)tag.Value!] = value;
        }
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return counts;
  }
}
