// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3375: a message of a later version than the build that received it waits, and the first start of a build that has the
/// version releases it, however many deploys came between. Which version it needs is what is stored with it: in the envelope
/// of an inbox row, and in the event's metadata for a perspective's row, which names only its event.
/// </summary>
/// <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/2002_AMessageOfALaterVersionWaitsForTheBuildThatHasIt.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresDeadLetterRecoveryService.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class LaterVersionReleaseSqlTests : EFCoreTestBase {
  private const int WAITS = (int)MessageFailureReason.WrittenByALaterVersion;
  private const string TYPE = "Shop.Orders.OrderPlaced, Shop.Contracts";
  private const string NAME = "Shop.Orders.OrderPlaced";

  [Test]
  [Arguments("wh_inbox", """{"v": 3}""", NAME, 3, true)]
  [Arguments("wh_inbox", """{"v": 3}""", NAME, 4, true)]
  [Arguments("wh_inbox", """{"v": 3}""", NAME, 2, false)]
  [Arguments("wh_inbox", """{"v": 3}""", "Shop.Orders.OrderShipped", 3, false)]
  [Arguments("wh_inbox", """{"k": "sales/order", "v": 3}""", "sales/order", 3, true)]
  [Arguments("wh_inbox", """{"k": "sales/order", "v": 3}""", NAME, 3, false)]
  [Arguments("wh_perspective_events", """{"v": 3}""", NAME, 3, true)]
  [Arguments("wh_perspective_events", """{"v": 3}""", NAME, 2, false)]
  [Arguments("wh_perspective_events", """{"k": "sales/order", "v": 3}""", "sales/order", 3, true)]
  [Arguments("wh_perspective_events", """{"k": "sales/order", "v": 3}""", NAME, 3, false)]
  public async Task AHeldRow_IsReleased_OnceABuildHasItsVersionAsync(string source, string stamp, string key, int version, bool released) {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var row = await _seedAsync(conn, source, stamp);

    var count = await _service(ctx).ReleaseReadableAsync("third", [new MessageContract("Shop.Other", 9), new MessageContract(key, version)], 0);

    await Assert.That(count).IsEqualTo(released ? 1 : 0);
    await Assert.That(await _stateAsync(conn, row)).IsEqualTo(released ? (0, 0, true) : (2, 1, false));
  }

  /// <summary>Each start that can't read it leaves it, and none of them uses up its turn.</summary>
  [Test]
  public async Task ARowOutlivesEveryBuildThatCanNotReadItAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var row = await _seedAsync(conn, "wh_inbox", """{"v": 3}""");
    var service = _service(ctx);

    foreach (var build in new[] { "second", "third", "fourth" }) {
      await Assert.That(await service.ReleaseReadableAsync(build, [new MessageContract(NAME, 2)], 0)).IsEqualTo(0);
    }

    await Assert.That(await service.ReleaseReadableAsync("fifth", [new MessageContract(NAME, 3)], 0)).IsEqualTo(1);
    await Assert.That((await _stateAsync(conn, row)).Status).IsEqualTo(0);
  }

  [Test]
  [Arguments("another reason")]
  [Arguments("an operator holds it")]
  [Arguments("an operator gave it up")]
  [Arguments("recovered")]
  [Arguments("no version is stored")]
  [Arguments("the version is no number")]
  public async Task ARowThatDoesNotWaitForAVersion_IsLeftAsync(string why) {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var stamp = why switch {
      "no version is stored" => null,
      "the version is no number" => """{"v": "three"}""",
      _ => """{"v": 3}""",
    };
    var row = await _seedAsync(conn, "wh_inbox", stamp);
    await _executeAsync(conn, why switch {
      "another reason" => "UPDATE wh_dead_letters SET failure_reason = 36 WHERE dead_letter_id = @id",
      "an operator holds it" => "UPDATE wh_dead_letters SET held_by_operator = TRUE WHERE dead_letter_id = @id",
      "an operator gave it up" => "UPDATE wh_dead_letters SET operator_disposition = 3 WHERE dead_letter_id = @id",
      "recovered" => "UPDATE wh_dead_letters SET recovery_status = 3, recovered_at = NOW() WHERE dead_letter_id = @id",
      _ => "SELECT @id",
    }, ("id", row));
    var before = await _stateAsync(conn, row);

    await Assert.That(await _service(ctx).ReleaseReadableAsync("third", [new MessageContract(NAME, 9)], 0)).IsEqualTo(0);
    await Assert.That(await _stateAsync(conn, row)).IsEqualTo(before);
  }

  [Test]
  public async Task WhatIsReleased_IsSpreadOverTheWindowAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    for (var i = 0; i < 20; i++) {
      _ = await _seedAsync(conn, "wh_inbox", """{"v": 3}""");
    }

    await Assert.That(await _service(ctx).ReleaseReadableAsync("third", [new MessageContract(NAME, 3)], 30)).IsEqualTo(20);

    await using var q = conn.CreateCommand();
    q.CommandText = "SELECT count(DISTINCT next_recovery_at), count(*) FILTER (WHERE next_recovery_at > NOW() + INTERVAL '31 minutes') FROM wh_dead_letters";
    await using var r = await q.ExecuteReaderAsync();
    await r.ReadAsync();
    await Assert.That(r.GetInt64(0)).IsGreaterThan(5L);
    await Assert.That(r.GetInt64(1)).IsEqualTo(0L);
  }

  [Test]
  public async Task ABuildWithNothingPastItsFirstVersion_ReleasesNothingAsync() {
    await using var ctx = CreateDbContext();
    _ = await _seedAsync(await _openAsync(ctx), "wh_inbox", """{"v": 3}""");

    await Assert.That(await _service(ctx).ReleaseReadableAsync("third", [], 0)).IsEqualTo(0);
  }

  /// <summary>What waits is counted for the service's health, by what its release would look at.</summary>
  [Test]
  public async Task WhatWaits_IsCounted_WithTheOldestAndItsMessageAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    await Assert.That(await _service(ctx).GetWaitingForAVersionAsync()).IsNull();
    var oldest = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
    const string HELD_AT = "UPDATE wh_dead_letters SET dead_lettered_at = @at WHERE dead_letter_id = @id";
    await _executeAsync(conn, HELD_AT, ("id", await _seedAsync(conn, "wh_inbox", """{"v": 3}""")), ("at", oldest.AddHours(1)));
    await _executeAsync(conn, HELD_AT, ("id", await _seedAsync(conn, "wh_perspective_events", """{"v": 3}""")), ("at", oldest));
    foreach (var notWaiting in new[] {
      "failure_reason = 36", "held_by_operator = TRUE", "operator_disposition = 2", "operator_disposition = 3", "recovery_status = 0",
      "recovery_status = 3, recovered_at = NOW()",
    }) {
      await _executeAsync(conn, $"UPDATE wh_dead_letters SET {notWaiting}, dead_lettered_at = @at WHERE dead_letter_id = @id",
        ("id", await _seedAsync(conn, "wh_inbox", """{"v": 3}""")), ("at", oldest.AddDays(-1)));
    }

    await Assert.That(await _service(ctx).GetWaitingForAVersionAsync()).IsEqualTo(new MessagesWaitingForAVersion(2, oldest, TYPE));
  }

  // Through the interface, as the recovery worker calls it.
  private static IDeadLetterRecoveryService _service(WorkCoordinationDbContext ctx) =>
    new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx, null);

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext ctx) {
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }

  // Held by the first build, with one attempt spent, in the envelope shape move_to_dead_letters gives a row of its table.
  private static async Task<Guid> _seedAsync(NpgsqlConnection conn, string source, string? stamp) {
    var id = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var contract = stamp is null ? "" : $", \"cv\": {stamp}";
    var isInbox = source == "wh_inbox";
    if (!isInbox) {
      await _executeAsync(conn, "SELECT wh_append_event(@id, @id, @id, @name, @type, '{}'::jsonb, @meta::jsonb, NULL::jsonb, NOW(), 0)",
        ("id", eventId), ("name", NAME), ("type", TYPE), ("meta", $$"""{"MessageId": "{{eventId}}", "Hops": []{{contract}}}"""));
    }
    await _executeAsync(conn, """
      INSERT INTO wh_dead_letters
        (dead_letter_id, source_table, source_id, stream_id, message_type, envelope, failure_reason, attempts_when_dlq,
         recovery_status, recovery_attempts, generation)
      VALUES (@id, @source, @event, @event, @type, @envelope::jsonb, @reason, 1, 2, 1, 'first')
      """,
      ("id", id), ("source", source), ("event", eventId), ("type", isInbox ? TYPE : "perspective_event"), ("reason", WAITS),
      ("envelope", isInbox
        ? $$"""{"event_data": {"id": "{{eventId}}", "p": {}, "h": []{{contract}} }, "metadata": {} }"""
        : $$"""{"event_id": "{{eventId}}", "perspective_name": "Orders", "priority": 100}"""));
    return id;
  }

  private static async Task<(int Status, int Attempts, bool Due)> _stateAsync(NpgsqlConnection conn, Guid id) {
    await using var q = conn.CreateCommand();
    q.CommandText = "SELECT recovery_status, recovery_attempts, COALESCE(next_recovery_at <= NOW(), FALSE) FROM wh_dead_letters WHERE dead_letter_id = @id";
    q.Parameters.AddWithValue(nameof(id), id);
    await using var r = await q.ExecuteReaderAsync();
    await r.ReadAsync();
    return (r.GetInt32(0), r.GetInt32(1), r.GetBoolean(2));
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
