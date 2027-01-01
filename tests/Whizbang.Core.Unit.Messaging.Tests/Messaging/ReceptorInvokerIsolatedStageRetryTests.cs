// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A stage whose receptors run in isolation (<see cref="IReceptorInvoker.InvokeEveryReceptorAsync"/>, the Distribute
/// stages) gives its claim back when a receptor's failure was reported (#3427), as a stage whose receptor's exception
/// was thrown does (#3364): a stage with a failed receptor has not fired, so an invocation of the same stage for the
/// same message runs it again, whole. A stage whose receptors all succeeded stays claimed, and so does one that ended
/// in a refusal, which is the message's outcome and not a failure.
/// </summary>
/// <remarks>
/// This is the invoker's half only. Nothing in the framework invokes a Distribute stage again for a message whose
/// isolated receptor failed, so no retry follows from the released claim alone (see the issue for the options).
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>fundamentals/lifecycle/lifecycle-stages#distribute-failures</docs>
[Category("Messaging")]
[Category("Lifecycle")]
public class ReceptorInvokerIsolatedStageRetryTests {
  private const LifecycleStage STAGE = LifecycleStage.PostDistributeInline;

  private sealed record Distributed(string Value) : ICommand;

  [Test]
  public async Task AnIsolatedStageWhoseReceptorsFailureWasReported_RunsAgain_WholeWhenTheMessageIsInvokedAgainAsync() {
    var ran = new List<string>();
    var failFirst = true;
    var registry = new ListRegistry(
      _receptor("fails-once", ran, () => {
        if (failFirst) {
          failFirst = false;
          throw new InvalidOperationException("the first attempt fails");
        }
      }),
      _receptor("succeeds", ran, () => { }));
    await using var provider = _providerWithTracker();
    var sink = new RecordingSink();
    var messageId = MessageId.New();

    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);
    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);
    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);

    await Assert.That(sink.Failed).IsEquivalentTo(["fails-once"]);
    await Assert.That(string.Join(",", ran)).IsEqualTo("fails-once,succeeds,fails-once,succeeds")
      .Because("the stage with a reported failure has not fired, so the second invocation runs it, and the stage is retried"
        + " whole: the receptor that succeeded runs again too; the third finds a stage that has fired");
  }

  [Test]
  public async Task AnIsolatedStageWhoseReceptorsAllSucceeded_DoesNotFireAgainForTheSameMessageAsync() {
    var ran = new List<string>();
    var registry = new ListRegistry(_receptor("succeeds", ran, () => { }));
    await using var provider = _providerWithTracker();
    var sink = new RecordingSink();
    var messageId = MessageId.New();

    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);
    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);

    await Assert.That(ran).IsEquivalentTo(["succeeds"]);
    await Assert.That(sink.Failed).IsEmpty();
  }

  [Test]
  public async Task AnIsolatedStageThatEndedInARefusal_KeepsItsClaim_SoTheRefusedMessageIsNotHandledAgainAsync() {
    // #2653: a refusal is the message's outcome. It is not a failure, so nothing is given back to be retried.
    var ran = new List<string>();
    var registry = new ListRegistry(_receptor("refuses", ran, () => throw new CommandRefusedException("out-of-stock", "None left")));
    await using var provider = _providerWithTracker();
    var sink = new RecordingSink();
    var messageId = MessageId.New();

    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);
    // The same message read again: a new envelope, which carries no mark of the refusal.
    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);

    await Assert.That(ran).IsEquivalentTo(["refuses"]);
    await Assert.That(sink.Failed).IsEmpty().Because("a refusal is not reported as a failure");
  }

  [Test]
  public async Task AnIsolatedStageOfOnePerspective_WithAReportedFailure_GivesBackThatPerspectivesClaimAsync() {
    // A perspective-scoped stage is claimed per perspective, so the claim given back has to be that perspective's.
    var ran = new List<string>();
    var failFirst = true;
    var registry = new ListRegistry(_receptor("fails-once", ran, () => {
      if (failFirst) {
        failFirst = false;
        throw new InvalidOperationException("the first attempt fails");
      }
    }));
    await using var provider = _providerWithTracker();
    var sink = new RecordingSink();
    var messageId = MessageId.New();
    var context = new LifecycleExecutionContext { CurrentStage = STAGE, PerspectiveType = typeof(Distributed) };

    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context, sink);
    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context, sink);
    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context, sink);

    await Assert.That(sink.Failed).IsEquivalentTo(["fails-once"]);
    await Assert.That(string.Join(",", ran)).IsEqualTo("fails-once,fails-once")
      .Because("the failed stage's claim for this perspective was given back, so the second invocation runs it;"
        + " the third finds a stage that has fired");
  }

  [Test]
  public async Task WithNoStageTracker_AnIsolatedStageWithAReportedFailure_RunsAgainAsync() {
    var ran = new List<string>();
    var registry = new ListRegistry(_receptor("fails", ran, () => throw new InvalidOperationException("fails")));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var sink = new RecordingSink();
    var messageId = MessageId.New();

    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);
    await new ReceptorInvoker(registry, provider).InvokeEveryReceptorAsync(_envelope(messageId), STAGE, context: null, sink);

    await Assert.That(ran).IsEquivalentTo(["fails", "fails"]);
  }

  // ========================================
  // Helpers
  // ========================================

  private static ReceptorInfo _receptor(string id, List<string> ran, Action body) =>
    new(typeof(Distributed), id, (_, _, _, _, _) => {
      ran.Add(id);
      body();
      return ValueTask.FromResult<object?>(null);
    });

  private static ServiceProvider _providerWithTracker() =>
    new ServiceCollection().AddSingleton(new LifecycleStageTracker()).BuildServiceProvider();

  private static MessageEnvelope<Distributed> _envelope(MessageId messageId) =>
    new() {
      MessageId = messageId,
      Payload = new Distributed("probe"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

  private sealed class RecordingSink : IReceptorFailureSink {
    public List<string> Failed { get; } = [];

    public void OnReceptorFailed(IMessageEnvelope envelope, LifecycleStage stage, string receptorId, Exception exception) =>
      Failed.Add(receptorId);
  }

  private sealed class ListRegistry(params ReceptorInfo[] receptors) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(Distributed) && stage == STAGE ? receptors : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }
}
