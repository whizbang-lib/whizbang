// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using static Whizbang.Data.EFCore.Postgres.Tests.DrainStorePassFixture;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The intake owner on the outbox and on perspective work (#2958, round 6 C7, extended by the owner's ruling): as for the
/// inbox, in map mode each new row records the owner of its partition in the insert that already writes it
/// (<c>store_outbox_messages</c>, both emit chains, <c>store_perspective_events</c>); NULL in legacy mode. Flips
/// rewrite it for the moved partitions, the maintainer re-stamps a row written under an owner whose partitions flipped,
/// and a renumbered outbox row loses it.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1143_OutboxAndPerspectiveRowsNameTheirIntakeOwner.sql</code-under-test>
[Category("Shard5")]
public class IntakeOwnerQueuesSqlTests : EFCoreTestBase {
  [Test]
  public async Task StoreOutbox_InMapMode_RecordsEachRowsPartitionOwner_LeasedOrNotAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var toB = await _storeOutboxAsync(conn, await StreamOnAsync(conn, odd: true), leased: false);
    var toA = await _storeOutboxAsync(conn, await StreamOnAsync(conn, odd: false), leased: true);

    await Assert.That(await _outboxOwnerAsync(conn, toB)).IsEqualTo(B);
    await Assert.That(await _outboxOwnerAsync(conn, toA)).IsEqualTo(A);
  }

  [Test]
  public async Task StoreOutbox_InLegacyMode_RecordsNoIntakeOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);

    var id = await _storeOutboxAsync(conn, await StreamOnAsync(conn, odd: true), leased: false);

    await Assert.That(await _outboxOwnerAsync(conn, id)).IsNull();
  }

  [Test]
  public async Task StorePerspectiveEvents_InMapMode_RecordsThePartitionsOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    var eventId = (Guid)TrackedGuid.New();

    await ExecAsync(conn, "SELECT count(*) FROM store_perspective_events(@p::jsonb, @a, NOW() + INTERVAL '5 minutes', NOW(), 10000)",
      ("p", $$"""[{"StreamId":"{{odd}}","PerspectiveName":"{{DrainStorePassFixture.PERSPECTIVE}}","EventId":"{{eventId}}"}]"""), ("a", A));

    await Assert.That(await _perspectiveOwnerAsync(conn, eventId)).IsEqualTo(B);
  }

  [Test]
  public async Task TheInboxChain_InMapMode_QueuesPerspectiveWorkNamingThePartitionsOwnerAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var received = Received(await StreamOnAsync(conn, odd: true));
    await DrainStorePassFixture.StoreAsync(dbContext, conn, received);

    await ClaimAsync(conn, B);

    await Assert.That(await _perspectiveOwnerAsync(conn, received.MessageId)).IsEqualTo(B);
  }

  [Test]
  public async Task TheOutboxChain_InMapMode_QueuesPerspectiveWorkNamingThePartitionsOwner_EvenWhenAnotherInstanceWroteItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await _associateAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    var id = await _storeOutboxAsync(conn, odd, leased: true, isEvent: true);

    await ExecAsync(conn, "SELECT _emit_event_store_chain(ARRAY[@id]::uuid[], @a, NOW() + INTERVAL '5 minutes', NOW(), 10000)",
      ("id", id), ("a", A));

    await Assert.That(await _perspectiveOwnerAsync(conn, id)).IsEqualTo(B)
      .Because("A committed the event, but its perspective work is queued unleased for B, which owns the partition");
  }

  [Test]
  public async Task Ack_RewritesTheIntakeOwnerOfTheOutboxAndPerspectiveRowsOfTheMovedPartitionsAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    var outbox = await _storeOutboxAsync(conn, odd, leased: false);
    var eventId = (Guid)TrackedGuid.New();
    await ExecAsync(conn, "SELECT count(*) FROM store_perspective_events(@p::jsonb, NULL, NULL, NOW(), 10000)",
      ("p", $$"""[{"StreamId":"{{odd}}","PerspectiveName":"{{DrainStorePassFixture.PERSPECTIVE}}","EventId":"{{eventId}}"}]"""));
    var before = (await _outboxOwnerAsync(conn, outbox), await _perspectiveOwnerAsync(conn, eventId));
    await PublishAsync(conn, role, [A, B]);

    await HandOverAllAsync(conn, A);

    await Assert.That(before.Item1).IsEqualTo(A);
    await Assert.That(before.Item2).IsEqualTo(A);
    await Assert.That(await _outboxOwnerAsync(conn, outbox)).IsEqualTo(B);
    await Assert.That(await _perspectiveOwnerAsync(conn, eventId)).IsEqualTo(B);
  }

  [Test]
  public async Task TheReStamp_CorrectsAnOutboxAndAPerspectiveRowWrittenUnderTheFormerOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    var outbox = await _storeOutboxAsync(conn, odd, leased: false);
    var eventId = (Guid)TrackedGuid.New();
    await ExecAsync(conn, "SELECT count(*) FROM store_perspective_events(@p::jsonb, NULL, NULL, NOW(), 10000)",
      ("p", $$"""[{"StreamId":"{{odd}}","PerspectiveName":"{{DrainStorePassFixture.PERSPECTIVE}}","EventId":"{{eventId}}"}]"""));
    // As a store that read A before the flip and committed after it leaves them.
    await ExecAsync(conn, """
      UPDATE wh_outbox SET intake_owner = @a WHERE message_id = @o;
      UPDATE wh_perspective_events SET intake_owner = @a WHERE event_id = @e;
      """, ("a", A), ("o", outbox), ("e", eventId));

    _ = await ScalarAsync<int>(conn, "SELECT wh_release_lapsed_leases(INTERVAL '10 minutes')");

    await Assert.That(await _outboxOwnerAsync(conn, outbox)).IsEqualTo(B);
    await Assert.That(await _perspectiveOwnerAsync(conn, eventId)).IsEqualTo(B);
  }

  [Test]
  public async Task Recompute_ARenumberedOutboxRow_LosesItsIntakeOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var stream = await StreamOnAsync(conn, odd: true);
    while (await ScalarAsync<bool>(conn, "SELECT compute_partition(@s, 4) = compute_partition(@s, 10000)", ("s", stream))) {
      stream = await StreamOnAsync(conn, odd: true);
    }
    var id = await _storeOutboxAsync(conn, stream, leased: false, partitionCount: 4);
    var storedUnder = await _outboxOwnerAsync(conn, id);

    await ExecAsync(conn, "SELECT count(*) FROM recompute_partition_numbers(10000)");

    await Assert.That(storedUnder.HasValue).IsTrue();
    await Assert.That(await _outboxOwnerAsync(conn, id)).IsNull();
  }

  // --- helpers ---------------------------------------------------------------------------------------------------

  private static async Task<Guid> _storeOutboxAsync(
      NpgsqlConnection conn, Guid stream, bool leased, bool isEvent = false, int partitionCount = 10000) {
    var id = (Guid)TrackedGuid.New();
    var type = isEvent ? EVENT_TYPE : "TestMessage";
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = leased
      ? "SELECT count(*) FROM store_outbox_messages(@p::jsonb, @a, NOW() + INTERVAL '5 minutes', NOW(), @count)"
      : "SELECT count(*) FROM store_outbox_messages(@p::jsonb, NULL, NULL, NOW(), @count)";
    cmd.Parameters.AddWithValue("p", $$"""
      [{"MessageId":"{{id}}","Destination":"test-topic","MessageType":"{{type}}","EnvelopeType":"MessageEnvelope",
        "Envelope":{"p":{"n":1} },"Metadata":{},"Scope":null,"StreamId":"{{stream}}","IsEvent":{{(isEvent ? "true" : "false")}}}]
      """);
    cmd.Parameters.AddWithValue("a", A);
    cmd.Parameters.AddWithValue("count", partitionCount);
    _ = await cmd.ExecuteScalarAsync();
    return id;
  }

  private static Task _associateAsync(NpgsqlConnection conn) =>
    ExecAsync(conn, """
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @type, 'perspective', @target, 'test-svc', @type, NOW(), NOW())
      ON CONFLICT DO NOTHING
      """, ("type", EVENT_TYPE), ("target", DrainStorePassFixture.PERSPECTIVE));

  private static async Task<Guid?> _outboxOwnerAsync(NpgsqlConnection conn, Guid id) =>
    await ScalarAsync<object>(conn, "SELECT intake_owner FROM wh_outbox WHERE message_id = @m", ("m", id)) is Guid owner ? owner : null;

  private static async Task<Guid?> _perspectiveOwnerAsync(NpgsqlConnection conn, Guid eventId) =>
    await ScalarAsync<object>(conn, "SELECT intake_owner FROM wh_perspective_events WHERE event_id = @e LIMIT 1", ("e", eventId)) is Guid owner
      ? owner : null;
}
