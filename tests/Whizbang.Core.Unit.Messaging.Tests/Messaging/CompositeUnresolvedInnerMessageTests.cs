// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Issue #915: a composite's inner list is polymorphic <see cref="IMessage"/>, and a consumer that
/// handles only SOME of the inner event types has no metadata for the rest. Before the fix, one inner
/// element whose discriminator the consumer could not resolve failed the WHOLE composite
/// ("The JSON payload for polymorphic interface or abstract type 'IMessage' must specify a type
/// discriminator"), so the consumer lost the inner events it does handle too. An unresolvable inner
/// element now reads as <see cref="UnresolvedMessage"/>, and fan-out drops it the way it drops a child
/// this consumer does not subscribe to: a type the consumer cannot even name cannot have a consumer here.
/// </summary>
[Category("Messaging")]
[Category("JsonSerialization")]
public class CompositeUnresolvedInnerMessageTests {

  /// <summary>A consumer's composite. Public so the source generator registers it like a real one.</summary>
  public sealed class UnresolvedInnerProbeComposite : CompositeEventBase;

  /// <summary>An inner event this consumer handles. Public so it is registered as an IMessage derived type.</summary>
  public sealed record HandledInnerEvent : IEvent {
    [StreamId]
    public Guid StreamId { get; init; }
    public string Note { get; init; } = string.Empty;
  }

  /// <summary>A second inner event; its discriminator is rewritten to one no context knows.</summary>
  public sealed record OtherInnerEvent : IEvent {
    [StreamId]
    public Guid StreamId { get; init; }
    public string Note { get; init; } = string.Empty;
  }

  private const string UNKNOWN_DISCRIMINATOR = "Elsewhere.Contracts.EventThisServiceNeverReferenced";

  [Test]
  public async Task Deserialize_InnerDiscriminatorUnresolvable_KeepsResolvableInnerEventsAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var json = _compositeJsonWithOneUnresolvableInner(options, out var streamId);

    var composite = (UnresolvedInnerProbeComposite?)JsonSerializer.Deserialize(
      json, options.GetTypeInfo(typeof(UnresolvedInnerProbeComposite)));

