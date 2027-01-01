// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3219: the sealed-epoch refold queue (#3205) drains through its own statement, reports what it drained and what still
/// waits, and states a queue that is not draining as the service's health fact. Every queued entry here is queued the way
/// a commit queues it (a write committed while another transaction holds the epoch's lock), or inserted with the age a
/// test needs; each test asserts the fold was stale and the queue held its entry before the drain, so a passing drain is
/// never vacuous.
/// </summary>
public partial class SealedEpochLateWriteSqlTests {
  private static readonly TimeSpan _staleAfter = TimeSpan.FromMinutes(20);

  [Test]
  public async Task TheDrain_RefoldsAQueuedReceivedEpoch_AndReportsWhatItDrainedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);

    await _whileTheEpochIsLockedAsync(origin, 0, () => _insertAsync(conn, origin, originSequence: 3, commitSequence: null, settled: true));

    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(2L)
      .Because("setup: the commit saw the lock held and queued its refold instead of waiting");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsFalse();
    await Assert.That(await _queuedEpochsAsync(conn)).IsEqualTo(1L);

    var drain = await _drainAsync(64);

    await Assert.That(drain).IsEqualTo(new SealedEpochRefoldDrain { Reported = true, Drained = 1, Refolded = 1, Waiting = 0 });
    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(3L);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsTrue();
    await Assert.That(await _queuedEpochsAsync(conn)).IsEqualTo(0L);
  }

  [Test]
  public async Task TheDrain_TakesTheOldestEpochsFirst_WithinItsBudget_AndReportsWhatStillWaitsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);
    await _execAsync(conn, $"UPDATE wh_digest_epochs SET digest_lo = 666 WHERE origin_service_id = '{origin}'");
    await _queueAsync(conn, origin, epoch: 0, queuedMinutesAgo: 1);
    await _queueAsync(conn, origin, epoch: 1, queuedMinutesAgo: 5);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsFalse().Because("setup: both queued epochs drifted");

    var drain = await _drainAsync(1);

    await Assert.That(drain.Drained).IsEqualTo(1);
    await Assert.That(drain.Refolded).IsEqualTo(1);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue()
      .Because("the epoch that waited longest drains first, so one over the budget never waits behind newer ones forever");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsFalse().Because("the budget bounds one drain");
    await Assert.That(drain.Waiting).IsEqualTo(1L);
    await Assert.That(drain.OldestAgeSeconds.HasValue).IsTrue();
    await Assert.That(drain.OldestAgeSeconds!.Value).IsGreaterThanOrEqualTo(60d).And.IsLessThan(300d)
      .Because("the age is the wait of the oldest entry still queued: epoch 0's minute");
  }

  [Test]
  public async Task TheDrain_LeavesAnEpochLockedElsewhere_QueuedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);
    await _queueAsync(conn, origin, epoch: 0, queuedMinutesAgo: 1);

    var drain = await _whileTheEpochIsLockedAsync(origin, 0, () => _drainAsync(64));

    await Assert.That(drain.Drained).IsEqualTo(0).Because("the drain never waits on an epoch another transaction is refolding");
    await Assert.That(drain.Waiting).IsEqualTo(1L);
    await Assert.That(await _queuedEpochsAsync(conn)).IsEqualTo(1L);
  }

  [Test]
  public async Task TheDrain_DropsAQueuedEpochItsLaneNoLongerSealsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);
    await _queueAsync(conn, origin, epoch: 5, queuedMinutesAgo: 1);
    await _queueAsync(conn, TrackedGuid.New().Value, epoch: 0, queuedMinutesAgo: 1);

    var drain = await _drainAsync(64);

    await Assert.That(drain).IsEqualTo(new SealedEpochRefoldDrain { Reported = true, Drained = 2, Refolded = 0, Waiting = 0 })
      .Because("an epoch above its lane's frontier, or of a lane with none, is closure's to fold");
  }

  [Test]
  public async Task AQueueThatIsNotDraining_IsAnUnhealthyHealthFact_ThatClearsOnceDrainedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);
    await _execAsync(conn, $"UPDATE wh_digest_epochs SET digest_lo = 666 WHERE origin_service_id = '{origin}' AND epoch_id = 0");
    await _queueAsync(conn, origin, epoch: 0, queuedMinutesAgo: 120);

    var stuck = await _whileTheEpochIsLockedAsync(origin, 0, () => _drainAsync(64));

    await Assert.That(stuck.Undrained).IsEqualTo(1L).Because("the epoch waited longer than the stale bound and is still queued");
    await Assert.That(await _serviceFactAsync()).IsEqualTo(1L);
    await Assert.That(await _serviceHealthAsync(conn)).IsEqualTo((false, IntegrityHealthFacts.SEALED_EPOCH_REFOLDS_UNDRAINED))
      .Because("a queue that is not draining makes the service unhealthy in the health report");

    var drained = await _drainAsync(64);

    await Assert.That(drained.Undrained).IsEqualTo(0L);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsTrue();
    await Assert.That(await _serviceFactAsync()).IsEqualTo(0L).Because("the fact clears once the epoch drains");
    await Assert.That(await _serviceHealthAsync(conn)).IsEqualTo((true, (string?)null));
  }

  [Test]
  public async Task AnEmptyQueue_RecordsNoFactAsync() {
    await using var conn = await _openAsync();

    var drain = await _drainAsync(64);

    await Assert.That(drain).IsEqualTo(new SealedEpochRefoldDrain { Reported = true });
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_integrity_health_facts")).IsEqualTo(0L)
      .Because("a store that never queued a refold states nothing about the queue");
  }

  [Test]
  public async Task TheHeal_LeavesTheRefoldQueue_ToItsOwnDrainAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);
    await _execAsync(conn, $"UPDATE wh_digest_epochs SET digest_lo = 666 WHERE origin_service_id = '{origin}' AND epoch_id = 0");
    await _queueAsync(conn, origin, epoch: 0, queuedMinutesAgo: 1);

    await _healAsync(conn, 10);

    await Assert.That(await _queuedEpochsAsync(conn)).IsEqualTo(1L)
      .Because("the queue drains in its own statement, whose result is read, never hidden inside the heal");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsFalse();
  }

  /// <summary>
  /// #3219: four paths write into a sealed local epoch and leave its refold to the commit (moving this service's rows out
  /// of the local lane to their writers, and returning rows written here to it), so under contention that refold waits in
  /// the queue. While it waits the epoch's fold is stale and the origin generation has not moved, so a cut that reaches the
  /// epoch waits for the seal until the queue drains, as it waits for an epoch not yet sealed.
  /// </summary>
  [Test]
  public async Task ACut_IntoASealedEpochWithADeferredRefold_WaitsUntilTheQueueDrainsAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    await _setAsync(conn, "integrity_cut_waits_for_seal", "true");
    var inEpoch0 = await _localStreamAtAsync(conn, 1);
    var inEpoch1 = await _localStreamAtAsync(conn, 15);
    await Assert.That(await _cutAwaitsSealAsync(conn, inEpoch0)).IsFalse().Because("setup: epoch 0 is sealed");

    await _whileTheEpochIsLockedAsync(_zero, 0, () => _insertAsync(conn, null, originSequence: null, commitSequence: 5, settled: true));

    await Assert.That(await _queuedEpochsAsync(conn)).IsEqualTo(1L).Because("setup: the commit's refold was deferred");
    await Assert.That(await _cutAwaitsSealAsync(conn, inEpoch0)).IsTrue()
      .Because("a cut never runs past a sealed epoch whose fold waits for its deferred refold");
    await Assert.That(await _cutAwaitsSealAsync(conn, inEpoch1)).IsFalse().Because("only the epoch that waits is held");

    await _drainAsync(64);

    await Assert.That(await _cutAwaitsSealAsync(conn, inEpoch0)).IsFalse().Because("drained, the epoch is sealed again");
  }

  // ── helpers ──────────────────────────────────────────────────────────

  private static async Task<Guid> _localStreamAtAsync(NpgsqlConnection conn, long commitSequence) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT stream_id FROM wh_event_store WHERE origin_service_id IS NULL AND commit_sequence = {commitSequence}";
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<bool> _cutAwaitsSealAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT _wh_cut_awaits_seal(ARRAY['{stream}'::uuid], NULL)";
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>One drain through the store's coordinator, with the stale bound of a ten-minute interval.</summary>
  private async Task<SealedEpochRefoldDrain> _drainAsync(int max) {
    await using var ctx = CreateDbContext();
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    return await coordinator.DrainSealedEpochRefoldsAsync(max, _staleAfter);
  }

  private async Task<long> _serviceFactAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    var health = await coordinator.GetIntegrityHealthAsync(8);
    return health.ServiceFacts.Single(f => f.Name == IntegrityHealthFacts.SEALED_EPOCH_REFOLDS_UNDRAINED).Value;
  }

  private static async Task<(bool Healthy, string? Reason)> _serviceHealthAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT healthy, reason FROM wh_integrity_health_report(8, 100) WHERE origin_service_id = '{_zero}'";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetBoolean(0), await reader.IsDBNullAsync(1) ? null : reader.GetString(1));
  }

  /// <summary>Runs <paramref name="write"/> while another transaction holds the epoch's lock, as an in-flight refold
  /// does, then releases it.</summary>
  private async Task<T> _whileTheEpochIsLockedAsync<T>(Guid lane, long epoch, Func<Task<T>> write) {
    await using var holder = await _openAsync();
    await using var tx = await holder.BeginTransactionAsync();
    await _execAsync(holder, $"SELECT pg_advisory_xact_lock(_wh_digest_epoch_lock_key('{lane}', {epoch}))");
    var result = await write();
    await tx.CommitAsync();
    return result;
  }

  /// <summary>A queue entry as a contended commit leaves it, queued the given minutes ago.</summary>
  private static Task _queueAsync(NpgsqlConnection conn, Guid lane, long epoch, int queuedMinutesAgo) =>
    _execAsync(conn,
      "INSERT INTO wh_sealed_epoch_refold_queue (origin_service_id, epoch_id, txid, queued_at) " +
      $"VALUES ('{lane}', {epoch}, {epoch + 1}, NOW() - INTERVAL '{queuedMinutesAgo} minutes')");

  private static Task<long> _queuedEpochsAsync(NpgsqlConnection conn) =>
    _scalarAsync(conn, "SELECT count(DISTINCT (origin_service_id, epoch_id)) FROM wh_sealed_epoch_refold_queue");
}
