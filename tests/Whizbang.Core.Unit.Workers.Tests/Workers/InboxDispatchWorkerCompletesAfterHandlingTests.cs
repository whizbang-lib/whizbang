// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Harness = Whizbang.Core.Tests.Workers.InboxDispatchWorkerReceptorDenialTests.Harness;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3241: an inbox message that names it (<see cref="MessageDispatchContext.CompletesAfterHandling"/>) is completed only once
/// every one of its handlers succeeded, the ones with no <c>[FireAt]</c> included, so a failure is retried and a stop loses
/// nothing. Any other message is completed before its PostInbox handlers run, as always.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#completed-after-handling</docs>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class InboxDispatchWorkerCompletesAfterHandlingTests {
  [Test]
  public async Task TheRow_IsCompleted_OnlyAfterEveryStageAsync() {
    var invoker = new StageInvoker();
    var h = new Harness(invoker);
    invoker.CommitsSoFar = () => h.Commits.All.Count;

    await h.Worker.DispatchQueuedAsync(_work(completesAfterHandling: true), CancellationToken.None);
    await h.Worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(invoker.Ran.Where(r => r.Stage <= LifecycleStage.PostInboxInline && r.Stage != LifecycleStage.ImmediateDetached)).IsEquivalentTo(
      [(LifecycleStage.PreInboxDetached, 0), (LifecycleStage.PreInboxInline, 0), (LifecycleStage.PostInboxDetached, 0), (LifecycleStage.PostInboxInline, 0)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("no handler runs after the row is completed");
    await Assert.That(invoker.Ran.Count(r => r.Stage == LifecycleStage.ImmediateDetached)).IsEqualTo(1);
    await Assert.That((h.Commits.All.Single().InboxCompletion.Status & (int)MessageProcessingStatus.EventStored) != 0).IsTrue();
    await Assert.That(h.Failures.All).IsEmpty();
  }

  [Test]
  [Arguments(LifecycleStage.PreInboxInline)]
  [Arguments(LifecycleStage.PostInboxDetached)]
  [Arguments(LifecycleStage.PostInboxInline)]
  public async Task AFailedHandler_FailsTheAttempt_AndNeverCompletesTheRowAsync(LifecycleStage failing) {
    var invoker = new StageInvoker { FailAt = failing };
    var h = new Harness(invoker);
    var work = _work(completesAfterHandling: true);

    await h.Worker.DispatchQueuedAsync(work, CancellationToken.None);

    await Assert.That(h.Commits.All).IsEmpty().Because("a completed row could not be retried");
    await Assert.That(h.Failures.All.Single().MessageId).IsEqualTo(work.MessageId);
    await Assert.That(h.Inbox.Released).Contains(work.MessageId).Because("the row is free to be claimed for its next attempt");
  }

  [Test]
  public async Task ARetry_RunsTheStageThatFailedAgain_AndNotTheOnesThatSucceededAsync() {
    // The invoker claims a stage before it runs it, as the real one does, so two workers never run it at once.
    var claims = new LifecycleStageTracker();
    var invoker = new StageInvoker { FailAt = LifecycleStage.PostInboxDetached, Claims = claims };
    var h = new Harness(invoker, claims: claims);
    var work = _work(completesAfterHandling: true);

    await h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    invoker.FailAt = null;
    await h.Worker.DispatchQueuedAsync(work with { Attempts = 2 }, CancellationToken.None);
    await h.Worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(invoker.Ran.Select(static r => r.Stage).Where(static s => s is LifecycleStage.PreInboxDetached or LifecycleStage.PreInboxInline
        or LifecycleStage.PostInboxDetached or LifecycleStage.PostInboxInline)).IsEquivalentTo(
      [LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline, LifecycleStage.PostInboxDetached,
        LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a retry that passed over the failed stage would complete the row with its handler never having succeeded");
    await Assert.That(h.Failures.All.Count).IsEqualTo(1);
    await Assert.That(h.Commits.All.Count).IsEqualTo(1);
  }

  [Test]
  public async Task AnyOtherMessage_IsCompletedBeforeItsPostInboxHandlersAsync() {
    var invoker = new StageInvoker();
    var h = new Harness(invoker);
    invoker.CommitsSoFar = () => h.Commits.All.Count;

    await h.Worker.DispatchQueuedAsync(_work(completesAfterHandling: false), CancellationToken.None);

    await Assert.That(invoker.Ran.Single(r => r.Stage == LifecycleStage.PostInboxInline).Commits).IsEqualTo(1);
  }

  [Test]
  public async Task AStateOnlyDelivery_IsCompleted_WithNoHandlerAsync() {
    var invoker = new StageInvoker();
    var h = new Harness(invoker);

    await h.Worker.DispatchQueuedAsync(_work(completesAfterHandling: true, stateOnly: true), CancellationToken.None);

    await Assert.That(invoker.Ran).IsEmpty();
    await Assert.That(h.Commits.All.Count).IsEqualTo(1);
  }

  [Test]
  public async Task TheMark_SurvivesTheWire_AndIsAbsentFromEveryOtherMessageAsync() {
    var options = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var info = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<MessageDispatchContext>)options.GetTypeInfo(typeof(MessageDispatchContext));
    var marked = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox, CompletesAfterHandling = true };

    var json = JsonSerializer.Serialize(marked, info);

    await Assert.That(JsonSerializer.Deserialize(json, info)!.CompletesAfterHandling).IsTrue();
    await Assert.That(JsonSerializer.Serialize(marked with { CompletesAfterHandling = false }, info)).DoesNotContain("\"ca\"");
  }

  private static InboxWork _work(bool completesAfterHandling, bool stateOnly = false) {
    var messageId = (Guid)TrackedGuid.New();
    return new InboxWork {
      MessageId = messageId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(messageId),
        Payload = JsonElement.Parse($$"""{"Id":"{{TrackedGuid.New()}}"}"""),
        Hops = [],
        DispatchContext = new MessageDispatchContext {
          Mode = DispatchModes.Outbox,
          Source = MessageSource.Outbox,
          CompletesAfterHandling = completesAfterHandling,
        },
        StateOnly = stateOnly,
      },
      MessageType = TypeNameFormatter.Format(typeof(InboxDenialProbeEvent)),
      StreamId = (Guid)TrackedGuid.New(),
      PartitionNumber = 1,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
    };
  }

  /// <summary>Records each stage it is asked to run, with how many rows were completed by then, and can fail at one.</summary>
  private sealed class StageInvoker : IReceptorInvoker {
    public ConcurrentQueue<(LifecycleStage Stage, int Commits)> Ran { get; } = new();
    public Func<int> CommitsSoFar { get; set; } = static () => 0;
    public LifecycleStage? FailAt { get; set; }
    public LifecycleStageTracker? Claims { get; init; }

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (Claims is { } claims && !claims.TryClaim(envelope.MessageId.Value, stage)) {
        return ValueTask.CompletedTask;
      }
      Ran.Enqueue((stage, CommitsSoFar()));
      return stage == FailAt ? throw new InvalidOperationException("the handler failed") : ValueTask.CompletedTask;
    }
  }
}
