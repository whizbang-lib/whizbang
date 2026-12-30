// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// When the inbox handles a received message, a receptor with no <c>[FireAt]</c> runs with the inline PostInbox stage
/// (#3427), so its failure is the stage's and the row is retried. The registry stores stages, not attributes, so the
/// default registration is recognized as a receptor registered at both default stages
/// (<see cref="LifecycleStage.LocalImmediateInline"/> and <see cref="LifecycleStage.PostInboxDetached"/>): the inline
/// stage runs its own receptors, then those; the detached stage runs what is left, the receptors attributed to it.
/// Every other invocation runs its stage's own receptors, as always.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/InboxHandlingReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DefaultReceptorRegistration.cs</code-under-test>
/// <docs>messaging/inbox-pattern</docs>
[Category("Messaging")]
[Category("Lifecycle")]
public class ReceptorInvokerInboxHandlingTests {
  private static readonly LifecycleStage[] _defaultStages = [LifecycleStage.LocalImmediateInline, LifecycleStage.PostInboxDetached];

  private sealed record Received : IMessage;

  [Test]
  public async Task TheInlineStage_RunsItsOwnReceptorsFirst_ThenTheDefaultOnes_EachOnceAsync() {
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);
    registry.Generated("Inline", LifecycleStage.PostInboxInline);
    // Attributed with both default stages and the inline one: one receptor, run once, at its inline position.
    registry.Generated("Everywhere", [.. _defaultStages, LifecycleStage.PostInboxInline]);
    registry.Generated("SecondAttributeFree", _defaultStages);

    await _handleAsync(registry, LifecycleStage.PostInboxInline);

