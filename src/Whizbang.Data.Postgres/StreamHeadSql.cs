// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The read of a stream's head as an append's optimistic-concurrency check reads it (#2659): <c>wh_stream_head</c>
/// (migration 840), the one function both the reader and the emit chain's check read, so a read and its append agree.
/// </summary>
/// <docs>fundamentals/event-store/optimistic-concurrency#the-head</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamVersionCheckSqlTests.cs:Store_AStreamOnlyItsLedgerRowRecords_ReadThroughTheEventStore_ThenAppended_IsStoredAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamVersionCheckTests.cs:StoreOutboxMessagesAsync_AStreamOnlyItsLedgerRowRecords_ReadThenAppended_IsStoredAsync</tests>
internal static class StreamHeadSql {
  /// <summary>The statement: one <c>bigint</c> column, never null.</summary>
  /// <param name="prefix">The schema prefix (<see cref="PgIdentifier.QualifyPrefix"/>), empty for the search path.</param>
  /// <returns>The statement, reading <c>@StreamId</c>.</returns>
  internal static string Head(string prefix) => $"SELECT {prefix}wh_stream_head(@StreamId)";
}
