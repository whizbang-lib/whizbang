// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The lifecycle stage tracker stops one message's stage from firing twice in a process, and a stage that failed has
/// not fired (#3419). A worker that retries a message whose receptor threw invokes the same stage for the same message
/// id again: the receptor runs again, where it was once skipped as already fired and the retry completed the message
/// with its receptor never having succeeded. A stage that succeeded stays claimed, and so does a stage still running.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/LifecycleStageTracker.cs</code-under-test>
/// <docs>fundamentals/receptors/exactly-once-firing#a-failed-stage-has-not-fired</docs>
[Category("Messaging")]
[Category("Lifecycle")]
public class ReceptorInvokerStageRetryTests {
  private const LifecycleStage STAGE = LifecycleStage.PreOutboxInline;

  private sealed record RetriedMessage(string Value) : IMessage;

  private sealed class FirstPerspective;

  private sealed class SecondPerspective;

  [Test]
  public async Task AStageWhoseReceptorThrew_RunsAgainWhenTheMessageIsRetriedAsync() {
    var runs = 0;
    var registry = new ListRegistry(new ReceptorInfo(typeof(RetriedMessage), "throws-once", (_, _, _, _, _) =>
      ++runs == 1 ? throw new InvalidOperationException("the first attempt fails") : ValueTask.FromResult<object?>(null)));
    await using var provider = _providerWithTracker();
    var messageId = MessageId.New();

    await Assert.That(async () => await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE))
      .ThrowsExactly<InvalidOperationException>();
    // The retry: the row is read again, so it is a new envelope with the same message id, in the same process.
    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE);

    await Assert.That(runs).IsEqualTo(2)
      .Because("a stage whose receptor threw has not fired, so the retry of the message runs the receptor again");
  }

  [Test]
  public async Task AStageThatSucceeded_DoesNotFireAgainForTheSameMessage_EvenAfterAFailedStageWasRetriedAsync() {
    var runs = 0;
    var registry = new ListRegistry(new ReceptorInfo(typeof(RetriedMessage), "throws-once", (_, _, _, _, _) =>
      ++runs == 1 ? throw new InvalidOperationException("the first attempt fails") : ValueTask.FromResult<object?>(null)));
    await using var provider = _providerWithTracker();
    var messageId = MessageId.New();

    await Assert.That(async () => await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE))
      .ThrowsExactly<InvalidOperationException>();
    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE);
    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE);

    await Assert.That(runs).IsEqualTo(2)
      .Because("the retry succeeded, so the stage has fired and a third invocation of the same message is skipped");
  }

  [Test]
  public async Task WhileAStageIsRunning_AnotherInvocationOfTheSameMessageIsSkipped_AndItsFailureLetsTheNextOneRunAsync() {
    var runs = 0;
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var registry = new ListRegistry(new ReceptorInfo(typeof(RetriedMessage), "held", async (_, _, _, _, _) => {
      if (++runs == 1) {
        entered.SetResult();
        await release.Task;
        throw new InvalidOperationException("the first attempt fails");
      }
      return null;
    }));
    await using var provider = _providerWithTracker();
    var messageId = MessageId.New();

    var first = new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE).AsTask();
    await entered.Task;
    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE);
    await Assert.That(runs).IsEqualTo(1)
      .Because("the stage is still running for this message, so a second worker's invocation is skipped");

    release.SetResult();
    await Assert.That(async () => await first).ThrowsExactly<InvalidOperationException>();
    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE);

    await Assert.That(runs).IsEqualTo(2).Because("the running stage failed, so the next invocation runs it");
  }

  [Test]
  public async Task APerspectiveStageWhoseReceptorThrew_RunsAgainForThatPerspectiveOnly_OnRetryAsync() {
    var ran = new List<string>();
    var failFirst = true;
    var running = "";
    var registry = new ListRegistry(LifecycleStage.PostPerspectiveInline,
      new ReceptorInfo(typeof(RetriedMessage), "per-perspective", (_, _, _, _, _) => {
        ran.Add(running);
        if (running == nameof(FirstPerspective) && failFirst) {
          failFirst = false;
          throw new InvalidOperationException("the first perspective's stage fails once");
        }
        return ValueTask.FromResult<object?>(null);
      }));
    await using var provider = _providerWithTracker();
    var messageId = MessageId.New();
    ValueTask invokeForAsync<TPerspective>() {
      running = typeof(TPerspective).Name;
      return new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), LifecycleStage.PostPerspectiveInline,
        new LifecycleExecutionContext {
          CurrentStage = LifecycleStage.PostPerspectiveInline,
          MessageSource = MessageSource.Local,
          AttemptNumber = 1,
          PerspectiveType = typeof(TPerspective),
        });
    }

    await Assert.That(async () => await invokeForAsync<FirstPerspective>()).ThrowsExactly<InvalidOperationException>();
    await invokeForAsync<SecondPerspective>();
    // The retry invokes the stage for both perspectives again.
    await invokeForAsync<FirstPerspective>();
    await invokeForAsync<SecondPerspective>();

    await Assert.That(string.Join(",", ran))
      .IsEqualTo($"{nameof(FirstPerspective)},{nameof(SecondPerspective)},{nameof(FirstPerspective)}")
      .Because("only the perspective whose stage failed runs it again; the one that succeeded has fired");
  }

  [Test]
  public async Task AStageWhoseTagProcessingThrew_RunsAgainWhenTheMessageIsRetriedAsync() {
    var runs = 0;
    var registry = new ListRegistry(new ReceptorInfo(typeof(RetriedMessage), "recording", (_, _, _, _, _) => {
      runs++;
      return ValueTask.FromResult<object?>(null);
    }));
    var tags = new ThrowingOnceTagProcessor();
    await using var provider = new ServiceCollection()
      .AddSingleton(new LifecycleStageTracker())
      .AddSingleton<IMessageTagProcessor>(tags)
      .BuildServiceProvider();
    var messageId = MessageId.New();

    await Assert.That(async () => await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE))
      .ThrowsExactly<InvalidOperationException>();
    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE);

    await Assert.That(tags.Calls).IsEqualTo(2)
      .Because("the stage threw while processing its tags, so it has not fired and the retry runs it whole");
    await Assert.That(runs).IsEqualTo(2);
  }

  [Test]
  public async Task WithNoStageTracker_AStageWhoseReceptorThrew_RunsAgainAsync() {
    var runs = 0;
    var registry = new ListRegistry(new ReceptorInfo(typeof(RetriedMessage), "throws-once", (_, _, _, _, _) =>
      ++runs == 1 ? throw new InvalidOperationException("the first attempt fails") : ValueTask.FromResult<object?>(null)));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var messageId = MessageId.New();

    await Assert.That(async () => await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE))
      .ThrowsExactly<InvalidOperationException>();
    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(messageId), STAGE);

    await Assert.That(runs).IsEqualTo(2);
  }

  // ========================================
  // Helpers
  // ========================================

  private static ServiceProvider _providerWithTracker() =>
    new ServiceCollection().AddSingleton(new LifecycleStageTracker()).BuildServiceProvider();

  private static MessageEnvelope<RetriedMessage> _envelope(MessageId messageId) =>
    new() {
      MessageId = messageId,
      Payload = new RetriedMessage("probe"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

  private sealed class ListRegistry(LifecycleStage registeredAt, params ReceptorInfo[] receptors) : IReceptorRegistry {
    public ListRegistry(params ReceptorInfo[] receptors) : this(STAGE, receptors) { }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(RetriedMessage) && stage == registeredAt ? receptors : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  private sealed class ThrowingOnceTagProcessor : IMessageTagProcessor {
    public int Calls { get; private set; }

    public ValueTask ProcessTagsAsync(object message, Type messageType, LifecycleStage stage, IScopeContext? scope = null, CancellationToken ct = default) =>
      ++Calls == 1 ? throw new InvalidOperationException("tag processing fails once") : ValueTask.CompletedTask;
  }
}
