// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Signals;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Locks;

/// <summary>Observes every lock event in process (11.1), besides their being published.</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public interface ILockEventObserver {
  /// <summary>Called for each lock event.</summary>
  /// <param name="lockEvent">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  ValueTask OnLockEventAsync(ILockEvent lockEvent, CancellationToken cancellationToken);
}

/// <summary>
/// Told when an operation or a session loses a holding it did not release (11.1): <see cref="LockLost"/> for the lock it
/// names. Register one per lock with <see cref="LockServiceCollectionExtensions.AddLockLostHandler{THandler}"/>.
/// </summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public interface ILockLostHandler {
  /// <summary>The lock it handles.</summary>
  string LockName { get; }

  /// <summary>Handles a lost holding.</summary>
  /// <param name="lost">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  ValueTask OnLockLostAsync(LockLost lost, CancellationToken cancellationToken);
}

/// <summary>A typed <see cref="ILockLostHandler"/> for one lock.</summary>
/// <typeparam name="TLock">The lock.</typeparam>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public abstract class LockLostHandler<TLock> : ILockLostHandler where TLock : ILockDefinition {
  /// <inheritdoc />
  public string LockName => TLock.Definition.Name;

  /// <inheritdoc />
  public abstract ValueTask OnLockLostAsync(LockLost lost, CancellationToken cancellationToken);
}

/// <summary>
/// The default lock event sink: each event goes to the observers and its lock's lost handlers in process, then is
/// published through the dispatcher in a scope of its own (so a background sweep can publish one).
/// </summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public sealed class DispatcherLockEventSink(IServiceScopeFactory scopes) : ILockEventSink {
  /// <inheritdoc />
  public async ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(lockEvent);
    await using var scope = scopes.CreateAsyncScope();
    var services = scope.ServiceProvider;
    foreach (var observer in services.GetServices<ILockEventObserver>()) {
      await observer.OnLockEventAsync(lockEvent, cancellationToken).ConfigureAwait(false);
    }
    if (lockEvent is LockLost lost) {
      foreach (var handler in services.GetServices<ILockLostHandler>().Where(h => h.LockName == lost.LockName)) {
        await handler.OnLockLostAsync(lost, cancellationToken).ConfigureAwait(false);
      }
    }
    if (services.GetService<IDispatcher>() is { } dispatcher) {
      _ = await _publishAsync(dispatcher, lockEvent).ConfigureAwait(false);
    }
  }

  /// <summary>Publishes by the concrete type (no reflection), so routing and the event store see the real event.</summary>
  private static Task<IDeliveryReceipt> _publishAsync(IDispatcher dispatcher, ILockEvent lockEvent) => lockEvent switch {
    LockRequestRefused e => dispatcher.PublishAsync(e),
    LockExpired e => dispatcher.PublishAsync(e),
    LockLost e => dispatcher.PublishAsync(e),
    LockDeadlockDetected e => dispatcher.PublishAsync(e),
    LockStoreFailedOver e => dispatcher.PublishAsync(e),
    LockForceReleased e => dispatcher.PublishAsync(e),
    LockAcquired e => dispatcher.PublishAsync(e),
    LockReleased e => dispatcher.PublishAsync(e),
    LockWaitStarted e => dispatcher.PublishAsync(e),
    _ => throw new ArgumentException("Unknown lock event " + TypeNameFormatter.DisplayName(lockEvent.GetType()) + ".", nameof(lockEvent)),
  };
}

