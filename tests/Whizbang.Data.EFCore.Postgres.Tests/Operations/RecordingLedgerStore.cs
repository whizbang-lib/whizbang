// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Operations;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.EFCore.Postgres.Tests.Operations;

/// <summary>
/// An in-memory operations ledger store that records what the rebuild request handler writes, for tests of the handler's
/// routing that need no database. It records each operation once, as the Postgres ledger does, and claims nothing.
/// </summary>
internal sealed class RecordingLedgerStore : IOperationLedgerStore {
  private readonly HashSet<Guid> _recorded = [];

  public List<(OperationRequest Request, OperationStart Start)> Requests { get; } = [];

  public List<(Guid OperationId, OperationState State, OperationOutcome? Outcome, string? Reason, TimeSpan? RetryAfter)> Finishes { get; } = [];

  public List<Guid> Releases { get; } = [];

  public Task<bool> RequestAsync(OperationRequest request, OperationStart start, CancellationToken cancellationToken) {
    if (!_recorded.Add(request.OperationId)) {
      return Task.FromResult(false);
    }
    Requests.Add((request, start));
    return Task.FromResult(true);
  }

  public Task<ClaimedOperation?> ClaimAsync(int maxAttempts, CancellationToken cancellationToken) =>
    Task.FromResult<ClaimedOperation?>(null);

  public Task<bool> FinishAsync(
      Guid operationId, OperationState state, OperationOutcome? outcome, string? reason, TimeSpan? retryAfter,
      CancellationToken cancellationToken) {
    Finishes.Add((operationId, state, outcome, reason, retryAfter));
    return Task.FromResult(true);
  }

  public Task<bool> ReleaseAsync(Guid operationId, CancellationToken cancellationToken) {
    Releases.Add(operationId);
    return Task.FromResult(true);
  }

  public Task<int> SettleRunsAsync(CancellationToken cancellationToken) => Task.FromResult(0);

  public Task<int> ReapAsync(TimeSpan retention, int limit, CancellationToken cancellationToken) => Task.FromResult(0);
}
