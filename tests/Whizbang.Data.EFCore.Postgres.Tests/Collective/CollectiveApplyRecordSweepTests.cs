// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The apply-record sweep (#3028 E30, bounds row 17): maintenance removes a finished apply record past its horizon, but
/// never one a stamp still names (a replay of a record it reached reads its collective and handler through it) nor one an
/// open absence may still need at its record's return. Whether a stamp exists is asked of the stamps themselves, by an
/// index read on the stamp's apply; the stamps count on the record is an upper bound and is never trusted alone.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1360_ACollectiveStreamKeepsItsHistoryWhileStampsNeedIt.sql</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard4")]
public class CollectiveApplyRecordSweepTests : EFCoreTestBase {
  [Test]
  public async Task ARecordWithStampsOrAnOpenAbsence_IsNotSweptAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var stamped = await sql.ApplyAsync(Guid.CreateVersion7(), model, ageDays: 30, stamps: 1);
    var awaited = await sql.ApplyAsync(Guid.CreateVersion7(), model, ageDays: 30);
    var neither = await sql.ApplyAsync(Guid.CreateVersion7(), model, ageDays: 30);
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), stamped);
    await sql.AwaitedAsync(awaited);

    await _sweepAsync(sql);

    await Assert.That(await _keptAsync(sql, stamped, awaited, neither)).IsEquivalentTo([stamped, awaited])
      .Because("a stamp still names the first, an open absence may still need the second, and the third has neither");
  }

  [Test]
  public async Task TheSweep_ProbesForRealStamps_NeverTrustingTheCountAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var countSaysNone = await sql.ApplyAsync(Guid.CreateVersion7(), model, ageDays: 30, stamps: 0);
    var countSaysSome = await sql.ApplyAsync(Guid.CreateVersion7(), model, ageDays: 30, stamps: 5);
    _ = await sql.StampAsync(model, Guid.CreateVersion7(), countSaysNone);

    await _sweepAsync(sql);

    await Assert.That(await _keptAsync(sql, countSaysNone, countSaysSome)).IsEquivalentTo([countSaysNone])
      .Because("the first holds a stamp whatever its count says; the second's stamps were all pruned, so it goes");
  }

  // #3028 D4: a stamp archived with its anchor's history still names its apply, so the record stays.
  [Test]
  public async Task ARecordWhoseStampsAreArchived_IsNotSweptAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var archived = await sql.ApplyAsync(Guid.CreateVersion7(), model, ageDays: 30, stamps: 1);
    var none = await sql.ApplyAsync(Guid.CreateVersion7(), model, ageDays: 30, stamps: 1);
    _ = await sql.ArchivedStampAsync(model, Guid.CreateVersion7(), archived);

    await _sweepAsync(sql);

    await Assert.That(await _keptAsync(sql, archived, none)).IsEquivalentTo([archived])
      .Because("a replay through the archive reads the archived stamp's collective and handler through its apply record");
  }

  private static Task _sweepAsync(CollectiveRetentionSql sql) =>
    sql.ExecuteAsync("SELECT * FROM reap_unbounded_ledgers(100)");

  private static async Task<long[]> _keptAsync(CollectiveRetentionSql sql, params long[] applies) =>
    await sql.ScalarAsync<long[]>(
      "SELECT COALESCE(array_agg(apply_id ORDER BY apply_id), '{}') FROM wh_collective_apply_progress WHERE apply_id = ANY(@a)",
      ("a", applies));
}
