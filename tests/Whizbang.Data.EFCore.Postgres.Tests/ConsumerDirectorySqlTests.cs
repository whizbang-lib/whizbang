// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Notifications;
using Whizbang.Data.Postgres.Addressing;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2847: the consumer directory in the service's own database (migration 931, D4): a service entry is the union of its
/// live instances' keep sets; a member no live instance keeps leaves only after the dwell, on the database clock (C4,
/// F17); one instance claims each window; generations are counters (C11); silence removes nothing, and only an operator
/// or opted-in automatic retirement does (D3); the directory survives a restart without any advertisement (C14).
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
[Category("Shard2")]
public class ConsumerDirectorySqlTests : EFCoreTestBase {
  private static readonly TimeSpan _interval = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan _dwell = TimeSpan.FromMinutes(15);

  private PgConsumerDirectoryStore _store() => new(
    Options.Create(new WhizbangNotificationOptions()),
    new ConfigurationBuilder().Build(),
    new DriverConnectionStringFallback(ConnectionString));

  private async Task _execAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private async Task<Guid> _liveInstanceAsync(string service, CancellationToken ct) {
    var id = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    await _execAsync("SELECT record_heartbeat(@id, @svc, 'host', 1, '{}'::jsonb)", ct, ("id", id), ("svc", service));
    return id;
  }

  private static ConsumerDirectoryAdvertisement _advertisement(string service, long generation, params string[] types) => new() {
    StreamId = ConsumerDirectoryAdvertisement.StreamFor(service),
    ServiceName = service,
    Generation = generation,
    ProtocolLevel = ConsumerDirectoryAdvertisement.PROTOCOL_LEVEL,
    Types = types,
    Namespaces = ["archive.ns"],
    AddressedTopics = ["orders.contracts"],
    Applied = [new ConsumerDirectoryAck("orders", 4)],
    Complete = true,
  };

  [Test]
  public async Task Claim_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync(CancellationToken cancellationToken) {
    var store = _store();
    var a = await _liveInstanceAsync("orders", cancellationToken);
    var b = await _liveInstanceAsync("orders", cancellationToken);
    var other = await _liveInstanceAsync("billing", cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(a, "orders", KeepSet.Create(["A, X", "Shared, X"], ["archive.ns"]), 1), cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(b, "orders", KeepSet.Create(["B, X", "Shared, X"], []), 0), cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(other, "billing", KeepSet.Create(["C, X"], []), 1), cancellationToken);

    var entry = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, cancellationToken);

