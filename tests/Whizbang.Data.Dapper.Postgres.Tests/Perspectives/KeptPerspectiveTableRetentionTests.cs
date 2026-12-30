// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// #3358: the table a blue-green rebuild replaced has a time limit, against a real database. The swap records what it kept;
/// a table from before it recorded any gets the whole retention from the first time it is found, and only when the names
/// the swap gives show on it; nothing else is ever dropped, whatever its name; and a drop that cannot get its lock leaves
/// the table to a later call. A test ages a table by moving its record back, never by waiting.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/PostgresPerspectiveTableSwapper.KeptTables.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1780_AKeptPerspectiveTableHasATimeLimit.sql</code-under-test>
[Category("Integration")]
public class KeptPerspectiveTableRetentionTests : PostgresTestBase {
  private const string LIVE = "wh_per_kept_order";
  private const string KEPT = LIVE + "_bg_old";
  private static readonly TimeSpan _retention = TimeSpan.FromDays(14);
  private static readonly TimeSpan _lockTimeout = TimeSpan.FromMilliseconds(200);

  private PostgresPerspectiveTableSwapper _swapper(string? schema = null) => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, schema);

  private Task<IReadOnlyList<KeptPerspectiveTable>> _runAsync(string? schema = null) =>
    _swapper(schema).DropExpiredPreviousTablesAsync(_retention, _lockTimeout, CancellationToken.None);

  [Test]
  [Arguments(null)]
  [Arguments("public")]
  public async Task AKeptTableOlderThanTheRetention_IsDropped_AndANewerOneIsNotAsync(string? schema) {
    await _swapAsync(LIVE, schema);
    await _swapAsync("wh_per_kept_newer", schema);

    var before = await _runAsync(schema);
    await _ageAsync(KEPT, "14 days");
    await _ageAsync("wh_per_kept_newer_bg_old", "13 days");
    var after = await _runAsync(schema);

    await Assert.That(before.Select(t => (t.Table, t.Outcome, t.FirstSeen))).IsEquivalentTo([
      (KEPT, KeptPerspectiveTableOutcome.Kept, false), ("wh_per_kept_newer_bg_old", KeptPerspectiveTableOutcome.Kept, false),
    ]).Because("the swap recorded both, so neither is new to maintenance");
    await Assert.That(before.All(t => t.DropAfter == t.KeptSince + _retention && t.Bytes > 0)).IsTrue().Because("an operator can see until when, and how much");
    await Assert.That(after.Single(t => t.Table == KEPT).Outcome).IsEqualTo(KeptPerspectiveTableOutcome.Dropped);
    await Assert.That(await _existsAsync(KEPT)).IsFalse();
    await Assert.That(await _existsAsync(LIVE)).IsTrue();
    await Assert.That(await _existsAsync("wh_per_kept_newer_bg_old")).IsTrue();
    await Assert.That((await _runAsync(schema)).Select(t => t.Table)).IsEquivalentTo(["wh_per_kept_newer_bg_old"]).Because("a dropped table leaves no record");
  }

  [Test]
  public async Task AKeptTableWithNoRecordedAge_IsGivenOne_AndIsNotDroppedAtOnceAsync() {
    await _swapAsync(LIVE);
    await _forgetAsync(KEPT);

    var found = await _runAsync();
    var foundAgain = await _runAsync();
    await _ageAsync(KEPT, "15 days");
    var later = await _runAsync();

    await Assert.That(found.Select(t => (t.Table, t.Outcome, t.FirstSeen))).IsEquivalentTo([(KEPT, KeptPerspectiveTableOutcome.Kept, true)]);
    await Assert.That(found[0].DropAfter).IsEqualTo(found[0].KeptSince + _retention).Because("it gets the whole retention from when it was first seen");
    await Assert.That(foundAgain.Select(t => (t.KeptSince, t.FirstSeen))).IsEquivalentTo([(found[0].KeptSince, false)]).Because("seeing it again does not start it over");
    await Assert.That(later.Single().Outcome).IsEqualTo(KeptPerspectiveTableOutcome.Dropped);
    await Assert.That(await _existsAsync(KEPT)).IsFalse();
  }

  /// <summary>Each of these has the suffix, and none was made by a swap.</summary>
  [Test]
  public async Task ATableThatMerelyEndsInTheSuffix_IsNeverDropped_HoweverOldAsync() {
    await _createAsync(LIVE);
    await _createAsync("wh_per_kept_copy");
    await _createAsync("wh_per_kept_renamed");
    await _createAsync("wh_per_kept_indexed");
    await _createAsync("wh_per_kept_nokey", register: false);
    await _executeAsync("ALTER TABLE wh_per_kept_nokey DROP CONSTRAINT wh_per_kept_nokey_pkey");
    await _registerAsync("wh_per_kept_nokey");
    await _executeAsync("""
      CREATE TABLE notes_bg_old (id uuid PRIMARY KEY);
      CREATE TABLE wh_per_kept_order_bg_old AS SELECT * FROM wh_per_kept_order;
      CREATE TABLE wh_per_kept_copy_bg_old (LIKE wh_per_kept_copy INCLUDING ALL);
      CREATE TABLE wh_per_kept_nokey_bg_old (id uuid);
      ALTER TABLE wh_per_kept_renamed RENAME TO wh_per_kept_renamed_bg_old;
      CREATE TABLE wh_per_kept_renamed (id uuid PRIMARY KEY);
      """);
    await _swapAsync("wh_per_kept_indexed", create: false);
    await _forgetAsync("wh_per_kept_indexed_bg_old");
    await _executeAsync("CREATE INDEX someones_index ON wh_per_kept_indexed_bg_old (lane)");
    string[] names = ["notes_bg_old", KEPT, "wh_per_kept_copy_bg_old", "wh_per_kept_indexed_bg_old", "wh_per_kept_nokey_bg_old", "wh_per_kept_renamed_bg_old"];

    var found = await _runAsync();
    foreach (var name in names) {
      await _ageAsync(name, "5 years");
    }
    var later = await _runAsync();

    await Assert.That(found.Select(t => t.Table)).IsEquivalentTo(names);
    await Assert.That(found.All(t => t is { Outcome: KeptPerspectiveTableOutcome.NotProven, FirstSeen: true, DropAfter: null, Note: not null })).IsTrue();
    await Assert.That(later.All(t => t is { Outcome: KeptPerspectiveTableOutcome.NotProven, FirstSeen: false })).IsTrue().Because("each is reported once and kept for good");
    foreach (var name in names) {
      await Assert.That(await _existsAsync(name)).IsTrue();
    }
  }

  /// <summary>A record speaks of one table: a table that took the name afterwards is not it.</summary>
  [Test]
  public async Task ATableThatTookAKeptTablesName_IsNotTheOneRecorded_AndIsNotDroppedAsync() {
    await _swapAsync(LIVE);
    _ = await _runAsync();
    await _ageAsync(KEPT, "30 days");
    await _executeAsync($"DROP TABLE {KEPT}; CREATE TABLE {KEPT} (id uuid PRIMARY KEY)");

    var after = await _runAsync();

    await Assert.That(after.Select(t => (t.Table, t.Outcome, t.FirstSeen))).IsEquivalentTo([(KEPT, KeptPerspectiveTableOutcome.NotProven, true)]);
    await Assert.That(await _existsAsync(KEPT)).IsTrue();
  }

  [Test]
  public async Task ALaterSwap_StartsTheKeptTablesTimeOver_AndARecordWhoseTableIsGoneGoesAsync() {
    await _swapAsync(LIVE);
    _ = await _runAsync();
    await _ageAsync(KEPT, "30 days");
    await _swapAsync(LIVE, create: false);

    var after = await _runAsync();
    await _executeAsync($"DROP TABLE {KEPT}");
    var gone = await _runAsync();

    await Assert.That(after.Select(t => t.Outcome)).IsEquivalentTo([KeptPerspectiveTableOutcome.Kept]).Because("the second swap kept another table, from now");
    await Assert.That(gone).IsEmpty();
  }

  /// <summary>A table found without proof is proven once what was in the way is gone, and gets the whole retention from then.</summary>
  [Test]
  public async Task ATableProvenLater_GetsTheWholeRetentionFromThenAsync() {
    await _swapAsync(LIVE);
    await _forgetAsync(KEPT);
    await _executeAsync($"CREATE INDEX someones_index ON {KEPT} (lane)");
    _ = await _runAsync();
    await _ageAsync(KEPT, "1 year");
    await _executeAsync("DROP INDEX someones_index");

    var proven = await _runAsync();

    await Assert.That(proven.Select(t => (t.Outcome, t.FirstSeen, t.Note))).IsEquivalentTo([(KeptPerspectiveTableOutcome.Kept, false, (string?)null)]);
    await Assert.That(await _existsAsync(KEPT)).IsTrue();
  }

  [Test]
  public async Task ADropThatCannotGetItsLock_GivesUp_AndTheNextCallDropsItAsync() {
    await _swapAsync(LIVE);
    _ = await _runAsync();
    await _ageAsync(KEPT, "15 days");
    await using var reader = new NpgsqlConnection(ConnectionString);
    await reader.OpenAsync();
    await using var reading = await reader.BeginTransactionAsync();
    await reader.ExecuteAsync($"SELECT count(*) FROM {KEPT}", transaction: reading);

    var held = await _runAsync();
    var whileHeld = await _existsAsync(KEPT);
    await reading.RollbackAsync();
    var free = await _runAsync();

    await Assert.That(held.Single().Outcome).IsEqualTo(KeptPerspectiveTableOutcome.LockTimedOut);
    await Assert.That(whileHeld).IsTrue();
    await Assert.That(free.Single().Outcome).IsEqualTo(KeptPerspectiveTableOutcome.Dropped);
    await Assert.That(await _existsAsync(KEPT)).IsFalse();
  }

  [Test]
  public async Task ADropTheDatabaseRefuses_IsReported_AndHoldsBackNoOtherTableAsync() {
    await _swapAsync(LIVE);
    await _swapAsync("wh_per_kept_newer");
    _ = await _runAsync();
    await _executeAsync($"CREATE VIEW reads_the_kept_table AS SELECT id FROM {KEPT}");
    await _ageAsync(KEPT, "20 days");
    await _ageAsync("wh_per_kept_newer_bg_old", "15 days");

    var after = await _runAsync();

    await Assert.That(after.Select(t => (t.Table, t.Outcome))).IsEquivalentTo([
      (KEPT, KeptPerspectiveTableOutcome.DropFailed), ("wh_per_kept_newer_bg_old", KeptPerspectiveTableOutcome.Dropped),
    ]);
    await Assert.That(after.Single(t => t.Table == KEPT).Note).Contains(KEPT).Because("the reason is the database's own");
    await Assert.That((await _runAsync()).Single().Outcome).IsEqualTo(KeptPerspectiveTableOutcome.DropFailed).Because("its record stays, so a later cycle tries again");
  }

  /// <summary>What was read before the lock is read again under it, so a table kept anew meanwhile is not dropped.</summary>
  [Test]
  public async Task ATableKeptAnewWhileTheDropWaited_IsLeftAloneAsync() {
    await _swapAsync(LIVE);
    _ = await _runAsync();
    await _ageAsync(KEPT, "15 days");
    // Its time limit is already written, so the first thing the call below waits for is the table's lock.
    await _executeAsync("UPDATE wh_kept_perspective_tables SET drop_after = kept_at + interval '14 days'");
    await using var other = new NpgsqlConnection(ConnectionString);
    await other.OpenAsync();
    await using var tx = await other.BeginTransactionAsync();
    await other.ExecuteAsync($"LOCK TABLE {KEPT} IN ACCESS EXCLUSIVE MODE", transaction: tx);
    await other.ExecuteAsync("UPDATE wh_kept_perspective_tables SET kept_at = now(), drop_after = now() + interval '14 days'", transaction: tx);
    // The server says so on the waiting session itself, once it has waited deadlock_timeout: the exact transition.
    var lockWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var swapper = new PostgresPerspectiveTableSwapper(async ct => {
      var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) {
        Options = "-c log_lock_waits=on -c deadlock_timeout=1ms -c client_min_messages=log",
      }.ConnectionString);
      connection.Notice += (_, e) => {
        if (e.Notice.MessageText.Contains("still waiting for AccessExclusiveLock", StringComparison.Ordinal)) {
          lockWait.TrySetResult();
        }
      };
      await connection.OpenAsync(ct);
      return connection;
    }, schema: null);
    var waiting = swapper.DropExpiredPreviousTablesAsync(_retention, TimeSpan.FromSeconds(30), CancellationToken.None);
    await Assert.That(await Task.WhenAny(lockWait.Task, waiting)).IsSameReferenceAs(lockWait.Task).Because("the drop waits for the lock the other session holds");
    await tx.CommitAsync();

    var after = await waiting;

    await Assert.That(after.Single().Outcome).IsEqualTo(KeptPerspectiveTableOutcome.Kept).Because("under the lock it reads the record again, which says the table was kept anew");
    await Assert.That(await _existsAsync(KEPT)).IsTrue();
  }

  // =================================================================================================

  private async Task _createAsync(string live, bool register = true) {
    await _executeAsync($$"""
      CREATE TABLE {{live}} (id uuid PRIMARY KEY, data jsonb NOT NULL, lane text NOT NULL DEFAULT 'cold');
      CREATE INDEX idx_{{live}}_lane ON {{live}} (lane);
      """);
    if (register) {
      await _registerAsync(live);
    }
  }

  private Task _registerAsync(string live) => _executeAsync($$"""
    INSERT INTO wh_perspective_registry (clr_type_name, table_name, schema_json, schema_hash, service_name)
    VALUES ('Tests.{{live}}', '{{live}}', '{}'::jsonb, 'h', 'svc')
    """);

  private async Task _swapAsync(string live, string? schema = null, bool create = true) {
    if (create) {
      await _createAsync(live);
    }
    var swapper = _swapper(schema);
    var shadow = await swapper.CreateShadowAsync(live, CancellationToken.None);
    _ = await swapper.SwapAsync(new PerspectiveTableSwap(live, shadow, KeepPrevious: true, TimeSpan.FromSeconds(10)), _ => Task.CompletedTask, CancellationToken.None);
  }

  // As a swap by a release that recorded nothing leaves it.
  private Task _forgetAsync(string table) => _executeAsync($"DELETE FROM wh_kept_perspective_tables WHERE table_name = '{table}'");

  private Task _ageAsync(string table, string by) =>
    _executeAsync($"UPDATE wh_kept_perspective_tables SET kept_at = now() - interval '{by}' WHERE table_name = '{table}'");

  private async Task _executeAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _ = await conn.ExecuteAsync(sql);
  }

  private async Task<bool> _existsAsync(string table) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return await conn.QuerySingleAsync<bool>("SELECT to_regclass(@table) IS NOT NULL", new { table });
  }
}
