// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Attributes;
using Whizbang.Core.Serialization;
using Whizbang.Core.Unit.Dispatcher.Tests.Generated;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Locks;

[LockDefinition("dispatch-test-lock", Order = 10, Scope = LockScope.Global)]
public sealed partial class DispatchTestLock;

[TakesLock<DispatchTestLock>(Key = nameof(Key), OperationId = nameof(OperationId))]
public sealed record LockedCommand(string Key, Guid OperationId, bool Fail = false) : ICommand;

[TakesLock<DispatchTestLock>(Key = nameof(Key), OperationId = nameof(OperationId))]
public sealed record LockedVoidCommand(string Key, Guid OperationId, bool Fail = false) : ICommand;

[TakesLock<DispatchTestLock>(Key = nameof(Key), OperationId = nameof(OperationId))]
public sealed record LockedSyncCommand(string Key, Guid OperationId) : ICommand;

[RequiresLock<DispatchTestLock>(OperationId = nameof(OperationId))]
public sealed record LockedRequiresSyncCommand(Guid OperationId) : ICommand;

[ReleasesLock<DispatchTestLock>(OperationId = nameof(OperationId))]
public sealed record LockedReleasesSyncCommand(Guid OperationId) : ICommand;

public sealed record LockedDone([property: StreamId] Guid OperationId) : IEvent;

/// <summary>A lock event the default sink does not know: a consumer's own <see cref="ILockEvent"/>.</summary>
public sealed record UnknownLockEvent : ILockEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required string LockName { get; init; }
  public required string ScopeKey { get; init; }
  public required string Key { get; init; }
}

public sealed record LockedSyncDone(Guid OperationId);

public class LockedCommandReceptor : IReceptor<LockedCommand, LockedDone> {
  public static ConcurrentDictionary<Guid, IReadOnlyList<CarriedGrant>> Grants { get; } = new();

  public ValueTask<LockedDone> HandleAsync(LockedCommand message, CancellationToken cancellationToken = default) {
    Grants[message.OperationId] = LockGrantCarrier.Current;
    return message.Fail ? throw new InvalidOperationException("receptor failed") : ValueTask.FromResult(new LockedDone(message.OperationId));
  }
}

public class LockedVoidCommandReceptor : IReceptor<LockedVoidCommand> {
  public ValueTask HandleAsync(LockedVoidCommand message, CancellationToken cancellationToken = default) =>
    message.Fail ? throw new InvalidOperationException("receptor failed") : ValueTask.CompletedTask;
}

public class LockedSyncCommandReceptor : ISyncReceptor<LockedSyncCommand, LockedSyncDone> {
  public LockedSyncDone Handle(LockedSyncCommand message) => new(message.OperationId);
}

public class LockedRequiresSyncCommandReceptor : ISyncReceptor<LockedRequiresSyncCommand, LockedSyncDone> {
  public LockedSyncDone Handle(LockedRequiresSyncCommand message) => new(message.OperationId);
}

public class LockedReleasesSyncCommandReceptor : ISyncReceptor<LockedReleasesSyncCommand, LockedSyncDone> {
  public LockedSyncDone Handle(LockedReleasesSyncCommand message) => new(message.OperationId);
}

/// <summary>Every lock event the dispatcher delivered to a receptor of this assembly.</summary>
public static class LockEventRecorder {
  public static ConcurrentQueue<ILockEvent> Seen { get; } = new();

  public static ValueTask Record(ILockEvent lockEvent) {
    Seen.Enqueue(lockEvent);
    return ValueTask.CompletedTask;
  }
}

