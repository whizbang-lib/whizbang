// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Concurrent outbox drains over overlapping streams never deadlock (#936, migration 172).
/// </summary>
/// <remarks>
/// <para>
/// With stream runs (171) an instance's claim and its drain's continuation both wrote the same
/// <c>wh_active_streams</c> rows, each as one multi-row UPDATE whose lock order was whatever the join
/// produced: the claim in the order it leased rows, the continuation in the order it was asked. The
/// two orders differ as soon as two streams are involved, and the server log of the reproduction
/// below showed exactly that pair: <c>claim_orphaned_outbox</c> (inside <c>claim_work</c>) updating
/// one ledger row while <c>wh_continue_outbox_streams</c> updated another, each waiting on the other.
/// </para>
/// <para>
/// The rule 172 enforces: tables in the order <c>wh_outbox</c> then <c>wh_active_streams</c>, outbox
/// rows in <c>(stream_id, created_at, message_id)</c> order and ledger rows in <c>stream_id</c> order,
/// and a statement that has no need to wait (the continuation) skips a locked row. Skipping is not a
/// promise never to wait (PostgreSQL 17 can still wait in a narrow race, #2845), so a skipping
/// statement takes its rows in the same order, in one pass (1340, <c>OnePass</c> below). The first tests pin each
/// statement's order deterministically: another session holds the FIRST row in that order, the
/// statement is started, and once the server reports it waiting on a lock the test reads which of
/// the other rows it already holds. Taken in order, it holds none of them. The last test runs every
/// statement together, released in lockstep, over the same streams for many rounds.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/172_OutboxLockOrder.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1340_OutboxClaimsAndContinuationsLockInOnePass.sql</code-under-test>
[Category("Shard2")]
public partial class OutboxStreamRunDeadlockSqlTests : EFCoreTestBase {

  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(30);

  private const string OUTBOX = "wh_outbox";
  private const string LEDGER = "wh_active_streams";

  // --- the continuation skips a held ledger row ----------------------------------------------------

  [Test]
  public async Task ContinueOutboxStreams_WhileAnotherSessionHoldsTheStreamLedger_NeverWaitsAsync() {
    // The continuation's ledger write only moves last_activity_at, which the session holding the row
    // (the claim refreshing it, the lease renewal) is writing anyway. It skips a locked row rather
    // than waiting for it. (Skipping is not a promise never to wait: PostgreSQL 17 can still wait in a
    // narrow race, #2845, which is why the continuation also takes its rows in the one order, in one
    // pass; see OnePass.) lock_timeout turns "waited" into an error; the ledger rows stay locked for the whole call, so
    // the outcome does not depend on timing.
    var instance = Guid.CreateVersion7();
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid() };
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var cursors = new Dictionary<Guid, Guid>();
    var next = new List<Guid>();
    foreach (var stream in streams) {
      await _ledgerAsync(setup, stream, instance);
      var ids = await _rowsAsync(setup, stream, 3, leasedTo: instance, leasedCount: 1);
      cursors[stream] = ids[0];
      next.AddRange(ids.Skip(1));
    }

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await using (var lockLedger = holder.CreateCommand()) {
      lockLedger.Transaction = hold;
      lockLedger.CommandText = "SELECT stream_id FROM wh_active_streams WHERE stream_id = ANY(@streams) FOR UPDATE";
      lockLedger.Parameters.AddWithValue(nameof(streams), streams);
      await lockLedger.ExecuteNonQueryAsync();
    }

    await using var drain = await _openAsync();
    await using (var timeout = drain.CreateCommand()) {
      timeout.CommandText = "SET lock_timeout = '250ms'";
      await timeout.ExecuteNonQueryAsync();
    }
    var continued = await _continueAsync(drain, instance, cursors);

    await Assert.That(continued.Order()).IsEquivalentTo(next.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("both streams continue from their cursors while their ledger rows are locked elsewhere");
    await hold.RollbackAsync();
  }

  // --- every waiting statement takes its rows in the one order -------------------------------------

