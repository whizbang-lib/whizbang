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
  /// A local caller gets a receptor's refusal as its exception (#2653), and what the receptor queued before refusing
  /// never reaches the outbox, on every local path: <c>SendAsync</c>, every <c>LocalInvokeAsync</c> shape, a receptor
  /// another assembly contributes, one registered at runtime, and several receptors run in priority order. Any other
  /// failure keeps sending what was queued, and a host without an outbox holds nothing.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
  [Category("Dispatcher")]
  public class DispatcherCommandRefusalTests {
    private static readonly string[] _ownedDomains = ["Whizbang.Core.Tests.Dispatcher.RefusalHome"];

    /// <summary>Where the local handler comes from and which public call reaches it.</summary>
    public enum Shape {
      SendOwnVoid,
      LocalInvokeGenericOwnVoid,
      LocalInvokeObjectOwnVoid,
      LocalInvokeOwnResult,
      LocalInvokeOwnAny,
      LocalInvokeForeignVoid,
      LocalInvokeForeignResult,
      LocalInvokeForeignAny,
      LocalInvokeRuntimeRegistration,
      LocalInvokeEveryReceptorVoid,
      SendEveryReceptorResult,
    }

    public static IEnumerable<Shape> Shapes() => Enum.GetValues<Shape>();

    [Test]
    [MethodDataSource(nameof(Shapes))]
    public async Task LocalPath_HandlerRefusesAfterQueuing_CallerGetsTheRefusalAndNothingQueuedIsSentAsync(Shape shape) {
      // Locks owner decisions 4 and 5 (#2653) on every local path.
      var strategy = new RecordingStrategy();
      var harness = new Harness(shape, strategy, toThrow: new CommandRefusedException("taken", "Seat taken"));

      var refused = await Assert.That(harness.RunAsync).ThrowsExactly<CommandRefusedException>();

      await Assert.That(refused!.Code).IsEqualTo("taken");
      await Assert.That(harness.HandlerRan).IsTrue().Because("the handler must have run on this path");
      await Assert.That(strategy.Queued).IsEmpty().Because("the send the handler made before refusing is dropped");
    }

    [Test]
    [MethodDataSource(nameof(Shapes))]
    public async Task LocalPath_HandlerSucceedsAfterQueuing_TheQueuedSendReachesTheOutboxAsync(Shape shape) {
      var strategy = new RecordingStrategy();
      var harness = new Harness(shape, strategy, toThrow: null);

      await harness.RunAsync();

      await Assert.That(strategy.Queued.Select(m => m.MessageType)).IsEquivalentTo([_wireName(typeof(NotifyVenue))]);
      await Assert.That(strategy.Flushes).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    [MethodDataSource(nameof(Shapes))]
    public async Task LocalPath_NoOutbox_HandlerRunsWithNoCollectorAndTheRefusalReachesTheCallerAsync(Shape shape) {
      var harness = new Harness(shape, strategy: null, toThrow: new CommandRefusedException("c", "r"), queue: false);

      await Assert.That(harness.RunAsync).ThrowsExactly<CommandRefusedException>();

      await Assert.That(harness.HandlerRan).IsTrue();
      await Assert.That(harness.CollectorSeenByHandler).IsNull().Because("a host without an outbox must still be treated as one");
    }

    [Test]
    public async Task SendAsync_HandlerFailsAfterQueuing_TheQueuedSendIsStillSentAsync() {
      var strategy = new RecordingStrategy();
      var harness = new Harness(Shape.SendOwnVoid, strategy, new InvalidOperationException("boom"));

      await Assert.That(harness.RunAsync).ThrowsExactly<InvalidOperationException>();

      await Assert.That(strategy.Queued.Select(m => m.MessageType)).IsEquivalentTo([_wireName(typeof(NotifyVenue))])
        .Because("only a refusal drops what the handler queued");
    }

    [Test]
    public async Task SendAsync_StrategyRegisteredButResolvesToNothing_HeldWritesFailLoudlyAsync() {
      var harness = new Harness(Shape.SendOwnVoid, strategy: null, toThrow: null,
        configure: services => services.AddScoped<IWorkCoordinatorStrategy>(_ => null!));

      await Assert.That(harness.RunAsync).ThrowsExactly<InvalidOperationException>();
    }

    // ========================================
    // Helpers
    // ========================================

    private static string _wireName(Type type) => type.AssemblyQualifiedName ?? type.Name;

    private sealed class Harness {
      private readonly Shape _shape;
      private readonly RefusalDispatcher _dispatcher;

      public Harness(Shape shape, IWorkCoordinatorStrategy? strategy, Exception? toThrow, bool queue = true,
          Action<ServiceCollection>? configure = null) {
        _shape = shape;
        RefusalDispatcher? dispatcher = null;
        async ValueTask<object?> handler(object message) {
          HandlerRan = true;
          CollectorSeenByHandler = DispatchOutboxCollector.Current;
          if (queue) {
            await dispatcher!.SendAsync(new NotifyVenue("A1"));
          }
          if (toThrow is not null) {
            throw toThrow;
          }
          return "ok";
        }

        var services = new ServiceCollection();
        var routing = new RoutingOptions();
        routing.OwnDomains(_ownedDomains);
        services.AddSingleton<IOptions<RoutingOptions>>(Options.Create(routing));
        services.AddSingleton<IEnvelopeSerializer>(new StubEnvelopeSerializer());
        if (strategy is not null) {
          services.AddSingleton(strategy);
        }
        if (shape is Shape.LocalInvokeForeignVoid or Shape.LocalInvokeForeignResult or Shape.LocalInvokeForeignAny) {
          services.AddSingleton<IReceptorLookup>(new ForeignLookup(shape, handler));
        }
        if (shape == Shape.LocalInvokeRuntimeRegistration) {
          services.AddSingleton<IReceptorRegistry>(new RuntimeRegistry(
            new ReceptorInfo(typeof(ReserveSeat), "runtime-reserve", (_, msg, _, _, _) => handler(msg), RuntimeInstance: new object())));
        }
        configure?.Invoke(services);
        dispatcher = new RefusalDispatcher(services.BuildServiceProvider(), shape, handler);
        _dispatcher = dispatcher;
      }

      public bool HandlerRan { get; private set; }
      public DispatchOutboxCollector? CollectorSeenByHandler { get; private set; }

      public async Task RunAsync() {
        var command = new ReserveSeat("A1");
        switch (_shape) {
          case Shape.SendOwnVoid:
          case Shape.SendEveryReceptorResult:
            await _dispatcher.SendAsync(command);
            break;
          case Shape.LocalInvokeGenericOwnVoid:
            await _dispatcher.LocalInvokeAsync(command);
            break;
          case Shape.LocalInvokeOwnResult:
          case Shape.LocalInvokeForeignResult:
            await _dispatcher.LocalInvokeAsync<string>((object)command);
            break;
          default:
            await _dispatcher.LocalInvokeAsync((object)command);
            break;
        }
      }
    }

    private sealed class RefusalDispatcher(IServiceProvider sp, Shape shape, Func<object, ValueTask<object?>> handler)
      : Core.Dispatcher(sp, new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
        envelopeSerializer: new StubEnvelopeSerializer()) {
      private bool _handles(Type messageType, params Shape[] shapes) => messageType == typeof(ReserveSeat) && shapes.Contains(shape);

      protected override ReceptorInvoker<TResult>? GetReceptorInvoker<TResult>(object message, Type messageType) =>
        _handles(messageType, Shape.LocalInvokeOwnResult) ? async msg => (TResult)(await handler(msg))! : null;

      protected override VoidReceptorInvoker? GetVoidReceptorInvoker(object message, Type messageType) =>
        _handles(messageType, Shape.SendOwnVoid, Shape.LocalInvokeGenericOwnVoid, Shape.LocalInvokeObjectOwnVoid)
          ? async msg => await handler(msg)
          : null;

      protected override Func<object, ValueTask<object?>>? GetReceptorInvokerAny(object message, Type messageType) =>
        _handles(messageType, Shape.LocalInvokeOwnAny) ? handler : null;

      protected override Func<object, IMessageEnvelope?, CancellationToken, Task<TAnswer?>>? GetLocalReceptorRunner<TAnswer>(Type messageType, bool wantsAnswer) where TAnswer : default =>
        _handles(messageType, Shape.LocalInvokeEveryReceptorVoid, Shape.SendEveryReceptorResult)
          ? async (msg, _, _) => (TAnswer?)await handler(msg)
          : null;

      protected override ReceptorPublisher<TEvent> GetReceptorPublisher<TEvent>(TEvent eventData, Type eventType) =>
        _ => Task.CompletedTask;

      protected override Func<object, IMessageEnvelope?, CancellationToken, Task>? GetUntypedReceptorPublisher(Type eventType) => null;

      protected override SyncReceptorInvoker<TResult>? GetSyncReceptorInvoker<TResult>(object message, Type messageType) => null;

      protected override VoidSyncReceptorInvoker? GetVoidSyncReceptorInvoker(object message, Type messageType) => null;

      protected override DispatchModes? GetReceptorDefaultRouting(Type messageType) => null;

      protected override Task CascadeToOutboxAsync(IMessage message, Type messageType, IMessageEnvelope? sourceEnvelope = null, Guid? eventId = null) =>
        Task.CompletedTask;
    }

    /// <summary>A receptor lookup another assembly contributes.</summary>
    private sealed class ForeignLookup(Shape shape, Func<object, ValueTask<object?>> handler) : IReceptorLookup {
      public ReceptorInvoker<TResult>? LookupReceptorInvoker<TResult>(object message, Type messageType) =>
        messageType == typeof(ReserveSeat) && shape == Shape.LocalInvokeForeignResult ? async msg => (TResult)(await handler(msg))! : null;

      public VoidReceptorInvoker? LookupVoidReceptorInvoker(object message, Type messageType) =>
        messageType == typeof(ReserveSeat) && shape == Shape.LocalInvokeForeignVoid ? async msg => await handler(msg) : null;

      public Func<object, ValueTask<object?>>? LookupReceptorInvokerAny(object message, Type messageType) =>
        messageType == typeof(ReserveSeat) && shape == Shape.LocalInvokeForeignAny ? handler : null;

      public Func<object, IMessageEnvelope?, CancellationToken, Task>? LookupUntypedReceptorPublisher(Type eventType) => null;
      public SyncReceptorInvoker<TResult>? LookupSyncReceptorInvoker<TResult>(object message, Type messageType) => null;
      public VoidSyncReceptorInvoker? LookupVoidSyncReceptorInvoker(object message, Type messageType) => null;
      public DispatchModes? LookupReceptorDefaultRouting(Type messageType) => null;
    }

    private sealed class RuntimeRegistry(ReceptorInfo receptor) : IReceptorRegistry {
      public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
        messageType == typeof(ReserveSeat) && stage == LifecycleStage.LocalImmediateInline ? [receptor] : [];

      public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
      public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
      public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
      public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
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
      private readonly List<OutboxMessage> _queued = [];
      private int _flushes;
      public IReadOnlyList<OutboxMessage> Queued { get { lock (_queued) { return [.. _queued]; } } }
      public int Flushes => Volatile.Read(ref _flushes);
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
      public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
        Interlocked.Increment(ref _flushes);
        return Task.CompletedTask;
      }
      public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
        Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    }
  }
}
