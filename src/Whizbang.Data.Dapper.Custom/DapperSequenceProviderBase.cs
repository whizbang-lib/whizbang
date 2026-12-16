// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Whizbang.Core.Data;
using Whizbang.Core.Sequencing;

namespace Whizbang.Data.Dapper.Custom;

/// <summary>
/// Base class for Dapper-based ISequenceProvider implementations.
/// Provides common implementation logic while allowing derived classes to provide database-specific SQL.
/// </summary>
/// <tests>tests/Whizbang.Data.Tests/DapperSequenceProviderTests.cs</tests>
public abstract class DapperSequenceProviderBase : ISequenceProvider {
  protected DapperSequenceProviderBase(IDbConnectionFactory connectionFactory, IDbExecutor executor) {
    ArgumentNullException.ThrowIfNull(connectionFactory);
    ArgumentNullException.ThrowIfNull(executor);

    ConnectionFactory = connectionFactory;
    Executor = executor;
  }

  protected IDbConnectionFactory ConnectionFactory { get; }
  protected IDbExecutor Executor { get; }

  /// <summary>
  /// Ensures the connection is open. Handles both pre-opened and closed connections.
  /// </summary>
  protected static void EnsureConnectionOpen(IDbConnection connection) {
    if (connection.State != ConnectionState.Open) {
      connection.Open();
    }
  }

  /// <summary>
  /// Gets the SQL command to update an existing sequence and return the new value.
  /// Should return the new current_value after increment.
  /// Parameters: @SequenceKey (string), @Now (DateTimeOffset)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_FirstCall_ShouldReturnZeroAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_MultipleCalls_ShouldIncrementMonotonicallyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_ConcurrentCalls_ShouldMaintainMonotonicityAsync</tests>
  protected abstract string GetUpdateSequenceSql();

  /// <summary>
  /// Gets the SQL command to insert a new sequence or update if it exists.
  /// Should return the current_value after the operation.
  /// This is used when the update returns no rows (sequence doesn't exist yet).
  /// Parameters: @SequenceKey (string), @Now (DateTimeOffset)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_FirstCall_ShouldReturnZeroAsync</tests>
  protected abstract string GetInsertOrUpdateSequenceSql();

  /// <summary>
  /// Gets the SQL query to get the current value of a sequence.
  /// Should return the current_value or null if sequence doesn't exist.
  /// Parameters: @SequenceKey (string)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetCurrentAsync_WithoutGetNext_ShouldReturnNegativeOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetCurrentAsync_AfterGetNext_ShouldReturnLastIssuedSequenceAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetCurrentAsync_DoesNotIncrement_ShouldReturnSameValueAsync</tests>
  protected abstract string GetCurrentSequenceSql();

  /// <summary>
  /// Gets the SQL command to reset a sequence to a specific value.
  /// Should handle both insert (if doesn't exist) and update (if exists).
  /// Parameters: @SequenceKey (string), @NewValue (long), @Now (DateTimeOffset)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:ResetAsync_WithDefaultValue_ShouldResetToZeroAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:ResetAsync_WithCustomValue_ShouldResetToSpecifiedValueAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:ResetAsync_MultipleTimes_ShouldAlwaysResetAsync</tests>
  protected abstract string GetResetSequenceSql();

  /// <summary>
  /// Gets the next sequence number for a stream, incrementing atomically.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_FirstCall_ShouldReturnZeroAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_MultipleCalls_ShouldIncrementMonotonicallyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_DifferentStreamIds_ShouldMaintainSeparateSequencesAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_ConcurrentCalls_ShouldMaintainMonotonicityAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetNextAsync_ManyCalls_ShouldNeverSkipOrDuplicateAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:CancellationToken_WhenCanceled_ShouldThrowAsync</tests>
  public Task<long> GetNextAsync(string streamKey, CancellationToken ct = default) {
    ArgumentNullException.ThrowIfNull(streamKey);
    return _getNextCoreAsync(streamKey, ct);
  }

