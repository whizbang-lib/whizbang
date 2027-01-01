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
/// #2847: the consumer directory in the service's own database (migration 931, D4): a service's own set is the union of
/// its live instances' keep sets; a member no live instance keeps leaves only after the dwell, on the database clock (C4,
/// F17), and the rebuild says when the next one is due; only the rebuild that moved the generation reports the change;
/// a peer's newer generation replaces an older one (C11); a hash is compared with the one held; the kind is consumed or
/// authored; silence removes nothing and only retirement does (D3); the directory survives a restart (C14).
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
[Category("Shard2")]
public class ConsumerDirectorySqlTests : EFCoreTestBase {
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

  private static ConsumerDirectoryEntry _entry(string service, long generation, string hash, params string[] types) =>
    new(service, ConsumerDirectoryKinds.CONSUMED, generation, hash, 1, types, ["archive.ns"], true, TimeSpan.Zero);

  [Test]
  public async Task Build_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync(CancellationToken cancellationToken) {
    var store = _store();
    var a = await _liveInstanceAsync("orders", cancellationToken);
    var b = await _liveInstanceAsync("orders", cancellationToken);
    var other = await _liveInstanceAsync("billing", cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(a, "orders", KeepSet.Create(["A, X", "Shared, X"], ["archive.ns"]), 1), cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(b, "orders", KeepSet.Create(["B, X", "Shared, X"], []), 0), cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(other, "billing", KeepSet.Create(["C, X"], []), 1), cancellationToken);

    var built = await store.BuildServiceKeepSetAsync("orders", _dwell, cancellationToken);
    var again = await store.BuildServiceKeepSetAsync("orders", _dwell, cancellationToken);

    await Assert.That(built.ServiceName).IsEqualTo("orders");
    await Assert.That(built.KeepSet.Types).IsEquivalentTo(["A, X", "B, X", "Shared, X"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(built.KeepSet.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(built.ProtocolLevel).IsEqualTo(0);
    await Assert.That(built.Generation).IsEqualTo(1);
    await Assert.That(built.Changed).IsTrue();
    await Assert.That(built.ShrinkDueIn).IsNull();
    await Assert.That(again.Changed).IsFalse().Because("only the rebuild that moved the generation reports the change");
    await Assert.That(again.Generation).IsEqualTo(1);
  }

  /// <summary>
  /// #3375: an instance on a library that can't say which versions it reads is there beside one that can. Only the database
  /// knows, so it says version 1 for it, until the last such instance is gone and the dwell has passed.
  /// </summary>
  [Test]
  public async Task Build_WithAnInstanceThatCanNotSayItsVersions_SaysTheFirstForItAsync(CancellationToken cancellationToken) {
    var store = _store();
    var old = await _liveInstanceAsync("orders", cancellationToken);
    var deployed = await _liveInstanceAsync("orders", cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(old, "orders", KeepSet.Create(["Shop.Cart, X"], []), 1), cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(deployed, "orders", KeepSet.Create(["Shop.Cart, X", "Shop.Cart@3", "my@key@12"], []), 2), cancellationToken);

    var rolling = await store.BuildServiceKeepSetAsync("orders", _dwell, cancellationToken);
    await _execAsync("DELETE FROM wh_service_instances WHERE instance_id = @old", cancellationToken, (nameof(old), old));
    await _execAsync("UPDATE wh_keep_set_members SET last_kept_at = last_kept_at - interval '16 minutes' WHERE name LIKE '%@1'", cancellationToken);
    var deployedEverywhere = await store.BuildServiceKeepSetAsync("orders", _dwell, cancellationToken);

    await Assert.That(rolling.KeepSet.Types).IsEquivalentTo(["Shop.Cart, X", "Shop.Cart@1", "Shop.Cart@3", "my@key@1", "my@key@12"]);
    await Assert.That(deployedEverywhere.KeepSet.Types).IsEquivalentTo(["Shop.Cart, X", "Shop.Cart@3", "my@key@12"]);
    await Assert.That(deployedEverywhere.Changed).IsTrue().Because("the other services have to hear that it caught up");
  }

  [Test]
  public async Task Build_TypeLeavesOnlyAfterDwell_OnTheDatabaseClockAsync(CancellationToken cancellationToken) {
    var store = _store();
    var a = await _liveInstanceAsync("orders", cancellationToken);
    var b = await _liveInstanceAsync("orders", cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(a, "orders", KeepSet.Create(["A, X"], []), 1), cancellationToken);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(b, "orders", KeepSet.Create(["B, X"], []), 1), cancellationToken);
    _ = await store.BuildServiceKeepSetAsync("orders", _dwell, cancellationToken);

    // b stops: its registry row goes, and with it its keep set at the next rebuild.
    await _execAsync("DELETE FROM wh_service_instances WHERE instance_id = @b", cancellationToken, ("b", b));
    // Ten minutes pass on the database clock for B's last keep: still inside the dwell.
    await _execAsync("UPDATE wh_keep_set_members SET last_kept_at = last_kept_at - interval '10 minutes' WHERE name = 'B, X'", cancellationToken);
    var dwelling = await store.BuildServiceKeepSetAsync("orders", _dwell, cancellationToken);
    var members = await store.ReadKeepSetMembersAsync("orders", cancellationToken);
    await _execAsync("UPDATE wh_keep_set_members SET last_kept_at = last_kept_at - interval '6 minutes' WHERE name = 'B, X'", cancellationToken);
    var shrunk = await store.BuildServiceKeepSetAsync("orders", _dwell, cancellationToken);

    await Assert.That(dwelling.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]);
    await Assert.That(dwelling.Changed).IsFalse();
    await Assert.That(dwelling.ShrinkDueIn!.Value).IsBetween(TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5))
      .Because("B, X was last kept ten minutes ago, so it leaves in about five");
    await Assert.That(members.Single(m => m.Name == "B, X").SinceLastKept).IsGreaterThanOrEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(members.Single(m => m.Name == "A, X").SinceLastKept).IsLessThan(TimeSpan.FromMinutes(1));
    await Assert.That(members.All(m => m.Kind == KeepSetMemberKinds.TYPE)).IsTrue();
    await Assert.That(shrunk.KeepSet.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(shrunk.Generation).IsEqualTo(2);
    await Assert.That(shrunk.Changed).IsTrue();
    await Assert.That(shrunk.ShrinkDueIn).IsNull();
    await Assert.That(await store.ReadKeepSetMembersAsync("unknown", cancellationToken)).IsEmpty();
  }

  [Test]
  public async Task Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync(CancellationToken cancellationToken) {
    var store = _store();

    var first = await store.RecordEntryAsync(_entry("billing", 2, "h2", "A, X"), cancellationToken);
    await _execAsync("UPDATE wh_consumer_directory SET last_heard_at = last_heard_at - interval '1 hour'", cancellationToken);
    var repeat = await store.RecordEntryAsync(_entry("billing", 2, "h2", "A, X"), cancellationToken);
    var older = await store.RecordEntryAsync(_entry("billing", 1, "h1", "B, X"), cancellationToken);
    var authored = await store.RecordEntryAsync(_entry("billing", 1, "ha", "Z, X") with { Kind = ConsumerDirectoryKinds.AUTHORED }, cancellationToken);
    var entries = await store.LoadAsync(cancellationToken);
    var entry = entries.Single(e => e.Kind == ConsumerDirectoryKinds.CONSUMED);

    await Assert.That(first).IsTrue();
    await Assert.That(repeat).IsFalse();
    await Assert.That(older).IsFalse();
    await Assert.That(authored).IsTrue().Because("the table allows the authored kind beside the consumed one (#2059)");
    await Assert.That(entries).Count().IsEqualTo(2);
    await Assert.That(entry.Generation).IsEqualTo(2);
    await Assert.That(entry.KeepSetHash).IsEqualTo("h2");
    await Assert.That(entry.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(entry.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(entry.Complete).IsTrue();
    await Assert.That(entry.ProtocolLevel).IsEqualTo(1);
    await Assert.That(entry.HeardAgo).IsLessThan(TimeSpan.FromMinutes(1)).Because("the repeat refreshed when it was heard");
    await Assert.That(async () => await store.RecordEntryAsync(_entry("billing", 3, "h", "A, X") with { Kind = "invented" }, cancellationToken))
      .Throws<PostgresException>().Because("the kind is consumed or authored");
  }

  [Test]
  public async Task NoteHeard_ComparesTheHash_AndRefreshesHeardAndTheProtocolAsync(CancellationToken cancellationToken) {
    var store = _store();
    _ = await store.RecordEntryAsync(_entry("billing", 2, "h2", "A, X"), cancellationToken);
    await _execAsync("UPDATE wh_consumer_directory SET last_heard_at = last_heard_at - interval '1 hour'", cancellationToken);

    var unknown = await store.NoteHeardAsync("nobody", ConsumerDirectoryKinds.CONSUMED, "h", 1, cancellationToken);
    var matches = await store.NoteHeardAsync("billing", ConsumerDirectoryKinds.CONSUMED, "h2", 3, cancellationToken);
    var differs = await store.NoteHeardAsync("billing", ConsumerDirectoryKinds.CONSUMED, "h3", 3, cancellationToken);
    var entry = (await store.LoadAsync(cancellationToken)).Single();

    await Assert.That(unknown).IsEqualTo(HeldHashComparison.Unknown);
    await Assert.That(matches).IsEqualTo(HeldHashComparison.Matches);
    await Assert.That(differs).IsEqualTo(HeldHashComparison.Differs);
    await Assert.That(entry.HeardAgo).IsLessThan(TimeSpan.FromMinutes(1));
    await Assert.That(entry.ProtocolLevel).IsEqualTo(3);
    await Assert.That(entry.KeepSetHash).IsEqualTo("h2");
  }

  [Test]
  public async Task Directory_SurvivesRestart_WithoutAnyHandshakeAsync(CancellationToken cancellationToken) {
    // C14: a new process (a new store over the same database) loads the directory warm from the table.
    _ = await _store().RecordEntryAsync(_entry("billing", 3, "h3", "A, X"), cancellationToken);

    var restarted = await _store().LoadAsync(cancellationToken);

    await Assert.That(restarted.Single().ServiceName).IsEqualTo("billing");
    await Assert.That(restarted.Single().Generation).IsEqualTo(3);
  }

  [Test]
  public async Task Retire_RemovesEveryKindOfTheService_AndSilenceRemovesNothingAsync(CancellationToken cancellationToken) {
    var store = _store();
    _ = await store.RecordEntryAsync(_entry("gone", 1, "h", "A, X"), cancellationToken);
    _ = await store.RecordEntryAsync(_entry("gone", 1, "h", "A, X") with { Kind = ConsumerDirectoryKinds.AUTHORED }, cancellationToken);
    _ = await store.RecordEntryAsync(_entry("alive", 1, "h", "A, X"), cancellationToken);
    await _execAsync("UPDATE wh_consumer_directory SET last_heard_at = last_heard_at - interval '400 days'", cancellationToken);

    await Assert.That(await store.LoadAsync(cancellationToken)).Count().IsEqualTo(3);
    await Assert.That(await store.RetireAsync("gone", cancellationToken)).IsTrue();
    await Assert.That(await store.RetireAsync("gone", cancellationToken)).IsFalse();
    await Assert.That((await store.LoadAsync(cancellationToken)).Select(e => e.ServiceName)).IsEquivalentTo(["alive"]);
  }

  [Test]
  public async Task Store_RequiresItsArguments_AndAConnectionAsync(CancellationToken cancellationToken) {
    var unconnected = new PgConsumerDirectoryStore(Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build());

    await Assert.That(async () => await unconnected.LoadAsync(cancellationToken)).Throws<InvalidOperationException>();
    await Assert.That(async () => await _store().RegisterInstanceKeepSetAsync(null!, cancellationToken)).Throws<ArgumentNullException>();
    await Assert.That(async () => await _store().RecordEntryAsync(null!, cancellationToken)).Throws<ArgumentNullException>();
    await Assert.That(() => new PgConsumerDirectoryStore(null!, new ConfigurationBuilder().Build())).Throws<ArgumentNullException>();
    await Assert.That(() => new PgConsumerDirectoryStore(Options.Create(new WhizbangNotificationOptions()), null!)).Throws<ArgumentNullException>();
  }
}
