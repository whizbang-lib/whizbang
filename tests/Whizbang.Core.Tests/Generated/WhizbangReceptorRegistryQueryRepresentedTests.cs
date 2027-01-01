// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Registry;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tests.Helpers;

namespace Whizbang.Core.Tests.Generated;

/// <summary>
/// #3374: a message this service only knows through a local type that represents it is consumed here when that local type
/// is. The gate asks before the payload is read, so one of several representing types being consumed is enough.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/WhizbangReceptorRegistryQueryAdapter.cs</code-under-test>
[NotInParallel("ReceptorRegistryQueryAggregation")]
public class WhizbangReceptorRegistryQueryRepresentedTests {
  private const LifecycleStage STAGE = LifecycleStage.PreInboxInline;
  private const string CONSUMED = "Elsewhere.Gate.Consumed, Elsewhere.Contracts";
  private const string CONSUMED_VERSIONED = CONSUMED + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
  private const string UNCONSUMED = "Elsewhere.Gate.Unconsumed, Elsewhere.Contracts";
  private const string UNREPRESENTED = "Elsewhere.Gate.NobodyStandsForThis, Elsewhere.Contracts";
  private const string HAS_ITS_OWN_TYPE = "Elsewhere.Gate.HasItsOwnType, Elsewhere.Contracts";

  private sealed record Consumed;
  private sealed record OlderConsumed;
  private sealed record Unconsumed;
  private sealed record OwnType;

  private static readonly string _wire = TypeNameFormatter.Format(typeof(Consumed));
  private static readonly string _display = WhizbangReceptorRegistryQuery.NormalizeTypeName(_wire);

  [Before(Class)]
  public static void RegisterTheRepresentations() {
    // The newest version's type is asked first and nothing consumes it: the answer has to come from the other one.
    MessageRepresentations.Registered.Register(new("Elsewhere.Gate.Consumed", 2, typeof(OlderConsumed), [], []));
    MessageRepresentations.Registered.Register(new("Elsewhere.Gate.Consumed", 1, typeof(Consumed), [], []));
    MessageRepresentations.Registered.Register(new("Elsewhere.Gate.Unconsumed", 0, typeof(Unconsumed), [], []));
    MessageRepresentations.Registered.Register(new("Elsewhere.Gate.HasItsOwnType", 0, typeof(Consumed), [], []));
    JsonContextRegistry.RegisterTypeName(HAS_ITS_OWN_TYPE, typeof(OwnType), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
  }

  [Before(Test)]
  public void OnlyTheConsumedType() {
    AssemblyRegistry<ReceptorRegistryContribution>.ClearForTesting();
    WhizbangReceptorRegistryQuery.ClearCacheForTesting();
    AssemblyRegistry<ReceptorRegistryContribution>.Register(new ReceptorRegistryContribution {
      AnyConsumerTypes = [_display],
      InboxHandlerTypes = [_display],
      StageTypes = new Dictionary<LifecycleStage, IReadOnlyCollection<string>> { [STAGE] = [_display] },
      ConsumedMessages = [new ConsumedMessageInfo(_wire, IsEvent: true)],
    });
  }

  [After(Test)]
  public void Restore() => GeneratedRegistrations.RestoreReceptors();

  [Test]
  [Arguments(CONSUMED)]
  [Arguments(CONSUMED_VERSIONED)]
  public async Task ARepresentedMessage_IsConsumedWhenATypeStandingForItIsAsync(string sent) {
    var sut = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance);

    using (Assert.Multiple()) {
      await Assert.That(sut.HasAnyConsumer(sent)).IsTrue().Because("the receive gate discards what this answers false for");
      await Assert.That(sut.HasAnyConsumer(EnvelopeTypeNameHelper.Format(sent))).IsTrue().Because("transports ask by the envelope's name");
      await Assert.That(sut.HasInboxHandler(sent)).IsTrue();
      await Assert.That(sut.HasReceptors(STAGE, sent)).IsTrue().Because("a stage's receptors are skipped when this answers false");
      await Assert.That(sut.HasReceptors(LifecycleStage.PostInboxInline, sent)).IsFalse().Because("no receptor is declared for that stage");
      await Assert.That(sut.FindConsumedMessage(sent)).IsEqualTo(new ConsumedMessageInfo(_wire, IsEvent: true));
    }
  }

  private sealed record Replaced;
  private sealed record ReplacedByNothingConsumed;

  private sealed class Converter(Type source, Type target) : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [source];
    public IReadOnlyList<Type> TargetTypes => [target];
    public bool CanUpcast(IEvent storedEvent) => false;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  /// <summary>
  /// #2837: everything that asks what this service consumes (the receive gate, subscriptions, the advertised set, integrity,
  /// backfill) asks here, so an event a converter turns into a consumed one has to be listed here, or it never arrives.
  /// </summary>
  [Test]
  public async Task AnEventAConverterReads_IsConsumedWhenWhatItMakesIsAsync() {
    var (replaced, other) = (TypeNameFormatter.Format(typeof(Replaced)), TypeNameFormatter.Format(typeof(ReplacedByNothingConsumed)));
    IConsumerRegistry sut = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance, upcasters: new MessageUpcasterPipeline([
      new Converter(typeof(Replaced), typeof(Consumed)), new Converter(typeof(ReplacedByNothingConsumed), typeof(Unconsumed))]));

