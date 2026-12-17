// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// The base store's statements, run as <see cref="PostgresStatement"/>s (#3136). The base runs them through
/// <see cref="Whizbang.Core.Data.IDbExecutor"/>, whose generic, reflection-mapped calls native AOT cannot run; they are
/// cancellable and their SQL is the store's, which Dapper.AOT cannot generate together.
/// </summary>
/// <docs>data/drivers</docs>
public partial class DapperPostgresEventStore {
  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStoreTests.cs</tests>
  protected override async Task<IReadOnlyList<EventRow>> QueryEventsBetweenAsync(
      IDbConnection connection, string sql, Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken) {
    await using var statement = PostgresStatement.On(connection, sql)
      .Bind("StreamId", streamId).Bind("AfterEventId", afterEventId).Bind("UpToEventId", upToEventId);
    return await statement.QueryAsync(_eventRow, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStoreTests.cs</tests>
  protected override async Task<long?> QueryLastSequenceAsync(IDbConnection connection, string sql, Guid streamId, CancellationToken cancellationToken) {
    await using var statement = PostgresStatement.On(connection, sql).Bind("StreamId", streamId);
    return await statement.ScalarInt64Async(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Reads an event row as the store's reads select it, by column name as Dapper did.</summary>
  private static EventRow _eventRow(PostgresStatement.Row row) => new() {
    EventId = row.Guid("EventId"),
    EventType = row.String("EventType", string.Empty)!,
    EventData = row.String("EventData", string.Empty)!,
    Metadata = row.String("Metadata", string.Empty)!,
    Scope = row.String("Scope"),
    Version = row.Int64("Version"),
    IsFirstInStream = row.Boolean("IsFirstInStream"),
    OriginServiceId = row.Guid("OriginServiceId"),
    OriginCommitSequence = row.Int64("OriginCommitSequence"),
    OriginStreamVersion = row.Int64("OriginStreamVersion"),
    CommitSequence = row.Int64("CommitSequence"),
  };
}