public class LockRequestRefusedRecorder : IReceptor<LockRequestRefused> {
  public ValueTask HandleAsync(LockRequestRefused message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockExpiredRecorder : IReceptor<LockExpired> {
  public ValueTask HandleAsync(LockExpired message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockLostRecorder : IReceptor<LockLost> {
  public ValueTask HandleAsync(LockLost message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockDeadlockDetectedRecorder : IReceptor<LockDeadlockDetected> {
  public ValueTask HandleAsync(LockDeadlockDetected message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockStoreFailedOverRecorder : IReceptor<LockStoreFailedOver> {
  public ValueTask HandleAsync(LockStoreFailedOver message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockForceReleasedRecorder : IReceptor<LockForceReleased> {
  public ValueTask HandleAsync(LockForceReleased message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockAcquiredRecorder : IReceptor<LockAcquired> {
  public ValueTask HandleAsync(LockAcquired message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockReleasedRecorder : IReceptor<LockReleased> {
  public ValueTask HandleAsync(LockReleased message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

public class LockWaitStartedRecorder : IReceptor<LockWaitStarted> {
  public ValueTask HandleAsync(LockWaitStarted message, CancellationToken cancellationToken = default) => LockEventRecorder.Record(message);
}

/// <summary>
/// #1390 (7.1, D4, D6): a locally invoked command takes its lock after admission and before its receptor; its body runs
/// with the grant (and what it returns carries it); a receptor that throws gives the lock back; a contended key refuses
/// the command; a synchronous receptor cannot take a lock.
/// </summary>
[Category("Locks")]
[Category("Dispatcher")]
public class DispatcherLockGateTests {
  private static (IDispatcher Dispatcher, INamedLockStore Store) _create(params IReceptorInterceptor[] interceptors) {
    var (dispatcher, store, _) = _createWithProvider(interceptors);
    return (dispatcher, store);
  }

  private static (IDispatcher Dispatcher, INamedLockStore Store, IServiceProvider Provider) _createWithProvider(params IReceptorInterceptor[] interceptors) =>
    _createWithProvider(withEnvelopeRegistry: false, interceptors);

  private static (IDispatcher Dispatcher, INamedLockStore Store, IServiceProvider Provider) _createWithProvider(bool withEnvelopeRegistry,
      params IReceptorInterceptor[] interceptors) {
    var services = new ServiceCollection();
    if (withEnvelopeRegistry) {
      services.AddSingleton<IEnvelopeRegistry, EnvelopeRegistry>();
    }
    foreach (var interceptor in interceptors) {
      services.AddSingleton(interceptor);
    }
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
    services.AddWhizbangLocks();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    var provider = services.BuildServiceProvider();
    return (provider.GetRequiredService<IDispatcher>(), provider.GetRequiredService<INamedLockStore>(), provider);
  }

  [Test]
  public async Task LocalInvoke_TakesTheLockBeforeTheReceptor_AndTheBodyRunsWithItsGrantAsync() {
    var (dispatcher, store) = _create();
    var op = (Guid)TrackedGuid.New();

    var done = await dispatcher.LocalInvokeAsync<LockedDone>(new LockedCommand("k1", op));

    var holding = (await store.HoldingsAsync(new LockFilter(OperationId: op), default)).Single();
    await Assert.That(done.OperationId).IsEqualTo(op);
    await Assert.That(holding.LockName).IsEqualTo("dispatch-test-lock");
    await Assert.That(LockedCommandReceptor.Grants[op].Single().Token).IsEqualTo(holding.Token);
    await Assert.That(LockGrantCarrier.Current).IsEmpty();
  }

  [Test]
  public async Task LocalInvoke_AReceptorThatThrows_GivesTheLockBackAsync() {
    var (dispatcher, store) = _create();
    var op = (Guid)TrackedGuid.New();

    await Assert.That(async () => await dispatcher.LocalInvokeAsync<LockedDone>(new LockedCommand("k2", op, Fail: true)))
      .Throws<InvalidOperationException>();
    await Assert.That(async () => await dispatcher.LocalInvokeAsync(new LockedVoidCommand("k3", op, Fail: true)))
      .Throws<InvalidOperationException>();

    await Assert.That(await store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
  }

  [Test]
  public async Task LocalInvoke_AContendedKey_RefusesTheCommandAsync() {
    var (dispatcher, store) = _create();
    var holder = (Guid)TrackedGuid.New();
    await dispatcher.LocalInvokeAsync(new LockedVoidCommand("k4", holder));

    var refused = await Assert.That(async () => await dispatcher.LocalInvokeAsync<LockedDone>(new LockedCommand("k4", (Guid)TrackedGuid.New())))
      .Throws<LockContendedException>();

    await Assert.That(refused!.Refused.Blockers).IsEquivalentTo([holder]);
    await Assert.That((await store.HoldingsAsync(new LockFilter(Key: "k4"), default)).Single().OperationId).IsEqualTo(holder);
  }

  [Test]
  public async Task LocalInvoke_ASynchronousReceptorOfALockedCommand_IsRefusedAsync() {
    var (dispatcher, _) = _create();

    await Assert.That(async () => await dispatcher.LocalInvokeAsync<LockedSyncDone>(new LockedSyncCommand("k5", (Guid)TrackedGuid.New())))
      .Throws<InvalidOperationException>();
  }

  [Test]
  public async Task LocalInvoke_AReceptorItsInterceptorDropsQuietly_NeverTakesTheLockAsync() {
    var (dispatcher, store) = _create(new Security.ReceptorInterceptorDispatchTests.TargetedInterceptor(typeof(LockedCommandReceptor), DeniedAction.DropQuiet));
    var op = (Guid)TrackedGuid.New();

    var done = await dispatcher.LocalInvokeAsync<LockedDone>(new LockedCommand("k6", op));

    await Assert.That(done).IsNull();
    await Assert.That(LockedCommandReceptor.Grants.ContainsKey(op)).IsFalse();
    await Assert.That(await store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
  }

  [Test]
  public async Task LocalInvoke_ASynchronousReceptorOfAFencedStep_IsRefused_AndOfAnEndingRunsAsync() {
    var (dispatcher, _) = _create();
    var op = (Guid)TrackedGuid.New();

    await Assert.That(async () => await dispatcher.LocalInvokeAsync<LockedSyncDone>(new LockedRequiresSyncCommand(op)))
      .Throws<InvalidOperationException>();
    var ended = await dispatcher.LocalInvokeAsync<LockedSyncDone>(new LockedReleasesSyncCommand(op));

    await Assert.That(ended.OperationId).IsEqualTo(op);
  }

  [Test]
  public async Task EventSink_PublishesEveryLockEventThroughTheDispatcher_AndRefusesOneItDoesNotKnowAsync() {
    var (_, _, provider) = _createWithProvider();
    var sink = provider.GetRequiredService<ILockEventSink>();
    var key = "events-" + ((Guid)TrackedGuid.New()).ToString("N");
    var stream = LockEventStreams.For("dispatch-test-lock", "", key);
    ILockEvent[] events = [
      new LockRequestRefused {
        StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Code = "lock-contended", Reason = "held",
        OnContention = LockContention.Reject, Blockers = [],
      },
      new LockExpired { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Token = 1 },
      new LockLost { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Token = 1, Reason = LockReasons.EXPIRED },
      new LockDeadlockDetected { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Cycle = [], Victim = Guid.Empty },
      new LockStoreFailedOver { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Epoch = "e", SuspectTokens = [] },
      new LockForceReleased { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Token = 1, Actor = "ops", Reason = "stuck" },
      new LockAcquired { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Token = 1 },
      new LockReleased { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, Token = 1, Reason = LockReasons.RELEASED },
      new LockWaitStarted { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key, RequestSeq = 1, Parked = false },
    ];

    foreach (var lockEvent in events) {
      await sink.PublishAsync(lockEvent, default);
    }
    var unknown = await Assert.That(async () => await sink.PublishAsync(
        new UnknownLockEvent { StreamId = stream, LockName = "dispatch-test-lock", ScopeKey = "", Key = key }, default))
      .Throws<ArgumentException>();

    await Assert.That(LockEventRecorder.Seen.Where(e => e.Key == key)).IsEquivalentTo(events, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(unknown!.Message).Contains(nameof(UnknownLockEvent));
  }

  [Test]
  public async Task LocalInvoke_WithAnEnvelopeRegistry_TakesTheLockBeforeTheReceptorAsync() {
    var (dispatcher, store, _) = _createWithProvider(withEnvelopeRegistry: true);
    var op = (Guid)TrackedGuid.New();

    var done = await dispatcher.LocalInvokeAsync<LockedDone>(new LockedCommand("k7", op));

    await Assert.That(done.OperationId).IsEqualTo(op);
    await Assert.That((await store.HoldingsAsync(new LockFilter(OperationId: op), default)).Single().LockName).IsEqualTo("dispatch-test-lock");
  }
}
