// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2979: the consumer's side of verified placement. An origin that purged a stream before it kept per-event positions
/// (#2967) answers "unknown" for the stream's events forever, while its carried digest still counts them. The consumer
/// places such an event in an epoch only when three things hold: its stream's held events fold exactly to the origin's
/// stream bucket (the proof), its positioned neighbours by stream version sit in that one epoch (the bound), and the
/// epoch's held fold with it placed equals the origin's epoch digest (the verification). A placement is a separate record,
/// read by the epoch fold and the epoch-aligned windowed fold through one helper, and leaves the held totals.
/// </summary>
/// <remarks>
/// Every test builds the same received lane, with an epoch width of 10: a stream holding positioned events at 11, 14, 23
/// and 24 and held events between them, with fillers that close epochs 0 to 2. The held events were answered unknown
/// three times (the resolution bound), except where a test says otherwise.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1176_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql</code-under-test>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
[Category("Integration")]
[Category("Shard3")]
public partial class VerifiedPlacementSqlTests : EFCoreTestBase {
  private const string TYPE = "Saga.Contracts.SagaItemCompleted, Saga.Contracts";
  private const string TENANT = "tenant-a";
  private const int BOUND = 3;
  private static readonly DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

  // ── the proof and the bound ─────────────────────────────

  [Test]
  public async Task Candidates_OfferOnlyAnEventOfAProvenStream_BetweenPositionedNeighboursOfOneEpoch_AnsweredUnknownToTheBoundAsync() {
    await using var conn = await _openAsync();
    var lane = await _laneAsync(conn);

    await Assert.That(await _candidatesAsync(conn, lane.Origin)).IsEmpty()
      .Because("no stream is proven yet, so nothing may be placed");
    await Assert.That(await _unprovenTypesAsync(conn, lane.Origin, _now)).IsEquivalentTo([TYPE])
      .Because("the stream holds events answered unknown to the bound, beside positioned ones, and no proof");

    await Assert.That(await _recordProofAsync(conn, lane.Origin, lane.Stream, lane.StreamLo ^ 1, lane.StreamHi)).IsEqualTo(0)
      .Because("an origin bucket that differs from what this service stores proves nothing");
    await Assert.That(await _recordProofAsync(conn, lane.Origin, lane.Filler, lane.FillerLo, lane.FillerHi)).IsEqualTo(0)
      .Because("a bucket holding no event answered unknown needs no proof");
    await Assert.That(await _recordProofAsync(conn, lane.Origin, lane.Stream, lane.StreamLo, lane.StreamHi)).IsEqualTo(1)
      .Because("the stream's held events fold exactly to the origin's bucket");

    var candidates = await _candidatesAsync(conn, lane.Origin);
    await Assert.That(candidates.Select(c => (c.Tenant, c.Type, c.Epoch, c.Width))).IsEquivalentTo([(TENANT, TYPE, 1L, 10L)]);
    await Assert.That(candidates[0].EventIds).IsEquivalentTo([lane.Between11And14])
      .Because("only that event lies between positioned neighbours of one epoch: the one between 14 and 23 spans two, the "
        + "one between 23 and 24 was answered unknown once, and the last has no neighbour above it");
    await Assert.That(await _unprovenTypesAsync(conn, lane.Origin, _now.AddDays(2))).IsEmpty()
      .Because("the stream is proven now");
  }

  [Test]
  public async Task UnprovenTypes_AreOfferedOncePerReaskInterval_AndOnlyForAStreamWithAPositionedEventAsync() {
    await using var conn = await _openAsync();
    var lane = await _laneAsync(conn);
    var lonely = TrackedGuid.New().Value;
    var other = "Saga.Contracts.SagaItemFailed, Saga.Contracts";
    await _unknownAsync(conn, await _insertAsync(conn, lane.Origin, lonely, other, 1, position: null), BOUND);

    await Assert.That(await _unprovenTypesAsync(conn, lane.Origin, _now)).IsEquivalentTo([TYPE])
      .Because("a stream without one positioned event can place nothing, so its type is not asked about");
    await Assert.That(await _unprovenTypesAsync(conn, lane.Origin, _now.AddHours(1))).IsEmpty()
      .Because("the type was asked about within the interval");
    await Assert.That(await _unprovenTypesAsync(conn, lane.Origin, _now.AddDays(2))).IsEquivalentTo([TYPE])
      .Because("past the interval it is asked about again");
  }

  // ── the verification ─────────────────────────────

  [Test]
  public async Task Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync() {
    await using var conn = await _openAsync();
    var lane = await _provenLaneAsync(conn);
    var request = await _askAsync(conn, lane, epoch: 1, [lane.Between11And14]);
    var heldBefore = await _heldCountAsync(conn, lane.Origin);
    var sealedBefore = await _sealedCountAsync(conn, lane.Origin, 1);
    var (lo, hi, count) = await _originEpochDigestAsync(conn, lane, 1, [lane.Between11And14]);

    var outcome = await _settleAsync(conn, request, lane.Origin, 10, 20, lo, hi, count);

    await Assert.That(outcome).IsEqualTo(("placed", 1));
    await Assert.That(await _scalarAsync(conn,
        $"SELECT count(*) FROM wh_verified_placements WHERE event_id = '{lane.Between11And14}' AND epoch_id = 1 AND reason <> '' AND verified_at IS NOT NULL"))
      .IsEqualTo(1L).Because("the placement is recorded with its epoch, its reason and when it was verified");
    await Assert.That(await _sealedCountAsync(conn, lane.Origin, 1)).IsEqualTo(sealedBefore + 1)
      .Because("the sealed epoch was refolded at commit and now counts the placed event");
    await Assert.That(await _foldIsFreshAsync(conn, lane.Origin, 1)).IsTrue()
      .Because("the canonical epoch fold reads the placement too, so the seal stays true");
    await Assert.That(await _windowAsync(conn, lane.Origin, 10, 20)).IsEqualTo((lo, hi, count))
      .Because("the aligned window now folds exactly what the origin answered for the epoch");
    await Assert.That(await _heldCountAsync(conn, lane.Origin)).IsEqualTo(heldBefore - 1)
      .Because("a placed event leaves the held-without-position totals, so no window counts it twice");
    await Assert.That(await _unwindowedCountAsync(conn, lane.Origin)).IsEqualTo(await _eligibleCountAsync(conn, lane.Origin))
      .Because("the whole-lane fold counts the placed event once: in its sealed epoch, not again among the held rows");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placement_asks")).IsEqualTo(0L)
      .Because("a verified ask is settled");
    await Assert.That(await _candidatesAsync(conn, lane.Origin)).IsEmpty().Because("a placed event is not offered again");
  }

