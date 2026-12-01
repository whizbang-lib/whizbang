// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Dispatch;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>The Dapper driver's <see cref="IClaimedEmissionStore"/>.</summary>
/// <param name="connectionString">The host's connection string.</param>
public sealed class DapperClaimedEmissionStore(string connectionString) : IClaimedEmissionStore {
  private readonly string _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));

  /// <inheritdoc />
  public Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken) =>
    throw new NotImplementedException(_connectionString);

  /// <inheritdoc />
  public Task<IReadOnlySet<string>?> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) =>
    throw new NotImplementedException(_connectionString);

  /// <inheritdoc />
  public Task<Guid?> GetClaimedByAsync(string claimKey, CancellationToken cancellationToken) =>
    throw new NotImplementedException(_connectionString);

  /// <inheritdoc />
  public Task<bool> ReleaseAsync(string claimKey, CancellationToken cancellationToken) =>
    throw new NotImplementedException(_connectionString);

  /// <inheritdoc />
  public Task<int> PruneAsync(string keyPrefix, DateTimeOffset claimedBefore, CancellationToken cancellationToken) =>
    throw new NotImplementedException(_connectionString);

  /// <inheritdoc />
  public Task<int> PruneExpiredAsync(
      DateTimeOffset expiredBefore, IReadOnlyCollection<string> retainedKeyPrefixes, int maxClaims, CancellationToken cancellationToken) =>
    throw new NotImplementedException(_connectionString);
}
