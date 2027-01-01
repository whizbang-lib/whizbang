// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2661: the detached helpers that run a stage on no token caught every <see cref="OperationCanceledException"/> as
/// "shutdown" and said nothing. With no token to cancel, that exception can only come from the receptor (or tag
/// handler) itself, so the stage did not finish and nothing recorded it. Each helper now logs what was canceled: the
/// stage and the message.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/ServiceBusConsumerWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/DestructionStageReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-run-until-the-host-stops</docs>
public partial class DetachedStageCanceledByItsReceptorTests {
  private sealed record CanceledEvent(string Name) : IEvent;

  /// <summary>Throws a receptor's own cancellation at one stage; every other stage completes.</summary>
  private sealed class CancelingAtStageInvoker(LifecycleStage cancelAt) : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
        CancellationToken cancellationToken = default) =>
      stage == cancelAt
        ? ValueTask.FromException(new OperationCanceledException("the receptor gave up"))
        : ValueTask.CompletedTask;
  }

  /// <summary>A tag handler still running when the stage returns, canceled by the test afterwards.</summary>
  private sealed class PendingTagProcessor : IMessageTagProcessor {
    public TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask ProcessTagsAsync(object message, Type messageType, LifecycleStage stage, IScopeContext? scope = null,
        CancellationToken ct = default) => new(Pending.Task);
  }

  private static (ServiceProvider Provider, FakeLogCollector Logs) _provider(Action<IServiceCollection> configure) {
    var collector = new FakeLogCollector();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging(builder => builder.AddProvider(new FakeLoggerProvider(collector)));
    configure(services);
    return (services.BuildServiceProvider(), collector);
  }

  private static MessageEnvelope<IEvent> _eventEnvelope(MessageId id) => new() {
    MessageId = id,
    Payload = new CanceledEvent("canceled"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
  };

  private static InboxWork _inboxWork(MessageId id) => new() {
    MessageId = id.Value,
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = id,
      Payload = JsonSerializer.SerializeToElement(new { Name = "canceled" }),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    },
    MessageType = "Test.CanceledEvent, Test"
  };

  private static LifecycleExecutionContext _context(LifecycleStage stage) => new() {
    CurrentStage = stage,
    MessageSource = MessageSource.Inbox,
    AttemptNumber = 1
  };

  private static bool _loggedCanceled(FakeLogCollector logs, LogLevel level, params string[] identity) =>
    logs.GetSnapshot().Any(r => r.Level == level
      && r.Message.Contains("was canceled", StringComparison.Ordinal)
      && Array.TrueForAll(identity, part => r.Message.Contains(part, StringComparison.Ordinal)));

  [Test]
  public async Task PerspectiveWorker_ADetachedStageItsReceptorCanceled_IsLoggedAsync() {
    var (provider, logs) = _provider(s => s.AddScoped<IReceptorInvoker>(_ => new CancelingAtStageInvoker(LifecycleStage.PostLifecycleDetached)));
    await using var _ = provider;
    var messageId = MessageId.New();

    await PerspectiveWorker.FireDetachedStageStaticAsync(provider.GetRequiredService<IServiceScopeFactory>(),
      _eventEnvelope(messageId), LifecycleStage.PostLifecycleDetached, _context(LifecycleStage.PostLifecycleDetached));

    await Assert.That(_loggedCanceled(logs, LogLevel.Warning, nameof(LifecycleStage.PostLifecycleDetached), messageId.Value.ToString())).IsTrue()
      .Because("a stage its receptor canceled did not finish; the stage and the message say which delivery lost it");
  }

  [Test]
  public async Task TransportConsumer_ADetachedStageItsReceptorCanceled_IsLoggedAsync() {
    var (provider, logs) = _provider(s => s.AddScoped<IReceptorInvoker>(_ => new CancelingAtStageInvoker(LifecycleStage.PostAllPerspectivesDetached)));
    await using var _ = provider;
    var messageId = MessageId.New();
    var work = _inboxWork(messageId);
    var started = new ConcurrentQueue<Task>();

    await TransportConsumerWorker.InvokePostLifecycleForEventAsync(work, work.Envelope, new CancelingAtStageInvoker(LifecycleStage.ImmediateDetached),
      _context(LifecycleStage.PostInboxInline), provider, CancellationToken.None, started.Enqueue);
    await Task.WhenAll(started);

    await Assert.That(_loggedCanceled(logs, LogLevel.Warning, nameof(LifecycleStage.PostAllPerspectivesDetached), messageId.Value.ToString())).IsTrue();
  }

  [Test]
  public async Task ServiceBusConsumer_ADetachedStageItsReceptorCanceled_IsLoggedAsync() {
    var (provider, logs) = _provider(s => s.AddScoped<IReceptorInvoker>(_ => new CancelingAtStageInvoker(LifecycleStage.PostLifecycleDetached)));
    await using var _ = provider;
    var messageId = MessageId.New();
    var work = _inboxWork(messageId);
    var started = new ConcurrentQueue<Task>();

    await ServiceBusConsumerWorker.InvokePostLifecycleForEventAsync(work, work.Envelope, new CancelingAtStageInvoker(LifecycleStage.ImmediateDetached),
      _context(LifecycleStage.PostInboxInline), provider, started.Enqueue, CancellationToken.None);
    await Task.WhenAll(started);

    await Assert.That(_loggedCanceled(logs, LogLevel.Warning, nameof(LifecycleStage.PostLifecycleDetached), messageId.Value.ToString())).IsTrue();
  }

  [Test]
  public async Task DestructionStage_ADetachedStageItsReceptorCanceled_IsLoggedAsync(CancellationToken cancellationToken) {
    var (provider, logs) = _provider(s => s.AddScoped<IReceptorInvoker>(_ => new CancelingAtStageInvoker(LifecycleStage.PreDestructionDetached)));
    await using var _ = provider;
    var messageId = MessageId.New();

    await DestructionStageReceptors.FirePreAsync(provider, [_eventEnvelope(messageId)], CancellationToken.None);
    await provider.GetRequiredService<DetachedLifecycleWork>().DrainAsync(cancellationToken);

    await Assert.That(_loggedCanceled(logs, LogLevel.Warning, nameof(LifecycleStage.PreDestructionDetached), messageId.Value.ToString())).IsTrue();
  }

  [Test]
  public async Task TagHandling_ATagHandlerCanceledAfterTheStageReturned_IsLoggedAsync(CancellationToken cancellationToken) {
    var tags = new PendingTagProcessor();
    var (provider, logs) = _provider(s => {
      s.AddSingleton<IMessageTagProcessor>(tags);
      s.AddSingleton<IReceptorRegistry>(NullReceptorRegistry.Instance);
    });
    await using var _ = provider;
    await using var scope = provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(NullReceptorRegistry.Instance, scope.ServiceProvider);

    await invoker.InvokeAsync(_eventEnvelope(MessageId.New()), LifecycleStage.PostLifecycleInline, _context(LifecycleStage.PostLifecycleInline), cancellationToken);
    tags.Pending.SetCanceled(CancellationToken.None);
    await provider.GetRequiredService<DetachedLifecycleWork>().DrainAsync(cancellationToken);

    await Assert.That(_loggedCanceled(logs, LogLevel.Information, nameof(LifecycleStage.PostLifecycleInline), nameof(CanceledEvent))).IsTrue()
      .Because("a tag handler that was canceled did not finish its side effect, and that is recorded");
  }

  [Test]
  public async Task TagHandling_ACanceledTagHandlerWithNoLoggerFactory_EndsQuietlyAsync(CancellationToken cancellationToken) {
    var tags = new PendingTagProcessor();
    var work = new DetachedLifecycleWork();
    var services = new ServiceCollection();
    services.AddSingleton<IMessageTagProcessor>(tags);
    services.AddSingleton(work);
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(NullReceptorRegistry.Instance, scope.ServiceProvider);

    await invoker.InvokeAsync(_eventEnvelope(MessageId.New()), LifecycleStage.PostLifecycleInline, _context(LifecycleStage.PostLifecycleInline), cancellationToken);
    await Assert.That(work.InFlightCount).IsEqualTo(1)
      .Because("the tag handler is still running when the stage returns");
    tags.Pending.SetCanceled(CancellationToken.None);
    await work.DrainAsync(cancellationToken);

    await Assert.That(work.InFlightCount).IsEqualTo(0)
      .Because("with nowhere to log, the canceled handler still ends without faulting its observer");
  }

  [Test]
  public async Task TagHandling_ACanceledTagHandlerWithInformationLoggingOff_IsNotLoggedAsync(CancellationToken cancellationToken) {
    var tags = new PendingTagProcessor();
    var collector = new FakeLogCollector();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging(builder => builder.AddProvider(new FakeLoggerProvider(collector)).SetMinimumLevel(LogLevel.Warning));
    services.AddSingleton<IMessageTagProcessor>(tags);
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(NullReceptorRegistry.Instance, scope.ServiceProvider);

    await invoker.InvokeAsync(_eventEnvelope(MessageId.New()), LifecycleStage.PostLifecycleInline, _context(LifecycleStage.PostLifecycleInline), cancellationToken);
    tags.Pending.SetCanceled(CancellationToken.None);
    await provider.GetRequiredService<DetachedLifecycleWork>().DrainAsync(cancellationToken);

    await Assert.That(_loggedCanceled(collector, LogLevel.Information, nameof(LifecycleStage.PostLifecycleInline))).IsFalse()
      .Because("the message type is formatted only when the line will be written");
  }
}
