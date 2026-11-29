// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2657: the origin's proof that an event was written here, against the real functions of migration 792. The asker's
/// candidates are its events under the origin in its surplus buckets; the origin names which of them it holds as received
/// from the asker; the asker returns exactly those to its local lane through the move 599's walk uses. Events are written
/// through the real outbox emit chain and misattributed as the old passes did (the helpers of the 599 suite).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/792_AnOriginsProofReturnsEventsWrittenHere.sql</code-under-test>
/// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
public partial class WrittenHereOriginRestorationSqlTests {
  [Test]
  public async Task SurplusCandidates_AreTheEventsUnderTheOrigin_InItsSurplusBucketsOnly_BoundedAsync() {
    await using var conn = await _openAsync();
    var first = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var second = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var deficitStream = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var otherOrigin = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    await _misattributeAsync(conn, first, _billing, 7);
    await _misattributeAsync(conn, second, _billing, 8);
    await _misattributeAsync(conn, deficitStream, _billing, 9);
    await _misattributeAsync(conn, otherOrigin, TrackedGuid.New().Value, 3);
    var surplusA = await _streamOfAsync(conn, first);
    var surplusB = await _streamOfAsync(conn, second);
    var deficit = await _streamOfAsync(conn, deficitStream);
    var elsewhere = await _streamOfAsync(conn, otherOrigin);
    await _ledgerRowAsync(conn, surplusA, isDeficit: false, deficitEvents: -1);
    await _ledgerRowAsync(conn, surplusB, isDeficit: false, deficitEvents: -1);
    await _ledgerRowAsync(conn, deficit, isDeficit: true, deficitEvents: 1);
    await _ledgerRowAsync(conn, elsewhere, isDeficit: false, deficitEvents: -1);
    var coordinator = _efCoordinator();
    IntegrityRepairLedger.DivergenceKey[] keys = [
      new(_billing, TENANT, REACTION_TYPE, surplusA), new(_billing, TENANT, REACTION_TYPE, surplusB),
      new(_billing, TENANT, REACTION_TYPE, deficit), new(_billing, TENANT, REACTION_TYPE, elsewhere)];

    var all = await coordinator.IntegritySurplusCandidatesAsync(_billing, keys, limit: 10);
    var bounded = await coordinator.IntegritySurplusCandidatesAsync(_billing, keys, limit: 1);

    await Assert.That(all).IsEquivalentTo([first, second])
      .Because("only the origin's events in its surplus buckets may have been written here; a deficit's are its own");
    await Assert.That(bounded.Count).IsEqualTo(1).Because("the request is bounded");
    await Assert.That(await coordinator.IntegritySurplusCandidatesAsync(_billing, [], limit: 10)).IsEmpty();
    await Assert.That(await coordinator.IntegritySurplusCandidatesAsync(_billing, keys, limit: 0)).IsEmpty();
  }

  [Test]
  public async Task HeldAsReceivedFrom_NamesOnlyTheEventsReceivedFromTheAsker_AmongThoseItAskedAboutAsync() {
    // This store plays the origin: one event received from the asker, one from a third service, one its own.
    await using var conn = await _openAsync();
    var asker = TrackedGuid.New().Value;
    var fromAsker = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var fromAnother = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var own = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var notAsked = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    await _misattributeAsync(conn, fromAsker, asker, 4);
    await _misattributeAsync(conn, fromAnother, TrackedGuid.New().Value, 5);
    await _misattributeAsync(conn, notAsked, asker, 6);
    var coordinator = _efCoordinator();

    var named = await coordinator.IntegrityHeldAsReceivedFromAsync(asker, [fromAsker, fromAnother, own, TrackedGuid.New().Value]);

    await Assert.That(named).IsEquivalentTo([fromAsker])
      .Because("only an event this store holds as received from the asker proves the asker wrote it");
    await Assert.That(await coordinator.IntegrityHeldAsReceivedFromAsync(asker, [])).IsEmpty();
    await Assert.That(await coordinator.IntegrityHeldAsReceivedFromAsync(Guid.Empty, [own])).IsEmpty()
      .Because("the empty id is no service: this store's own events are never named for it");
  }

