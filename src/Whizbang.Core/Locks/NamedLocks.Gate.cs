// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Observability;
using Whizbang.Core.Priority;

namespace Whizbang.Core.Locks;

/// <summary>What a receptor's invocation holds: every grant it runs under, and the ones it acquired itself.</summary>
/// <param name="Grants">The grants (acquired here, re-entered, and carried by its message).</param>
/// <param name="Acquired">The tokens this invocation acquired (compensated if it fails).</param>
/// <docs>fundamentals/locks/named-locks#acquire-then-compensate</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
public sealed record LockInvocation(IReadOnlyList<CarriedGrant> Grants, IReadOnlyList<long> Acquired);

public sealed partial class NamedLocks {
  /// <summary>
  /// The receptor gate (7.1, 7.5): before a receptor of <paramref name="message"/> runs, its fenced steps are checked and
  /// the locks it takes are acquired, all or nothing, with the message's own policy (Wait only when every lock resolves
  /// to Wait). A refusal throws a <see cref="LockContendedException"/>, which every dispatch path ends as a command
  /// refusal. The message's grants (acquired here and carried by its cascade) are attached to it for what it causes.
  /// </summary>
  /// <param name="message">The message.</param>
  /// <param name="envelope">Its envelope, when the path has one.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it holds; null when it neither takes, requires nor carries a lock.</returns>
  /// <docs>fundamentals/locks/named-locks#acquire-then-compensate</docs>
  /// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
  public async Task<LockInvocation?> EnterAsync(object message, IMessageEnvelope? envelope, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(message);
    var carried = LockGrantCarrier.FromHops(envelope?.Hops);
    var uses = LockUseRegistry.For(message.GetType());
    if (uses is null || (uses.Takes.Count == 0 && uses.Requires.Count == 0)) {
      return carried.Count == 0 ? null : _attach(message, new LockInvocation(carried, []));
    }
    var messageId = envelope?.MessageId.Value;
    foreach (var require in uses.Requires) {
      await _requireAsync(message, require, carried, messageId, cancellationToken).ConfigureAwait(false);
    }
    var acquired = new List<long>();
    var grants = new List<CarriedGrant>(carried);
    foreach (var group in uses.Takes.GroupBy(t => t.OperationId?.Invoke(message) ?? messageId
               ?? throw new InvalidOperationException("Message " + TypeNameFormatter.DisplayName(message.GetType())
                 + " takes a lock with no operation id and has no message id; name its OperationId property."))) {
      var takes = group.ToList();
      var requests = takes.ConvertAll(t => _request(t.Definition, t.Key is null ? ScopeKeyFor(t.Definition) : t.Key(message), t.Mode, t.Weight));
      var (contention, wait) = _resolve(takes.Select(t => t.Definition), _sharedContention(takes), takes.Min(t => t.WaitTimeout));
      IReadOnlyList<LockGrant> granted;
      try {
        granted = await _acquireAsync(new Acquire(requests, group.Key, LockHolderKind.Operation, WorkBucket.Standard, messageId, contention, wait),
          cancellationToken).ConfigureAwait(false);
      } catch {
        await _compensateAsync(acquired).ConfigureAwait(false);
        throw;
      }
      acquired.AddRange(granted.Where(g => !g.Reentered).Select(g => g.Token));
      grants.AddRange(granted.Select(g => new CarriedGrant(g.Token, g.LockName, g.OperationId)));
    }
    return _attach(message, new LockInvocation([.. grants.DistinctBy(g => g.Token)], acquired));
  }

  private static LockInvocation _attach(object message, LockInvocation invocation) {
    LockGrantCarrier.Attach(message, invocation.Grants);
    return invocation;
  }

  /// <summary>One contention for a command's takes: a use's own when they agree, else unspecified (each resolves alone).</summary>
  private static LockContention _sharedContention(List<LockTakeUse> takes) =>
    takes.Select(t => t.OnContention).Distinct().Count() == 1 ? takes[0].OnContention : LockContention.Unspecified;

