// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Priority;

namespace Whizbang.Core.Locks;

public sealed partial class NamedLocks {
  /// <summary>
  /// Acquires a saga run's locks, all or nothing, with the run's id as the operation (5.1, 5.2): Wait only when every
  /// lock resolves to Wait, otherwise a refusal (<see cref="LockContendedException"/>) the initiating receptor ends as any
  /// command refusal. A redelivered initiation or hook re-enters what the run holds.
  /// </summary>
  /// <param name="sagaName">The saga.</param>
  /// <param name="sagaId">The run (the operation).</param>
  /// <param name="entityId">The run's entity (the default key).</param>
  /// <param name="uses">The locks.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The grants; none when <paramref name="uses"/> is empty.</returns>
  /// <docs>fundamentals/locks/sagas#lifetime-locks</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
  public async Task<IReadOnlyList<LockGrant>> AcquireSagaLocksAsync(string sagaName, Guid sagaId, Guid entityId, IReadOnlyList<SagaLockUse> uses,
      CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    ArgumentNullException.ThrowIfNull(uses);
    if (uses.Count == 0) {
      return [];
    }
    var requests = uses.Select(u => _request(u.Definition, _sagaKey(u, sagaId, entityId), u.Mode, u.Weight)).ToList();
    var contention = uses.Select(u => u.OnContention).Distinct().Count() == 1 ? uses[0].OnContention : LockContention.Unspecified;
    var (resolved, wait) = _resolve(uses.Select(u => u.Definition), contention, uses.Min(u => u.WaitTimeout));
    return await _acquireAsync(new Acquire(requests, sagaId, LockHolderKind.Saga, WorkBucket.Standard, null, resolved, wait) { SagaName = sagaName },
      cancellationToken).ConfigureAwait(false);
  }

  private static string _sagaKey(SagaLockUse use, Guid sagaId, Guid entityId) => use.Key switch {
    SagaLockKey.SagaId => sagaId.ToString("D"),
    // The scope column already carries the tenant (or nothing, for a global lock), so one key per scope is a constant.
    SagaLockKey.Scope => "*",
    _ => entityId.ToString("D"),
  };

  /// <summary>Releases a saga run's holdings of the given locks (or of every lock), each idempotently.</summary>
  /// <param name="sagaId">The run.</param>
  /// <param name="uses">The locks; null for every lock the run holds.</param>
  /// <param name="reason">Why.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was released.</returns>
  /// <docs>fundamentals/locks/sagas#lifetime-locks</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
  public async Task<IReadOnlyList<LockVacancy>> ReleaseSagaLocksAsync(Guid sagaId, IReadOnlyList<SagaLockUse>? uses, string reason,
      CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    var released = new List<LockVacancy>();
    if (uses is null) {
      released.AddRange(await _store.ReleaseOperationAsync(sagaId, null, reason, ACTOR, cancellationToken).ConfigureAwait(false));
    } else {
      foreach (var name in uses.Select(u => u.Definition.Name).Distinct()) {
        released.AddRange(await _store.ReleaseOperationAsync(sagaId, name, reason, ACTOR, cancellationToken).ConfigureAwait(false));
      }
    }
    await _publishReleasedAsync(released, cancellationToken).ConfigureAwait(false);
    return released;
  }

  /// <summary>Gives back what a failed saga step newly acquired; a re-entered holding stays with the run.</summary>
  /// <param name="grants">What the step's acquire returned.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was released.</returns>
  /// <docs>fundamentals/locks/sagas#lifetime-locks</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
  public async Task<IReadOnlyList<LockVacancy>> CompensateSagaLocksAsync(IReadOnlyList<LockGrant> grants, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(grants);
    var tokens = grants.Where(static g => !g.Reentered).Select(static g => g.Token).ToList();
    if (tokens.Count == 0) {
      return [];
    }
    var released = await _store.ReleaseTokensAsync(tokens, LockReasons.COMPENSATED, ACTOR, cancellationToken).ConfigureAwait(false);
    await _publishReleasedAsync(released, cancellationToken).ConfigureAwait(false);
    return released;
  }

  /// <summary>
  /// The watchdog's look at a run's lifetime locks (5.3): renews the run's holdings when it made progress, takes back a
  /// lifetime lock it no longer holds when nobody else has it (a lease that ran out with no contender is not a loss), and
  /// names those it could not take back (another holder has it, or taking it now would break the order rule).
  /// </summary>
  /// <param name="sagaName">The saga.</param>
  /// <param name="sagaId">The run.</param>
  /// <param name="entityId">The run's entity.</param>
  /// <param name="lifetime">The run's lifetime locks.</param>
  /// <param name="progressed">Whether the run made progress since the last tick (only progress renews).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lifetime locks the run lost.</returns>
  /// <docs>fundamentals/locks/sagas#watchdog</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
  public async Task<IReadOnlyList<SagaLockUse>> KeepSagaLocksAsync(string sagaName, Guid sagaId, Guid entityId, IReadOnlyList<SagaLockUse> lifetime,
      bool progressed, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(lifetime);
    if (progressed) {
      _ = await _store.RenewOperationAsync(sagaId, cancellationToken).ConfigureAwait(false);
    }
    var now = _time.GetUtcNow();
    var held = (await _store.HoldingsAsync(new LockFilter(OperationId: sagaId), cancellationToken).ConfigureAwait(false))
      .Where(h => h.LeaseExpiresAt > now).Select(static h => h.LockName).ToHashSet(StringComparer.Ordinal);
    var lost = new List<SagaLockUse>();
    foreach (var use in lifetime.Where(u => !held.Contains(u.Definition.Name))) {
      try {
        _ = await AcquireSagaLocksAsync(sagaName, sagaId, entityId, [use with { OnContention = LockContention.Reject }], cancellationToken)
          .ConfigureAwait(false);
      } catch (Exception ex) when (ex is LockContendedException or LockOrderViolationException) {
        lost.Add(use);
      }
    }
    return lost;
  }
}