  [Test]
  public async Task ClaimOrphanedOutbox_RefreshesTheStreamLedgerInStreamOrderAsync() {
    // Three streams this instance owns, each with a claimable row. Their arrival order is the reverse
    // of their stream order, and so is the ledger's physical order, so a refresh that follows either
    // one reaches the highest stream first. The first stream in stream order is held elsewhere.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(3);
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    foreach (var stream in streams.Reverse()) {
      await _ledgerAsync(setup, stream, instance);
      _ = await _rowsAsync(setup, stream, 1, leasedTo: null, leasedCount: 0);
    }

    var free = await _whileBlockedOnTheFirstAsync(LEDGER, "stream_id", streams, async claim => {
      await using var cmd = claim.CreateCommand();
      cmd.CommandText = @"SELECT count(*) FROM claim_orphaned_outbox(
        @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 100, 1, 25)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(streams.Skip(1))
      .Because("waiting on the first ledger row in stream order, the claim must hold none of the later ones");
  }

  [Test]
  public async Task ClaimOrphanedOutbox_RefreshedAndPinnedStreams_TakesTheirLedgerRowsInOneStreamOrderAsync() {
    // #1238. The claim writes two kinds of ledger row: streams it already owns (refreshed) and streams it
    // takes over (pinned). Each kind was locked in stream order, but the refreshes first and the pins
    // after, so the claim's ledger order as a whole was not stream order. Two claims that each refresh a
    // stream the other pins then wait on each other. A claim pins a peer's stream when it sees no live
    // peer: neither instance here is registered, so the peer's live stream lease does not protect it.
    // The middle stream is this instance's own; the first and the last are the peer's.
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    var streams = _ascending(3);
    await using var setup = await _openAsync();
    Guid[] ledgerOwners = [peer, instance, peer];
    foreach (var (stream, owner) in streams.Zip(ledgerOwners)) {
      await _ledgerAsync(setup, stream, owner);
      _ = await _rowsAsync(setup, stream, 1, leasedTo: null, leasedCount: 0);
    }

    var free = await _whileBlockedOnTheFirstAsync(LEDGER, "stream_id", streams, async claim => {
      await using var cmd = claim.CreateCommand();
      cmd.CommandText = @"SELECT count(*) FROM claim_orphaned_outbox(
        @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 100, 1, 25)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(streams.Skip(1))
      .Because("waiting on the first ledger row in stream order, the claim must hold none of the later ones, refreshed or pinned");
    await using var owners = setup.CreateCommand();
    owners.CommandText = "SELECT count(*) FROM wh_active_streams WHERE stream_id = ANY(@streams) AND assigned_instance_id = @inst";
    owners.Parameters.AddWithValue(nameof(streams), streams);
    owners.Parameters.AddWithValue("inst", instance);
    await Assert.That(Convert.ToInt64(await owners.ExecuteScalarAsync(), CultureInfo.InvariantCulture)).IsEqualTo(3)
      .Because("released, the claim refreshes its own stream and takes over the unregistered peer's two, as before");
  }

  [Test]
  public async Task CompleteOutboxPublished_DeletesItsRowsInStreamOrderAsync() {
    var instance = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var rows = await _rowsInReverseKeyOrderAsync(setup, instance);

    var free = await _whileBlockedOnTheFirstAsync(OUTBOX, "message_id", [.. rows], async flush => {
      await using var cmd = flush.CreateCommand();
      cmd.CommandText = "SELECT complete_outbox_published(@ids)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(rows.Skip(1))
      .Because("waiting on the first row in (stream_id, created_at, message_id) order, it must hold none of the later ones");
    await Assert.That(await _countAsync(setup, rows)).IsEqualTo(0)
      .Because("released, the completion deletes every row it was given");
  }

  [Test]
  public async Task CompleteOutboxPublished_InDebugMode_UpdatesItsRowsInStreamOrderAsync() {
    var instance = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var rows = await _rowsInReverseKeyOrderAsync(setup, instance);

    var free = await _whileBlockedOnTheFirstAsync(OUTBOX, "message_id", [.. rows], async flush => {
      await using var cmd = flush.CreateCommand();
      cmd.CommandText = "SELECT complete_outbox_published(@ids, TRUE)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(rows.Skip(1));
    await Assert.That(await _countAsync(setup, rows, "published_at IS NOT NULL")).IsEqualTo(3)
      .Because("debug mode retains every row, stamped published");
  }

  [Test]
  public async Task ProcessOutboxFailures_TakesItsRowsInStreamOrderAsync() {
    // The failures arrive in the reverse of stream order, as a flush that collected them from several
    // drains may deliver them.
    var instance = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var rows = await _rowsInReverseKeyOrderAsync(setup, instance);

    var free = await _whileBlockedOnTheFirstAsync(OUTBOX, "message_id", [.. rows], async flush => {
      await using var cmd = flush.CreateCommand();
      cmd.CommandText = "SELECT process_outbox_failures(@f::jsonb, NOW())";
      cmd.Parameters.AddWithValue("f", _failuresJson(rows.AsEnumerable().Reverse()));
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(rows.Skip(1));
    await Assert.That(await _countAsync(setup, rows, "instance_id IS NULL AND scheduled_for > NOW()")).IsEqualTo(3)
      .Because("released, every failure is recorded and deferred for its retry");
  }

  [Test]
  public async Task ProcessOutboxFailures_TakesTheRunItReleasesInStreamOrderAsync() {
    // A failed row releases the rest of its run: the later rows of its stream its holder still leases (171). Those were
    // updated by one multi-row statement in whatever order its plan read them, so on a heap whose order is not the
    // stream's (rows moved by their updates, or written out of order) the release held a later row of the run while it
    // waited on an earlier one, and a completion of the same rows, which locks them in stream order, closed the cycle:
    // the deadlock the concurrent rounds below found once in 600 rounds. The run is written to the heap in reverse.
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var ids = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).Order().ToList();
    var failed = ids[0];
    List<Guid> run = [.. ids.Skip(1)];
    await _insertRowAtAsync(setup, failed, stream, instance, secondsAfterStart: 0);
    for (var i = run.Count - 1; i >= 0; i--) {
      await _insertRowAtAsync(setup, run[i], stream, instance, secondsAfterStart: i + 1);
    }

    var free = await _whileBlockedOnTheFirstAsync(OUTBOX, "message_id", [.. run], async flush => {
      await using var cmd = flush.CreateCommand();
      // The plan a busy table can get: no index scan, so a multi-row statement reads the stream's rows in heap order.
      // The lock order must not depend on which plan the planner picks.
      cmd.CommandText = "SET enable_indexscan = off; SELECT process_outbox_failures(@f::jsonb, NOW())";
      cmd.Parameters.AddWithValue("f", _failuresJson([failed]));
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(run.Skip(1))
      .Because("waiting on the first row of the run it releases, it must hold none of the later ones, whatever the plan");
    await Assert.That(await _countAsync(setup, run, "instance_id IS NULL")).IsEqualTo(3)
      .Because("released, the failure releases the whole run behind the failed row");
  }

  [Test]
  public async Task RenewLeases_ForTheOutbox_TakesItsRowsInStreamOrderAsync() {
    var instance = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var rows = await _rowsInReverseKeyOrderAsync(setup, instance);

    var free = await _whileBlockedOnTheFirstAsync(OUTBOX, "message_id", [.. rows], async renew => {
      await using var cmd = renew.CreateCommand();
      cmd.CommandText = "SELECT renew_leases('outbox', @ids, 3000)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(rows.Skip(1));
    await Assert.That(await _countAsync(setup, rows, "lease_expiry > NOW() + INTERVAL '10 minutes'")).IsEqualTo(3);
  }

  [Test]
  public async Task RenewLeases_ForTheOutbox_RenewsTheStreamLedgerInStreamOrderAsync() {
    // The outbox rows are free; the first ledger row in stream order is held elsewhere.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(3);
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var ids = new List<Guid>();
    foreach (var stream in streams.Reverse()) {
      await _ledgerAsync(setup, stream, instance);
      ids.AddRange(await _rowsAsync(setup, stream, 1, leasedTo: instance, leasedCount: 1));
    }

    var free = await _whileBlockedOnTheFirstAsync(LEDGER, "stream_id", streams, async renew => {
      await using var cmd = renew.CreateCommand();
      cmd.CommandText = "SELECT renew_leases('outbox', @ids, 3000)";
      cmd.Parameters.AddWithValue("ids", ids.ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(free).IsEquivalentTo(streams.Skip(1));
  }

  // --- flush_completions takes every outbox row it writes in one pass (#1785) ----------------------

  [Test]
  public async Task FlushCompletions_FailingARowAnotherTransactionCompletesFirst_NeverDeadlocksAsync() {
    // R0 sorts before R1. Another transaction completes R0 and then R1, in the canonical order. The flush
    // completes R1 and fails R0. Taken as two passes (complete, then fail) the flush holds R1 while it
    // waits on R0, and the other transaction then waits on R1: a cycle. Taken in one pass, the flush
    // waits on R0 before it holds anything, so the other transaction finishes and the flush follows.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(2);
    var r0 = Guid.CreateVersion7();
    var r1 = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _insertRowAsync(setup, r0, streams[0], instance);
    await _insertRowAsync(setup, r1, streams[1], instance);

    var deadlock = await _flushWhileAnotherTransactionCompletesAsync(
      firstCompleted: r0, thenCompleted: r1, flushCompletes: [r1], flushFails: [r0]);

    await Assert.That(deadlock).IsNull()
      .Because("flush_completions must lock its completed and failed outbox rows in one ordered pass");
    await Assert.That(await _countAsync(setup, [r0, r1])).IsEqualTo(0)
      .Because("the other transaction completed both rows; the flush found them gone and wrote nothing");
  }

  [Test]
  public async Task FlushCompletions_ReleasingARunAnotherTransactionCompletesFirst_NeverDeadlocksAsync() {
    // The failed row F heads a run: T, the next row of its stream, is leased to the same holder, and
    // process_outbox_failures releases it behind F. T sorts before R1. Another transaction completes T and
    // then R1. A pass over only the flush's own ids (F, R1) holds R1 while the release waits on T; the
    // run's rows have to be in the one pass too.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(2);
    var f = Guid.CreateVersion7();
    var t = Guid.CreateVersion7();
    var r1 = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _insertRowAsync(setup, f, streams[0], instance);
    await _insertRowAsync(setup, t, streams[0], instance);
    await _insertRowAsync(setup, r1, streams[1], instance);

    var deadlock = await _flushWhileAnotherTransactionCompletesAsync(
      firstCompleted: t, thenCompleted: r1, flushCompletes: [r1], flushFails: [f]);

    await Assert.That(deadlock).IsNull()
      .Because("flush_completions must lock the runs its failures release in the same ordered pass");
    await Assert.That(await _countAsync(setup, [f], "instance_id IS NULL AND (status & 32768) <> 0")).IsEqualTo(1)
      .Because("the flush still records the failure once the other transaction is done");
    await Assert.That(await _countAsync(setup, [t, r1])).IsEqualTo(0);
  }

  // --- process_outbox_failures takes every outbox row it writes in one pass (#2830) ----------------

  [Test]
  public async Task ProcessOutboxFailures_TwoFailuresOfAStream_WhileAnotherTransactionCompletesTheSecondAndTheRun_NeverDeadlocksAsync() {
    // One stream, in (created_at, message_id) order: F1 and R leased to one instance, F2 between them leased to
    // another. A flush fails F1 and F2. The run F1 releases is R (F2 has another holder, so it is not in the run).
    // Visited failure by failure, the flush took F1, then R, then waited on F2: R before F2, against the one order.
    // Another transaction completing F2 and then R, in that order, waited on R while the flush waited on F2: the
    // deadlock the concurrent rounds below found once in 600 rounds. Taken in one pass (F1, F2, R) the flush waits on
    // F2 before it holds R, so the other transaction finishes and the flush follows.
    var holder = Guid.CreateVersion7();
    var otherHolder = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    var ids = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).Order().ToList();
    var (f1, f2, r) = (ids[0], ids[1], ids[2]);
    await using var setup = await _openAsync();
    await _insertRowAtAsync(setup, f1, stream, holder, secondsAfterStart: 0);
    await _insertRowAtAsync(setup, f2, stream, otherHolder, secondsAfterStart: 1);
    await _insertRowAtAsync(setup, r, stream, holder, secondsAfterStart: 2);

    var deadlock = await _whileAnotherTransactionCompletesAsync(firstCompleted: f2, thenCompleted: r, async flusher => {
      await using var cmd = flusher.CreateCommand();
      cmd.CommandText = "SELECT process_outbox_failures(@f::jsonb, NOW())";
      cmd.Parameters.AddWithValue("f", _failuresJson([f1, f2]));
      await cmd.ExecuteNonQueryAsync();
    });

    await Assert.That(deadlock).IsNull()
      .Because("process_outbox_failures must lock its failed rows and the runs they release in one ordered pass");
    await Assert.That(await _countAsync(setup, [f1], "instance_id IS NULL AND (status & 32768) <> 0")).IsEqualTo(1)
      .Because("the flush still records the first failure once the other transaction is done");
    await Assert.That(await _countAsync(setup, [f2, r])).IsEqualTo(0)
      .Because("the other transaction completed the second failed row and the run; the flush found them gone");
  }

  [Test]
  public async Task ProcessOutboxFailures_ARowLeasedBehindAFailureAfterItsRowsAreLocked_IsNotTakenOutOfOrderAsync() {
    // Two streams, S1 before S2. S1: F1 leased to the holder, then R unleased. S2: F2 leased to the holder. A flush
    // fails F1 and F2, and its lock pass is held up on F1. Meanwhile the holder leases R (its claim takes the run behind
    // a row it still holds) and another transaction completes R. Released, the pass locks F1 and F2. R was not in the
    // run when the pass read it, so if the release behind F1 read the run again it would lock R now, after F2, against
    // the one order: it waits on the other transaction, which then completes F2 and waits on the flush. The flush
    // releases exactly the rows its pass locked, so it never waits after the pass.
    var holder = Guid.CreateVersion7();
    var streams = _ascending(2);
    var f1 = Guid.CreateVersion7();
    var r = Guid.CreateVersion7();
    var f2 = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _insertRowAsync(setup, f1, streams[0], holder);
    await _insertRowAsync(setup, r, streams[0], leasedTo: null);
    await _insertRowAsync(setup, f2, streams[1], holder);

    await using var lockHolder = await _openAsync();
    await using var hold = await lockHolder.BeginTransactionAsync();
    await using (var first = lockHolder.CreateCommand()) {
      first.Transaction = hold;
      first.CommandText = "SELECT message_id FROM wh_outbox WHERE message_id = @key FOR UPDATE";
      first.Parameters.AddWithValue("key", f1);
      await first.ExecuteNonQueryAsync();
    }

    await using var flusher = await _openAsync();
    async Task FlushAsync() {
      await using var cmd = flusher.CreateCommand();
      cmd.CommandText = "SELECT process_outbox_failures(@f::jsonb, NOW())";
      cmd.Parameters.AddWithValue("f", _failuresJson([f1, f2]));
      await cmd.ExecuteNonQueryAsync();
    }
    var flushing = FlushAsync();
    await _waitUntilWaitingOnALockAsync(flusher.ProcessID, flushing);

    await using (var lease = setup.CreateCommand()) {
      lease.CommandText = "UPDATE wh_outbox SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @id";
      lease.Parameters.AddWithValue("inst", holder);
      lease.Parameters.AddWithValue("id", r);
      await lease.ExecuteNonQueryAsync();
    }
    await using var other = await _openAsync();
    await using var otherTx = await other.BeginTransactionAsync();
    await _completeAsync(other, otherTx, r);

    await hold.RollbackAsync();
    await _waitUntilBlockedByOrDoneAsync(flusher.ProcessID, other.ProcessID, flushing);

    string? deadlock = null;
    try {
      await _completeAsync(other, otherTx, f2);
      await otherTx.CommitAsync();
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
      deadlock = $"the other transaction lost: {ex.Detail}";
    }
    try {
      await flushing;
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
      deadlock = $"the flush lost: {ex.Detail}";
    }

    await Assert.That(deadlock).IsNull()
      .Because("after its ordered pass the flush must write only the rows the pass locked");
    await Assert.That(await _countAsync(setup, [f1], "instance_id IS NULL AND (status & 32768) <> 0")).IsEqualTo(1)
      .Because("the first failure is recorded");
    await Assert.That(await _countAsync(setup, [r, f2])).IsEqualTo(0)
      .Because("the other transaction completed R and F2 once the flush was done");
  }

  /// <summary>
  /// Waits until the server reports <paramref name="pid"/> blocked by <paramref name="blockerPid"/>, or until
  /// <paramref name="running"/> has finished without being blocked by it. Bounded.
  /// </summary>
  private async Task _waitUntilBlockedByOrDoneAsync(int pid, int blockerPid, Task running) {
    await using var watch = await _openAsync();
    await using var cmd = watch.CreateCommand();
    cmd.CommandText = "SELECT @blocker = ANY(pg_blocking_pids(@pid))";
    cmd.Parameters.AddWithValue(nameof(pid), pid);
    cmd.Parameters.AddWithValue("blocker", blockerPid);
    // The signal is the server's own pg_blocking_pids; the token only bounds a wait that never comes.
    using var bound = new CancellationTokenSource(_signalDeadline);
    while (!bound.IsCancellationRequested) {
      if (running.IsCompleted || (bool)(await cmd.ExecuteScalarAsync())!) {
        return;
      }
    }
    throw new TimeoutException($"The statement neither finished nor waited on session {blockerPid} within {_signalDeadline}.");
  }

  /// <summary>
  /// Another transaction completes <paramref name="firstCompleted"/>, then flush_completions starts and is
  /// left waiting on a lock, then the other transaction completes <paramref name="thenCompleted"/> and
  /// commits. Returns the deadlock either side was chosen to lose, or null.
  /// </summary>
  private Task<string?> _flushWhileAnotherTransactionCompletesAsync(
      Guid firstCompleted, Guid thenCompleted, Guid[] flushCompletes, Guid[] flushFails) =>
    _whileAnotherTransactionCompletesAsync(firstCompleted, thenCompleted, async flusher => {
      await using var cmd = flusher.CreateCommand();
      cmd.CommandText = "SELECT flush_completions(@outbox, '[]'::jsonb, ARRAY[]::uuid[], @failures::jsonb)";
      cmd.Parameters.AddWithValue("outbox", flushCompletes);
      cmd.Parameters.AddWithValue("failures", $"[{{\"Category\":\"outbox\",\"Items\":{_failuresJson(flushFails)}}}]");
      await cmd.ExecuteNonQueryAsync();
    });

  /// <summary>
  /// Another transaction completes <paramref name="firstCompleted"/>, then <paramref name="flush"/> starts on a
  /// session of its own and is left waiting on a lock, then the other transaction completes
  /// <paramref name="thenCompleted"/> and commits. Returns the deadlock either side was chosen to lose, or null.
  /// </summary>
  private async Task<string?> _whileAnotherTransactionCompletesAsync(
      Guid firstCompleted, Guid thenCompleted, Func<NpgsqlConnection, Task> flush) {
    await using var other = await _openAsync();
    await using var otherTx = await other.BeginTransactionAsync();
    await _completeAsync(other, otherTx, firstCompleted);

    await using var flusher = await _openAsync();
    var flushing = flush(flusher);
    await _waitUntilWaitingOnALockAsync(flusher.ProcessID, flushing);

    string? deadlock = null;
    try {
      await _completeAsync(other, otherTx, thenCompleted);
      await otherTx.CommitAsync();
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
      deadlock = $"the other transaction lost: {ex.Detail}";
    }
    try {
      await flushing;
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
      deadlock = $"the flush lost: {ex.Detail}";
    }
    return deadlock;
  }

  private static async Task _completeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT complete_outbox_published(@ids)";
    cmd.Parameters.AddWithValue("ids", new[] { messageId });
    await cmd.ExecuteNonQueryAsync();
  }

  // --- all of it at once ---------------------------------------------------------------------------

  [Test]
  public Task ConcurrentClaimsDrainsContinuationsCompletionsAndFailureReleases_NeverDeadlockAsync() =>
    _concurrentRoundsAsync(registerInstances: true);

  [Test]
  public Task ConcurrentClaims_WithNoInstanceRegistered_NeverDeadlockAsync() =>
    // #1238. The same rounds with the four instances left unregistered, which is the shape that
    // deadlocked: with no row in wh_service_instances and no whizbang-<id> application name on these
    // connections, every instance ranks alone AND sees no live peer, so each one's window admits every
    // stream instead of its partition's share. The overlap is then total, and two acquisitions take rows
    // of the same streams in whatever order their plans produce. A fleet meets this in production when
    // every heartbeat goes stale at once behind a pooler that hides the application name.
    _concurrentRoundsAsync(registerInstances: false);

  [Test]
  public Task ConcurrentProductionDrains_WithLapsingLeases_NeverDeadlockAsync() =>
    // #2845. The same rounds through the functions a deployed drain calls (fetch_outbox_batch_in_stream_order,
    // wh_continue_outbox_streams_in_emission_order with position cursors; completions alternately through
    // flush_completions and through wh_complete_outbox_published_as_sent beside process_outbox_failures), and between
    // rounds a fifth of the streams in flight have their row and ledger leases lapse, as when their instance stalls.
    // A lapsed row is then claimable again while its holder's drain and flush still have it: the next claim (often the
    // same instance's) re-leases it in the same round in which the flush completes it, so the claim's SKIP LOCKED pass
    // and the completion's waiting pass meet on the same rows. That is the pair that deadlocked once in 12 runs when
    // the claim locked its heads in arrival order and its runs after them (#2845).
    _concurrentRoundsAsync(registerInstances: true, production: true);

  [Test]
  public Task ConcurrentInstances_PublishEveryStreamInEmissionOrder_ThroughOverlappingClaimsAndLapsingLeasesAsync() =>
    // #2995, end to end. Four instances drain one outbox as a deployed drain does: per cycle a fetch and then a
    // continuation, one after the other, a stream that failed in the cycle publishing nothing more in it. No instance
    // is registered, so every claim takes every stream (the overlap a fleet meets when all heartbeats look stale), and
    // between rounds a fifth of the leases lapse. Every publish, by any instance, is checked against the stream's
    // emission order: a row is published only once every earlier row of its stream has been. No publish fails here.
    _concurrentRoundsAsync(registerInstances: false, registerAfterAStaleClaim: false, production: true, inOrder: true);

  [Test]
  public Task ConcurrentInstances_PublishEveryStreamInEmissionOrder_ThroughPublishFailuresAsync() =>
    // #3001. The same, with every ninth row failing its first publish. A claim that leased rows past the instance's
    // in-flight run before a failure was flushed left them leased while the failed row was released, and the next fetch
    // published them ahead of the retry (16 runs of 33 with the #2995 gate in place). The fetch now returns a stream
    // only up to its first pending row the instance does not hold.
    _concurrentRoundsAsync(registerInstances: false, registerAfterAStaleClaim: false, production: true, inOrder: true,
      injectFailures: true);

  [Test]
  public async Task ConcurrentClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync() {
    // #1238. The sibling above starts unregistered, but its actors register after the first claim that
    // reports a stale registration, as ClaimWorker does, so from the second round on every instance is
    // registered and live and the shape is gone. Here no instance ever registers: no row in
    // wh_service_instances for the whole run, and no whizbang-<id> application name on any connection.
    // Every claim ranks alone, sees no live peer, and takes rows on streams another claimer owns, so
    // its ledger writes cover streams it refreshes AND streams it pins in the same statement.
    await _concurrentRoundsAsync(registerInstances: false, registerAfterAStaleClaim: false, afterTheRounds: async control => {
      // Read while the actors' sessions are still open, so the application-name check sees them.
      await using var cmd = control.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM wh_service_instances";
      await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture)).IsEqualTo(0)
        .Because("the premise: no instance was registered at any point in the run");
      cmd.CommandText = @"SELECT count(*) FILTER (WHERE application_name LIKE 'whizbang-%'), count(*)
        FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()";
      await using var reader = await cmd.ExecuteReaderAsync();
      await reader.ReadAsync();
      await Assert.That(reader.GetInt64(0)).IsEqualTo(0)
        .Because("the premise: no connection advertises an instance as live");
      await Assert.That(reader.GetInt64(1)).IsGreaterThanOrEqualTo(16)
        .Because("the four actors' sixteen sessions are open while this is read");
    });
  }

  private async Task _concurrentRoundsAsync(
      bool registerInstances, bool registerAfterAStaleClaim = true, Func<NpgsqlConnection, Task>? afterTheRounds = null,
      bool production = false, bool inOrder = false, bool injectFailures = false) {
    // Four instances drain one outbox. Each round releases every instance's claim, drain fetch,
    // continuation and completion flush (then its failure releases) together on one signal, over
    // streams the instances share, and the round ends when all of them have returned. A deadlock is
    // recorded rather than thrown so the rounds carry on, and the assertion is that there was none.
    const int iterations = 8;
    const int roundCap = 600;
    var instanceIds = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).ToArray();
    var order = new PublishOrder();
    var actors = instanceIds.Select(id => new Actor(id, registerAfterAStaleClaim, order, production, inOrder)).ToArray();
    var deadlocks = new ConcurrentBag<string>();
    var failOnce = new ConcurrentDictionary<Guid, byte>();
    await using var control = await _openAsync();
    // Registered, as ClaimWorker registers before its first claim: the claim no longer writes the
    // caller's row (196), so four unregistered instances would each rank alone and see no live peer.
    // The unregistered case is the point of the sibling test above, not an oversight here.
    if (registerInstances) {
      foreach (var id in instanceIds) {
        await _registerAsync(control, id);
      }
    }
    foreach (var actor in actors) {
      await actor.OpenAsync(ConnectionString);
    }
    try {
      var rounds = 0;
      for (var iteration = 0; iteration < iterations; iteration++) {
        foreach (var id in await _seedIterationAsync(control, iteration)) {
          if (!inOrder || injectFailures) {
            failOnce[id] = 0;
          }
        }
        await order.RecordAsync(control);
        while (await _pendingAsync(control) > 0 && rounds < roundCap) {
          rounds++;
          var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          var steps = actors.SelectMany(a => a.Round(go.Task, failOnce, deadlocks)).ToList();
          go.SetResult();
          await Task.WhenAll(steps);
          foreach (var actor in actors) {
            actor.EndRound();
          }
          if (production) {
            await _lapseAFifthOfTheLeasesAsync(control, rounds);
          }
        }
      }

      await Assert.That(deadlocks).IsEmpty()
        .Because($"no pair of these statements may deadlock; seen {deadlocks.Count} in {rounds} rounds, first: {string.Join(" || ", deadlocks.Take(3))}");
      if (inOrder) {
        await Assert.That(order.Violations).IsEmpty()
          .Because($"no instance may publish a row of a stream before every earlier row of that stream was published (#2995); seen {order.Violations.Count} in {rounds} rounds, first: {string.Join(" || ", order.Violations.Take(3))}");
        await Assert.That(order.Published).IsGreaterThan(0).Because("the rounds must have published rows for the order to mean anything");
      }
      await Assert.That(await _pendingAsync(control)).IsEqualTo(0)
        .Because($"every row drains within {roundCap} rounds");
      if (afterTheRounds is not null) {
        await afterTheRounds(control);
      }
    } finally {
      foreach (var actor in actors) {
        await actor.DisposeAsync();
      }
    }
  }

  /// <summary>
  /// One instance's four sessions, and what passes between its steps from one round to the next: the
  /// streams its claim offered, the cursors its drain published through, and what its flush owes.
  /// </summary>
  private sealed class Actor(Guid instanceId, bool registerAfterAStaleClaim, PublishOrder order, bool production = false, bool inOrder = false) : IAsyncDisposable {
    private readonly NpgsqlConnection[] _sessions = new NpgsqlConnection[4];
    private readonly HashSet<Guid> _published = [];
    private readonly Lock _lock = new();
    private List<Guid> _offered = [];
    private Dictionary<Guid, Guid> _cursors = [];
    private Dictionary<Guid, long> _positions = [];
    private List<Guid> _completed = [];
    private List<Guid> _failed = [];
    private List<Guid> _nextOffered = [];
    private readonly Dictionary<Guid, Guid> _nextCursors = [];
    private readonly Dictionary<Guid, long> _nextPositions = [];
    private int _round;
    // As the deployed drain's _failedStreams: a stream that failed in this cycle publishes nothing more in it.
    private readonly HashSet<Guid> _failedThisRound = [];
    private readonly List<Guid> _nextCompleted = [];
    private readonly List<Guid> _nextFailed = [];

    public async Task OpenAsync(string connectionString) {
      for (var i = 0; i < _sessions.Length; i++) {
        _sessions[i] = new NpgsqlConnection(connectionString);
        await _sessions[i].OpenAsync();
      }
    }

    public IEnumerable<Task> Round(Task go, ConcurrentDictionary<Guid, byte> failOnce, ConcurrentBag<string> deadlocks) {
      yield return _stepAsync(go, deadlocks, _claimAsync);
      if (inOrder) {
        // As the deployed drain does: the fetch, then the continuation, in one cycle.
        yield return _stepAsync(go, deadlocks, async () => {
          await _drainAsync(failOnce);
          await _continueStreamsAsync(failOnce);
        });
      } else {
        yield return _stepAsync(go, deadlocks, () => _drainAsync(failOnce));
        yield return _stepAsync(go, deadlocks, () => _continueStreamsAsync(failOnce));
      }
      yield return _stepAsync(go, deadlocks, _flushAsync);
    }

    public void EndRound() {
      _offered = _nextOffered;
      _nextOffered = [];
      _cursors = new Dictionary<Guid, Guid>(_nextCursors);
      _nextCursors.Clear();
      _positions = new Dictionary<Guid, long>(_nextPositions);
      _nextPositions.Clear();
      _round++;
      _failedThisRound.Clear();
      _completed = [.. _nextCompleted];
      _nextCompleted.Clear();
      _failed = [.. _nextFailed];
      _nextFailed.Clear();
    }

    private static async Task _stepAsync(Task go, ConcurrentBag<string> deadlocks, Func<Task> step) {
      await go;
      try {
        await step();
      } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
        var at = ex.Where?.Split('\n').LastOrDefault(l => l.StartsWith("PL/pgSQL", StringComparison.Ordinal));
        deadlocks.Add($"{at}: {ex.Detail}");
      }
    }

    private async Task _claimAsync() {
      await using var cmd = _sessions[0].CreateCommand();
      cmd.CommandText = @"
        SELECT work_stream_id FROM claim_work(
          p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300,
          p_max_outbox_rows => 60, p_outbox_run_length => 3)
        WHERE source = 'outbox' AND work_stream_id IS NOT NULL";
      cmd.Parameters.AddWithValue("inst", instanceId);
      var offered = new HashSet<Guid>();
      var registrationStale = false;
      void OnNotice(object? sender, NpgsqlNoticeEventArgs e) =>
        registrationStale |= e.Notice.MessageText == "whizbang.instance_registration_stale=true";
      _sessions[0].Notice += OnNotice;
      try {
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
          offered.Add(reader.GetGuid(0));
        }
      } finally {
        _sessions[0].Notice -= OnNotice;
      }
      // What ClaimWorker does (196): the claim never writes this instance's row, so the instance registers
      // after a claim that found it stale, in a statement of its own.
      if (registrationStale && registerAfterAStaleClaim) {
        await using var beat = _sessions[0].CreateCommand();
        beat.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1)";
        beat.Parameters.AddWithValue("inst", instanceId);
        await beat.ExecuteNonQueryAsync();
      }
      lock (_lock) {
        _nextOffered = [.. offered];
      }
    }

    private async Task _drainAsync(ConcurrentDictionary<Guid, byte> failOnce) {
      if (_offered.Count == 0) {
        return;
      }
      await using var cmd = _sessions[1].CreateCommand();
      cmd.CommandText = production
        ? "SELECT message_id, stream_id, stream_position FROM fetch_outbox_batch_in_stream_order(@streams, @inst, 3)"
        : "SELECT message_id, stream_id FROM fetch_outbox_batch(@streams, @inst, 3)";
      cmd.Parameters.AddWithValue("streams", _offered.ToArray());
      cmd.Parameters.AddWithValue("inst", instanceId);
      _publish(await _readRowsAsync(cmd), failOnce);
    }

    private async Task _continueStreamsAsync(ConcurrentDictionary<Guid, byte> failOnce) {
      if (production) {
        await _continueStreamsInEmissionOrderAsync(failOnce);
        return;
      }
      if (_cursors.Count == 0) {
        return;
      }
      await using var cmd = _sessions[2].CreateCommand();
      cmd.CommandText = "SELECT message_id, stream_id FROM wh_continue_outbox_streams(@inst, @streams, @after, 3)";
      cmd.Parameters.AddWithValue("inst", instanceId);
      cmd.Parameters.AddWithValue("streams", _cursors.Keys.ToArray());
      cmd.Parameters.AddWithValue("after", _cursors.Values.ToArray());
      _publish(await _readRowsAsync(cmd), failOnce);
    }

    private async Task _continueStreamsInEmissionOrderAsync(ConcurrentDictionary<Guid, byte> failOnce) {
      if (_positions.Count == 0) {
        return;
      }
      await using var cmd = _sessions[2].CreateCommand();
      cmd.CommandText = "SELECT message_id, stream_id, stream_position FROM wh_continue_outbox_streams_in_emission_order(@inst, @streams, @after, 3)";
      cmd.Parameters.AddWithValue("inst", instanceId);
      cmd.Parameters.AddWithValue("streams", _positions.Keys.ToArray());
      cmd.Parameters.AddWithValue("after", _positions.Values.ToArray());
      _publish(await _readRowsAsync(cmd), failOnce);
    }

    private async Task _flushAsync() {
      if (_completed.Count == 0 && _failed.Count == 0) {
        return;
      }
      if (production && _round % 2 == 0) {
        // The composite flusher: completions and failures in one transaction, every outbox row it writes locked in one
        // canonical pass first (245).
        await using var flush = _sessions[3].CreateCommand();
        flush.CommandText = "SELECT flush_completions(@outbox, '[]'::jsonb, ARRAY[]::uuid[], @failures::jsonb)";
        flush.Parameters.AddWithValue("outbox", _completed.ToArray());
        flush.Parameters.AddWithValue("failures", _failed.Count == 0
          ? "[]"
          : $"[{{\"Category\":\"outbox\",\"Items\":{_failuresJson(_failed)}}}]");
        await flush.ExecuteNonQueryAsync();
        return;
      }
      // Completions and failures each in a transaction of its own, one statement each, as the
      // production flush workers send them (OutboxCompletionFlushWorker, FailureFlushWorker). Each
      // statement takes its rows in one ascending pass, so neither can be half of a cycle. Running
      // both in ONE transaction is two passes, which deadlocks against another instance's completion
      // of the same rows; that shape is flush_completions', tracked and fixed on its own (#1785). The
      // retry is due at once (p_now an hour back) so a failed stream keeps moving inside the test.
      if (_completed.Count > 0) {
        await using var complete = _sessions[3].CreateCommand();
        complete.CommandText = production
          ? "SELECT wh_complete_outbox_published_as_sent(@ids, FALSE, NULL, NULL)"
          : "SELECT complete_outbox_published(@ids)";
        complete.Parameters.AddWithValue("ids", _completed.ToArray());
        await complete.ExecuteNonQueryAsync();
      }
      if (_failed.Count > 0) {
        await using var fail = _sessions[3].CreateCommand();
        fail.CommandText = "SELECT process_outbox_failures(@f::jsonb, NOW() - INTERVAL '1 hour')";
        fail.Parameters.AddWithValue("f", _failuresJson(_failed));
        await fail.ExecuteNonQueryAsync();
      }
    }

    /// <summary>Publishes rows in stream order; a row marked to fail stops its stream.</summary>
    private void _publish(List<(Guid Id, Guid Stream, long Position)> rows, ConcurrentDictionary<Guid, byte> failOnce) {
      lock (_lock) {
        var stopped = new HashSet<Guid>(_failedThisRound);
        // The order the drain publishes in: a stream's emission position when the function returns one, else its id.
        foreach (var (id, stream, position) in rows.OrderBy(r => r.Stream).ThenBy(r => r.Position).ThenBy(r => r.Id)) {
          if (stopped.Contains(stream) || !_published.Add(id)) {
            continue;
          }
          if (failOnce.TryRemove(id, out _)) {
            _published.Remove(id);
            stopped.Add(stream);
            _failedThisRound.Add(stream);
            _nextCursors.Remove(stream);
            _nextPositions.Remove(stream);
            _nextFailed.Add(id);
            continue;
          }
          order.Publish(id);
          _nextCursors[stream] = id;
          if (production) {
            _nextPositions[stream] = position;
          }
          _nextCompleted.Add(id);
        }
      }
    }

    private static async Task<List<(Guid, Guid, long)>> _readRowsAsync(NpgsqlCommand cmd) {
      var rows = new List<(Guid, Guid, long)>();
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.FieldCount > 2 ? reader.GetInt64(2) : 0L));
      }
      return rows;
    }

    public async ValueTask DisposeAsync() {
      foreach (var session in _sessions.Where(s => s is not null)) {
        await session.DisposeAsync();
      }
    }
  }

  /// <summary>
  /// What every instance published, across all of them, checked against each stream's emission order (#2995): a row is
  /// published only once every earlier row of its stream has been published (by any instance, at least once). A failed
  /// publish is not a publish; its retry is. Positions are read from the outbox when each iteration is seeded, so the
  /// check does not depend on what a drain function returns.
  /// </summary>
  private sealed class PublishOrder {
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, (Guid Stream, long Position)> _rows = [];
    private readonly Dictionary<Guid, SortedSet<long>> _unpublished = [];
    public List<string> Violations { get; } = [];
    public int Published { get; private set; }

    public async Task RecordAsync(NpgsqlConnection conn) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT message_id, stream_id, emission_position FROM wh_outbox WHERE processed_at IS NULL AND stream_id IS NOT NULL";
      await using var reader = await cmd.ExecuteReaderAsync();
      lock (_lock) {
        while (reader.Read()) {
          var id = reader.GetGuid(0);
          if (_rows.ContainsKey(id)) {
            continue;
          }
          var stream = reader.GetGuid(1);
          var position = reader.GetInt64(2);
          _rows[id] = (stream, position);
          if (!_unpublished.TryGetValue(stream, out var pending)) {
            _unpublished[stream] = pending = [];
          }
          pending.Add(position);
        }
      }
    }

    public void Publish(Guid id) {
      lock (_lock) {
        if (!_rows.TryGetValue(id, out var row)) {
          return;
        }
        Published++;
        var pending = _unpublished[row.Stream];
        if (pending.Count > 0 && pending.Min < row.Position) {
          Violations.Add($"stream {row.Stream}: position {row.Position} published while {pending.Min} was not");
        }
        pending.Remove(row.Position);
      }
    }
  }

  /// <summary>
  /// Between rounds, with nothing else running: the row leases and the ledger lease of about a fifth of the streams in
  /// flight lapse, as when their instance stalls past its lease. Which fifth changes every round. Deferred retries are
  /// made due.
  /// </summary>
  private static async Task _lapseAFifthOfTheLeasesAsync(NpgsqlConnection control, int round) {
    await using var cmd = control.CreateCommand();
    cmd.CommandText = @"
      CREATE TEMP TABLE IF NOT EXISTS lapsing (stream_id uuid);
      TRUNCATE lapsing;
      INSERT INTO lapsing
        SELECT DISTINCT o.stream_id FROM wh_outbox o
        WHERE o.instance_id IS NOT NULL AND o.processed_at IS NULL AND abs(hashtext(o.stream_id::text || @round)) % 5 = 0;
      UPDATE wh_outbox SET lease_expiry = NOW() - INTERVAL '1 second'
        WHERE stream_id IN (SELECT stream_id FROM lapsing) AND instance_id IS NOT NULL AND processed_at IS NULL;
      UPDATE wh_active_streams SET lease_expiry = NOW() - INTERVAL '1 second'
        WHERE stream_id IN (SELECT stream_id FROM lapsing);
      -- A failure flushed through flush_completions is retried after its backoff; due at once here, as the other
      -- flush path's NOW() - 1 hour makes it, so a failed stream keeps moving inside the test.
      UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second'
        WHERE processed_at IS NULL AND (status & 32768) <> 0 AND scheduled_for > NOW();";
    cmd.Parameters.AddWithValue(nameof(round), round.ToString(CultureInfo.InvariantCulture));
    await cmd.ExecuteNonQueryAsync();
  }

  // --- helpers -------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task _registerAsync(NpgsqlConnection conn, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES (@inst, 'test', 'test-host', 1, NOW(), NOW())
      ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = NOW()";
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>A ledger row: the stream is assigned to the instance under a live stream lease.</summary>
  private static async Task _ledgerAsync(NpgsqlConnection conn, Guid stream, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES (@stream, 0, @inst, NOW() - INTERVAL '1 minute', NOW() + INTERVAL '5 minutes')";
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Appends rows to a stream in arrival order, the first <paramref name="leasedCount"/> leased to
  /// <paramref name="leasedTo"/> under a live lease and the rest unowned.
  /// </summary>
  private static async Task<List<Guid>> _rowsAsync(NpgsqlConnection conn, Guid stream, int count, Guid? leasedTo, int leasedCount) {
    var ids = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).Order().ToList();
    for (var i = 0; i < ids.Count; i++) {
      await _insertRowAsync(conn, ids[i], stream, i < leasedCount ? leasedTo : null);
    }
    return ids;
  }

  private static async Task _insertRowAsync(NpgsqlConnection conn, Guid messageId, Guid stream, Guid? leasedTo) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id,
         partition_number, instance_id, lease_expiry)
      VALUES (@id, 'test-topic', 'TestEvent', '{}', '{}', 0, 1, clock_timestamp(), @stream, 0,
              @inst, CASE WHEN @inst IS NULL THEN NULL ELSE NOW() + INTERVAL '5 minutes' END)";
    cmd.Parameters.AddWithValue("id", messageId);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.Add(new NpgsqlParameter("inst", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)leasedTo ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>A leased row created <paramref name="secondsAfterStart"/> seconds after a fixed instant, so a test can write
  /// a stream's rows to the heap in any order while their (created_at, message_id) order stays the one it chose.</summary>
  private static async Task _insertRowAtAsync(NpgsqlConnection conn, Guid messageId, Guid stream, Guid leasedTo, int secondsAfterStart) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id,
         partition_number, instance_id, lease_expiry)
      VALUES (@id, 'test-topic', 'TestEvent', '{}', '{}', 0, 1,
              TIMESTAMPTZ '2026-01-01 00:00:00+00' + make_interval(secs => @seconds), @stream, 0,
              @inst, NOW() + INTERVAL '5 minutes')";
    cmd.Parameters.AddWithValue("id", messageId);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("inst", leasedTo);
    cmd.Parameters.AddWithValue("seconds", (double)secondsAfterStart);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Three leased rows on three streams, returned in (stream_id, created_at, message_id) order. Their
  /// message ids and their physical order both run the other way, so a statement that follows the
  /// primary key or the heap reaches the last row first.
  /// </summary>
  private static async Task<List<Guid>> _rowsInReverseKeyOrderAsync(NpgsqlConnection conn, Guid instanceId) {
    var streams = _ascending(3);
    var ids = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).Order().Reverse().ToList();
    for (var i = ids.Count - 1; i >= 0; i--) {
      await _insertRowAsync(conn, ids[i], streams[i], instanceId);
    }
    return ids;
  }

