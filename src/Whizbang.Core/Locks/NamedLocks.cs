// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core.Async;
using Whizbang.Core.Observability;
using Whizbang.Core.Priority;
using Whizbang.Core.Security;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Locks;

/// <summary>A key an explicit acquire asks for.</summary>
/// <param name="Definition">The lock.</param>
/// <param name="Key">The key.</param>
/// <param name="Mode">Shared or exclusive (read-write locks only).</param>
/// <param name="Weight">The permits it takes of a semaphore.</param>
/// <docs>fundamentals/locks/named-locks#the-explicit-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
public sealed record LockUse(LockDefinition Definition, string Key, LockMode Mode = LockMode.Exclusive, int Weight = 1);

/// <summary>What one explicit acquire does on contention, and with what weight and priority.</summary>
/// <docs>fundamentals/locks/named-locks#contention</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
public sealed record LockAcquireOptions {
  /// <summary>This use's contention (3.1); unspecified defers to the definition, then the service.</summary>
  public LockContention OnContention { get; init; }

  /// <summary>This use's wait timeout.</summary>
  public TimeSpan? WaitTimeout { get; init; }

  /// <summary>Shared or exclusive (read-write locks only).</summary>
  public LockMode Mode { get; init; } = LockMode.Exclusive;

  /// <summary>The permits it takes of a semaphore (D12).</summary>
  public int Permits { get; init; } = 1;

  /// <summary>The bucket a deadlock victim is chosen by.</summary>
  public WorkBucket Priority { get; init; } = WorkBucket.Standard;
}

/// <summary>
/// A session holding (4.5): held while its holder keeps it alive. <see cref="Lost"/> fires the moment the holder can no
/// longer be sure it holds (a renewal refused, or the local deadline passed without one), before another instance can be
/// granted the key. Disposing releases it at once.
/// </summary>
/// <docs>fundamentals/locks/session-locks</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
public interface ILockSession : IAsyncDisposable {
  /// <summary>The fencing token.</summary>
  long Token { get; }

  /// <summary>The lock.</summary>
  string LockName { get; }

  /// <summary>The key.</summary>
  string Key { get; }

  /// <summary>Fires when the holding is lost.</summary>
  CancellationToken Lost { get; }
}

/// <summary>
/// The application's named-lock API (#1390): explicit acquire and release for keys known only after loading state,
/// fencing, session locks for process-owned work, and canceling an operation's waits. Declarative uses
/// (<see cref="TakesLockAttribute{TLock}"/> and the others) run through the same engine.
/// </summary>
/// <docs>fundamentals/locks/named-locks#the-explicit-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
public interface ILocks {
  /// <summary>Acquires one key for an operation (re-entry by operation returns its holding).</summary>
  /// <typeparam name="TLock">The lock.</typeparam>
  /// <param name="key">The key.</param>
  /// <param name="operationId">The operation.</param>
  /// <param name="options">The use's options.</param>
  /// <param name="cancellationToken">Cancellation token; a canceled wait gives up its place.</param>
  /// <returns>The grant.</returns>
  /// <exception cref="LockContendedException">Refused (contended, timed out, or a deadlock victim).</exception>
  /// <exception cref="LockOrderViolationException">The operation holds a higher-ordered lock, or the key shared.</exception>
  Task<LockGrant> AcquireAsync<TLock>(string key, Guid operationId, LockAcquireOptions? options = null, CancellationToken cancellationToken = default)
    where TLock : IOperationLock;

  /// <summary>Acquires several keys for an operation, all or nothing.</summary>
  /// <param name="uses">The keys.</param>
  /// <param name="operationId">The operation.</param>
  /// <param name="options">The call's options (its contention and timeout apply to the whole call).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The grants.</returns>
  Task<IReadOnlyList<LockGrant>> AcquireAsync(IReadOnlyList<LockUse> uses, Guid operationId, LockAcquireOptions? options = null,
    CancellationToken cancellationToken = default);

