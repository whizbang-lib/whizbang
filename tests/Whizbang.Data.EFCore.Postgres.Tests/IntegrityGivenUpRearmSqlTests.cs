// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2742: a ledger row repair gave up on (marked unhealable or exhausted, or at the attempt budget) stayed given up for
/// good. The idle re-check reached it (its re-check stamp moved) but left it as it was, so nothing asked the origin again
/// after a release fixed the reason it gave up, and a row on a stream archived here never reached the stored-digest heal
/// #2722 applies on an answer. Now the re-check's claim re-arms a given-up row on a bounded back-off (a fresh, capped
/// ladder, the wait doubling with each re-arm up to a cap), heals a given-up row on a stream archived here whose stored
/// whole-stream digest equals the origin digest it recorded, and leaves a row still being repaired, or still in its
/// back-off, alone. An upgrade gives every row given up before the fix one fresh attempt, once.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/881_ARepairGivenUpOnIsAskedAgainOnABackOff.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityGivenUpRearmSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.TypeA";
  private const string OPENED = "whizbang.stream_integrity.ledger_buckets_opened";
  private const string CLOSED = "whizbang.stream_integrity.ledger_buckets_closed";
  private const int MAX_ATTEMPTS = 8;
  private const long ORIGIN_LO = 11;
  private const long ORIGIN_HI = 21;
  // Fixed instants, not the host clock: every function under test takes the caller's clock.
  private static readonly DateTimeOffset _t0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
  private static readonly IntegrityGivenUpRearm _rearm = new(MAX_ATTEMPTS, TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(1440));
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  // ===== a per-stream row repair gave up on =====

  [Test]
  public async Task ClaimLedgerRecheck_AnExhaustedRowPastItsBackOff_IsReArmed_AndRepairAsksAgainAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at");
    await Assert.That((await _grantAsync(coordinator, key, _t0.AddHours(3)))[0]).IsFalse().Because("precondition: the budget is spent");

    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _t0.AddHours(3));

    await Assert.That(claimed.Select(c => c.StreamId)).IsEquivalentTo([key.StreamId])
      .Because("the re-armed row is still re-checked: its answer heals it if the gap has closed");
    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((0, false, false, 1))
      .Because("a fresh ladder: no attempts, neither mark, and one re-arm counted for the next back-off");
    await Assert.That((await _grantAsync(coordinator, key, _t0.AddHours(3)))[0]).IsTrue()
      .Because("with a fresh budget, the origin is asked for the gap again");
  }

  [Test]
  public async Task ClaimLedgerRecheck_AnUnhealableRowPastItsBackOff_IsReArmed_AndCountedReopenedAsync() {
    var (coordinator, metrics, conn) = await _arrangeAsync();
    var key = await _givenUpStreamRowAsync(coordinator, conn, "unhealable_at");
    var reopenedBefore = _how(metrics, OPENED, StreamIntegrityMetrics.OPENED_REOPENED);

    _ = await _claimAsync(coordinator, key.OriginServiceId, _t0.AddHours(3));

    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((0, false, false, 1));
    await Assert.That(_how(metrics, OPENED, StreamIntegrityMetrics.OPENED_REOPENED) - reopenedBefore).IsEqualTo(1L)
      .Because("the mark had closed the bucket; lifting it opens it again, so opened and closed stay exact");
  }

  [Test]
  public async Task ClaimLedgerRecheck_ARowAtTheBudgetWithNoMark_IsReArmedAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpStreamRowAsync(coordinator, conn, mark: null);

    _ = await _claimAsync(coordinator, key.OriginServiceId, _t0.AddHours(3));

    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((0, false, false, 1))
      .Because("a row that spent its budget before the last attempt stamped a mark has given up all the same");
  }

  [Test]
  public async Task ClaimLedgerRecheck_ARowReArmedBefore_WaitsTwiceAsLongPerReArm_UpToTheCapAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var once = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at", origin);
    var often = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at", origin);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET given_up_rearms = 1 WHERE stream_id = $1", once.StreamId);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET given_up_rearms = 10 WHERE stream_id = $1", often.StreamId);

    _ = await _claimAsync(coordinator, origin, _t0.AddMinutes(119));
    var onceTooSoon = await _ladderAsync(conn, once);
    _ = await _claimAsync(coordinator, origin, _t0.AddMinutes(120));
    var onceDue = await _ladderAsync(conn, once);
    var oftenTooSoon = await _ladderAsync(conn, often);
    _ = await _claimAsync(coordinator, origin, _t0.AddMinutes(1439));
    var oftenStillTooSoon = await _ladderAsync(conn, often);
    _ = await _claimAsync(coordinator, origin, _t0.AddMinutes(1440));
    var oftenDue = await _ladderAsync(conn, often);

    await Assert.That(onceTooSoon).IsEqualTo((MAX_ATTEMPTS, true, false, 1))
      .Because("a row re-armed once that gave up again waits twice the first wait: two hours, not one");
    await Assert.That(onceDue).IsEqualTo((0, false, false, 2));
    await Assert.That(oftenTooSoon).IsEqualTo((MAX_ATTEMPTS, true, false, 10));
    await Assert.That(oftenStillTooSoon).IsEqualTo((MAX_ATTEMPTS, true, false, 10))
      .Because("ten re-arms would double the hour past a day; the cap is the longest wait");
    await Assert.That(oftenDue).IsEqualTo((0, false, false, 11)).Because("at the cap, the row is asked again");
  }

  [Test]
  public async Task ClaimLedgerRecheck_LeavesARowStillBeingRepaired_ARowAwaitingItsAnswer_AndOneInItsBackOffAloneAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var repairing = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, TrackedGuid.New().Value);
    await _reportAsync(coordinator, repairing);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = 3, last_repair_at = $1 WHERE stream_id = $2", _t0, repairing.StreamId);
    var awaiting = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at", origin);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET answer_pending_until = $1 WHERE stream_id = $2", _t0.AddHours(5), awaiting.StreamId);
    var waiting = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at", origin);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET exhausted_at = $1 WHERE stream_id = $2", _t0.AddHours(2.5), waiting.StreamId);

    var claimed = await _claimAsync(coordinator, origin, _t0.AddHours(3));

    await Assert.That(claimed.Count).IsEqualTo(3).Because("each is still re-checked");
    await Assert.That(await _ladderAsync(conn, repairing)).IsEqualTo((3, false, false, 0))
      .Because("a row under its budget is still being repaired: its ladder is its own");
    await Assert.That(await _ladderAsync(conn, awaiting)).IsEqualTo((MAX_ATTEMPTS, true, false, 0))
      .Because("its last attempt's answer is still awaited, so it has not given up yet");
    await Assert.That(await _ladderAsync(conn, waiting)).IsEqualTo((MAX_ATTEMPTS, true, false, 0))
      .Because("it gave up half an hour ago, inside its hour's back-off");
  }

  [Test]
  public async Task ClaimLedgerRecheck_AnAnsweredRowRepairGaveUpOn_IsReArmedFromTheAnsweredLaneAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpStreamRowAsync(coordinator, conn, "unhealable_at");
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET answered_at = $1, last_reported_at = $2 WHERE stream_id = $3",
      _t0.AddMinutes(1), _t0.AddHours(3), key.StreamId);

    // Reported recently: only the answered lane claims it.
    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _t0.AddHours(3));

    await Assert.That(claimed.Select(c => c.StreamId)).IsEquivalentTo([key.StreamId]);
    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((0, false, false, 1));
  }

  // ===== the stored-digest heal of a stream archived here (#2722's rule) =====

  [Test]
  public async Task ClaimLedgerRecheck_AGivenUpRowOnAStreamArchivedHere_WhoseStoredDigestMatches_IsHealed_WindowOrNotAsync() {
    var (coordinator, metrics, conn) = await _arrangeAsync();
    var key = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at");
    await _archivedHereAsync(conn, key.StreamId);
    await _storedDigestAsync(conn, key, ORIGIN_LO, ORIGIN_HI);
    var healedBefore = _how(metrics, CLOSED, StreamIntegrityMetrics.CLOSED_HEALED);

    // Inside its back-off: the heal does not wait for a re-arm, nor for an answer.
    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _t0.AddMinutes(30));

    await Assert.That(claimed).IsEmpty().Because("a healed row has nothing left to re-check");
    await Assert.That(await _rowCountAsync(conn, key)).IsEqualTo(0L)
      .Because("this service holds exactly the events the origin's digest covers, whatever window the row carries");
    await Assert.That(_how(metrics, CLOSED, StreamIntegrityMetrics.CLOSED_HEALED) - healedBefore).IsEqualTo(1L)
      .Because("an exhausted row was still open, so its heal closes it once");
  }

  [Test]
  public async Task ClaimLedgerRecheck_AnUnhealableRowOnAStreamArchivedHere_IsHealed_WithoutClosingItAgainAsync() {
    var (coordinator, metrics, conn) = await _arrangeAsync();
    var key = await _givenUpStreamRowAsync(coordinator, conn, "unhealable_at");
    await _archivedHereAsync(conn, key.StreamId);
    await _storedDigestAsync(conn, key, ORIGIN_LO, ORIGIN_HI);
    var healedBefore = _how(metrics, CLOSED, StreamIntegrityMetrics.CLOSED_HEALED);

    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _t0.AddHours(3));

    await Assert.That(claimed).IsEmpty();
    await Assert.That(await _rowCountAsync(conn, key)).IsEqualTo(0L);
    await Assert.That(_how(metrics, CLOSED, StreamIntegrityMetrics.CLOSED_HEALED) - healedBefore).IsEqualTo(0L)
      .Because("the unhealable mark had already closed the bucket");
  }

  [Test]
  public async Task ClaimLedgerRecheck_OnlyAGivenUpRowOnAnArchivedStreamWithAnEqualStoredDigest_IsHealedAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var differs = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at", origin);
    await _archivedHereAsync(conn, differs.StreamId);
    await _storedDigestAsync(conn, differs, ORIGIN_LO, ORIGIN_HI + 1);
    var notArchived = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at", origin);
    await _storedDigestAsync(conn, notArchived, ORIGIN_LO, ORIGIN_HI);
    var repairing = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, TrackedGuid.New().Value);
    await _reportAsync(coordinator, repairing);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = 3 WHERE stream_id = $1", repairing.StreamId);
    await _archivedHereAsync(conn, repairing.StreamId);
    await _storedDigestAsync(conn, repairing, ORIGIN_LO, ORIGIN_HI);

    var claimed = await _claimAsync(coordinator, origin, _t0.AddHours(3));

    await Assert.That(claimed.Select(c => c.StreamId)).IsEquivalentTo([differs.StreamId, notArchived.StreamId, repairing.StreamId]);
    await Assert.That(await _ladderAsync(conn, differs)).IsEqualTo((0, false, false, 1))
      .Because("a stored digest that differs proves nothing: the row is re-armed instead");
    await Assert.That(await _ladderAsync(conn, notArchived)).IsEqualTo((0, false, false, 1))
      .Because("a stream this service still holds is proven by its comparison's fold, not by the stored digest");
    await Assert.That(await _ladderAsync(conn, repairing)).IsEqualTo((3, false, false, 0))
      .Because("a row still being repaired is left to its repair, whose answer applies the same heal (#2722)");
  }

  // ===== a type lane repair gave up on =====

  [Test]
  public async Task ClaimTypeLaneRecheck_AGivenUpTypeLanePastItsBackOff_IsReArmed_InTheWindowItHolds_AndGrantedAgainAsync() {
    var (coordinator, metrics, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    await _reportAsync(coordinator, lane);
    await _execAsync(conn,
      "UPDATE wh_integrity_ledger SET window_from = 1000, window_until = 2000, repair_attempts = 1, last_repair_at = $1, unhealable_at = $1 WHERE origin_service_id = $2",
      _t0, origin);
    var reopenedBefore = _how(metrics, OPENED, StreamIntegrityMetrics.OPENED_REOPENED);

    var claimed = await ((IWorkCoordinator)coordinator).IntegrityClaimTypeLaneRecheckAsync(
      [origin], _t0.AddHours(1), _rearm, _t0.AddHours(2), 10);

    await Assert.That(claimed).IsEquivalentTo([lane]).Because("the whole-history roll-up is still asked: a match heals it");
    await Assert.That(await _ladderAsync(conn, lane)).IsEqualTo((0, false, false, 1));
    await Assert.That(await _countAsync(conn,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND window_from = 1000 AND window_until = 2000", origin))
      .IsEqualTo(1L).Because("the row is asked again for the window it is short in, the one it already held (#2723 asked only for another)");
    await Assert.That(_how(metrics, OPENED, StreamIntegrityMetrics.OPENED_REOPENED) - reopenedBefore).IsEqualTo(1L);
    await Assert.That((await _grantAsync(coordinator, lane, _t0.AddHours(2)))[0]).IsTrue();
  }

  [Test]
  public async Task ClaimTypeLaneRecheck_AGivenUpTypeLaneInItsBackOff_IsReCheckedButNotReArmedAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", TYPE, Guid.Empty);
    await _reportAsync(coordinator, lane);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = $1, exhausted_at = $2 WHERE origin_service_id = $3",
      MAX_ATTEMPTS, _t0.AddMinutes(90), origin);

    var claimed = await ((IWorkCoordinator)coordinator).IntegrityClaimTypeLaneRecheckAsync(
      [origin], _t0.AddHours(1), _rearm, _t0.AddHours(2), 10);

    await Assert.That(claimed).IsEquivalentTo([lane]);
    await Assert.That(await _ladderAsync(conn, lane)).IsEqualTo((MAX_ATTEMPTS, true, false, 0))
      .Because("it gave up half an hour ago, inside its hour's back-off");
  }

  // ===== the upgrade =====

  [Test]
  public async Task Migration881_GivesEveryRowGivenUpBeforeTheFixOneFreshAttempt_OnceAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var exhausted = await _givenUpStreamRowAsync(coordinator, conn, "exhausted_at", origin);
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    await _reportAsync(coordinator, lane);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = 1, unhealable_at = $1 WHERE stream_id = $2 AND origin_service_id = $3",
      _t0, Guid.Empty, origin);
    var repairing = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, TrackedGuid.New().Value);
    await _reportAsync(coordinator, repairing);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = 3 WHERE stream_id = $1", repairing.StreamId);
    // The upgrade runs once per database; the template this database was copied from already ran it.
    await _execAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'integrity_given_up_rows_rearmed'");

    await _execAsync(conn, _migrationSql("881_"));
    var exhaustedAfter = await _ladderAsync(conn, exhausted);
    var laneAfter = await _ladderAsync(conn, lane);
    var repairingAfter = await _ladderAsync(conn, repairing);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = $1, exhausted_at = $2 WHERE stream_id = $3",
      MAX_ATTEMPTS, _t0.AddDays(1), exhausted.StreamId);
    await _execAsync(conn, _migrationSql("881_"));

    await Assert.That(exhaustedAfter).IsEqualTo((0, false, false, 1)).Because("an exhausted row is asked again once");
    await Assert.That(laneAfter).IsEqualTo((0, false, false, 1)).Because("and so is an unhealable type lane");
    await Assert.That(repairingAfter).IsEqualTo((3, false, false, 0)).Because("a row still being repaired keeps its ladder");
    await Assert.That(await _ladderAsync(conn, exhausted)).IsEqualTo((MAX_ATTEMPTS, true, false, 1))
      .Because("running the migration again re-arms nothing: the fresh attempt is given once");
  }

  // ===== helpers =====

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, StreamIntegrityMetrics Metrics, NpgsqlConnection Conn)>
      _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    var metrics = new StreamIntegrityMetrics(whizbangMetrics);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, metrics));
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    return (coordinator, metrics, conn);
  }

  [After(Test)]
  public async Task DisposeAsync() {
    foreach (var conn in _connections) {
      await conn.DisposeAsync();
    }
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  /// <summary>A per-stream deficit reported at t0 over a window, that spent its budget at t0 and carries the named mark
  /// (none: at the budget only).</summary>
  private static async Task<IntegrityRepairLedger.DivergenceKey> _givenUpStreamRowAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, NpgsqlConnection conn, string? mark, Guid? origin = null) {
    var key = new IntegrityRepairLedger.DivergenceKey(origin ?? TrackedGuid.New().Value, null, TYPE, TrackedGuid.New().Value);
    await _reportAsync(coordinator, key);
    await _execAsync(conn,
      // #2861: a window one comparison stamped carries that comparison's digest of it (933), which the stored-digest heal
      // compares; a row whose window joins several comparisons has none and is not healed by it (942).
      $"UPDATE wh_integrity_ledger SET window_from = 100, window_until = 200, window_lo = {ORIGIN_LO}, window_hi = {ORIGIN_HI}, repair_attempts = $1, last_repair_at = $2 WHERE stream_id = $3",
      MAX_ATTEMPTS, _t0, key.StreamId);
    if (mark is not null) {
      await _execAsync(conn, $"UPDATE wh_integrity_ledger SET {mark} = $1 WHERE stream_id = $2", _t0, key.StreamId);
    }
    return key;
  }

  private static async Task _reportAsync(EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, ORIGIN_LO, ORIGIN_HI, 0, 0, IsDeficit: true, DeficitEvents: 1)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  // The re-check threshold is the claim's own instant: every row reported before it is stale.
  private static Task<IReadOnlyList<IntegrityRepairDrainItem>> _claimAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, Guid origin, DateTimeOffset now) =>
    coordinator.IntegrityClaimLedgerRecheckAsync([origin], now, now, 50, _rearm);

  private static async Task<IReadOnlyList<bool>> _grantAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, DateTimeOffset now) =>
    await coordinator.IntegrityTryBeginRepairBatchAsync(key.OriginServiceId, [key], now, TimeSpan.FromSeconds(60), MAX_ATTEMPTS, 1)
      ?? throw new InvalidOperationException("the repair batch failed");

  private static Task _archivedHereAsync(NpgsqlConnection conn, Guid stream) =>
    _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES ($1, 'TestAggregate', $2, $2, 1, 'Archived')
      """, stream, _t0);

  private static Task _storedDigestAsync(NpgsqlConnection conn, IntegrityRepairLedger.DivergenceKey key, long lo, long hi) =>
    _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      VALUES ($1, '', $2, $3, $4, $5, 1)
      """, key.OriginServiceId, key.EventType, key.StreamId, lo, hi);

  /// <summary>The row's ladder: attempts, whether it is marked exhausted, whether unhealable, and its re-arms so far.</summary>
  private static async Task<(int Attempts, bool Exhausted, bool Unhealable, int Rearms)> _ladderAsync(
      NpgsqlConnection conn, IntegrityRepairLedger.DivergenceKey key) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT repair_attempts, exhausted_at IS NOT NULL, unhealable_at IS NOT NULL, given_up_rearms
      FROM wh_integrity_ledger
      WHERE origin_service_id = $1 AND tenant_scope = $2 AND event_type = $3 AND stream_id = $4
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.OriginServiceId });
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.TenantScope ?? string.Empty });
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.EventType });
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.StreamId });
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException("the ledger row is gone");
    }
    return (reader.GetInt32(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetInt32(3));
  }

  private static Task<long> _rowCountAsync(NpgsqlConnection conn, IntegrityRepairLedger.DivergenceKey key) =>
    _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND stream_id = $2",
      key.OriginServiceId, key.StreamId);

  private static string _migrationSql(string prefix) =>
    new PostgresMigrationProvider().GetMigrations().Single(m => m.Name.StartsWith(prefix, StringComparison.Ordinal)).Sql;

  private static long _how(StreamIntegrityMetrics metrics, string instrument, string how) {
    long total = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (i, l) => {
        if (i.Meter == metrics.LedgerBucketsOpened.Meter && i.Name == instrument) {
          l.EnableMeasurementEvents(i);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "how" && Equals(tag.Value, how)) {
          total += value;
        }
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return total;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
