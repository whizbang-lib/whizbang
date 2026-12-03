// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Locks;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Locks;

[LockDefinition("invoker-test-lock", Order = 10, Scope = LockScope.Global)]
public sealed partial class InvokerTestLock;

[TakesLock<InvokerTestLock>(Key = nameof(Key), OperationId = nameof(OperationId))]
public sealed record InvokerLockedCommand(string Key, Guid OperationId, bool Fail = false) : ICommand;

/// <summary>
/// #1390 (7.1, D4, D6): a receptor the lifecycle invoker runs takes its message's locks first, runs under their grants, and
/// gives back what it acquired when it throws.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
[Category("Locks")]
public class ReceptorInvokerLockTests {
  private const LifecycleStage STAGE = LifecycleStage.PreOutboxInline;

  private sealed class LockedRegistry(List<IReadOnlyList<CarriedGrant>> seen) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(InvokerLockedCommand) && stage == STAGE
        ? [new ReceptorInfo(typeof(InvokerLockedCommand), nameof(InvokerLockedCommand), (_, message, _, _, _) => {
          seen.Add(LockGrantCarrier.Current);
          return ((InvokerLockedCommand)message).Fail
            ? throw new InvalidOperationException("receptor failed")
            : ValueTask.FromResult<object?>(null);
        })]
        : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage { }

    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }

    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;

    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  private static (ReceptorInvoker Invoker, INamedLockStore Store, List<IReadOnlyList<CarriedGrant>> Seen) _create() {
    var seen = new List<IReadOnlyList<CarriedGrant>>();
    var provider = new ServiceCollection().AddWhizbangLocks().BuildServiceProvider();
    return (new ReceptorInvoker(new LockedRegistry(seen), provider), provider.GetRequiredService<INamedLockStore>(), seen);
  }

  private static MessageEnvelope<InvokerLockedCommand> _envelope(InvokerLockedCommand command) => new() {
    MessageId = MessageId.From((Guid)TrackedGuid.New()),
    Payload = command,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
  };

  private static LifecycleExecutionContext _context() => new() {
    CurrentStage = STAGE,
    MessageSource = MessageSource.Local,
    AttemptNumber = 0,
  };

  [Test]
  public async Task Invoke_TakesTheLockBeforeTheReceptor_AndTheReceptorRunsUnderItsGrantAsync() {
    var (invoker, store, seen) = _create();
    var op = (Guid)TrackedGuid.New();

    await invoker.InvokeAsync(_envelope(new InvokerLockedCommand("k1", op)), STAGE, _context());

    var holding = (await store.HoldingsAsync(new LockFilter(OperationId: op), default)).Single();
    await Assert.That(holding.LockName).IsEqualTo("invoker-test-lock");
    await Assert.That(seen.Single().Single().Token).IsEqualTo(holding.Token);
    await Assert.That(LockGrantCarrier.Current).IsEmpty();
  }

  [Test]
  public async Task Invoke_AReceptorThatThrows_GivesBackTheLockItsInvocationAcquiredAsync() {
    var (invoker, store, seen) = _create();
    var op = (Guid)TrackedGuid.New();

    await Assert.That(async () => await invoker.InvokeAsync(_envelope(new InvokerLockedCommand("k2", op, Fail: true)), STAGE, _context()))
      .Throws<InvalidOperationException>();

    await Assert.That(seen.Single().Count).IsEqualTo(1);
    await Assert.That(await store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
  }
}
