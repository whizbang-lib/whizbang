// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.OperatingMode;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2712: the database side of the operating state (migration 860) and its store. A runtime request, its history row
/// and its announcement commit together; the first binding wins; a rebind replaces the binding, drops every provisional
/// one and is audited; a restored copy keeps one provisional binding per place beside the bound row.
/// </summary>
/// <docs>operations/operating-mode/environment-fence</docs>
[Category("Shard2")]
public class OperatingStateSqlTests : EFCoreTestBase {
  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(30);

  private async Task<NpgsqlConnection> _openAsync(CancellationToken ct) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    return conn;
  }

  private PgOperatingStateStore _store() => new(
    Options.Create(new WhizbangNotificationOptions()),
    new ConfigurationBuilder().Build(),
    new DriverConnectionStringFallback(ConnectionString));

  private async Task<List<string>> _historyAsync(CancellationToken ct) {
    await using var conn = await _openAsync(ct);
    await using var cmd = new NpgsqlCommand(
      "SELECT source || ':' || from_mode || '->' || to_mode || ':' || actor FROM wh_operating_state_history ORDER BY id", conn);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    var rows = new List<string>();
    while (await reader.ReadAsync(ct)) {
      rows.Add(reader.GetString(0));
    }
    return rows;
  }

  private static EnvironmentBinding _binding(Guid id, string host, string? env = "env-a") =>
    new(id, new EnvironmentIdentity(host, "app", "bus.example", env), DateTimeOffset.UnixEpoch, "instance-1");

  [Test]
  public async Task RequestOperatingMode_WritesTheRowItsHistoryAndTheAnnouncement_InSequenceAsync(CancellationToken cancellationToken) {
    var store = _store();
    var listener = await _openAsync(cancellationToken);
    await using var listening = listener;
    var payloads = new List<string>();
    listener.Notification += (_, e) => {
      if (e.Channel == PgSignalWire.OPERATING_STATE_CHANNEL) {
        payloads.Add(e.Payload);
      }
    };
    await using (var listen = new NpgsqlCommand($"LISTEN \"{PgSignalWire.OPERATING_STATE_CHANNEL}\"", listener)) {
      _ = await listen.ExecuteNonQueryAsync(cancellationToken);
    }
    var first = Guid.Parse("11111111-1111-4111-8111-111111111111");
    var binding = Guid.Parse("22222222-2222-4222-8222-222222222222");

    var isolated = await store.WriteAsync(OperatingModes.ISOLATED, first, "incident", "operator-1", binding, cancellationToken);
    await _awaitAsync(listener, cancellationToken);
    var released = await store.WriteAsync(OperatingModes.NORMAL, first, "over", "operator-1", null, cancellationToken);
    await _awaitAsync(listener, cancellationToken);

    await Assert.That(isolated.Sequence).IsEqualTo(1);
    await Assert.That(released.Sequence).IsEqualTo(2);
    await Assert.That(payloads).IsEquivalentTo(["1", "2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    var row = await store.ReadAsync(cancellationToken);
    await Assert.That(row!.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(row.RequestId).IsEqualTo(first);
    await Assert.That(row.BindingId).IsNull();
    await Assert.That(row.Sequence).IsEqualTo(2);
    await Assert.That(await _historyAsync(cancellationToken))
      .IsEquivalentTo(["Runtime:Normal->Isolated:operator-1", "Runtime:Isolated->Normal:operator-1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

    // A decision: recorded in the durable signal log too, so an instance that missed the notification is told.
    await using var conn = await _openAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand("SELECT count(*) FROM wh_signals WHERE wire_name = 'operating-state-changed'", conn);
    await Assert.That((long)(await cmd.ExecuteScalarAsync(cancellationToken))!).IsEqualTo(2);
  }

  [Test]
  public async Task RequestOperatingMode_InsideATransactionThatRollsBack_LeavesNoTraceAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await using (var tx = await conn.BeginTransactionAsync(cancellationToken)) {
      await using var cmd = new NpgsqlCommand(
        "SELECT * FROM wh_request_operating_mode('Isolated', gen_random_uuid(), 'r', 'a', NULL)", conn, tx);
      _ = await cmd.ExecuteNonQueryAsync(cancellationToken);
      await tx.RollbackAsync(cancellationToken);
    }

    await Assert.That(await _store().ReadAsync(cancellationToken)).IsNull();
    await Assert.That(await _historyAsync(cancellationToken)).IsEmpty();
  }

  [Test]
  public async Task RecordHistory_AppendsOneRowAsync(CancellationToken cancellationToken) {
    await _store().RecordAsync(OperatingStateSource.Fence, "Normal", "Isolated", "restored copy", "environment-fence", cancellationToken);

    await Assert.That(await _historyAsync(cancellationToken)).IsEquivalentTo(["Fence:Normal->Isolated:environment-fence"]);
  }

  [Test]
  public async Task BindEnvironment_TheFirstBindingWins_ASecondReadsItBackAsync(CancellationToken cancellationToken) {
    var store = _store();
    await Assert.That(await store.ReadBindingAsync(cancellationToken)).IsNull();
    var first = _binding(Guid.Parse("11111111-1111-4111-8111-111111111111"), "db.example");
    var second = _binding(Guid.Parse("22222222-2222-4222-8222-222222222222"), "db.other", env: null);

    var won = await store.BindAsync(first, cancellationToken);
    var lost = await store.BindAsync(second, cancellationToken);

    await Assert.That(won).IsEqualTo(first);
    await Assert.That(lost).IsEqualTo(first);
    await Assert.That(await store.ReadBindingAsync(cancellationToken)).IsEqualTo(first);
  }

  [Test]
  public async Task RebindEnvironment_ReplacesTheBinding_DropsProvisionals_AndAuditsAsync(CancellationToken cancellationToken) {
    var store = _store();
    var source = _binding(Guid.Parse("11111111-1111-4111-8111-111111111111"), "db.source");
    _ = await store.BindAsync(source, cancellationToken);
    var provisional = _binding(Guid.Parse("33333333-3333-4333-8333-333333333333"), "db.copy");
    _ = await store.RecordProvisionalAsync(provisional, cancellationToken);
    var rebound = _binding(Guid.Parse("44444444-4444-4444-8444-444444444444"), "db.copy") with { BoundBy = "operator-1" };

    await store.RebindAsync(rebound, "promoted", cancellationToken);

    await Assert.That(await store.ReadBindingAsync(cancellationToken)).IsEqualTo(rebound);
    await Assert.That(await store.ReadProvisionalAsync(provisional.Identity, cancellationToken)).IsNull();
    await Assert.That(await _historyAsync(cancellationToken)).IsEquivalentTo([
      "Fence:binding 11111111-1111-4111-8111-111111111111->binding 44444444-4444-4444-8444-444444444444:operator-1",
    ]);
  }

  [Test]
  public async Task RecordProvisionalBinding_KeepsOnePerPlace_BesideTheBoundRowAsync(CancellationToken cancellationToken) {
    var store = _store();
    var source = _binding(Guid.Parse("11111111-1111-4111-8111-111111111111"), "db.source");
    _ = await store.BindAsync(source, cancellationToken);
    var first = _binding(Guid.Parse("33333333-3333-4333-8333-333333333333"), "db.copy", env: null);
    var second = _binding(Guid.Parse("55555555-5555-4555-8555-555555555555"), "db.copy", env: null);

    var kept = await store.RecordProvisionalAsync(first, cancellationToken);
    var again = await store.RecordProvisionalAsync(second, cancellationToken);

    await Assert.That(kept).IsEqualTo(first);
    await Assert.That(again).IsEqualTo(first);
    await Assert.That(await store.ReadProvisionalAsync(first.Identity, cancellationToken)).IsEqualTo(first);
    await Assert.That(await store.ReadProvisionalAsync(first.Identity with { DatabaseHost = "db.elsewhere" }, cancellationToken)).IsNull();
    // The restored binding stays the bound row.
    await Assert.That(await store.ReadBindingAsync(cancellationToken)).IsEqualTo(source);
  }

  [Test]
  public async Task CurrentDatabase_IsTheHostAndDatabaseTheConnectionReachedAsync(CancellationToken cancellationToken) {
    var builder = new NpgsqlConnectionStringBuilder(ConnectionString);

    var (host, database) = await _store().CurrentDatabaseAsync(cancellationToken);

    await Assert.That(host).IsEqualTo(builder.Host!.ToLowerInvariant());
    await Assert.That(database).IsEqualTo(builder.Database);
  }

  [Test]
  public async Task Fence_OverTheRealStore_BindsThenMatches_AndARestoredCopyIsDetectedAsync(CancellationToken cancellationToken) {
    var store = _store();
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var fence = new EnvironmentFence(store, null, () => "env-a", time, "instance-1");

    var bound = await fence.EvaluateAsync(cancellationToken);
    var again = await fence.EvaluateAsync(cancellationToken);
    // The same database seen under another environment id is a copy that moved.
    var moved = await new EnvironmentFence(store, null, () => "env-b", time, "instance-1").EvaluateAsync(cancellationToken);

    await Assert.That(bound.Verdict).IsEqualTo(EnvironmentFenceVerdict.Bound);
    await Assert.That(again.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(again.Recorded.BindingId).IsEqualTo(bound.Recorded.BindingId);
    await Assert.That(moved.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
  }

  [Test]
  public async Task Read_ReturnsTheBindingARequestWasMadeUnderAsync(CancellationToken cancellationToken) {
    var store = _store();
    var request = Guid.Parse("11111111-1111-4111-8111-111111111111");
    var binding = Guid.Parse("22222222-2222-4222-8222-222222222222");

    _ = await store.WriteAsync(OperatingModes.READ_ONLY, request, "maintenance", "operator-1", binding, cancellationToken);
    var row = await store.ReadAsync(cancellationToken);

    await Assert.That(row!.BindingId).IsEqualTo(binding);
    await Assert.That(row.Mode).IsEqualTo(OperatingModes.READ_ONLY);
  }

  [Test]
  public async Task AnIdentityWithoutAHostOrDatabase_IsStoredAndFoundAsEmptyTextAsync(CancellationToken cancellationToken) {
    var store = _store();
    var unnamed = new EnvironmentBinding(Guid.Parse("33333333-3333-4333-8333-333333333333"),
      new EnvironmentIdentity(null, null, "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "instance-1");

    var recorded = await store.RecordProvisionalAsync(unnamed, cancellationToken);
    var found = await store.ReadProvisionalAsync(unnamed.Identity, cancellationToken);

    var stored = unnamed with { Identity = unnamed.Identity with { DatabaseHost = "", DatabaseName = "" } };
    await Assert.That(recorded).IsEqualTo(stored);
    await Assert.That(found).IsEqualTo(stored);
  }

  [Test]
  public async Task Bind_UnderAnIdAProvisionalBindingHolds_BindsNothing_AndSaysSoAsync(CancellationToken cancellationToken) {
    // The binding id is the table's key: a first binding that collides with a provisional row inserts nothing, and with
    // no bound row to read back the store refuses rather than reporting a binding that does not exist.
    var store = _store();
    var id = Guid.Parse("33333333-3333-4333-8333-333333333333");
    _ = await store.RecordProvisionalAsync(_binding(id, "db.copy"), cancellationToken);

    var refused = await Assert.That(async () => await store.BindAsync(_binding(id, "db.example"), cancellationToken))
      .Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains("wh_bind_environment");
    await Assert.That(await store.ReadBindingAsync(cancellationToken)).IsNull();
  }

  [Test]
  public async Task RecordProvisional_UnderTheBoundId_RecordsNothing_AndSaysSoAsync(CancellationToken cancellationToken) {
    var store = _store();
    var id = Guid.Parse("11111111-1111-4111-8111-111111111111");
    _ = await store.BindAsync(_binding(id, "db.source"), cancellationToken);
    var copy = _binding(id, "db.copy");

    var refused = await Assert.That(async () => await store.RecordProvisionalAsync(copy, cancellationToken))
      .Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains("wh_record_provisional_binding");
    await Assert.That(await store.ReadProvisionalAsync(copy.Identity, cancellationToken)).IsNull();
  }

  [Test]
  public async Task PlaceOf_AConnectionWithoutAConnector_HasAnEmptyHostAsync() {
    await using var unopened = new NpgsqlConnection("Host=DB.Example;Database=app");

    var (host, database) = PgOperatingStateStore.PlaceOf(unopened);

    await Assert.That(host).IsEqualTo(string.Empty);
    await Assert.That(database).IsEqualTo("app");
  }

  /// <summary>
  /// #2910: the database's place is read on the direct lane, so a pooler's host or alias never becomes it; with no
  /// direct lane, or one with nothing to open, it is read on the coordination connection.
  /// </summary>
  [Test]
  public async Task ThePlace_IsReadOnTheDirectLane_AndOnTheCoordinationConnectionWithoutOneAsync(CancellationToken cancellationToken) {
    var options = Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString });
    var expected = new NpgsqlConnectionStringBuilder(ConnectionString).Database;
    await using var direct = new ConnectionLaneDataSource(NpgsqlDataSource.Create(ConnectionString), ownsDataSource: true);
    // The coordination string names a database that does not exist: only the direct lane can answer.
    var unreachable = Options.Create(new WhizbangNotificationOptions {
      DirectConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "no_such_database" }.ConnectionString,
    });

    var onTheLane = await new PgOperatingStateStore(unreachable, new ConfigurationBuilder().Build()) { DirectPlace = () => direct }
      .CurrentDatabaseAsync(cancellationToken);
    var noLane = await new PgOperatingStateStore(options, new ConfigurationBuilder().Build()) { DirectPlace = () => null }
      .CurrentDatabaseAsync(cancellationToken);
    var emptyLane = await new PgOperatingStateStore(options, new ConfigurationBuilder().Build()) {
      DirectPlace = () => new ConnectionLaneDataSource(null, ownsDataSource: false),
    }.CurrentDatabaseAsync(cancellationToken);

    await Assert.That(onTheLane.Database).IsEqualTo(expected);
    await Assert.That(noLane.Database).IsEqualTo(expected);
    await Assert.That(emptyLane.Database).IsEqualTo(expected);
  }

  [Test]
  public async Task Store_WithoutAConnection_RefusesAsync(CancellationToken cancellationToken) {
    var store = new PgOperatingStateStore(Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build());

    await Assert.That(async () => await store.ReadAsync(cancellationToken)).Throws<InvalidOperationException>();
    await Assert.That(() => new PgOperatingStateStore(null!, new ConfigurationBuilder().Build())).Throws<ArgumentNullException>();
    await Assert.That(() => new PgOperatingStateStore(Options.Create(new WhizbangNotificationOptions()), null!)).Throws<ArgumentNullException>();
  }

  private static async Task _awaitAsync(NpgsqlConnection listener, CancellationToken ct) {
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
    deadline.CancelAfter(_signalDeadline);
    await listener.WaitAsync(deadline.Token);
  }
}
