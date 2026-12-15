// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The stamps kept beside the archive (#3028 D4) are read as the hot ones are: a replay's read of a row's stamps, a
/// snapshot's stamp mark and a re-decision's markers all see them. And every stamp-existence probe reads each table
/// through its apply index (the owner's decision 3 of 2026-12-14, which reverses D13), never a scan.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStamps.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard4")]
public class CollectiveStampArchiveSqlTests : EFCoreTestBase {
  private const string TENANT = "tenant-a";

  [Test]
  public async Task TheReplaysReads_FindArchivedStamps_AsTheyFindHotOnesAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    var row = Guid.CreateVersion7();
    var (hotCollective, archivedCollective, unstampedCollective) = (await _collectiveAsync(sql, 10), await _collectiveAsync(sql, 11), await _collectiveAsync(sql, 12));
    var hotApply = await sql.ApplyAsync(hotCollective, model);
    var archivedApply = await sql.ApplyAsync(archivedCollective, model);
    var unstampedApply = await sql.ApplyAsync(unstampedCollective, model);
    var hotSeq = await sql.StampAsync(model, row, hotApply);
    var archivedSeq = await sql.ArchivedStampAsync(model, row, archivedApply);

    var read = await CollectiveStamps.ReadAsync(sql.Database(),
      new CollectiveStampQuery(CollectiveRetentionSql.MODEL, row, AfterSeq: null, [], Perspective: null), CancellationToken.None);
    var mark = await CollectiveStamps.MarkAsync(sql.Database(), CollectiveRetentionSql.MODEL, row, lastEventId: null, CancellationToken.None);
    var markers = await CollectiveStamps.MarkersAsync(sql.Database(),
      new CollectiveMarkerQuery(CollectiveRetentionSql.MODEL, row, TENANT, AfterCommitSequence: 0, After: null, Limit: 10),
      CancellationToken.None);

    await Assert.That(read.Stamps.Select(s => (s.ApplyId, s.Seq))).IsEquivalentTo([(hotApply, hotSeq), (archivedApply, archivedSeq)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("a replay through the archive folds the archived stamp too");
    await Assert.That(mark).IsEqualTo(archivedSeq).Because("a snapshot's stamp mark counts every stamp its row holds");
    await Assert.That(markers.Select(m => m.ApplyId)).IsEquivalentTo([unstampedApply])
      .Because("an apply whose stamp is archived reached the row: it is no marker of one it did not reach");
  }

  [Test]
  public async Task BothStampProbes_ReadTheirApplyIndex_NeverAScanAsync() {
    var sql = new CollectiveRetentionSql(ConnectionString);
    var model = await sql.ModelAsync();
    await sql.ExecuteAsync("""
      INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id)
      SELECT @m, gen_random_uuid(), gen_random_uuid(), g FROM generate_series(1, 20000) g;
      INSERT INTO wh_collective_stamps_archive (model_key, row_id, life_id, apply_id, seq)
      SELECT @m, gen_random_uuid(), gen_random_uuid(), g, nextval('wh_collective_stamp_seq') FROM generate_series(20001, 40000) g;
      ANALYZE wh_collective_stamps;
      ANALYZE wh_collective_stamps_archive;
      """, ("m", model));

    // The probe exactly as the database holds it, the apply id given: a call of the function is planned at run time, inside it.
    var body = await sql.ScalarAsync<string>("SELECT prosrc FROM pg_proc WHERE proname = '_wh_collective_apply_holds_stamps'");
    var probe = body.Trim().TrimEnd(';').Replace("p_apply_id", "30000", StringComparison.Ordinal);
    var plan = await sql.ScalarAsync<string>("EXPLAIN (FORMAT JSON) " + probe);

    await Assert.That(plan).Contains("ix_collective_stamps_apply").And.Contains("ix_collective_stamps_archive_apply")
      .Because("the gate, the sweep guard and the prune ask whether an apply holds a stamp, hot or archived, by one index read each");
    await Assert.That(plan).DoesNotContain("Seq Scan").Because("never a scan of either table, however many stamps it holds");
  }

  // A collective event with a commit sequence, so a re-decision can place it.
  private static async Task<Guid> _collectiveAsync(CollectiveRetentionSql sql, long commitSequence) {
    var id = Guid.CreateVersion7();
    await sql.ExecuteAsync(
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence) "
      + "VALUES (@e, @s, @s, 'Collective', 'Tests.Bonus, Tests', 1, @c)",
      ("e", id), ("s", Guid.CreateVersion7()), ("c", commitSequence));
    return id;
  }
}
