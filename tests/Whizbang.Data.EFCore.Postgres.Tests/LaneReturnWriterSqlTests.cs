// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3047: an event's first hop says which service wrote it, and the lane return never overrules it. This store plays the
/// consumer ("orders"); "billing" is an origin it knows from a checkpoint. The lane return (792, 1036) leaves under billing
/// an event billing wrote, even when billing named it as received from here (migration 1275); and events an earlier release
/// returned to the local lane go back to their writer together, in one rewrite of this store's history (migration 1276).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1275_AnEventAnotherServiceWroteStaysInItsLane.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1276_EventsAnotherServiceWroteLeaveTheLocalLaneTogether.sql</code-under-test>
/// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
public partial class WrittenHereOriginRestorationSqlTests {
  private const string STEP_TYPE = "MyApp.Billing.StepAssigned, MyApp";
  private const string STAGE_TYPE = "MyApp.Billing.StageStarted, MyApp";

  [Test]
  public async Task RestoreProven_AnEventWhoseFirstHopNamesTheOrigin_StaysUnderItAsync() {
    await using var conn = await _openAsync();
    await _knownOriginAsync(conn, _billing, StoredMetadataCorpus.Billing.ServiceName);
    var writtenThere = await _emitHereAsync(conn, StoredMetadataCorpus.Billing);
    var writtenHere = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    await _misattributeAsync(conn, writtenThere, _billing, 7);
    await _misattributeAsync(conn, writtenHere, _billing, 8);

    var moved = await _efCoordinator().IntegrityRestoreProvenWrittenHereAsync(_billing, [writtenThere, writtenHere]);

    await Assert.That(moved).IsEqualTo(1).Because("only the event this service wrote comes back to its lane");
    await Assert.That(await _originOfAsync(conn, writtenThere)).IsEqualTo(((Guid?)_billing, (long?)7L))
      .Because("its first hop names billing, which wrote it; billing holding a copy under this lane proves only that a copy went back");
    await Assert.That(await _originOfAsync(conn, writtenHere)).IsEqualTo(((Guid?)null, (long?)null));
  }

