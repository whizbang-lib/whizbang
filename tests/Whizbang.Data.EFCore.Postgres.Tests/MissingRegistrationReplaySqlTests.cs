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
/// The replay after a deploy for held dead letters a new build can fix (#3220): a row held as
/// <see cref="MessageFailureReason.SerializerRegistrationMissing"/> by an earlier build is re-offered once by the first start
/// of a later one, through the real recovery service and the real SQL. Every row the replay must leave alone stays held:
/// another reason (a malformed payload), the current build's own rows, operator holds, a row already replayed, and the new
/// dead letter of a replay that failed the same way.
/// </summary>
/// <docs>operations/dead-letter-queue/recovery#a-missing-registration-is-replayed-after-a-deploy</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1540_AMissingRegistrationIsReplayedOnceAfterADeploy.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresDeadLetterRecoveryService.cs</code-under-test>
[Category("Shard2")]
public class MissingRegistrationReplaySqlTests : EFCoreTestBase {
  private const int GAP = (int)MessageFailureReason.SerializerRegistrationMissing;
  private static readonly MessageFailureReason[] _gapOnly = [MessageFailureReason.SerializerRegistrationMissing];

  [Test]
  public async Task AHeldRowOfAnEarlierBuild_IsReOffered_WithItsAttemptsClearedAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var earlier = _generation("earlier");
    var current = _generation("current");
    var row = await _seedAsync(conn, GAP, status: 2, earlier, recoveryAttempts: 2);

    var replayed = await _service(ctx).ReplayHeldForGenerationAsync(current, _gapOnly, 0);

