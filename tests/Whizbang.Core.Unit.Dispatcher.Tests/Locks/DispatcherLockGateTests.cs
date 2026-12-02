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

public sealed record LockedDone([property: StreamId] Guid OperationId) : IEvent;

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

/// <summary>
/// #1390 (7.1, D4, D6): a locally invoked command takes its lock after admission and before its receptor; its body runs
/// with the grant (and what it returns carries it); a receptor that throws gives the lock back; a contended key refuses
/// the command; a synchronous receptor cannot take a lock.
/// </summary>
[Category("Locks")]
[Category("Dispatcher")]
public class DispatcherLockGateTests {
  private static (IDispatcher Dispatcher, INamedLockStore Store) _create() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
    services.AddWhizbangLocks();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    var provider = services.BuildServiceProvider();
    return (provider.GetRequiredService<IDispatcher>(), provider.GetRequiredService<INamedLockStore>());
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
}