  [Test]
  public async Task RestoreProven_ReturnsTheNamedRows_WithTheirBookkeeping_AndNoOtherAsync() {
    await using var conn = await _openAsync();
    await _settingAsync(conn, WRITE_FORM, "Slim");   // no first hop recorded anywhere: 599's walk cannot prove it
    var proven = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var received = await _emitHereAsync(conn, StoredMetadataCorpus.Billing);
    await _misattributeAsync(conn, proven, _billing, 7);
    await _misattributeAsync(conn, received, _billing, 8);
    var stream = await _streamOfAsync(conn, proven);
    await _ledgerRowAsync(conn, stream, isDeficit: false, deficitEvents: -1, attempts: 3);

    var moved = await _efCoordinator().IntegrityRestoreProvenWrittenHereAsync(_billing, [proven]);

    await Assert.That(moved).IsEqualTo(1);
    await Assert.That(await _originOfAsync(conn, proven)).IsEqualTo(((Guid?)null, (long?)null))
      .Because("the origin named it as received from this service, so it was written here");
    await Assert.That(await _originOfAsync(conn, received)).IsEqualTo(((Guid?)_billing, (long?)8L))
      .Because("only the named rows move");
    await Assert.That(await _bucketsMatchingTheStoreAsync(conn, Guid.Empty, stream)).IsEqualTo(1L)
      .Because("its digest joined the local lane through the shared fold");
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT count(*) FROM wh_stream_digests WHERE origin_service_id = $1 AND stream_id = $2", _billing, stream)).IsEqualTo(0L)
      .Because("the origin's emptied bucket is removed");
    await Assert.That(await _scalarAsync<int>(conn,
      "SELECT repair_attempts FROM wh_integrity_ledger WHERE stream_id = $1", stream)).IsEqualTo(0)
      .Because("the bucket changed on this side, so its ladder starts afresh and the next comparison judges it");
  }

  [Test]
  public async Task RestoreProven_ARowUnderAnotherOrigin_OrAlreadyLocal_IsLeftAsync() {
    await using var conn = await _openAsync();
    var underAnother = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var local = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    var other = TrackedGuid.New().Value;
    await _misattributeAsync(conn, underAnother, other, 7);
    var coordinator = _efCoordinator();

    var moved = await coordinator.IntegrityRestoreProvenWrittenHereAsync(_billing, [underAnother, local]);

    await Assert.That(moved).IsEqualTo(0).Because("an origin's answer proves only the events stored under that origin");
    await Assert.That(await _originOfAsync(conn, underAnother)).IsEqualTo(((Guid?)other, (long?)7L));
    await Assert.That(await coordinator.IntegrityRestoreProvenWrittenHereAsync(_billing, [])).IsEqualTo(0);
    await Assert.That(await coordinator.IntegrityRestoreProvenWrittenHereAsync(Guid.Empty, [underAnother])).IsEqualTo(0)
      .Because("the local lane is not an origin");
  }

  [Test]
  public async Task TheProofsCalls_UnderTheCoordinatorGate_AnswerAsWithoutItAsync() {
    // The gate a host may set bounds the coordinator's concurrent statements; each of the proof's calls takes it.
    await using var conn = await _openAsync();
    var proven = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    await _misattributeAsync(conn, proven, _billing, 7);
    var stream = await _streamOfAsync(conn, proven);
    await _ledgerRowAsync(conn, stream, isDeficit: false, deficitEvents: -1);
    var ctx = CreateDbContext();
    _proofContexts.Add(ctx);
    using var gate = new WorkCoordinatorGate(maxConcurrent: 1, logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkCoordinatorGate>.Instance);
    var gated = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(), gate: gate);

    var candidates = await gated.IntegritySurplusCandidatesAsync(_billing, [new(_billing, TENANT, REACTION_TYPE, stream)], limit: 10);
    var held = await gated.IntegrityHeldAsReceivedFromAsync(_billing, [proven]);
    var moved = await gated.IntegrityRestoreProvenWrittenHereAsync(_billing, [proven]);

    await Assert.That(candidates).IsEquivalentTo([proven]);
    await Assert.That(held).IsEquivalentTo([proven]).Because("this store holds it with the asked service as its origin");
    await Assert.That(moved).IsEqualTo(1);
  }

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _efCoordinator() {
    var ctx = CreateDbContext();
    _proofContexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
  }

  private readonly List<WorkCoordinationDbContext> _proofContexts = [];

  [After(Test)]
  public async Task DisposeProofContextsAsync() {
    foreach (var ctx in _proofContexts) {
      await ctx.DisposeAsync();
    }
  }

  private static Task _ledgerRowAsync(NpgsqlConnection conn, Guid stream, bool isDeficit, long deficitEvents, int attempts = 0) =>
    _executeAsync(conn, """
      INSERT INTO wh_integrity_ledger
        (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
         repair_attempts, is_deficit, deficit_events)
      SELECT COALESCE(origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid), @tenant, @type, @stream,
             1, 1, 0, 0, @attempts, @deficit, @events
      FROM wh_event_store WHERE stream_id = @stream LIMIT 1
      """, ("tenant", TENANT), ("type", REACTION_TYPE), ("stream", stream), ("attempts", attempts),
      ("deficit", isDeficit), ("events", deficitEvents));
}
