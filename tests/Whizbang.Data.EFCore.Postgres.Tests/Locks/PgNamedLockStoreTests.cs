// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Notifications;
using Whizbang.Testing.Containers;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;
using Whizbang.Testing.Contracts;

namespace Whizbang.Data.EFCore.Postgres.Tests.Locks;

/// <summary>
/// #1390: the Postgres named-lock engine (migration 882) holds to the store contract. Time moves by shifting the lock
/// tables' timestamps back; live work that carries a grant is a pending inbox row whose hop names its token.
/// </summary>
[Category("Shard2")]
[InheritsTests]
public sealed class PgNamedLockStoreTests : LockStoreContractTests {
  private const string DATABASE_PREFIX = "locks";
  private string? _database;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task CreateDatabaseAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await EFCoreSchemaTemplate.CreateDatabaseAsync(DATABASE_PREFIX);
    _database = database.Name;
    _connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Timezone = "UTC", IncludeErrorDetail = true }.ConnectionString;
  }

  [After(Test)]
  public async Task DropDatabaseAsync() {
    if (_database is not null) {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(_connectionString));
      await PerTestDatabaseFactory.DropAsync(_database);
      _database = null;
    }
  }

  /// <inheritdoc />
  protected override Task<INamedLockStore> CreateStoreAsync() => Task.FromResult<INamedLockStore>(new PgOperatingStateStore(
    Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(), new DriverConnectionStringFallback(_connectionString)));

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  /// <inheritdoc />
  protected override Task AgeAsync(INamedLockStore store, TimeSpan by) => _executeAsync("""
    UPDATE wh_lock_holdings SET acquired_at = acquired_at - @by, lease_expires_at = lease_expires_at - @by WHERE holder_kind <> 3;
    UPDATE wh_lock_waiters SET requested_at = requested_at - @by, deadline = deadline - @by, pickup_expires_at = pickup_expires_at - @by;
    UPDATE wh_lock_history SET acquired_at = acquired_at - @by, vacated_at = vacated_at - @by;
    """, ("by", by));

  /// <inheritdoc />
  protected override Task CarryAsync(INamedLockStore store, long token) => _executeAsync("""
    INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at)
    VALUES (gen_random_uuid(), 'Handler', 'Command', '{}',
            jsonb_build_object('MessageId', gen_random_uuid(),
              'Hops', jsonb_build_array(jsonb_build_object('md', jsonb_build_object('whizbang.locks', jsonb_build_array(jsonb_build_object('t', @token)))))),
            now())
    """, ("token", token));

  /// <inheritdoc />
  protected override Task RegisterInstanceAsync(INamedLockStore store, Guid instanceId) => _executeAsync("""
    INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
    VALUES (@id, 'locks', 'locks-host', 1, now(), now(), '{}'::jsonb)
    """, ("id", instanceId));

  /// <inheritdoc />
  protected override Task EvictInstanceAsync(INamedLockStore store, Guid instanceId) =>
    _executeAsync("INSERT INTO wh_instance_evictions (instance_id, reason) VALUES (@id, 'test-eviction')", ("id", instanceId));
}
