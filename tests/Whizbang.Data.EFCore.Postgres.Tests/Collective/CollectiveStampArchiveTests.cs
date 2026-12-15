// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Data.Dapper.Postgres.Tests;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// Stamps are archived with their data (#3028 D4, option a, the owner's decision of 2026-12-14): archiving a stream's
/// prefix, or the whole stream, moves the stamps anchored in the archived history beside the archive
/// (<c>wh_collective_stamps_archive</c>), so the hot table holds only the stamps of hot history. A replay or rebuild that
/// reads history through the archive reads those stamps too, so live, rewind and rebuild still agree.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStamps.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard8")]
public class CollectiveStampArchiveTests {
  [Test]
  public async Task AnArchivedPrefixsStamps_MoveBesideIt_AndARebuildReadsThemThroughTheArchiveAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    var count = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope(), Value = 3 });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, credit5);
    await h.ApplyAsync(count);
    var bonusSeq = (await h.StampsAsync(a, bonus)).Single().Seq;
    var countSeq = (await h.StampsAsync(a, count)).Single().Seq;

    await h.ArchivePrefixAsync(a, 2);
    var rebuilt = await h.RebuildResultAsync(a);

    await Assert.That(await h.StampSeqsInAsync("wh_collective_stamps", a)).IsEquivalentTo([countSeq])
      .Because("the hot table holds only the stamps of hot history: the count is anchored at the credit of 5");
    await Assert.That(await h.StampSeqsInAsync("wh_collective_stamps_archive", a)).IsEquivalentTo([bonusSeq])
      .Because("the bonus is anchored at the credit of 100, which the prefix took into the archive");
    await Assert.That(rebuilt.Success).IsTrue().Because(rebuilt.Error ?? "the rebuild succeeds");
    await Assert.That((await h.FieldAsync(a, "Bonus"), await h.FieldAsync(a, "Counter"))).IsEqualTo(("10", "3"))
      .Because("the rebuild read the bonus's stamp through the archive with the history it is anchored in");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AStreamArchivedWhole_TakesEveryAnchoredStampWithIt_InEitherStoreAsync(bool objects) {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    var seq = (await h.StampsAsync(a, bonus)).Single().Seq;
    IArchiveStore store = objects
      ? new PostgresObjectArchiveStore(h.Services.GetRequiredService<PostgresArchiveConnection>(),
        new InMemoryArchiveObjectStore(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
          new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 }),
        logger: null, new FakeTimeProvider(), metrics: null)
      : h.Archive();

    var written = await store.WriteAsync(ArchiveBatch.WholeStream(a));

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(await h.StampSeqsInAsync("wh_collective_stamps", a)).IsEmpty();
    await Assert.That(await h.StampSeqsInAsync("wh_collective_stamps_archive", a)).IsEquivalentTo([seq]);
  }

  // #3028 D4: the archive moves the stamps itself (wh_archive_stream calls the hook in its own transaction), so a caller of
  // the function moves them as either store does, and each store's archive moves them exactly once.
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AnArchiveThroughEitherStore_MovesTheStampsOnce_InTheArchivesOwnCallAsync(bool objects) {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    var seq = (await h.StampsAsync(a, bonus)).Single().Seq;
    // Counts each call of the hook and passes it on to the real move.
    await h.ExecuteAsync("""
      CREATE TABLE hook_calls (stream_id UUID, moved BIGINT);
      ALTER FUNCTION _wh_archive_collective_stamps(UUID) RENAME TO _wh_archive_collective_stamps_counted;
      CREATE FUNCTION _wh_archive_collective_stamps(p_stream_id UUID) RETURNS BIGINT AS $$
        INSERT INTO hook_calls SELECT p_stream_id, _wh_archive_collective_stamps_counted(p_stream_id) RETURNING moved
      $$ LANGUAGE sql
      """);
    IArchiveStore store = objects
      ? new PostgresObjectArchiveStore(h.Services.GetRequiredService<PostgresArchiveConnection>(),
        new InMemoryArchiveObjectStore(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
          new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 }),
        logger: null, new FakeTimeProvider(), metrics: null)
      : h.Archive();

    var written = await store.WriteAsync(ArchiveBatch.WholeStream(a));

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(await h.ScalarAsync<string>("SELECT string_agg(stream_id || ':' || moved, ',') FROM hook_calls"))
      .IsEqualTo($"{a}:1").Because("the archive moved the stream's one stamp in one call of the hook, not one per caller");
    await Assert.That(await h.StampSeqsInAsync("wh_collective_stamps_archive", a)).IsEquivalentTo([seq]);
  }

  [Test]
  public async Task TheArchiveFunctionItself_MovesTheStampsAnchoredInWhatItArchivedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    var count = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope(), Value = 3 });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, credit5);
    await h.ApplyAsync(count);
    var bonusSeq = (await h.StampsAsync(a, bonus)).Single().Seq;
    var countSeq = (await h.StampsAsync(a, count)).Single().Seq;

    var status = await h.ScalarAsync<string>("SELECT archive_status FROM wh_archive_stream(@s, 2, 'table://test')", ("s", a));

    await Assert.That(status).IsEqualTo("archived");
    await Assert.That(await h.StampSeqsInAsync("wh_collective_stamps", a)).IsEquivalentTo([countSeq])
      .Because("the count's anchor, the credit of 5, is still hot");
    await Assert.That(await h.StampSeqsInAsync("wh_collective_stamps_archive", a)).IsEquivalentTo([bonusSeq])
      .Because("wh_archive_stream moved the bonus's stamp with the prefix it archived, with no store to ask it");
  }
}
