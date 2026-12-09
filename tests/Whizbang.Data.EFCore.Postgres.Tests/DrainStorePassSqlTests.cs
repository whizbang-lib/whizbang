// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using static Whizbang.Data.EFCore.Postgres.Tests.DrainStorePassFixture;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The drain stores the events it fetches (#2958, round 6 D5): <c>fetch_inbox_batch_stored</c> runs the store pass over
/// the streams it names when the instance holds an unstored event there, then returns what the older fetch returns. The
/// rows were leased and the ledger written by a committed claim, so 202's order holds by construction. Idempotent with
/// the claim's own pass, and a pass that cannot take a stream's lock steps aside, leaving the stream for the next fetch.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1142_TheDrainStoresTheEventsItFetches.sql</code-under-test>
[Category("Shard5")]
public class DrainStorePassSqlTests : EFCoreTestBase {
  [Test]
  public async Task TheDrainsFetch_StoresAHeldEventTheClaimLeftUnstored_AndReturnsItAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    var received = Received(stream);
    await StoreAsync(dbContext, conn, received);
    await LeaseAsync(conn, A, received);

    var fetched = await FetchStoredAsync(conn, A, stream);

    await Assert.That(fetched).IsEquivalentTo([received.MessageId]);
    await Assert.That(await StoredCountAsync(conn, received.MessageId)).IsEqualTo(1L);
    await Assert.That(await PerspectiveHolderAsync(conn, received.MessageId)).IsEqualTo(A)
      .Because("the claim's ledger row names the claimer, as when the claim's own pass ran");
  }

  [Test]
  public async Task TheDrainsFetch_InMapMode_QueuesThePerspectiveWorkToTheOwnerAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    _ = await MapModeAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    var received = Received(stream);
    await StoreAsync(dbContext, conn, received);
    await LeaseAsync(conn, A, received);

    _ = await FetchStoredAsync(conn, A, stream);

    await Assert.That(await PerspectiveHolderAsync(conn, received.MessageId)).IsEqualTo(A);
  }

  [Test]
  public async Task TheDrainsFetch_AfterTheClaimStoredTheStream_StoresNothingAgainAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    var received = Received(stream);
    await StoreAsync(dbContext, conn, received);
    await ClaimAsync(conn, A);
    var version = await ScalarAsync<int>(conn, "SELECT version FROM wh_event_store WHERE event_id = @e", ("e", received.MessageId));

    var fetched = await FetchStoredAsync(conn, A, stream);

    await Assert.That(fetched).IsEquivalentTo([received.MessageId]);
    await Assert.That(await StoredCountAsync(conn, received.MessageId)).IsEqualTo(1L);
    await Assert.That(await ScalarAsync<int>(conn, "SELECT version FROM wh_event_store WHERE event_id = @e", ("e", received.MessageId)))
      .IsEqualTo(version);
    await Assert.That(await ScalarAsync<long>(conn, "SELECT count(*) FROM wh_perspective_events WHERE event_id = @e", ("e", received.MessageId)))
      .IsEqualTo(1L);
  }

  [Test]
  public async Task TheDrainsFetch_StoresOnlyTheStreamsItNamesAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var named = Received((Guid)TrackedGuid.New());
    var other = Received((Guid)TrackedGuid.New());
    await StoreAsync(dbContext, conn, named, other);
    await LeaseAsync(conn, A, named, other);

    _ = await FetchStoredAsync(conn, A, named.StreamId!.Value);

    await Assert.That(await StoredCountAsync(conn, named.MessageId)).IsEqualTo(1L);
    await Assert.That(await StoredCountAsync(conn, other.MessageId)).IsEqualTo(0L).Because("the claim's pass, or that stream's fetch, stores it");
  }

  [Test]
  public async Task TheDrainsFetch_ReturnsWhatTheOlderFetchReturnsAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    var first = Received(stream);
    var second = Received(stream);
    await StoreAsync(dbContext, conn, first, second);
    await ClaimAsync(conn, A);

    var older = await ScalarAsync<string>(conn,
      "SELECT string_agg(f::text, '|' ORDER BY f.stream_id, f.stream_position) FROM fetch_inbox_batch_with_derivation_scheme(@s, @a, 100, NULL) f",
      ("s", new[] { stream }), ("a", A));
    var stored = await ScalarAsync<string>(conn,
      "SELECT string_agg(f::text, '|' ORDER BY f.stream_id, f.stream_position) FROM fetch_inbox_batch_stored(@s, @a, 100, NULL, 10000) f",
      ("s", new[] { stream }), ("a", A));

    await Assert.That(stored).IsEqualTo(older);
  }

  [Test]
  public async Task AStreamWhosePassStepsAside_IsStoredAndReturnedByTheNextFetchAsync() {
    // A concurrent claim of the same instance holding the stream's store lock: the drain's pass does not wait for it.
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    var received = Received(stream);
    await StoreAsync(dbContext, conn, received);
    await LeaseAsync(conn, A, received);
    var notices = new List<string>();
    conn.Notice += (_, e) => notices.Add(e.Notice.MessageText);
    await using var claim = await OpenAsync(ConnectionString);
    await using var holding = await claim.BeginTransactionAsync();
    await using (var hold = claim.CreateCommand()) {
      hold.Transaction = holding;
      hold.CommandText = "SELECT pg_advisory_xact_lock(hashtext('wh_event_store:' || @s::text))";
      hold.Parameters.AddWithValue("s", stream);
      _ = await hold.ExecuteScalarAsync();
    }

    var whileHeld = await FetchStoredAsync(conn, A, stream);
    await holding.CommitAsync();
    var afterwards = await FetchStoredAsync(conn, A, stream);

    await Assert.That(whileHeld).IsEmpty().Because("an unstored event is never fetched (230), and the pass stepped aside");
    await Assert.That(notices.Any(n => n.StartsWith("whizbang.inbox_store_stepped_aside=", StringComparison.Ordinal)
      && n.Contains(stream.ToString(), StringComparison.Ordinal))).IsTrue().Because("the step-aside names its streams");
    await Assert.That(afterwards).IsEquivalentTo([received.MessageId]).Because("nothing is stranded: the next fetch stores it");
    await Assert.That(await StoredCountAsync(conn, received.MessageId)).IsEqualTo(1L);
  }
}
