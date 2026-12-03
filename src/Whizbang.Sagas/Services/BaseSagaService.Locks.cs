// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core.Locks;

namespace Whizbang.Sagas.Services;

// The locks a saga holds (#1390, 5): its [HoldsLock<T>] declarations, registered by the lock generator under the saga's
// name. The run's id is the operation for every one of them.
public abstract partial class BaseSagaService<TInit, TItemsDispatched, TItemStarted, TItemCompleted, TItemFailed, TCompleted, TReset, THookStarted, THookCompleted> {
  /// <summary>The saga's lifetime locks.</summary>
  private List<SagaLockUse> _lifetimeLocks() => [.. SagaLockRegistry.For(_sagaName).Where(static u => u.IsLifetime)];

  /// <summary>The lock engine; a saga that declares locks in a host without one is a misconfiguration, stated.</summary>
  private NamedLocks _locks() => _options.Locks ?? throw new InvalidOperationException(
    "Saga '" + _sagaName + "' holds named locks ([HoldsLock]), but its SagaOptions have no lock engine. Register the saga with "
    + "AddWhizbangSagas (or AddSagaService) in a host that called AddWhizbang, which registers the lock engine.");

  /// <summary>
  /// Acquires the run's lifetime locks before its initiation event (5.1): all or nothing, refusing (or waiting, when every
  /// lock resolves to Wait) on contention. A redelivered initiation re-enters what the run already holds.
  /// </summary>
  private async Task<IReadOnlyList<LockGrant>> _acquireLifetimeLocksAsync(SagaContext ctx, CancellationToken cancellationToken) {
    var lifetime = _lifetimeLocks();
    return lifetime.Count == 0
      ? []
      : await _locks().AcquireSagaLocksAsync(_sagaName, ctx.SagaId, ctx.EntityId, lifetime, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Gives back what a failed initiation newly acquired (a re-entered holding stays with the run).</summary>
  private async Task _compensateLocksAsync(IReadOnlyList<LockGrant> grants) {
    if (grants.Count > 0) {
      await _locks().CompensateSagaLocksAsync(grants, CancellationToken.None).ConfigureAwait(false);
    }
  }

  /// <summary>Acquires the step-range locks that start at <paramref name="hookName"/> (5.2), before its started event.</summary>
  private async Task<IReadOnlyList<LockGrant>> _acquireRangeLocksAsync(SagaContext ctx, string hookName, CancellationToken cancellationToken) {
    var starting = SagaLockRegistry.For(_sagaName).Where(u => u.FromStep == hookName).ToList();
    return starting.Count == 0
      ? []
      : await _locks().AcquireSagaLocksAsync(_sagaName, ctx.SagaId, ctx.EntityId, starting, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Releases the step-range locks a hook ends: the ranges through it once it completed, or every range when it failed
  /// (a failed hook ends the range it is in).
  /// </summary>
  private async Task _releaseRangeLocksAsync(SagaContext ctx, string hookName, bool failed) {
    var ending = SagaLockRegistry.For(_sagaName).Where(u => !u.IsLifetime && (failed || u.ThroughStep == hookName)).ToList();
    if (ending.Count > 0) {
      _ = await _locks().ReleaseSagaLocksAsync(ctx.SagaId, ending, failed ? LockReasons.COMPENSATED : LockReasons.RELEASED, CancellationToken.None)
        .ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Releases everything the run holds once its ending is decided (5.1); idempotent. A failed release does not fail the
  /// ending: it is logged, and the holdings' leases run out (no tick renews a final run), so the reaper frees them.
  /// </summary>
  private async Task _releaseRunLocksAsync(SagaContext ctx) {
    if (SagaLockRegistry.For(_sagaName).Count == 0) {
      return;
    }
    try {
      _ = await _locks().ReleaseSagaLocksAsync(ctx.SagaId, null, LockReasons.SAGA_ENDED, CancellationToken.None).ConfigureAwait(false);
    } catch (Exception ex) {
      LogLockReleaseFailed(_logger, _sagaName, ctx.SagaId, ex);
    }
  }

  /// <summary>
  /// The watchdog's look at the run's lifetime locks (5.3): a tick that saw progress renews them; a lock the run no longer
  /// holds and cannot take back is lost, and a lost lock whose rule is <see cref="SagaLockLoss.Rollback"/> cancels the run,
  /// so its compensation runs. The tick then goes on as usual: a canceled run's next tick finds it final.
  /// </summary>
  private async Task _keepLocksAsync(SagaContext ctx, bool progressed, CancellationToken cancellationToken) {
    var lifetime = _lifetimeLocks();
    if (lifetime.Count == 0) {
      return;
    }
    var lost = await _locks().KeepSagaLocksAsync(_sagaName, ctx.SagaId, ctx.EntityId, lifetime, progressed, cancellationToken).ConfigureAwait(false);
    foreach (var use in lost) {
      LogLockLost(_logger, _sagaName, ctx.SagaId, use.Definition.Name, use.OnLost, null);
    }
    var fatal = lost.Where(static u => u.OnLost == SagaLockLoss.Rollback).Select(static u => u.Definition.Name).ToList();
    if (fatal.Count > 0) {
      _ = await CancelSagaAsync(ctx, "lost lock " + string.Join(", ", fatal), cancellationToken).ConfigureAwait(false);
    }
  }

  [LoggerMessage(EventId = 15, Level = LogLevel.Error, Message = "Could not release the locks of {SagaName} {SagaId} after its ending was decided; the run still ended, and its holdings are freed once their leases run out")]
  private static partial void LogLockReleaseFailed(ILogger logger, string SagaName, Guid SagaId, Exception exception);

  [LoggerMessage(EventId = 14, Level = LogLevel.Warning, Message = "{SagaName} {SagaId} lost lock {LockName}, which another holder took; its loss rule is {OnLost}")]
  private static partial void LogLockLost(ILogger logger, string SagaName, Guid SagaId, string LockName, SagaLockLoss OnLost, Exception? exception);
}
