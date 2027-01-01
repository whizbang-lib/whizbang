// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2965: only the idle re-check's claim judges a ledger row repair gave up on: it heals one on a stream archived here by
/// its stored digest, and re-arms one whose back-off has passed. The claim took an unanswered row only once its last
/// report was older than the re-check threshold (LedgerRecheckAfterMinutes, 120), and the hourly audit re-reports a
/// divergence it still sees every 60 to 80 minutes (its interval plus the report cooldown). So a given-up row the audit
/// keeps seeing was never claimed: never healed although the proof held, never re-armed, and its window pinned the seal.
/// The claim now takes a given-up row whose last re-check is older than the threshold, or whose re-arm is due, whatever
/// its last report says; a row still being repaired keeps the report-age rule.
/// </summary>
/// <remarks>The rows are shaped as the census found them: exhausted, re-armed once, re-reported about every 80 minutes
/// (last 49 minutes before the claim), and last re-checked hours earlier.</remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1170_AGivenUpRowIsRecheckedWhateverItsLastReport.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-given-up-row-is-rechecked-whatever-its-last-report</docs>
[Category("Integration")]
[Category("Shard5")]
public partial class IntegrityGivenUpReReportedRecheckSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.TypeA";
  private const string CLOSED = "whizbang.stream_integrity.ledger_buckets_closed";
  private const int MAX_ATTEMPTS = 8;
  private const long ORIGIN_LO = 11;
  private const long ORIGIN_HI = 21;
  private static readonly TimeSpan _threshold = TimeSpan.FromMinutes(120);
  private static readonly TimeSpan _answerWait = TimeSpan.FromMinutes(10);
  private static readonly IntegrityGivenUpRearm _rearm = new(MAX_ATTEMPTS, TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(1440));
  // The census reading's instants (UTC): the claim at 23:40, the row last re-checked at 19:11:59, exhausted again at
  // 21:26:21 after its first re-arm, and re-reported at 21:32:08 and 22:53:27.
  private static readonly DateTimeOffset _now = new(2026, 12, 8, 23, 40, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _firstSeen = new(2026, 12, 8, 9, 2, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _rechecked = new(2026, 12, 8, 19, 11, 59, TimeSpan.Zero);
  private static readonly DateTimeOffset _exhausted = new(2026, 12, 8, 21, 26, 21, TimeSpan.Zero);
  private static readonly DateTimeOffset _reReported = new(2026, 12, 8, 22, 53, 27, TimeSpan.Zero);
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task Claim_AGivenUpRowOnAStreamArchivedHere_TheAuditKeepsReReporting_IsHealedByItsStoredDigestAsync() {
    var (coordinator, metrics, conn) = await _arrangeAsync();
    var key = await _givenUpReReportedRowAsync(coordinator, conn);
    await _archivedHereAsync(conn, key.StreamId);
    await _storedDigestAsync(conn, key, ORIGIN_LO, ORIGIN_HI);
    var healedBefore = _how(metrics, CLOSED, StreamIntegrityMetrics.CLOSED_HEALED);

    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _now);

    await Assert.That(claimed).IsEmpty().Because("a healed row has nothing left to re-check");
    await Assert.That(await _rowCountAsync(conn, key)).IsEqualTo(0L)
      .Because("the stored-digest proof holds, and only the re-check's claim applies it; a report 47 minutes old must not hide the row from it");
    await Assert.That(_how(metrics, CLOSED, StreamIntegrityMetrics.CLOSED_HEALED) - healedBefore).IsEqualTo(1L);
  }

  [Test]
  public async Task Claim_AGivenUpRowTheAuditKeepsReReporting_IsReArmedOnceItsBackOffPassesAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpReReportedRowAsync(coordinator, conn);

    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _now);

    await Assert.That(claimed.Select(c => c.StreamId)).IsEquivalentTo([key.StreamId])
      .Because("the re-armed row is re-checked as well: its answer heals it if the gap has closed");
    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((0, false, false, 2))
      .Because("exhausted at 21:26 after one re-arm, its two hours' back-off passed at 23:26: a fresh ladder");
  }

  [Test]
  public async Task Claim_AGivenUpRowReCheckedWithinTheThreshold_InItsBackOff_WaitsAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpReReportedRowAsync(coordinator, conn);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET exhausted_at = $1, rechecked_at = $2 WHERE stream_id = $3",
      _now.AddMinutes(-30), _now.AddMinutes(-20), key.StreamId);

    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _now);

    await Assert.That(claimed).IsEmpty()
      .Because("re-checked 20 minutes ago and inside its back-off: a given-up row is still re-checked at most once per threshold");
    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((MAX_ATTEMPTS, true, false, 1));
  }

  [Test]
  public async Task Claim_AGivenUpRowReCheckedWithinTheThreshold_WhoseReArmIsDue_IsReArmedAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpReReportedRowAsync(coordinator, conn);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET rechecked_at = $1 WHERE stream_id = $2", _now.AddMinutes(-20), key.StreamId);

    _ = await _claimAsync(coordinator, key.OriginServiceId, _now);

    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((0, false, false, 2))
      .Because("its back-off has passed: the re-arm does not wait for the next re-check threshold");
  }

  [Test]
  public async Task Claim_ARowStillBeingRepaired_TheAuditKeepsReReporting_IsLeftToItsRepairAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpReReportedRowAsync(coordinator, conn);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = 3, exhausted_at = NULL WHERE stream_id = $1", key.StreamId);

    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _now);

    await Assert.That(claimed).IsEmpty()
      .Because("a row under its budget is the drain's, and the audit still sees it: the report-age rule stands for it");
    await Assert.That(await _ladderAsync(conn, key)).IsEqualTo((3, false, false, 1));
  }

  [Test]
  public async Task Claim_AGivenUpRowAlsoAnswered_IsClaimedOnceAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var key = await _givenUpReReportedRowAsync(coordinator, conn);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET answered_at = $1 WHERE stream_id = $2", _now.AddMinutes(-5), key.StreamId);

    var claimed = await _claimAsync(coordinator, key.OriginServiceId, _now);

    await Assert.That(claimed.Select(c => c.StreamId)).IsEquivalentTo([key.StreamId])
      .Because("the answered lane takes it, and the given-up lane leaves out what the answered lane takes");
  }

  [Test]
  public async Task Claim_TheGivenUpLane_ReadsOnlyGivenUpRows_OnAWideLedgerAsync() {
    // The given-up lane is read on every pass; on a wide ledger of rows still being repaired it must reach the given-up
    // rows through its partial index, not by reading every row of the origin.
    var (_, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_integrity_ledger
        (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
         first_seen_at, last_reported_at, last_touched, is_deficit, repair_attempts)
      SELECT $1, '', 'Contracts.Wide', gen_random_uuid(), 11, 21, 0, 0, $2, $2, $2, true, 2
      FROM generate_series(1, 20000)
      """, origin, _firstSeen);
    await _execAsync(conn, """
      INSERT INTO wh_integrity_ledger
        (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
         first_seen_at, last_reported_at, last_touched, is_deficit, repair_attempts, exhausted_at, rechecked_at)
      SELECT $1, '', 'Contracts.Wide', gen_random_uuid(), 11, 21, 0, 0, $2, $3, $3, true, 8, $4, $5
      FROM generate_series(1, 6)
      """, origin, _firstSeen, _reReported, _exhausted, _rechecked);
    await _execAsync(conn, "ANALYZE wh_integrity_ledger");

    var (plan, rowsRead) = await _givenUpLanePlanAsync(conn, origin);

    await Assert.That(plan).Contains("idx_integrity_ledger_given_up")
      .Because($"the lane is found through its index over given-up rows (plan: {plan})");
    await Assert.That(rowsRead).IsLessThanOrEqualTo(6L)
      .Because($"it visits the six given-up rows, never the 20,000 still being repaired (plan: {plan})");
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

  /// <summary>
  /// A per-stream deficit first seen in the morning, exhausted at 21:26:21 after one re-arm, last re-checked at 19:11:59,
  /// and re-reported by the audit at 22:53:27: the census's shape.
  /// </summary>
  private static async Task<IntegrityRepairLedger.DivergenceKey> _givenUpReReportedRowAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, NpgsqlConnection conn) {
    var key = new IntegrityRepairLedger.DivergenceKey(TrackedGuid.New().Value, null, TYPE, TrackedGuid.New().Value);
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, ORIGIN_LO, ORIGIN_HI, 0, 0, IsDeficit: true, DeficitEvents: 1)],
      _firstSeen, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");
    await _execAsync(conn, $"""
      UPDATE wh_integrity_ledger
      SET window_from = 100, window_until = 200, window_lo = {ORIGIN_LO}, window_hi = {ORIGIN_HI},
          repair_attempts = $1, last_repair_at = $2, exhausted_at = $2, given_up_rearms = 1,
          rechecked_at = $3, last_reported_at = $4
      WHERE stream_id = $5
      """, MAX_ATTEMPTS, _exhausted, _rechecked, _reReported, key.StreamId);
    return key;
  }

  // As the re-check worker calls it: the threshold and the answer wait measured back from the tick.
  private static Task<IReadOnlyList<IntegrityRepairDrainItem>> _claimAsync(
      IWorkCoordinator coordinator, Guid origin, DateTimeOffset now) =>
    coordinator.IntegrityClaimLedgerRecheckAsync([origin], now - _threshold, now - _answerWait, now, 50, _rearm);

  private static Task _archivedHereAsync(NpgsqlConnection conn, Guid stream) =>
    _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES ($1, 'TestAggregate', $2, $2, 1, 'Archived')
      """, stream, _firstSeen);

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
      WHERE origin_service_id = $1 AND stream_id = $2
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.OriginServiceId });
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.StreamId });
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException("the ledger row is gone");
    }
    return (reader.GetInt32(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetInt32(3));
  }

  private static async Task<long> _rowCountAsync(NpgsqlConnection conn, IntegrityRepairLedger.DivergenceKey key) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND stream_id = $2";
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.OriginServiceId });
    cmd.Parameters.Add(new NpgsqlParameter { Value = key.StreamId });
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// The given-up lane's query as the claim function runs it, planned and run on its own: the plan, and the rows its scan
  /// node read (EXPLAIN ANALYZE's actual rows of the node that reads the ledger).
  /// </summary>
  private static async Task<(string Plan, long RowsRead)> _givenUpLanePlanAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      EXPLAIN (ANALYZE, FORMAT TEXT) SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM wh_integrity_ledger l
      WHERE l.origin_service_id = ANY($1)
        AND l.stream_id <> '00000000-0000-0000-0000-000000000000'::uuid
        AND (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL)
        AND (l.rechecked_at IS NULL OR l.rechecked_at < $2
             OR _wh_integrity_rearm_due(
                  l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until, l.first_seen_at,
                  l.given_up_rearms, $3, $4, $5, $6))
      ORDER BY l.rechecked_at ASC NULLS FIRST, l.first_seen_at ASC
      LIMIT 100
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = new[] { origin }, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    cmd.Parameters.Add(new NpgsqlParameter { Value = _now - _threshold, NpgsqlDbType = NpgsqlDbType.TimestampTz });
    cmd.Parameters.Add(new NpgsqlParameter { Value = MAX_ATTEMPTS, NpgsqlDbType = NpgsqlDbType.Integer });
    cmd.Parameters.Add(new NpgsqlParameter { Value = _rearm.FirstWait, NpgsqlDbType = NpgsqlDbType.Interval });
    cmd.Parameters.Add(new NpgsqlParameter { Value = _rearm.MaxWait, NpgsqlDbType = NpgsqlDbType.Interval });
    cmd.Parameters.Add(new NpgsqlParameter { Value = _now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
    var lines = new List<string>();
    await using (var reader = await cmd.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }
    // The node that reads the ledger is the one naming wh_integrity_ledger; its "actual ... rows=N" counts what it read.
    var scan = lines.First(l => l.Contains("on wh_integrity_ledger", StringComparison.Ordinal));
    var match = _actualRows().Match(scan);
    var removed = lines.SkipWhile(l => l != scan).Skip(1).TakeWhile(l => l.StartsWith("   ", StringComparison.Ordinal))
      .Select(l => _removedRows().Match(l))
      .Where(m => m.Success).Sum(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    return (string.Join(" | ", lines), long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + removed);
  }

  [System.Text.RegularExpressions.GeneratedRegex(@"actual time=[^ ]+ rows=(\d+)")]
  private static partial System.Text.RegularExpressions.Regex _actualRows();

  [System.Text.RegularExpressions.GeneratedRegex(@"Rows Removed by Filter: (\d+)")]
  private static partial System.Text.RegularExpressions.Regex _removedRows();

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

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
