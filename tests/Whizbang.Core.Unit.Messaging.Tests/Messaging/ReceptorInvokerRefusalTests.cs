// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The receptor invoker, which every worker dispatch path runs receptors through, ends a refusal (#2653): the invocation
/// does not throw, so no worker fails, retries or dead-letters the message; the refusal event is sent the way a returned
/// event is; what the receptor queued before refusing is dropped; and no later stage handles the refused message.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
[Category("Messaging")]
[Category("Lifecycle")]
public class ReceptorInvokerRefusalTests {
  private const LifecycleStage STAGE = LifecycleStage.PreInboxInline;
  private const LifecycleStage LATER_STAGE = LifecycleStage.PostInboxInline;

  private sealed record RefusalProbe(string Value) : ICommand;

  private sealed record ProbeRefused(string Code, string Reason) : IRefusal;

  [Test]
  public async Task InvokeAsync_ReceptorRefuses_DoesNotThrowAndSendsTheDefaultRefusalAsync() {
    var cascader = new RecordingCascader();
    var registry = new StageRegistry().Add(STAGE, _refusing("refuser", new CommandRefusedException("out-of-stock", "None left")));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider, cascader);
    var envelope = _envelope();

    await invoker.InvokeAsync(envelope, STAGE);

    await Assert.That(cascader.Cascaded).Count().IsEqualTo(1)
      .Because("the refusal is the outcome the sender is told about");
    var refused = await Assert.That(cascader.Cascaded[0].Result).IsTypeOf<CommandRefused>();
    await Assert.That(refused!.Code).IsEqualTo("out-of-stock");
    await Assert.That(refused.Reason).IsEqualTo("None left");
    await Assert.That(refused.CommandId).IsEqualTo(envelope.MessageId.Value);
    await Assert.That(cascader.Cascaded[0].Source).IsSameReferenceAs(envelope)
      .Because("the refusal carries the command's correlation and scope, as a returned event does");
  }

  [Test]
  public async Task InvokeAsync_ReceptorRefusesWithItsOwnEvent_SendsThatEventWithTheReceptorsRoutingAsync() {
    var cascader = new RecordingCascader();
    var appRefusal = new ProbeRefused("limit", "Over the limit");
    var receptor = _refusing("refuser", new CommandRefusedException(appRefusal)) with { DefaultRouting = DispatchModes.Outbox };
    var registry = new StageRegistry().Add(STAGE, receptor);
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider, cascader);

    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(cascader.Cascaded[0].Result).IsSameReferenceAs(appRefusal);
    await Assert.That(cascader.Cascaded[0].Routing).IsEqualTo(DispatchModes.Outbox)
      .Because("a refusal is routed by the receptor's default routing, as its returned event would be");
  }

  [Test]
  public async Task InvokeAsync_RefusalWrappedDeepInTheCallChain_IsStillARefusalAsync() {
    var cascader = new RecordingCascader();
    var wrapped = new InvalidOperationException("validation failed", new CommandRefusedException("bad", "Bad input"));
    var registry = new StageRegistry().Add(STAGE, _refusing("refuser", wrapped));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider, cascader);

    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(cascader.Cascaded).Count().IsEqualTo(1);
  }

  [Test]
  public async Task InvokeAsync_NoCascader_RefusalStillEndsWithoutThrowingAsync() {
    var registry = new StageRegistry().Add(STAGE, _refusing("refuser", new CommandRefusedException("c", "r")));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);
  }

  [Test]
  public async Task InvokeAsync_ReceptorRefuses_LogsTheRefusalAtInformationAsync() {
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, _refusing("refuser", new CommandRefusedException("out-of-stock", "None left")));
    await using var provider = new ServiceCollection()
      .AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new ListLoggerProvider(logs)))
      .BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);

    var refusal = logs.Where(l => l.Message.Contains("refused")).ToList();
    await Assert.That(refusal).Count().IsEqualTo(1);
    await Assert.That(refusal[0].Level).IsEqualTo(LogLevel.Information)
      .Because("a refusal is an outcome an operator may want to see, not an error");
    await Assert.That(refusal[0].Message).Contains("refuser").And.Contains("out-of-stock").And.Contains("None left");
  }

  [Test]
  public async Task InvokeAsync_ReceptorRefuses_LaterReceptorsAndTagsDoNotRunAsync() {
    var ran = new List<string>();
    var tags = new CountingTagProcessor();
    var registry = new StageRegistry()
      .Add(STAGE, _refusing("refuser", new CommandRefusedException("c", "r"), ran))
      .Add(STAGE, _recording("after", ran));
    await using var provider = new ServiceCollection().AddSingleton<IMessageTagProcessor>(tags).BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(string.Join(",", ran)).IsEqualTo("refuser")
      .Because("a refused command is not handled any further");
    await Assert.That(tags.Calls).IsEqualTo(0);
  }

  [Test]
  public async Task InvokeAsync_LaterStageOfARefusedMessage_RunsNothingAsync() {
    var ran = new List<string>();
    var registry = new StageRegistry()
      .Add(STAGE, _refusing("validator", new CommandRefusedException("c", "r"), ran))
      .Add(LATER_STAGE, _recording("handler", ran));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var envelope = _envelope();

    await new ReceptorInvoker(registry, provider).InvokeAsync(envelope, STAGE);
    // A later stage may run in another scope, with another invoker, as a detached stage does.
    await new ReceptorInvoker(registry, provider).InvokeAsync(envelope, LATER_STAGE);

    await Assert.That(string.Join(",", ran)).IsEqualTo("validator")
      .Because("a command refused at PreInbox must not reach its PostInbox handler");
  }

  [Test]
  public async Task InvokeEveryReceptorAsync_ReceptorRefuses_IsNotReportedAsAFailureAsync() {
    var cascader = new RecordingCascader();
    var sink = new RecordingSink();
    var registry = new StageRegistry().Add(STAGE, _refusing("refuser", new CommandRefusedException("c", "r")));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider, cascader);

    await invoker.InvokeEveryReceptorAsync(_envelope(), STAGE, null, sink);

    await Assert.That(sink.Failures).IsEmpty().Because("a refusal is an outcome, not a failure");
    await Assert.That(cascader.Cascaded).Count().IsEqualTo(1);
  }

  [Test]
  public async Task InvokeAsync_ReceptorRefusesAfterQueuingAMessage_TheQueuedMessageIsDroppedAsync() {
    // Locks owner decision 5 (#2653): what the receptor queued before refusing is not sent.
    using var outer = DispatchOutboxCollector.BeginCollecting();
    var registry = new StageRegistry().Add(STAGE, new ReceptorInfo(typeof(RefusalProbe), "refuser", (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(_outbox());
      throw new CommandRefusedException("c", "r");
    }));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(outer.Collector.Collected).IsEmpty();
  }

  [Test]
  public async Task InvokeAsync_ReceptorSucceedsAfterQueuingAMessage_TheMessageReachesTheOuterUnitOfWorkAsync() {
    using var outer = DispatchOutboxCollector.BeginCollecting();
    var queued = _outbox();
    DispatchOutboxCollector? seenByBody = null;
    var registry = new StageRegistry().Add(STAGE, new ReceptorInfo(typeof(RefusalProbe), "handler", (_, _, _, _, _) => {
      seenByBody = DispatchOutboxCollector.Current;
      seenByBody!.Add(queued);
      return ValueTask.FromResult<object?>(null);
    }));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(seenByBody).IsNotSameReferenceAs(outer.Collector)
      .Because("the body's writes are held until it returns, so a refusal can drop them");
    await Assert.That(outer.Collector.Collected).IsEquivalentTo([queued]);
  }

  [Test]
  public async Task InvokeAsync_ReceptorSucceedsWithAnOutboxStrategy_TheQueuedMessageIsQueuedAndFlushedAsync() {
    var strategy = new RecordingStrategy();
    var queued = _outbox();
    var registry = new StageRegistry().Add(STAGE, new ReceptorInfo(typeof(RefusalProbe), "handler", (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(queued);
      return ValueTask.FromResult<object?>(null);
    }));
    await using var provider = new ServiceCollection().AddSingleton<IWorkCoordinatorStrategy>(strategy).BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(strategy.Queued).IsEquivalentTo([queued]);
    await Assert.That(strategy.Flushes).IsEqualTo(1)
      .Because("a write the dispatcher would have queued and flushed is queued and flushed when the body returns");
  }

  [Test]
  public async Task InvokeAsync_ReceptorSucceedsWithoutQueuing_NothingIsFlushedAsync() {
    var strategy = new RecordingStrategy();
    var registry = new StageRegistry().Add(STAGE, _recording("handler", []));
    await using var provider = new ServiceCollection().AddSingleton<IWorkCoordinatorStrategy>(strategy).BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);
    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(strategy.Flushes).IsEqualTo(0);
  }

  [Test]
  public async Task InvokeAsync_ReceptorFailsAfterQueuing_TheQueuedMessageIsStillSentAsync() {
    // Only a refusal drops what the body queued; any other failure keeps today's behavior.
    using var outer = DispatchOutboxCollector.BeginCollecting();
    var queued = _outbox();
    var registry = new StageRegistry().Add(STAGE, new ReceptorInfo(typeof(RefusalProbe), "failing", (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(queued);
      throw new InvalidOperationException("boom");
    }));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await Assert.That(async () => await invoker.InvokeAsync(_envelope(), STAGE)).ThrowsExactly<InvalidOperationException>();
    await Assert.That(outer.Collector.Collected).IsEquivalentTo([queued]);
  }

  [Test]
  public async Task InvokeAsync_NoOutbox_TheBodyRunsWithNoCollectorAsync() {
    // With no outbox to write to, nothing is held: the dispatcher keeps treating the host as outbox-less.
    var bodyRan = false;
    DispatchOutboxCollector? seenByBody = null;
    var registry = new StageRegistry().Add(STAGE, new ReceptorInfo(typeof(RefusalProbe), "handler", (_, _, _, _, _) => {
      bodyRan = true;
      seenByBody = DispatchOutboxCollector.Current;
      return ValueTask.FromResult<object?>(null);
    }));
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), STAGE);

    await Assert.That(bodyRan).IsTrue();
    await Assert.That(seenByBody).IsNull();
  }

  // ========================================
  // Helpers
  // ========================================

  private static MessageEnvelope<RefusalProbe> _envelope() =>
    new() {
      MessageId = MessageId.New(),
      Payload = new RefusalProbe("probe"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

  private static OutboxMessage _outbox() => new() {
    MessageId = (Guid)TrackedGuid.New(),
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
    MessageType = "TestApp.E, TestApp",
  };

  private static ReceptorInfo _recording(string id, List<string> ran) =>
    new(typeof(RefusalProbe), id, (_, _, _, _, _) => {
      ran.Add(id);
      return ValueTask.FromResult<object?>(null);
    });

  private static ReceptorInfo _refusing(string id, Exception toThrow, List<string>? ran = null) =>
    new(typeof(RefusalProbe), id, (_, _, _, _, _) => {
      ran?.Add(id);
      throw toThrow;
    });

  private sealed class StageRegistry : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    public StageRegistry Add(LifecycleStage stage, ReceptorInfo receptor) {
      if (!_byStage.TryGetValue(stage, out var list)) {
        list = [];
        _byStage[stage] = list;
      }
      list.Add(receptor);
      return this;
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(RefusalProbe) && _byStage.TryGetValue(stage, out var list) ? list : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  private sealed class RecordingCascader : IEventCascader {
    public List<(object Result, IMessageEnvelope? Source, DispatchModes? Routing)> Cascaded { get; } = [];

    public Task CascadeFromResultAsync(object result, IMessageEnvelope? sourceEnvelope, DispatchModes? receptorDefault = null, CancellationToken cancellationToken = default) {
      Cascaded.Add((result, sourceEnvelope, receptorDefault));
      return Task.CompletedTask;
    }
  }

  private sealed class RecordingSink : IReceptorFailureSink {
    public List<Exception> Failures { get; } = [];

    public void OnReceptorFailed(IMessageEnvelope envelope, LifecycleStage stage, string receptorId, Exception exception) =>
      Failures.Add(exception);
  }

  private sealed class CountingTagProcessor : IMessageTagProcessor {
    public int Calls { get; private set; }

    public ValueTask ProcessTagsAsync(object message, Type messageType, LifecycleStage stage, IScopeContext? scope = null, CancellationToken ct = default) {
      Calls++;
      return ValueTask.CompletedTask;
    }
  }

  private sealed class ListLoggerProvider(List<(LogLevel Level, string Message)> sink) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new ListLogger(sink);

    public void Dispose() {
      // The sink belongs to the test.
    }

    private sealed class ListLogger(List<(LogLevel Level, string Message)> sink) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        lock (sink) {
          sink.Add((logLevel, formatter(state, exception)));
        }
      }
    }
  }

  private sealed class RecordingStrategy : IWorkCoordinatorStrategy {
    public List<OutboxMessage> Queued { get; } = [];
    public int Flushes { get; private set; }
    public void QueueOutboxMessage(OutboxMessage message) => Queued.Add(message);
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      Flushes++;
      return Task.CompletedTask;
    }
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] });
  }
}
