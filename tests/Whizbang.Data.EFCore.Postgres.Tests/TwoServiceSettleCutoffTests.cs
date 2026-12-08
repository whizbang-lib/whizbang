// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2946: the real shape a read of live rows and logs found, across two services (<see cref="TwoServiceHarness"/>): a re-check of
/// a whole-history row is answered with the origin's whole-history fold of every stream of the type, and the consumer
/// compares each stream the answer names with its own whole-history fold. Both leave out events younger than the settle
/// window, but each side measured "younger" against its OWN clock at its OWN moment: the origin when it folded, the
/// consumer minutes later, when the answer's chunk reached its comparison. On a busy stream whose newest events were inside
/// the window when the origin folded and outside it when the consumer did, the consumer counted more than the origin
/// answered and recorded a surplus row (live: origin 1, local 7) that the next re-check healed: noise, extra re-checks
/// and repair traffic on every busy stream.
/// </summary>
/// <remarks>
/// The consumer's later moment is made deterministic by running its database clock two hours ahead (now() redefined in
/// its per-test database), which is exactly what a later comparison sees. Passes only when the busy stream gets
/// no row: both sides leave out the same events, those created after the origin's cutoff. The control is the stream whose
/// whole-history row drove the re-check, a real surplus, which stays.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceSettleCutoffTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.AgentMessageSent, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";

  [Test]
  public async Task AWholeHistoryRecheck_ComparedLaterThanTheOriginFolded_RecordsNothingForABusyStreamAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE],
      configure: o => o.AuditSettleWindowMinutes = 60);
    // The stream a whole-history row is open for: the consumer holds one event the origin never held (a real surplus).
    var surplusStream = (Guid)TrackedGuid.New();
    var held = await h.EmitAsync(new TwoServiceEmit(surplusStream, TYPE, 0, null, PAYLOAD), new TwoServiceEmit(surplusStream, TYPE, 0, null, PAYLOAD));
    await h.DeliverAsync(held);
    await TwoServiceHarness.ExecuteAsync(h.Origin, "DELETE FROM wh_event_store WHERE event_id = @e; DELETE FROM wh_stream_digests WHERE stream_id = @s;",
      ("e", held[1]), ("s", surplusStream));
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      SELECT _wh_fold_stream_digests(array_agg('00000000-0000-0000-0000-000000000000'::uuid), array_agg(''::text), array_agg(e.event_type),
        array_agg(e.stream_id), array_agg(e.event_id), 'fold', NOW())
      FROM wh_event_store e WHERE e.stream_id = @s
      """, ("s", surplusStream));
    // The busy stream: one settled event and six the origin wrote a minute ago, already received by the consumer.
    var busy = (Guid)TrackedGuid.New();
    var settled = await h.EmitAsync(new TwoServiceEmit(busy, TYPE, 0, null, PAYLOAD));
    var recent = await h.EmitAsync([.. Enumerable.Range(0, 6).Select(_ => new TwoServiceEmit(busy, TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync([.. settled, .. recent]);
    await TwoServiceHarness.ExecuteAsync(h.Origin, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 minute' WHERE event_id = ANY(@ids)",
      ("ids", recent));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '59 seconds' WHERE event_id = ANY(@ids)",
      ("ids", recent));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit, deficit_events)
      SELECT d.origin_service_id, d.scope_tenant, d.event_type, d.stream_id, 11, 12, d.digest_lo, d.digest_hi,
        NOW() - INTERVAL '3 hours', 0, NOW(), NOW() - INTERVAL '10 days', NULL, NULL, false, -1
      FROM wh_stream_digests d WHERE d.stream_id = @s AND d.origin_service_id = @o
      """, ("s", surplusStream), ("o", h.OriginId));
    // The consumer compares later than the origin folds: its clock reads two hours on.
    await _runTheConsumerClockAheadAsync(h);

    await h.RunConsumerRecheckAsync();

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _rowsAsync(h, busy)).IsEqualTo(0L)
      .Because("both sides hold the same seven events; six were younger than the settle window when the origin folded, so "
        + $"neither side may count them in this comparison; ledger: {ledger}");
    await Assert.That(await _rowsAsync(h, surplusStream)).IsEqualTo(1L).Because($"control: the real surplus stays; ledger: {ledger}");
  }

  /// <summary>
  /// The consumer's database reads its clock two hours ahead: now() is redefined in that database's own catalog (it is a
  /// per-test database, dropped with the test), so every session its services open reads the later moment.
  /// </summary>
  private static async Task _runTheConsumerClockAheadAsync(TwoServiceHarness h) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      CREATE OR REPLACE FUNCTION pg_catalog.now() RETURNS timestamptz LANGUAGE sql STABLE
      AS 'SELECT pg_catalog.transaction_timestamp() + INTERVAL ''2 hours''';
      """);
    NpgsqlConnection.ClearAllPools();
    // The consumer's services reach its store through their own data source, whose idle sessions predate the change.
    await using var ctx = new WorkCoordinationDbContext(h.Consumer.Options);
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    NpgsqlConnection.ClearPool(conn);
    await conn.CloseAsync();
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT EXTRACT(EPOCH FROM (now() - transaction_timestamp()))::bigint";
    await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(7200L)
      .Because("precondition: the consumer's services read the clock ahead");
  }

  private static Task<long> _rowsAsync(TwoServiceHarness h, Guid stream) =>
    TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream));
}
