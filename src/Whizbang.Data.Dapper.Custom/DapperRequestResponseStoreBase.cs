// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Whizbang.Core.Data;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Custom;

/// <summary>
/// Base class for Dapper-based IRequestResponseStore implementations.
/// Provides common implementation logic while allowing derived classes to provide database-specific SQL.
/// </summary>
/// <tests>tests/Whizbang.Data.Tests/DapperRequestResponseStoreTests.cs</tests>
public abstract class DapperRequestResponseStoreBase : IRequestResponseStore {
  protected DapperRequestResponseStoreBase(
    IDbConnectionFactory connectionFactory,
    IDbExecutor executor,
    JsonSerializerOptions jsonOptions
  ) {
    ArgumentNullException.ThrowIfNull(connectionFactory);
    ArgumentNullException.ThrowIfNull(executor);
    ArgumentNullException.ThrowIfNull(jsonOptions);

    ConnectionFactory = connectionFactory;
    Executor = executor;
    JsonOptions = jsonOptions;
  }

  protected IDbConnectionFactory ConnectionFactory { get; }
  protected IDbExecutor Executor { get; }
  protected JsonSerializerOptions JsonOptions { get; }

  /// <summary>
  /// Ensures the connection is open. Handles both pre-opened and closed connections.
  /// </summary>
  protected static void EnsureConnectionOpen(IDbConnection connection) {
    if (connection.State != ConnectionState.Open) {
      connection.Open();
    }
  }

  /// <summary>
  /// Gets the SQL command to save a new request.
  /// Parameters: @CorrelationId (Guid), @RequestId (Guid), @ExpiresAt (DateTimeOffset), @CreatedAt (DateTimeOffset)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveRequestAsync_ShouldStoreRequestAsync</tests>
  protected abstract string GetSaveRequestSql();

  /// <summary>
  /// Gets the SQL query to retrieve request/response data for waiting.
  /// Should return: ResponseEnvelope (string, nullable), ExpiresAt (DateTimeOffset)
  /// Parameters: @CorrelationId (Guid)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithoutResponse_ShouldTimeoutAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_ShouldCompleteWaitingRequestAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithCancellation_ShouldRespectCancellationAsync</tests>
  protected abstract string GetWaitForResponseSql();

  /// <summary>
  /// Gets the SQL command to save a response.
  /// Parameters: @CorrelationId (Guid), @ResponseEnvelope (string)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_ShouldCompleteWaitingRequestAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_WithNullResponse_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_BeforeSaveRequest_ShouldNotCauseProblemAsync</tests>
  protected abstract string GetSaveResponseSql();

  /// <summary>
  /// Gets the SQL command to cleanup expired requests.
  /// Parameters: @Now (DateTimeOffset)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:CleanupExpiredAsync_ShouldNotThrowAsync</tests>
  protected abstract string GetCleanupExpiredSql();

  /// <summary>
  /// Saves a new request with expiration timeout.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveRequestAsync_ShouldStoreRequestAsync</tests>
  public async Task SaveRequestAsync(CorrelationId correlationId, MessageId requestId, TimeSpan timeout, CancellationToken cancellationToken = default) {
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    var sql = GetSaveRequestSql();
    var expiresAt = DateTimeOffset.UtcNow + timeout;

    await ExecuteSaveRequestAsync(connection, sql, correlationId.Value, requestId.Value, expiresAt, DateTimeOffset.UtcNow, cancellationToken);
  }

  /// <summary>
  /// Non-generic WaitForResponseAsync is not supported for AOT compatibility.
  /// Use the generic WaitForResponseAsync&lt;TMessage&gt; method instead.
  /// </summary>
  public Task<IMessageEnvelope?> WaitForResponseAsync(CorrelationId correlationId, CancellationToken cancellationToken = default) {
    throw new NotSupportedException(
      "Non-generic WaitForResponseAsync is not supported for request/response stores in AOT scenarios. " +
      "Use WaitForResponseAsync<TMessage> with the concrete message type instead.");
  }

  /// <summary>
  /// Waits for a response to arrive for a given correlation ID.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithoutResponse_ShouldTimeoutAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_ShouldCompleteWaitingRequestAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithCancellation_ShouldRespectCancellationAsync</tests>
  public async Task<MessageEnvelope<TMessage>?> WaitForResponseAsync<TMessage>(CorrelationId correlationId, CancellationToken cancellationToken = default) {
    try {
      while (!cancellationToken.IsCancellationRequested) {
        using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
        EnsureConnectionOpen(connection);

        var sql = GetWaitForResponseSql();

        var row = await QueryRequestAsync(connection, sql, correlationId.Value, cancellationToken);

        if (row == null) {
          // Request not found - may have been cleaned up
          return null;
        }

        if (DateTimeOffset.UtcNow >= row.ExpiresAt) {
          // Request has expired
          return null;
        }

        if (!string.IsNullOrEmpty(row.ResponseEnvelope)) {
          // Response is available - deserialize with concrete type (AOT-compatible)
          var envelopeType = typeof(MessageEnvelope<TMessage>);
          var typeInfo = JsonOptions.GetTypeInfo(envelopeType);
          return JsonSerializer.Deserialize(row.ResponseEnvelope, typeInfo) as MessageEnvelope<TMessage>;
        }

        // Wait a bit before polling again
        await Task.Delay(50, cancellationToken);
      }

      return null;
    } catch (TaskCanceledException) {
      // Return null when canceled (contract expects null, not exception)
      return null;
    } catch (OperationCanceledException) {
      // Return null when canceled (contract expects null, not exception)
      return null;
    }
  }

