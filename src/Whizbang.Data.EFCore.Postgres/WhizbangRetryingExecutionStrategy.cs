// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The execution strategy of every context the generated registration configures: Npgsql's retry of transient failures
/// (three retries, at most five seconds apart, a read-only session's 25006 among them, #3019), except that an operation
/// whose caller canceled it is not retried but ends in an <see cref="OperationCanceledException"/> (#3271).
/// </summary>
/// <remarks>
/// Npgsql reports a read cut short by a cancellation as it reports one cut short by the network: a transient
/// <c>NpgsqlException</c>. Taken as one, it is announced as a retry the caller is not there for, and recorded as a failed
/// query. A failure that is not transient is thrown as it is, canceled or not: it says something the caller did not ask for.
/// </remarks>
/// <param name="dependencies">Entity Framework's services for the strategy.</param>
/// <docs>data/postgres</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AbandonedLensReadTests.cs</tests>
public sealed class WhizbangRetryingExecutionStrategy(ExecutionStrategyDependencies dependencies)
    : NpgsqlRetryingExecutionStrategy(dependencies, MAX_RETRY_COUNT, TimeSpan.FromSeconds(MAX_RETRY_DELAY_SECONDS), [ReadOnlySessionHeal.READ_ONLY_SQL_STATE]) {
  /// <summary>How many times an operation is retried.</summary>
  public const int MAX_RETRY_COUNT = 3;

  /// <summary>The longest wait between two attempts, in seconds.</summary>
  public const int MAX_RETRY_DELAY_SECONDS = 5;

  /// <inheritdoc />
  public override Task<TResult> ExecuteAsync<TState, TResult>(
      TState state,
      Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
      Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(operation);
    return base.ExecuteAsync(state, _attemptAsync, verifySucceeded, cancellationToken);

    async Task<TResult> _attemptAsync(DbContext context, TState attemptState, CancellationToken token) {
      try {
        return await operation(context, attemptState, token).ConfigureAwait(false);
      } catch (Exception ex) when (token.IsCancellationRequested && CallOnWrappedException(ex, ShouldRetryOn)) {
        throw new OperationCanceledException("The operation was canceled by its caller, so its interrupted attempt is not retried.", ex, token);
      }
    }
  }
}
