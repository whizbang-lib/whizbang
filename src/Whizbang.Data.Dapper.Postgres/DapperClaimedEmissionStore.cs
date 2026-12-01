// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Npgsql;
using Whizbang.Core.Dispatch;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// The Dapper driver's <see cref="IClaimedEmissionStore"/>: the claim table, its rules and its statements
/// shared with the EF Core driver's store, so <c>PublishOnceAsync</c> and everything built on it (saga
/// completion and finality, the saga and general claim prunes) work the same on either driver.
/// </summary>
/// <remarks>
/// <para>
/// Each call opens its own connection from the host's connection string, so a claim does not join a
/// caller's transaction; the dispatcher gives a claim back when the publish it gated fails, which keeps
/// "claim taken if and only if emission committed" outside one. The table is qualified with the schema
/// the Dapper work coordinator writes to: the connection string's search path, else the server's
/// <c>current_schema()</c> (#1894).
/// </para>
/// <para>
/// AOT-clean: parameterized Npgsql commands, no reflection.
/// </para>
/// </remarks>
/// <param name="connectionString">The host's connection string.</param>
/// <docs>fundamentals/dispatcher/publish-once</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClaimedEmissionStoreTests.cs</tests>
[SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "The only interpolated value is the schema-qualified table name, resolved from the connection's " +
    "search path or current_schema() and quoted as an identifier, never user input. Every row value is a parameter.")]
public sealed class DapperClaimedEmissionStore(string connectionString) : IClaimedEmissionStore {
  private readonly string _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));

  /// <inheritdoc />
  public async Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(claimKey);
    await using var lease = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = lease.Command(ClaimedEmissionSql.TryClaim);
    cmd.Parameters.AddWithValue("key", claimKey);
    cmd.Parameters.AddWithValue("eventId", claimedByEventId);
    return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
  }

  /// <inheritdoc />
  public async Task<IReadOnlySet<string>?> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(claimKeys);
    var held = new HashSet<string>(StringComparer.Ordinal);
    if (claimKeys.Count == 0) {
      return held;
    }
    await using var lease = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = lease.Command(ClaimedEmissionSql.FindClaimed);
    cmd.Parameters.AddWithValue("keys", claimKeys.ToArray());
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      held.Add(reader.GetString(0));
    }
    return held;
  }

  /// <inheritdoc />
  public async Task<Guid?> GetClaimedByAsync(string claimKey, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(claimKey);
    await using var lease = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = lease.Command(ClaimedEmissionSql.GetClaimedBy);
    cmd.Parameters.AddWithValue("key", claimKey);
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
  }

  /// <inheritdoc />
  public async Task<bool> ReleaseAsync(string claimKey, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(claimKey);
    await using var lease = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = lease.Command(ClaimedEmissionSql.Release);
    cmd.Parameters.AddWithValue("key", claimKey);
    return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
  }

  /// <inheritdoc />
  public async Task<int> PruneAsync(string keyPrefix, DateTimeOffset claimedBefore, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(keyPrefix);
    await using var lease = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = lease.Command(ClaimedEmissionSql.Prune);
    cmd.Parameters.AddWithValue("prefix", keyPrefix);
    cmd.Parameters.AddWithValue("before", claimedBefore);
    return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<int> PruneExpiredAsync(
      DateTimeOffset expiredBefore, IReadOnlyCollection<string> retainedKeyPrefixes, int maxClaims, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(retainedKeyPrefixes);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxClaims);
    await using var lease = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = lease.Command(ClaimedEmissionSql.PruneExpired);
    cmd.Parameters.AddWithValue("before", expiredBefore);
    cmd.Parameters.AddWithValue("retained", retainedKeyPrefixes.ToArray());
    cmd.Parameters.AddWithValue("max", maxClaims);
    return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>An open connection and the claim table qualified with the schema it resolves to.</summary>
  private async Task<Lease> _openAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(_connectionString);
    try {
      await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
      var schema = await DapperCoordinatorSchema.ResolveAsync(_connectionString, connection, cancellationToken).ConfigureAwait(false);
      return new Lease(connection, $"{PgIdentifier.Quote(schema)}.wh_unique_emission_claims");
    } catch {
      await connection.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  private sealed class Lease(NpgsqlConnection connection, string table) : IAsyncDisposable {
    public NpgsqlCommand Command(Func<string, string> sql) {
      var cmd = connection.CreateCommand();
      cmd.CommandText = sql(table);
      return cmd;
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
  }
}
