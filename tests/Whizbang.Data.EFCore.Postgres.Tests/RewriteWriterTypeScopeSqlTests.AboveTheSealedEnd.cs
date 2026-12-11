// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3046: the writers that move events into or out of this service's own lane, or change how they count, without a range
/// refold (they refold the sealed epochs they touched, or leave it to the commit's refold) recorded nothing for the part of
/// their change above the lane's sealed end, which no epoch fold describes: a consumer sealed above it kept a seal over
/// history that had changed. Each test changes two events of <see cref="MOVED"/> above the sealed end (20), at 23 and 27,
/// through the writer's own entry point, and asserts the answer names exactly [23, 24) and [27, 28) of that type, that a
/// consumer of it sealed through 40 re-verifies those two positions and keeps the rest, and that a consumer of
/// <see cref="OTHER"/> keeps its seal.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1254_ALocalLaneChangeAboveTheSealedEndIsRecorded.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1285_TheRedeliveryReconcilesRecordTheEventsThatLeftThisServicesLane.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
public partial class RewriteWriterTypeScopeSqlTests {
  private const string MOVED = "Contracts.EntryMoved, Contracts";
  private static readonly string[] _oneKey = ["k", "k"];

  [Test]
  [Arguments("SELECT * FROM wh_adopt_redelivered_origin($1, $2, $3)")]
  [Arguments("SELECT * FROM wh_reconcile_redelivered_bundle_by_first_hop($1, NULL, $2, $3)")]
  [Arguments("SELECT * FROM wh_reconcile_redelivered_bundle_counting_satisfied($1, NULL, $2, $3)")]
  [Arguments("SELECT * FROM wh_reconcile_redelivered_bundles(ARRAY[$1]::uuid[], ARRAY[NULL]::text[], ARRAY[1, 1], $2, $3)")]
  [Arguments("SELECT * FROM wh_reconcile_redelivered_bundles_counting_satisfied(ARRAY[$1]::uuid[], ARRAY[NULL]::text[], ARRAY[1, 1], $2, $3)")]
  public async Task RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync(string reconcile) {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    // Stored here without an origin, above the sealed end; their origin redelivers them and takes them into its lane.
    var moved = new[] { await _insertFoldedAsync(conn, MOVED, 23), await _insertFoldedAsync(conn, MOVED, 27) };
    var since = await _generationAsync(conn);

    await _execAsync(conn, reconcile, TrackedGuid.New().Value, moved, new long[] { 100, 101 });

    await _assertTheMovedPositionsAreReVerifiedAsync(conn, since, "the events at 23 and 27 left this service's lane");
  }

  [Test]
  public async Task Reattribution_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    _ = await _insertFoldedAsync(conn, MOVED, 23);
    _ = await _insertFoldedAsync(conn, MOVED, 27);
    var since = await _generationAsync(conn);
    var coordinator = _coordinator();
    var window = (await coordinator.GetOriginReattributionWindowAsync("fingerprint-3046", 100))!;

    // The type is another service's: its events stored here without an origin take their owner as origin.
    _ = await coordinator.ReattributeOriginsAsync(new OriginReattributionBatch {
      AfterCommitSequence = window.AfterCommitSequence,
      ThroughCommitSequence = window.ThroughCommitSequence,
      Targets = [new() { EventType = MOVED, OwnerServiceId = TrackedGuid.New().Value, OwnerServiceName = "owner-svc" }],
    });