  [Test]
  public async Task Settle_AnEpochThatDoesNotVerify_ChangesNothing_AndIsReportedAsync() {
    await using var conn = await _openAsync();
    var lane = await _provenLaneAsync(conn);
    var request = await _askAsync(conn, lane, epoch: 1, [lane.Between11And14]);
    var (lo, hi, count) = await _originEpochDigestAsync(conn, lane, 1, [lane.Between11And14]);
    var before = await _snapshotAsync(conn, lane.Origin);

    // The origin's epoch holds one more event than this service could place: the fold with it placed still differs.
    var outcome = await _settleAsync(conn, request, lane.Origin, 10, 20, lo ^ 7, hi ^ 9, count + 1);

    await Assert.That(outcome).IsEqualTo(("not_verified", 0));
    await Assert.That(await _snapshotAsync(conn, lane.Origin)).IsEqualTo(before)
      .Because("a placement that does not verify is not made: no epoch, window, held total, placement, seal or ledger row moves");
    await Assert.That(await _scalarAsync(conn,
        "SELECT count(*) FROM wh_verified_placement_asks WHERE outcome = 'not_verified' AND outcome_reason <> '' AND settled_at IS NOT NULL"))
      .IsEqualTo(1L).Because("the epoch stays unsettled and is reported, never sealed over");
    await Assert.That(await _candidatesAsync(conn, lane.Origin, failedBefore: _now.AddDays(-1))).IsEmpty()
      .Because("an epoch that did not verify is not asked again within the retry interval");
    await Assert.That(await _candidatesAsync(conn, lane.Origin, failedBefore: _now.AddDays(2))).IsNotEmpty()
      .Because("past it, it is asked again");
  }

  [Test]
  public async Task Settle_AnAnswerOverAnotherWindow_IsNotVerified_AndAnUnknownRequestIsNoPlacementAskAsync() {
    await using var conn = await _openAsync();
    var lane = await _provenLaneAsync(conn);
    var request = await _askAsync(conn, lane, epoch: 1, [lane.Between11And14]);
    var (lo, hi, count) = await _originEpochDigestAsync(conn, lane, 1, [lane.Between11And14]);

    await Assert.That(await _settleAsync(conn, TrackedGuid.New().Value, lane.Origin, 10, 20, lo, hi, count)).IsNull()
      .Because("an answer to an ask this service did not record for placement is not a placement verification");
    await Assert.That(await _settleAsync(conn, request, lane.Origin, 10, 30, lo, hi, count)).IsEqualTo(("not_verified", 0))
      .Because("only an answer over exactly the asked epoch can verify it");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placements")).IsEqualTo(0L);
  }

  [Test]
  public async Task Settle_AnEventThatLeftTheHeldSetSinceTheAsk_LeavesNothingToPlaceAsync() {
    await using var conn = await _openAsync();
    var lane = await _provenLaneAsync(conn);
    var request = await _askAsync(conn, lane, epoch: 1, [lane.Between11And14]);
    var (lo, hi, count) = await _originEpochDigestAsync(conn, lane, 1, [lane.Between11And14]);
    await _execAsync(conn, $"UPDATE wh_event_store SET origin_commit_sequence = 13 WHERE event_id = '{lane.Between11And14}'");

    await Assert.That(await _settleAsync(conn, request, lane.Origin, 10, 20, lo, hi, count)).IsEqualTo(("nothing_left", 0))
      .Because("the event was positioned since the ask, so there is nothing to place");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placement_asks")).IsEqualTo(0L);
  }

  [Test]
  public async Task Settle_AChunkWithoutTheAskedBucket_DecidesNothing_AndTheWholeAnswerWithoutItIsNotVerifiedAsync() {
    await using var conn = await _openAsync();
    var lane = await _provenLaneAsync(conn);
    var request = await _askAsync(conn, lane, epoch: 1, [lane.Between11And14]);
    (string, string, long, long, int)[] another = [("tenant-b", TYPE, 5, 6, 1)];

    await Assert.That(await _settleAsync(conn, request, lane.Origin, 10, 20, another, whole: false)).IsEqualTo(("elsewhere", 0))
      .Because("a chunk of a larger answer without the asked bucket leaves the decision to the chunk that holds it");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placement_asks WHERE outcome = 'asked'"))
      .IsEqualTo(1L).Because("the ask stays outstanding");
    await Assert.That(await _settleAsync(conn, request, lane.Origin, 10, 20, another, whole: true)).IsEqualTo(("not_verified", 0))
      .Because("the whole answer without the bucket says the origin counts nothing there, which the held event cannot equal");
  }

  // ── a placement follows its event ─────────────────────────────

