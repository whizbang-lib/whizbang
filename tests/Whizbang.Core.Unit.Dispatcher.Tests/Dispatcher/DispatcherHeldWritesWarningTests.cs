// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Dispatcher.RefusalElsewhere;
using Whizbang.Core.Tests.Dispatcher.RefusalHome;

#pragma warning disable RCS1163 // Unused parameter: fake receptor delegates match the interface signatures.

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// A local caller's handler that holds its writes past the threshold says so at release (#2782), naming the receptor the
/// generated local dispatch entered, as the receptor invoker's handlings do.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/HeldWritesWatch.cs</code-under-test>
[Category("Dispatcher")]
public class DispatcherHeldWritesWarningTests {
  private static readonly string[] _ownedDomains = ["Whizbang.Core.Tests.Dispatcher.RefusalHome"];

  [Test]
  public async Task LocalInvokeAsync_HandlerHoldsItsSendPastTheThreshold_WarnsNamingTheReceptorAndMessageAsync() {
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var strategy = new RecordingStrategy();
    var dispatcher = _dispatcher(time, logs, strategy, works: TimeSpan.FromSeconds(7), receptorName: "SeatReceptor");

    await dispatcher.LocalInvokeAsync(new ReserveSeat("A1"));

    var warnings = logs.Where(l => l.Level == LogLevel.Warning).ToList();
    await Assert.That(warnings).Count().IsEqualTo(1);
    await Assert.That(warnings[0].Message)
      .Contains("SeatReceptor").And.Contains(nameof(ReserveSeat)).And.Contains("1 outbox write").And.Contains("7.0 s");
    await Assert.That(strategy.Queued).Count().IsEqualTo(1).Because("the held send is still released");
  }

  [Test]
  public async Task LocalInvokeAsync_HandlerHoldsItsSendsUnderTheThreshold_DoesNotWarnAsync() {
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var dispatcher = _dispatcher(time, logs, new RecordingStrategy(), works: TimeSpan.FromSeconds(1), receptorName: "SeatReceptor");

    await dispatcher.LocalInvokeAsync(new ReserveSeat("A1"));
    await dispatcher.LocalInvokeAsync(new ReserveSeat("A2"));

    await Assert.That(logs.Where(l => l.Level == LogLevel.Warning)).IsEmpty();
  }

  [Test]
  public async Task LocalInvokeAsync_HandlerNamesNoReceptor_WarningSaysSoAsync() {
    // A hand-written lookup may reach a handler without entering a named handling: the warning still fires.
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var dispatcher = _dispatcher(time, logs, new RecordingStrategy(), works: TimeSpan.FromSeconds(7), receptorName: null);

    await dispatcher.LocalInvokeAsync(new ReserveSeat("A1"));

    var warnings = logs.Where(l => l.Level == LogLevel.Warning).ToList();
    await Assert.That(warnings).Count().IsEqualTo(1);
    await Assert.That(warnings[0].Message).Contains("an unnamed receptor").And.Contains(nameof(ReserveSeat));
  }

  private static HoldingDispatcher _dispatcher(FakeTimeProvider time, List<(LogLevel Level, string Message)> logs,
      RecordingStrategy strategy, TimeSpan works, string? receptorName) {
    var services = new ServiceCollection();
    var routing = new RoutingOptions();
    routing.OwnDomains(_ownedDomains);
    services.AddSingleton<IOptions<RoutingOptions>>(Options.Create(routing));
    services.AddSingleton<IEnvelopeSerializer>(new StubEnvelopeSerializer());
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    services.AddSingleton<TimeProvider>(time);
    services.AddLogging(builder => builder.AddProvider(new ListLoggerProvider(logs)));
    HoldingDispatcher? dispatcher = null;
    dispatcher = new HoldingDispatcher(services.BuildServiceProvider(), receptorName, async () => {
      await dispatcher!.SendAsync(new NotifyVenue("A1"));
      time.Advance(works);
    });
    return dispatcher;
  }

  private sealed class HoldingDispatcher(IServiceProvider sp, string? receptorName, Func<Task> body)
    : Core.Dispatcher(sp, new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      envelopeSerializer: new StubEnvelopeSerializer()) {
    protected override VoidReceptorInvoker? GetVoidReceptorInvoker(object message, Type messageType) {
      if (messageType != typeof(ReserveSeat)) {
        return null;
      }
      if (receptorName is null) {
        return async _ => await body();
      }
      return async _ => {
        // As generated local dispatch does around every receptor body
        using (EnterLocalReceptorHandling(receptorName)) {
          await body();
        }
      };
    }

    protected override ReceptorInvoker<TResult>? GetReceptorInvoker<TResult>(object message, Type messageType) => null;

    protected override Func<object, ValueTask<object?>>? GetReceptorInvokerAny(object message, Type messageType) => null;

    protected override Func<object, IMessageEnvelope?, CancellationToken, Task<TAnswer?>>? GetLocalReceptorRunner<TAnswer>(Type messageType, bool wantsAnswer) where TAnswer : default =>
      null;

    protected override ReceptorPublisher<TEvent> GetReceptorPublisher<TEvent>(TEvent eventData, Type eventType) =>
      _ => Task.CompletedTask;

    protected override Func<object, IMessageEnvelope?, CancellationToken, Task>? GetUntypedReceptorPublisher(Type eventType) => null;

    protected override SyncReceptorInvoker<TResult>? GetSyncReceptorInvoker<TResult>(object message, Type messageType) => null;

    protected override VoidSyncReceptorInvoker? GetVoidSyncReceptorInvoker(object message, Type messageType) => null;

    protected override DispatchModes? GetReceptorDefaultRouting(Type messageType) => null;

    protected override Task CascadeToOutboxAsync(IMessage message, Type messageType, IMessageEnvelope? sourceEnvelope = null, Guid? eventId = null) =>
      Task.CompletedTask;
  }

  private sealed class StubEnvelopeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var jsonEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = envelope.MessageId,
        Payload = JsonSerializer.SerializeToElement(new { }),
        Hops = envelope.Hops?.ToList() ?? [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      var messageType = typeof(TMessage).AssemblyQualifiedName ?? typeof(TMessage).Name;
      return new SerializedEnvelope(jsonEnvelope, $"Envelope[[{messageType}]]", messageType);
    }

    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => new();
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
    private readonly List<OutboxMessage> _queued = [];
    public IReadOnlyList<OutboxMessage> Queued { get { lock (_queued) { return [.. _queued]; } } }
    public void QueueOutboxMessage(OutboxMessage message) {
      lock (_queued) {
        _queued.Add(message);
      }
    }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
  }
}
