// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2622, migration 760: <c>wh_rewind_fan_out_rows_applied_late</c>, which the collective sink calls after a fan-out it
/// applied, rewinds exactly the rows the event targets (its key's stream, its tenant) that had folded an own event
/// committed after it, each from its first own event committed after it.
/// </summary>
/// <tests>src/Whizbang.Data.Postgres/Collective/PostgresFanOutLateApplyRewinds.cs</tests>
/// <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public partial class FanOutLateApplyRewindSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.FanOutReplayOrderPerspective";
  private const string TENANT = "tenant-late-fan-out";

  private static readonly DateTimeOffset _now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

  private sealed class FixedTime : TimeProvider {
    public override DateTimeOffset GetUtcNow() => _now;
  }

  [Test]
  public async Task ARowPastTheFanOut_IsRewoundFromItsFirstEventAfterIt_AndNoOtherRowIsAsync() {
    var (customer, otherCustomer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var (past, before, otherTenant, otherKey) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var order in new[] { past, before, otherTenant, otherKey }) {
      await _appendAsync(order, _shipped(order, "Packed"));
    }
    var rename = await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "Ltd" });
    var pastAfter = await _appendAsync(past, _shipped(past, "Shipped"));
    await _appendAsync(past, _shipped(past, "Delivered"));
    await _appendAsync(otherTenant, _shipped(otherTenant, "Shipped"));
    await _appendAsync(otherKey, _shipped(otherKey, "Shipped"));
    await _rowAsync(past, customer, TENANT);
    await _rowAsync(before, customer, TENANT);
    await _rowAsync(otherTenant, customer, "tenant-other");
    await _rowAsync(otherKey, otherCustomer, TENANT);

    var rewound = await _rewinds().RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, customer, TENANT, rename, CancellationToken.None);

    await Assert.That(rewound).IsEqualTo(1);
    await Assert.That(await _flaggedAsync()).IsEquivalentTo(new Dictionary<Guid, Guid> { [past] = pastAfter })
      .Because("only the customer's row in the event's tenant that folded a newer event, from its first event after the rename");
    await Assert.That(await _scalarAsync<DateTime>($"SELECT rewind_flagged_at FROM wh_perspective_cursors WHERE stream_id = '{past}'"))
      .IsEqualTo(_now.UtcDateTime).Because("the flag carries the clock the rewinds were given");
  }

  [Test]
  public async Task AnUnstampedFanOut_RewindsNothingAsync() {
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var rename = await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "Ltd" });
    await _appendAsync(order, _shipped(order, "Shipped"));
    await _rowAsync(order, customer, TENANT);
    await _executeAsync($"UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = '{rename}'");

    var rewound = await new PostgresFanOutLateApplyRewinds(_database(), time: null)
      .RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, customer, TENANT, rename, CancellationToken.None);

    await Assert.That(rewound).IsEqualTo(0).Because("an event with no commit position cannot be placed against the row's own");
    await Assert.That(await _flaggedAsync()).IsEmpty();
  }

  /// <summary>
  /// #2651, migration 790: a received rename the sink applies after a rename of the same producer that follows it in the
  /// producer's order rewinds each row it reaches that took the later one, from the row's last own event before it. A row
  /// placed after the later rename took only this one, as its replay does, and another tenant's row is not reached.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
  [Test]
  public async Task AFanOutReceivedBeforeOneItFollows_RewindsTheRowsThatTookBoth_FromTheirLastEventBeforeItAsync() {
    var (customer, producer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var (took, fresh, otherTenant) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _appendAsync(took, _shipped(took, "Packed"));
    var tookLast = await _appendAsync(took, _shipped(took, "Shipped"));
    await _appendAsync(otherTenant, _shipped(otherTenant, "Packed"));
    var later = await _receivedAsync(customer, producer, originSequence: 2);
    await _appendAsync(fresh, _shipped(fresh, "Packed"));
    var earlier = await _receivedAsync(customer, producer, originSequence: 1);
    await _rowAsync(took, customer, TENANT);
    await _rowAsync(fresh, customer, TENANT);
    await _rowAsync(otherTenant, customer, "tenant-other");

    var rewound = await _rewinds().RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, customer, TENANT, earlier, CancellationToken.None);

    await Assert.That(rewound).IsEqualTo(1);
    await Assert.That(await _flaggedAsync()).IsEquivalentTo(new Dictionary<Guid, Guid> { [took] = tookLast })
      .Because("the row that took the later rename, from its last own event before it");
    await Assert.That(later).IsNotEqualTo(earlier);
  }

  /// <summary>
  /// #2994: two fan-outs of one producer that both carry an origin stream version are ordered by it once stream order
  /// rule 2 is in force. The rename applied first is the producer's version 1 with the higher commit sequence (stamped
  /// after the fact); the one applied now is version 2 with the lower. Rule 1 reads the first as following the second and
  /// rewinds the row that took both; rule 2 reads them in order, and rewinds nothing.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
  [Test]
  [Arguments(false, 1)]
  [Arguments(true, 0)]
  public async Task UnderRuleTwo_AFanOutStampedAfterTheOneItPrecedes_IsOrderedByItsOriginVersionAsync(bool ruleTwo, int expected) {
    var (customer, producer, took) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    if (ruleTwo) {
      await _executeAsync("INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('stream_order_rule', '2', 'integer')");
    }
    await _appendAsync(took, _shipped(took, "Packed"));
    var tookLast = await _appendAsync(took, _shipped(took, "Shipped"));
    var versionOne = await _receivedAsync(customer, producer, originSequence: 2);
    var versionTwo = await _receivedAsync(customer, producer, originSequence: 1);
    await _executeAsync($"UPDATE wh_event_store SET origin_stream_version = 1 WHERE event_id = '{versionOne}'");
    await _executeAsync($"UPDATE wh_event_store SET origin_stream_version = 2 WHERE event_id = '{versionTwo}'");
    await _rowAsync(took, customer, TENANT);

    var rewound = await _rewinds().RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, customer, TENANT, versionTwo, CancellationToken.None);

    await Assert.That(rewound).IsEqualTo(expected);
    await Assert.That(await _flaggedAsync())
      .IsEquivalentTo(expected == 1 ? new Dictionary<Guid, Guid> { [took] = tookLast } : []);
  }

  /// <summary>
  /// #2651: only a fan-out the sink already applied, of a type the perspective fans out to the model, from the same
  /// producer, that follows the applied one in that producer's order, rewinds; in-order delivery and a local event
  /// rewind nothing. Each case is checked alone, and the control shows the same rows are rewound when the fan-out counts.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
  [Test]
  [Arguments("rewinds")]
  [Arguments("in order")]
  [Arguments("another producer")]
  [Arguments("still pending")]
  [Arguments("another tenant")]
  [Arguments("another type")]
  [Arguments("another perspective's type")]
  [Arguments("another type the perspective fans out")]
  [Arguments("a local event")]
  [Arguments("unpositioned, minted after it")]
  [Arguments("unpositioned, minted before it")]
  [Arguments("unpositioned, versioned after it, minted before it")]
  [Arguments("unpositioned, versioned before it, minted after it")]
  public async Task OnlyAnAppliedFanOutOfTheTypesFromTheSameProducerThatFollowsIt_RewindsAsync(string shape) {
    var (customer, producer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var placed = await _appendAsync(order, _shipped(order, "Packed"));
    var shipped = new PerspectiveFanOutEntry(
      typeof(FanOutReplayOrderPerspective), typeof(FanOutReplayOrder), typeof(FanOutReplayOrderShipped), "CustomerId", "customer_id",
      FanOutReplayOrderFanOut.Renamed.Invoker, FanOutReplayOrderFanOut.Renamed.KeySelector, FanOutReplayOrderFanOut.TABLE);
    var moved = shipped with { EventType = typeof(FanOutReplayOrderMoved) };
    var rewinds = new PostgresFanOutLateApplyRewinds(_database(), new FixedTime()) {
      FanOuts = [
        FanOutReplayOrderFanOut.Renamed,
        shipped,
        moved with { PerspectiveType = typeof(FanOutReplayIntegrationTests) },
        moved with { ModelType = typeof(FanOutReplayOrderShipped) },
      ],
    };
    // The fan-out applied first, and the one applied now: the first follows the second in the producer's order unless
    // the shape says otherwise. Ids are minted by the producer, so they are set here.
    var (laterId, earlierId) = shape is "unpositioned, minted before it" or "unpositioned, versioned after it, minted before it"
      ? (_mintedAt(1), _mintedAt(2))
      : (_mintedAt(2), _mintedAt(1));
    Guid later = shape switch {
      "another type" or "another perspective's type" =>
        await _appendAsync(customer, new FanOutReplayOrderMoved { OrderId = customer, CustomerId = customer, CustomerName = "x" }, laterId),
      "another type the perspective fans out" => await _appendAsync(customer, _shipped(customer, "x"), laterId),
      _ => await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "later" }, laterId),
    };
    var unpositioned = shape.StartsWith("unpositioned", StringComparison.Ordinal);
    // In the producer's order the applied one is second, unless the shape delivers them in order.
    long? laterPosition = shape == "in order" ? 1 : 2;
    long? earlierPosition = shape == "in order" ? 2 : 1;
    if (unpositioned) {
      (laterPosition, earlierPosition) = (null, null);
    }
    await _originAsync(later, shape == "another producer" ? Guid.CreateVersion7() : producer, laterPosition);
    if (shape == "another tenant") {
      await _executeAsync($"UPDATE wh_event_store SET scope = jsonb_build_object('t', 'tenant-other') WHERE event_id = '{later}'");
    }
    if (shape == "still pending") {
      await _executeAsync($"""
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
        VALUES (gen_random_uuid(), '{customer}', '__collective__', '{later}', NULL, NULL, 0, 0, 0, NOW())
        """);
    }
    var earlier = await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "earlier" }, earlierId);
    if (shape != "a local event") {
      await _originAsync(earlier, producer, earlierPosition);
    }
    // #2800: the producer's stream versions, which order two unpositioned fan-outs whatever their ids.
    if (shape.StartsWith("unpositioned, versioned", StringComparison.Ordinal)) {
      var laterFirst = shape.Contains("versioned before", StringComparison.Ordinal);
      await _executeAsync($"UPDATE wh_event_store SET origin_stream_version = {(laterFirst ? 1 : 2)} WHERE event_id = '{later}'");
      await _executeAsync($"UPDATE wh_event_store SET origin_stream_version = {(laterFirst ? 2 : 1)} WHERE event_id = '{earlier}'");
    }
    await _rowAsync(order, customer, TENANT);

    var rewound = await rewinds.RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, customer, TENANT, earlier, CancellationToken.None);

    var expected = shape is "rewinds" or "another type the perspective fans out" or "unpositioned, minted after it"
      or "unpositioned, versioned after it, minted before it";
    await Assert.That(rewound).IsEqualTo(expected ? 1 : 0).Because(shape);
    await Assert.That(await _flaggedAsync())
      .IsEquivalentTo(expected ? new Dictionary<Guid, Guid> { [order] = placed } : []).Because(shape);
  }

  private static Guid _mintedAt(int second) => Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddDays(20_000).AddSeconds(second));

  private Task _originAsync(Guid eventId, Guid origin, long? originSequence) =>
    _executeAsync($"UPDATE wh_event_store SET origin_service_id = '{origin}', origin_commit_sequence = "
      + $"{(originSequence is long position ? position.ToString(System.Globalization.CultureInfo.InvariantCulture) : "NULL")} WHERE event_id = '{eventId}'");

  // A rename received from the producer at its position there, and committed here.
  private async Task<Guid> _receivedAsync(Guid customer, Guid producer, long originSequence) {
    var id = await _appendAsync(customer, new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "r" + originSequence });
    await _originAsync(id, producer, originSequence);
    return id;
  }

  [Test]
  public async Task TheRewinds_RefuseNoDatabase_NoFanOut_AndNoTenantAsync() {
    await Assert.That(() => new PostgresFanOutLateApplyRewinds(null!, null)).Throws<ArgumentNullException>();
    await Assert.That(async () => await _rewinds().RewindRowsAppliedLateAsync(null!, Guid.Empty, TENANT, Guid.Empty, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await _rewinds().RewindRowsAppliedLateAsync(FanOutReplayOrderFanOut.Renamed, Guid.Empty, null!, Guid.Empty, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  private PostgresArchiveConnection _database() =>
    new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);

  private PostgresFanOutLateApplyRewinds _rewinds() => new(_database(), new FixedTime());

  private static FanOutReplayOrderShipped _shipped(Guid order, string status) => new() { OrderId = order, Status = status };

  // A committed event: appended in the tenant, then stamped into the store's commit order.
  private async Task<Guid> _appendAsync<TEvent>(Guid stream, TEvent payload, Guid? eventId = null) where TEvent : IEvent {
    var id = eventId ?? Guid.CreateVersion7();
    await using (var context = new WorkCoordinationDbContext(DbContextOptions)) {
      await new EFCoreEventStore<WorkCoordinationDbContext>(context).AppendAsync(stream, new MessageEnvelope<TEvent> {
        MessageId = new MessageId(id),
        Payload = payload,
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UnixEpoch,
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = TENANT, UserId = "user-late-fan-out" }),
        }],
      });
    }
    // The scope column, as the store's emit chain writes it; a direct append leaves it to the hops.
    await _executeAsync($"UPDATE wh_event_store SET scope = jsonb_build_object('t', '{TENANT}') WHERE event_id = '{id}'");
    await _executeAsync("SELECT stamp_pending_commit_sequences()");
    return id;
  }

  // The order's row as its runner last wrote it, at its stream's newest event, with its cursor.
  private async Task _rowAsync(Guid order, Guid customer, string tenant) {
    await _executeAsync($"""
      INSERT INTO {FanOutReplayOrderFanOut.TABLE} (id, data, metadata, scope, created_at, updated_at, version, customer_id)
      SELECT '{order}', jsonb_build_object('Id', '{order}', 'CustomerId', '{customer}'),
             jsonb_build_object('CommitSequence', max(es.commit_sequence)), jsonb_build_object('t', '{tenant}'),
             now(), now(), 1, '{customer}'
      FROM wh_event_store es WHERE es.stream_id = '{order}';
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status)
      SELECT '{order}', '{PERSPECTIVE}', (SELECT event_id FROM wh_event_store WHERE stream_id = '{order}' ORDER BY version DESC LIMIT 1), 1;
      """);
  }

  private async Task<Dictionary<Guid, Guid>> _flaggedAsync() {
    var flagged = new Dictionary<Guid, Guid>();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT stream_id, rewind_trigger_event_id FROM wh_perspective_cursors WHERE (status & 32) <> 0", conn);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      flagged[reader.GetGuid(0)] = reader.GetGuid(1);
    }
    return flagged;
  }

  private async Task<T> _scalarAsync<T>(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
