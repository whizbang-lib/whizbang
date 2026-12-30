// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A stage that includes a receptor declared long-running tells the dispatch how long it may run (#3427), before any of
/// its receptors starts: the largest stated maximum of the receptors it is about to run, once. A stage with no declared
/// receptor, or an invocation that carries no allowance (every path but the inbox's inline stages), says nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
public class ReceptorInvokerLongRunningTests {
  private sealed record Maintenance(string Value) : ICommand;

  private sealed class Registry : IReceptorRegistry {
    private readonly List<ReceptorInfo> _receptors = [];
    public List<string> Ran { get; } = [];
    public Budget? Budget { get; set; }
    public List<int> AllowedBeforeRun { get; } = [];

    public void Add(string id, TimeSpan? maxDuration) =>
      _receptors.Add(new ReceptorInfo(
        MessageType: typeof(Maintenance),
        ReceptorId: id,
        InvokeAsync: (_, _, _, _, _) => {
          Ran.Add(id);
          AllowedBeforeRun.Add(Budget?.Allowed.Count ?? 0);
          return ValueTask.FromResult<object?>(null);
        }) { LongRunning = maxDuration is { } max ? LongRunningDeclaration.Inline(max) : null });

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(Maintenance) && stage == LifecycleStage.PostInboxInline ? _receptors : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
  }

  private sealed class Budget : IInlineRunBudget {
    public List<(Guid WorkId, TimeSpan MaxDuration)> Allowed { get; } = [];
    public void Allow(Guid workId, TimeSpan maxDuration) => Allowed.Add((workId, maxDuration));
  }

  private static MessageEnvelope<Maintenance> _envelope() => new() {
    MessageId = MessageId.From(TrackedGuid.New()),
    Payload = new Maintenance("x"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
  };

  private static LifecycleExecutionContext _context(Budget? budget, Guid workId) => new() {
    CurrentStage = LifecycleStage.PostInboxInline,
    MessageSource = MessageSource.Inbox,
    RunAllowance = budget is null ? null : new InlineRunAllowance(budget, workId),
  };

  [Test]
  public async Task AStageWithADeclaredReceptor_AllowsItsMaximum_BeforeAnyReceptorRunsAsync() {
    var budget = new Budget();
    var registry = new Registry { Budget = budget };
    registry.Add("Quick", maxDuration: null);
    registry.Add("Rebuild", TimeSpan.FromHours(2));
    var workId = (Guid)TrackedGuid.New();
    var invoker = new ReceptorInvoker(registry, new ServiceCollection().BuildServiceProvider());

    await invoker.InvokeAsync(_envelope(), LifecycleStage.PostInboxInline, _context(budget, workId));

    await Assert.That(budget.Allowed).IsEquivalentTo([(workId, TimeSpan.FromHours(2))]);
    await Assert.That(registry.Ran).IsEquivalentTo(["Quick", "Rebuild"]);
    await Assert.That(registry.AllowedBeforeRun).IsEquivalentTo([1, 1])
      .Because("the allowance covers the whole stage, so it is given before the first receptor starts, declared or not");
  }

  [Test]
  public async Task WithSeveralDeclaredReceptors_TheLargestMaximumIsAllowed_OnceAsync() {
    var budget = new Budget();
    var registry = new Registry { Budget = budget };
    registry.Add("Backfill", TimeSpan.FromMinutes(45));
    registry.Add("Rebuild", TimeSpan.FromHours(3));
    registry.Add("Sweep", TimeSpan.FromHours(1));
    var workId = (Guid)TrackedGuid.New();
    var invoker = new ReceptorInvoker(registry, new ServiceCollection().BuildServiceProvider());

    await invoker.InvokeAsync(_envelope(), LifecycleStage.PostInboxInline, _context(budget, workId));

    await Assert.That(budget.Allowed).IsEquivalentTo([(workId, TimeSpan.FromHours(3))]);
  }

  [Test]
  public async Task AStageWithNoDeclaredReceptor_AllowsNothingAsync() {
    var budget = new Budget();
    var registry = new Registry { Budget = budget };
    registry.Add("Quick", maxDuration: null);
    var invoker = new ReceptorInvoker(registry, new ServiceCollection().BuildServiceProvider());

    await invoker.InvokeAsync(_envelope(), LifecycleStage.PostInboxInline, _context(budget, (Guid)TrackedGuid.New()));

    await Assert.That(budget.Allowed).IsEmpty()
      .Because("a dispatch with no declared receptor keeps the default renewal cap");
    await Assert.That(registry.Ran).IsEquivalentTo(["Quick"]);
  }

  [Test]
  public async Task AnInvocationThatCarriesNoAllowance_RunsADeclaredReceptorAsAnyOtherAsync() {
    var registry = new Registry();
    registry.Add("Rebuild", TimeSpan.FromHours(2));
    var invoker = new ReceptorInvoker(registry, new ServiceCollection().BuildServiceProvider());

    // A lifecycle context without an allowance, and no lifecycle context at all: a local dispatch, an outbox stage.
    await invoker.InvokeAsync(_envelope(), LifecycleStage.PostInboxInline, _context(budget: null, Guid.Empty));
    await invoker.InvokeAsync(_envelope(), LifecycleStage.PostInboxInline);

    await Assert.That(registry.Ran).IsEquivalentTo(["Rebuild", "Rebuild"]);
  }
}
