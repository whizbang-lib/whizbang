// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Locks;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Locks;

[LockDefinition("test-exclusive", Order = 10, Scope = LockScope.Global)]
public sealed partial class TestExclusiveLock;

[LockDefinition("test-read-write", Kind = LockKind.ReadWrite, Order = 20, Scope = LockScope.Global)]
public sealed partial class TestReadWriteLock;

[LockDefinition("test-slots", Kind = LockKind.Semaphore, Permits = 3, Order = 30, Scope = LockScope.Global)]
public sealed partial class TestSlotsLock;

[LockDefinition("test-waiting", Order = 40, Scope = LockScope.Global, OnContention = LockContention.Wait, WaitTimeout = "00:00:10")]
public sealed partial class TestWaitingLock;

[LockDefinition("test-session", Kind = LockKind.Session, Order = 50, Scope = LockScope.Global, Lease = "00:00:30")]
public sealed partial class TestSessionLock;

[LockDefinition("test-tenant", Order = 60)]
public sealed partial class TestTenantLock;

[LockDefinition("test-low", Order = 5, Scope = LockScope.Global)]
public sealed partial class TestLowLock;

[TakesLock<TestExclusiveLock>(Key = nameof(Key), OperationId = nameof(OperationId))]
public sealed record TakeExclusive(string Key, Guid OperationId) : ICommand;

[TakesLock<TestExclusiveLock>(Key = nameof(Key))]
public sealed record TakeByMessageId(string Key) : ICommand;

[TakesLock<TestWaitingLock>(Key = nameof(Key), OperationId = nameof(OperationId))]
public sealed record TakeWaiting(string Key, Guid OperationId) : ICommand;

[TakesLock<TestExclusiveLock>(Key = nameof(First), OperationId = nameof(OperationId))]
[TakesLock<TestSlotsLock>(Key = nameof(Second), OperationId = nameof(Other))]
public sealed record TakeTwoOperations(string First, string Second, Guid OperationId, Guid Other) : ICommand;

[ReleasesLock<TestExclusiveLock>(OperationId = nameof(OperationId))]
public sealed record ExclusiveDone([property: StreamId] Guid OperationId) : IEvent;

[ReleasesLock<TestExclusiveLock>]
public sealed record ExclusiveDoneCarried([property: StreamId] Guid Id) : IEvent;

[RequiresLock<TestExclusiveLock>(OperationId = nameof(OperationId))]
public sealed record FencedStep(Guid OperationId) : ICommand;

[RequiresLock<TestExclusiveLock>]
public sealed record FencedByCarried(Guid Id) : ICommand;

/// <summary>A lock event sink that records, and can be made to fail.</summary>
internal sealed class RecordingLockEventSink : ILockEventSink {
  public List<ILockEvent> Events { get; } = [];
  public bool Fail { get; set; }

  public ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken) {
    if (Fail) {
      throw new InvalidOperationException("sink down");
    }
    lock (Events) {
      Events.Add(lockEvent);
    }
    return ValueTask.CompletedTask;
  }

  public List<T> Of<T>() where T : ILockEvent {
    lock (Events) {
      return [.. Events.OfType<T>()];
    }
  }
}

/// <summary>An engine on a fake clock and an in-memory store, with what it published.</summary>
internal sealed class LockTestKit {
  public LockTestKit(LockOptions? options = null, INamedLockStore? store = null) {
    Time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    Memory = new InMemoryNamedLockStore(Time) { CanPark = true };
    Store = store ?? Memory;
    Sink = new RecordingLockEventSink();
    Options = options ?? new LockOptions();
    Locks = new NamedLocks(Store, Options, Time, () => Instance, () => null, Sink, NullLogger<NamedLocks>.Instance);
  }

  public FakeTimeProvider Time { get; }
  public InMemoryNamedLockStore Memory { get; }
  public INamedLockStore Store { get; }
  public RecordingLockEventSink Sink { get; }
  public LockOptions Options { get; }
  public NamedLocks Locks { get; }
  public Guid Instance { get; } = (Guid)TrackedGuid.New();

  public static MessageEnvelope<T> Envelope<T>(T payload, IReadOnlyList<CarriedGrant>? carried = null) where T : notnull => new() {
    MessageId = MessageId.New(),
    Payload = payload,
    Hops = carried is null ? [] : [new MessageHop {
      ServiceInstance = ServiceInstanceInfo.Unknown,
      Metadata = LockGrantCarrier.Stamp(null, carried),
    }],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };
}

/// <summary>A scope context carrying a tenant.</summary>
internal sealed class TenantScope(string tenant) : IScopeContext {
  public PerspectiveScope Scope { get; } = new() { TenantId = tenant };
  public IReadOnlyDictionary<string, string> Claims => new Dictionary<string, string>();
  public IReadOnlySet<string> Roles => new HashSet<string>();
  public IReadOnlySet<Permission> Permissions => new HashSet<Permission>();
  public IReadOnlySet<SecurityPrincipalId> SecurityPrincipals => new HashSet<SecurityPrincipalId>();
  public string? ActualPrincipal => null;
  public string? EffectivePrincipal => null;
  public SecurityContextType ContextType => SecurityContextType.User;
  public bool HasPermission(Permission permission) => false;
  public bool HasAnyPermission(params Permission[] permissions) => false;
  public bool HasAllPermissions(params Permission[] permissions) => false;
  public bool HasRole(string roleName) => false;
  public bool HasAnyRole(params string[] roleNames) => false;
  public bool IsMemberOfAny(params SecurityPrincipalId[] principals) => false;
  public bool IsMemberOfAll(params SecurityPrincipalId[] principals) => false;
}

