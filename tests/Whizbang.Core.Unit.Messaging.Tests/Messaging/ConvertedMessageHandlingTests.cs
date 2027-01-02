// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>A payment as it used to be: one amount in cents.</summary>
public sealed record PaymentTaken : IEvent {
  /// <summary>The payment.</summary>
  [StreamId] public Guid PaymentId { get; init; }
  /// <summary>In cents.</summary>
  public int Cents { get; init; }
}

/// <summary>A payment as it is now.</summary>
public sealed record PaymentReceived : IEvent {
  /// <summary>The payment.</summary>
  [StreamId] public Guid PaymentId { get; init; }
  /// <summary>In whole units.</summary>
  public decimal Amount { get; init; }
}

/// <summary>An order to refund, as an older service still sends it.</summary>
public sealed record RefundPayment : ICommand {
  /// <summary>In cents.</summary>
  public int Cents { get; init; }
}

/// <summary>An order to refund, as this service handles it.</summary>
public sealed record ReturnPayment : ICommand {
  /// <summary>In whole units.</summary>
  public decimal Amount { get; init; }
}

/// <summary>
/// #2837: a received message is converted before its handlers run, as a stored one is before a perspective applies it. Each
/// handler gets its exact type, and the converter decides which of the original's still run.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/JsonLifecycleMessageDeserializer.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
public class ConvertedMessageHandlingTests {
  private const LifecycleStage STAGE = LifecycleStage.PostInboxInline;

  private sealed class OldBooks;
  private sealed class OldMail;
  private sealed class NewBooks;
  private sealed class TakesBoth;

