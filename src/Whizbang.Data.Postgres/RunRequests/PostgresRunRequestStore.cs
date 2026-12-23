// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// RED stub (#3290): the behavior lands in the GREEN commit.
#pragma warning disable CA1822, S2325, RCS1163, RCS1213, S1144, IDE0060, S1172, CA1823, IDE0052, S4136, CS0067, RCS1175, IDE0051, S3241, CA1801, CS1591, S1186

using Whizbang.Core.RunRequests;

namespace Whizbang.Data.Postgres.RunRequests;

/// <summary>The Postgres run request store (#3290). Not yet implemented.</summary>
/// <param name="database">The service's database and schema.</param>
public sealed class PostgresRunRequestStore(PostgresArchiveConnection database) : IRunRequestStore {
  private readonly PostgresArchiveConnection _database = database ?? throw new ArgumentNullException(nameof(database));

  /// <inheritdoc />
  public Task<RunRequestSubmitted> SubmitAsync(RunRequestSubmission submission, DateTimeOffset now, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<IReadOnlyList<RunRequest>> ClaimAsync(RunRequestClaim claim, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<bool> AnyWaitingAsync(string targetRole, bool waitingForIdleGate, DateTimeOffset now, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<bool> RenewLeaseAsync(Guid requestId, Guid owner, DateTimeOffset leaseUntil, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<IReadOnlyList<RunRequest>> CompleteAsync(RunRequestCompletion completion, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<RunRequest?> GetAsync(Guid requestId, CancellationToken cancellationToken) => throw new NotImplementedException();
}
