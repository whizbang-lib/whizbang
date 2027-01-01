// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>
/// Migration 1561 (#3186): the stored form of each protected member of a perspective table. A member whose form changed
/// converts until a whole rebuild that began at its current generation rewrote every row, and the reconcile names the
/// rebuild to queue. Toward ciphertext is recorded at once; toward plaintext waits for every live instance that writes
/// ciphertext; a rebuild is queued, and settles, only while every live instance writes the recorded form, and a live
/// instance of an earlier release (one that declares nothing) holds both. Liveness is seeded on the database's clock.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1561_AProtectedMembersStoredFormIsRecordedUntilItsRowsAreRewritten.sql</code-under-test>
[Category("Shard3")]
public class ProtectedFormsSqlTests : EFCoreTestBase {
  private const short PLAINTEXT = 1;
  private const short CIPHERTEXT = 2;
  private const string TABLE = "wh_per_protected_forms_probe";
  private const string MEMBER = "Email";
  private static readonly TimeSpan _anHour = TimeSpan.FromHours(1);
  private static readonly Guid _a = Guid.Parse("019a3186-0000-7000-8000-0000000000a1");
  private static readonly Guid _b = Guid.Parse("019a3186-0000-7000-8000-0000000000b2");
  private static readonly Guid _earlier = Guid.Parse("019a3186-0000-7000-8000-0000000000e3");

  [Test]
  public async Task Reconcile_AFirstRecord_OfAPlaintextMemberOnATableWithRows_IsConvertingAndQueuesItsRebuildAsync() {
    await using var conn = await _openAsync();
    await _tableAsync(conn, withRow: true);
    await _heartbeatAsync(conn, _a);

    var queued = await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);

