// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3375: the names other services gave this one's messages are kept in its store. An event under one is queued for the
/// perspectives that apply it, a later start reads the names back, and an instance that doesn't know them leaves them alone.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/2004_ARenamedMessagesNameIsKept.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/CoordinatorCatalogSql.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class LearnedMessageNamesSqlTests : EFCoreTestBase {
  private const string SERVICE = "parcels";
  private const string CURRENT = "Shop.Parcels.ParcelSent, Shop.Contracts";
  private const string OTHER = "Shop.Parcels.ParcelLost, Shop.Contracts";
  private const string RENAMED = "Shop.Parcels.ParcelDispatched, Shop.Contracts";
  private static readonly LearnedMessageName _name = new(RENAMED, "Shop.Parcels.ParcelSent", CURRENT);

  [Test]
  public async Task AKeptName_IsAssociatedWithWhatAppliesItsType_AndReadBackAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    await _registerAsync(conn, (CURRENT, "Parcels"), (CURRENT, "Deliveries"), (OTHER, "Losses"));
    var coordinator = _coordinator(ctx);

    await coordinator.KeepLearnedMessageNamesAsync([_name]);
    await coordinator.KeepLearnedMessageNamesAsync([_name]);

    await Assert.That(await _targetsAsync(conn, RENAMED)).IsEquivalentTo(["Deliveries", "Parcels"]);
    await Assert.That(await _targetsAsync(conn, CURRENT)).IsEquivalentTo(["Deliveries", "Parcels"]);
    await Assert.That(await _coordinator(ctx).GetLearnedMessageNamesAsync()).IsEquivalentTo([_name]);
  }

  /// <summary>The event is stored under the name its sender gave it, and queued as one of its type here.</summary>
  [Test]
  public async Task AnEventUnderAKeptName_IsQueuedForThePerspectiveOfItsTypeAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    await _registerAsync(conn, (CURRENT, "Parcels"));
    await _coordinator(ctx).KeepLearnedMessageNamesAsync([_name]);
    var (id, instance) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _executeAsync(conn, """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event)
        VALUES (@id, 'TestHandler', @type, jsonb_build_object('id', @id, 'p', '{}'::jsonb, 'h', '[]'::jsonb), '{}', NOW(), @id, true)
        RETURNING message_id, stream_id, received_at, priority, is_event
      )
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id, lease_expiry)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0, @inst, NOW() + INTERVAL '5 minutes' FROM m
      """, ("id", id), ("type", RENAMED), ("inst", instance));

    await _executeAsync(conn, "SELECT _wh_emit_received_events(@inst, NOW() + INTERVAL '5 minutes', NOW())", ("inst", instance));

    await Assert.That(await _listAsync(conn, "SELECT event_type FROM wh_event_store WHERE event_id = @id", ("id", id))).IsEquivalentTo([RENAMED]);
    await Assert.That(await _listAsync(conn, "SELECT perspective_name FROM wh_perspective_events WHERE event_id = @id", ("id", id))).IsEquivalentTo(["Parcels"]);
  }

  /// <summary>
  /// An instance registers what its build applies and removes what is left over, with the work queued for it. A name nobody
  /// built in is not left over while its type is applied: not by this instance after a restart, nor by one on an older library.
  /// </summary>
  [Test]
  public async Task ARegistrationThatDoesNotNameIt_LeavesIt_AndItsQueuedWorkAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    await _registerAsync(conn, (CURRENT, "Parcels"), (CURRENT, "Deliveries"), (OTHER, "Losses"));
    await _coordinator(ctx).KeepLearnedMessageNamesAsync([_name]);
    var (kept, dropped) = (await _queueAsync(conn, "Parcels"), await _queueAsync(conn, "Deliveries"));

    // Deliveries stops applying the event, and goes as it would under the event's own name.
    await _registerAsync(conn, (CURRENT, "Parcels"), (OTHER, "Losses"));

    await Assert.That(await _targetsAsync(conn, RENAMED)).IsEquivalentTo(["Parcels"]);
    await Assert.That(await _listAsync(conn, "SELECT event_work_id::text FROM wh_perspective_events WHERE event_work_id = ANY(@ids)", ("ids", new[] { kept, dropped })))
      .IsEquivalentTo([kept.ToString()]);
  }

  /// <summary>
  /// A build that adds a perspective rebuilds it from history, some of which is stored under a learned name. The name has the
  /// perspective as soon as the type does, so the order of what a start does next doesn't matter.
  /// </summary>
  [Test]
  public async Task APerspectiveNewToAType_IsNewToItsLearnedNames_InTheSameStepAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    await _registerAsync(conn, (CURRENT, "Parcels"));
    await _coordinator(ctx).KeepLearnedMessageNamesAsync([_name]);

    await _registerAsync(conn, (CURRENT, "Parcels"), (CURRENT, "Deliveries"), (OTHER, "Losses"));

    await Assert.That(await _targetsAsync(conn, RENAMED)).IsEquivalentTo(["Deliveries", "Parcels"]);
    await Assert.That(await _targetsAsync(conn, OTHER)).IsEquivalentTo(["Losses"]);
  }

  private static async Task<Guid> _queueAsync(NpgsqlConnection conn, string perspective) {
    var (id, work) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at, commit_sequence, flags)
      VALUES (@id, @id, @id, 'Parcel', 1, @type, NULL, NOW(), nextval('wh_commit_seq'), 0);
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES (@work, @id, @perspective, @id, 0, 0, 0, NOW());
      """, ("id", id), ("type", RENAMED), ("work", work), ("perspective", perspective));
    return work;
  }

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext ctx) =>
    new(ctx, JsonContextRegistry.CreateCombinedOptions());

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext ctx) {
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }

  private static Task _registerAsync(NpgsqlConnection conn, params (string Message, string Target)[] associations) {
    var json = "[" + string.Join(",", associations.Select(a =>
      $$"""{"MessageType": "{{a.Message}}", "AssociationType": "perspective", "TargetName": "{{a.Target}}", "ServiceName": "{{SERVICE}}"}""")) + "]";
    return _executeAsync(conn, "SELECT register_message_associations(@json::jsonb, @service::varchar)", ("json", json), ("service", SERVICE));
  }

  private static Task<List<string>> _targetsAsync(NpgsqlConnection conn, string message) =>
    _listAsync(conn, "SELECT target_name FROM wh_message_associations WHERE message_type = @message", ("message", message));

  private static async Task<List<string>> _listAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    var list = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      list.Add(reader.GetString(0));
    }
    return list;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