    await Assert.That(string.Join(",", registry.Ran)).IsEqualTo("Inline,Everywhere,AttributeFree,SecondAttributeFree");
  }

  [Test]
  public async Task TheDetachedStage_RunsOnlyTheReceptorsAttributedToIt_NeverADefaultOneAsync() {
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);
    registry.Generated("Detached", LifecycleStage.PostInboxDetached);

    await _handleAsync(registry, LifecycleStage.PostInboxDetached);

    await Assert.That(registry.Ran).IsEquivalentTo(["Detached"])
      .Because("the default receptor ran with the inline stage, and one receptor runs once per delivery");
  }

  [Test]
  public async Task AReceptorAtOneDefaultStageOnly_IsNotADefaultReceptorAsync() {
    var registry = new StagedRegistry();
    registry.Generated("LocalOnly", LifecycleStage.LocalImmediateInline);
    registry.Generated("DetachedOnly", LifecycleStage.PostInboxDetached);

    await _handleAsync(registry, LifecycleStage.PostInboxInline);
    await Assert.That(registry.Ran).IsEmpty().Because("neither holds the default registration, which is both stages");

    await _handleAsync(registry, LifecycleStage.PostInboxDetached);
    await Assert.That(registry.Ran).IsEquivalentTo(["DetachedOnly"]);
  }

  [Test]
  public async Task ARuntimeReceptor_IsRecognizedByItsInstance_AndAGeneratedIdIsNeverARuntimeInstanceAsync() {
    // A runtime registration's id names its stage, so the instance is what its stages share; two instances of one
    // class are two receptors, and a generated receptor is never the same receptor as a runtime one with its id.
    var registry = new StagedRegistry();
    // Any object stands for the receptor instance: only its identity is compared.
    registry.Runtime("runtime-both", new object(), _defaultStages);
    registry.Runtime("runtime-local", new object(), LifecycleStage.LocalImmediateInline);
    registry.Runtime("runtime-detached", new object(), LifecycleStage.PostInboxDetached);
    registry.Generated("shared-id", LifecycleStage.LocalImmediateInline);
    registry.Runtime("shared-id", new object(), LifecycleStage.PostInboxDetached);
    registry.Generated("generated-detached", LifecycleStage.PostInboxDetached);

    await _handleAsync(registry, LifecycleStage.PostInboxInline);
    await Assert.That(registry.Ran).IsEquivalentTo(["runtime-both"]);

    registry.Ran.Clear();
    await _handleAsync(registry, LifecycleStage.PostInboxDetached);
    await Assert.That(registry.Ran).IsEquivalentTo(["runtime-detached", "shared-id", "generated-detached"]);
  }

  [Test]
  [Arguments(LifecycleStage.PostInboxInline, false, "Inline")]
  [Arguments(LifecycleStage.PostInboxDetached, false, "AttributeFree,Detached")]
  [Arguments(LifecycleStage.LocalImmediateInline, true, "AttributeFree")]
  [Arguments(LifecycleStage.LocalImmediateInline, false, "AttributeFree")]
  [Arguments(LifecycleStage.PreInboxInline, true, "Pre")]
  public async Task AnInvocationThatIsNotTheInboxHandlingAPostInboxStage_RunsItsStagesOwnReceptorsAsync(
      LifecycleStage stage, bool inboxHandling, string expected) {
    // The local dispatch path, the PreInbox stages and every caller that does not say it is the inbox's handling are
    // unchanged: a default receptor runs where it is registered.
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);
    registry.Generated("Inline", LifecycleStage.PostInboxInline);
    registry.Generated("Detached", LifecycleStage.PostInboxDetached);
    registry.Generated("Pre", LifecycleStage.PreInboxInline);

    await _handleAsync(registry, stage, inboxHandling);

    await Assert.That(string.Join(",", registry.Ran)).IsEqualTo(expected);
  }

  [Test]
  public async Task WithNoLifecycleContext_OrAnotherContextType_TheStagesOwnReceptorsRunAsync() {
    var registry = new StagedRegistry();
    registry.Generated("AttributeFree", _defaultStages);
    registry.Generated("Inline", LifecycleStage.PostInboxInline);
    await using var services = new ServiceCollection().BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, services);

    await invoker.InvokeAsync(_envelope(MessageId.New()), LifecycleStage.PostInboxInline, context: null, CancellationToken.None);
    await invoker.InvokeAsync(_envelope(MessageId.New()), LifecycleStage.PostInboxInline, new OtherContext(), CancellationToken.None);

    await Assert.That(registry.Ran).IsEquivalentTo(["Inline", "Inline"]);
  }

  [Test]
  public async Task ADefaultReceptorThatThrows_FailsTheInlineStage_AndRunsAgainWhenTheMessageIsRetriedAsync() {
    var registry = new StagedRegistry { FailuresLeft = 1 };
    registry.Generated("AttributeFree", _defaultStages);
    await using var services = new ServiceCollection().AddSingleton(new LifecycleStageTracker()).BuildServiceProvider();
    var messageId = MessageId.New();

    await Assert.That(async () => await _handleAsync(registry, LifecycleStage.PostInboxInline, services: services, messageId: messageId))
      .ThrowsExactly<TimeoutException>();
    // The retry: the row is read again, so it is a new envelope with the same message id, in the same process.
    await _handleAsync(registry, LifecycleStage.PostInboxInline, services: services, messageId: messageId);
    await _handleAsync(registry, LifecycleStage.PostInboxInline, services: services, messageId: messageId);

    await Assert.That(registry.Ran).IsEquivalentTo(["AttributeFree", "AttributeFree"])
      .Because("the stage that threw gave its claim back, and the stage that then succeeded has fired");
  }

  [Test]
  public async Task TheDefaultRegistration_IsAReceptorAtBothDefaultStages_InItsLocalOrderAsync() {
    var none = new StagedRegistry();
    var half = new StagedRegistry();
    half.Generated("LocalOnly", LifecycleStage.LocalImmediateInline);
    half.Generated("DetachedOnly", LifecycleStage.PostInboxDetached);
    half.Generated("Inline", LifecycleStage.PostInboxInline);
    var both = new StagedRegistry();
    both.Generated("Second", LifecycleStage.PostInboxDetached);
    both.Generated("First", _defaultStages);
    both.Generated("Second", LifecycleStage.LocalImmediateInline);

    await Assert.That(DefaultReceptorRegistration.Any(none, typeof(Received))).IsFalse();
    await Assert.That(DefaultReceptorRegistration.Any(half, typeof(Received))).IsFalse();
    await Assert.That(DefaultReceptorRegistration.Any(both, typeof(Received))).IsTrue();
    await Assert.That(DefaultReceptorRegistration.Any(both, typeof(string))).IsFalse();
    await Assert.That(DefaultReceptorRegistration.Any(both, messageType: null)).IsFalse()
      .Because("a wire name that resolved to no type has no receptor");
    await Assert.That(DefaultReceptorRegistration.For(half, typeof(Received))).IsEmpty();
    await Assert.That(string.Join(",", DefaultReceptorRegistration.For(both, typeof(Received)).Select(r => r.ReceptorId)))
      .IsEqualTo("First,Second").Because("the default receptors keep the order the local handler stage runs them in");
  }

  [Test]
  public async Task TheGeneratorsOwnRegistrations_AreSplitTheSameWay_AttributeFreeInline_AttributedDetachedStaysDetachedAsync() {
    // The rule is read off the registry, so it is checked against what the generator really emits for this assembly:
    // the four probe receptors below, one with no [FireAt] and three attributed.
    var registry = new Whizbang.Core.Unit.Messaging.Tests.Generated.GeneratedReceptorRegistry();
    string[] names(IReadOnlyList<ReceptorInfo> receptors) => [.. receptors.Select(r => r.ReceptorId[(r.ReceptorId.LastIndexOf('.') + 1)..])];

    var defaults = names(DefaultReceptorRegistration.For(registry, typeof(InboxHandlingProbe)));
    var inline = names(InboxHandlingReceptors.At(registry, typeof(InboxHandlingProbe), LifecycleStage.PostInboxInline));
    var detached = names(InboxHandlingReceptors.At(registry, typeof(InboxHandlingProbe), LifecycleStage.PostInboxDetached));

    await Assert.That(defaults).IsEquivalentTo([nameof(AttributeFreeInboxProbeReceptor), nameof(BothDefaultStagesInboxProbeReceptor)])
      .Because("no [FireAt] is the two default stages, and a receptor attributed with exactly those two has the same registration");
    await Assert.That(inline[0]).IsEqualTo(nameof(InlineInboxProbeReceptor)).Because("the inline stage's own receptors run first");
    await Assert.That(inline).IsEquivalentTo(
      [nameof(InlineInboxProbeReceptor), nameof(AttributeFreeInboxProbeReceptor), nameof(BothDefaultStagesInboxProbeReceptor)]);
    await Assert.That(detached).IsEquivalentTo([nameof(DetachedInboxProbeReceptor)])
      .Because("[FireAt(PostInboxDetached)] registers at that stage only, so the receptor keeps its detached behavior");
    await Assert.That(InboxHandlingReceptors.HasDetached(registry, typeof(InboxHandlingProbe))).IsTrue();
    await Assert.That(InboxHandlingReceptors.HasDetached(registry, typeof(Received))).IsFalse();
  }

  // ========================================
  // Helpers
  // ========================================

  private static async Task _handleAsync(
      StagedRegistry registry, LifecycleStage stage, bool inboxHandling = true, IServiceProvider? services = null, MessageId? messageId = null) {
    await using var own = new ServiceCollection().BuildServiceProvider();
    await new ReceptorInvoker(registry, services ?? own).InvokeAsync(_envelope(messageId ?? MessageId.New()), stage,
      new LifecycleExecutionContext {
        CurrentStage = stage,
        MessageSource = MessageSource.Inbox,
        AttemptNumber = 1,
        IsInboxHandling = inboxHandling,
      }, CancellationToken.None);
  }

  private static MessageEnvelope<Received> _envelope(MessageId messageId) =>
    new() {
      MessageId = messageId,
      Payload = new Received(),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };

  private sealed class StagedRegistry : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    public List<string> Ran { get; } = [];

    /// <summary>How many of the next runs throw.</summary>
    public int FailuresLeft { get; set; }

    /// <summary>Registers a receptor as the generator does: one id at every stage it is registered at, no instance.</summary>
    public void Generated(string id, params LifecycleStage[] stages) => _add(_receptor(id, runtimeInstance: null), stages);

    /// <summary>Registers a receptor as a runtime registration does: an instance, whatever its id.</summary>
    public void Runtime(string id, object instance, params LifecycleStage[] stages) => _add(_receptor(id, instance), stages);

    private void _add(ReceptorInfo receptor, LifecycleStage[] stages) {
      foreach (var stage in stages) {
        if (!_byStage.TryGetValue(stage, out var list)) {
          list = [];
          _byStage[stage] = list;
        }
        list.Add(receptor);
      }
    }

    private ReceptorInfo _receptor(string id, object? runtimeInstance) =>
      new(typeof(Received), id, (_, _, _, _, _) => {
        Ran.Add(id);
        if (FailuresLeft > 0) {
          FailuresLeft--;
          throw new TimeoutException("the receptor's dependency did not answer");
        }
        return ValueTask.FromResult<object?>(null);
      }, RuntimeInstance: runtimeInstance);

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(Received) && _byStage.TryGetValue(stage, out var list) ? list : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  private sealed class OtherContext : ILifecycleContext {
    public LifecycleStage CurrentStage => LifecycleStage.PostInboxInline;
    public Guid? EventId => null;
    public Guid? StreamId => null;
    public Type? PerspectiveType => null;
    public Guid? LastProcessedEventId => null;
    public MessageSource? MessageSource => null;
    public int? AttemptNumber => null;
    public ProcessingMode? ProcessingMode => null;
  }
}

