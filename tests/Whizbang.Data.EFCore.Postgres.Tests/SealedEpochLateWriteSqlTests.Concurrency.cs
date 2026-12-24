// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

public partial class SealedEpochLateWriteSqlTests {
  /// <summary>
  /// #3205: concurrent commits writing into one sealed digest epoch (for example, a burst of inbox batches) must never
  /// block on the epoch's advisory lock at commit and hit <c>55P03: lock_timeout</c>. While another transaction holds
  /// the epoch's lock, concurrent commits queue their refold and commit immediately; draining the queue once leaves the
  /// stored fold matching the canonical fold with every committed event counted.
  /// </summary>
  [Test]
  public async Task ConcurrentBatches_IntoOneHeldSealedEpoch_NeverHitLockTimeout_AndDrainToExactFoldAsync() {
    const int batches = 12;
    await using var conn = await _openAsync();
    await _setAsync(conn, "integrity_epoch_width", "100");
    var origin = TrackedGuid.New().Value;
    foreach (var seq in new long[] { 1, 2, 150, 250 }) {
      await _insertAsync(conn, origin, seq, commitSequence: null, settled: true);
    }
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(2L);

    var instances = new Guid[batches];
    for (var i = 0; i < batches; i++) {
      instances[i] = TrackedGuid.New().Value;
      await _registerInstanceAsync(conn, instances[i]);
    }

    // Hold the epoch's advisory lock as an in-flight refold or maintenance pass does while the burst commits.
    await using var holder = await _openAsync();
    await using var holderTx = await holder.BeginTransactionAsync();
    await _execAsync(holder, $"SELECT pg_advisory_xact_lock(_wh_digest_epoch_lock_key('{origin}', 0))");

    var errors = new ConcurrentBag<Exception>();
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var tasks = Enumerable.Range(0, batches).Select(async i => {
      await gate.Task;
      try {
        await using var workerConn = await _openAsync();
        await using var tx = await workerConn.BeginTransactionAsync();
        // The bound covers the chain and the commit, which this asserts never wait; the inbox row it stages first is setup,
        // and its insert can wait on an ordinary lock (a relation extension) when the host is loaded.
        await _storeThroughTheInboxChainAsync(workerConn, instances[i], TrackedGuid.New().Value, origin, originSequence: 3 + i,
          chainLockTimeout: "50ms");
        await tx.CommitAsync();
      } catch (Exception ex) {
        errors.Add(ex);
      }
    }).ToArray();

    gate.SetResult();
    await Task.WhenAll(tasks);
    await holderTx.CommitAsync();

    await Assert.That(errors).IsEmpty()
      .Because("concurrent commits into a sealed epoch must never wait on pg_advisory_xact_lock or fail with 55P03 lock_timeout");
    await _assertQueuedAndStaleAsync(conn, origin, 0, storedCount: 2L, rows: batches);

    // Draining queued sealed-epoch refolds reconciles the epoch once for the entire burst.
    var drain = await _drainAsync(64);

    await Assert.That(drain.Drained).IsEqualTo(1).Because("the burst queued one epoch, drained once");
    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(2L + batches)
      .Because("every committed batch in the burst must be counted in the sealed epoch's fold");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsTrue()
      .Because("the deferred refold must leave the sealed epoch equal to the canonical fold");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_sealed_epoch_refold_queue")).IsEqualTo(0L);
  }

  /// <summary>
  /// #3205: concurrent writes into a sealed local epoch while its lock is held never wait at commit, and draining the
  /// queued refold reconciles the fold and bumps the origin generation once.
  /// </summary>
  [Test]
  public async Task ConcurrentWrites_IntoOneHeldLocalSealedEpoch_QueueAndBumpOriginGenerationWhenDrainedAsync() {
    const int writers = 4;
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var generationBefore = await _generationAsync(conn);

    await using var holder = await _openAsync();
    await using var holderTx = await holder.BeginTransactionAsync();
    await _execAsync(holder, $"SELECT pg_advisory_xact_lock(_wh_digest_epoch_lock_key('{_zero}', 0))");

    var errors = new ConcurrentBag<Exception>();
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var tasks = Enumerable.Range(0, writers).Select(async i => {
      await gate.Task;
      try {
        await using var workerConn = await _openAsync();
        await using var tx = await workerConn.BeginTransactionAsync();
        await _execAsync(workerConn, "SET LOCAL lock_timeout = '50ms'");
        _ = await _insertAsync(workerConn, origin: null, originSequence: null, commitSequence: 3 + i, settled: true);
        await tx.CommitAsync();
      } catch (Exception ex) {
        errors.Add(ex);
      }
    }).ToArray();

    gate.SetResult();
    await Task.WhenAll(tasks);
    await holderTx.CommitAsync();

    await Assert.That(errors).IsEmpty()
      .Because("concurrent commits into a sealed local epoch must never hit lock_timeout");
    await _assertQueuedAndStaleAsync(conn, _zero, 0, storedCount: 2L, rows: writers);
    await Assert.That(await _generationAsync(conn)).IsEqualTo(generationBefore)
      .Because("setup: the generation moves when the deferred refold runs, not before");

    await _drainAsync(64);

    await Assert.That(await _storedCountAsync(conn, _zero, 0)).IsEqualTo(2L + writers);
    await Assert.That(await _foldIsFreshAsync(conn, _zero, 0)).IsTrue();
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_sealed_epoch_refold_queue")).IsEqualTo(0L);
    await Assert.That(await _generationAsync(conn)).IsGreaterThan(generationBefore)
      .Because("a deferred refold of the local lane's sealed epoch still bumps the origin generation for consumers");
  }

