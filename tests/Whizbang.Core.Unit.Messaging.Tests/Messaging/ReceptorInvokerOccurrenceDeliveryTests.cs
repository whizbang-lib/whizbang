// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Which receptors a schedule occurrence's one delivery runs (#3398): the receptors at PreOutboxInline, and the
/// receptors registered at both default stages (the registration a receptor with no <c>[FireAt]</c> gets), each once.
/// One receptor is one generated id, or one runtime instance: a generated receptor carries the same id at every stage,
/// a runtime registration's id names its stage and its instance is what the stages share. A delivery that is not an
/// occurrence's runs the stage's own receptors and nothing else.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/OccurrenceReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DefaultReceptorRegistration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
[Category("Core")]
public class ReceptorInvokerOccurrenceDeliveryTests {
  private static readonly LifecycleStage[] _defaultStages = [LifecycleStage.LocalImmediateInline, LifecycleStage.PostInboxDetached];

  private sealed record Fired;

  private sealed class StagedRegistry : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    /// <summary>The receptors that ran, by the name given here, in order.</summary>
    public List<string> Ran { get; } = [];

    public void Generated(string receptorId, params LifecycleStage[] stages) => _add(receptorId, _ => receptorId, instance: null, stages);

    public void Runtime(string name, object instance, params LifecycleStage[] stages) =>
      _add(name, stage => $"runtime_{name}_{stage}", instance, stages);

    /// <summary>A runtime registration under an id a generated receptor also carries.</summary>
    public void RuntimeWithId(string name, string receptorId, object instance, params LifecycleStage[] stages) =>
      _add(name, _ => receptorId, instance, stages);

    public Exception? Throws { get; set; }

    private void _add(string name, Func<LifecycleStage, string> idAt, object? instance, LifecycleStage[] stages) {
      foreach (var stage in stages) {
        if (!_byStage.TryGetValue(stage, out var list)) {
          _byStage[stage] = list = [];
        }
        list.Add(new ReceptorInfo(typeof(Fired), idAt(stage), (_, _, _, _, _) => {
          Ran.Add(name);
          return Throws is null ? ValueTask.FromResult<object?>(null) : ValueTask.FromException<object?>(Throws);
        }, RuntimeInstance: instance));
      }
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(Fired) && _byStage.TryGetValue(stage, out var list) ? list : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();

    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();

    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;

    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  private static async Task _deliverAsync(StagedRegistry registry, LifecycleStage stage = LifecycleStage.PreOutboxInline, bool occurrence = true) {
    await using var services = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, services);
    var envelope = new MessageEnvelope<Fired> {
      MessageId = MessageId.From((Guid)TrackedGuid.New()),
      Payload = new Fired(),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
    };
    var context = new LifecycleExecutionContext {
      CurrentStage = stage,
      MessageSource = MessageSource.Outbox,
      IsOccurrenceDelivery = occurrence,
    };
    await invoker.InvokeAsync(envelope, stage, context, CancellationToken.None);
  }

  [Test]
  public async Task AnOccurrenceDelivery_RunsTheReceptorRegisteredAtBothDefaultStages_OnceAsync() {
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);

    await _deliverAsync(registry);

