// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3377: a batch of the ephemeral history walk reads its own streams, whatever the size of the store. On a store of
/// millions of events the planner takes each stream to hold far more events than it does (the distinct count of
/// <c>stream_id</c> is estimated from a sample), so a join of the batch's streams to the event store looked dearer than one
/// pass over the store, and every batch read and sorted all of it. The tests give the planner that estimate and rows wide
/// enough that a pass over the store costs what it costs there, and read the executed plan of every statement of a batch.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events#making-an-existing-type-ephemeral</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1810_AnEphemeralHistoryBatchReadsItsOwnStreams.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class EphemeralHistoryReclassifyPlanSqlTests : EFCoreTestBase {
  private const int STORE = 40_000;
  private const int WALKED = STORE / 10;
  private const int BATCH = 400;
  private const int BLOCKED = 40;
  private static readonly string _type = TypeNameFormatter.Format(typeof(EphemeralHistoryProbePinged));
  private static readonly string[] _tables = [EventStorePlanCapture.EVENT_STORE, "wh_event_body", "wh_stream_digests", "wh_stream_lifecycle"];

  [Test]
  [Arguments("auto")]
  [Arguments("force_generic_plan")]
  public async Task ABatch_ReadsItsOwnStreams_NeverTheWholeStoreAsync(string planCacheMode) {
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await _seedAsync(conn);
      await EventStorePlanCapture.BuildTypeIndexAsync(conn);
    }
    var capture = new EventStorePlanCapture();

    var result = await new EphemeralHistoryReclassifyStep(NullLogger.Instance, BATCH, 1)
      .ReclassifyAsync(_services(capture.Connection(ConnectionString, planCacheMode)), CancellationToken.None);

    await Assert.That(result.EventsReclassified).IsEqualTo((long)(BATCH - BLOCKED)).Because("precondition: the batch did its work");
    await Assert.That(result.EventsBlocked).IsEqualTo((long)BLOCKED).Because("precondition: the blocker report ran its statements too");
    var scans = capture.Scans(_tables);
    await Assert.That(scans.Select(s => s.Relation).Distinct()).IsEquivalentTo(_tables).Because("precondition: every table's scans were captured");
    var wide = scans.Where(s => s.RowsFetched > WALKED).Select(_text).ToList();
    await Assert.That(wide).IsEmpty()
      .Because($"no statement of a batch of {BATCH} streams reads more of a store of {STORE:N0} events than the walked type's own {WALKED:N0}");
  }

  private static string _text(EventStoreScan scan) =>
    $"{scan.RowsFetched} rows by {scan.Node} on {scan.Relation} [{scan.IndexConditions}] in: {scan.Statement}";

  /// <summary>
  /// <see cref="STORE"/> events, a tenth of them of the walked type (ten batches), each in a stream of its own with its
  /// body, its ledger row and its digest bucket; <see cref="BLOCKED"/> of the first batch's streams also hold a durable event.
  /// </summary>
  private static async Task _seedAsync(NpgsqlConnection conn) {
    await using var seed = conn.CreateCommand();
    seed.CommandTimeout = 300;
    seed.CommandText = """
      CREATE TEMP TABLE seeded AS
        SELECT gen_random_uuid() AS event_id, gen_random_uuid() AS stream_id, 1 AS version,
               CASE WHEN g % 10 = 0 THEN normalize_event_type(@type)
                    ELSE normalize_event_type('Contracts.Other' || (g % 8) || ', Contracts') END AS event_type,
               g % 10 = 0 AND g <= @blocked * 10 AS is_blocked
        FROM generate_series(1, @store) AS g;
      INSERT INTO seeded
        SELECT gen_random_uuid(), s.stream_id, 2, normalize_event_type('Contracts.Durable, Contracts'), FALSE FROM seeded s WHERE s.is_blocked;
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at, scope)
        SELECT s.event_id, s.stream_id, s.stream_id, 'Probe', s.event_type, s.version, nextval('wh_commit_seq'), 0, NOW(),
               jsonb_build_object('t', '', 'Filler', repeat('x', 1000)) FROM seeded s;
      INSERT INTO wh_event_body (event_id, event_data, metadata)
        SELECT s.event_id, jsonb_build_object('Filler', repeat('y', 1000)), '{}'::jsonb FROM seeded s;
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version)
        SELECT s.stream_id, 'Probe', NOW(), NOW(), 1 FROM seeded s WHERE s.version = 1;
      SELECT _wh_fold_stream_digests(array_agg('00000000-0000-0000-0000-000000000000'::uuid), array_agg(''::text), array_agg(s.event_type),
        array_agg(s.stream_id), array_agg(s.event_id), 'fold', NOW()) FROM seeded s;
      ALTER TABLE wh_event_store ALTER COLUMN stream_id SET (n_distinct = -0.01);
      ANALYZE wh_event_store, wh_event_body, wh_stream_digests, wh_stream_lifecycle;
      """;
    seed.Parameters.AddWithValue("store", STORE);
    seed.Parameters.AddWithValue("blocked", BLOCKED);
    seed.Parameters.AddWithValue("type", _type);
    _ = await seed.ExecuteNonQueryAsync();
  }

  private static ServiceProvider _services(PostgresArchiveConnection connection) =>
    new ServiceCollection()
      .AddSingleton(connection)
      .AddSingleton(Options.Create(new EphemeralOptions { ReconcileHistoricalOnStartup = true }))
      .AddSingleton<IMessageTypeCatalog>(new Catalog())
      .BuildServiceProvider();

  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(EphemeralHistoryProbePinged), TypeNameFormatter.FormatClrTypeName(typeof(EphemeralHistoryProbePinged)), "event", null) {
        Ephemeral = new Whizbang.Core.Attributes.EphemeralInfo(default, default),
      },
    ];
  }
}