  private async Task<long> _getNextCoreAsync(string streamKey, CancellationToken ct) {
    try {
      using var connection = await ConnectionFactory.CreateConnectionAsync(ct);
      EnsureConnectionOpen(connection);

      using var transaction = connection.BeginTransaction();

      try {
        // Try to increment existing sequence
        var updateSql = GetUpdateSequenceSql();

        var updatedValue = await ExecuteUpdateSequenceAsync(connection, transaction, updateSql, streamKey, DateTimeOffset.UtcNow, ct);

        if (updatedValue.HasValue) {
          transaction.Commit();
          return updatedValue.Value;
        }

        // Sequence doesn't exist, insert new one starting at 0
        var insertSql = GetInsertOrUpdateSequenceSql();

        var newValue = await ExecuteInsertSequenceAsync(connection, transaction, insertSql, streamKey, DateTimeOffset.UtcNow, ct);

        transaction.Commit();
        return newValue;
      } catch {
        transaction.Rollback();
        throw;
      }
    } catch (TaskCanceledException) {
      // Convert TaskCanceledException to OperationCanceledException for contract compliance
      throw new OperationCanceledException("The operation was canceled.", ct);
    }
  }

  /// <summary>
  /// Gets the current sequence number for a stream without incrementing. Returns -1 if stream doesn't exist.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetCurrentAsync_WithoutGetNext_ShouldReturnNegativeOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetCurrentAsync_AfterGetNext_ShouldReturnLastIssuedSequenceAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:GetCurrentAsync_DoesNotIncrement_ShouldReturnSameValueAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:CancellationToken_WhenCanceled_ShouldThrowAsync</tests>
  public Task<long> GetCurrentAsync(string streamKey, CancellationToken ct = default) {
    ArgumentNullException.ThrowIfNull(streamKey);
    return _getCurrentCoreAsync(streamKey, ct);
  }

  private async Task<long> _getCurrentCoreAsync(string streamKey, CancellationToken ct) {
    try {
      using var connection = await ConnectionFactory.CreateConnectionAsync(ct);
      EnsureConnectionOpen(connection);

      var sql = GetCurrentSequenceSql();

      var currentValue = await QueryCurrentSequenceAsync(connection, sql, streamKey, ct);

      return currentValue ?? -1;
    } catch (TaskCanceledException) {
      // Convert TaskCanceledException to OperationCanceledException for contract compliance
      throw new OperationCanceledException("The operation was canceled.", ct);
    }
  }

  /// <summary>
  /// Resets a sequence to a specific value.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:ResetAsync_WithDefaultValue_ShouldResetToZeroAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:ResetAsync_WithCustomValue_ShouldResetToSpecifiedValueAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:ResetAsync_MultipleTimes_ShouldAlwaysResetAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/SequenceProviderContractTests.cs:CancellationToken_WhenCanceled_ShouldThrowAsync</tests>
  public Task ResetAsync(string streamKey, long newValue = 0, CancellationToken ct = default) {
    ArgumentNullException.ThrowIfNull(streamKey);
    return _resetCoreAsync(streamKey, newValue, ct);
  }

  private async Task _resetCoreAsync(string streamKey, long newValue, CancellationToken ct) {
    try {
      using var connection = await ConnectionFactory.CreateConnectionAsync(ct);
      EnsureConnectionOpen(connection);

      var sql = GetResetSequenceSql();

      await ExecuteResetSequenceAsync(connection, sql, streamKey, newValue, DateTimeOffset.UtcNow, ct);
    } catch (TaskCanceledException) {
      // Convert TaskCanceledException to OperationCanceledException for contract compliance
      throw new OperationCanceledException("The operation was canceled.", ct);
    }
  }