  private sealed class PaymentUpcaster(params Type[] kept) : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(PaymentTaken)];
    public IReadOnlyList<Type> TargetTypes => [typeof(PaymentReceived)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is PaymentTaken { Cents: > 0 };
    public IEvent Upcast(IEvent storedEvent) =>
      new PaymentReceived { PaymentId = ((PaymentTaken)storedEvent).PaymentId, Amount = ((PaymentTaken)storedEvent).Cents / 100m };
    public bool AlsoDeliverOriginalTo(Type receptorType) => kept.Contains(receptorType);
  }

  private static async Task<List<string>> _handledAsync(int cents, LifecycleStage stage, params IEventUpcaster[] upcasters) {
    var services = new ServiceCollection();
    services.AddSingleton(new MessageUpcasterPipeline(upcasters));
    services.AddSingleton<IReceptorDedupStore, EnvelopeReceptorDedupStore>();
    services.TryAddWhizbangDefaults();
    await using var provider = services.BuildServiceProvider();
    var sent = new PaymentTaken { PaymentId = Guid.CreateVersion7(), Cents = cents };
    var stored = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonSerializer.SerializeToElement(sent, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(PaymentTaken))),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
    };
    var message = provider.GetRequiredService<ILifecycleMessageDeserializer>().DeserializePayload(stored, TypeNameFormatter.Format(typeof(PaymentTaken)));

    var handlers = new Handlers();
    await new ReceptorInvoker(handlers, provider).InvokeAsync(stored.ReconstructWithPayload(message), stage);
    return handlers.Ran;
  }

  [Test]
  public async Task AReceivedMessage_IsHandledAsWhatItBecameAsync() {
    await Assert.That(await _handledAsync(500, STAGE, new PaymentUpcaster())).IsEquivalentTo(["NewBooks 5", "TakesBoth 5"]);
  }

  [Test]
  public async Task AMessageTheConverterDeclines_IsHandledAsItselfAsync() {
    await Assert.That(await _handledAsync(0, STAGE, new PaymentUpcaster(typeof(OldBooks)))).IsEquivalentTo(["OldBooks 0c", "OldMail 0c", "TakesBoth 0c"]);
  }

  [Test]
  public async Task TheOriginalsHandlersTheConverterKeeps_RunOnceEach_WithTheOriginalAsync() {
    await Assert.That(await _handledAsync(500, STAGE, new PaymentUpcaster(typeof(OldBooks)))).IsEquivalentTo(["NewBooks 5", "TakesBoth 5", "OldBooks 500c"]);
  }

  /// <summary>A handler of both types runs once for each it was kept for: two runs of one class are not a double fire here.</summary>
  [Test]
  public async Task AHandlerOfBothTypes_RunsOnceForEachAsync() {
    await Assert.That(await _handledAsync(500, STAGE, new PaymentUpcaster(typeof(TakesBoth)))).IsEquivalentTo(["NewBooks 5", "TakesBoth 5", "TakesBoth 500c"]);
  }

  [Test]
  public async Task AStageOnlyTheOriginalHasAHandlerFor_StillRunsItAsync() {
    await Assert.That(await _handledAsync(500, LifecycleStage.PreInboxInline, new PaymentUpcaster(typeof(OldMail)))).IsEquivalentTo(["OldMail 500c"]);
    await Assert.That(await _handledAsync(500, LifecycleStage.PreInboxInline, new PaymentUpcaster())).IsEmpty();
  }

  private sealed class RefundUpcaster : ICommandUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(RefundPayment)];
    public IReadOnlyList<Type> TargetTypes => [typeof(ReturnPayment)];
    public bool CanUpcast(ICommand received, MessageContractStamp? contract) => received is RefundPayment && contract is not { Version: 9 };
    public ICommand Upcast(ICommand received) => new ReturnPayment { Amount = ((RefundPayment)received).Cents / 100m };
  }

  /// <summary>A command converts like an event, through the one registered pipeline, whatever else is registered.</summary>
  [Test]
  [Arguments(null, true)]
  [Arguments(9, false)]
  public async Task AReceivedCommand_IsConvertedToTheOneHandledHereAsync(int? version, bool converted) {
    var services = new ServiceCollection();
    services.AddEventUpcaster<UnrelatedUpcaster>();
    services.AddCommandUpcaster<RefundUpcaster>();
    services.TryAddWhizbangDefaults();
    await using var provider = services.BuildServiceProvider();
    var stored = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonSerializer.SerializeToElement(new RefundPayment { Cents = 700 }, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(RefundPayment))),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
      Contract = version is { } number ? new MessageContractStamp { Version = number } : null,
    };

    var read = provider.GetRequiredService<ILifecycleMessageDeserializer>().DeserializePayload(stored, TypeNameFormatter.Format(typeof(RefundPayment)));

    await Assert.That(read).IsEqualTo(converted ? new ReturnPayment { Amount = 7m } : new RefundPayment { Cents = 700 });
  }

  private sealed class UnrelatedUpcaster : IEventUpcaster {
    public bool CanUpcast(IEvent storedEvent) => false;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  /// <summary>#3372: an envelope's version describes the payload beside it, and a converted payload is this build's own.</summary>
  [Test]
  public async Task AConvertedMessagesEnvelope_NoLongerSaysTheVersionItWasSentAsAsync() {
    var sent = new PaymentTaken { PaymentId = Guid.CreateVersion7(), Cents = 500 };
    var stored = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonSerializer.SerializeToElement(sent, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(PaymentTaken))),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
      Contract = new MessageContractStamp { Version = 4 },
    };
    IMessageEnvelope read(params IEventUpcaster[] upcasters) => stored.ReconstructWithPayload(
      new JsonLifecycleMessageDeserializer(upcasters: new MessageUpcasterPipeline(upcasters)).DeserializePayload(stored, TypeNameFormatter.Format(typeof(PaymentTaken))));

    await Assert.That(read(new PaymentUpcaster()).Contract).IsNull().Because("its new type is at version 1, which is never written");
    await Assert.That(read().Contract?.Version).IsEqualTo(4);
  }

  private sealed class RuntimeBooks;

  private sealed class KeepsEveryHandler : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(PaymentTaken)];
    public IReadOnlyList<Type> TargetTypes => [typeof(PaymentReceived)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is PaymentTaken;
    public IEvent Upcast(IEvent storedEvent) => new PaymentReceived { PaymentId = ((PaymentTaken)storedEvent).PaymentId };
    public bool AlsoDeliverOriginalTo(Type receptorType) => true;
  }

  // Says nothing of the original's handlers, as most upcasters do.
  private sealed class SaysNothingOfHandlers : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(PaymentTaken)];
    public IReadOnlyList<Type> TargetTypes => [typeof(PaymentReceived)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is PaymentTaken;
    public IEvent Upcast(IEvent storedEvent) => new PaymentReceived { PaymentId = ((PaymentTaken)storedEvent).PaymentId };
  }

  private static ReceptorInfo _handler(Type messageType, string id, Type? receptorType = null, object? instance = null) =>
    new(messageType, id, static (_, _, _, _, _) => ValueTask.FromResult<object?>(null), RuntimeInstance: instance, ReceptorType: receptorType);

  /// <summary>
  /// A handler registered at runtime has no class in the generated tables, and its converter is asked about its instance's.
  /// One with neither can't be asked about, so it is never kept.
  /// </summary>
  [Test]
  public async Task AHandlerRegisteredAtRuntime_IsKeptByItsInstancesClass_AndOneWithNoClassNeverIsAsync() {
    var handlers = new FixedHandlers(typeof(PaymentTaken),
      _handler(typeof(PaymentTaken), "runtime books", instance: new RuntimeBooks()),
      _handler(typeof(PaymentTaken), "runtime mail", instance: new OldMail()),
      _handler(typeof(PaymentTaken), "no class"));
    object converted(IEventUpcaster upcaster) =>
      new MessageUpcasterPipeline([upcaster]).Apply(new PaymentTaken { PaymentId = Guid.CreateVersion7(), Cents = 500 });

    var keptForOne = ConvertedOriginals.WithKept(converted(new PaymentUpcaster(typeof(RuntimeBooks))), [], handlers, STAGE);
    var keptForAll = ConvertedOriginals.WithKept(converted(new KeepsEveryHandler()), [], handlers, STAGE);

    await Assert.That(keptForOne.Select(static r => r.ReceptorId)).IsEquivalentTo(["runtime books"]);
    await Assert.That(keptForAll.Select(static r => r.ReceptorId)).IsEquivalentTo(["runtime books", "runtime mail"])
      .Because("there is no class to ask the converter about for the third");
  }

  /// <summary>Unless its converter says otherwise, only what a message became is handled: an event's and a command's alike.</summary>
  [Test]
  public async Task WithoutAWordFromItsConverter_NoHandlerOfTheOriginalRunsAsync() {
    var pipeline = new MessageUpcasterPipeline([new SaysNothingOfHandlers()], [new RefundUpcaster()]);
    var paymentHandlers = new FixedHandlers(typeof(PaymentTaken), _handler(typeof(PaymentTaken), "old books", receptorType: typeof(OldBooks)));
    var refundHandlers = new FixedHandlers(typeof(RefundPayment), _handler(typeof(RefundPayment), "old books", receptorType: typeof(OldBooks)));

    var payment = pipeline.ApplyToReceived(new PaymentTaken { PaymentId = Guid.CreateVersion7(), Cents = 500 }, contract: null);
    var refund = pipeline.ApplyToReceived(new RefundPayment { Cents = 700 }, contract: null);

    await Assert.That(payment).IsTypeOf<PaymentReceived>();
    await Assert.That(refund).IsEqualTo(new ReturnPayment { Amount = 7m });
    await Assert.That(ConvertedOriginals.WithKept(payment, [], paymentHandlers, STAGE)).IsEmpty();
    await Assert.That(ConvertedOriginals.WithKept(refund, [], refundHandlers, STAGE)).IsEmpty();
    await Assert.That(ConvertedOriginals.HasKept(refund, refundHandlers, STAGE)).IsFalse();
    await Assert.That(paymentHandlers.Asked).IsEquivalentTo([typeof(PaymentTaken)]).Because("the original's handlers were found, and not kept");
    await Assert.That(refundHandlers.Asked).IsEquivalentTo([typeof(RefundPayment), typeof(RefundPayment)]);
  }

  private sealed class FixedHandlers(Type handled, params ReceptorInfo[] receptors) : IReceptorRegistry {
    public List<Type> Asked { get; } = [];

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) {
      Asked.Add(messageType);
      return messageType == handled && stage == STAGE ? receptors : [];
    }

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
  }

  private sealed class Handlers : IReceptorRegistry {
    public List<string> Ran { get; } = [];

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => (messageType, stage) switch {
      _ when messageType == typeof(PaymentTaken) && stage == STAGE => [_receptor(messageType, typeof(OldBooks)), _receptor(messageType, typeof(OldMail)), _receptor(messageType, typeof(TakesBoth))],
      _ when messageType == typeof(PaymentTaken) && stage == LifecycleStage.PreInboxInline => [_receptor(messageType, typeof(OldMail))],
      _ when messageType == typeof(PaymentReceived) && stage == STAGE => [_receptor(messageType, typeof(NewBooks)), _receptor(messageType, typeof(TakesBoth))],
      _ => [],
    };

    private ReceptorInfo _receptor(Type messageType, Type receptor) => new(messageType, receptor.Name, (_, message, envelope, _, _) => {
      if (!ReferenceEquals(message, envelope.Payload)) {
        throw new InvalidOperationException("A handler's envelope holds the message it is given.");
      }
      Ran.Add(message is PaymentTaken old ? $"{receptor.Name} {old.Cents}c" : $"{receptor.Name} {(int)((PaymentReceived)message).Amount}");
      return ValueTask.FromResult<object?>(null);
    }, ReceptorType: receptor);

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
  }
}