  [Test]
  public async Task ReturnToWriters_MovesEveryLocalRowItsFirstHopSaysAnotherServiceWrote_InOneRewriteAsync() {
    await using var conn = await _openAsync();
    await _knownOriginAsync(conn, _billing, StoredMetadataCorpus.Billing.ServiceName);
    await _settingAsync(conn, "integrity_epoch_width", "10");
    var step = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);
    var stage = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STAGE_TYPE);
    var own = await _emitAsAsync(conn, StoredMetadataCorpus.Orders, STEP_TYPE);
    await _sealLocalEpochsPastAsync(conn, await _sequenceOfAsync(conn, own));
    var before = await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_origin_rewrites");

    var returned = await _returnToWritersAsync(conn, [STEP_TYPE, STAGE_TYPE], 100);

    await Assert.That(returned).IsEquivalentTo([(STAGE_TYPE, _billing, 1), (STEP_TYPE, _billing, 1)]);
    await Assert.That(await _originOfAsync(conn, step)).IsEqualTo(((Guid?)_billing, (long?)null))
      .Because("billing wrote it, as its first hop says; billing fills its position when asked");
    await Assert.That(await _originOfAsync(conn, stage)).IsEqualTo(((Guid?)_billing, (long?)null));
    await Assert.That(await _originOfAsync(conn, own)).IsEqualTo(((Guid?)null, (long?)null)).Because("this service wrote it");
    await Assert.That(await _bucketsMatchingTheStoreAsync(conn, _billing, await _streamOfAsync(conn, step))).IsEqualTo(1L)
      .Because("its digest joined its writer's lane through the shared fold");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_origin_rewrites")).IsEqualTo(before + 1)
      .Because("both rows left this store's sealed history in one transaction: one rewrite");
    await Assert.That(await _scalarAsync<string[]>(conn,
      "SELECT rewritten_types FROM wh_integrity_origin_rewrites ORDER BY generation DESC LIMIT 1"))
      .IsEquivalentTo([STAGE_TYPE, STEP_TYPE]).Because("the rewrite names the types it moved, and only those");
    await Assert.That(await _scalarAsync<string>(conn, "SELECT COALESCE(string_agg(event_id::text, ','), '') FROM wh_event_store WHERE event_id = ANY($1) AND flags & 512 = 0",
      new[] { step, stage })).IsEqualTo(string.Empty).Because("a row moved on its first hop's word keeps the word (985)");

    await Assert.That(await _returnToWritersAsync(conn, [STEP_TYPE, STAGE_TYPE], 100)).IsEmpty()
      .Because("once returned, nothing is left to move");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_origin_rewrites")).IsEqualTo(before + 1)
      .Because("a pass that moves nothing rewrites nothing");
  }

  [Test]
  public async Task ReturnToWriters_ARowWrittenHereOrNamingNoKnownService_StaysAsync() {
    await using var conn = await _openAsync();
    var writtenHere = await _emitAsAsync(conn, StoredMetadataCorpus.Orders, STEP_TYPE);
    var unknownWriter = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);   // billing is not a known origin here
    await _settingAsync(conn, WRITE_FORM, "Slim");
    var noHop = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);

    var returned = await _returnToWritersAsync(conn, [STEP_TYPE, null!, REACTION_TYPE], 100);

    await Assert.That(returned).IsEmpty().Because("nothing says another known service wrote any of them");
    foreach (var id in new[] { writtenHere, unknownWriter, noHop }) {
      await Assert.That(await _originOfAsync(conn, id)).IsEqualTo(((Guid?)null, (long?)null));
    }
  }

  [Test]
  public async Task ReturnToWriters_StopsAtItsLimit_LowestPositionFirstAsync() {
    await using var conn = await _openAsync();
    await _knownOriginAsync(conn, _billing, StoredMetadataCorpus.Billing.ServiceName);
    var first = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);
    var second = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);
    var third = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);

    var returned = await _returnToWritersAsync(conn, [STEP_TYPE], 2);

    await Assert.That(returned).IsEquivalentTo([(STEP_TYPE, _billing, 2)]);
    await Assert.That((await _originOfAsync(conn, first)).Origin).IsEqualTo(_billing);
    await Assert.That((await _originOfAsync(conn, second)).Origin).IsEqualTo(_billing);
    await Assert.That((await _originOfAsync(conn, third)).Origin).IsNull().Because("the next pass takes it");
    await Assert.That(await _returnToWritersAsync(conn, [STEP_TYPE], 0)).IsEmpty().Because("a limit of zero moves nothing");
  }

  private static Task _knownOriginAsync(NpgsqlConnection conn, Guid origin, string name) =>
    _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, last_checkpoint_at) VALUES (@o, @n, NOW())
      ON CONFLICT (origin_service_id) DO UPDATE SET origin_service_name = EXCLUDED.origin_service_name
      """, ("o", origin), ("n", name));

  /// <summary>As <see cref="_emitHereAsync"/>, of <paramref name="type"/>, its first hop written by <paramref name="writer"/>.</summary>
  private static async Task<Guid> _emitAsAsync(NpgsqlConnection conn, ServiceInstanceInfo writer, string type) {
    var id = await _emitHereAsync(conn, writer);
    await _executeAsync(conn, "UPDATE wh_event_store SET event_type = @t WHERE event_id = @id", ("t", type), ("id", id));
    var stream = await _streamOfAsync(conn, id);
    await _executeAsync(conn, """
      DELETE FROM wh_stream_digests WHERE stream_id = @stream;
      SELECT _wh_fold_stream_digests(
        array_agg(COALESCE(origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
        array_agg(COALESCE(scope ->> 't', '')), array_agg(event_type), array_agg(stream_id), array_agg(event_id), 'fold', NOW())
      FROM wh_event_store WHERE stream_id = @stream;
      """, ("stream", stream));
    return id;
  }

  /// <summary>Writes events of this service's own until its head is two epochs past <paramref name="position"/>, then closes
  /// the local lane's epochs, so the epoch holding it is sealed.</summary>
  private async Task _sealLocalEpochsPastAsync(NpgsqlConnection conn, long position) {
    while (await _scalarAsync<long>(conn, "SELECT COALESCE(MAX(commit_sequence), 0) FROM wh_event_store") < ((position / 10) + 2) * 10) {
      _ = await _emitHereAsync(conn, StoredMetadataCorpus.Orders);
    }
    _ = await _efCoordinator().CloseDigestEpochsAsync(0, 100, CancellationToken.None);
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT closed_through_epoch FROM wh_digest_epoch_frontiers WHERE origin_service_id = '00000000-0000-0000-0000-000000000000'"))
      .IsGreaterThanOrEqualTo(position / 10).Because("precondition: the local epoch holding the rows is sealed");
  }

  private static async Task<List<(string Type, Guid Writer, int Count)>> _returnToWritersAsync(
      NpgsqlConnection conn, string[] types, int limit) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type, writer_service_id, returned_count FROM wh_integrity_return_to_writers($1, $2)";
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = types });
    cmd.Parameters.AddWithValue(limit);
    var rows = new List<(string, Guid, int)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetString(0), reader.GetGuid(1), reader.GetInt32(2)));
    }
    return rows;
  }
}