    using (Assert.Multiple()) {
      await Assert.That(sut.HasAnyConsumer(replaced)).IsTrue();
      await Assert.That(sut.HasAnyConsumer(EnvelopeTypeNameHelper.Format(replaced))).IsTrue();
      await Assert.That(sut.HasAnyConsumer(other)).IsFalse();
      await Assert.That(sut.GetConsumedEventTypes()).IsEquivalentTo([_wire, replaced]);
      await Assert.That(sut.FindConsumedMessage(replaced)).IsEqualTo(new ConsumedMessageInfo(replaced, IsEvent: true));
      await Assert.That(sut.FindConsumedMessage(_wire)).IsEqualTo(new ConsumedMessageInfo(_wire, IsEvent: true));
      await Assert.That(sut.FindConsumedMessage(other)).IsNull();
      await Assert.That(new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance).HasAnyConsumer(replaced)).IsFalse();
    }
  }

  /// <summary>A stage is skipped when this answers no, so it has to count the handlers of what the message becomes.</summary>
  [Test]
  public async Task AMessageAConverterReads_HasTheHandlersOfWhatItMakesAsync() {
    var (replaced, other) = (TypeNameFormatter.Format(typeof(Replaced)), TypeNameFormatter.Format(typeof(ReplacedByNothingConsumed)));
    var sut = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance, upcasters: new MessageUpcasterPipeline([
      new Converter(typeof(Replaced), typeof(Consumed)), new Converter(typeof(ReplacedByNothingConsumed), typeof(Unconsumed))]));

    using (Assert.Multiple()) {
      await Assert.That(sut.HasReceptors(STAGE, replaced)).IsTrue();
      await Assert.That(sut.HasReceptors(LifecycleStage.PostInboxInline, replaced)).IsFalse();
      await Assert.That(sut.HasInboxHandler(replaced)).IsTrue();
      await Assert.That(sut.HasReceptors(STAGE, other)).IsFalse();
      await Assert.That(sut.HasInboxHandler(other)).IsFalse();
    }
  }

  private sealed record OldCommand : ICommand;
  private sealed record NewCommand : ICommand;

  private sealed class CommandConverter : ICommandUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(OldCommand)];
    public IReadOnlyList<Type> TargetTypes => [typeof(NewCommand)];
    public bool CanUpcast(ICommand received, Whizbang.Core.Observability.MessageContractStamp? contract) => false;
    public ICommand Upcast(ICommand received) => received;
  }

  /// <summary>
  /// A command is sent to the inbox of its own namespace, and subscriptions are made from what this lists as handled. It is
  /// consumed as a command: listed as an event it would be audited and asked for again as one.
  /// </summary>
  [Test]
  public async Task ACommandAConverterReads_IsHandled_AndConsumedAsACommandAsync() {
    var (sent, handled) = (TypeNameFormatter.Format(typeof(OldCommand)), TypeNameFormatter.Format(typeof(NewCommand)));
    AssemblyRegistry<ReceptorRegistryContribution>.Register(new ReceptorRegistryContribution {
      AnyConsumerTypes = [WhizbangReceptorRegistryQuery.NormalizeTypeName(handled)],
      InboxHandlerTypes = [],
      StageTypes = new Dictionary<LifecycleStage, IReadOnlyCollection<string>>(),
      HandledMessages = [new HandledMessageInfo(WhizbangReceptorRegistryQuery.NormalizeTypeName(handled), "elsewhere", MessageKind.Command)],
      ConsumedMessages = [new ConsumedMessageInfo(handled, IsEvent: false)],
    });
    WhizbangReceptorRegistryQuery.ClearCacheForTesting();
    var sut = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance, upcasters: new MessageUpcasterPipeline([], [new CommandConverter()]));

    using (Assert.Multiple()) {
      await Assert.That(sut.GetHandledMessages()).Contains(
        new HandledMessageInfo(WhizbangReceptorRegistryQuery.NormalizeTypeName(sent), typeof(OldCommand).Namespace!.ToLowerInvariant(), MessageKind.Command));
      await Assert.That(sut.HasAnyConsumer(sent)).IsTrue();
      await Assert.That(sut.GetConsumedMessages()).Contains(new ConsumedMessageInfo(sent, IsEvent: false));
      await Assert.That(sut.FindConsumedMessage(sent)).IsEqualTo(new ConsumedMessageInfo(sent, IsEvent: false));
    }
  }

  [Test]
  [Arguments(UNCONSUMED)]
  [Arguments(UNREPRESENTED)]
  [Arguments(HAS_ITS_OWN_TYPE)]
  public async Task AMessageNoStandInConsumes_IsStillAnsweredNoAsync(string sent) {
    // The last one is read as its own type, never as a stand-in, so a stand-in's handlers would never run for it.
    var sut = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance);

    using (Assert.Multiple()) {
      await Assert.That(sut.HasAnyConsumer(sent)).IsFalse();
      await Assert.That(sut.HasInboxHandler(sent)).IsFalse();
      await Assert.That(sut.HasReceptors(STAGE, sent)).IsFalse();
      await Assert.That(sut.FindConsumedMessage(sent)).IsNull();
    }
  }
}
