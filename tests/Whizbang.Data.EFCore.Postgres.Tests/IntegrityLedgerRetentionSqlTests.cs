// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3083 (owner's decision): the integrity ledger is a bounded work queue whose work can be re-derived. The trim never
/// deletes an open row (one that is neither lost nor unhealable): it removes only settled rows past the cap, oldest first.
/// Open rows are bounded by backpressure instead: once an origin's open stream rows reach the cap, the audit opens no new
/// stream row for it (the report and repair outcomes answer "not now" and record nothing), and since every audit
/// recomputes its differences from digests, the next audit after rows close opens what waited. Nothing is lost; it waits.
/// </summary>
/// <docs>resilience/stream-integrity#the-ledger-is-a-bounded-work-queue</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1315_TheLedgerTrimKeepsOpenWorkAndOpeningWaitsAtTheCap.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class IntegrityLedgerRetentionSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.LedgerProbe, Contracts";

  [Test]
  public async Task Trim_PastTheCap_KeepsEveryOpenRow_AndRemovesOnlySettledOnesAsync() {
    var origin = TrackedGuid.New().Value;
    // Oldest first: four open rows, then three settled ones, the youngest last.
    for (var age = 10; age >= 7; age--) {
      await _rowAsync(origin, age, settled: null);
    }
    await _rowAsync(origin, 6, settled: "lost");
    await _rowAsync(origin, 5, settled: "unhealable");
    await _rowAsync(origin, 4, settled: "lost");

    var trimmed = await _scalarAsync("SELECT wh_integrity_ledger_trim(5)");

    await Assert.That(trimmed).IsEqualTo(2L).Because("seven rows against a cap of five: two over");
    await Assert.That(await _textAsync("SELECT string_agg(event_type, ',' ORDER BY event_type) FROM wh_integrity_ledger"))
      .IsEqualTo("T10,T4,T7,T8,T9").Because("every open row stays; the two oldest settled rows go");

    var over = await _scalarAsync("SELECT wh_integrity_ledger_trim(2)");

    await Assert.That(over).IsEqualTo(1L).Because("past the cap with only open rows left, nothing more is removed");
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_integrity_ledger WHERE lost_at IS NULL AND unhealable_at IS NULL"))
      .IsEqualTo(4L).Because("open rows are work, never history: the trim never deletes one");
  }

  [Test]
  public async Task AtTheCap_TheAuditOpensNoNewStreamRow_LosingNothing_AndTheNextAuditAfterTheDrainOpensItAsync() {
    var (full, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var open = new[] { TrackedGuid.New().Value, TrackedGuid.New().Value };
    foreach (var stream in open) {
      await _reportAsync(full, stream);
    }
    _ = await _scalarAsync("SELECT wh_integrity_ledger_trim(2)");
    var waiting = TrackedGuid.New().Value;

    await Assert.That(await _reportAsync(full, waiting)).IsEqualTo(0L)
      .Because("the origin's open stream rows are at the cap: the difference is not recorded now");
    await Assert.That(await _repairAsync(full, waiting)).IsEqualTo(0L).Because("nor is a repair begun for it");
    await Assert.That(await _rowsAsync(waiting)).IsEqualTo(0L);
    await Assert.That(await _reportAsync(other, TrackedGuid.New().Value)).IsEqualTo(2L).Because("only that origin waits");
    await Assert.That(await _reportAsync(full, Guid.Empty)).IsEqualTo(2L)
      .Because("its type rows still open, so its audit can still drill down");
    await Assert.That(await _reportAsync(full, open[0])).IsEqualTo(0L)
      .Because("a row it holds is still worked under its cooldown");
    await Assert.That(await _textAsync("SELECT origin_service_id::text || '|' || open_rows FROM wh_integrity_ledger_backpressure"))
      .IsEqualTo($"{full}|2").Because("the backpressure is recorded, for the gauge and the alert");

    // A row heals; the next maintenance lifts the backpressure, and the next audit opens what waited.
    await _execAsync("DELETE FROM wh_integrity_ledger WHERE stream_id = @s", ("s", open[1]));
    _ = await _scalarAsync("SELECT wh_integrity_ledger_trim(2)");

    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_integrity_ledger_backpressure")).IsEqualTo(0L);
    await Assert.That(await _reportAsync(full, waiting)).IsEqualTo(2L).Because("the audit rediscovers the difference and opens it");
  }

  [Test]
  public async Task Backpressure_KeepsTheTimeItBegan_WhileItLastsAsync() {
    var origin = TrackedGuid.New().Value;
    await _reportAsync(origin, TrackedGuid.New().Value);
    await _execAsync("""
      INSERT INTO wh_integrity_ledger_backpressure (origin_service_id, since, open_rows, max_entries, updated_at)
      VALUES (@o, TIMESTAMPTZ '2026-12-01Z', 1, 1, TIMESTAMPTZ '2026-12-01Z')
      """, ("o", origin));

    _ = await _scalarAsync("SELECT wh_integrity_ledger_trim(1)");

    await Assert.That(await _textAsync(
      "SELECT to_char(since AT TIME ZONE 'UTC', 'YYYY-MM-DD') || '|' || open_rows FROM wh_integrity_ledger_backpressure WHERE origin_service_id = @o",
      ("o", origin))).IsEqualTo("2026-12-01|1").Because("the alert says how long it has been active, so the start stays");
  }

  [Test]
  public async Task TheLedgerSummary_ReadsTheBackpressure_ForTheGaugeAndTheAlertAsync() {
    var origin = TrackedGuid.New().Value;
    await _execAsync("""
      INSERT INTO wh_integrity_ledger_backpressure (origin_service_id, since, open_rows, max_entries, updated_at)
      VALUES (@o, TIMESTAMPTZ '2026-12-12 10:00Z', 100000, 100000, NOW())
      """, ("o", origin));
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context,
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var summary = await coordinator.GetIntegrityLedgerSummaryAsync(5);

    await Assert.That(summary.Backpressure).IsEquivalentTo(
      [new Whizbang.Core.Observability.LedgerBackpressure(origin, new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), 100_000)]);
  }

  // ===== helpers =====

  private Task _rowAsync(Guid origin, int ageHours, string? settled) => _execAsync("""
    INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
      last_reported_at, repair_attempts, last_touched, first_seen_at, unhealable_at, lost_at, lost_reason)
    VALUES (@o, '', 'T' || @age, gen_random_uuid(), 1, 2, 3, 4, NOW(), 0, NOW() - make_interval(hours => @age), NOW(),
            CASE WHEN @settled::text IS NOT NULL THEN NOW() END, CASE WHEN @settled::text = 'lost' THEN NOW() END,
            CASE WHEN @settled::text = 'lost' THEN 'uncomparable' END)
    """, ("o", origin), ("age", ageHours), ("settled", (object?)settled ?? DBNull.Value));

  private Task<long> _reportAsync(Guid origin, Guid stream) => _scalarAsync(
    "SELECT wh_integrity_report_outcome(@o, '', @t, @s, 1, 2, 3, 4, NOW(), 3600)", ("o", origin), ("t", TYPE), ("s", stream));

  private Task<long> _repairAsync(Guid origin, Guid stream) => _scalarAsync(
    "SELECT wh_integrity_repair_outcome(@o, '', @t, @s, NOW(), 60, 5)", ("o", origin), ("t", TYPE), ("s", stream));

  private Task<long> _rowsAsync(Guid stream) =>
    _scalarAsync("SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream));

  private async Task _execAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private async Task<long> _scalarAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private async Task<string> _textAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }
}
