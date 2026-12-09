// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2967 on the REAL shape a census of one consumer found, across two services (<see cref="TwoServiceHarness"/>): a
/// consumer received the events of a short-lived stream (started, completed, failed) without the origin's positions; the
/// origin then purged the stream by policy, once nothing had been appended to it for its type's idle time. The consumer
/// asked for the positions and was answered "unknown" every day, so the events sat in no window the origin counts them in
/// while the origin's carried digest still counted them. The purge now keeps each position, and the consumer places them.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1175_APurgedEventKeepsItsPosition.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServicePurgedStreamPositionsTests : EFCoreTestBase {
  private const string STARTED = "TwoService.Contracts.SagaItemStarted, TwoService.Contracts";
  private const string COMPLETED = "TwoService.Contracts.SagaItemCompleted, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const string REASON = "Nothing was appended to the stream for its type's IdleTtl, and its end-of-life action purges it";

  [Test]
  public async Task AConsumerHoldingEventsOfAStreamTheOriginPurgedByPolicy_PlacesThemAtTheOriginsPositionsAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [STARTED, COMPLETED]);
    var item = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync(
      new TwoServiceEmit(item, STARTED, 0, null, PAYLOAD),
      new TwoServiceEmit(item, COMPLETED, 0, null, PAYLOAD));
    // Published before the origin's stamper reached them: the consumer holds them without the origin's position.
    await h.DeliverAsync(ids, withSequence: false);
    await h.CheckpointAsync();
    var positions = new List<long>();
    foreach (var id in ids) {
      positions.Add(await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", id)));
    }
    // A fingerprint of the stream's buckets as the origin answers them: each bucket's digest and count.
    const string BUCKET = """
      SELECT COALESCE(bit_xor(hashtextextended(event_type || ':' || digest_lo || ':' || digest_hi || ':' || event_count, 0)), 0)
      FROM wh_stream_digests WHERE stream_id = @s
      """;
    var bucketBefore = await TwoServiceHarness.CountAsync(h.Origin, BUCKET, ("s", item));

    await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT count(*) FROM wh_purge_streams(ARRAY[@s]::uuid[], false, @p, 0, 'stream-disposition', @r)",
      ("s", item), ("p", (Guid)TrackedGuid.New()), ("r", REASON));

    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, "SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", item)))
      .IsEqualTo(0L).Because("precondition: the origin purged the stream");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, BUCKET, ("s", item))).IsEqualTo(bucketBefore)
      .Because("the purge carries the stream's digest: the origin's bucket still counts the events (#2363)");

    _ = await h.RunConsumerPositionFillAsync();

    for (var i = 0; i < ids.Length; i++) {
      await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
          "SELECT COALESCE(origin_commit_sequence, -1) FROM wh_event_store WHERE event_id = @id", ("id", ids[i])))
        .IsEqualTo(positions[i])
        .Because("the origin answers the position it kept, so the consumer places the event where the origin counts it");
    }
  }
}
