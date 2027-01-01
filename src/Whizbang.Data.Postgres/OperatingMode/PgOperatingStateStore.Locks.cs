// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Locks;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>The lock tables as the operating mode uses them (#2714, migration 871), in this database.</summary>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs</tests>
public sealed partial class PgOperatingStateStore : ILockStore {
  /// <inheritdoc />
  public async Task<long> AcquireHoldAsync(
      string lockName, string scopeKey, string lockKey, LockHolderKind holderKind, Guid instanceId, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT wh_lock_hold_acquire(@lock_name, @scope_key, @lock_key, @holder_kind, @instance_id)", conn);
    cmd.Parameters.AddWithValue("lock_name", lockName);
    cmd.Parameters.AddWithValue("scope_key", scopeKey);
    cmd.Parameters.AddWithValue("lock_key", lockKey);
    cmd.Parameters.Add(new NpgsqlParameter("holder_kind", NpgsqlDbType.Smallint) { Value = (short)holderKind });
    cmd.Parameters.AddWithValue("instance_id", instanceId);
    return (long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<bool> ReleaseAsync(long token, string reason, string actor, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_lock_release_token(@token, @reason, @actor)", conn);
    cmd.Parameters.AddWithValue(nameof(token), token);
    cmd.Parameters.AddWithValue(nameof(reason), reason);
    cmd.Parameters.AddWithValue(nameof(actor), actor);
    return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public Task<bool> ForceReleaseAsync(long token, string actor, string reason, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    return ReleaseAsync(token, "forced: " + reason, actor, cancellationToken);
  }

  /// <inheritdoc />
  public async Task<bool> ParkInboxMessageAsync(
      Guid messageId, string? lockName, string? lockKey, LockHolderKind? holdAs, Guid instanceId, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT wh_lock_park_inbox_message(@message_id, @lock_name, @scope_key, @lock_key, @hold_as, @instance_id)", conn);
    cmd.Parameters.AddWithValue("message_id", messageId);
    cmd.Parameters.Add(_text("lock_name", lockName));
    cmd.Parameters.AddWithValue("scope_key", string.Empty);
    cmd.Parameters.Add(_text("lock_key", lockKey));
    cmd.Parameters.Add(new NpgsqlParameter("hold_as", NpgsqlDbType.Smallint) { Value = holdAs is { } kind ? (short)kind : DBNull.Value });
    cmd.Parameters.AddWithValue("instance_id", instanceId);
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<Guid>> RedispatchParkedAsync(int maxRuns, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT message_id FROM wh_lock_redispatch_parked(@max_runs)", conn);
    cmd.Parameters.AddWithValue("max_runs", maxRuns);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var returned = new List<Guid>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      returned.Add(reader.GetGuid(0));
    }
    return returned;
  }

  /// <inheritdoc />
  public async Task<ParkedMessages> ParkedAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT count(*), min(requested_at), COALESCE(array_agg(DISTINCT stream_id) FILTER (WHERE stream_id IS NOT NULL), '{}') "
      + "FROM wh_lock_waiters WHERE waiter_kind = 1", conn);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new ParkedMessages(
      reader.GetInt64(0),
      await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(1),
      reader.GetFieldValue<Guid[]>(2));
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockHolding>> ListHoldingsAsync(string? lockName, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT token, lock_name, scope_key, lock_key, mode, holder_kind, holder_instance_id, acquired_at, waiters, oldest_waiter_at "
      + "FROM wh_lock_status(@lock_name)", conn);
    cmd.Parameters.Add(_text("lock_name", lockName));
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var holdings = new List<LockHolding>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      holdings.Add(new LockHolding(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), (LockMode)reader.GetInt16(4),
        (LockHolderKind)reader.GetInt16(5),
        await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(6),
        reader.GetFieldValue<DateTimeOffset>(7), reader.GetInt64(8),
        await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(9)));
    }
    return holdings;
  }
}