  /// <summary>Releases an operation's holding of one lock; not held releases nothing.</summary>
  /// <typeparam name="TLock">The lock.</typeparam>
  /// <param name="operationId">The operation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was released.</returns>
  Task<IReadOnlyList<LockVacancy>> ReleaseAsync<TLock>(Guid operationId, CancellationToken cancellationToken = default) where TLock : IOperationLock;

  /// <summary>Releases every holding of an operation.</summary>
  /// <param name="operationId">The operation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was released.</returns>
  Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, CancellationToken cancellationToken = default);

  /// <summary>Whether a token is a current, valid holding (application fencing).</summary>
  /// <param name="token">The token.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it holds.</returns>
  Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken = default);

  /// <summary>Acquires a session lock for this process (4.5).</summary>
  /// <typeparam name="TLock">The lock (a session lock: an operation-bound lock does not compile here).</typeparam>
  /// <param name="key">The key.</param>
  /// <param name="options">The use's options.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The session; dispose it to release.</returns>
  Task<ILockSession> AcquireSessionAsync<TLock>(string key, LockAcquireOptions? options = null, CancellationToken cancellationToken = default)
    where TLock : ISessionLock;

  /// <summary>Cancels an operation's pending waits; each parked command among them is refused with reason canceled.</summary>
  /// <param name="operationId">The operation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The waits canceled.</returns>
  Task<IReadOnlyList<LockRefusedWait>> CancelWaitAsync(Guid operationId, CancellationToken cancellationToken = default);
}

/// <summary>Where lock events go: the dispatcher (published like any event) and the application's observers.</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public interface ILockEventSink {
  /// <summary>Publishes one lock event.</summary>
  /// <param name="lockEvent">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken);
}

/// <summary>
/// The named-lock engine's runtime (#1390): <see cref="ILocks"/>, the receptor gate the dispatch paths call (acquire,
/// then compensate; fenced steps; releases at the ending's PostLifecycle), and the lock events.
/// </summary>
/// <docs>fundamentals/locks/named-locks</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
public sealed partial class NamedLocks : ILocks {
  private const string ACTOR = "lock-engine";

  private readonly INamedLockStore _store;
  private readonly LockOptions _options;
  private readonly TimeProvider _time;
  private readonly Func<Guid> _instanceId;
  private readonly Func<ISignalBus?> _signalBus;
  private readonly ILockEventSink _events;
  private readonly ILogger _logger;
  private readonly Lock _wakeGate = new();
  private readonly System.Collections.Concurrent.ConcurrentDictionary<WakeSignal, byte> _waiting = new();
  private ISignalSubscription? _subscription;

