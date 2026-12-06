// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2861, against the real ledger: a ledger row is one per (origin, tenant, type, stream), and a windowed audit compares
/// one window at a time, so the same bucket can diverge in several windows. Each later window used to overwrite the row's
/// window, so the gap in an earlier window was forgotten: a redelivery of the later window's stored slice read as "repair
/// can change nothing" and marked the bucket unhealable, and a re-check that proved the later slice removed the row while
/// the earlier gap was still open. A row's window now covers every window it diverged in, and a mark or a heal needs proof
/// over all of it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/933_ALedgerRowCoversEveryWindowItDivergedIn.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
[Category("Integration")]
[Category("Shard5")]
public partial class IntegrityLedgerWindowUnionSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.RowsAddedEvent, Upstream.Contracts";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(30);
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  // ===== the window =====

  [Test]
  [Arguments(100L, 200L, 500L, 600L)]
  [Arguments(500L, 600L, 100L, 200L)]
  public async Task Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync(
      long firstFrom, long firstUntil, long secondFrom, long secondUntil) {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, key);

    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], firstFrom, firstUntil);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], secondFrom, secondUntil);

    await Assert.That(await _windowAsync(conn, origin, key.StreamId)).IsEqualTo((100L, 600L))
      .Because("the gap in the first window is still open; the second window is another gap of the same bucket");
  }

  // ===== the mark =====

  [Test]
  public async Task RecordBundleAnswer_ARedeliveryOfOneWindowsStoredSlice_DoesNotMarkABucketThatDivergedInTwoAsync() {
    // The bucket is short in [101, 201) and in [501, 601). The redelivery for the second window carries an event this
    // service already holds, so it stores nothing; the first window's gap is untouched by it.
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stored, stream) = await _storeEventAsync(conn, origin, 550);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 101, 201);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 501, 601);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [stored], [550], new RedeliveryAnswerWindow(500, 600), _t0.AddMinutes(5));

    await Assert.That(answer!.AllPresent).IsTrue().Because("precondition: the bundle stored nothing");
    await Assert.That(answer.MarkedUnchanged).IsEmpty()
      .Because("the answer covered [501, 601) and the bucket is also short in [101, 201)");
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT unhealable_at IS NULL FROM wh_integrity_ledger WHERE stream_id = $1", stream)).IsTrue();
  }

  // ===== the re-check =====

  [Test]
  public async Task ProveRecheckWindow_ASliceCoveringOneWindow_KeepsARowThatDivergedInTwoAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, key);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 100, 200);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 500, 600);

    var outcome = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 500,
      Through = 600,
      Matched = [key],
      UnnamedTypes = [],
      PresentStreams = [key.StreamId],
    });

    await Assert.That(outcome!.HealAges).IsEmpty().Because("the slice proved [500, 600) and the gap in [100, 200) is open");
    await Assert.That(await _windowAsync(conn, origin, key.StreamId)).IsEqualTo((100L, 600L));
  }

  [Test]
  public async Task ProveRecheckWindow_AWindowWidenedWhileTheProofWaitsOnTheRow_KeepsTheRowAsync() {
    // The proof read the row over [500, 600) and found it covered. Before it could remove the row, a comparison of
    // another window recorded a gap of the same bucket in [100, 200) and held the row. The proof must judge the row as it
    // is when it gets it, not as it read it.
    var (_, conn, origin, type) = await _arrangeAsync();
    var coordinator = _coordinator();
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, key);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 500, 600);

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _execAsync(holder, hold, """
      SELECT wh_integrity_stamp_repair_windows($1, ARRAY['']::text[], ARRAY[$2]::text[], ARRAY[$3]::uuid[], 100, 200)
      """, origin, type, key.StreamId);
    await using var prover = await _openAsync();
    var running = _scalarAsync<long>(prover, """
      SELECT count(*) FILTER (WHERE healed) FROM wh_integrity_prove_recheck_window(
        $1, 500, 600, ARRAY['']::text[], ARRAY[$2]::text[], ARRAY[$3]::uuid[], ARRAY[]::text[], NULL, NULL,
        ARRAY[$3]::uuid[], NULL)
      """, origin, type, key.StreamId);
    await _waitUntilWaitingOnALockAsync(prover.ProcessID, running);
    await hold.CommitAsync();
    var healed = await running;

    await Assert.That(healed).IsEqualTo(0L);
    await Assert.That(await _windowAsync(conn, origin, key.StreamId)).IsEqualTo((100L, 600L))
      .Because("the row now carries a gap the slice did not prove");
  }

  // ===== helpers =====

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, NpgsqlConnection Conn, Guid Origin,
      string Type)> _arrangeAsync() {
    var coordinator = _coordinator();
    var conn = await _openAsync();
    var type = await _scalarAsync<string>(conn, "SELECT normalize_event_type($1)", MESSAGE_TYPE);
    return (coordinator, conn, TrackedGuid.New().Value, type);
  }

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    return conn;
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

  private static async Task _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key,
      long originLo = 11, long originHi = 21) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, originLo, originHi, 0, 0, IsDeficit: true, DeficitEvents: 1)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  // One event of the type on its own stream, stored under this origin with its sequence.
  private static async Task<(Guid EventId, Guid Stream)> _storeEventAsync(NpgsqlConnection conn, Guid origin, long originSequence) {
    var eventId = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _execAsync(conn, null, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), 1, nextval('wh_commit_seq'), 0, NOW(), $4, $5)
      """, eventId, stream, MESSAGE_TYPE, origin, originSequence);
    return (eventId, stream);
  }

  private static async Task<(long From, long Until)> _windowAsync(NpgsqlConnection conn, Guid origin, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT window_from, window_until FROM wh_integrity_ledger WHERE origin_service_id = $1 AND stream_id = $2";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException("the row is gone");
    }
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  /// <summary>
  /// The signal the statement cannot give itself: the server's own report that its session is waiting on a lock.
  /// Bounded; a statement that finishes without ever waiting breaks the test's premise.
  /// </summary>
  private async Task _waitUntilWaitingOnALockAsync(int pid, Task running) {
    var watch = await _openAsync();
    await using var cmd = watch.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE pid = $1 AND wait_event_type = 'Lock'";
    cmd.Parameters.Add(new NpgsqlParameter { Value = pid });
    using var deadline = new CancellationTokenSource(_signalDeadline);
    while (!deadline.IsCancellationRequested) {
      if (running.IsCompleted) {
        await running;
        throw new InvalidOperationException("The statement finished without waiting on the held row; the test's premise is broken.");
      }
      if (Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0) {
        return;
      }
    }
    throw new TimeoutException($"The statement's session never waited on a lock within {_signalDeadline}.");
  }

  private static async Task _execAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