/// <summary>A store that passes every call to another, except those a test makes fail.</summary>
internal sealed class FaultingLockStore(INamedLockStore inner) : INamedLockStore {
  public bool FailRenew { get; set; }
  public bool FailReap { get; set; }

  /// <summary>Answers every acquire with a contention that names no blocker, as a store may under a race.</summary>
  public bool ContendWithoutBlockers { get; set; }

  /// <summary>Runs before each enqueue reaches the store: what happens between a refused acquire and its enqueue.</summary>
  public Func<Task>? BeforeEnqueue { get; set; }

  /// <summary>Runs as each renewal reaches the store, before the store answers it.</summary>
  public Action? OnRenew { get; set; }

  /// <summary>The renewals that reached the store.</summary>
  public int Renewals { get; private set; }

  public Task<LockAcquireResult> AcquireAsync(LockAcquireCall acquire, CancellationToken cancellationToken) => ContendWithoutBlockers
    ? Task.FromResult(new LockAcquireResult(LockAcquireOutcome.Contended, [], [], []))
    : inner.AcquireAsync(acquire, cancellationToken);
  public Task<IReadOnlyList<LockVacancy>> ReleaseTokensAsync(IReadOnlyList<long> tokens, string reason, string actor, CancellationToken cancellationToken) =>
    inner.ReleaseTokensAsync(tokens, reason, actor, cancellationToken);
  public Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, string? lockName, string reason, string actor, CancellationToken cancellationToken) =>
    inner.ReleaseOperationAsync(operationId, lockName, reason, actor, cancellationToken);
  public Task<IReadOnlyDictionary<long, DateTimeOffset>> RenewAsync(IReadOnlyList<long> tokens, CancellationToken cancellationToken) {
    if (FailRenew) {
      throw new InvalidOperationException("renew failed");
    }
    Renewals++;
    OnRenew?.Invoke();
    return inner.RenewAsync(tokens, cancellationToken);
  }
  public Task<int> RenewOperationAsync(Guid operationId, CancellationToken cancellationToken) => inner.RenewOperationAsync(operationId, cancellationToken);
  public Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken) => inner.IsHeldAsync(token, cancellationToken);
  public async Task<LockEnqueueResult> EnqueueAsync(LockWaitCall wait, CancellationToken cancellationToken) {
    if (BeforeEnqueue is { } before) {
      await before();
    }
    return await inner.EnqueueAsync(wait, cancellationToken);
  }
  public bool CanPark => inner.CanPark;
  public Task<LockEnqueueResult> ParkAsync(Guid messageId, LockWaitCall wait, CancellationToken cancellationToken) => inner.ParkAsync(messageId, wait, cancellationToken);
  public Task<LockPickup> PickupAsync(long requestSeq, CancellationToken cancellationToken) => inner.PickupAsync(requestSeq, cancellationToken);
  public Task<bool> AbandonWaitAsync(long requestSeq, string reason, CancellationToken cancellationToken) => inner.AbandonWaitAsync(requestSeq, reason, cancellationToken);
  public Task<IReadOnlyList<LockRefusedWait>> CancelWaitsAsync(Guid operationId, CancellationToken cancellationToken) => inner.CancelWaitsAsync(operationId, cancellationToken);
  public Task<LockReapResult> ReapAsync(int batch, TimeSpan pickup, CancellationToken cancellationToken) =>
    FailReap ? throw new InvalidOperationException("reap failed") : inner.ReapAsync(batch, pickup, cancellationToken);
  public Task<IReadOnlyList<LockDeadlock>> FindDeadlocksAsync(int limit, CancellationToken cancellationToken) => inner.FindDeadlocksAsync(limit, cancellationToken);
  public Task<IReadOnlyList<LockHoldingInfo>> HoldingsAsync(LockFilter filter, CancellationToken cancellationToken) => inner.HoldingsAsync(filter, cancellationToken);
  public Task<IReadOnlyList<LockWaiterInfo>> WaitersAsync(LockFilter filter, CancellationToken cancellationToken) => inner.WaitersAsync(filter, cancellationToken);
  public Task<int> PurgeAsync(TimeSpan historyRetention, int batch, CancellationToken cancellationToken) => inner.PurgeAsync(historyRetention, batch, cancellationToken);
  public Task<LockFailoverResult> CheckFailoverAsync(string epoch, TimeSpan suspectWindow, long tokenGap, CancellationToken cancellationToken) =>
    inner.CheckFailoverAsync(epoch, suspectWindow, tokenGap, cancellationToken);
  public Task<IReadOnlyList<LockDefinitionDrift>> DefinitionDriftAsync(IReadOnlyList<LockDefinition> definitions, CancellationToken cancellationToken) =>
    inner.DefinitionDriftAsync(definitions, cancellationToken);
}

/// <summary>
/// A clock whose timers fire only when a test fires them, at any moment (even after they were disposed): how a test reaches
/// a timer callback that races its owner's disposal or another callback.
/// </summary>
internal sealed class ManualTimerTimeProvider : TimeProvider {
  private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch);

  public List<ManualTimer> Timers { get; } = [];

  public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

  public override long GetTimestamp() => _clock.GetTimestamp();

  public override long TimestampFrequency => _clock.TimestampFrequency;

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
    var timer = new ManualTimer(callback, state);
    Timers.Add(timer);
    return timer;
  }

  internal sealed class ManualTimer(TimerCallback callback, object? state) : ITimer {
    public void Fire() => callback(state);

    public bool Change(TimeSpan dueTime, TimeSpan period) => true;

    public void Dispose() {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