    await Assert.That(replayed).IsEqualTo(1);
    var (status, attempts, due, retried) = await _readAsync(conn, row);
    await Assert.That(status).IsEqualTo(0).Because("Pending: the recovery scan re-drives it on this build");
    await Assert.That(attempts).IsEqualTo(0).Because("the replay's one attempt is counted from zero");
    await Assert.That(due).IsTrue();
    await Assert.That(retried).IsEqualTo(current);
  }

  [Test]
  [Arguments("malformed")]
  [Arguments("this-build")]
  [Arguments("held-indefinitely")]
  [Arguments("marked-permanently-failed")]
  [Arguments("held-by-operator")]
  [Arguments("already-replayed")]
  [Arguments("pending")]
  [Arguments("recovered")]
  public async Task ARowTheReplayMustLeaveHeld_StaysHeldAsync(string kind) {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var earlier = _generation("earlier");
    var current = _generation("current");
    var row = kind switch {
      "malformed" => await _seedAsync(conn, (int)MessageFailureReason.SerializationError, status: 2, earlier),
      "this-build" => await _seedAsync(conn, GAP, status: 2, current),
      "held-indefinitely" => await _seedAsync(conn, GAP, status: 2, earlier, operatorDisposition: 2),
      "marked-permanently-failed" => await _seedAsync(conn, GAP, status: 2, earlier, operatorDisposition: 3),
      "held-by-operator" => await _seedAsync(conn, GAP, status: 2, earlier, heldByOperator: true),
      "already-replayed" => await _seedAsync(conn, GAP, status: 2, earlier, retried: [earlier, _generation("between")]),
      "pending" => await _seedAsync(conn, GAP, status: 0, earlier),
      _ => await _seedAsync(conn, GAP, status: 3, earlier, recovered: true),
    };
    var before = await _readAsync(conn, row);

    var replayed = await _service(ctx).ReplayHeldForGenerationAsync(current, _gapOnly, 0);

    await Assert.That(replayed).IsEqualTo(0).Because($"a {kind} row is not the replay's to re-offer");
    await Assert.That(await _readAsync(conn, row)).IsEqualTo(before);
  }

  [Test]
  public async Task ARowItsOwnBuildRetriedBeforeItWasHeld_IsStillReplayedAsync() {
    // The generation replay appends the row's own build when that build restarts before the scan holds the row; that is
    // not a replay onto a later build.
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var earlier = _generation("earlier");
    var row = await _seedAsync(conn, GAP, status: 2, earlier, retried: [earlier]);

    var replayed = await _service(ctx).ReplayHeldForGenerationAsync(_generation("current"), _gapOnly, 0);

    await Assert.That(replayed).IsEqualTo(1);
    await Assert.That((await _readAsync(conn, row)).Status).IsEqualTo(0);
  }

  [Test]
  public async Task AReplayThatFailedTheSameWay_IsNeverReplayedAgainAsync() {
    // The message's first dead letter (earlier build), replayed onto the next build and dead-lettered there again for the
    // same reason: the re-entry's trigger holds the first under an operator hold, and the second is held by its own
    // build's scan. The build after that replays neither.
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var first = _generation("first");
    var second = _generation("second");
    var message = (Guid)TrackedGuid.New();
    var original = await _seedAsync(conn, GAP, status: 2, first, sourceId: message, retried: [second], operatorDisposition: 2);
    var again = await _seedAsync(conn, GAP, status: 2, second, sourceId: message);
    var originalBefore = await _readAsync(conn, original);
    var againBefore = await _readAsync(conn, again);

    var replayed = await _service(ctx).ReplayHeldForGenerationAsync(_generation("third"), _gapOnly, 0);

    await Assert.That(replayed).IsEqualTo(0)
      .Because("a message that fails the same way after its replay goes back to held, and is never looped");
    await Assert.That(await _readAsync(conn, original)).IsEqualTo(originalBefore);
    await Assert.That(await _readAsync(conn, again)).IsEqualTo(againBefore);
  }

  [Test]
  public async Task TwoDeadLettersOfOneMessage_FromTheSameBuild_AreBothReplayedAsync() {
    // A broker that redelivered the message on the failing build left two rows of one build: neither is a replay's failure.
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var earlier = _generation("earlier");
    var message = (Guid)TrackedGuid.New();
    await _seedAsync(conn, GAP, status: 2, earlier, sourceId: message);
    await _seedAsync(conn, GAP, status: 2, earlier, sourceId: message);

    var replayed = await _service(ctx).ReplayHeldForGenerationAsync(_generation("current"), _gapOnly, 0);

    await Assert.That(replayed).IsEqualTo(2);
  }

  [Test]
  public async Task TheReplay_IsOncePerGeneration_AndStaggeredAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var earlier = _generation("earlier");
    var current = _generation("current");
    var rows = new List<Guid>();
    for (var i = 0; i < 30; i++) {
      rows.Add(await _seedAsync(conn, GAP, status: 2, earlier));
    }
    var svc = _service(ctx);

    var first = await svc.ReplayHeldForGenerationAsync(current, _gapOnly, 30);
    // The scan holds them again on this build before a restart of the same build.
    await using (var hold = conn.CreateCommand()) {
      hold.CommandText = "UPDATE wh_dead_letters SET recovery_status = 2 WHERE dead_letter_id = ANY(@ids)";
      hold.Parameters.AddWithValue("ids", rows.ToArray());
      await hold.ExecuteNonQueryAsync();
    }
    var second = await svc.ReplayHeldForGenerationAsync(current, _gapOnly, 30);

    await Assert.That(first).IsEqualTo(30);
    await Assert.That(second).IsEqualTo(0).Because("a restart of the same build replays nothing again");
    await using var q = conn.CreateCommand();
    q.CommandText = @"
      SELECT count(DISTINCT next_recovery_at),
             count(*) FILTER (WHERE next_recovery_at > NOW() + INTERVAL '31 minutes')
      FROM wh_dead_letters WHERE dead_letter_id = ANY(@ids)";
    q.Parameters.AddWithValue("ids", rows.ToArray());
    await using var r = await q.ExecuteReaderAsync();
    await r.ReadAsync();
    await Assert.That(r.GetInt64(0)).IsGreaterThan(5L).Because("the re-offers are spread across the window, not one flood");
    await Assert.That(r.GetInt64(1)).IsEqualTo(0L);
  }

  [Test]
  public async Task NoReasons_ReplayNothingAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    await _seedAsync(conn, GAP, status: 2, _generation("earlier"));

    var replayed = await _service(ctx).ReplayHeldForGenerationAsync(_generation("current"), [], 0);

    await Assert.That(replayed).IsEqualTo(0);
  }

  [Test]
  public async Task AnEmptyGeneration_IsRefusedAsync() {
    await using var ctx = CreateDbContext();

    await Assert.That(async () => await _service(ctx).ReplayHeldForGenerationAsync("", _gapOnly, 0))
      .Throws<ArgumentException>();
  }

  // ===== Helpers =====

  private static string _generation(string name) => $"{name}/{(Guid)TrackedGuid.New():N}";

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

  private static async Task<Guid> _seedAsync(
      NpgsqlConnection conn, int reason, int status, string generation, int recoveryAttempts = 0, Guid? sourceId = null,
      string[]? retried = null, int operatorDisposition = 0, bool heldByOperator = false, bool recovered = false) {
    var id = (Guid)TrackedGuid.New();
    await using var ins = conn.CreateCommand();
    ins.CommandText = @"
      INSERT INTO wh_dead_letters
        (dead_letter_id, source_table, source_id, message_type, envelope, failure_reason, attempts_when_dlq,
         recovery_status, recovery_attempts, generation, retried_on_generations, operator_disposition, held_by_operator,
         recovered_at)
      VALUES (@id, 'wh_inbox', @src, 'Gap.Probe, Gap', '{}'::jsonb, @reason, 1,
              @st, @attempts, @gen, @retried, @disposition, @held, CASE WHEN @recovered THEN NOW() END)";
    ins.Parameters.AddWithValue("id", id);
    ins.Parameters.AddWithValue("src", sourceId ?? (Guid)TrackedGuid.New());
    ins.Parameters.AddWithValue(nameof(reason), reason);
    ins.Parameters.AddWithValue("st", status);
    ins.Parameters.AddWithValue("attempts", recoveryAttempts);
    ins.Parameters.AddWithValue("gen", generation);
    ins.Parameters.AddWithValue(nameof(retried), retried ?? []);
    ins.Parameters.AddWithValue("disposition", operatorDisposition);
    ins.Parameters.AddWithValue("held", heldByOperator);
    ins.Parameters.AddWithValue(nameof(recovered), recovered);
    await ins.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task<(int Status, int Attempts, bool Due, string Retried)> _readAsync(NpgsqlConnection conn, Guid id) {
    await using var q = conn.CreateCommand();
    q.CommandText = @"
      SELECT recovery_status, recovery_attempts, COALESCE(next_recovery_at <= NOW(), FALSE), retried_on_generations
      FROM wh_dead_letters WHERE dead_letter_id = @id";
    q.Parameters.AddWithValue(nameof(id), id);
    await using var r = await q.ExecuteReaderAsync();
    await r.ReadAsync();
    return (r.GetInt32(0), r.GetInt32(1), r.GetBoolean(2), string.Join(",", r.GetFieldValue<string[]>(3)));
  }
}