  [Test]
  [Arguments("UPDATE wh_event_store SET origin_commit_sequence = 13 WHERE event_id = @e")]
  [Arguments("UPDATE wh_event_store SET flags = flags | 256 WHERE event_id = @e")]
  [Arguments("UPDATE wh_event_store SET version = 102 WHERE event_id = @e")]
  [Arguments("DELETE FROM wh_event_store WHERE event_id = @e")]
  public async Task APlacedEvent_ThatChanges_IsForgotten_ItsSealedEpochRefolds_AndTheHeldTotalsStayExactAsync(string change) {
    await using var conn = await _openAsync();
    var lane = await _placedLaneAsync(conn);

    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = change;
      cmd.Parameters.AddWithValue("e", lane.Between11And14);
      await cmd.ExecuteNonQueryAsync();
    }

    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placements")).IsEqualTo(0L)
      .Because("the evidence the placement stood on no longer holds");
    await Assert.That(await _foldIsFreshAsync(conn, lane.Origin, 1)).IsTrue()
      .Because("the sealed epoch that counted the placement refolds at commit");
    await Assert.That(await _heldAnswerAsync(conn, lane.Origin)).IsEqualTo(await _heldFoldOfTheRowsAsync(conn, lane.Origin))
      .Because("the held totals give back what the placement took, exactly once whatever else the change did");
  }

  [Test]
  public async Task AnEmptiedStore_ForgetsEveryPlacementAsync() {
    await using var conn = await _openAsync();
    _ = await _placedLaneAsync(conn);

    await _execAsync(conn, "TRUNCATE wh_event_store CASCADE");

    await Assert.That(await _scalarAsync(conn,
        "SELECT (SELECT count(*) FROM wh_verified_placements) + (SELECT count(*) FROM wh_verified_placement_proofs)"
        + " + (SELECT count(*) FROM wh_verified_placement_asks) + (SELECT count(*) FROM wh_verified_placement_proof_asks)"))
      .IsEqualTo(0L).Because("an emptied store holds nothing to place");
  }

  [Test]
  public async Task ARebuildOfTheHeldTotals_LeavesAPlacedEventOutAsync() {
    await using var conn = await _openAsync();
    var lane = await _placedLaneAsync(conn);
    var before = await _heldAnswerAsync(conn, lane.Origin);

    await _execAsync(conn, "SELECT wh_rebuild_unsequenced_digests()");

    await Assert.That(await _heldAnswerAsync(conn, lane.Origin)).IsEqualTo(before);
  }

  [Test]
  public async Task ThePositionAsk_PassesAPlacedEvent_SoItIsNotReportedForAnOperatorAgainAsync() {
    await using var conn = await _openAsync();
    var lane = await _placedLaneAsync(conn);
    await _execAsync(conn, "UPDATE wh_origin_position_unknown SET recorded_at = NOW() - INTERVAL '10 days'");

    var asked = new List<Guid>();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT unnest(event_ids) FROM wh_origin_position_ask(100, INTERVAL '1 minute', NOW(), INTERVAL '1 day', 1000)";
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        asked.Add(reader.GetGuid(0));
      }
    }

    await Assert.That(asked).DoesNotContain(lane.Between11And14).Because("a placed event is settled");
    await Assert.That(asked).Contains(lane.Between14And23).Because("an event still unplaced is asked again, as before");
  }

  [Test]
  public async Task AnOpenEpoch_CountsItsPlacedEvent_OnlyInAWindowThatHoldsTheEpochWholeAsync() {
    await using var conn = await _openAsync();
    var lane = await _laneAsync(conn);
    // Epoch 3 stays open: nothing of the lane sits at 40 or above, so it never closes.
    var stream = TrackedGuid.New().Value;
    _ = await _insertAsync(conn, lane.Origin, stream, TYPE, 1, position: 32);
    var held = await _insertAsync(conn, lane.Origin, stream, TYPE, 2, position: null);
    _ = await _insertAsync(conn, lane.Origin, stream, TYPE, 3, position: 36);
    await _unknownAsync(conn, held, BOUND);
    await _foldStreamAsync(conn, stream);
    var (slo, shi) = await _storedBucketAsync(conn, lane.Origin, stream);
    _ = await _recordProofAsync(conn, lane.Origin, stream, slo, shi);
    var request = await _askAsync(conn, lane with { Stream = stream }, epoch: 3, [held]);
    var (lo, hi, count) = await _originEpochDigestAsync(conn, lane, 3, [held]);

    await Assert.That(await _settleAsync(conn, request, lane.Origin, 30, 40, lo, hi, count)).IsEqualTo(("placed", 1));

    await Assert.That(await _windowAsync(conn, lane.Origin, 30, 40)).IsEqualTo((lo, hi, count))
      .Because("a window holding the open epoch whole counts its placed event");
    var (_, _, partial) = await _windowAsync(conn, lane.Origin, 33, 40);
    await Assert.That(partial).IsEqualTo(1)
      .Because("a window holding part of it does not: the placement says which epoch, never which position");
  }

  // ── the maintenance step ─────────────────────────────

  [Test]
  public async Task Step_AsksToProveTheStreamFirst_ThenToVerifyItsEpoch_EachOnce_AndRecordsTheAskBeforeSendingItAsync() {
    await using var conn = await _openAsync();
    var lane = await _laneAsync(conn);
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(lane.Origin, "origin-svc", _now, "origin.requests");
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "silent-svc", _now);
    await using var services = _services(new StreamIntegrityOptions(), transport, tracker);
    var step = VerifiedPlacementStep.FromServices(services);

    await Assert.That(await step.PlaceAsync(services, CancellationToken.None)).IsEqualTo(new VerifiedPlacementCycle(1, 0, "done"));
    var proof = _ask(transport.Published[^1]);
    await Assert.That((proof.Level, proof.Windowed, proof.UseRecompute, proof.Recheck)).IsEqualTo((ManifestLevel.Streams, false, false, true))
      .Because("the proof is the origin's stored buckets, compared table to table, and never leads to a repair");
    await Assert.That(proof.EventTypes).IsEquivalentTo([TYPE]);
    await Assert.That(await step.PlaceAsync(services, CancellationToken.None)).IsEqualTo(new VerifiedPlacementCycle(0, 0, "done"))
      .Because("the type was asked to prove within the re-ask interval, and nothing is proven yet");

    _ = await _recordProofAsync(conn, lane.Origin, lane.Stream, lane.StreamLo, lane.StreamHi);
    await Assert.That(await step.PlaceAsync(services, CancellationToken.None)).IsEqualTo(new VerifiedPlacementCycle(0, 1, "done"));
    var verification = _ask(transport.Published[^1]);
    await Assert.That((verification.Level, verification.Windowed, verification.AlignsToEpochs, verification.Recheck,
        verification.SinceSequence, verification.UntilSequence, verification.WindowWidthHint))
      .IsEqualTo((ManifestLevel.Types, true, true, true, 10L, (long?)30L, (long?)10L))
      .Because("the verification is the origin's digest of exactly the one epoch, aligned to its grid, answered as a "
        + "shortened window so a release before it heals no type lane with it");
    await Assert.That(await _scalarAsync(conn,
        $"SELECT count(*) FROM wh_verified_placement_asks WHERE request_id = '{verification.RequestId}' AND outcome = 'asked'"))
      .IsEqualTo(1L).Because("the ask is recorded before it is sent, so its answer is recognized by its request id");
    await Assert.That(await step.PlaceAsync(services, CancellationToken.None)).IsEqualTo(new VerifiedPlacementCycle(0, 0, "done"))
      .Because("an ask waits for its answer");
    await Assert.That(transport.Published.Select(p => p.Destination.Address).Distinct()).IsEquivalentTo(["origin.requests"])
      .Because("asks are directed at the audited origin's address, never at one without an address");
  }

  [Test]
  public async Task Step_SendsNoMoreAsksThanItsBudgetAsync() {
    await using var conn = await _openAsync();
    var lane = await _laneAsync(conn);
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(lane.Origin, "origin-svc", _now, "origin.requests");
    await using var services = _services(new StreamIntegrityOptions { OriginPositionFill = { MaxPlacementAsksPerCycle = 1 } }, transport, tracker);

    await Assert.That(await new VerifiedPlacementStep(NullLogger.Instance).PlaceAsync(services, CancellationToken.None))
      .IsEqualTo(new VerifiedPlacementCycle(1, 0, "budget"));
  }

  [Test]
  public async Task Step_IsSkipped_WhenOffOrWithoutTheWire_AndItsArgumentsAreCheckedAsync() {
    var step = new VerifiedPlacementStep(NullLogger.Instance);
    await using var off = _services(new StreamIntegrityOptions { OriginPositionFill = { PlaceVerified = false } }, null, null);
    await Assert.That((await step.PlaceAsync(off, CancellationToken.None)).Status).StartsWith("skipped (Whizbang:StreamIntegrity");
    await using var fillOff = _services(new StreamIntegrityOptions { OriginPositionFill = { Enabled = false } }, null, null);
    await Assert.That((await step.PlaceAsync(fillOff, CancellationToken.None)).Status).StartsWith("skipped (Whizbang:StreamIntegrity");
    await using var noWire = _services(new StreamIntegrityOptions(), null, null);
    await Assert.That((await step.PlaceAsync(noWire, CancellationToken.None)).Status).StartsWith("skipped (no integrity wire");
    await using var bare = new ServiceCollection().BuildServiceProvider();
    await Assert.That((await step.PlaceAsync(bare, CancellationToken.None)).Status).StartsWith("skipped (no integrity wire");
    await Assert.That(step.Name).IsEqualTo("verified-placement");
    await Assert.That(() => VerifiedPlacementStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new VerifiedPlacementStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.PlaceAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.RunAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new VerifiedPlacementStore(null!)).Throws<ArgumentNullException>();
    var store = new VerifiedPlacementStore(_connection());
    await Assert.That(async () => await store.RecordProofsAsync(Guid.Empty, null!, _now, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.RecordAskAsync(Guid.Empty, Guid.Empty, null!, _now, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.SettleAsync(null!, 0, _now, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Step_WithAnyPartOfTheWireMissing_IsSkippedAsync() {
    var tracker = new IntegrityGapTracker();
    var options = Options.Create(new StreamIntegrityOptions());
    ServiceProvider Wire(bool transport, bool serializer, bool instance, bool replyAddress) {
      var services = new ServiceCollection().AddSingleton(_connection()).AddSingleton(options).AddSingleton(tracker);
      if (transport) {
        services.AddSingleton<ITransport>(new IntegrityWireTransport());
      }
      if (serializer) {
        services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()));
      }
      if (instance) {
        services.AddSingleton<IServiceInstanceProvider>(new IntegrityWireInstance("consumer-svc"));
      }
      if (replyAddress) {
        var consumerOptions = new TransportConsumerOptions();
        consumerOptions.Destinations.Add(new TransportDestination("consumer.inbox"));
        services.AddSingleton(consumerOptions);
      }
      return services.BuildServiceProvider();
    }
    var step = new VerifiedPlacementStep(NullLogger.Instance);

    foreach (var (transport, serializer, instance, replyAddress) in new[] {
               (false, true, true, true), (true, false, true, true), (true, true, false, true), (true, true, true, false) }) {
      await using var services = Wire(transport, serializer, instance, replyAddress);
      await Assert.That((await step.PlaceAsync(services, CancellationToken.None)).Status).StartsWith("skipped (no integrity wire");
    }
  }

  [Test]
  public async Task Store_KeysADigestByItsTenant_AndReadsTheSearchPathWithoutASchemaAsync() {
    await using var conn = await _openAsync();
    var lane = await _laneAsync(conn);
    var store = new VerifiedPlacementStore(new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, Schema: null));
    StreamDigest Bucket(long lo, long hi) =>
      new() { TenantScope = TENANT, EventType = TYPE, StreamId = lane.Stream, DigestLo = lo, DigestHi = hi, EventCount = 8 };

    await Assert.That(await store.RecordProofsAsync(lane.Origin, [Bucket(lane.StreamLo, lane.StreamHi ^ 1)], _now, CancellationToken.None))
      .IsEqualTo(0).Because("a bucket that differs from the stored one proves nothing");
    await Assert.That(await store.RecordProofsAsync(lane.Origin, [Bucket(lane.StreamLo, lane.StreamHi)], _now, CancellationToken.None))
      .IsEqualTo(1);
    var group = (await store.CandidatesAsync(lane.Origin, BOUND, _now, _now.AddMinutes(-30), _now.AddDays(-1), 10, CancellationToken.None)).Single();
    var request = TrackedGuid.New().Value;
    await store.RecordAskAsync(request, lane.Origin, group, _now, CancellationToken.None);
    var (lo, hi, count) = await _originEpochDigestAsync(conn, lane, group.Epoch, [.. group.EventIds]);
    var answer = new VerifiedPlacementAnswer(request, lane.Origin, 10, 20,
      [new StreamDigest { TenantScope = TENANT, EventType = TYPE, StreamId = Guid.Empty, DigestLo = lo, DigestHi = hi, EventCount = count }],
      Whole: true);

    await Assert.That(await store.SettleAsync(answer, 0, _now, CancellationToken.None))
      .IsEqualTo(new VerifiedPlacementOutcome(VerifiedPlacementStore.PLACED, TENANT, TYPE, 1, 1));
  }

  [Test]
  public async Task Step_RunsInTheMaintenanceCycle_OnTheSystemClockWhenTheHostRegistersNoneAsync() {
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, new IntegrityGapTracker(), clock: false);

    await new VerifiedPlacementStep(NullLogger.Instance).RunAsync(new MaintenanceRunContext {
      Services = services,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = _now,
    });

    await Assert.That(transport.Published).IsEmpty().Because("no origin is audited, so nothing is asked");
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheStepAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<VerifiedPlacementStep>().Count()).IsEqualTo(1)
      .Because("turnkey: verified placement runs in every maintenance cycle unless switched off");
  }

  // ── the receptor's hooks ─────────────────────────────

  [Test]
  public async Task Settlement_ReadsTheStoreOnlyForAWindowedTypeRecheckWithARequestId_AndOnlyWithAStoreAsync() {
    await using var none = new ServiceCollection().BuildServiceProvider();
    await using var withStore = _services(new StreamIntegrityOptions(), null, null);
    var verification = _manifest() with { Recheck = true, Level = ManifestLevel.Types, ComputedThrough = 20, RequestId = TrackedGuid.New().Value };

    foreach (var notOne in new[] {
               verification with { Recheck = false }, verification with { Level = ManifestLevel.Streams },
               verification with { ComputedThrough = null }, verification with { RequestId = null } }) {
      await Assert.That(await VerifiedPlacementSettlement.TrySettleAsync(withStore, new StreamIntegrityOptions(), notOne,
        NullLogger.Instance, CancellationToken.None)).IsFalse();
    }
    await Assert.That(await VerifiedPlacementSettlement.TrySettleAsync(none, new StreamIntegrityOptions(), verification,
      NullLogger.Instance, CancellationToken.None)).IsFalse().Because("without a store connection nothing is settled");
    await Assert.That(await VerifiedPlacementSettlement.TrySettleAsync(withStore, new StreamIntegrityOptions(),
        verification with { SinceSequence = null, ChunkCount = 2 }, NullLogger.Instance, CancellationToken.None))
      .IsTrue().Because("only verified placement asks a windowed type-level re-check, so an answer to no outstanding ask "
        + "(settled already, or replaced) is dropped, never compared as an audit window");
    await VerifiedPlacementSettlement.RecordProofsAsync(none, verification, [new StreamDigest { EventType = TYPE, StreamId = Guid.Empty, DigestLo = 1, DigestHi = 2, EventCount = 1 }], NullLogger.Instance,
      CancellationToken.None);
    await VerifiedPlacementSettlement.RecordProofsAsync(withStore, verification, [], NullLogger.Instance, CancellationToken.None);
    // On the system clock, an answer to no ask is dropped, and a bucket holding no event answered unknown proves nothing.
    await using var systemClock = _services(new StreamIntegrityOptions(), null, null, clock: false);
    await Assert.That(await VerifiedPlacementSettlement.TrySettleAsync(systemClock, new StreamIntegrityOptions(), verification,
      NullLogger.Instance, CancellationToken.None)).IsTrue();
    await VerifiedPlacementSettlement.RecordProofsAsync(systemClock, verification,
      [new StreamDigest { EventType = TYPE, StreamId = Guid.Empty, DigestLo = 1, DigestHi = 2, EventCount = 1 }], NullLogger.Instance,
      CancellationToken.None);
  }

  [Test]
  public async Task Settlement_OfAnAskWithNothingLeftToPlace_IsSettledQuietlyAsync() {
    await using var conn = await _openAsync();
    var lane = await _provenLaneAsync(conn);
    var request = await _askAsync(conn, lane, epoch: 1, [lane.Between11And14]);
    await _execAsync(conn, $"UPDATE wh_event_store SET origin_commit_sequence = 13 WHERE event_id = '{lane.Between11And14}'");
    await using var services = _services(new StreamIntegrityOptions(), null, null);
    var answer = _manifest() with {
      OriginServiceId = lane.Origin,
      Recheck = true,
      Level = ManifestLevel.Types,
      SinceSequence = 10,
      ComputedThrough = 20,
      RequestId = request,
      ChunkCount = 1,
    };

    await Assert.That(await VerifiedPlacementSettlement.TrySettleAsync(services, new StreamIntegrityOptions(), answer,
      NullLogger.Instance, CancellationToken.None)).IsTrue().Because("it answered a verification ask, so it is compared no further");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placement_asks")).IsEqualTo(0L);
  }

  // ── the lane every test starts from ─────────────────────────────

  private sealed record Lane(Guid Origin, Guid Stream, Guid Filler, long StreamLo, long StreamHi, long FillerLo, long FillerHi,
    Guid Between11And14, Guid Between14And23);

  /// <summary>The received lane described on the class, its epochs 0 to 2 closed.</summary>
  private static async Task<Lane> _laneAsync(NpgsqlConnection conn) {
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    _ = await _insertAsync(conn, origin, stream, TYPE, 1, position: 11);
    var between11And14 = await _insertAsync(conn, origin, stream, TYPE, 2, position: null);
    _ = await _insertAsync(conn, origin, stream, TYPE, 3, position: 14);
    var between14And23 = await _insertAsync(conn, origin, stream, TYPE, 4, position: null);
    _ = await _insertAsync(conn, origin, stream, TYPE, 5, position: 23);
    var once = await _insertAsync(conn, origin, stream, TYPE, 6, position: null);
    _ = await _insertAsync(conn, origin, stream, TYPE, 7, position: 24);
    var last = await _insertAsync(conn, origin, stream, TYPE, 8, position: null);
    await _unknownAsync(conn, between11And14, BOUND);
    await _unknownAsync(conn, between14And23, BOUND);
    await _unknownAsync(conn, once, 1);
    await _unknownAsync(conn, last, BOUND);
    var filler = TrackedGuid.New().Value;
    var version = 1;
    foreach (var position in new long[] { 1, 2, 12, 31 }) {
      _ = await _insertAsync(conn, origin, filler, TYPE, version++, position);
    }
    await _foldStreamAsync(conn, stream);
    await _foldStreamAsync(conn, filler);
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
    await Assert.That(await _scalarAsync(conn, $"SELECT closed_through_epoch FROM wh_digest_epoch_frontiers WHERE origin_service_id = '{origin}'"))
      .IsEqualTo(2L).Because("precondition: epochs 0 to 2 of the lane are sealed");
    var (lo, hi) = await _storedBucketAsync(conn, origin, stream);
    var (flo, fhi) = await _storedBucketAsync(conn, origin, filler);
    return new Lane(origin, stream, filler, lo, hi, flo, fhi, between11And14, between14And23);
  }

  private static async Task<Lane> _provenLaneAsync(NpgsqlConnection conn) {
    var lane = await _laneAsync(conn);
    await Assert.That(await _recordProofAsync(conn, lane.Origin, lane.Stream, lane.StreamLo, lane.StreamHi)).IsEqualTo(1);
    return lane;
  }

  private static async Task<Lane> _placedLaneAsync(NpgsqlConnection conn) {
    var lane = await _provenLaneAsync(conn);
    var request = await _askAsync(conn, lane, epoch: 1, [lane.Between11And14]);
    var (lo, hi, count) = await _originEpochDigestAsync(conn, lane, 1, [lane.Between11And14]);
    await Assert.That(await _settleAsync(conn, request, lane.Origin, 10, 20, lo, hi, count)).IsEqualTo(("placed", 1));
    return lane;
  }

  // ── helpers ─────────────────────────────

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

  /// <summary>A step's or a comparison's services; <paramref name="clock"/> false leaves the system clock.</summary>
  private ServiceProvider _services(StreamIntegrityOptions options, IntegrityWireTransport? transport, IntegrityGapTracker? tracker,
      bool clock = true) {
    var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(options));
    if (clock) {
      services.AddSingleton<TimeProvider>(new IntegrityServiceNode.FixedClock(_now));
    }
    if (transport is not null) {
      services.AddSingleton<ITransport>(transport);
      services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()));
      services.AddSingleton<IServiceInstanceProvider>(new IntegrityWireInstance("consumer-svc"));
      var consumerOptions = new TransportConsumerOptions();
      consumerOptions.Destinations.Add(new TransportDestination("consumer.inbox"));
      services.AddSingleton(consumerOptions);
    }
    if (tracker is not null) {
      services.AddSingleton(tracker);
    }
    return services.BuildServiceProvider();
  }

  private static RequestIntegrityManifest _ask((IMessageEnvelope Envelope, TransportDestination Destination, string? EnvelopeType) published) =>
    (RequestIntegrityManifest)JsonSerializer.Deserialize(
      ((MessageEnvelope<JsonElement>)published.Envelope).Payload.GetRawText(),
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(RequestIntegrityManifest)))!;

  private static IntegrityManifest _manifest() => new() {
    ManifestStreamId = TrackedGuid.New().Value,
    OriginServiceId = TrackedGuid.New().Value,
    OriginServiceName = "origin-svc",
  };

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid origin, Guid stream, string type, int version, long? position) {
    var id = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, flags,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence)
      VALUES (@id, @s, @s, 'SagaItem', @v, @t, jsonb_build_object('t', @te::text), 0, NULL, TIMESTAMPTZ '2026-10-01 00:00:00+00', @o, @p)
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("v", version);
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.AddWithValue("te", TENANT);
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Bigint) { Value = (object?)position ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static Task _unknownAsync(NpgsqlConnection conn, Guid eventId, int answers) => _execAsync(conn,
    $"INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers) SELECT event_id, origin_service_id, NOW(), {answers} FROM wh_event_store WHERE event_id = '{eventId}'");

  /// <summary>The stream's buckets as the emit chain keeps them: every event of each (lane, tenant, type) folded.</summary>
  private static Task _foldStreamAsync(NpgsqlConnection conn, Guid stream) => _execAsync(conn, $"""
    DELETE FROM wh_stream_digests WHERE stream_id = '{stream}';
    INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at)
    SELECT es.origin_service_id, COALESCE(es.scope ->> 't', ''), es.event_type, es.stream_id,
           bit_xor(_wh_digest_lane(es.event_id, 0)), bit_xor(_wh_digest_lane(es.event_id, 1)), count(*), NOW() - INTERVAL '30 days'
    FROM wh_event_store es WHERE es.stream_id = '{stream}' GROUP BY 1, 2, 3, 4
    """);

  private static async Task<(long Lo, long Hi)> _storedBucketAsync(NpgsqlConnection conn, Guid origin, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT digest_lo, digest_hi FROM wh_stream_digests WHERE origin_service_id = @o AND stream_id = @s";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("s", stream);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<int> _recordProofAsync(NpgsqlConnection conn, Guid origin, Guid stream, long lo, long hi) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_verified_placement_record_proofs(@o, ARRAY[@te], ARRAY[@t], ARRAY[@s], ARRAY[@lo], ARRAY[@hi], @now)";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("te", TENANT);
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue(nameof(lo), lo);
    cmd.Parameters.AddWithValue(nameof(hi), hi);
    cmd.Parameters.AddWithValue("now", _now);
    return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<List<string>> _unprovenTypesAsync(NpgsqlConnection conn, Guid origin, DateTimeOffset now) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type FROM wh_verified_placement_unproven_types(@o, @b, @before, @now, 100)";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("b", BOUND);
    cmd.Parameters.AddWithValue("before", now.AddDays(-1));
    cmd.Parameters.AddWithValue(nameof(now), now);
    var types = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      types.Add(reader.GetString(0));
    }
    return types;
  }

  private sealed record Candidate(string Tenant, string Type, long Epoch, long Width, Guid[] EventIds);

  private static async Task<List<Candidate>> _candidatesAsync(NpgsqlConnection conn, Guid origin, DateTimeOffset? failedBefore = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT scope_tenant, event_type, epoch_id, epoch_width, event_ids
      FROM wh_verified_placement_candidates(@o, @b, @settled, @asked, @failed, 100)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("b", BOUND);
    cmd.Parameters.AddWithValue("settled", _now);
    cmd.Parameters.AddWithValue("asked", _now.AddMinutes(-30));
    cmd.Parameters.AddWithValue("failed", failedBefore ?? _now.AddDays(-1));
    var rows = new List<Candidate>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(new Candidate(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetFieldValue<Guid[]>(4)));
    }
    return rows;
  }

  private static async Task<Guid> _askAsync(NpgsqlConnection conn, Lane lane, long epoch, Guid[] events) {
    var request = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_verified_placement_ask(@r, @o, @te, @t, @e, 10, @ids, @now)";
    cmd.Parameters.AddWithValue("r", request);
    cmd.Parameters.AddWithValue("o", lane.Origin);
    cmd.Parameters.AddWithValue("te", TENANT);
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue("e", epoch);
    cmd.Parameters.AddWithValue("ids", events);
    cmd.Parameters.AddWithValue("now", _now);
    await cmd.ExecuteScalarAsync();
    return request;
  }

  private static Task<(string Outcome, int Placed)?> _settleAsync(NpgsqlConnection conn, Guid request, Guid origin, long since,
      long until, long lo, long hi, int count) =>
    _settleAsync(conn, request, origin, since, until, [(TENANT, TYPE, lo, hi, count)], whole: true);

  /// <summary>Settles an answer carrying the given (tenant, type) digests; <paramref name="whole"/> false is one chunk of
  /// several.</summary>
  private static async Task<(string Outcome, int Placed)?> _settleAsync(NpgsqlConnection conn, Guid request, Guid origin, long since,
      long until, (string Tenant, string Type, long Lo, long Hi, int Count)[] digests, bool whole) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT outcome, placed FROM wh_verified_placement_settle(@r, @o, @since, @until, @te, @ty, @lo, @hi, @n, @whole, 0, @now)";
    cmd.Parameters.AddWithValue("r", request);
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue(nameof(since), since);
    cmd.Parameters.AddWithValue(nameof(until), until);
    cmd.Parameters.AddWithValue("te", digests.Select(d => d.Tenant).ToArray());
    cmd.Parameters.AddWithValue("ty", digests.Select(d => d.Type).ToArray());
    cmd.Parameters.AddWithValue("lo", digests.Select(d => d.Lo).ToArray());
    cmd.Parameters.AddWithValue("hi", digests.Select(d => d.Hi).ToArray());
    cmd.Parameters.AddWithValue("n", digests.Select(d => d.Count).ToArray());
    cmd.Parameters.AddWithValue(nameof(whole), whole);
    cmd.Parameters.AddWithValue("now", _now);
    await using var reader = await cmd.ExecuteReaderAsync();
    return await reader.ReadAsync() ? (reader.GetString(0), reader.GetInt32(1)) : null;
  }

  /// <summary>What the origin answers for the epoch: this service's fold of it now, with the given events in it.</summary>
  private static async Task<(long Lo, long Hi, int Count)> _originEpochDigestAsync(NpgsqlConnection conn, Lane lane, long epoch, Guid[] placed) {
    var (lo, hi, count) = await _windowAsync(conn, lane.Origin, epoch * 10, (epoch + 1) * 10);
    foreach (var id in placed) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT _wh_digest_lane(@e, 0), _wh_digest_lane(@e, 1)";
      cmd.Parameters.AddWithValue("e", id);
      await using var reader = await cmd.ExecuteReaderAsync();
      await reader.ReadAsync();
      lo ^= reader.GetInt64(0);
      hi ^= reader.GetInt64(1);
      count++;
    }
    return (lo, hi, count);
  }

  private static async Task<(long Lo, long Hi, int Count)> _windowAsync(NpgsqlConnection conn, Guid origin, long since, long until) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(bit_xor(digest_lo), 0), COALESCE(bit_xor(digest_hi), 0), COALESCE(SUM(event_count), 0)::int
      FROM compute_type_digests_epoch_window(@o, ARRAY[@t], @since, @until, NOW(), 0)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue(nameof(since), since);
    cmd.Parameters.AddWithValue(nameof(until), until);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2));
  }

  private static Task<long> _heldCountAsync(NpgsqlConnection conn, Guid origin) =>
    _scalarAsync(conn, $"SELECT COALESCE(SUM(event_count), 0) FROM wh_unsequenced_received_type_digests('{origin}', ARRAY['{TYPE}'], INTERVAL '0')");

  private static Task<string> _heldAnswerAsync(NpgsqlConnection conn, Guid origin) => _textAsync(conn,
    $"SELECT COALESCE(string_agg(scope_tenant || ':' || digest_lo || ':' || digest_hi || ':' || event_count, ',' ORDER BY scope_tenant), '') FROM wh_unsequenced_received_type_digests('{origin}', ARRAY['{TYPE}'], INTERVAL '0')");

  private static Task<string> _heldFoldOfTheRowsAsync(NpgsqlConnection conn, Guid origin) => _textAsync(conn, $"""
    SELECT COALESCE(string_agg(t || ':' || lo || ':' || hi || ':' || n, ',' ORDER BY t), '') FROM (
      SELECT COALESCE(es.scope ->> 't', '') AS t, bit_xor(_wh_digest_lane(es.event_id, 0)) AS lo,
             bit_xor(_wh_digest_lane(es.event_id, 1)) AS hi, count(*) AS n
      FROM wh_event_store es
      WHERE es.origin_service_id = '{origin}' AND es.origin_commit_sequence IS NULL AND es.event_type = '{TYPE}'
        AND COALESCE(es.flags, 0) & 256 = 0
        AND NOT EXISTS (SELECT 1 FROM wh_verified_placements p WHERE p.event_id = es.event_id)
      GROUP BY 1) x
    """);

  private static Task<long> _unwindowedCountAsync(NpgsqlConnection conn, Guid origin) =>
    _scalarAsync(conn, $"SELECT COALESCE(SUM(event_count), 0) FROM compute_type_digests_epoch('{origin}', ARRAY['{TYPE}'], NOW(), 0)");

  private static Task<long> _eligibleCountAsync(NpgsqlConnection conn, Guid origin) =>
    _scalarAsync(conn, $"SELECT count(*) FROM wh_event_store WHERE origin_service_id = '{origin}' AND event_type = '{TYPE}'");

  private static Task<long> _sealedCountAsync(NpgsqlConnection conn, Guid origin, long epoch) =>
    _scalarAsync(conn, $"SELECT COALESCE(SUM(event_count), 0) FROM wh_digest_epochs WHERE origin_service_id = '{origin}' AND epoch_id = {epoch}");

  private static async Task<bool> _foldIsFreshAsync(NpgsqlConnection conn, Guid origin, long epoch) =>
    await _textAsync(conn, $"""
      SELECT ((SELECT array_agg((de.scope_tenant, de.event_type, de.digest_lo, de.digest_hi, de.event_count)::text ORDER BY de.scope_tenant, de.event_type)
               FROM wh_digest_epochs de WHERE de.origin_service_id = '{origin}' AND de.epoch_id = {epoch})
              IS NOT DISTINCT FROM
              (SELECT array_agg((b.b_tenant, b.b_type, b.b_lo, b.b_hi, b.b_cnt)::text ORDER BY b.b_tenant, b.b_type)
               FROM _wh_epoch_buckets('{origin}', {epoch}, 10) b))::text
      """) == "true";

  /// <summary>Everything a placement could move: the epochs, the windows, the held totals, the placements, the seal and
  /// the ledger.</summary>
  private static Task<string> _snapshotAsync(NpgsqlConnection conn, Guid origin) => _textAsync(conn, $"""
    SELECT concat_ws(' | ',
      (SELECT string_agg(epoch_id || ':' || digest_lo || ':' || digest_hi || ':' || event_count, ',' ORDER BY epoch_id, event_type)
       FROM wh_digest_epochs WHERE origin_service_id = '{origin}'),
      (SELECT string_agg(digest_lo || ':' || digest_hi || ':' || event_count, ',') FROM compute_type_digests_epoch_window('{origin}', NULL, 0, 40, NOW(), 0)),
      (SELECT string_agg(digest_lo || ':' || digest_hi || ':' || event_count, ',') FROM wh_unsequenced_received_type_digests('{origin}', ARRAY['{TYPE}'], INTERVAL '0')),
      (SELECT count(*) FROM wh_verified_placements)::text,
      -- The held totals with their pending changes: what the held fold answers, however much of the log is folded yet.
      (SELECT COALESCE(bit_xor(lo), 0) || ':' || COALESCE(bit_xor(hi), 0) || ':' || COALESCE(SUM(n), 0) FROM (
         SELECT t.digest_lo AS lo, t.digest_hi AS hi, t.event_count AS n FROM wh_unsequenced_digest_totals t WHERE t.origin_service_id = '{origin}'
         UNION ALL
         SELECT c.digest_lo, c.digest_hi, c.event_count FROM wh_unsequenced_digest_changes c WHERE c.origin_service_id = '{origin}') h),
      (SELECT count(*) FROM wh_integrity_seals)::text,
      (SELECT count(*) FROM wh_integrity_ledger)::text)
    """);

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    var value = await cmd.ExecuteScalarAsync();
    return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await using var reader = await cmd.ExecuteReaderAsync();
    do {
      while (await reader.ReadAsync()) {
        // Drained: run for its effect.
      }
    } while (await reader.NextResultAsync());
  }
}