  /// <summary>Stream ids in the order Postgres sorts uuids: bytewise, which is their text order.</summary>
  private static Guid[] _ascending(int count) =>
    [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).OrderBy(g => g.ToString(), StringComparer.Ordinal)];

  private static async Task<long> _countAsync(NpgsqlConnection conn, List<Guid> ids, string predicate = "TRUE") {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_outbox WHERE message_id = ANY(@ids) AND {predicate}";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<List<Guid>> _continueAsync(NpgsqlConnection conn, Guid instanceId, Dictionary<Guid, Guid> cursors) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM wh_continue_outbox_streams(@inst, @streams, @after, 10)";
    cmd.Parameters.AddWithValue("inst", instanceId);
    cmd.Parameters.AddWithValue("streams", cursors.Keys.ToArray());
    cmd.Parameters.AddWithValue("after", cursors.Values.ToArray());
    var rows = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetGuid(0));
    }
    return rows;
  }

  private static string _failuresJson(IEnumerable<Guid> ids) =>
    JsonSerializer.Serialize(ids.Select(id => new Dictionary<string, object> {
      ["MessageId"] = id,
      ["CompletedStatus"] = 0,
      ["Error"] = "transport refused",
      ["Reason"] = 0,
    }).ToList());

  private static async Task<long> _pendingAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM wh_outbox WHERE processed_at IS NULL";
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// One iteration's backlog: a hundred streams of one row and a third as many of eight, interleaved,
  /// with stream ids unrelated to arrival order. Every ninth row fails its first publish.
  /// </summary>
  /// <returns>The rows that fail once.</returns>
  private static async Task<List<Guid>> _seedIterationAsync(NpgsqlConnection conn, int iteration) {
    var random = new Random(936 + iteration);
    var streams = Enumerable.Range(0, 100).Select(_ => {
      var bytes = new byte[16];
      random.NextBytes(bytes);
      return new Guid(bytes);
    }).ToArray();
    var messageIds = new List<Guid>();
    var streamIds = new List<Guid>();
    for (var r = 0; r < 8; r++) {
      for (var s = 0; s < streams.Length; s++) {
        if (r == 0 || s % 3 == 0) {
          messageIds.Add(Guid.CreateVersion7());
          streamIds.Add(streams[s]);
        }
      }
    }
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
      SELECT m.id, 'test-topic', 'TestEvent', '{}', '{}', 0, 0,
             clock_timestamp() + (m.ord * INTERVAL '1 microsecond'), m.stream, abs(hashtext(m.stream::text)) % 10000
      FROM unnest(@ids, @streams) WITH ORDINALITY AS m(id, stream, ord)";
    cmd.Parameters.AddWithValue("ids", messageIds.ToArray());
    cmd.Parameters.AddWithValue("streams", streamIds.ToArray());
    await cmd.ExecuteNonQueryAsync();
    return [.. messageIds.Where((_, i) => i % 9 == 4)];
  }

  /// <summary>
  /// Holds the first of <paramref name="keys"/> from another session, starts the statement, waits for
  /// the server to report the statement's session waiting on a lock, and reads which of the other keys
  /// are still free. Then releases the hold and lets the statement finish.
  /// </summary>
  private async Task<List<Guid>> _whileBlockedOnTheFirstAsync(
      string table, string keyColumn, Guid[] keys, Func<NpgsqlConnection, Task> statement) {
    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await using (var first = holder.CreateCommand()) {
      first.Transaction = hold;
      first.CommandText = $"SELECT {keyColumn} FROM {table} WHERE {keyColumn} = @key FOR UPDATE";
      first.Parameters.AddWithValue("key", keys[0]);
      await first.ExecuteNonQueryAsync();
    }

    await using var subject = await _openAsync();
    var running = statement(subject);
    try {
      await _waitUntilWaitingOnALockAsync(subject.ProcessID, running);

      await using var probe = await _openAsync();
      await using var probing = await probe.BeginTransactionAsync();
      await using var cmd = probe.CreateCommand();
      cmd.Transaction = probing;
      cmd.CommandText = $"SELECT {keyColumn} FROM {table} WHERE {keyColumn} = ANY(@keys) FOR UPDATE SKIP LOCKED";
      cmd.Parameters.AddWithValue(nameof(keys), keys);
      var free = new List<Guid>();
      await using (var reader = await cmd.ExecuteReaderAsync()) {
        while (await reader.ReadAsync()) {
          free.Add(reader.GetGuid(0));
        }
      }
      await probing.RollbackAsync();
      return [.. keys.Where(free.Contains)];
    } finally {
      await hold.RollbackAsync();
      await running;
    }
  }

  /// <summary>
  /// The signal the statement cannot give itself: the server's own report that its session is waiting
  /// on a lock. Bounded; a statement that finishes without ever waiting breaks the test's premise.
  /// </summary>
  private async Task _waitUntilWaitingOnALockAsync(int pid, Task running) {
    await using var watch = await _openAsync();
    await using var cmd = watch.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE pid = @pid AND wait_event_type = 'Lock'";
    cmd.Parameters.AddWithValue(nameof(pid), pid);
    // The signal is the server's own pg_blocking_pids; the token only bounds a wait that never comes.
    using var bound = new CancellationTokenSource(_signalDeadline);
    while (!bound.IsCancellationRequested) {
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
}
