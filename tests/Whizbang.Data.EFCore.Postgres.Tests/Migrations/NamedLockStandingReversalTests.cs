// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Notifications;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// 1413 (#3151), 1414 (#3152) and 1415 (#3185) are reversed newest first: the one standing rule, the four recorded
/// positions and the two carrier indexes go, the functions they redefined read none of them, and the engine still grants
/// and reaps. Applied again, a holding granted while they were reversed is marked as one granted before 1413 and 1415, and
/// is still carried by an event stored since.
/// </summary>
/// <docs>operations/infrastructure/migrations#how-a-migration-is-reversed</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1413_AHoldingIsCarriedByWhatWasStoredSinceItsGrant.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1414_AHoldingIsJudgedByOneRule.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1415_APendingRowIsFoundByItsPositionNotItsHostsClock.down.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class NamedLockStandingReversalTests : EFCoreTestBase {
  private const string CARRIED = "1413_AHoldingIsCarriedByWhatWasStoredSinceItsGrant";
  private const string STANDING = "1414_AHoldingIsJudgedByOneRule";
  private const string POSITIONS = "1415_APendingRowIsFoundByItsPositionNotItsHostsClock";
  private static readonly string[] _newestFirst = [POSITIONS, STANDING, CARRIED];
  private static readonly string[] _oldestFirst = [CARRIED, STANDING, POSITIONS];
  private static readonly string[] _added = [
    "events_inserted_through", "events_stamped_through", "inbox_arrived_through", "outbox_emitted_through", "_wh_lock_standing",
    "lock_carriers",
  ];

  private static readonly string[] _redefined = [
    "_wh_lock_hold", "_wh_lock_carried", "wh_lock_is_held", "wh_lock_renew", "wh_lock_renew_operation", "_wh_lock_clear_void",
    "wh_lock_reap",
  ];

  private PgOperatingStateStore _store() => new(
    Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(), new DriverConnectionStringFallback(ConnectionString));

  [Test]
  public async Task TheReverseScripts_LeaveTheEngineAsBefore_AndAppliedAgainAHoldingFromBetweenIsStillCarriedAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var store = _store();
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Name.EndsWith("_lock_carriers", StringComparison.Ordinal))) {
      _ = await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }

    foreach (var migration in _newestFirst) {
      await _executeAsync(conn, _script($"MigrationReversals.{migration}.down.sql"));
    }

    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM pg_class WHERE relname LIKE '%lock_carriers'")).IsEqualTo(0L)
      .Because("the carrier indexes go with the probe that reads them");
    foreach (var column in new[] { "events_inserted_through", "events_stamped_through", "inbox_arrived_through", "outbox_emitted_through" }) {
      await Assert.That(await _scalarAsync<long>(conn,
          "SELECT count(*) FROM information_schema.columns WHERE table_name = 'wh_lock_holdings' AND column_name = $1", column))
        .IsEqualTo(0L).Because(column);
    }
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM pg_proc WHERE proname = '_wh_lock_standing'")).IsEqualTo(0L);
    foreach (var function in _redefined) {
      await Assert.That(await _scalarAsync<long>(conn,
          "SELECT count(*) FROM pg_proc p WHERE p.proname = $1 AND NOT EXISTS (SELECT 1 FROM unnest($2::TEXT[]) a WHERE position(a in p.prosrc) > 0)",
          function, _added))
        .IsEqualTo(1L).Because($"{function} is restored to a body that reads nothing the reverse dropped");
    }
    var definition = new LockDefinition("reversed-" + ((Guid)TrackedGuid.New()).ToString("N")[^6..], LockKind.Exclusive, 10);
    var between = (await store.AcquireAsync(new LockAcquireCall(
      [new LockRequest(definition, "tenant-1", "k1", LockMode.Exclusive, 1, TimeSpan.FromMinutes(5))],
      (Guid)TrackedGuid.New(), LockHolderKind.Operation, null), default)).Grants.Single();

    foreach (var migration in _oldestFirst) {
      await _executeAsync(conn, _script($"Migrations.{migration}.sql"));
    }
    var marked = await _scalarAsync<bool>(conn, """
      SELECT events_inserted_through IS NULL AND events_stamped_through IS NOT NULL
         AND inbox_arrived_through IS NULL AND outbox_emitted_through IS NULL
      FROM wh_lock_holdings WHERE token = $1
      """, between.Token);
    // An event the holding's work stores after 1413 is applied again, not stamped yet, with an id that tells no time.
    await _executeAsync(conn, $$"""
      WITH e AS (SELECT gen_random_uuid() AS id, gen_random_uuid() AS stream)
      , s AS (INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
              SELECT e.id, e.stream, e.stream, 'Aggregate', 1, 'CascadedEvent', NULL, now() FROM e RETURNING event_id)
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      SELECT s.event_id, '{}', jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('md',
        jsonb_build_object('whizbang.locks', jsonb_build_array(jsonb_build_object('t', {{between.Token}}::BIGINT)))))) FROM s;
      UPDATE wh_lock_holdings SET lease_expires_at = now() - interval '1 second';
      """);
    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    await Assert.That(marked).IsTrue().Because("a holding granted while 1413 and 1415 were reversed recorded no position");
    await Assert.That(reaped.Holdings.Single().Reason).IsEqualTo(LockReasons.RENEWED);
  }

  private static string _script(string resource) {
    using var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres." + resource) ?? throw new InvalidOperationException($"{resource} is embedded");
    using var reader = new StreamReader(stream);
    return Whizbang.Data.Postgres.MigrationConstants.Apply(reader.ReadToEnd().Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var command = new NpgsqlCommand(sql, conn);
    _ = await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
