// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.Versioning;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2994, question 2c (owner decision): once the switch to stream order rule 2 has opened, an instance of a release
/// before it must not serve, since it would fold and store by rule 1 beside instances on rule 2. Opening the switch
/// records it in the migration ledger as a change applied by the release that applied 1200, marked lossy, whose name
/// tells the operator what to do; the release before it then stands down through the startup gate it already has, naming
/// that change. Started once with the platform's lossy rollback allowed, it rolls 1207 to 1200 back with the newer
/// release's stored reverse scripts, the switch's own reverse script clears the switch, and it serves on rule 1. Before
/// the switch opens nothing is recorded, so a rolling deploy is as it was.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#rolling-the-image-back-after-the-switch</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.sql</code-under-test>
public partial class StreamOrderGateSqlTests {
  private const string PLATFORM_LOSSY_KEY = "Whizbang:Startup:Platform:AllowLossyRollback=true";

  [Test]
  public async Task Gate_ClosedWhileAReleaseBeforeItIsLive_RecordsNothing_SoARollingDeployIsAsItWasAsync() {
    await using var conn = await _openAsync();
    _ = await _registerAnEarlierReleaseAsync(conn);

    var status = await StreamOrderSwitchFixture.OpenTheSwitchAsync(conn);
    var older = await StreamOrderSwitchFixture.MakeTheReleaseBeforeTheSwitchAsync(conn);
    var verdict = await StreamOrderSwitchFixture.AssessAsync(conn, older, StreamOrderSwitchFixture.AllowLossyPlatformRollback);

    await Assert.That(status).StartsWith("closed");
    await Assert.That(await _switchRowsAsync(conn)).IsEqualTo(0L).Because("the switch is recorded only when it opens");
    await Assert.That(verdict.Reason).DoesNotContain(StreamOrderSwitchFixture.SWITCH_ROW_PREFIX);
    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.Migrate).Because(verdict.Reason);
    await Assert.That(verdict.Rollback!.Changes.Select(c => c.Name)).All(n => !n.StartsWith(StreamOrderSwitchFixture.SWITCH_ROW_PREFIX, StringComparison.Ordinal));
  }

  [Test]
  public async Task Gate_Opening_RecordsTheSwitchAsAChangeOfTheReleaseThatApplied1200_Lossy_WhoseReverseScriptClearsItAsync() {
    await using var conn = await _openAsync();

    var opened = await StreamOrderSwitchFixture.OpenTheSwitchAsync(conn);
    var again = await _gateAsync();
    var row = await _switchRowAsync(conn);
    var applierOf1200 = await StreamOrderSwitchFixture.ScalarAsync<int>(conn,
      "SELECT COALESCE(applied_version_id, version_id) FROM wh_schema_migrations WHERE file_name LIKE '1200\\_%'");

    await Assert.That(opened).IsEqualTo("opened");
    await Assert.That(again).IsEqualTo("open");
    await Assert.That(await _switchRowsAsync(conn)).IsEqualTo(1L).Because("the switch is recorded once, when it opens");
    await Assert.That(row).IsNotNull();
    var found = row!;
    await Assert.That(found.Name).Contains(PLATFORM_LOSSY_KEY);
    await Assert.That(found.Name.Length).IsLessThanOrEqualTo(200).Because("the ledger's name column holds 200 characters");
    await Assert.That(found.Reversal).IsEqualTo("lossy");
    await Assert.That(found.Status).IsEqualTo((short)1);
    await Assert.That(found.AppliedVersionId).IsEqualTo(applierOf1200).Because("the release that applied 1200 is the one an operator deploys");

    await StreamOrderSwitchFixture.ExecuteAsync(conn, found.DownSql);

    await Assert.That(await _flagAsync(conn)).IsNull().Because("the switch's reverse script clears the switch");
  }

  [Test]
  public async Task AfterTheSwitch_TheReleaseBeforeIt_StandsDown_NamingItself_TheReleaseThatSwitched_When_AndTheWaysOutAsync() {
    await using var conn = await _openAsync();
    _ = await StreamOrderSwitchFixture.OpenTheSwitchAsync(conn);
    var switchedBy = await StreamOrderSwitchFixture.ScalarAsync<string>(conn, """
      SELECT v.library_version FROM wh_schema_migrations m JOIN wh_schema_versions v ON v.id = m.applied_version_id
      WHERE m.file_name LIKE '1200\_%'
      """);
    var today = await StreamOrderSwitchFixture.ScalarAsync<string>(conn, "SELECT to_char(now() AT TIME ZONE 'UTC', 'YYYY-MM-DD')");
    var older = await StreamOrderSwitchFixture.MakeTheReleaseBeforeTheSwitchAsync(conn);

    var verdict = await StreamOrderSwitchFixture.AssessAsync(conn, older, SchemaGateOverrides.None);

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(verdict.Reason).Contains($"library {StreamOrderSwitchFixture.OLDER_LIBRARY}").Because("it names this release");
    await Assert.That(verdict.Reason).Contains(StreamOrderSwitchFixture.SWITCH_ROW_PREFIX + " at " + today)
      .Because("it names the switch and when it opened");
    await Assert.That(verdict.Reason).Contains($"(applied by library {switchedBy},").Because("it names the release that switched");
    await Assert.That(verdict.Reason).Contains("deploy the release that switched it or newer");
    await Assert.That(verdict.Reason).Contains(PLATFORM_LOSSY_KEY);
  }

  [Test]
  public async Task AfterTheSwitch_WithItsLossyRollbackAllowed_TheReleaseBeforeIt_Rolls1207To1200Back_ClearsTheSwitch_AndServesAsync() {
    await using var conn = await _openAsync();
    _ = await StreamOrderSwitchFixture.OpenTheSwitchAsync(conn);
    var older = await StreamOrderSwitchFixture.MakeTheReleaseBeforeTheSwitchAsync(conn);

    var verdict = await StreamOrderSwitchFixture.AssessAsync(conn, older, StreamOrderSwitchFixture.AllowLossyPlatformRollback);
    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.Migrate).Because(verdict.Reason);
    var reversed = await StreamOrderSwitchFixture.RollBackAsync(ConnectionString, older, verdict);
    var afterwards = await StreamOrderSwitchFixture.AssessAsync(conn, older, SchemaGateOverrides.None);

    await Assert.That(verdict.Rollback!.Changes.Select(c => c.Name))
      .Contains(n => n.StartsWith(StreamOrderSwitchFixture.SWITCH_ROW_PREFIX, StringComparison.Ordinal));
    await Assert.That(reversed).IsEqualTo(9).Because("1200 to 1207 and the switch");
    await Assert.That(await _flagAsync(conn)).IsNull().Because("the switch is cleared");
    await Assert.That(await StreamOrderSwitchFixture.ScalarAsync<bool>(conn,
      "SELECT to_regprocedure('_wh_stream_order_version_first()') IS NULL AND to_regprocedure('wh_open_stream_order_gate()') IS NULL"))
      .IsTrue().Because("every path reads rule 1 again, as the release before the switch defines it");
    await Assert.That(await StreamOrderSwitchFixture.ScalarAsync<long>(conn,
      $"SELECT count(*) FROM wh_schema_migrations WHERE file_name ~ '^120[0-7]_' OR file_name LIKE '{StreamOrderSwitchFixture.SWITCH_ROW_PREFIX}%'"))
      .IsEqualTo(0L);
    await Assert.That(afterwards.Verdict).IsEqualTo(StartupVerdict.Current).Because("nothing was applied since the release before the switch");
    await Assert.That(afterwards.Rollback).IsNull();
  }

  [Test]
  public async Task Record_WithNoLedger_OrNo1200InIt_RecordsNothing_AndTheSwitchStillOpensAsync() {
    await using var conn = await _openAsync();
    bool withoutLedger;
    await using (var tx = await conn.BeginTransactionAsync()) {
      await StreamOrderSwitchFixture.ExecuteAsync(conn, "ALTER TABLE wh_schema_migrations RENAME TO wh_schema_migrations_away");
      withoutLedger = await StreamOrderSwitchFixture.ScalarAsync<bool>(conn, "SELECT _wh_record_stream_order_switch()");
      await tx.RollbackAsync();
    }
    await StreamOrderSwitchFixture.ExecuteAsync(conn, "DELETE FROM wh_schema_migrations WHERE file_name LIKE '1200\\_%'");

    var withoutRow = await StreamOrderSwitchFixture.ScalarAsync<bool>(conn, "SELECT _wh_record_stream_order_switch()");
    var opened = await StreamOrderSwitchFixture.OpenTheSwitchAsync(conn);

    await Assert.That(withoutLedger).IsFalse().Because("a pass run without tracking has no ledger to record the switch in");
    await Assert.That(withoutRow).IsFalse().Because("no release is recorded as having applied 1200, so none can be named");
    await Assert.That(opened).IsEqualTo("opened");
    await Assert.That(await _switchRowsAsync(conn)).IsEqualTo(0L);
  }

  private sealed record SwitchRow(string Name, string Reversal, short Status, int AppliedVersionId, string DownSql);

  private static Task<long> _switchRowsAsync(NpgsqlConnection conn) => StreamOrderSwitchFixture.ScalarAsync<long>(conn,
    $"SELECT count(*) FROM wh_schema_migrations WHERE file_name LIKE '{StreamOrderSwitchFixture.SWITCH_ROW_PREFIX}%'");

  private static async Task<SwitchRow?> _switchRowAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      SELECT file_name, reversal, status, applied_version_id, down_sql FROM wh_schema_migrations
      WHERE file_name LIKE '{StreamOrderSwitchFixture.SWITCH_ROW_PREFIX}%'
      """;
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return null;
    }
    return new SwitchRow(reader.GetString(0), reader.GetString(1), reader.GetInt16(2), reader.GetInt32(3), reader.GetString(4));
  }
}
