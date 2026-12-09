// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The inbox store both PostgreSQL drivers run when the caller wants to know whether the store made work for it (#2958):
/// <c>store_inbox_messages</c>, unchanged, with its rows counted in the same statement.
/// </summary>
/// <remarks>
/// <para>
/// The store returns exactly one row per message it stored as new work: a row settled on receive (242), a duplicate and
/// a refused repair child return none. Counted here instead of discarded, the rows tell the transport consumer whether
/// its delivery made work at all. With ownership by map a row counts only when the receiving instance owns its
/// partition (<c>wh_i_own</c>, the one predicate every claim path decides through): another instance's row is that
/// instance's to claim, and the store has already rung it for a new stream.
/// </para>
/// <para>
/// Cost: one ownership probe per stored row in map mode, a primary-key read of <c>wh_partition_ownership</c>; nothing
/// otherwise. No write, no extra round trip: the count is the statement's result.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#what-wakes-the-claim-loop</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxStoreWorkForInstanceSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperInboxStoreWorkForInstanceTests.cs</tests>
public static class InboxStoreWorkSql {
  /// <summary>
  /// The store, counting the stored rows that are work <c>@instanceId</c> could claim now. Parameters:
  /// <c>@messages</c> (jsonb text), <c>@now</c>, <c>@partitionCount</c>, <c>@instanceId</c>. Returns one row, one integer.
  /// </summary>
  /// <param name="prefix">The schema prefix (<c>"svc".</c>), or empty.</param>
  /// <returns>The statement.</returns>
  public static string StoreCountingWork(string prefix) =>
    // The switch is an uncorrelated subquery, read once (an InitPlan); every stored row is read by the count, so the store
    // runs whatever the rows say.
    $"WITH stored AS MATERIALIZED (SELECT s.stream_id FROM {prefix}store_inbox_messages("
    + "@messages::jsonb, NULL::uuid, NULL::timestamptz, @now, @partitionCount) s) "
    + $"SELECT (count(*) FILTER (WHERE NOT (SELECT {prefix}wh_partition_ownership_by_map()) "
    + $"OR {prefix}wh_i_own({prefix}compute_partition(stored.stream_id, @partitionCount), @instanceId) IS NOT NULL))::integer "
    + "FROM stored";
}