    var row = await _rowAsync(conn);
    await Assert.That(row.Form).IsEqualTo(PLAINTEXT);
    await Assert.That(row.Generation).IsEqualTo(1);
    await Assert.That(row.Settled).IsFalse().Because("nothing recorded the form its rows were written in");
    await Assert.That(queued).Count().IsEqualTo(1);
    await Assert.That(queued[0].Table).IsEqualTo(TABLE);
    await Assert.That(row.Operation).IsEqualTo(queued[0].Operation);
  }

  [Test]
  public async Task Reconcile_AFirstRecord_OnAnEmptyTable_OrOfACiphertextMember_IsSettledAsync() {
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _a);

    var absent = await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);
    var absentRow = await _rowAsync(conn);
    await _tableAsync(conn, withRow: false);
    var empty = await _reconcileAsync(conn, _a, [(TABLE, "Phone", PLAINTEXT)], _anHour);
    await _execAsync(conn, $"INSERT INTO {TABLE} (id) VALUES (gen_random_uuid())");
    var sealedMember = await _reconcileAsync(conn, _a, [(TABLE, "Iban", CIPHERTEXT)], _anHour);

    await Assert.That(absentRow.Settled).IsTrue().Because("a table that does not exist holds no row");
    await Assert.That((await _rowAsync(conn, "Phone")).Settled).IsTrue();
    await Assert.That((await _rowAsync(conn, "Iban")).Settled).IsTrue()
      .Because("a ciphertext member is queried as ciphertext whatever its rows hold");
    await Assert.That(absent).IsEmpty();
    await Assert.That(empty).IsEmpty();
    await Assert.That(sealedMember).IsEmpty();
  }

  [Test]
  public async Task Reconcile_AChangedForm_IsConverting_AndQueuesOneRebuild_HoweverManyInstancesReconcileAsync() {
    await using var conn = await _openAsync();
    await _tableAsync(conn, withRow: true);
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _b);
    await _reconcileAsync(conn, _a, CIPHERTEXT, _anHour);
    await _reconcileAsync(conn, _b, CIPHERTEXT, _anHour);

    var bFirst = await _reconcileAsync(conn, _b, PLAINTEXT, _anHour);
    var afterB = await _rowAsync(conn);
    var aSecond = await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);
    var bAgain = await _reconcileAsync(conn, _b, PLAINTEXT, _anHour);
    var aAgain = await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);

    await Assert.That(bFirst).IsEmpty();
    await Assert.That(afterB.Form).IsEqualTo(CIPHERTEXT).Because("instance a still writes ciphertext");
    await Assert.That(aSecond).Count().IsEqualTo(1);
    var row = await _rowAsync(conn);
    await Assert.That(row.Form).IsEqualTo(PLAINTEXT);
    await Assert.That(row.Generation).IsEqualTo(2);
    await Assert.That(row.Settled).IsFalse();
    await Assert.That(bAgain).IsEmpty().Because("the rebuild is queued once, by whichever instance found it due");
    await Assert.That(aAgain).IsEmpty();
  }

  [Test]
  public async Task Reconcile_TowardPlaintext_WaitsForALiveCiphertextWriter_TowardCiphertext_NeverWaitsAsync() {
    await using var conn = await _openAsync();
    await _tableAsync(conn, withRow: false);
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _b);
    await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);
    await _reconcileAsync(conn, _b, PLAINTEXT, _anHour);

    var sealedByA = await _reconcileAsync(conn, _a, CIPHERTEXT, _anHour);
    var afterA = await _rowAsync(conn);
    var bStillPlaintext = await _reconcileAsync(conn, _b, PLAINTEXT, _anHour);
    var afterB = await _rowAsync(conn);
    var bUpgraded = await _reconcileAsync(conn, _b, CIPHERTEXT, _anHour);

    await Assert.That(afterA.Form).IsEqualTo(CIPHERTEXT).Because("toward ciphertext is recorded at once, so no instance queries it in the database");
    await Assert.That(afterA.Settled).IsFalse();
    await Assert.That(sealedByA).IsEmpty().Because("instance b still writes plaintext, so a rebuild now would be overwritten");
    await Assert.That(afterB.Form).IsEqualTo(CIPHERTEXT).Because("an instance still writing plaintext never changes it back while a live one writes ciphertext");
    await Assert.That(afterB.Generation).IsEqualTo(afterA.Generation);
    await Assert.That(bStillPlaintext).IsEmpty();
    await Assert.That(bUpgraded).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Reconcile_ALiveInstanceOfAnEarlierRelease_HoldsTheRebuildUntilItIsGoneAsync() {
    await using var conn = await _openAsync();
    await _tableAsync(conn, withRow: true);
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _earlier);

    var held = await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);
    await _execAsync(conn, $"UPDATE wh_service_instances SET last_heartbeat_at = clock_timestamp() - INTERVAL '1 hour' WHERE instance_id = '{_earlier}'");
    var released = await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);

    await Assert.That(held).IsEmpty().Because("an instance that declares nothing may write either form");
    await Assert.That((await _rowAsync(conn)).Settled).IsFalse();
    await Assert.That(released).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Reconcile_QueuesARebuildAgain_OnlyOnceTheLastIsNoLongerActiveAndTheRetryDelayPassedAsync() {
    await using var conn = await _openAsync();
    await _tableAsync(conn, withRow: true);
    await _heartbeatAsync(conn, _a);
    var first = (await _reconcileAsync(conn, _a, PLAINTEXT, _anHour)).Single().Operation;

    var withinDelay = await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);
    var ledger = _ledger(_a);
    _ = await ledger.RequestAsync(_request(first), OperationStart.Queued, CancellationToken.None);
    var whileQueued = await _reconcileAsync(conn, _a, PLAINTEXT, TimeSpan.Zero);
    var claimed = await ledger.ClaimAsync(3, CancellationToken.None);
    var whileRunning = await _reconcileAsync(conn, _a, PLAINTEXT, TimeSpan.Zero);
    _ = await ledger.FinishAsync(first, OperationState.Failed, null, "boom", null, CancellationToken.None);
    var afterFailure = await _reconcileAsync(conn, _a, PLAINTEXT, TimeSpan.Zero);

    await Assert.That(withinDelay).IsEmpty();
    await Assert.That(claimed!.Request.OperationId).IsEqualTo(first);
    await Assert.That(whileQueued).IsEmpty();
    await Assert.That(whileRunning).IsEmpty();
    await Assert.That(afterFailure).Count().IsEqualTo(1);
    await Assert.That(afterFailure[0].Operation).IsNotEqualTo(first);
    await Assert.That((await _rowAsync(conn)).Operation).IsEqualTo(afterFailure[0].Operation);
  }

  [Test]
  public async Task Settle_SettlesOnlyTheGenerationTheRebuildBeganWith_InTheFormItWroteAsync() {
    await using var conn = await _openAsync();
    await _tableAsync(conn, withRow: true);
    await _heartbeatAsync(conn, _a);
    await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);

    var olderGeneration = await _settleAsync(conn, _a, PLAINTEXT, generation: 0);
    var otherForm = await _settleAsync(conn, _a, CIPHERTEXT, generation: 1);
    var settled = await _settleAsync(conn, _a, PLAINTEXT, generation: 1);
    var again = await _settleAsync(conn, _a, PLAINTEXT, generation: 1);

    await Assert.That(olderGeneration).IsEqualTo(0).Because("a rebuild that began before the change may have written the earlier form");
    await Assert.That(otherForm).IsEqualTo(0).Because("a rebuild that wrote another form settles nothing");
    await Assert.That(settled).IsEqualTo(1);
    await Assert.That(again).IsEqualTo(0);
    await Assert.That((await _rowAsync(conn)).Settled).IsTrue();
  }

  [Test]
  public async Task Settle_WaitsWhileALiveInstanceWritesAnotherFormAsync() {
    await using var conn = await _openAsync();
    await _tableAsync(conn, withRow: true);
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _b);
    await _reconcileAsync(conn, _a, PLAINTEXT, _anHour);
    await _execAsync(conn, $"""
      INSERT INTO wh_perspective_protected_form_declarations (instance_id, table_name, member_name, form)
      VALUES ('{_b}', '', '', 0), ('{_b}', '{TABLE}', '{MEMBER}', {CIPHERTEXT})
      """);

    var whileMixed = await _settleAsync(conn, _a, PLAINTEXT, generation: 1);
    await _execAsync(conn, $"UPDATE wh_service_instances SET last_heartbeat_at = clock_timestamp() - INTERVAL '1 hour' WHERE instance_id = '{_b}'");
    var onceGone = await _settleAsync(conn, _a, PLAINTEXT, generation: 1);

    await Assert.That(whileMixed).IsEqualTo(0).Because("instance b may write the envelope into a row the rebuild rewrote");
    await Assert.That(onceGone).IsEqualTo(1);
  }

  // --- helpers ----------------------------------------------------------------------------------

  private sealed record Recorded(short Form, int Generation, bool Settled, Guid? Operation);

  private static Task<List<(string Table, Guid Operation)>> _reconcileAsync(
      NpgsqlConnection conn, Guid instance, short form, TimeSpan retryAfter) =>
    _reconcileAsync(conn, instance, [(TABLE, MEMBER, form)], retryAfter);

  private static async Task<List<(string Table, Guid Operation)>> _reconcileAsync(
      NpgsqlConnection conn, Guid instance, (string Table, string Member, short Form)[] members, TimeSpan retryAfter) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT table_name, operation_id FROM wh_protected_forms_reconcile(@i, @t, @m, @f, @r)";
    cmd.Parameters.AddWithValue("i", instance);
    cmd.Parameters.AddWithValue("t", members.Select(m => m.Table).ToArray());
    cmd.Parameters.AddWithValue("m", members.Select(m => m.Member).ToArray());
    cmd.Parameters.AddWithValue("f", members.Select(m => m.Form).ToArray());
    cmd.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Interval) { Value = retryAfter });
    var queued = new List<(string, Guid)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      queued.Add((reader.GetString(0), reader.GetGuid(1)));
    }
    return queued;
  }

  private static async Task<int> _settleAsync(NpgsqlConnection conn, Guid instance, short form, int generation) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_protected_forms_settle(@i, @t, @m, @f, @g)";
    cmd.Parameters.AddWithValue("i", instance);
    cmd.Parameters.AddWithValue("t", TABLE);
    cmd.Parameters.AddWithValue("m", new[] { MEMBER });
    cmd.Parameters.AddWithValue("f", new[] { form });
    cmd.Parameters.AddWithValue("g", new[] { generation });
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Recorded> _rowAsync(NpgsqlConnection conn, string member = MEMBER) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT form, generation, settled_at IS NOT NULL, rebuild_operation_id FROM wh_perspective_protected_forms "
      + "WHERE table_name = @t AND member_name = @m";
    cmd.Parameters.AddWithValue("t", TABLE);
    cmd.Parameters.AddWithValue("m", member);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return new Recorded(reader.GetInt16(0), reader.GetInt32(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetGuid(3));
  }

  private static async Task _tableAsync(NpgsqlConnection conn, bool withRow) {
    await _execAsync(conn, $"CREATE TABLE IF NOT EXISTS {TABLE} (id UUID PRIMARY KEY, data JSONB)");
    if (withRow) {
      await _execAsync(conn, $"INSERT INTO {TABLE} (id) VALUES (gen_random_uuid())");
    }
  }

  private PgOperationLedger _ledger(Guid instance) =>
    new(new PostgresArchiveConnection(async ct => await _openAsync(ct), null), new ServiceInstanceProvider(instance, "test", "test-host", 1));

  private static OperationRequest _request(Guid operation) =>
    new(operation, "Test.Probe", RebuildMode.BlueGreen, null, new RebuildOrigin(null, RebuildTrigger.Migration, "protected-storage"));

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken = default) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, @mode)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("mode", InstanceConnectionModes.POOLED);
    await cmd.ExecuteNonQueryAsync();
  }
}