/// <summary>
/// The operator's surface (12) over the named-lock engine: the operating mode keeps its say over its own holdings (a
/// capability that still holds cannot be force-released), everything else is released here, audited with
/// <see cref="LockForceReleased"/> and told to its holder with <see cref="LockLost"/>.
/// </summary>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public sealed class LockAdministration(NamedLocks locks, Func<OperatingModeLocks?> operatingMode) : ILockAdmin {
  /// <inheritdoc />
  public async Task<IReadOnlyList<LockHolding>> ListHoldingsAsync(string? lockName, CancellationToken cancellationToken) {
    var holdings = await locks.Store.HoldingsAsync(new LockFilter(lockName), cancellationToken).ConfigureAwait(false);
    var waiters = await locks.Store.WaitersAsync(new LockFilter(lockName), cancellationToken).ConfigureAwait(false);
    return [.. holdings.Select(h => {
      var queue = waiters.Where(w => w.LockName == h.LockName && w.ScopeKey == h.ScopeKey && w.LockKey == h.LockKey).ToList();
      return new LockHolding(h.Token, h.LockName, h.ScopeKey, h.LockKey, h.Mode, h.HolderKind, h.HolderInstanceId, h.AcquiredAt, queue.Count,
        queue.Count == 0 ? null : queue.Min(w => w.RequestedAt));
    })];
  }

  /// <inheritdoc />
  public async Task<bool> ForceReleaseAsync(long token, string actor, string reason, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    var holding = (await locks.Store.HoldingsAsync(LockFilter.All, cancellationToken).ConfigureAwait(false)).FirstOrDefault(h => h.Token == token);
    if (holding?.HolderKind == LockHolderKind.OperatingMode && operatingMode() is { } mode) {
      return await mode.ForceReleaseAsync(token, actor, reason, cancellationToken).ConfigureAwait(false);
    }
    return await _releaseAsync([token], actor, reason, cancellationToken).ConfigureAwait(false) > 0;
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<LockWaiterInfo>> ListWaitersAsync(LockFilter filter, CancellationToken cancellationToken) =>
    locks.Store.WaitersAsync(filter, cancellationToken);

  /// <inheritdoc />
  public async Task<LockExplanation> ExplainAsync(string lockName, string scopeKey, string key, CancellationToken cancellationToken) {
    var filter = new LockFilter(lockName, scopeKey, key);
    var holdings = await locks.Store.HoldingsAsync(filter, cancellationToken).ConfigureAwait(false);
    var waiters = await locks.Store.WaitersAsync(filter, cancellationToken).ConfigureAwait(false);
    var edges = new List<(Guid, Guid)>();
    foreach (var waiter in waiters.Where(w => w.GrantedToken is null && w.OperationId is not null)) {
      var waiting = waiter.OperationId!.Value;
      edges.AddRange(holdings.Where(h => h.OperationId is { } op && op != waiting).Select(h => (waiting, h.OperationId!.Value)));
      edges.AddRange(waiters.Where(w => w.RequestSeq < waiter.RequestSeq && w.GrantedToken is null && w.OperationId is { } op && op != waiting)
        .Select(w => (waiting, w.OperationId!.Value)));
    }
    return new LockExplanation(holdings, waiters, [.. edges.Distinct()]);
  }

  /// <inheritdoc />
  public async Task<int> ForceReleaseOperationAsync(Guid operationId, string actor, string reason, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    var tokens = (await locks.Store.HoldingsAsync(new LockFilter(OperationId: operationId), cancellationToken).ConfigureAwait(false))
      .Select(h => h.Token).ToList();
    return await _releaseAsync(tokens, actor, reason, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<int> CancelWaitAsync(Guid operationId, string actor, string reason, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    return (await locks.CancelWaitAsync(operationId, cancellationToken).ConfigureAwait(false)).Count;
  }

  private async Task<int> _releaseAsync(IReadOnlyList<long> tokens, string actor, string reason, CancellationToken cancellationToken) {
    var released = await locks.Store.ReleaseTokensAsync(tokens, LockReasons.FORCED + ": " + reason, actor, cancellationToken).ConfigureAwait(false);
    foreach (var vacancy in released) {
      var stream = LockEventStreams.For(vacancy.LockName, vacancy.ScopeKey, vacancy.LockKey);
      await locks.PublishAsync(new LockForceReleased {
        StreamId = stream,
        LockName = vacancy.LockName,
        ScopeKey = vacancy.ScopeKey,
        Key = vacancy.LockKey,
        Token = vacancy.Token,
        OperationId = vacancy.OperationId,
        Actor = actor,
        Reason = reason,
      }, cancellationToken).ConfigureAwait(false);
      await locks.PublishAsync(new LockLost {
        StreamId = stream,
        LockName = vacancy.LockName,
        ScopeKey = vacancy.ScopeKey,
        Key = vacancy.LockKey,
        Token = vacancy.Token,
        OperationId = vacancy.OperationId,
        Reason = LockReasons.FORCED,
      }, cancellationToken).ConfigureAwait(false);
    }
    return released.Count;
  }
}

/// <summary>The lock metrics (12); tags are the lock name and an outcome, never a key or a tenant.</summary>
/// <docs>operations/locks/lock-operations#metrics</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public sealed class LockMetrics {
  /// <summary>The meter.</summary>
  public const string METER_NAME = "Whizbang.Locks";

  private readonly Counter<long>? _expired;
  private readonly Counter<long>? _lost;
  private readonly Counter<long>? _deadlocks;
  private readonly Counter<long>? _waitersReaped;
  private readonly Counter<long>? _failovers;

  /// <summary>Creates the metrics; with no factory nothing is recorded.</summary>
  /// <param name="meterFactory">Where the meter is created.</param>
  public LockMetrics(IMeterFactory? meterFactory) {
    if (meterFactory is null) {
      return;
    }
    var meter = meterFactory.Create(new MeterOptions(METER_NAME));
    _expired = meter.CreateCounter<long>("whizbang.locks.expired", description: "Holdings vacated because their lease ran out.");
    _lost = meter.CreateCounter<long>("whizbang.locks.lost", description: "Holdings lost without their holder releasing them.");
    _deadlocks = meter.CreateCounter<long>("whizbang.locks.deadlocks", description: "Deadlocks found and broken.");
    _waitersReaped = meter.CreateCounter<long>("whizbang.locks.waiters_reaped", description: "Waits that ended without a grant.");
    _failovers = meter.CreateCounter<long>("whizbang.locks.failovers", description: "Lock store failovers detected.");
  }

  /// <summary>Records a sweep's or an acquire's vacancies.</summary>
  /// <param name="vacancies">The vacancies.</param>
  public void Vacated(IEnumerable<LockVacancy> vacancies) {
    ArgumentNullException.ThrowIfNull(vacancies);
    foreach (var vacancy in vacancies.Where(v => !v.Renewed)) {
      var tag = new KeyValuePair<string, object?>("lock", vacancy.LockName);
      if (vacancy.Reason == LockReasons.EXPIRED) {
        _expired?.Add(1, tag);
      }
      _lost?.Add(1, tag, new KeyValuePair<string, object?>("reason", vacancy.Reason));
    }
  }

  /// <summary>Records a broken deadlock.</summary>
  public void Deadlock() => _deadlocks?.Add(1);

  /// <summary>Records reaped waits.</summary>
  /// <param name="waits">The waits.</param>
  public void WaitsReaped(IEnumerable<LockRefusedWait> waits) {
    ArgumentNullException.ThrowIfNull(waits);
    foreach (var wait in waits) {
      _waitersReaped?.Add(1, new KeyValuePair<string, object?>("lock", wait.LockName), new KeyValuePair<string, object?>("reason", wait.Reason));
    }
  }

  /// <summary>Records a failover.</summary>
  public void FailedOver() => _failovers?.Add(1);
}

/// <summary>
/// The engine's maintenance (11.2, 12), on the maintainer's cycle: the failover check, the reaper (with passive renewal),
/// the periodic deadlock scan and retention, each publishing what it found. One failing part never stops the others.
/// </summary>
/// <docs>operations/locks/lock-operations#the-reaper</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public sealed partial class LockMaintenanceStep(NamedLocks locks, LockMetrics metrics, ILockStoreEpochSource? epochs, ILogger<LockMaintenanceStep> logger)
    : IMaintenanceStep {
  private int _driftReported;

  /// <inheritdoc />
  public string Name => "named-locks";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.CancellationToken);
  }

  private async Task _runStepAsync(CancellationToken cancellationToken) {
    var options = locks.Options;
    if (Interlocked.Exchange(ref _driftReported, 1) == 0) {
      // D13: a definition that changed applies at once; its first cycle names each lock whose stored keys still carry
      // the older kind or permits (the holdings granted under them keep them until they end).
      await _partAsync("drift", async ct => {
        foreach (var drift in await locks.Store.DefinitionDriftAsync([.. LockDefinitionRegistry.GetAll()], ct).ConfigureAwait(false)) {
          LogDefinitionChanged(logger, drift.LockName, drift.StoredKind, drift.StoredPermits, drift.Keys, drift.Holdings);
        }
      }, cancellationToken).ConfigureAwait(false);
    }
    await _partAsync("failover", async ct => {
      if (epochs is null) {
        return;
      }
      var epoch = await epochs.CurrentEpochAsync(ct).ConfigureAwait(false);
      var result = await locks.Store.CheckFailoverAsync(epoch, options.FailoverSuspectWindow, options.FailoverTokenGap, ct).ConfigureAwait(false);
      if (!result.FailedOver) {
        return;
      }
      metrics.FailedOver();
      LogFailedOver(logger, epoch, result.Suspects.Count);
      await locks.PublishAsync(new LockStoreFailedOver {
        StreamId = LockEventStreams.For("whizbang.lock-store", "", epoch),
        LockName = "whizbang.lock-store",
        ScopeKey = "",
        Key = epoch,
        Epoch = epoch,
        SuspectTokens = [.. result.Suspects.Select(s => s.Token)],
      }, ct).ConfigureAwait(false);
    }, cancellationToken).ConfigureAwait(false);
    await _partAsync("reap", async ct => {
      var reaped = await locks.Store.ReapAsync(options.ReapBatch, options.PickupWindow, ct).ConfigureAwait(false);
      metrics.Vacated(reaped.Holdings);
      metrics.WaitsReaped(reaped.Waits);
      await locks.PublishVacanciesAsync(reaped.Holdings, ct).ConfigureAwait(false);
      await locks.PublishRefusedWaitsAsync(reaped.Waits, ct).ConfigureAwait(false);
      locks.WakeWaiters();
    }, cancellationToken).ConfigureAwait(false);
    await _partAsync("deadlocks", async ct => {
      foreach (var deadlock in await locks.Store.FindDeadlocksAsync(options.DeadlockScanLimit, ct).ConfigureAwait(false)) {
        metrics.Deadlock();
        await locks.PublishDeadlockAsync(deadlock, ct).ConfigureAwait(false);
      }
    }, cancellationToken).ConfigureAwait(false);
    await _partAsync("purge", ct => locks.Store.PurgeAsync(options.HistoryRetention, options.ReapBatch, ct), cancellationToken).ConfigureAwait(false);
  }

  private async Task _partAsync(string part, Func<CancellationToken, Task> run, CancellationToken cancellationToken) {
    try {
      await run(cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogPartFailed(logger, ex, part);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Locks: the {Part} part of the lock maintenance failed; the next cycle tries again")]
  static partial void LogPartFailed(ILogger logger, Exception exception, string part);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Locks: lock {LockName} changed its definition; {Keys} keys were granted as {StoredKind} with {StoredPermits} permits and its {Holdings} holdings keep those rules until they end; new acquires use the new definition")]
  static partial void LogDefinitionChanged(ILogger logger, string lockName, LockKind storedKind, int storedPermits, long keys, long holdings);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Locks: the lock store failed over to timeline {Epoch}; {Suspects} holdings granted just before it are marked suspect")]
  static partial void LogFailedOver(ILogger logger, string epoch, int suspects);
}

/// <summary>Registers the named-lock engine.</summary>
/// <docs>fundamentals/locks/named-locks#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public static class LockServiceCollectionExtensions {
  /// <summary>
  /// Registers the named-lock engine: its options (<c>Whizbang:Locks</c>), the in-memory store unless a driver
  /// registered a database one, <see cref="ILocks"/>, the event sink, the operator's surface and the maintenance step.
  /// Called by <c>AddWhizbang</c>, so every host has it.
  /// </summary>
  /// <param name="services">The services.</param>
  /// <returns>The services.</returns>
  public static IServiceCollection AddWhizbangLocks(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddSingleton(static sp => sp.GetService<IConfiguration>() is { } configuration ? LockOptions.Bind(configuration) : new LockOptions());
    services.TryAddSingleton<INamedLockStore>(static sp => new InMemoryNamedLockStore(sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton<ILockEventSink>(static sp => new DispatcherLockEventSink(sp.GetRequiredService<IServiceScopeFactory>()));
    services.TryAddSingleton(static sp => new LockMetrics(sp.GetService<IMeterFactory>()));
    services.TryAddSingleton(static sp => new NamedLocks(
      sp.GetRequiredService<INamedLockStore>(),
      sp.GetRequiredService<LockOptions>(),
      sp.GetService<TimeProvider>() ?? TimeProvider.System,
      () => sp.GetService<IServiceInstanceProvider>()?.InstanceId ?? Guid.Empty,
      () => sp.GetService<ISignalBus>(),
      sp.GetRequiredService<ILockEventSink>(),
      sp.GetService<ILogger<NamedLocks>>() ?? NullLogger<NamedLocks>.Instance));
    services.TryAddSingleton<ILocks>(static sp => sp.GetRequiredService<NamedLocks>());
    services.TryAddScoped<LockInvocationFrame>();
    services.Replace(ServiceDescriptor.Singleton<ILockAdmin>(static sp => new LockAdministration(
      sp.GetRequiredService<NamedLocks>(), () => sp.GetService<OperatingModeLocks>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IMaintenanceStep, LockMaintenanceStep>(static sp => new LockMaintenanceStep(
      sp.GetRequiredService<NamedLocks>(), sp.GetRequiredService<LockMetrics>(), sp.GetService<ILockStoreEpochSource>(),
      sp.GetService<ILogger<LockMaintenanceStep>>() ?? NullLogger<LockMaintenanceStep>.Instance)));
    return services;
  }

  /// <summary>Registers a handler told when its lock's holding is lost.</summary>
  /// <typeparam name="THandler">The handler.</typeparam>
  /// <param name="services">The services.</param>
  /// <returns>The services.</returns>
  public static IServiceCollection AddLockLostHandler<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
      this IServiceCollection services) where THandler : class, ILockLostHandler {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddEnumerable(ServiceDescriptor.Scoped<ILockLostHandler, THandler>());
    return services;
  }
}
