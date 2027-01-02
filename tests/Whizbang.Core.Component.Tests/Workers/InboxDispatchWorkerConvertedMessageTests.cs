// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>A booking as another service still sends it.</summary>
public sealed record BookingMade : IEvent {
  /// <summary>The booking.</summary>
  [StreamId] public Guid BookingId { get; init; }
}

/// <summary>A booking as this service handles it.</summary>
public sealed record BookingConfirmed : IEvent {
  /// <summary>The booking.</summary>
  [StreamId] public Guid BookingId { get; init; }
}

/// <summary>
/// #2837 through the whole dispatch of a received row: read, converted, and its stages run by the real invoker. The handlers
/// here are registered at startup, which the compile-time registry knows nothing of.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
public class InboxDispatchWorkerConvertedMessageTests {
  private sealed class OldBookingAudit;
  private sealed class NewBookingHandler;

  private sealed class BookingUpcaster(bool keeps) : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(BookingMade)];
    public IReadOnlyList<Type> TargetTypes => [typeof(BookingConfirmed)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is BookingMade;
    public IEvent Upcast(IEvent storedEvent) => new BookingConfirmed { BookingId = ((BookingMade)storedEvent).BookingId };
    public bool AlsoDeliverOriginalTo(Type receptorType) => keeps && receptorType == typeof(OldBookingAudit);
  }

  /// <summary>
  /// The original has a handler at a stage where the new type has none, so the stage would be skipped if only the new type
  /// were asked about. What is committed is the row that came in, whatever it was handled as.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AReceivedMessage_RunsTheNewTypesHandlers_AndTheOriginalsItsConverterKeepsAsync(bool keeps) {
    var handlers = new StartupHandlers();
    var upcasters = new MessageUpcasterPipeline([new BookingUpcaster(keeps)]);
    var services = new ServiceCollection();
    services.AddSingleton(upcasters);
    services.AddSingleton<IReceptorRegistry>(handlers);
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(handlers, sp));
    services.TryAddWhizbangDefaults();
    await using var provider = services.BuildServiceProvider();
    var commits = new Commits();
    var worker = new InboxDispatchWorker(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new Instance(),
      inboxChannelWriter: new Inbox(),
      handlerCommitChannel: commits,
      failureChannel: new NoFailures(),
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: provider.GetRequiredService<ILifecycleMessageDeserializer>(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: provider.GetRequiredService<IReceptorRegistryQuery>(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: handlers,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));
    var id = (Guid)TrackedGuid.New();
    var work = new InboxWork {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonSerializer.SerializeToElement(new BookingMade { BookingId = Guid.CreateVersion7() }, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(BookingMade))),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
      },
      MessageType = TypeNameFormatter.Format(typeof(BookingMade)),
      StreamId = (Guid)TrackedGuid.New(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
    };

    await worker.ProcessOneInnerAsync(work, CancellationToken.None);

    string[] expected = keeps ? ["PreInboxInline OldBookingAudit BookingMade", "PostInboxInline NewBookingHandler BookingConfirmed"] : ["PostInboxInline NewBookingHandler BookingConfirmed"];
    await Assert.That(handlers.Ran.ToArray()).IsEquivalentTo(expected);
    await Assert.That(commits.All.Single().InboxCompletion.MessageId).IsEqualTo(id);
  }

  private sealed class StartupHandlers : IReceptorRegistry {
    public ConcurrentQueue<string> Ran { get; } = new();

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => (messageType, stage) switch {
      _ when messageType == typeof(BookingMade) && stage == LifecycleStage.PreInboxInline => [_receptor(messageType, stage, new OldBookingAudit())],
      _ when messageType == typeof(BookingConfirmed) && stage == LifecycleStage.PostInboxInline => [_receptor(messageType, stage, new NewBookingHandler())],
      _ => [],
    };

    private ReceptorInfo _receptor(Type messageType, LifecycleStage stage, object instance) => new(messageType, instance.GetType().Name, (_, message, _, _, _) => {
      Ran.Enqueue($"{stage} {instance.GetType().Name} {message.GetType().Name}");
      return ValueTask.FromResult<object?>(null);
    }, RuntimeInstance: instance);

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
  }

  private sealed class Instance : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "bookings";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private sealed class Inbox : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) => _ = messageId;
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class Commits : IInboxHandlerCommitChannel {
    public ConcurrentBag<HandlerCommitRequest> All { get; } = [];
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      All.Add(request);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class NoFailures : IFailureChannel {
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException($"{category} failed: {failure.Error}");
  }
}
