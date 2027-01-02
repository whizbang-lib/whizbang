// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Messaging.OwnedByThisService;
using Whizbang.Core.Tests.Messaging.OwnedElsewhere;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging {
  /// <summary>
  /// A schedule occurrence's one delivery is exempt from the owned-domain filter (#3398). With owned domains configured,
  /// the invoker skips an owned command and a non-owned event at the PreOutbox stages: each is the outbox echo of a
  /// message this service dispatched, and its receptors ran (or will run) where the message is handled. An occurrence
  /// was never dispatched. The temporal engine writes it straight into the outbox, and the outbox drain's hand-off at
  /// PreOutboxInline is the only place its receptors run, so the filter used to complete a scheduled owned command, and
  /// a scheduled event of another service's namespace, with no receptor run and one Debug line. The exemption covers both
  /// pre-outbox stages and is the occurrence delivery's alone: every other message there is filtered exactly as before.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
  /// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
  [Category("Core")]
  public class ReceptorInvokerOccurrenceOwnedDomainTests {
    private static readonly LifecycleStage[] _defaultStages = [LifecycleStage.LocalImmediateInline, LifecycleStage.PostInboxDetached];

    private static readonly Type[] _everyKind = [typeof(OwnedCommand), typeof(OwnedEvent), typeof(NonOwnedCommand), typeof(NonOwnedEvent)];

    /// <summary>
    /// Both receptors a consumer can write for a scheduled message: one with no <c>[FireAt]</c> (the default stages) and
    /// one at <c>[FireAt(PreOutboxInline)]</c>. Each kind of message, delivered as an occurrence, reaches both.
    /// Before: the owned command and the non-owned event reached neither.
    /// </summary>
    [Test]
    [Arguments(typeof(OwnedCommand))]
    [Arguments(typeof(NonOwnedEvent))]
    [Arguments(typeof(OwnedEvent))]
    [Arguments(typeof(NonOwnedCommand))]
    public async Task AnOccurrenceDelivery_ReachesItsReceptors_WhateverTheOwnedDomainFilterSaysOfItsTypeAsync(Type messageType) {
      var registry = new TypedRegistry();
      registry.Add(messageType, "AttributeFree", _defaultStages);
      registry.Add(messageType, "Explicit", LifecycleStage.PreOutboxInline);

      await _invokeAsync(registry, messageType, LifecycleStage.PreOutboxInline, occurrence: true);

      await Assert.That(registry.Ran).IsEquivalentTo(["Explicit", "AttributeFree"])
        .Because("an occurrence was never dispatched, so its delivery is no echo for the owned-domain filter to stop");
    }

    /// <summary>
    /// The filter for every delivery that is not an occurrence's, at both PreOutbox stages, is what it was: an owned
    /// command and a non-owned event are skipped, an owned event and a non-owned command run their stage's receptors.
    /// </summary>
    [Test]
    [Arguments(typeof(OwnedCommand), LifecycleStage.PreOutboxInline, false)]
    [Arguments(typeof(NonOwnedEvent), LifecycleStage.PreOutboxInline, false)]
    [Arguments(typeof(OwnedEvent), LifecycleStage.PreOutboxInline, true)]
    [Arguments(typeof(NonOwnedCommand), LifecycleStage.PreOutboxInline, true)]
    [Arguments(typeof(OwnedCommand), LifecycleStage.PreOutboxDetached, false)]
    [Arguments(typeof(NonOwnedEvent), LifecycleStage.PreOutboxDetached, false)]
    [Arguments(typeof(OwnedEvent), LifecycleStage.PreOutboxDetached, true)]
    [Arguments(typeof(NonOwnedCommand), LifecycleStage.PreOutboxDetached, true)]
    public async Task ADeliveryThatIsNotAnOccurrences_IsFilteredByOwnedDomain_AsBeforeAsync(Type messageType, LifecycleStage stage, bool runs) {
      var registry = new TypedRegistry();
      registry.Add(messageType, "AttributeFree", _defaultStages);
      registry.Add(messageType, "AtTheStage", stage);

      await _invokeAsync(registry, messageType, stage, occurrence: false);

      string[] expected = runs ? ["AtTheStage"] : [];
      await Assert.That(registry.Ran).IsEquivalentTo(expected);
    }

    /// <summary>
    /// The exemption holds at the detached pre-outbox stage too, for the same reason as at the inline one: an
    /// occurrence was never dispatched, so a receptor observing it at PreOutboxDetached is no echo either. The detached
    /// stage runs its own receptors only; the default-registration receptors run once, at the inline hand-off.
    /// </summary>
    [Test]
    [Arguments(typeof(OwnedCommand))]
    [Arguments(typeof(NonOwnedEvent))]
    [Arguments(typeof(OwnedEvent))]
    [Arguments(typeof(NonOwnedCommand))]
    public async Task AnOccurrenceAtPreOutboxDetached_IsExemptFromTheOwnedDomainFilter_AndRunsOnlyThatStagesReceptorsAsync(Type messageType) {
      var registry = new TypedRegistry();
      registry.Add(messageType, "AttributeFree", _defaultStages);
      registry.Add(messageType, "AtTheStage", LifecycleStage.PreOutboxDetached);

      await _invokeAsync(registry, messageType, LifecycleStage.PreOutboxDetached, occurrence: true);

      await Assert.That(registry.Ran).IsEquivalentTo(["AtTheStage"])
        .Because("an occurrence was never dispatched, at either pre-outbox stage, and its default receptors run at the inline hand-off only");
    }

    /// <summary>
    /// The exemption is the pre-outbox stages' alone. The drain's context marks an occurrence at its post-outbox stages
    /// too, where the owned-domain filter never applied; a marked delivery there runs its stage's receptors as any does.
    /// </summary>
    [Test]
    [Arguments(typeof(OwnedCommand), LifecycleStage.PostOutboxInline)]
    [Arguments(typeof(NonOwnedEvent), LifecycleStage.PostOutboxDetached)]
    public async Task AnOccurrenceAtAPostOutboxStage_RunsThatStagesReceptors_AsBeforeAsync(Type messageType, LifecycleStage stage) {
      var registry = new TypedRegistry();
      registry.Add(messageType, "AttributeFree", _defaultStages);
      registry.Add(messageType, "AtTheStage", stage);

      await _invokeAsync(registry, messageType, stage, occurrence: true);

      await Assert.That(registry.Ran).IsEquivalentTo(["AtTheStage"]);
    }

    /// <summary>With no owned domains nothing is filtered, occurrence or not, as before.</summary>
    [Test]
    public async Task WithNoOwnedDomains_NothingIsFilteredAsync() {
      var registry = new TypedRegistry();
      foreach (var messageType in _everyKind) {
        registry.Add(messageType, "Explicit:" + messageType.Name, LifecycleStage.PreOutboxInline);
      }

      foreach (var messageType in _everyKind) {
        await _invokeAsync(registry, messageType, LifecycleStage.PreOutboxInline, occurrence: false, ownedDomains: []);
        await _invokeAsync(registry, messageType, LifecycleStage.PreOutboxInline, occurrence: true, ownedDomains: []);
      }

      await Assert.That(registry.Ran).IsEquivalentTo(_everyKind.SelectMany(t => new[] { "Explicit:" + t.Name, "Explicit:" + t.Name }));
    }

    private static async Task _invokeAsync(
        TypedRegistry registry, Type messageType, LifecycleStage stage, bool occurrence, string[]? ownedDomains = null) {
      var routing = new RoutingOptions();
      routing.OwnDomains(ownedDomains ?? [typeof(OwnedCommand).Namespace!]);
      await using var services = new ServiceCollection()
        .AddSingleton(Microsoft.Extensions.Options.Options.Create(routing))
        .BuildServiceProvider();
      var invoker = new ReceptorInvoker(registry, services);
      IMessageEnvelope envelope = messageType.Name switch {
        nameof(OwnedCommand) => _envelope(new OwnedCommand()),
        nameof(OwnedEvent) => _envelope(new OwnedEvent()),
        nameof(NonOwnedCommand) => _envelope(new NonOwnedCommand()),
        _ => _envelope(new NonOwnedEvent()),
      };
      var context = new LifecycleExecutionContext {
        CurrentStage = stage,
        MessageSource = MessageSource.Outbox,
        IsOccurrenceDelivery = occurrence,
      };
      await invoker.InvokeAsync(envelope, stage, context, CancellationToken.None);
    }

    private static MessageEnvelope<T> _envelope<T>(T payload) => new() {
      MessageId = MessageId.From((Guid)TrackedGuid.New()),
      Payload = payload,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
    };

    /// <summary>A registry that answers per message type and stage; a receptor carries one id at every stage, as a generated one does.</summary>
    private sealed class TypedRegistry : IReceptorRegistry {
      private readonly Dictionary<(Type, LifecycleStage), List<ReceptorInfo>> _byTypeAndStage = [];

      /// <summary>The receptors that ran, by the name given here, in order.</summary>
      public List<string> Ran { get; } = [];

      public void Add(Type messageType, string receptorId, params LifecycleStage[] stages) {
        foreach (var stage in stages) {
          if (!_byTypeAndStage.TryGetValue((messageType, stage), out var list)) {
            _byTypeAndStage[(messageType, stage)] = list = [];
          }
          list.Add(new ReceptorInfo(messageType, receptorId, (_, _, _, _, _) => {
            Ran.Add(receptorId);
            return ValueTask.FromResult<object?>(null);
          }));
        }
      }

      public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
        _byTypeAndStage.TryGetValue((messageType, stage), out var list) ? list : [];

      public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();

      public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();

      public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;

      public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    }
  }
}

namespace Whizbang.Core.Tests.Messaging.OwnedByThisService {
  /// <summary>A command in a namespace the service under test owns.</summary>
  public sealed record OwnedCommand : ICommand;

  /// <summary>An event in a namespace the service under test owns.</summary>
  public sealed record OwnedEvent([property: StreamId] Guid Id = default) : IEvent;
}

namespace Whizbang.Core.Tests.Messaging.OwnedElsewhere {
  /// <summary>A command in a namespace another service owns.</summary>
  public sealed record NonOwnedCommand : ICommand;

  /// <summary>An event in a namespace another service owns.</summary>
  public sealed record NonOwnedEvent([property: StreamId] Guid Id = default) : IEvent;
}