/// <summary>The message the generated probe receptors below handle; nothing else in this assembly does.</summary>
public sealed record InboxHandlingProbe : IMessage;

/// <summary>A receptor with no <c>[FireAt]</c>: the generator registers it at the two default stages.</summary>
public sealed class AttributeFreeInboxProbeReceptor : IReceptor<InboxHandlingProbe> {
  /// <inheritdoc />
  public ValueTask HandleAsync(InboxHandlingProbe message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

/// <summary>A receptor attributed to the detached PostInbox stage: registered there only.</summary>
[FireAt(LifecycleStage.PostInboxDetached)]
public sealed class DetachedInboxProbeReceptor : IReceptor<InboxHandlingProbe> {
  /// <inheritdoc />
  public ValueTask HandleAsync(InboxHandlingProbe message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

/// <summary>A receptor attributed to the inline PostInbox stage: registered there only.</summary>
[FireAt(LifecycleStage.PostInboxInline)]
public sealed class InlineInboxProbeReceptor : IReceptor<InboxHandlingProbe> {
  /// <inheritdoc />
  public ValueTask HandleAsync(InboxHandlingProbe message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

/// <summary>A receptor attributed with exactly the two default stages: the same registration as no attribute.</summary>
[FireAt(LifecycleStage.LocalImmediateInline)]
[FireAt(LifecycleStage.PostInboxDetached)]
public sealed class BothDefaultStagesInboxProbeReceptor : IReceptor<InboxHandlingProbe> {
  /// <inheritdoc />
  public ValueTask HandleAsync(InboxHandlingProbe message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