  /// <summary>A fenced step (7.5): its operation must still hold the lock; holding it renews it, losing it refuses.</summary>
  private async Task _requireAsync(object message, LockEndUse require, IReadOnlyList<CarriedGrant> carried, Guid? messageId,
      CancellationToken cancellationToken) {
    var operationId = require.OperationId?.Invoke(message) ?? carried.FirstOrDefault(g => g.LockName == require.Definition.Name)?.OperationId;
    var holdings = operationId is { } op
      ? await _store.HoldingsAsync(new LockFilter(require.Definition.Name, OperationId: op), cancellationToken).ConfigureAwait(false)
      : [];
    var renewed = holdings.Count == 0
      ? new Dictionary<long, DateTimeOffset>()
      : await _store.RenewAsync([.. holdings.Select(h => h.Token)], cancellationToken).ConfigureAwait(false);
    if (renewed.Count > 0) {
      return;
    }
    var where = holdings.Count > 0 ? new KeyRef(holdings[0].LockName, holdings[0].ScopeKey, holdings[0].LockKey) : new KeyRef(require.Definition.Name, "", "");
    throw new LockContendedException(_refusal(where, LockReasons.LOST, "The operation no longer holds the lock this step requires.",
      (operationId, messageId), LockContention.Reject, []));
  }

  /// <summary>
  /// Acquire, then compensate (D6): a receptor that failed gives back every holding its invocation acquired (never one it
  /// re-entered: those belong to an earlier step).
  /// </summary>
  /// <param name="invocation">The invocation.</param>
  /// <returns>A task.</returns>
  /// <docs>fundamentals/locks/named-locks#acquire-then-compensate</docs>
  /// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
  public Task CompensateAsync(LockInvocation invocation) {
    ArgumentNullException.ThrowIfNull(invocation);
    return _compensateAsync(invocation.Acquired);
  }