  /// <summary>
  /// #3205, #3219: a burst of inbox batches into one sealed epoch, with no lock held from outside it: the first member's own
  /// commit-time refold holds the epoch's lock while the rest commit. Every other member commits without waiting and queues
  /// its refold, and the first member's refold leaves the exact digest and an empty queue. The member holds the lock until every other member has finished, so
  /// a commit that waited for the lock would fail on its lock_timeout every run, never only when the folds happened to be
  /// slow.
  /// </summary>
  [Test]
  public async Task ConcurrentBurst_IntoOneSealedEpoch_NeverHitsLockTimeout_AndEndsWithExactDigestAsync() {
    const int batches = 16;
    await using var conn = await _openAsync();
    await _setAsync(conn, "integrity_epoch_width", "100");
    var origin = TrackedGuid.New().Value;
    foreach (var seq in new long[] { 1, 2, 150, 250 }) {
      await _insertAsync(conn, origin, seq, commitSequence: null, settled: true);
    }
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");

    var instances = new Guid[batches];
    for (var i = 0; i < batches; i++) {
      instances[i] = TrackedGuid.New().Value;
      await _registerInstanceAsync(conn, instances[i]);
    }

    // The burst's first member: it has stored its batch and holds the epoch's lock, as its own refold at commit does.
    await using var first = await _openAsync();
    await using var firstTx = await first.BeginTransactionAsync();
    await _storeThroughTheInboxChainAsync(first, instances[0], TrackedGuid.New().Value, origin, originSequence: 3);
    await _execAsync(first, $"SELECT pg_advisory_xact_lock(_wh_digest_epoch_lock_key('{origin}', 0))");

    var errors = new ConcurrentBag<Exception>();
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var tasks = Enumerable.Range(1, batches - 1).Select(async i => {
      await gate.Task;
      try {
        await using var workerConn = await _openAsync();
        await using var tx = await workerConn.BeginTransactionAsync();
        // The bound covers the chain and the commit, which this asserts never wait; the inbox row it stages first is setup,
        // and its insert can wait on an ordinary lock (a relation extension) when the host is loaded.
        await _storeThroughTheInboxChainAsync(workerConn, instances[i], TrackedGuid.New().Value, origin, originSequence: 3 + i,
          chainLockTimeout: "50ms");
        await tx.CommitAsync();
      } catch (Exception ex) {
        errors.Add(ex);
      }
    }).ToArray();

    gate.SetResult();
    await Task.WhenAll(tasks);

    await Assert.That(errors).IsEmpty()
      .Because("a commit into a sealed epoch whose lock another burst member holds queues its refold instead of waiting");
    await _assertQueuedAndStaleAsync(conn, origin, 0, storedCount: 2L, rows: batches - 1);

    // Its own commit refolds under the lock it already holds, after every other member finished: it clears the queued
    // rows of the epoch before it reads the fold, so the one refold counts every committed batch.
    await firstTx.CommitAsync();

    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(2L + batches);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsTrue();
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_sealed_epoch_refold_queue")).IsEqualTo(0L);
  }

  /// <summary>Before the drain: the commits queued their refolds (one row each, one epoch) and the fold counts none of
  /// their events, so a drain that passes afterward proves it did the refold.</summary>
  private static async Task _assertQueuedAndStaleAsync(NpgsqlConnection conn, Guid lane, long epoch, long storedCount, int rows) {
    await Assert.That(await _scalarAsync(conn,
        $"SELECT count(*) FROM wh_sealed_epoch_refold_queue WHERE origin_service_id = '{lane}' AND epoch_id = {epoch}"))
      .IsEqualTo((long)rows).Because("each contended commit left its own queue row");
    await Assert.That(await _storedCountAsync(conn, lane, epoch)).IsEqualTo(storedCount)
      .Because("the fold does not count the queued commits' events until the drain");
    await Assert.That(await _foldIsFreshAsync(conn, lane, epoch)).IsFalse();
  }
}
