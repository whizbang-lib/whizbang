// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census CPU finding (doorbells rung unconditionally): after each hot-path call the coordinator runs
/// <c>SELECT ring_doorbells()</c> as its own round trip and autocommit transaction, whether or not the call queued a
/// doorbell (<c>DoorbellRinger.RingAsync</c>, called unconditionally from the completion and flush paths). On the census
/// an idle 19-instance environment made about 600 ring calls a minute (2,200 on the live one, about 2.2 per claim).
/// </summary>
/// <remarks>
/// <para>
/// A call count, not a timing: the per-test database's <c>ring_doorbells</c> is wrapped by one that records each call
/// and then rings as before, so every ring the coordinator makes is counted exactly. The calls exercised queue nothing:
/// a flush with nothing in it, and a perspective completion that names only work rows (no cursor, so
/// <c>complete_perspective</c> queues no doorbell).
/// </para>
/// <para>
/// Passes only when neither call rings. The wrapper's own count is checked with a direct call, so a broken wrapper cannot
/// pass the test by counting nothing.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DoorbellRinger.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class DoorbellRingOnlyWhenQueuedTests : EFCoreTestBase {
  [Test]
  public async Task HotPathCallsThatQueueNoDoorbell_RingNothingAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _executeAsync(conn, """
      ALTER FUNCTION ring_doorbells(INTEGER) RENAME TO ring_doorbells_counted_inner;
      CREATE TABLE test_ring_calls (called_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp());
      CREATE FUNCTION ring_doorbells(p_max INTEGER DEFAULT 1000) RETURNS INTEGER LANGUAGE plpgsql AS $$
      BEGIN
        INSERT INTO test_ring_calls DEFAULT VALUES;
        RETURN ring_doorbells_counted_inner(p_max);
      END;
      $$;
      """);
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());

    await coordinator.FlushCompletionsAsync(new FlushCompletionsRequest(), CancellationToken.None);
    var afterFlush = await _ringsAsync(conn);
    await coordinator.CompletePerspectiveAsync([], [(Guid)TrackedGuid.New()], null, debugMode: false, CancellationToken.None);
    var afterCompletion = await _ringsAsync(conn) - afterFlush;

    await _executeAsync(conn, "SELECT ring_doorbells()");
    await Assert.That(await _ringsAsync(conn)).IsEqualTo(afterFlush + afterCompletion + 1)
      .Because("precondition: the wrapper counts every ring_doorbells call");
    await Assert.That((afterFlush, afterCompletion)).IsEqualTo((0L, 0L))
      .Because($"a call that queued no doorbell has nothing to ring; the flush rang {afterFlush} time(s) and the "
        + $"work-only completion {afterCompletion} time(s), each a round trip and a transaction of its own");
  }

  private static async Task<long> _ringsAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM test_ring_calls";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }
}
