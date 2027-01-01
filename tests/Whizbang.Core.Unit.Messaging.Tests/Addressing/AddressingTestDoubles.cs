// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>Events the addressing tests publish and consume. The namespace is the topic.</summary>
public sealed record AddressedOrderPlaced([property: StreamId] Guid OrderId) : IEvent;

/// <summary>A second event in the same namespace.</summary>
public sealed record AddressedOrderShipped([property: StreamId] Guid OrderId) : IEvent;

/// <summary>An event nobody in the addressing tests consumes.</summary>
public sealed record AddressedOrderAudited([property: StreamId] Guid OrderId) : IEvent;

/// <summary>Shared builders for the addressing tests.</summary>
internal static class AddressingTestDoubles {
  internal static string Wire<T>() => TypeNameFormatter.Format(typeof(T));

  internal static string Envelope<T>() => EnvelopeTypeNameHelper.Format(Wire<T>());

  internal static ConsumerDirectoryEntry Entry(string service, string hash, params string[] types) =>
    new(service, ConsumerDirectoryKinds.CONSUMED, 1, hash, AddressedDeliveryProtocol.MAX, types, [], true, TimeSpan.Zero);

  internal static (ConsumerDirectory Directory, InMemoryConsumerDirectoryStore Store, FakeTimeProvider Time) Directory(
      AddressedDeliveryOptions? options = null, IMessageTypeCatalog? catalog = null) {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var store = new InMemoryConsumerDirectoryStore(time);
    var directory = new ConsumerDirectory(store, Options.Create(options ?? new AddressedDeliveryOptions()), time,
      catalog ?? NullMessageTypeCatalog.Instance, new AddressedDeliveryMetrics(new TestMeterFactory()),
      NullLogger<ConsumerDirectory>.Instance);
    return (directory, store, time);
  }

  /// <summary>A meter factory whose meters live as long as the test.</summary>
  internal sealed class TestMeterFactory : IMeterFactory {
    private readonly List<Meter> _meters = [];

    public IReadOnlyList<Meter> Created => _meters;

    public Meter Create(MeterOptions options) {
      var meter = new Meter(options);
      _meters.Add(meter);
      return meter;
    }

    public void Dispose() {
      foreach (var meter in _meters) {
        meter.Dispose();
      }
    }
  }

  /// <summary>A compile-time consumer registry answering for a fixed list.</summary>
  internal sealed class FixedConsumerRegistry(params string[] consumed) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) =>
      consumed.Contains(EventTypeMatchingHelper.NormalizeTypeName(EventTypeMatchingHelper.ExtractInnerPayloadTypeName(messageType)), StringComparer.Ordinal);

    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [.. consumed.Select(c => new ConsumedMessageInfo(c, IsEvent: true))];
  }

  /// <summary>A runtime receptor registry holding a settable list of runtime-registered types.</summary>
  internal sealed class RuntimeRegistry : IReceptorRegistry {
    private readonly List<Type> _types = [];

    public event Action? RuntimeRegistrationsChanged;

    public void Add(Type type) {
      _types.Add(type);
      RuntimeRegistrationsChanged?.Invoke();
    }

    public IReadOnlyCollection<Type> GetRuntimeMessageTypes() => [.. _types];

    public bool HasAnyRuntimeReceptors(string messageType) =>
      _types.Any(t => string.Equals(TypeNameFormatter.Format(t), EventTypeMatchingHelper.NormalizeTypeName(messageType), StringComparison.Ordinal));

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>A catalog of the given types, each an event.</summary>
  internal sealed class Catalog(params Type[] types) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() =>
      [.. types.Select(t => new MessageTypeCatalogEntry(t, TypeNameFormatter.Format(t), "event", null))];
  }

  /// <summary>The real discard policy over the given registry and absorbed namespaces.</summary>
  internal static MessageDiscardPolicy Policy(IConsumerRegistry registry, Meter meter, params string[] absorbed) =>
    new(registry, NullLogger<MessageDiscardPolicy>.Instance, meter,
      Options.Create(new RoutingOptions().AbsorbNamespaces(absorbed)), new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance);

  /// <summary>A signal bus that records what is published and hands each signal to its type's subscribers.</summary>
  internal sealed class RecordingSignalBus : Whizbang.Core.Signals.ISignalBus {
    private readonly Dictionary<Type, List<Delegate>> _handlers = [];

    public List<object> Published { get; } = [];

    public async ValueTask PublishAsync<TSignal>(TSignal signal, Whizbang.Core.Signals.SignalTarget target = default,
        CancellationToken cancellationToken = default) where TSignal : Whizbang.Core.Signals.ISignal {
      Published.Add(signal);
      if (_handlers.TryGetValue(typeof(TSignal), out var handlers)) {
        foreach (var handler in handlers.ToList()) {
          await ((Func<TSignal, ValueTask>)handler)(signal);
        }
      }
    }

    public Whizbang.Core.Signals.ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : Whizbang.Core.Signals.ISignal {
      if (!_handlers.TryGetValue(typeof(TSignal), out var handlers)) {
        handlers = [];
        _handlers[typeof(TSignal)] = handlers;
      }
      handlers.Add(handler);
      return new Subscription(() => handlers.Remove(handler));
    }

    private sealed class Subscription(Action dispose) : Whizbang.Core.Signals.ISignalSubscription {
      public void Dispose() => dispose();
    }
  }
}