    await Assert.That(registry.Ran).IsEquivalentTo(["AttributeFree"]);
  }

  [Test]
  public async Task AnOccurrenceDelivery_RunsThePreOutboxInlineReceptorsFirst_ThenTheDefaultOnes_EachOnceAsync() {
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);
    registry.Generated("AtEveryStage", [.. _defaultStages, LifecycleStage.PreOutboxInline]);
    registry.Generated("Explicit", LifecycleStage.PreOutboxInline);
    registry.Runtime("RuntimeEverywhere", new object(), [.. _defaultStages, LifecycleStage.PreOutboxInline]);
    registry.Runtime("RuntimeDefault", new object(), _defaultStages);
    registry.Runtime("FrameworkStyle", new object(), LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline);

    await _deliverAsync(registry);

    await Assert.That(registry.Ran).IsEquivalentTo(
      ["AtEveryStage", "Explicit", "RuntimeEverywhere", "FrameworkStyle", "AttributeFree", "RuntimeDefault"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a receptor registered at several of the stages involved is still one receptor");
  }

  [Test]
  public async Task TwoRuntimeInstancesOfOneClass_AreTwoReceptors_AndAGeneratedIdIsNotARuntimeInstanceAsync() {
    var registry = new StagedRegistry();
    // Two instances whose ids are equal at each stage, as two instances of one class are.
    registry.RuntimeWithId("First", "runtime_Same", new object(), _defaultStages);
    registry.RuntimeWithId("Second", "runtime_Same", new object(), _defaultStages);
    // A generated receptor at PreOutboxInline and a runtime one at the default stages that share an id are not the same.
    registry.Generated("Shared", LifecycleStage.PreOutboxInline);
    registry.RuntimeWithId("RuntimeShared", "Shared", new object(), _defaultStages);
    // And the reverse: a runtime registration at PreOutboxInline, a generated one at the default stages.
    registry.RuntimeWithId("RuntimeMirror", "Mirror", new object(), LifecycleStage.PreOutboxInline);
    registry.Generated("Mirror", _defaultStages);

    await _deliverAsync(registry);

    await Assert.That(registry.Ran).IsEquivalentTo(["Shared", "RuntimeMirror", "First", "Second", "RuntimeShared", "Mirror"]);
  }

  [Test]
  public async Task AReceptorAtOneDefaultStageOnly_OrAtAnotherStage_IsNotRunAsync() {
    var registry = new StagedRegistry();
    registry.Generated("LocalOnly", LifecycleStage.LocalImmediateInline);
    registry.Generated("InboxOnly", LifecycleStage.PostInboxDetached);
    registry.Generated("Elsewhere", LifecycleStage.PostInboxInline, LifecycleStage.PreOutboxDetached, LifecycleStage.PostLifecycleInline);
    var instance = new object();
    registry.Runtime("RuntimeLocalOnly", instance, LifecycleStage.LocalImmediateInline);
    // Another instance at the other default stage does not complete the first one's registration.
    registry.Runtime("RuntimeInboxOnly", new object(), LifecycleStage.PostInboxDetached);
    // Nor does a generated receptor that shares a runtime registration's id.
    registry.RuntimeWithId("RuntimeHalf", "Half", new object(), LifecycleStage.LocalImmediateInline);
    registry.Generated("Half", LifecycleStage.PostInboxDetached);

    await _deliverAsync(registry);

    await Assert.That(registry.Ran).IsEmpty().Because("only the default registration, both stages, gets an occurrence");
  }

  [Test]
  [Arguments(LifecycleStage.PreOutboxInline, false)]
  [Arguments(LifecycleStage.PreOutboxDetached, true)]
  [Arguments(LifecycleStage.PostOutboxInline, true)]
  public async Task ADeliveryThatIsNotAnOccurrencesPreOutboxInline_RunsOnlyItsStagesOwnReceptorsAsync(LifecycleStage stage, bool occurrence) {
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);
    registry.Generated("AtTheStage", stage);

    await _deliverAsync(registry, stage, occurrence);

    await Assert.That(registry.Ran).IsEquivalentTo(["AtTheStage"]);
  }

  [Test]
  public async Task WithNoLifecycleContext_OrAnotherContextType_TheStagesOwnReceptorsRunAsync() {
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);
    registry.Generated("Explicit", LifecycleStage.PreOutboxInline);
    await using var services = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, services);
    MessageEnvelope<Fired> envelope() => new() {
      MessageId = MessageId.From((Guid)TrackedGuid.New()),
      Payload = new Fired(),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
    };

    await invoker.InvokeAsync(envelope(), LifecycleStage.PreOutboxInline, context: null, CancellationToken.None);
    await invoker.InvokeAsync(envelope(), LifecycleStage.PreOutboxInline, new OtherContext(), CancellationToken.None);

    await Assert.That(registry.Ran).IsEquivalentTo(["Explicit", "Explicit"]);
  }

  [Test]
  public async Task ADefaultStageReceptorThatThrows_FailsTheDeliveryAsync() {
    var registry = new StagedRegistry { Throws = new TimeoutException("the receptor's dependency did not answer") };
    registry.Generated("AttributeFree", _defaultStages);

    await Assert.That(async () => await _deliverAsync(registry)).Throws<TimeoutException>();
    await Assert.That(registry.Ran).IsEquivalentTo(["AttributeFree"]);
  }

  [Test]
  public async Task TheDefaultRegistration_IsAnsweredForTheGate_OnlyWhenAReceptorIsAtBothDefaultStagesAsync() {
    var none = new StagedRegistry();
    var half = new StagedRegistry();
    half.Generated("LocalOnly", LifecycleStage.LocalImmediateInline);
    half.Generated("InboxOnly", LifecycleStage.PostInboxDetached);
    half.Generated("Explicit", LifecycleStage.PreOutboxInline);
    var both = new StagedRegistry();
    both.Generated("AttributeFree", _defaultStages);

    await Assert.That(DefaultReceptorRegistration.Any(none, typeof(Fired))).IsFalse();
    await Assert.That(DefaultReceptorRegistration.Any(half, typeof(Fired))).IsFalse();
    await Assert.That(DefaultReceptorRegistration.Any(both, typeof(Fired))).IsTrue();
    await Assert.That(DefaultReceptorRegistration.Any(both, typeof(string))).IsFalse();
    await Assert.That(DefaultReceptorRegistration.Any(both, messageType: null)).IsFalse()
      .Because("a wire name that resolved to no type has no receptor");
  }

  private sealed class OtherContext : ILifecycleContext {
    public LifecycleStage CurrentStage => LifecycleStage.PreOutboxInline;
    public Guid? EventId => null;
    public Guid? StreamId => null;
    public Type? PerspectiveType => null;
    public Guid? LastProcessedEventId => null;
    public MessageSource? MessageSource => null;
    public int? AttemptNumber => null;
    public ProcessingMode? ProcessingMode => null;
  }
}
