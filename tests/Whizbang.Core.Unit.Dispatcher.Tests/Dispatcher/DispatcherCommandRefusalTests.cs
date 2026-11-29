// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

namespace Whizbang.Core.Tests.Dispatcher.RefusalHome {
  /// <summary>A command this service owns and handles locally.</summary>
  public record ReserveSeat(string Seat);
}

namespace Whizbang.Core.Tests.Dispatcher.RefusalElsewhere {
  /// <summary>A command another service owns, so a send of it goes to the outbox.</summary>
  public record NotifyVenue(string Seat);
}

namespace Whizbang.Core.Tests.Dispatcher {
  /// <summary>
  /// A local caller (<c>SendAsync</c> handled in process) gets a receptor's refusal as its exception (#2653), and what
  /// the receptor queued before refusing never reaches the outbox. Any other failure keeps sending what was queued.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
  [Category("Dispatcher")]
  public class DispatcherCommandRefusalTests {
    private static readonly string[] _ownedDomains = ["Whizbang.Core.Tests.Dispatcher.RefusalHome"];

    [Test]
    public async Task SendAsync_HandlerRefusesAfterQueuing_CallerGetsTheRefusalAndNothingQueuedIsSentAsync() {
      // Locks owner decisions 4 and 5 (#2653) on the local path.
      var strategy = new RecordingStrategy();
      var dispatcher = _dispatcher(_provider(strategy), new CommandRefusedException("taken", "Seat taken"));

      var refused = await Assert.That(async () => await dispatcher.SendAsync(new ReserveSeat("A1")))
        .ThrowsExactly<CommandRefusedException>();

      await Assert.That(refused!.Code).IsEqualTo("taken");
      await Assert.That(strategy.Queued).IsEmpty()
        .Because("the send the handler made before refusing is dropped");
    }

    [Test]
    public async Task SendAsync_HandlerSucceedsAfterQueuing_TheQueuedSendReachesTheOutboxAsync() {
      var strategy = new RecordingStrategy();
      var dispatcher = _dispatcher(_provider(strategy), toThrow: null);

      await dispatcher.SendAsync(new ReserveSeat("A1"));

      await Assert.That(strategy.Queued.Select(m => m.MessageType)).IsEquivalentTo([_wireName(typeof(NotifyVenue))]);
      await Assert.That(strategy.Flushes).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task SendAsync_HandlerFailsAfterQueuing_TheQueuedSendIsStillSentAsync() {
      var strategy = new RecordingStrategy();
      var dispatcher = _dispatcher(_provider(strategy), new InvalidOperationException("boom"));

      await Assert.That(async () => await dispatcher.SendAsync(new ReserveSeat("A1"))).ThrowsExactly<InvalidOperationException>();

      await Assert.That(strategy.Queued.Select(m => m.MessageType)).IsEquivalentTo([_wireName(typeof(NotifyVenue))])
        .Because("only a refusal drops what the handler queued");
    }

    [Test]
    public async Task SendAsync_NoOutbox_HandlerRunsWithNoCollectorAndTheRefusalReachesTheCallerAsync() {
      DispatchOutboxCollector? seen = null;
      var ran = false;
      var dispatcher = new RefusalDispatcher(_provider(strategy: null), _ => {
        ran = true;
        seen = DispatchOutboxCollector.Current;
        throw new CommandRefusedException("c", "r");
      });

      await Assert.That(async () => await dispatcher.SendAsync(new ReserveSeat("A1"))).ThrowsExactly<CommandRefusedException>();

      await Assert.That(ran).IsTrue();
      await Assert.That(seen).IsNull().Because("a host without an outbox must still be treated as one");
    }

    [Test]
    public async Task SendAsync_StrategyRegisteredButResolvesToNothing_HeldWritesFailLoudlyAsync() {
      var services = _services(strategy: null);
      services.AddScoped<IWorkCoordinatorStrategy>(_ => null!);
      var dispatcher = _dispatcher(services.BuildServiceProvider(), toThrow: null);

      await Assert.That(async () => await dispatcher.SendAsync(new ReserveSeat("A1"))).ThrowsExactly<InvalidOperationException>();
    }

    // ========================================
    // Helpers
    // ========================================

    private static string _wireName(Type type) => type.AssemblyQualifiedName ?? type.Name;

    private static RefusalDispatcher _dispatcher(IServiceProvider sp, Exception? toThrow) {
      RefusalDispatcher? dispatcher = null;
      dispatcher = new RefusalDispatcher(sp, async _ => {
        await dispatcher!.SendAsync(new NotifyVenue("A1"));
        if (toThrow is not null) {
          throw toThrow;
        }
      });
      return dispatcher;
    }

    private static ServiceProvider _provider(IWorkCoordinatorStrategy? strategy) => _services(strategy).BuildServiceProvider();

    private static ServiceCollection _services(IWorkCoordinatorStrategy? strategy) {
      var services = new ServiceCollection();
      var routing = new RoutingOptions();
      routing.OwnDomains(_ownedDomains);
      services.AddSingleton<IOptions<RoutingOptions>>(Options.Create(routing));
      services.AddSingleton<IEnvelopeSerializer>(new StubEnvelopeSerializer());
      if (strategy is not null) {
        services.AddSingleton(strategy);
      }
      return services;
    }

    private sealed class RefusalDispatcher(IServiceProvider sp, VoidReceptorInvoker handler)
      : Core.Dispatcher(sp, new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
        envelopeSerializer: new StubEnvelopeSerializer()) {
      protected override ReceptorInvoker<TResult>? GetReceptorInvoker<TResult>(object message, Type messageType) => null;

      protected override VoidReceptorInvoker? GetVoidReceptorInvoker(object message, Type messageType) =>
        messageType == typeof(ReserveSeat) ? handler : null;

      protected override ReceptorPublisher<TEvent> GetReceptorPublisher<TEvent>(TEvent eventData, Type eventType) =>
        _ => Task.CompletedTask;

      protected override Func<object, IMessageEnvelope?, CancellationToken, Task>? GetUntypedReceptorPublisher(Type eventType) => null;

      protected override SyncReceptorInvoker<TResult>? GetSyncReceptorInvoker<TResult>(object message, Type messageType) => null;

      protected override VoidSyncReceptorInvoker? GetVoidSyncReceptorInvoker(object message, Type messageType) => null;

      protected override Func<object, ValueTask<object?>>? GetReceptorInvokerAny(object message, Type messageType) => null;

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
        Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    }
  }
}