    await Assert.That(entry!.ServiceName).IsEqualTo("orders");
    await Assert.That(entry.KeepSet.Types).IsEquivalentTo(["A, X", "B, X", "Shared, X"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(entry.KeepSet.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(entry.ProtocolLevel).IsEqualTo(0);
    await Assert.That(entry.Generation).IsEqualTo(1);
  }

  [Test]
  public async Task Claim_OnePerInterval_UnlessForcedAsync(CancellationToken cancellationToken) {
    var store = _store();
    var a = await _liveInstanceAsync("orders", cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(a, "orders", KeepSet.Create(["A, X"], []), 1), cancellationToken);

    var first = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, cancellationToken);
    var second = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, cancellationToken);
    var forced = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: true, cancellationToken);
    await _execAsync("UPDATE wh_keep_set_advertisers SET claimed_at = claimed_at - interval '61 seconds'", cancellationToken);
    var next = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, cancellationToken);

    await Assert.That(first).IsNotNull();
    await Assert.That(second).IsNull();
    await Assert.That(forced!.Generation).IsEqualTo(1);
    await Assert.That(next!.Generation).IsEqualTo(1).Because("the generation moves only when the set does");
  }

  [Test]
  public async Task Advertiser_TypeLeavesOnlyAfterDwell_OnTheDatabaseClockAsync(CancellationToken cancellationToken) {
    var store = _store();
    var a = await _liveInstanceAsync("orders", cancellationToken);
    var b = await _liveInstanceAsync("orders", cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(a, "orders", KeepSet.Create(["A, X"], []), 1), cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(b, "orders", KeepSet.Create(["B, X"], []), 1), cancellationToken);
    _ = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, cancellationToken);

    // b stops: its registry row goes, and with it its keep set at the next claim.
    await _execAsync("DELETE FROM wh_service_instances WHERE instance_id = @b", cancellationToken, ("b", b));
    var dwelling = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: true, cancellationToken);
    // Ten minutes pass on the database clock for B's last keep: still inside the dwell.
    await _execAsync("UPDATE wh_keep_set_members SET last_kept_at = last_kept_at - interval '10 minutes' WHERE name = 'B, X'", cancellationToken);
    var members = await store.ReadKeepSetMembersAsync("orders", cancellationToken);
    var stillDwelling = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: true, cancellationToken);
    await _execAsync("UPDATE wh_keep_set_members SET last_kept_at = last_kept_at - interval '6 minutes' WHERE name = 'B, X'", cancellationToken);
    var shrunk = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: true, cancellationToken);

    await Assert.That(dwelling!.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]);
    await Assert.That(members.Single(m => m.Name == "B, X").SinceLastKept).IsGreaterThanOrEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(members.Single(m => m.Name == "A, X").SinceLastKept).IsLessThan(TimeSpan.FromMinutes(1));
    await Assert.That(members.All(m => m.Kind == KeepSetMemberKinds.TYPE)).IsTrue();
    await Assert.That(stillDwelling!.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]);
    await Assert.That(stillDwelling.Generation).IsEqualTo(1);
    await Assert.That(shrunk!.KeepSet.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(shrunk.Generation).IsEqualTo(2);
    await Assert.That(await store.ReadKeepSetMembersAsync("unknown", cancellationToken)).IsEmpty();
  }

  [Test]
  public async Task Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync(CancellationToken cancellationToken) {
    var store = _store();

    var first = await store.RecordAdvertisementAsync(_advertisement("billing", 2, "A, X"), cancellationToken);
    await _execAsync("UPDATE wh_consumer_directory SET last_heard_at = last_heard_at - interval '1 hour'", cancellationToken);
    var repeat = await store.RecordAdvertisementAsync(_advertisement("billing", 2, "A, X"), cancellationToken);
    var older = await store.RecordAdvertisementAsync(_advertisement("billing", 1, "B, X"), cancellationToken);
    var entry = (await store.LoadAsync(cancellationToken)).Single();

    await Assert.That(first).IsTrue();
    await Assert.That(repeat).IsFalse();
    await Assert.That(older).IsFalse();
    await Assert.That(entry.Generation).IsEqualTo(2);
    await Assert.That(entry.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(entry.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(entry.AddressedTopics).IsEquivalentTo(["orders.contracts"]);
    await Assert.That(entry.Applied).IsEquivalentTo([new ConsumerDirectoryAck("orders", 4)]);
    await Assert.That(entry.Complete).IsTrue();
    await Assert.That(entry.ProtocolLevel).IsEqualTo(ConsumerDirectoryAdvertisement.PROTOCOL_LEVEL);
    await Assert.That(entry.HeardAgo).IsLessThan(TimeSpan.FromMinutes(1)).Because("the repeat refreshed when it was heard");
  }

  [Test]
  public async Task Directory_SurvivesRestart_WithoutAnyAdvertisementAsync(CancellationToken cancellationToken) {
    // C14: a new process (a new store over the same database) loads the directory warm from the table.
    _ = await _store().RecordAdvertisementAsync(_advertisement("billing", 3, "A, X"), cancellationToken);

    var restarted = await _store().LoadAsync(cancellationToken);

    await Assert.That(restarted.Single().ServiceName).IsEqualTo("billing");
    await Assert.That(restarted.Single().Generation).IsEqualTo(3);
  }

  [Test]
  public async Task Directory_AutomaticRetirement_RemovesOnlyEntriesSilentLongerThanTheLimitAsync(CancellationToken cancellationToken) {
    var store = _store();
    _ = await store.RecordAdvertisementAsync(_advertisement("gone", 1, "A, X"), cancellationToken);
    _ = await store.RecordAdvertisementAsync(_advertisement("alive", 1, "A, X"), cancellationToken);
    await _execAsync("UPDATE wh_consumer_directory SET last_heard_at = last_heard_at - interval '8 days' WHERE service_name = 'gone'", cancellationToken);

    var retired = await store.RetireSilentAsync(TimeSpan.FromDays(7), cancellationToken);

    await Assert.That(retired).IsEquivalentTo(["gone"]);
    await Assert.That((await store.LoadAsync(cancellationToken)).Select(e => e.ServiceName)).IsEquivalentTo(["alive"]);
    await Assert.That(await store.RetireAsync("alive", cancellationToken)).IsTrue();
    await Assert.That(await store.RetireAsync("alive", cancellationToken)).IsFalse();
  }

  [Test]
  public async Task Store_RequiresItsArguments_AndAConnectionAsync(CancellationToken cancellationToken) {
    var unconnected = new PgConsumerDirectoryStore(Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build());

    await Assert.That(async () => await unconnected.LoadAsync(cancellationToken)).Throws<InvalidOperationException>();
    await Assert.That(async () => await _store().RegisterInstanceKeepSetAsync(null!, cancellationToken)).Throws<ArgumentNullException>();
    await Assert.That(async () => await _store().RecordAdvertisementAsync(null!, cancellationToken)).Throws<ArgumentNullException>();
    await Assert.That(() => new PgConsumerDirectoryStore(null!, new ConfigurationBuilder().Build())).Throws<ArgumentNullException>();
    await Assert.That(() => new PgConsumerDirectoryStore(Options.Create(new WhizbangNotificationOptions()), null!)).Throws<ArgumentNullException>();
  }
}