    await Assert.That(composite).IsNotNull();
    await Assert.That(composite!.StreamId).IsEqualTo(streamId);
    await Assert.That(composite.Inner.Count).IsEqualTo(2)
      .Because("an inner element this consumer cannot resolve must not fail the whole composite");
    await Assert.That(composite.Inner[0]).IsTypeOf<HandledInnerEvent>();
    await Assert.That(((HandledInnerEvent)composite.Inner[0]).Note).IsEqualTo("handled");
    await Assert.That(composite.Inner[1]).IsTypeOf<UnresolvedMessage>();
  }

  [Test]
  public async Task Serialize_UnresolvedPlaceholder_RoundTripsAsPlaceholderAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(UnresolvedInnerProbeComposite));
    var original = new UnresolvedInnerProbeComposite {
      StreamId = Guid.CreateVersion7(),
      Inner = [new HandledInnerEvent { Note = "kept" }, new UnresolvedMessage()],
    };

    var json = JsonSerializer.Serialize(original, typeInfo);
    var roundTripped = (UnresolvedInnerProbeComposite?)JsonSerializer.Deserialize(json, typeInfo);

    await Assert.That(roundTripped!.Inner.Count).IsEqualTo(2)
      .Because("a consumer stores the composite as an inbox row before fan-out, so a placeholder it read "
             + "must survive being written and read back");
    await Assert.That(roundTripped.Inner[0]).IsTypeOf<HandledInnerEvent>();
    await Assert.That(roundTripped.Inner[1]).IsTypeOf<UnresolvedMessage>();
  }

  [Test]
  public async Task Deserialize_TopLevelMessageWithUnknownDiscriminator_StillRefusedAsync() {
    // The tolerance is for an ELEMENT nested inside a message the consumer does resolve. A top-level
    // polymorphic payload names the message itself; an unknown one there must still fail loudly.
    var options = JsonContextRegistry.CreateCombinedOptions();
    var envelopeInfo = JsonContextRegistry.GetLazyPolymorphicEnvelopeTypeInfo<IMessage>(options)!;
    // This envelope typeinfo is hand-built with the long member names (MessageId / Payload / Hops).
    var json = "{\"MessageId\":\"" + Guid.CreateVersion7() + "\",\"Payload\":{\"$type\":\"" + UNKNOWN_DISCRIMINATOR + "\"},\"Hops\":[]}";

    await Assert.That(() => JsonSerializer.Deserialize(json, envelopeInfo))
      .Throws<NotSupportedException>()
      .WithMessageContaining("type discriminator");
  }

  [Test]
  public async Task TryExpand_AtomicCompositeWithUnresolvedInner_ExpandsResolvableChildrenAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var streamId = Guid.CreateVersion7();
    var composite = new UnresolvedInnerProbeComposite {
      StreamId = streamId,
      Atomicity = FanoutAtomicity.Atomic,
      Inner = [new HandledInnerEvent { StreamId = streamId, Note = "kept" }, new UnresolvedMessage()],
    };
    var logs = new List<(LogLevel Level, string Message)>();
    await using var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(options))
      .AddLogging(b => b.AddProvider(new ListLoggerProvider(logs)))
      .BuildServiceProvider();

    var result = CompositeInboxFanout.TryExpand(composite, _sourceEnvelope(streamId), sp);

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded)
      .Because("an inner type this consumer cannot resolve is one it cannot consume; under Atomic that is "
             + "an unsubscribed child, not a failed one, or every mixed composite would dead-letter");
    await Assert.That(result.Children.Count).IsEqualTo(1);
    await Assert.That(result.Children[0].MessageType).Contains(nameof(HandledInnerEvent));
    await Assert.That(result.UnsubscribedChildren).IsEqualTo(1);
    await Assert.That(logs.Any(l => l.Level >= LogLevel.Information && l.Message.Contains("could not resolve", StringComparison.Ordinal)))
      .IsTrue()
      .Because("skipping an inner event is never silent: the count is logged per composite");
  }

  /// <summary>
  /// An inner event named by the name its type had before a rename is this consumer's event, not an unknown one. It is
  /// stored under the name its sender used: the child's id is derived from that name, so every consumer of the composite,
  /// released before the rename or after it, gives the child the same id.
  /// </summary>
  [Test]
  public async Task TryExpand_AnInnerEventUnderItsFormerName_IsExpandedUnderThatNameAsync() {
    const string formerFullName = "Legacy.Contracts.InnerEventBeforeTheRename";
    var former = TypeNameFormatter.FormatFormerName(typeof(OtherInnerEvent), formerFullName);
    JsonContextRegistry.RegisterTypeName(
      former, typeof(OtherInnerEvent), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
    var options = JsonContextRegistry.CreateCombinedOptions();
    var json = _compositeJsonWithOneUnresolvableInner(options, out var streamId)
      .Replace(UNKNOWN_DISCRIMINATOR, formerFullName, StringComparison.Ordinal);
    var composite = (UnresolvedInnerProbeComposite)JsonSerializer.Deserialize(
      json, options.GetTypeInfo(typeof(UnresolvedInnerProbeComposite)))!;
    await using var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(options)).AddLogging().BuildServiceProvider();

    var source = _sourceEnvelope(streamId, JsonElement.Parse(json));
    var result = CompositeInboxFanout.TryExpand(composite, source, sp);

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    await Assert.That(result.Children.Select(c => EventTypeMatchingHelper.NormalizeTypeName(c.MessageType))).IsEquivalentTo(
      [TypeNameFormatter.Format(typeof(HandledInnerEvent)), former]);
    await Assert.That(result.UnsubscribedChildren).IsEqualTo(0);
    var child = result.Children.Single(c => c.MessageType == former);
    await Assert.That(child.MessageId).IsEqualTo(CompositeChildIdentity.ForChild(source.MessageId.Value, 1, former))
      .Because("a consumer that still has the former name derives the child's id from it");
    await Assert.That(child.EnvelopeType).IsEqualTo(EnvelopeTypeNameHelper.Format(former));
    await Assert.That(child.IsEvent).IsTrue();
    var payload = child.Envelope.Payload;
    await Assert.That(payload.GetProperty("Note").GetString()).IsEqualTo("unknown here");
    await Assert.That(payload.TryGetProperty("$type", out _)).IsFalse()
      .Because("a child is stored as it would be had it been sent on its own");
  }

  /// <summary>Stands for an event only another service has, nested in a type of its sender's.</summary>
  public sealed record InnerForThisService : IEvent {
    [StreamId]
    public Guid StreamId { get; init; }
    public required string Note { get; init; }
  }

  /// <summary>
  /// #3374: a child only a local type represents is this consumer's event too, stored as its sender sent it. Skipped as a
  /// type nobody here can name, it was lost, though the same event sent on its own was handled.
  /// </summary>
  [Test]
  [Arguments(FanoutAtomicity.Atomic, "Note", CompositeInboxFanout.FanoutOutcome.Expanded)]
  [Arguments(FanoutAtomicity.Atomic, "Remark", CompositeInboxFanout.FanoutOutcome.Refused)]
  [Arguments(FanoutAtomicity.Independent, "Remark", CompositeInboxFanout.FanoutOutcome.Refused)]
  internal async Task TryExpand_AnInnerEventALocalTypeRepresents_IsExpandedAsSent_AndARefusedOneIsNeverDroppedAsync(
      FanoutAtomicity atomicity, string sentMember, CompositeInboxFanout.FanoutOutcome expected) {
    const string sent = "Elsewhere.Composites.Orders+InnerForAnyone, Elsewhere.Contracts";
    MessageRepresentations.Registered.Register(new(sent, 0, typeof(InnerForThisService), ["Note"], ["Note", "StreamId"]));
    var options = JsonContextRegistry.CreateCombinedOptions();
    var json = _compositeJsonWithOneUnresolvableInner(options, out var streamId)
      .Replace(UNKNOWN_DISCRIMINATOR, "Elsewhere.Composites.Orders.InnerForAnyone", StringComparison.Ordinal)
      .Replace("\"Note\":\"unknown here\"", $"\"{sentMember}\":\"as sent\",\"OnlyTheSenderKnows\":true", StringComparison.Ordinal);
    var read = (UnresolvedInnerProbeComposite)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(UnresolvedInnerProbeComposite)))!;
    var composite = new UnresolvedInnerProbeComposite { StreamId = streamId, Atomicity = atomicity, Inner = read.Inner };
    await using var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(options)).AddLogging().BuildServiceProvider();
    var source = _sourceEnvelope(streamId, JsonElement.Parse(json));

    var result = CompositeInboxFanout.TryExpand(composite, source, sp);

    await Assert.That(result.Outcome).IsEqualTo(expected).Because(result.Detail ?? "a refused child is this build's gap: the composite is kept for a later one");
    if (expected == CompositeInboxFanout.FanoutOutcome.Refused) {
      await Assert.That(result.Detail).Contains("requires Note");
      return;
    }
    await Assert.That(result.UnsubscribedChildren).IsEqualTo(0);
    var child = result.Children.Single(c => c.MessageType == sent);
    await Assert.That(child.MessageId).IsEqualTo(CompositeChildIdentity.ForChild(source.MessageId.Value, 1, sent)).Because("every consumer gives the child one id");
    await Assert.That(child.EnvelopeType).IsEqualTo(EnvelopeTypeNameHelper.Format(sent));
    await Assert.That(child.IsEvent).IsTrue();
    await Assert.That(child.Envelope.Payload.GetProperty("OnlyTheSenderKnows").GetBoolean()).IsTrue()
      .Because("what is stored is what was sent, not what the local type holds of it");
    await Assert.That(child.Envelope.Payload.TryGetProperty("$type", out _)).IsFalse();
  }

  /// <summary>A child at a version of its own.</summary>
  [global::Whizbang.Core.Attributes.SchemaVersion(2, Reason = "For the fan-out")]
  public sealed record VersionedInnerEvent : IEvent {
    [StreamId]
    public Guid StreamId { get; init; }
  }

  /// <summary>
  /// #3372: a child kept as its sender wrote it has the sender's version, which its composite doesn't say; this service's own
  /// would be a guess, and the composite's belongs to the composite. A child written here has this service's.
  /// </summary>
  [Test]
  public async Task TryExpand_AChildsVersion_IsThatOfWhoeverWroteItsPayloadAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var streamId = Guid.CreateVersion7();
    var composite = new UnresolvedInnerProbeComposite { StreamId = streamId, Inner = [new VersionedInnerEvent { StreamId = streamId }] };
    await using var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(options)).AddLogging().BuildServiceProvider();
    var sent = JsonSerializer.SerializeToElement(composite, options.GetTypeInfo(typeof(UnresolvedInnerProbeComposite)));
    var composites = new MessageContractStamp { Version = 7 };

    var kept = CompositeInboxFanout.TryExpand(composite, _sourceEnvelope(streamId, sent, composites), sp).Children.Single();
    var written = CompositeInboxFanout.TryExpand(composite, _sourceEnvelope(streamId, contract: composites), sp).Children.Single();

    await Assert.That((kept.Envelope.Contract, kept.Metadata!.Contract)).IsEqualTo((null, null));
    var own = new MessageContractStamp { Version = 2 };
    await Assert.That((written.Envelope.Contract, written.Metadata!.Contract)).IsEqualTo((own, own));
  }

  /// <summary>
  /// #3372: the composite's stamp says what each child it was written with is, so a receiver that keeps a child as sent keeps
  /// its version too.
  /// </summary>
  [Test]
  public async Task ACompositeWrittenHere_SaysEachChildsVersion_AndAReceiverGivesItToTheChildAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var serializer = new EnvelopeSerializer(options);
    var streamId = Guid.CreateVersion7();
    await using var sp = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(serializer).AddLogging().BuildServiceProvider();
    MessageEnvelope<JsonElement> sent(params IMessage[] inner) => serializer.SerializeEnvelope(new MessageEnvelope<UnresolvedInnerProbeComposite> {
      MessageId = MessageId.New(),
      Payload = new UnresolvedInnerProbeComposite { StreamId = streamId, Inner = [.. inner] },
      Hops = _sourceEnvelope(streamId).Hops,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    }).JsonEnvelope;
    var mixed = sent(new HandledInnerEvent { StreamId = streamId }, new VersionedInnerEvent { StreamId = streamId });

    await Assert.That(sent(new HandledInnerEvent { StreamId = streamId }).Contract).IsNull().Because("a composite of messages that never changed is what it was");
    await Assert.That(mixed.Contract!.Inner!.ToArray()).IsEquivalentTo([null, new MessageContractStamp { Version = 2 }], TUnit.Assertions.Enums.CollectionOrdering.Matching);

    var typed = (UnresolvedInnerProbeComposite)serializer.DeserializeMessage(mixed, TypeNameFormatter.Format(typeof(UnresolvedInnerProbeComposite)));
    var children = CompositeInboxFanout.TryExpand(typed, mixed, sp).Children;
    await Assert.That(children.Select(static c => (c.Envelope.Contract, c.Metadata!.Contract)).ToArray())
      .IsEquivalentTo([(null, null), (new MessageContractStamp { Version = 2 }, new MessageContractStamp { Version = 2 })], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  /// <summary>#3372: a raw child has the version its bundle carries for it, or none, and never its bundle's own.</summary>
  [Test]
  public async Task ARawChild_HasTheVersionItsBundleCarriesForItAsync() {
    var streamId = Guid.CreateVersion7();
    await using var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions())).AddLogging().BuildServiceProvider();
    var third = new MessageContractStamp { Key = "sales/order", Version = 3 };
    CoalescedEventsComposite bundle(List<MessageContractStamp?>? contracts) => new() {
      StreamId = streamId,
      InnerPayloads = [JsonElement.Parse("{}"), JsonElement.Parse("{}")],
      InnerTypeNames = ["Elsewhere.A, Elsewhere", "Elsewhere.B, Elsewhere"],
      InnerEventIds = [Guid.CreateVersion7(), Guid.CreateVersion7()],
      InnerStreamIds = [streamId, streamId],
      InnerContracts = contracts,
    };
    CompositeInboxFanout.FanoutResult expand(List<MessageContractStamp?>? contracts) =>
      CompositeInboxFanout.TryExpand(bundle(contracts), _sourceEnvelope(streamId, contract: new MessageContractStamp { Version = 7 }), sp);

    await Assert.That(expand([third, null]).Children.Select(static c => (c.Envelope.Contract, c.Metadata!.Contract)).ToArray())
      .IsEquivalentTo([(third, third), (null, null)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(expand(null).Children.Count(static c => c.Envelope.Contract is null && c.Metadata!.Contract is null)).IsEqualTo(2);
    await Assert.That(expand([third]).Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Failed).Because("the lists are parallel, and a gap would give a child another's version");
  }

  /// <summary>
  /// A child under its type's current name that still reads as unresolved is one this build set aside, such as a type
  /// whose metadata cannot be built. Reading it here would fail, and under Atomic would fail the whole composite.
  /// </summary>
  [Test]
  public async Task TryExpand_AnUnresolvedInnerUnderACurrentName_StaysSkippedAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var streamId = Guid.CreateVersion7();
    var composite = new UnresolvedInnerProbeComposite {
      StreamId = streamId,
      Atomicity = FanoutAtomicity.Atomic,
      Inner = [new HandledInnerEvent { StreamId = streamId, Note = "kept" }, new OtherInnerEvent { StreamId = streamId, Note = "set aside" }],
    };
    var json = JsonSerializer.SerializeToElement(composite, options.GetTypeInfo(typeof(UnresolvedInnerProbeComposite)));
    composite.Inner[1] = new UnresolvedMessage();
    await using var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(options)).AddLogging().BuildServiceProvider();

    var result = CompositeInboxFanout.TryExpand(composite, _sourceEnvelope(streamId, json), sp);

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    await Assert.That(result.Children.Select(c => EventTypeMatchingHelper.NormalizeTypeName(c.MessageType))).IsEquivalentTo([TypeNameFormatter.Format(typeof(HandledInnerEvent))]);
    await Assert.That(result.UnsubscribedChildren).IsEqualTo(1);
  }

  // ------------------------------------------------------------------------------------------

  private static string _compositeJsonWithOneUnresolvableInner(JsonSerializerOptions options, out Guid streamId) {
    streamId = Guid.CreateVersion7();
    var composite = new UnresolvedInnerProbeComposite {
      StreamId = streamId,
      Inner = [new HandledInnerEvent { Note = "handled" }, new OtherInnerEvent { Note = "unknown here" }],
    };
    var json = JsonSerializer.Serialize(composite, options.GetTypeInfo(typeof(UnresolvedInnerProbeComposite)));
    var otherDiscriminator = typeof(OtherInnerEvent).FullName!.Replace('+', '.');
    if (!json.Contains(otherDiscriminator, StringComparison.Ordinal)) {
      throw new InvalidOperationException($"Fixture assumption broken: discriminator '{otherDiscriminator}' not in {json}");
    }
    return json.Replace(otherDiscriminator, UNKNOWN_DISCRIMINATOR, StringComparison.Ordinal);
  }

  private static MessageEnvelope<JsonElement> _sourceEnvelope(Guid streamId, JsonElement? payload = null, MessageContractStamp? contract = null) => new() {
    Contract = contract,
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    MessageId = MessageId.New(),
    Payload = payload ?? JsonSerializer.SerializeToElement(new { }),
    Hops = [new MessageHop {
      Type = HopType.Current,
      Timestamp = DateTimeOffset.UtcNow,
      ServiceInstance = ServiceInstanceInfo.Unknown,
      Metadata = new Dictionary<string, JsonElement> {
        ["AggregateId"] = JsonSerializer.SerializeToElement(streamId.ToString()),
      },
    }],
  };

  private sealed class ListLoggerProvider(List<(LogLevel Level, string Message)> entries) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new Sink(entries);
    public void Dispose() { }

    private sealed class Sink(List<(LogLevel Level, string Message)> entries) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        lock (entries) {
          entries.Add((logLevel, formatter(state, exception)));
        }
      }
    }
  }
}