    await _assertTheMovedPositionsAreReVerifiedAsync(conn, since, "the events at 23 and 27 left this service's lane for their owner's");
  }

  [Test]
  public async Task ReturnToThisServicesLane_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    // Written here, but held under another origin's lane; that origin proves it holds them as received from this service.
    var origin = TrackedGuid.New().Value;
    var returned = new[] {
      await _insertFoldedAsync(conn, MOVED, 23, origin), await _insertFoldedAsync(conn, MOVED, 27, origin),
    };
    var since = await _generationAsync(conn);

    await _execAsync(conn, "SELECT wh_restore_proven_written_here($1, $2)", origin, returned);

    await _assertTheMovedPositionsAreReVerifiedAsync(conn, since, "the events at 23 and 27 joined this service's lane");
  }

  [Test]
  public async Task SupersedingHistoryWalk_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    // Two events of one key on one stream: once the type supersedes, the key counts once, at the older one's place.
    var stream = TrackedGuid.New().Value;
    var keyed = new[] { await _insertFoldedAsync(conn, MOVED, 23, stream: stream), await _insertFoldedAsync(conn, MOVED, 27, stream: stream) };
    var since = await _generationAsync(conn);

    await _execAsync(conn, "SELECT wh_type_history_ensure('superseding', $1, $2)", MOVED, MOVED.Split(',')[0]);
    await using (var tx = await conn.BeginTransactionAsync()) {
      await _execAsync(conn, "SELECT * FROM wh_type_history_begin('superseding', $1, $2, 10)", MOVED, MOVED.Split(',')[0]);
      await _execAsync(conn, "SELECT * FROM wh_superseding_history_apply($1, NULL, 27, 10, 2, $2, $3)",
        MOVED, keyed, _oneKey);
      await tx.CommitAsync();
    }
    await Assert.That(await _flagsAsync(conn, keyed[0]) & 128).IsEqualTo(128).Because("precondition: the walk stamped the key");

    await _assertTheMovedPositionsAreReVerifiedAsync(conn, since, "the key now counts once, at 23, and the event at 27 no more");
  }

  [Test]
  public async Task ALocalRowNote_LeavesOutWhatIsSealed_AndWhatNoFoldCountsAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var counted = await _insertFoldedAsync(conn, MOVED, 23);
    var ephemeral = await _insertAsync(conn, MOVED, 24);
    await _execAsync(conn, "UPDATE wh_event_store SET flags = 8 WHERE event_id = $1", ephemeral);
    var received = await _insertFoldedAsync(conn, MOVED, 28, TrackedGuid.New().Value);
    var sealedEvent = (await _idsAtAsync(conn, 1))[0];
    var since = await _generationAsync(conn);

    await _noteAndBumpAsync(conn, [sealedEvent, counted, ephemeral, received]);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    var recorded = rewrite?.Scope?.Ranges?.Select(r => $"{r.EventType ?? "(unknown)"} [{r.From}, {r.Until})").ToList() ?? [];
    await Assert.That(recorded).IsEquivalentTo([$"{MOVED} [23, 24)"])
      .Because("a sealed position is the refold's to record, an ephemeral event is counted by no fold, and a received one "
        + "is not this service's lane: " + string.Join(", ", recorded));
  }

  [Test]
  public async Task ALocalRowNote_OfNoRow_OrWithNothingSealed_RecordsAsMuchAsChangedAsync() {
    await using var conn = await _openAsync();
    // No epoch sealed yet: the whole lane is above the sealed end.
    var early = await _insertFoldedAsync(conn, MOVED, 3);
    var since = await _generationAsync(conn);

    await _noteAndBumpAsync(conn, []);
    await Assert.That(await _generationAsync(conn)).IsEqualTo(since).Because("a note of no row records nothing to bump");

    await _noteAndBumpAsync(conn, [early]);
    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    var recorded = rewrite?.Scope?.Ranges?.Select(r => $"{r.EventType ?? "(unknown)"} [{r.From}, {r.Until})").ToList() ?? [];
    await Assert.That(recorded).IsEquivalentTo([$"{MOVED} [3, 4)"])
      .Because("with no sealed epoch, every position is above the sealed end: " + string.Join(", ", recorded));
  }

  private static async Task _noteAndBumpAsync(NpgsqlConnection conn, Guid[] ids) {
    await using var tx = await conn.BeginTransactionAsync();
    await _execAsync(conn, "SELECT _wh_note_local_rows_rewritten($1)", (object)ids);
    await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
    await tx.CommitAsync();
  }

  /// <summary>
  /// The answer since <paramref name="since"/> names exactly [23, 24) and [27, 28) of <see cref="MOVED"/>; a consumer of
  /// it sealed through 40 lowers its seal to 23 and keeps what lies between and above; a consumer of
  /// <see cref="OTHER"/> keeps its seal.
  /// </summary>
  private async Task _assertTheMovedPositionsAreReVerifiedAsync(NpgsqlConnection conn, long since, string because) {
    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    var recorded = rewrite?.Scope?.Ranges?.Select(r => $"{r.EventType ?? "(unknown)"} [{r.From}, {r.Until})").ToList() ?? [];
    await Assert.That(recorded).IsEquivalentTo([$"{MOVED} [23, 24)", $"{MOVED} [27, 28)"])
      .Because($"{because}: a consumer sealed above them must re-verify exactly those positions of that type; recorded: "
        + (recorded.Count == 0 ? "nothing" : string.Join(", ", recorded)));

    var origin = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at, origin_generation)
      VALUES ($1, 40, NOW(), $2)
      """, origin, since);
    var answer = new IntegrityManifest {
      ManifestStreamId = origin,
      OriginServiceId = origin,
      OriginServiceName = "origin",
      RewrittenSinceGeneration = since,
      RewrittenFrom = rewrite?.RewrittenFrom,
      RewriteScope = rewrite?.Scope,
    };
    static bool Counts(string type) => type == MOVED;
    var guard = new IntegrityHistoryRewrite(since, IntegrityManifestReceptor.RewriteFloorFor(answer, Counts)) {
      Ranges = IntegrityManifestReceptor.RewriteRangesFor(answer, Counts),
    };
    var coordinator = _coordinator();

    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, await _generationAsync(conn), guard)).IsFalse()
      .Because("the round in flight was asked before the change");
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(23L)
      .Because("the consumer re-verifies from the first position that changed, and from nothing lower");
    await Assert.That(await _keptAsync(conn, origin)).IsEqualTo("24-27,28-40")
      .Because("everything else it verified is kept, and taken back once the two positions are verified again");
    await _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(conn, since);
  }

  private static async Task<Guid> _insertFoldedAsync(NpgsqlConnection conn, string type, long commitSequence, Guid? origin = null,
      Guid? stream = null) {
    var id = await _insertAsync(conn, type, commitSequence, origin, stream);
    await EmitChainDigestFold.FoldAsync(conn, id);
    return id;
  }
}
