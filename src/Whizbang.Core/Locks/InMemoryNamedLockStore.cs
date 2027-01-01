// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Priority;

namespace Whizbang.Core.Locks;

/// <summary>
/// The named-lock engine in process memory (#1390): the same rules as the Postgres functions of migration 882, on a
/// <see cref="TimeProvider"/>, for tests and single-process hosts. Nothing survives the process.
/// </summary>
/// <docs>fundamentals/locks/named-locks</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed class InMemoryNamedLockStore : INamedLockStore {
  private const int MAX_CYCLE_DEPTH = 16;
  private static readonly TimeSpan _defaultPickup = TimeSpan.FromSeconds(30);

  private readonly Lock _gate = new();
  private readonly TimeProvider _time;
  private readonly Dictionary<(string Name, string Scope, string Key), (LockKind Kind, int Permits)> _keys = [];
  private readonly SortedDictionary<long, Holding> _holdings = [];
  private readonly SortedDictionary<long, Waiter> _waiters = [];
  private readonly List<(long Token, DateTimeOffset VacatedAt, string Reason)> _history = [];
  private readonly List<Guid> _grantedParked = [];
  private long _sequence;
  private string? _epoch;

  /// <summary>Creates the store.</summary>
  /// <param name="timeProvider">Its clock.</param>
  public InMemoryNamedLockStore(TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    _time = timeProvider;
  }

  /// <summary>
  /// Whether live work carries a grant (D3), given its token and when it was acquired; the store has no work tables of its
  /// own, so a host or a test says. Null: nothing carries any grant.
  /// </summary>
  public Func<long, DateTimeOffset, bool>? CarriedBy { get; set; }

  /// <summary>
  /// Whether it parks inbox commands (false by default: it keeps no inbox, so a parked command would come back only through
  /// <see cref="TakeGrantedParked"/>, which a host must then re-dispatch itself).
  /// </summary>
  public bool CanPark { get; set; }

  /// <summary>Whether a session holder's instance is alive; null: every instance is.</summary>
  public Func<Guid, bool>? InstanceAlive { get; set; }

  /// <summary>A copy of the history rows written so far, oldest first: token and reason.</summary>
  /// <returns>The rows, copied under the store's lock.</returns>
  public IReadOnlyList<(long Token, string Reason)> GetHistory() {
    lock (_gate) {
      return [.. _history.Select(h => (h.Token, h.Reason))];
    }
  }

  /// <summary>Takes the parked commands granted since the last call (the in-process re-dispatcher), in request order.</summary>
  /// <returns>Their message ids.</returns>
  public IReadOnlyList<Guid> TakeGrantedParked() {
    lock (_gate) {
      var taken = _grantedParked.ToList();
      _grantedParked.Clear();
      return taken;
    }
  }

  /// <inheritdoc />
  public Task<LockAcquireResult> AcquireAsync(LockAcquireCall acquire, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(acquire);
    foreach (var request in acquire.Requests) {
      request.Validate();
    }
    lock (_gate) {
      return Task.FromResult(_acquire(acquire));
    }
  }

  private LockAcquireResult _acquire(LockAcquireCall acquire) {
    var now = _time.GetUtcNow();
    var vacancies = new List<LockVacancy>();
    var blockers = new List<LockBlocker>();
    var plan = new List<(LockRequest Request, Holding? Reenter)>();
    var outcome = LockAcquireOutcome.Granted;
    foreach (var request in acquire.Requests.OrderBy(r => r.Definition.Name, StringComparer.Ordinal)
               .ThenBy(r => r.ScopeKey, StringComparer.Ordinal).ThenBy(r => r.Key, StringComparer.Ordinal)) {
      var key = _key(request);
      vacancies.AddRange(_clearVoid(key, now));
      _grantWaiters(key, now, _defaultPickup);
      var (judged, reenter) = _judge(acquire.OperationId, request, key, blockers);
      if (judged == LockAcquireOutcome.Granted) {
        plan.Add((request, reenter));
      }
      outcome = _worst(outcome, judged);
    }
    if (outcome != LockAcquireOutcome.Granted) {
      return new LockAcquireResult(outcome, [], blockers, vacancies);
    }
    var grants = new List<LockGrant>();
    foreach (var (request, reenter) in plan) {
      grants.Add(reenter is null ? _grantNew(acquire, request, now) : _reenter(reenter, request.Lease, now));
    }
    return new LockAcquireResult(LockAcquireOutcome.Granted, grants, [], vacancies);
  }

  /// <summary>One key of an acquire: re-entry (or the upgrade refusal), the order rule, then fit and FIFO.</summary>
  private (LockAcquireOutcome Outcome, Holding? Reenter) _judge(Guid? operationId, LockRequest request, (string Name, string Scope, string Key) key,
      List<LockBlocker> blockers) {
    if (operationId is { } op && _holdingsOf(key).FirstOrDefault(h => h.OperationId == op) is { } existing) {
      if (existing.Mode == LockMode.Shared && request.EffectiveMode == LockMode.Exclusive) {
        blockers.Add(existing.AsBlocker());
        return (LockAcquireOutcome.UpgradeRefused, null);
      }
      return (LockAcquireOutcome.Granted, existing);
    }
    var higher = operationId is { } holder
      ? _holdings.Values.Where(h => h.OperationId == holder && h.Order > request.Definition.Order).ToList()
      : [];
    if (higher.Count > 0) {
      blockers.AddRange(higher.Select(h => h.AsBlocker()));
      return (LockAcquireOutcome.OrderViolation, null);
    }
    if (_fits(key, request.EffectiveMode, request.Weight, operationId) && !_queued(key).Any()) {
      return (LockAcquireOutcome.Granted, null);
    }
    blockers.AddRange(_othersOf(key, operationId).Select(h => h.AsBlocker()));
    blockers.AddRange(_queued(key).Select(w => w.AsBlocker()));
    return (LockAcquireOutcome.Contended, null);
  }

  private static LockGrant _reenter(Holding holding, TimeSpan lease, DateTimeOffset now) {
    if (holding.HolderKind != LockHolderKind.OperatingMode && now + lease > holding.LeaseExpiresAt) {
      holding.LeaseExpiresAt = now + lease;
    }
    return holding.AsGrant(reentered: true);
  }

  private LockGrant _grantNew(LockAcquireCall acquire, LockRequest request, DateTimeOffset now) {
    var holding = _hold(_key(request), new HoldArgs(request.EffectiveMode, request.Weight, request.Definition.Order, acquire.HolderKind,
      acquire.OperationId, acquire.InstanceId, acquire.Priority, request.Lease, acquire.MessageId), now);
    holding.SagaName = acquire.SagaName;
    holding.SagaId = acquire.SagaId;
    return holding.AsGrant(reentered: false);
  }

  private static LockAcquireOutcome _worst(LockAcquireOutcome held, LockAcquireOutcome next) => next > held ? next : held;

  /// <inheritdoc />
  public Task<IReadOnlyList<LockVacancy>> ReleaseTokensAsync(IReadOnlyList<long> tokens, string reason, string actor, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(tokens);
    lock (_gate) {
      return Task.FromResult<IReadOnlyList<LockVacancy>>(_release(tokens, reason));
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, string? lockName, string reason, string actor, CancellationToken cancellationToken) {
    lock (_gate) {
      var tokens = _holdings.Values.Where(h => h.OperationId == operationId && (lockName is null || h.Name == lockName)).Select(h => h.Token).ToList();
      return Task.FromResult<IReadOnlyList<LockVacancy>>(_release(tokens, reason));
    }
  }

  private List<LockVacancy> _release(IReadOnlyList<long> tokens, string reason) {
    var now = _time.GetUtcNow();
    var released = new List<LockVacancy>();
    foreach (var token in tokens.Distinct()) {
      if (_vacate(token, reason, now) is { } holding) {
        released.Add(holding.AsVacancy(reason));
      }
    }
    foreach (var key in released.Select(v => (v.LockName, v.ScopeKey, v.LockKey)).Distinct()) {
      _grantWaiters(key, now, _defaultPickup);
    }
    return released;
  }

  /// <inheritdoc />
  public Task<IReadOnlyDictionary<long, DateTimeOffset>> RenewAsync(IReadOnlyList<long> tokens, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(tokens);
    lock (_gate) {
      var now = _time.GetUtcNow();
      var renewed = new Dictionary<long, DateTimeOffset>();
      foreach (var token in tokens) {
        if (_holdings.TryGetValue(token, out var holding) && holding.HolderKind != LockHolderKind.OperatingMode && _holds(holding, now)) {
          holding.LeaseExpiresAt = now + holding.Lease;
          renewed[token] = holding.LeaseExpiresAt;
        }
      }
      return Task.FromResult<IReadOnlyDictionary<long, DateTimeOffset>>(renewed);
    }
  }

  /// <inheritdoc />
  public Task<int> RenewOperationAsync(Guid operationId, CancellationToken cancellationToken) {
    lock (_gate) {
      var now = _time.GetUtcNow();
      var renewed = 0;
      foreach (var holding in _holdings.Values.Where(h => h.OperationId == operationId && h.HolderKind != LockHolderKind.OperatingMode && _holds(h, now))) {
        holding.LeaseExpiresAt = now + holding.Lease;
        renewed++;
      }
      return Task.FromResult(renewed);
    }
  }

  /// <inheritdoc />
  public Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken) {
    lock (_gate) {
      return Task.FromResult(_holdings.TryGetValue(token, out var holding) && _holds(holding, _time.GetUtcNow()));
    }
  }

  /// <inheritdoc />
  public Task<LockEnqueueResult> EnqueueAsync(LockWaitCall wait, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(wait);
    wait.Request.Validate();
    lock (_gate) {
      return Task.FromResult(_enqueue(wait, parked: false));
    }
  }

  /// <inheritdoc />
  public Task<LockEnqueueResult> ParkAsync(Guid messageId, LockWaitCall wait, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(wait);
    wait.Request.Validate();
    lock (_gate) {
      return Task.FromResult(_enqueue(wait with { MessageId = messageId }, parked: true));
    }
  }

  /// <summary>Queues a waiter without the enqueue's deadlock check: how a test forms a cycle only the periodic scan sees.</summary>
  internal long EnqueueUnchecked(LockWaitCall call) {
    lock (_gate) {
      return _addWaiter(call, parked: false, _time.GetUtcNow()).RequestSeq;
    }
  }

  private LockEnqueueResult _enqueue(LockWaitCall call, bool parked) {
    var now = _time.GetUtcNow();
    var waiter = _addWaiter(call, parked, now);
    var key = waiter.KeyOf;
    _clearVoid(key, now);
    _grantWaiters(key, now, _defaultPickup);
    if (waiter.GrantedToken is null && call.OperationId is { } op && _cycle(op) is { } cycle) {
      var deadlock = _resolveVictim(cycle, now);
      var still = _waiters.GetValueOrDefault(waiter.RequestSeq);
      return new LockEnqueueResult(still?.RequestSeq, still?.GrantedToken, deadlock);
    }
    return new LockEnqueueResult(waiter.RequestSeq, waiter.GrantedToken, null);
  }

  private Waiter _addWaiter(LockWaitCall call, bool parked, DateTimeOffset now) {
    var (name, scope, key) = _key(call.Request);
    var waiter = new Waiter {
      RequestSeq = ++_sequence,
      Name = name,
      Scope = scope,
      Key = key,
      Mode = call.Request.EffectiveMode,
      OperationId = call.OperationId,
      Parked = parked,
      InstanceId = call.InstanceId,
      Priority = call.Priority,
      RequestedAt = now,
      Deadline = now + call.Wait,
      Permits = call.Request.Weight,
      Order = call.Request.Definition.Order,
      HolderKind = call.HolderKind,
      Lease = call.Request.Lease,
      MessageId = call.MessageId,
    };
    _waiters[waiter.RequestSeq] = waiter;
    return waiter;
  }

  /// <inheritdoc />
  public Task<LockPickup> PickupAsync(long requestSeq, CancellationToken cancellationToken) {
    lock (_gate) {
      if (!_waiters.TryGetValue(requestSeq, out var waiter)) {
        return Task.FromResult(new LockPickup(LockPickupState.Gone, null, null));
      }
      if (waiter.GrantedToken is not { } token) {
        return Task.FromResult(new LockPickup(LockPickupState.Pending, null, null));
      }
      _waiters.Remove(requestSeq);
      return Task.FromResult(new LockPickup(LockPickupState.Granted, token, _holdings.GetValueOrDefault(token)?.LeaseExpiresAt));
    }
  }

  /// <inheritdoc />
  public Task<bool> AbandonWaitAsync(long requestSeq, string reason, CancellationToken cancellationToken) {
    lock (_gate) {
      if (!_waiters.Remove(requestSeq, out var waiter)) {
        return Task.FromResult(false);
      }
      if (waiter.GrantedToken is { } token) {
        _release([token], reason);
      } else {
        _grantWaiters(waiter.KeyOf, _time.GetUtcNow(), _defaultPickup);
      }
      return Task.FromResult(true);
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockRefusedWait>> CancelWaitsAsync(Guid operationId, CancellationToken cancellationToken) {
    lock (_gate) {
      var now = _time.GetUtcNow();
      var canceled = _waiters.Values.Where(w => w.OperationId == operationId && w.GrantedToken is null).ToList();
      foreach (var waiter in canceled) {
        _waiters.Remove(waiter.RequestSeq);
        _grantWaiters(waiter.KeyOf, now, _defaultPickup);
      }
      return Task.FromResult<IReadOnlyList<LockRefusedWait>>([.. canceled.Select(w => w.AsRefused(LockReasons.CANCELED))]);
    }
  }

  /// <inheritdoc />
  public Task<LockReapResult> ReapAsync(int batch, TimeSpan pickup, CancellationToken cancellationToken) {
    lock (_gate) {
      var now = _time.GetUtcNow();
      var holdings = new List<LockVacancy>();
      foreach (var holding in _holdings.Values.Where(h => h.HolderKind != LockHolderKind.OperatingMode && _voidReason(h, now) is not null)
                 .OrderBy(h => h.LeaseExpiresAt).Take(batch).ToList()) {
        // The void reason only chooses the candidates; the one rule judges each.
        var reason = _standing(holding, now);
        if (reason == CARRIED) {
          holding.LeaseExpiresAt = now + holding.Lease;
          holdings.Add(holding.AsVacancy(LockReasons.RENEWED));
          continue;
        }
        _vacate(holding.Token, reason, now);
        _grantWaiters(holding.KeyOf, now, pickup);
        holdings.Add(holding.AsVacancy(reason));
      }
      // A pickup window is set only when an unparked waiter is granted, so having one past is a lapsed hand-off.
      foreach (var waiter in _waiters.Values.Where(w => w.PickupExpiresAt <= now)
                 .Take(batch).ToList()) {
        _waiters.Remove(waiter.RequestSeq);
        if (_vacate(waiter.GrantedToken!.Value, LockReasons.STUCK_WAITER, now) is { } holding) {
          holdings.Add(holding.AsVacancy(LockReasons.STUCK_WAITER));
        }
        _grantWaiters(waiter.KeyOf, now, pickup);
      }
      var waits = new List<LockRefusedWait>();
      foreach (var waiter in _waiters.Values.Where(w => w.GrantedToken is null && w.Deadline <= now).OrderBy(w => w.Deadline).Take(batch).ToList()) {
        _waiters.Remove(waiter.RequestSeq);
        _grantWaiters(waiter.KeyOf, now, pickup);
        waits.Add(waiter.AsRefused(LockReasons.TIMEOUT));
      }
      return Task.FromResult(new LockReapResult(holdings, waits));
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockDeadlock>> FindDeadlocksAsync(int limit, CancellationToken cancellationToken) {
    lock (_gate) {
      var now = _time.GetUtcNow();
      var found = new List<LockDeadlock>();
      foreach (var op in _waiters.Values.Where(w => w.GrantedToken is null && w.OperationId is not null).Select(w => w.OperationId!.Value).Distinct().ToList()) {
        if (found.Count >= limit) {
          break;
        }
        if (_cycle(op) is { } cycle) {
          found.Add(_resolveVictim(cycle, now));
        }
      }
      return Task.FromResult<IReadOnlyList<LockDeadlock>>(found);
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockHoldingInfo>> HoldingsAsync(LockFilter filter, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(filter);
    lock (_gate) {
      return Task.FromResult<IReadOnlyList<LockHoldingInfo>>([.. _holdings.Values
        .Where(h => _matches(filter, h.Name, h.Scope, h.Key, h.OperationId)).Select(h => h.AsInfo())]);
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockWaiterInfo>> WaitersAsync(LockFilter filter, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(filter);
    lock (_gate) {
      return Task.FromResult<IReadOnlyList<LockWaiterInfo>>([.. _waiters.Values
        .Where(w => _matches(filter, w.Name, w.Scope, w.Key, w.OperationId)).Select(w => w.AsInfo())]);
    }
  }

  private static bool _matches(LockFilter filter, string name, string scope, string key, Guid? operationId) =>
    (filter.LockName is null || filter.LockName == name) && (filter.ScopeKey is null || filter.ScopeKey == scope)
    && (filter.Key is null || filter.Key == key) && (filter.OperationId is not { } op || operationId == op);

  /// <inheritdoc />
  public Task<int> PurgeAsync(TimeSpan historyRetention, int batch, CancellationToken cancellationToken) {
    lock (_gate) {
      var cutoff = _time.GetUtcNow() - historyRetention;
      var old = _history.Where(h => h.VacatedAt < cutoff).Take(batch).ToList();
      foreach (var row in old) {
        _history.Remove(row);
      }
      var idle = _keys.Keys.Where(k => !_holdingsOf(k).Any() && !_waiters.Values.Any(w => w.KeyOf == k)).Take(batch).ToList();
      foreach (var key in idle) {
        _keys.Remove(key);
      }
      return Task.FromResult(old.Count + idle.Count);
    }
  }

  /// <inheritdoc />
  public Task<LockFailoverResult> CheckFailoverAsync(string epoch, TimeSpan suspectWindow, long tokenGap, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
    lock (_gate) {
      if (_epoch is null || _epoch == epoch) {
        _epoch = epoch;
        return Task.FromResult(new LockFailoverResult(false, []));
      }
      _epoch = epoch;
      _sequence += tokenGap;
      var since = _time.GetUtcNow() - suspectWindow;
      var suspects = _holdings.Values.Where(h => h.HolderKind != LockHolderKind.OperatingMode && h.AcquiredAt >= since).ToList();
      foreach (var holding in suspects) {
        holding.FailoverSuspect = true;
      }
      return Task.FromResult(new LockFailoverResult(true, [.. suspects.Select(h => h.AsVacancy("failover_suspect"))]));
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockDefinitionDrift>> DefinitionDriftAsync(IReadOnlyList<LockDefinition> definitions, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(definitions);
    lock (_gate) {
      var drift = new List<LockDefinitionDrift>();
      foreach (var definition in definitions.OrderBy(d => d.Name, StringComparer.Ordinal)) {
        foreach (var stored in _keys.Where(k => k.Key.Name == definition.Name && (k.Value.Kind != definition.Kind || k.Value.Permits != definition.Permits))
                   .GroupBy(k => k.Value)) {
          drift.Add(new LockDefinitionDrift(definition.Name, stored.Key.Kind, stored.Key.Permits, stored.Count(),
            _holdings.Values.Count(h => h.Name == definition.Name)));
        }
      }
      return Task.FromResult<IReadOnlyList<LockDefinitionDrift>>(drift);
    }
  }

  // ---------------------------------------------------------------------------------------------------------------
  // The rules, one per SQL helper of migration 882.
  // ---------------------------------------------------------------------------------------------------------------

  /// <summary>_wh_lock_key: the key's row, taking the caller's definition (D13: a change applies at once).</summary>
  private (string Name, string Scope, string Key) _key(LockRequest request) {
    var key = (request.Definition.Name, request.ScopeKey, request.Key);
    _keys[key] = (request.Definition.Kind, request.Definition.Permits);
    return key;
  }

  private IEnumerable<Holding> _holdingsOf((string Name, string Scope, string Key) key) =>
    _holdings.Values.Where(h => h.Name == key.Name && h.Scope == key.Scope && h.Key == key.Key);

  /// <summary>The key's holdings of every holder but <paramref name="operationId"/> (all of them for no operation).</summary>
  private IEnumerable<Holding> _othersOf((string Name, string Scope, string Key) key, Guid? operationId) =>
    operationId is { } op ? _holdingsOf(key).Where(h => h.OperationId != op) : _holdingsOf(key);

  private IEnumerable<Waiter> _queued((string Name, string Scope, string Key) key) =>
    _waiters.Values.Where(w => w.GrantedToken is null && w.Name == key.Name && w.Scope == key.Scope && w.Key == key.Key);

  /// <summary>_wh_lock_fits: the kind's compatibility rule against other operations' holdings.</summary>
  private bool _fits((string Name, string Scope, string Key) key, LockMode mode, int weight, Guid? operationId) {
    var (kind, permits) = _keys[key];
    var others = _othersOf(key, operationId).ToList();
    return kind switch {
      LockKind.Semaphore => others.Sum(h => h.Permits) + weight <= permits,
      LockKind.ReadWrite when mode == LockMode.Shared => others.TrueForAll(h => h.Mode == LockMode.Shared),
      _ => others.Count == 0,
    };
  }

  /// <summary>_wh_lock_standing's verdict for a holding within its lease (or the operating mode's).</summary>
  private const string HELD = "held";

  /// <summary>_wh_lock_standing's verdict for a holding whose lease ran out while live work still carries its grant.</summary>
  private const string CARRIED = "carried";

  /// <summary>
  /// _wh_lock_standing, the one rule for whether a holding holds (#3152): <see cref="HELD"/>, <see cref="CARRIED"/> (its
  /// lease ran out but live work carries its grant: it holds, and the reaper or a takeover renews it), or the reason it no
  /// longer holds. The fence, the renewals, the takeover and the reaper all ask it.
  /// </summary>
  private string _standing(Holding holding, DateTimeOffset now) {
    var reason = _voidReason(holding, now);
    if (reason is null) {
      return HELD;
    }
    return reason == LockReasons.EXPIRED && holding.HolderKind is LockHolderKind.Operation or LockHolderKind.Saga
      && CarriedBy?.Invoke(holding.Token, holding.AcquiredAt) == true ? CARRIED : reason;
  }

  /// <summary>wh_lock_is_held: whether the one rule says a holding holds (within its lease, or carried).</summary>
  private bool _holds(Holding holding, DateTimeOffset now) => _standing(holding, now) is HELD or CARRIED;

  /// <summary>_wh_lock_void_reason: why a holding no longer holds by its lease and its holder, or null.</summary>
  private string? _voidReason(Holding holding, DateTimeOffset now) => holding.HolderKind switch {
    LockHolderKind.OperatingMode => null,
    LockHolderKind.Session when holding.InstanceId is { } instance && InstanceAlive?.Invoke(instance) == false => LockReasons.HOLDER_DEAD,
    _ => holding.LeaseExpiresAt <= now ? LockReasons.EXPIRED : null,
  };

  /// <summary>_wh_lock_clear_void: takes over the key's void holdings (renewing those live work carries), as the one rule judges each.</summary>
  private List<LockVacancy> _clearVoid((string Name, string Scope, string Key) key, DateTimeOffset now) {
    var vacated = new List<LockVacancy>();
    foreach (var holding in _holdingsOf(key).ToList()) {
      var reason = _standing(holding, now);
      if (reason == HELD) {
        continue;
      }
      if (reason == CARRIED) {
        holding.LeaseExpiresAt = now + holding.Lease;
        vacated.Add(holding.AsVacancy(LockReasons.RENEWED));
        continue;
      }
      _vacate(holding.Token, reason, now);
      vacated.Add(holding.AsVacancy(reason));
    }
    return vacated;
  }

  /// <summary>_wh_lock_vacate: deletes a holding and writes its history.</summary>
  private Holding? _vacate(long token, string reason, DateTimeOffset now) {
    if (!_holdings.Remove(token, out var holding)) {
      return null;
    }
    _history.Add((token, now, reason));
    return holding;
  }

  /// <summary>What a new holding is granted with.</summary>
  private readonly record struct HoldArgs(
      LockMode Mode, int Weight, int Order, LockHolderKind HolderKind, Guid? OperationId, Guid? InstanceId, WorkBucket Priority, TimeSpan Lease,
      Guid? MessageId);

  /// <summary>_wh_lock_hold: one holding with a fresh token.</summary>
  private Holding _hold((string Name, string Scope, string Key) key, HoldArgs args, DateTimeOffset now) {
    var holding = new Holding {
      Token = ++_sequence,
      Name = key.Name,
      Scope = key.Scope,
      Key = key.Key,
      Mode = args.Mode,
      HolderKind = args.HolderKind,
      OperationId = args.OperationId,
      InstanceId = args.InstanceId,
      Priority = args.Priority,
      Permits = args.Weight,
      Order = args.Order,
      AcquiredAt = now,
      Lease = args.Lease,
      LeaseExpiresAt = now + args.Lease,
      MessageId = args.MessageId,
    };
    _holdings[holding.Token] = holding;
    return holding;
  }

  /// <summary>_wh_lock_grant_waiters: FIFO hand-off until a waiter does not fit (no barging past a heavy one).</summary>
  private void _grantWaiters((string Name, string Scope, string Key) key, DateTimeOffset now, TimeSpan pickup) {
    foreach (var waiter in _queued(key).ToList()) {
      if (!_fits(key, waiter.Mode, waiter.Permits, waiter.OperationId)) {
        return;
      }
      var token = waiter.OperationId is { } op ? _holdingsOf(key).FirstOrDefault(h => h.OperationId == op)?.Token : null;
      token ??= _hold(key, new HoldArgs(waiter.Mode, waiter.Permits, waiter.Order, waiter.HolderKind, waiter.OperationId, waiter.InstanceId,
        waiter.Priority, waiter.Lease, waiter.MessageId), now).Token;
      waiter.GrantedToken = token;
      if (waiter.Parked) {
        _waiters.Remove(waiter.RequestSeq);
        _grantedParked.Add(waiter.MessageId!.Value);
      } else {
        waiter.PickupExpiresAt = now + pickup;
      }
    }
  }

  /// <summary>_wh_lock_cycle: the wait-for cycle through an operation, or null.</summary>
  private List<Guid>? _cycle(Guid start) {
    var edges = new Dictionary<Guid, HashSet<Guid>>();
    foreach (var waiter in _waiters.Values.Where(w => w.GrantedToken is null && w.OperationId is not null)) {
      var from = waiter.OperationId!.Value;
      if (!edges.TryGetValue(from, out var targets)) {
        targets = [];
        edges[from] = targets;
      }
      foreach (var holding in _holdingsOf(waiter.KeyOf).Where(h => h.OperationId is { } o && o != from)) {
        targets.Add(holding.OperationId!.Value);
      }
      foreach (var ahead in _queued(waiter.KeyOf).Where(e => e.RequestSeq < waiter.RequestSeq && e.OperationId is { } o && o != from)) {
        targets.Add(ahead.OperationId!.Value);
      }
    }
    return _walk(edges, start, [start]);
  }

  private static List<Guid>? _walk(Dictionary<Guid, HashSet<Guid>> edges, Guid start, List<Guid> path) {
    if (path.Count > MAX_CYCLE_DEPTH || !edges.TryGetValue(path[^1], out var next)) {
      return null;
    }
    foreach (var node in next.Order()) {
      if (node == start) {
        return [.. path, start];
      }
      if (path.Contains(node)) {
        continue;
      }
      if (_walk(edges, start, [.. path, node]) is { } found) {
        return found;
      }
    }
    return null;
  }

  /// <summary>_wh_lock_resolve_victim: the least urgent, then youngest, operation loses its waits and its cycle holdings.</summary>
  private LockDeadlock _resolveVictim(List<Guid> cycle, DateTimeOffset now) {
    var members = cycle.Distinct().ToList();
    var victim = members
      .Select(op => (
        Op: op,
        Bucket: _holdings.Values.Where(h => h.OperationId == op).Select(h => (int)h.Priority)
          .Concat(_waiters.Values.Where(w => w.OperationId == op).Select(w => (int)w.Priority)).DefaultIfEmpty(0).Max(),
        Age: _holdings.Values.Where(h => h.OperationId == op).Select(h => h.Token)
          .Concat(_waiters.Values.Where(w => w.OperationId == op).Select(w => w.RequestSeq)).DefaultIfEmpty(long.MaxValue).Min()))
      .OrderByDescending(m => m.Bucket).ThenByDescending(m => m.Age).First().Op;
    var refused = _waiters.Values.Where(w => w.OperationId == victim && w.GrantedToken is null).ToList();
    foreach (var waiter in refused) {
      _waiters.Remove(waiter.RequestSeq);
    }
    var released = new List<LockVacancy>();
    foreach (var holding in _holdings.Values.Where(h => h.OperationId == victim
               && _queued(h.KeyOf).Any(w => w.OperationId is { } o && members.Contains(o))).ToList()) {
      _vacate(holding.Token, LockReasons.DEADLOCK_VICTIM, now);
      _grantWaiters(holding.KeyOf, now, _defaultPickup);
      released.Add(holding.AsVacancy(LockReasons.DEADLOCK_VICTIM));
    }
    foreach (var waiter in refused) {
      _grantWaiters(waiter.KeyOf, now, _defaultPickup);
    }
    return new LockDeadlock(cycle, victim, released, [.. refused.Select(w => w.AsRefused(LockReasons.DEADLOCK))]);
  }

  private sealed class Holding {
    public long Token { get; init; }
    public required string Name { get; init; }
    public required string Scope { get; init; }
    public required string Key { get; init; }
    public LockMode Mode { get; init; }
    public LockHolderKind HolderKind { get; init; }
    public Guid? OperationId { get; init; }
    public Guid? InstanceId { get; init; }
    public WorkBucket Priority { get; init; }
    public int Permits { get; init; }
    public int Order { get; init; }
    public DateTimeOffset AcquiredAt { get; init; }
    public TimeSpan Lease { get; init; }
    public DateTimeOffset LeaseExpiresAt { get; set; }
    public Guid? MessageId { get; init; }
    public bool FailoverSuspect { get; set; }
    public string? SagaName { get; set; }
    public Guid? SagaId { get; set; }
    public (string Name, string Scope, string Key) KeyOf => (Name, Scope, Key);

    public LockGrant AsGrant(bool reentered) => new(Token, Name, Scope, Key, Mode, OperationId, reentered, LeaseExpiresAt);

    public LockBlocker AsBlocker() => new(Name, Scope, Key, Token, OperationId, Mode, LeaseExpiresAt, Queued: false);

    public LockVacancy AsVacancy(string reason) => new(Token, Name, Scope, Key, OperationId, HolderKind, reason);

    public LockHoldingInfo AsInfo() => new(Token, Name, Scope, Key, Mode, HolderKind, OperationId, InstanceId, Priority, Permits, Order,
      AcquiredAt, LeaseExpiresAt, MessageId, FailoverSuspect);
  }

  private sealed class Waiter {
    public long RequestSeq { get; init; }
    public required string Name { get; init; }
    public required string Scope { get; init; }
    public required string Key { get; init; }
    public LockMode Mode { get; init; }
    public Guid? OperationId { get; init; }
    public bool Parked { get; init; }
    public Guid? InstanceId { get; init; }
    public WorkBucket Priority { get; init; }
    public DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset Deadline { get; init; }
    public int Permits { get; init; }
    public int Order { get; init; }
    public LockHolderKind HolderKind { get; init; }
    public TimeSpan Lease { get; init; }
    public Guid? MessageId { get; init; }
    public long? GrantedToken { get; set; }
    public DateTimeOffset? PickupExpiresAt { get; set; }
    public (string Name, string Scope, string Key) KeyOf => (Name, Scope, Key);

    public LockBlocker AsBlocker() => new(Name, Scope, Key, RequestSeq, OperationId, Mode, Deadline, Queued: true);

    public LockRefusedWait AsRefused(string reason) => new(RequestSeq, Name, Scope, Key, OperationId, Parked ? MessageId : null, null, Parked, reason);

    public LockWaiterInfo AsInfo() => new(RequestSeq, Name, Scope, Key, Mode, OperationId, Parked, Priority, Permits, RequestedAt, Deadline,
      GrantedToken, Parked ? MessageId : null);
  }
}
