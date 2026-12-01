// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Operations;

/// <summary>How a recorded operation starts (#2724).</summary>
internal enum OperationStart {
  /// <summary>Queued for the background rebuild worker to claim.</summary>
  Queued,
  /// <summary>Running now on this instance, which holds its lease.</summary>
  RunHere,
  /// <summary>Recorded as a multi-stream run, which each stream's owner works; the run's completion settles it.</summary>
  Routed,
}

/// <summary>One rebuild the request handler records.</summary>
/// <param name="OperationId">The operation id (<see cref="OperationIds.ForRebuild"/> for a request with an id).</param>
/// <param name="PerspectiveName">The perspective.</param>
/// <param name="Mode">How it is rebuilt.</param>
/// <param name="StreamIds">The streams, or null for every stream.</param>
/// <param name="Origin">Who asked, under which request, and what the rebuild may read of the archive.</param>
internal sealed record OperationRequest(
  Guid OperationId, string PerspectiveName, RebuildMode Mode, IReadOnlyList<Guid>? StreamIds, RebuildOrigin Origin);

/// <summary>An operation this instance claimed, with everything needed to run it again from the ledger alone.</summary>
/// <param name="Request">What was asked for.</param>
/// <param name="Attempts">This attempt's number.</param>
internal sealed record ClaimedOperation(OperationRequest Request, int Attempts);

/// <summary>
/// The writes the rebuild request handler and the background rebuild worker make to the operations ledger (#2724).
/// Every write is made as this instance; a lease is held by the instance that claimed or started the operation, and
/// holds while that instance is live.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#claimed-by-lease</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/RebuildRequestsAreRecordedTests.cs</tests>
internal interface IOperationLedgerStore {
  /// <summary>Records <paramref name="request"/>, starting as <paramref name="start"/> says. Idempotent on the operation id.</summary>
  /// <returns>True when this call recorded it; false when it was already recorded.</returns>
  Task<bool> RequestAsync(OperationRequest request, OperationStart start, CancellationToken cancellationToken);

  /// <summary>
  /// Claims the oldest operation due to run: a queued one, or one whose lease holder is no longer live. One that has had
  /// <paramref name="maxAttempts"/> attempts and lost its lease holder again is abandoned instead.
  /// </summary>
  /// <returns>The claimed operation, or null when none is due.</returns>
  Task<ClaimedOperation?> ClaimAsync(int maxAttempts, CancellationToken cancellationToken);

  /// <summary>
  /// Records how this instance's attempt ended. With <paramref name="retryAfter"/> the operation is queued again for then;
  /// otherwise it is finished in <paramref name="state"/>.
  /// </summary>
  /// <returns>False when this instance no longer holds the operation.</returns>
  Task<bool> FinishAsync(
    Guid operationId, OperationState state, OperationOutcome? outcome, string? reason, TimeSpan? retryAfter,
    CancellationToken cancellationToken);

  /// <summary>Hands an operation this instance holds back to the queue, without counting the attempt: the host is stopping.</summary>
  /// <returns>False when this instance no longer holds the operation.</returns>
  Task<bool> ReleaseAsync(Guid operationId, CancellationToken cancellationToken);

  /// <summary>Finishes each routed operation whose multi-stream run has completed, from the run's stream outcomes.</summary>
  /// <returns>How many operations were finished.</returns>
  Task<int> SettleRunsAsync(CancellationToken cancellationToken);

  /// <summary>Deletes up to <paramref name="limit"/> operations that finished more than <paramref name="retention"/> ago.</summary>
  /// <returns>How many were deleted.</returns>
  Task<int> ReapAsync(TimeSpan retention, int limit, CancellationToken cancellationToken);
}