  /// <summary>Creates the runtime.</summary>
  /// <param name="store">The engine's storage.</param>
  /// <param name="options">The settings.</param>
  /// <param name="timeProvider">The clock (waits and session deadlines).</param>
  /// <param name="instanceId">This instance's id.</param>
  /// <param name="signalBus">Where a release wakes local waiters; resolving nothing leaves them to poll.</param>
  /// <param name="events">Where lock events go.</param>
  /// <param name="logger">The logger.</param>
  public NamedLocks(INamedLockStore store, LockOptions options, TimeProvider timeProvider, Func<Guid> instanceId, Func<ISignalBus?> signalBus,
      ILockEventSink events, ILogger<NamedLocks> logger) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(instanceId);
    ArgumentNullException.ThrowIfNull(signalBus);
    ArgumentNullException.ThrowIfNull(events);
    ArgumentNullException.ThrowIfNull(logger);
    _store = store;
    _options = options;
    _time = timeProvider;
    _instanceId = instanceId;
    _signalBus = signalBus;
    _events = events;
    _logger = logger;
  }

  /// <summary>The settings.</summary>
  public LockOptions Options => _options;

  /// <summary>The storage.</summary>
  public INamedLockStore Store => _store;

  // ---------------------------------------------------------------------------------------------------------------
  // ILocks
  // ---------------------------------------------------------------------------------------------------------------

  /// <inheritdoc />
  public async Task<LockGrant> AcquireAsync<TLock>(string key, Guid operationId, LockAcquireOptions? options = null,
      CancellationToken cancellationToken = default) where TLock : IOperationLock {
    options ??= new LockAcquireOptions();
    var grants = await AcquireAsync([new LockUse(TLock.Definition, key, options.Mode, options.Permits)], operationId, options, cancellationToken)
      .ConfigureAwait(false);
    return grants[0];
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockGrant>> AcquireAsync(IReadOnlyList<LockUse> uses, Guid operationId, LockAcquireOptions? options = null,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(uses);
    if (uses.Count == 0) {
      throw new ArgumentException("An acquire names at least one key.", nameof(uses));
    }
    options ??= new LockAcquireOptions();
    var requests = uses.Select(u => _request(u.Definition, u.Key, u.Mode, u.Weight)).ToList();
    var (contention, wait) = _resolve(uses.Select(u => u.Definition), options.OnContention, options.WaitTimeout);
    return _acquireAsync(new Acquire(requests, operationId, LockHolderKind.Operation, options.Priority, null, contention, wait), cancellationToken);
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockVacancy>> ReleaseAsync<TLock>(Guid operationId, CancellationToken cancellationToken = default) where TLock : IOperationLock =>
    _releaseAsync(operationId, TLock.Definition.Name, cancellationToken);

  /// <inheritdoc />
  public Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, CancellationToken cancellationToken = default) =>
    _releaseAsync(operationId, null, cancellationToken);

  private async Task<IReadOnlyList<LockVacancy>> _releaseAsync(Guid operationId, string? lockName, CancellationToken cancellationToken) {
    var released = await _store.ReleaseOperationAsync(operationId, lockName, LockReasons.RELEASED, ACTOR, cancellationToken).ConfigureAwait(false);
    await _publishReleasedAsync(released, cancellationToken).ConfigureAwait(false);
    return released;
  }

  /// <inheritdoc />
  public Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken = default) => _store.IsHeldAsync(token, cancellationToken);

  /// <inheritdoc />
  public async Task<ILockSession> AcquireSessionAsync<TLock>(string key, LockAcquireOptions? options = null, CancellationToken cancellationToken = default)
      where TLock : ISessionLock {
    options ??= new LockAcquireOptions();
    var definition = TLock.Definition;
    var request = _request(definition, key, LockMode.Exclusive, 1);
    var (contention, wait) = _resolve([definition], options.OnContention, options.WaitTimeout);
    var grants = await _acquireAsync(new Acquire([request], null, LockHolderKind.Session, options.Priority, null, contention, wait), cancellationToken)
      .ConfigureAwait(false);
    return new LockSession(this, grants[0], request.Lease);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockRefusedWait>> CancelWaitAsync(Guid operationId, CancellationToken cancellationToken = default) {
    var canceled = await _store.CancelWaitsAsync(operationId, cancellationToken).ConfigureAwait(false);
    foreach (var wait in canceled) {
      await PublishAsync(_refusal(new KeyRef(wait.LockName, wait.ScopeKey, wait.LockKey), LockReasons.CANCELED, "The wait was canceled.",
        (wait.OperationId, wait.MessageId), LockContention.Wait, []), cancellationToken).ConfigureAwait(false);
    }
    return canceled;
  }

  // ---------------------------------------------------------------------------------------------------------------
  // The engine's one acquire: all or nothing, waiting key by key when the policy is Wait.
  // ---------------------------------------------------------------------------------------------------------------

  private sealed record Acquire(
      IReadOnlyList<LockRequest> Requests, Guid? OperationId, LockHolderKind HolderKind, WorkBucket Priority, Guid? MessageId,
      LockContention Contention, TimeSpan Wait) {
    /// <summary>The saga that holds them, for a saga's holdings.</summary>
    public string? SagaName { get; init; }
  }

  private async Task<IReadOnlyList<LockGrant>> _acquireAsync(Acquire acquire, CancellationToken cancellationToken) {
    var deadline = _time.GetUtcNow() + acquire.Wait;
    var waited = new List<long>();
    try {
      while (true) {
        var call = new LockAcquireCall(acquire.Requests, acquire.OperationId, acquire.HolderKind, _instanceId(), acquire.Priority, acquire.MessageId,
          acquire.SagaName, acquire.SagaName is null ? null : acquire.OperationId);
        var result = await _store.AcquireAsync(call, cancellationToken).ConfigureAwait(false);
        await PublishVacanciesAsync(result.Vacancies, cancellationToken).ConfigureAwait(false);
        switch (result.Outcome) {
          case LockAcquireOutcome.Granted:
            var grants = result.Grants.Select(g => waited.Contains(g.Token) ? g with { Reentered = false } : g).ToList();
            await _publishAcquiredAsync(grants, cancellationToken).ConfigureAwait(false);
            return grants;
          case LockAcquireOutcome.OrderViolation:
          case LockAcquireOutcome.UpgradeRefused:
            throw new LockOrderViolationException(_violation(acquire, result));
        }
        var blocked = _firstBlocked(acquire.Requests, result.Blockers);
        if (acquire.Contention != LockContention.Wait) {
          throw new LockContendedException(_refusal(blocked, LockReasons.CONTENDED, "The key is held or queued.", acquire, result.Blockers));
        }
        var token = await _waitAsync(acquire, blocked, deadline, cancellationToken).ConfigureAwait(false);
        if (acquire.OperationId is null) {
          // A session's holding is its own token; there is nothing to re-enter.
          var holding = (await _store.HoldingsAsync(new LockFilter(blocked.Definition.Name, blocked.ScopeKey, blocked.Key), cancellationToken)
            .ConfigureAwait(false)).First(h => h.Token == token);
          return [new LockGrant(token, holding.LockName, holding.ScopeKey, holding.LockKey, holding.Mode, null, false, holding.LeaseExpiresAt)];
        }
        waited.Add(token);
      }
    } catch when (waited.Count > 0) {
      // A failed multi-key wait gives back what it waited for (acquire, then compensate).
      _ = await _store.ReleaseTokensAsync(waited, LockReasons.COMPENSATED, ACTOR, CancellationToken.None).ConfigureAwait(false);
      throw;
    }
  }

  private static string _violation(Acquire acquire, LockAcquireResult result) => result.Outcome == LockAcquireOutcome.UpgradeRefused
    ? "Operation " + acquire.OperationId + " holds " + result.Blockers[0].LockName + " key " + result.Blockers[0].LockKey
      + " shared and asked for it exclusively; a shared holding is never upgraded (release it first)."
    : "Operation " + acquire.OperationId + " holds " + string.Join(", ", result.Blockers.Select(b => b.LockName))
      + ", whose Order is above " + string.Join(", ", acquire.Requests.Select(r => r.Definition.Name + " (" + r.Definition.Order + ")"))
      + "; a later step may only take a lock with a higher Order than every lock its operation holds.";

  private static LockRequest _firstBlocked(IReadOnlyList<LockRequest> requests, IReadOnlyList<LockBlocker> blockers) =>
    requests.FirstOrDefault(r => blockers.Any(b => b.LockName == r.Definition.Name && b.ScopeKey == r.ScopeKey && b.LockKey == r.Key)) ?? requests[0];

  private async Task<long> _waitAsync(Acquire acquire, LockRequest request, DateTimeOffset deadline, CancellationToken cancellationToken) {
    _ensureSubscribed();
    var (requestSeq, alreadyGranted) = await _enqueueAsync(acquire, request, deadline, cancellationToken).ConfigureAwait(false);
    if (alreadyGranted is { } granted) {
      return granted;
    }
    var signal = new WakeSignal();
    _ = _waiting.TryAdd(signal, 0);
    using var wakes = new WakeSet(_time, cancellationToken);
    _ = wakes.Add(signal);
    try {
      while (true) {
        signal.Consume();
        var pickup = await _store.PickupAsync(requestSeq, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (_ended(pickup, now, deadline, request, acquire) is { } token) {
          return token;
        }
        if (now >= deadline) {
          _ = await _store.AbandonWaitAsync(requestSeq, LockReasons.TIMEOUT, CancellationToken.None).ConfigureAwait(false);
          throw new LockContendedException(_refusal(request, LockReasons.TIMEOUT, "The wait timed out.", acquire, []));
        }
        // The wake set stops only when the token is canceled, so a stopped wake is a canceled wait.
        _ = await wakes.WaitAsync(deadline - now < _options.WaitPollInterval ? deadline - now : _options.WaitPollInterval).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
      }
    } catch (OperationCanceledException) {
      _ = await _store.AbandonWaitAsync(requestSeq, LockReasons.CANCELED, CancellationToken.None).ConfigureAwait(false);
      throw;
    } finally {
      _ = _waiting.TryRemove(signal, out _);
    }
  }

  /// <summary>Queues the waiter; a deadlock found on the way is published, and its victim being this request refuses it.</summary>
  private async Task<(long RequestSeq, long? Granted)> _enqueueAsync(Acquire acquire, LockRequest request, DateTimeOffset deadline,
      CancellationToken cancellationToken) {
    var remaining = deadline - _time.GetUtcNow();
    var enqueued = await _store.EnqueueAsync(new LockWaitCall(request, acquire.OperationId, acquire.HolderKind, _instanceId(), acquire.Priority,
      acquire.MessageId, remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1)), cancellationToken).ConfigureAwait(false);
    if (enqueued.Deadlock is { } deadlock) {
      await PublishDeadlockAsync(deadlock, cancellationToken).ConfigureAwait(false);
    }
    if (enqueued.RequestSeq is not { } seq) {
      throw new LockDeadlockException(_refusal(request, LockReasons.DEADLOCK, "The request was a deadlock's victim.", acquire, []));
    }
    if (_options.PublishWaitStarted) {
      await PublishAsync(new LockWaitStarted {
        StreamId = LockEventStreams.For(request.Definition.Name, request.ScopeKey, request.Key),
        LockName = request.Definition.Name,
        ScopeKey = request.ScopeKey,
        Key = request.Key,
        RequestSeq = seq,
        OperationId = acquire.OperationId,
        Parked = false,
      }, cancellationToken).ConfigureAwait(false);
    }
    if (enqueued.GrantedToken is null) {
      return (seq, null);
    }
    var pickup = await _store.PickupAsync(seq, cancellationToken).ConfigureAwait(false);
    return (seq, pickup.Token);
  }

  /// <summary>A poll's end: the token when granted, a refusal when the waiter is gone, null while it still waits.</summary>
  private static long? _ended(LockPickup pickup, DateTimeOffset now, DateTimeOffset deadline, LockRequest request, Acquire acquire) =>
    pickup.State switch {
      LockPickupState.Granted => pickup.Token,
      LockPickupState.Gone when now >= deadline =>
        throw new LockContendedException(_refusal(request, LockReasons.TIMEOUT, "The wait timed out.", acquire, [])),
      LockPickupState.Gone => throw new LockDeadlockException(_refusal(request, LockReasons.DEADLOCK, "The request was a deadlock's victim.", acquire, [])),
      _ => null,
    };

  /// <summary>Wakes every local waiter to poll at once: a holding was released somewhere.</summary>
  public void WakeWaiters() {
    foreach (var signal in _waiting.Keys) {
      signal.Set();
    }
  }

  private void _ensureSubscribed() {
    if (_subscription is not null || _signalBus() is not { IsConfigured: true } bus) {
      return;
    }
    lock (_wakeGate) {
      _subscription ??= bus.Subscribe<LockReleasedSignal>(_ => {
        WakeWaiters();
        return ValueTask.CompletedTask;
      });
    }
  }

  // ---------------------------------------------------------------------------------------------------------------
  // Requests, scope, policy and refusals.
  // ---------------------------------------------------------------------------------------------------------------

  private LockRequest _request(LockDefinition definition, string key, LockMode mode, int weight) =>
    new LockRequest(definition, ScopeKeyFor(definition), key, mode, weight, _options.LeaseFor(definition)).Validate();

  /// <summary>The scope a definition's keys take now: '' for a global lock, the tenant otherwise.</summary>
  /// <param name="definition">The definition.</param>
  /// <returns>The scope key.</returns>
  /// <exception cref="InvalidOperationException">A tenant-scoped lock with no tenant in scope: it fails closed.</exception>
  public static string ScopeKeyFor(LockDefinition definition) {
    ArgumentNullException.ThrowIfNull(definition);
    if (definition.Scope == LockScope.Global) {
      return "";
    }
    var tenant = ScopeContextAccessor.CurrentTenantId ?? ScopeContextAccessor.CurrentContext?.Scope.TenantId;
    return string.IsNullOrWhiteSpace(tenant)
      ? throw new InvalidOperationException(
        "Lock '" + definition.Name + "' is scoped by tenant and no tenant is in scope; it fails closed. Declare it Scope = LockScope.Global if "
        + "its keys are shared by every tenant.")
      : tenant;
  }

  /// <summary>
  /// The policy of a call over several locks (3.1): Wait only when every lock resolves to Wait, otherwise Reject; the wait
  /// is the shortest of theirs.
  /// </summary>
  private (LockContention Contention, TimeSpan Wait) _resolve(IEnumerable<LockDefinition> definitions, LockContention useContention, TimeSpan? useTimeout) {
    var resolved = definitions.Select(d => _options.Resolve(d, useContention, useTimeout)).ToList();
    return (resolved.TrueForAll(r => r.Contention == LockContention.Wait) ? LockContention.Wait : LockContention.Reject, resolved.Min(r => r.Wait));
  }

  /// <summary>A locked key: its lock, scope and key.</summary>
  private readonly record struct KeyRef(string LockName, string ScopeKey, string Key);

  private static LockRequestRefused _refusal(LockRequest request, string reason, string text, Acquire acquire, IReadOnlyList<LockBlocker> blockers) =>
    _refusal(new KeyRef(request.Definition.Name, request.ScopeKey, request.Key), reason, text, (acquire.OperationId, acquire.MessageId),
      acquire.Contention, [.. blockers.Where(b => b.OperationId is not null).Select(b => b.OperationId!.Value).Distinct()]);

  private static LockRequestRefused _refusal(KeyRef key, string reason, string text, (Guid? Operation, Guid? Message) who,
      LockContention contention, IReadOnlyList<Guid> blockers) => new() {
        StreamId = LockEventStreams.For(key.LockName, key.ScopeKey, key.Key),
        LockName = key.LockName,
        ScopeKey = key.ScopeKey,
        Key = key.Key,
        Code = "lock-" + reason,
        Reason = "Lock '" + key.LockName + "' key '" + key.Key + "': " + text,
        OperationId = who.Operation,
        MessageId = who.Message,
        OnContention = contention,
        Blockers = blockers,
      };

  // ---------------------------------------------------------------------------------------------------------------
  // Events.
  // ---------------------------------------------------------------------------------------------------------------

  /// <summary>Publishes a lock event, best effort: a failure is logged and never fails the caller.</summary>
  /// <param name="lockEvent">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken) {
    try {
      await _events.PublishAsync(lockEvent, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogPublishFailed(_logger, ex, TypeNameFormatter.DisplayName(lockEvent.GetType()), lockEvent.LockName, lockEvent.Key);
    }
  }

  /// <summary>Publishes <see cref="LockExpired"/> and <see cref="LockLost"/> for holdings that ended without their holder.</summary>
  /// <param name="vacancies">The vacancies (renewals are skipped).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async Task PublishVacanciesAsync(IReadOnlyList<LockVacancy> vacancies, CancellationToken cancellationToken) {
    foreach (var vacancy in vacancies.Where(v => !v.Renewed)) {
      var stream = LockEventStreams.For(vacancy.LockName, vacancy.ScopeKey, vacancy.LockKey);
      if (vacancy.Reason == LockReasons.EXPIRED) {
        await PublishAsync(new LockExpired {
          StreamId = stream,
          LockName = vacancy.LockName,
          ScopeKey = vacancy.ScopeKey,
          Key = vacancy.LockKey,
          Token = vacancy.Token,
          OperationId = vacancy.OperationId,
        }, cancellationToken).ConfigureAwait(false);
      }
      await PublishAsync(new LockLost {
        StreamId = stream,
        LockName = vacancy.LockName,
        ScopeKey = vacancy.ScopeKey,
        Key = vacancy.LockKey,
        Token = vacancy.Token,
        OperationId = vacancy.OperationId,
        Reason = vacancy.Reason,
      }, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>Publishes a broken deadlock: <see cref="LockDeadlockDetected"/>, the victim's losses, and its parked refusals.</summary>
  /// <param name="deadlock">The deadlock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async Task PublishDeadlockAsync(LockDeadlock deadlock, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(deadlock);
    var where = deadlock.Released.Select(r => (r.LockName, r.ScopeKey, r.LockKey))
      .Concat(deadlock.RefusedWaits.Select(w => (w.LockName, w.ScopeKey, w.LockKey))).FirstOrDefault(("", "", ""));
    await PublishAsync(new LockDeadlockDetected {
      StreamId = where.Item1.Length == 0 ? Guid.Empty : LockEventStreams.For(where.Item1, where.Item2, where.Item3),
      LockName = where.Item1,
      ScopeKey = where.Item2,
      Key = where.Item3,
      Cycle = deadlock.Cycle,
      Victim = deadlock.Victim,
    }, cancellationToken).ConfigureAwait(false);
    await PublishVacanciesAsync(deadlock.Released, cancellationToken).ConfigureAwait(false);
    await PublishRefusedWaitsAsync([.. deadlock.RefusedWaits.Where(w => w.Parked)], cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Publishes the refusal of each parked command whose wait ended without a grant.</summary>
  /// <param name="waits">The waits.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public async Task PublishRefusedWaitsAsync(IReadOnlyList<LockRefusedWait> waits, CancellationToken cancellationToken) {
    foreach (var wait in waits.Where(w => w.Parked)) {
      await PublishAsync(_refusal(new KeyRef(wait.LockName, wait.ScopeKey, wait.LockKey), wait.Reason,
        "The parked command's wait ended: " + wait.Reason + ".", (wait.OperationId, wait.MessageId), LockContention.Wait, []),
        cancellationToken).ConfigureAwait(false);
    }
  }

  private async Task _publishAcquiredAsync(IReadOnlyList<LockGrant> grants, CancellationToken cancellationToken) {
    if (!_options.PublishAcquired) {
      return;
    }
    foreach (var grant in grants.Where(g => !g.Reentered)) {
      await PublishAsync(new LockAcquired {
        StreamId = LockEventStreams.For(grant.LockName, grant.ScopeKey, grant.LockKey),
        LockName = grant.LockName,
        ScopeKey = grant.ScopeKey,
        Key = grant.LockKey,
        Token = grant.Token,
        OperationId = grant.OperationId,
      }, cancellationToken).ConfigureAwait(false);
    }
  }

  private async Task _publishReleasedAsync(IReadOnlyList<LockVacancy> released, CancellationToken cancellationToken) {
    if (!_options.PublishReleased) {
      return;
    }
    foreach (var vacancy in released) {
      await PublishAsync(new LockReleased {
        StreamId = LockEventStreams.For(vacancy.LockName, vacancy.ScopeKey, vacancy.LockKey),
        LockName = vacancy.LockName,
        ScopeKey = vacancy.ScopeKey,
        Key = vacancy.LockKey,
        Token = vacancy.Token,
        OperationId = vacancy.OperationId,
        Reason = vacancy.Reason,
      }, cancellationToken).ConfigureAwait(false);
    }
  }

  // ---------------------------------------------------------------------------------------------------------------
  // Sessions.
  // ---------------------------------------------------------------------------------------------------------------

  /// <summary>
  /// A session holding's handle: renews on a timer at a third of the lease (on this process's monotonic clock), and fires
  /// <see cref="Lost"/> when a renewal is refused or when its local deadline (the last confirmed renewal plus the lease,
  /// less a sixth for safety) passes without one, so the holder stops before the database could grant a successor.
  /// </summary>
  private sealed class LockSession : ILockSession {
    private readonly NamedLocks _locks;
    private readonly TimeSpan _lease;
    private readonly CancellationTokenSource _lost = new();
    private readonly ITimer _timer;
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private long _deadline;
    private int _disposed;

    public LockSession(NamedLocks locks, LockGrant grant, TimeSpan lease) {
      _locks = locks;
      _lease = lease;
      Token = grant.Token;
      LockName = grant.LockName;
      Key = grant.LockKey;
      _deadline = _deadlineFrom(locks._time.GetTimestamp());
      var period = lease / 3;
      _timer = locks._time.CreateTimer(static state => _ = ((LockSession)state!).TickAsync(), this, period, period);
    }

    public long Token { get; }

    public string LockName { get; }

    public string Key { get; }

    public CancellationToken Lost => _lost.Token;

    private long _deadlineFrom(long timestamp) => timestamp + (long)((_lease - (_lease / 6)).TotalSeconds * _locks._time.TimestampFrequency);

    /// <summary>One keepalive: renew; a refusal, or a deadline passed without a confirmed renewal, loses the holding.</summary>
    internal async Task TickAsync() {
      if (Volatile.Read(ref _disposed) != 0 || _lost.IsCancellationRequested || !await _renewing.WaitAsync(0, CancellationToken.None).ConfigureAwait(false)) {
        return;
      }
      try {
        var attemptedAt = _locks._time.GetTimestamp();
        var renewed = await _locks._store.RenewAsync([Token], CancellationToken.None).ConfigureAwait(false);
        if (renewed.ContainsKey(Token)) {
          Volatile.Write(ref _deadline, _deadlineFrom(attemptedAt));
          return;
        }
        _lose(LockReasons.EXPIRED);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // A transient failure keeps trying; only the local deadline gives up.
        LogRenewFailed(_locks._logger, ex, LockName, Key);
        if (_locks._time.GetTimestamp() >= Volatile.Read(ref _deadline)) {
          _lose("connection_lost");
        }
      } finally {
        _renewing.Release();
      }
    }

    private void _lose(string reason) {
      LogSessionLost(_locks._logger, LockName, Key, Token, reason);
      _lost.Cancel();
    }

    public async ValueTask DisposeAsync() {
      if (Interlocked.Exchange(ref _disposed, 1) != 0) {
        return;
      }
      await _timer.DisposeAsync().ConfigureAwait(false);
      _ = await _locks._store.ReleaseTokensAsync([Token], LockReasons.SESSION_ENDED, ACTOR, CancellationToken.None).ConfigureAwait(false);
      _lost.Dispose();
      _renewing.Dispose();
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Locks: publishing {Event} for lock {LockName} key {Key} failed")]
  static partial void LogPublishFailed(ILogger logger, Exception exception, string @event, string lockName, string key);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Locks: renewing session lock {LockName} key {Key} failed; retrying until its local deadline")]
  static partial void LogRenewFailed(ILogger logger, Exception exception, string lockName, string key);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Locks: session lock {LockName} key {Key} (token {Token}) was lost: {Reason}")]
  static partial void LogSessionLost(ILogger logger, string lockName, string key, long token, string reason);
}
