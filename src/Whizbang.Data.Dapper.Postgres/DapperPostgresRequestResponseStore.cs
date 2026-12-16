// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Whizbang.Core.Data;
using Whizbang.Data.Dapper.Custom;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// PostgreSQL-specific implementation of IRequestResponseStore using Dapper.
/// </summary>
/// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveRequestAsync_ShouldStoreRequestAsync</tests>
/// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithoutResponse_ShouldTimeoutAsync</tests>
/// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_ShouldCompleteWaitingRequestAsync</tests>
/// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_WithNullResponse_ShouldThrowAsync</tests>
/// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:CleanupExpiredAsync_ShouldNotThrowAsync</tests>
/// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithCancellation_ShouldRespectCancellationAsync</tests>
/// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_BeforeSaveRequest_ShouldNotCauseProblemAsync</tests>
public class DapperPostgresRequestResponseStore(
  IDbConnectionFactory connectionFactory,
  IDbExecutor executor,
  JsonSerializerOptions jsonOptions) : DapperRequestResponseStoreBase(connectionFactory, executor, jsonOptions) {
  /// <summary>
  /// Returns the PostgreSQL-specific SQL for saving a request record with UPSERT logic.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveRequestAsync_ShouldStoreRequestAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_BeforeSaveRequest_ShouldNotCauseProblemAsync</tests>
  protected override string GetSaveRequestSql() => @"
    INSERT INTO wh_request_response (request_id, correlation_id, request_type, request_data, status, created_at, expires_at)
    VALUES (@RequestId, @CorrelationId, 'Request', '{}'::jsonb, 'Pending', @CreatedAt, @ExpiresAt)
    ON CONFLICT(correlation_id)
    DO UPDATE SET request_id = @RequestId, expires_at = @ExpiresAt, status = 'Pending'";

  /// <summary>
  /// Returns the PostgreSQL-specific SQL for querying a response by correlation ID.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithoutResponse_ShouldTimeoutAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_ShouldCompleteWaitingRequestAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:WaitForResponseAsync_WithCancellation_ShouldRespectCancellationAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_BeforeSaveRequest_ShouldNotCauseProblemAsync</tests>
  protected override string GetWaitForResponseSql() => @"
    SELECT response_data::text AS ResponseEnvelope, expires_at AS ExpiresAt
    FROM wh_request_response
    WHERE correlation_id = @CorrelationId";

  /// <summary>
  /// Returns the PostgreSQL-specific SQL for saving a response with UPSERT logic.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_ShouldCompleteWaitingRequestAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_WithNullResponse_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:SaveResponseAsync_BeforeSaveRequest_ShouldNotCauseProblemAsync</tests>
  protected override string GetSaveResponseSql() => @"
    INSERT INTO wh_request_response (request_id, correlation_id, request_type, request_data, response_type, response_data, status, created_at, completed_at, expires_at)
    VALUES (gen_random_uuid(), @CorrelationId, 'Request', '{}'::jsonb, 'Response', @ResponseEnvelope::jsonb, 'Completed', NOW(), NOW(), NOW() + INTERVAL '1 day')
    ON CONFLICT(correlation_id)
    DO UPDATE SET
      response_type = 'Response',
      response_data = @ResponseEnvelope::jsonb,
      status = 'Completed',
      completed_at = NOW()";

  /// <summary>
  /// Returns the PostgreSQL-specific SQL for deleting expired request-response records.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/RequestResponseStoreContractTests.cs:CleanupExpiredAsync_ShouldNotThrowAsync</tests>
  protected override string GetCleanupExpiredSql() => @"
    DELETE FROM wh_request_response
    WHERE expires_at < @Now";

  // upstream-workaround: DapperLib/DapperAOT#251
  // #3136: the base's statements, run as PostgresStatements. The base runs them through IDbExecutor, whose generic,
  // reflection-mapped calls native AOT cannot run; they are cancellable and their SQL is this class's, which Dapper.AOT
  // cannot generate together.

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresRequestResponseStoreTests.cs</tests>
  protected override async Task ExecuteSaveRequestAsync(
      IDbConnection connection, string sql, Guid correlationId, Guid requestId, DateTimeOffset expiresAt, DateTimeOffset createdAt,
      CancellationToken cancellationToken) {
    await using var statement = PostgresStatement.On(connection, sql)
      .Bind("CorrelationId", correlationId).Bind("RequestId", requestId).Bind("ExpiresAt", expiresAt).Bind("CreatedAt", createdAt);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresRequestResponseStoreTests.cs</tests>
  protected override async Task<RequestResponseRow?> QueryRequestAsync(
      IDbConnection connection, string sql, Guid correlationId, CancellationToken cancellationToken) {
    await using var statement = PostgresStatement.On(connection, sql).Bind("CorrelationId", correlationId);
    var rows = await statement.QueryAsync(
      static row => new RequestResponseRow { ResponseEnvelope = row.String("ResponseEnvelope"), ExpiresAt = row.DateTimeOffset("ExpiresAt") },
      cancellationToken).ConfigureAwait(false);
    // Refuses more than one row, as Dapper's QuerySingleOrDefault did.
    return rows.SingleOrDefault();
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresRequestResponseStoreTests.cs</tests>
  protected override async Task ExecuteSaveResponseAsync(
      IDbConnection connection, string sql, Guid correlationId, string responseEnvelope, CancellationToken cancellationToken) {
    await using var statement = PostgresStatement.On(connection, sql).Bind("CorrelationId", correlationId).Bind("ResponseEnvelope", responseEnvelope);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresRequestResponseStoreTests.cs</tests>
  protected override async Task ExecuteCleanupExpiredAsync(IDbConnection connection, string sql, DateTimeOffset now, CancellationToken cancellationToken) {
    await using var statement = PostgresStatement.On(connection, sql).Bind("Now", now);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }
}