  /// <summary>
  /// Saves a response for a waiting request.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_ShouldCompleteWaitingRequestAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_WithNullResponse_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_BeforeSaveRequest_ShouldNotCauseProblemAsync</tests>
  public async Task SaveResponseAsync(CorrelationId correlationId, IMessageEnvelope response, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(response);

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    // Serialize using the actual runtime type to preserve all properties (AOT-compatible)
    var responseType = response.GetType();
    var typeInfo = JsonOptions.GetTypeInfo(responseType);
    var json = JsonSerializer.Serialize(response, typeInfo);
    var sql = GetSaveResponseSql();

    await ExecuteSaveResponseAsync(connection, sql, correlationId.Value, json, cancellationToken);
  }

  /// <summary>
  /// Cleans up expired request/response pairs.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:CleanupExpiredAsync_ShouldNotThrowAsync</tests>
  public async Task CleanupExpiredAsync(CancellationToken cancellationToken = default) {
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    var sql = GetCleanupExpiredSql();

    await ExecuteCleanupExpiredAsync(connection, sql, DateTimeOffset.UtcNow, cancellationToken);
  }

  /// <summary>
  /// The statement every store statement runs as (#3150): a plain ADO.NET command on <paramref name="connection"/>. A
  /// driver overrides it to run its statements as its own command.
  /// </summary>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="transaction">The transaction it runs in, if any.</param>
  /// <returns>The statement, with nothing bound.</returns>
  /// <tests>tests/Whizbang.Data.Tests/DapperRequestResponseStoreTests.cs</tests>
  protected virtual DbStatement CreateStatement(IDbConnection connection, string sql, IDbTransaction? transaction = null) =>
    DbStatement.On(connection, sql, transaction);

  /// <summary>
  /// Runs <see cref="GetSaveRequestSql"/>, binding <c>@CorrelationId</c>, <c>@RequestId</c>, <c>@ExpiresAt</c> and
  /// <c>@CreatedAt</c>.
  /// </summary>
  /// <remarks>
  /// Runs as a <see cref="CreateStatement"/> statement, never through <see cref="Executor"/>, whose generic,
  /// reflection-mapped calls native AOT cannot run (#3136, #3150).
  /// </remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="correlationId">The request's correlation id.</param>
  /// <param name="requestId">The request's message id.</param>
  /// <param name="expiresAt">When the request expires.</param>
  /// <param name="createdAt">When the request was saved.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the statement has run.</returns>
  protected virtual async Task ExecuteSaveRequestAsync(
      IDbConnection connection, string sql, Guid correlationId, Guid requestId, DateTimeOffset expiresAt, DateTimeOffset createdAt,
      CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql)
      .Bind(CORRELATION_ID_PARAMETER, correlationId).Bind("RequestId", requestId).Bind("ExpiresAt", expiresAt).Bind("CreatedAt", createdAt);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs <see cref="GetWaitForResponseSql"/>, binding <c>@CorrelationId</c>.</summary>
  /// <remarks>
  /// Runs as a <see cref="CreateStatement"/> statement; see <see cref="ExecuteSaveRequestAsync"/> (#3150). Refuses more
  /// than one row, as Dapper's <c>QuerySingleOrDefault</c> did.
  /// </remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="correlationId">The request's correlation id.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The request's row, or null when there is none.</returns>
  protected virtual async Task<RequestResponseRow?> QueryRequestAsync(IDbConnection connection, string sql, Guid correlationId, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql).Bind(CORRELATION_ID_PARAMETER, correlationId);
    var rows = await statement.QueryAsync(
      static row => new RequestResponseRow { ResponseEnvelope = row.GetString("ResponseEnvelope"), ExpiresAt = row.GetDateTimeOffset("ExpiresAt") },
      cancellationToken).ConfigureAwait(false);
    return rows.SingleOrDefault();
  }

  /// <summary>Runs <see cref="GetSaveResponseSql"/>, binding <c>@CorrelationId</c> and <c>@ResponseEnvelope</c>.</summary>
  /// <remarks>Runs as a <see cref="CreateStatement"/> statement; see <see cref="ExecuteSaveRequestAsync"/> (#3150).</remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="correlationId">The request's correlation id.</param>
  /// <param name="responseEnvelope">The serialized response.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the statement has run.</returns>
  protected virtual async Task ExecuteSaveResponseAsync(
      IDbConnection connection, string sql, Guid correlationId, string responseEnvelope, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql).Bind(CORRELATION_ID_PARAMETER, correlationId).Bind("ResponseEnvelope", responseEnvelope);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs <see cref="GetCleanupExpiredSql"/>, binding <c>@Now</c>.</summary>
  /// <remarks>Runs as a <see cref="CreateStatement"/> statement; see <see cref="ExecuteSaveRequestAsync"/> (#3150).</remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="now">The time requests expire against.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the statement has run.</returns>
  protected virtual async Task ExecuteCleanupExpiredAsync(IDbConnection connection, string sql, DateTimeOffset now, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql).Bind("Now", now);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The SQL parameter the statements bind a request's correlation id to.</summary>
  private const string CORRELATION_ID_PARAMETER = "CorrelationId";

  /// <summary>
  /// Internal row structure for Dapper mapping.
  /// </summary>
  protected class RequestResponseRow {
    public string? ResponseEnvelope { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
  }
}