  /// <summary>
  /// The statement every provider statement runs as (#3150): a plain ADO.NET command on <paramref name="connection"/>. A
  /// driver overrides it to run its statements as its own command.
  /// </summary>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="transaction">The transaction it runs in, if any.</param>
  /// <returns>The statement, with nothing bound.</returns>
  /// <tests>tests/Whizbang.Data.Tests/DapperSequenceProviderTests.cs</tests>
  protected virtual DbStatement CreateStatement(IDbConnection connection, string sql, IDbTransaction? transaction = null) =>
    DbStatement.On(connection, sql, transaction);

  /// <summary>
  /// Runs <see cref="GetUpdateSequenceSql"/> in <paramref name="transaction"/>, binding <c>@SequenceKey</c> and <c>@Now</c>.
  /// </summary>
  /// <remarks>
  /// Runs as a <see cref="CreateStatement"/> statement, never through <see cref="Executor"/>, whose generic,
  /// reflection-mapped calls native AOT cannot run (#3136, #3150).
  /// </remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="transaction">The transaction the increment runs in.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="sequenceKey">The sequence.</param>
  /// <param name="now">The time the statement records.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The incremented value, or null when the sequence does not exist.</returns>
  protected virtual async Task<long?> ExecuteUpdateSequenceAsync(
      IDbConnection connection, IDbTransaction transaction, string sql, string sequenceKey, DateTimeOffset now, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql, transaction).Bind(SEQUENCE_KEY_PARAMETER, sequenceKey).Bind(NOW_PARAMETER, now);
    return await statement.ScalarInt64Async(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Runs <see cref="GetInsertOrUpdateSequenceSql"/> in <paramref name="transaction"/>, binding <c>@SequenceKey</c> and
  /// <c>@Now</c>.
  /// </summary>
  /// <remarks>Runs as a <see cref="CreateStatement"/> statement; see <see cref="ExecuteUpdateSequenceAsync"/> (#3150).</remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="transaction">The transaction the insert runs in.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="sequenceKey">The sequence.</param>
  /// <param name="now">The time the statement records.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The sequence's value.</returns>
  protected virtual async Task<long> ExecuteInsertSequenceAsync(
      IDbConnection connection, IDbTransaction transaction, string sql, string sequenceKey, DateTimeOffset now, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql, transaction).Bind(SEQUENCE_KEY_PARAMETER, sequenceKey).Bind(NOW_PARAMETER, now);
    return Convert.ToInt64(await statement.ScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>Runs <see cref="GetCurrentSequenceSql"/>, binding <c>@SequenceKey</c>.</summary>
  /// <remarks>Runs as a <see cref="CreateStatement"/> statement; see <see cref="ExecuteUpdateSequenceAsync"/> (#3150).</remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="sequenceKey">The sequence.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The current value, or null when the sequence does not exist.</returns>
  protected virtual async Task<long?> QueryCurrentSequenceAsync(IDbConnection connection, string sql, string sequenceKey, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql).Bind(SEQUENCE_KEY_PARAMETER, sequenceKey);
    return await statement.ScalarInt64Async(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs <see cref="GetResetSequenceSql"/>, binding <c>@SequenceKey</c>, <c>@NewValue</c> and <c>@Now</c>.</summary>
  /// <remarks>Runs as a <see cref="CreateStatement"/> statement; see <see cref="ExecuteUpdateSequenceAsync"/> (#3150).</remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="sequenceKey">The sequence.</param>
  /// <param name="newValue">The value to reset to.</param>
  /// <param name="now">The time the statement records.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the statement has run.</returns>
  protected virtual async Task ExecuteResetSequenceAsync(
      IDbConnection connection, string sql, string sequenceKey, long newValue, DateTimeOffset now, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql)
      .Bind(SEQUENCE_KEY_PARAMETER, sequenceKey).Bind("NewValue", newValue).Bind(NOW_PARAMETER, now);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The SQL parameter every statement binds the sequence key to.</summary>
  private const string SEQUENCE_KEY_PARAMETER = "SequenceKey";

  /// <summary>The SQL parameter the writing statements bind the current time to.</summary>
  private const string NOW_PARAMETER = "Now";
}