  private async Task _compensateAsync(IReadOnlyList<long> tokens) {
    if (tokens.Count > 0) {
      _ = await _store.ReleaseTokensAsync(tokens, LockReasons.COMPENSATED, ACTOR, CancellationToken.None).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// An ending (7.2): at the event's PostLifecycle, releases each lock it ends, of the operation its declared property
  /// names, or else of every operation whose grant its cascade carries (D4). Idempotent: a late or repeated ending holds
  /// nothing.
  /// </summary>
  /// <param name="message">The event.</param>
  /// <param name="envelope">Its envelope.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was released.</returns>
  /// <docs>fundamentals/locks/named-locks#release</docs>
  /// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
  public async Task<IReadOnlyList<LockVacancy>> EndAsync(object message, IMessageEnvelope? envelope, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(message);
    if (LockUseRegistry.For(message.GetType()) is not { Releases.Count: > 0 } uses) {
      return [];
    }
    var carried = LockGrantCarrier.GrantsOf(envelope, includeAmbient: false);
    var released = new List<LockVacancy>();
    foreach (var release in uses.Releases) {
      var operations = release.OperationId?.Invoke(message) is { } declared
        ? [declared]
        : carried.Where(g => g.LockName == release.Definition.Name && g.OperationId is not null).Select(g => g.OperationId!.Value).Distinct().ToList();
      foreach (var op in operations) {
        released.AddRange(await _store.ReleaseOperationAsync(op, release.Definition.Name, LockReasons.RELEASED, ACTOR, cancellationToken)
          .ConfigureAwait(false));
      }
    }
    await _publishReleasedAsync(released, cancellationToken).ConfigureAwait(false);
    return released;
  }

  /// <summary>
  /// On the inbox path, a command whose locks resolve to Wait is parked when they are not free (D10): its inbox row moves
  /// onto the waiter of the first blocked key, and on grant it returns to the inbox, re-entering its holding. A free key is
  /// acquired here and re-entered by the receptor. A store that cannot park leaves the command to wait in its receptor.
  /// </summary>
  /// <param name="message">The command.</param>
  /// <param name="envelope">Its envelope (the inbox row's message id).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was parked (the inbox completes nothing for it).</returns>
  /// <docs>fundamentals/locks/waiting#parked-commands</docs>
  /// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
  public async Task<bool> TryParkAsync(object message, IMessageEnvelope envelope, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(message);
    ArgumentNullException.ThrowIfNull(envelope);
    if (!_store.CanPark || LockUseRegistry.For(message.GetType()) is not { Takes.Count: > 0 } uses) {
      return false;
    }
    var messageId = envelope.MessageId.Value;
    var takes = uses.Takes.ToList();
    var (contention, wait) = _resolve(takes.Select(t => t.Definition), _sharedContention(takes), takes.Min(t => t.WaitTimeout));
    if (contention != LockContention.Wait) {
      return false;
    }
    var op = takes[0].OperationId?.Invoke(message) ?? messageId;
    var requests = takes.ConvertAll(t => _request(t.Definition, t.Key is null ? ScopeKeyFor(t.Definition) : t.Key(message), t.Mode, t.Weight));
    var result = await _store.AcquireAsync(new LockAcquireCall(requests, op, LockHolderKind.Operation, _instanceId(), WorkBucket.Standard, messageId),
      cancellationToken).ConfigureAwait(false);
    await PublishVacanciesAsync(result.Vacancies, cancellationToken).ConfigureAwait(false);
    if (result.Outcome != LockAcquireOutcome.Contended) {
      // Granted: the receptor re-enters it. A violation: the receptor's own acquire refuses it the usual way.
      return false;
    }
    var blocked = _firstBlocked(requests, result.Blockers);
    var parked = await _store.ParkAsync(messageId, new LockWaitCall(blocked, op, LockHolderKind.Operation, _instanceId(), WorkBucket.Standard,
      messageId, wait), cancellationToken).ConfigureAwait(false);
    if (parked.Deadlock is { } deadlock) {
      await PublishDeadlockAsync(deadlock, cancellationToken).ConfigureAwait(false);
    }
    if (parked.RequestSeq is { } seq && _options.PublishWaitStarted) {
      await PublishAsync(new LockWaitStarted {
        StreamId = LockEventStreams.For(blocked.Definition.Name, blocked.ScopeKey, blocked.Key),
        LockName = blocked.Definition.Name,
        ScopeKey = blocked.ScopeKey,
        Key = blocked.Key,
        RequestSeq = seq,
        OperationId = op,
        Parked = true,
      }, cancellationToken).ConfigureAwait(false);
    }
    return parked.RequestSeq is not null || parked.Deadlock is not null;
  }
}

/// <summary>What a locally invoked receptor's admission acquired, kept on the invocation's scope until its body runs.</summary>
/// <docs>fundamentals/locks/named-locks#acquire-then-compensate</docs>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Locks/DispatcherLockGateTests.cs</tests>
public sealed class LockInvocationFrame {
  /// <summary>What the invocation holds; null when it takes no lock.</summary>
  public LockInvocation? Held { get; set; }

  /// <summary>Whether the body returned (its acquisitions are kept).</summary>
  public bool Completed { get; set; }
}

/// <summary>
/// A locally invoked receptor's body under its locks (#1390): entered around the body by the generated invocation, which
/// calls <see cref="Complete"/> when the body returns. Disposing restores the grants before it and, when the body did not
/// complete, gives back what its admission acquired (acquire, then compensate). The default value is an empty scope.
/// </summary>
/// <docs>fundamentals/locks/named-locks#acquire-then-compensate</docs>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Locks/DispatcherLockGateTests.cs</tests>
public readonly struct ReceptorLockScope : IAsyncDisposable {
  private readonly LockInvocationFrame? _frame;
  private readonly NamedLocks? _locks;
  private readonly LockGrantCarrier.Scope _grants;

  /// <summary>Enters the body's grants.</summary>
  /// <param name="frame">What the admission acquired.</param>
  /// <param name="locks">The engine.</param>
  public ReceptorLockScope(LockInvocationFrame frame, NamedLocks locks) {
    ArgumentNullException.ThrowIfNull(frame);
    ArgumentNullException.ThrowIfNull(locks);
    _frame = frame;
    _locks = locks;
    _grants = LockGrantCarrier.Enter(frame.Held?.Grants ?? []);
  }

  /// <summary>The body returned: what it acquired is kept.</summary>
  public void Complete() {
    if (_frame is not null) {
      _frame.Completed = true;
    }
  }

  /// <inheritdoc />
  /// <remarks>Not an async method, so the restored grants reach the caller's flow.</remarks>
  public ValueTask DisposeAsync() {
    if (_frame is null) {
      return ValueTask.CompletedTask;
    }
    _grants.Dispose();
    var held = _frame.Held;
    _frame.Held = null;
    return _frame.Completed || held is null ? ValueTask.CompletedTask : new ValueTask(_locks!.CompensateAsync(held));
  }
}
