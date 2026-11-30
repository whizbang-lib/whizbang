// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Offloads;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2704: a redelivery bundle must fit the transport's message size limit as it is serialized, not by the raw length of
/// the bodies it carries. A bundle measured over that limit is split until each part fits; an event that cannot fit
/// alone ships as a body-offload claim when the service offloads bodies, and is otherwise refused: left out of the answer,
/// its stream named partial so the receiver never marks it covered, while every other event of the request is answered.
/// Before, the oversized bundle failed at the broker and the whole request went unanswered.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/RedeliveryPump.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/RedeliveryAnswerPublication.cs</code-under-test>
public class RedeliveryPumpTransportLimitTests {
  private const int SERVICE_BUS_STANDARD = 256 * 1024;

  private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();

  private static ServiceInstanceProvider _instance() => new(configuration: new ConfigurationBuilder().Build());

  private static RedeliveryEvent _evt(Guid stream, long version, int bodyBytes = 0) => new() {
    EventId = TrackedGuid.New().Value,
    StreamId = stream,
    Version = version,
    CommitSequence = version,
    EventType = "Contracts.ProbeHappened",
    EventData = bodyBytes == 0 ? "{\"seeded\":true}" : "{\"pad\":\"" + new string('x', bodyBytes) + "\"}",
    Metadata = "{}",
    Scope = null,
    Flags = 0,
  };

  private static RedeliveryPump _pump(LimitedTransport transport, RedeliveryPumpOptions? options = null) =>
    new(transport, new EnvelopeSerializer(_json), _instance(), new CompositeFactory(), options) { JsonOptions = _json };

  [Test]
  public async Task Publish_AnEventLargerThanTheTransportLimit_IsRefused_AndEveryOtherEventShipsAsync() {
    var transport = new LimitedTransport(SERVICE_BUS_STANDARD);
    var pump = _pump(transport);
    var stream = TrackedGuid.New().Value;
    var before = _evt(stream, 1);
    var oversized = _evt(stream, 2, bodyBytes: 300 * 1024);
    var after = _evt(stream, 3);

    var published = await pump.PublishAsync([before, oversized, after], topic: "repair-topic", target: "svc");

    await Assert.That(published).IsEqualTo(2).Because("the bundle was split around the event that cannot fit");
    await Assert.That(transport.Composites.SelectMany(c => c.InnerEventIds).ToList()).IsEquivalentTo([before.EventId, after.EventId],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the event that cannot fit is left out; the rest of the request is still answered (#2704)");
    await Assert.That(pump.RefusedEventIds).IsEquivalentTo([oversized.EventId]);
    await Assert.That(transport.LargestBody).IsLessThanOrEqualTo(SERVICE_BUS_STANDARD - new RedeliveryPumpOptions().TransportHeadroomBytes);
  }

  [Test]
  public async Task Publish_ABundleOverTheTransportLimit_IsSplitUntilEachPartFits_InOrderAsync() {
    const int LIMIT = 40_000;
    var transport = new LimitedTransport(LIMIT);
    var options = new RedeliveryPumpOptions { MaxBytesPerComposite = 10_000_000, TransportHeadroomBytes = 1_000 };
    var pump = _pump(transport, options);
    var stream = TrackedGuid.New().Value;
    var events = Enumerable.Range(1, 10).Select(v => _evt(stream, v, bodyBytes: 6_000)).ToList();

    var published = await pump.PublishAsync(events, topic: "repair-topic", target: "svc");

    await Assert.That(published).IsGreaterThan(1).Because("ten 6 KB bodies are more than one 39 KB bundle holds");
    await Assert.That(transport.LargestBody).IsLessThanOrEqualTo(LIMIT - options.TransportHeadroomBytes);
    await Assert.That(transport.Composites.SelectMany(c => c.InnerEventIds).ToList())
      .IsEquivalentTo(events.ConvertAll(e => e.EventId), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every event ships, once, in its stream's order");
    await Assert.That(pump.RefusedEventIds).IsEmpty();
  }

  [Test]
  public async Task Publish_WithoutATransportLimit_ShipsTheOversizedEvent_AsBeforeAsync() {
    var transport = new LimitedTransport(null);
    var pump = _pump(transport);
    var oversized = _evt(TrackedGuid.New().Value, 1, bodyBytes: 300 * 1024);

    var published = await pump.PublishAsync([oversized], topic: "repair-topic", target: "svc");

    await Assert.That(published).IsEqualTo(1).Because("a transport with no limit takes any size; nothing is measured");
    await Assert.That(pump.RefusedEventIds).IsEmpty();
  }

  [Test]
  public async Task Publish_WhenTheServiceOffloadsBodies_TheOversizedEventShipsAsAClaimAsync() {
    var transport = new LimitedTransport(SERVICE_BUS_STANDARD);
    var hook = new ClaimHook();
    var pump = new RedeliveryPump(transport, new EnvelopeSerializer(_json), _instance(), new CompositeFactory()) {
      JsonOptions = _json,
      PostSerializeHooks = new PostSerializeHookChain([hook]),
      OffloadsOversizedBodies = true,
    };
    var small = _evt(TrackedGuid.New().Value, 1);
    var oversized = _evt(TrackedGuid.New().Value, 1, bodyBytes: 300 * 1024);

    var published = await pump.PublishAsync([small, oversized], topic: "repair-topic", target: "svc");

    await Assert.That(published).IsEqualTo(2);
    await Assert.That(pump.RefusedEventIds).IsEmpty().Because("the body store takes what the transport cannot");
    await Assert.That(hook.Sizes.Max()).IsGreaterThan(SERVICE_BUS_STANDARD).Because("the hook saw the whole bundle");
    var (_, claimedDestination, _) = transport.Sent.Single(s => s.Bytes is not null && s.Bytes.Value.Length == ClaimHook.CLAIM.Length);
    await Assert.That(claimedDestination.Metadata!.ContainsKey(ClaimHook.HEADER)).IsTrue()
      .Because("the hook's headers travel with the claim, so the receiver rehydrates it");
    await Assert.That(transport.LargestBody).IsLessThanOrEqualTo(SERVICE_BUS_STANDARD);
  }

  [Test]
  public async Task PublishAnswer_ARefusedEvent_NamesItsStreamPartial_AndTheAnswerStillCompletesAsync() {
    var transport = new LimitedTransport(SERVICE_BUS_STANDARD);
    var pump = _pump(transport);
    var mixed = TrackedGuid.New().Value;
    var onlyOversized = TrackedGuid.New().Value;
    var shipped = _evt(mixed, 1);
    var refusedInMixed = _evt(mixed, 2, bodyBytes: 300 * 1024);
    var refusedAlone = _evt(onlyOversized, 1, bodyBytes: 300 * 1024);
    var answer = pump.BeginAnswer("repair-topic", "svc", answersWholeType: false);

    var first = await answer.PublishAsync([shipped, refusedInMixed, refusedAlone], new RedeliveryAnswerWindow(0, 100));
    var everythingRefused = await answer.PublishAsync([_evt(onlyOversized, 2, bodyBytes: 300 * 1024)], new RedeliveryAnswerWindow(0, 100));
    var last = await answer.CompleteAsync();

    await Assert.That(first + everythingRefused + last).IsEqualTo(1);
    await Assert.That(everythingRefused).IsEqualTo(0).Because("a selection whose every event is refused publishes nothing and does not throw");
    var bundle = transport.Composites.Single();
    await Assert.That(bundle.InnerEventIds).IsEquivalentTo([shipped.EventId]);
    await Assert.That(bundle.AnsweredPartialStreamIds).Contains(mixed)
      .Because("the stream lost an event to the refusal, so the receiver must not mark it covered");
    await Assert.That(bundle.AnsweredPartialStreamIds).Contains(onlyOversized)
      .Because("a stream whose every event was refused is named too, so no bucket of it is marked from this answer");
    await Assert.That(bundle.AnswerBundleCount).IsEqualTo(1).Because("the answer still ends, with the bundles it has");
    await Assert.That(pump.RefusedEventIds.Count).IsEqualTo(3);
  }

  [Test]
  public async Task PublishAnswer_AStreamWhoseOnlyEventIsRefused_IsNamedOnABundleThatCarriesItWholeOtherwiseAsync() {
    var transport = new LimitedTransport(SERVICE_BUS_STANDARD);
    var pump = _pump(transport);
    var whole = TrackedGuid.New().Value;
    var refused = TrackedGuid.New().Value;
    var shipped = _evt(whole, 1);

    _ = await pump.PublishAnswerAsync([shipped, _evt(refused, 1, bodyBytes: 300 * 1024)], new RedeliveryAnswerWindow(0, 100),
      topic: "repair-topic", target: "svc");

    var bundle = transport.Composites.Single();
    await Assert.That(bundle.InnerEventIds).IsEquivalentTo([shipped.EventId]);
    await Assert.That(bundle.AnsweredPartialStreamIds).IsEquivalentTo([refused])
      .Because("the bundle carries its own stream whole, and names the refused one so no bucket of it is marked");
  }

  [Test]
  public async Task Publish_WithAnEmptyHookChain_SendsTheBundleAsItIsAsync() {
    var transport = new LimitedTransport(SERVICE_BUS_STANDARD);
    var pump = new RedeliveryPump(transport, new EnvelopeSerializer(_json), _instance(), new CompositeFactory()) {
      JsonOptions = _json,
      PostSerializeHooks = new PostSerializeHookChain([]),
    };
    var evt = _evt(TrackedGuid.New().Value, 1);

    _ = await pump.PublishAsync([evt], topic: "repair-topic", target: "svc");

    await Assert.That(transport.Sent.Single().Bytes).IsNull().Because("no hook to run, so the transport serializes it");
    await Assert.That(transport.Composites.Single().InnerEventIds).IsEquivalentTo([evt.EventId]);
  }

  [Test]
  public async Task Options_TransportHeadroom_DefaultsTo16KBAsync() {
    await Assert.That(new RedeliveryPumpOptions().TransportHeadroomBytes).IsEqualTo(16_384)
      .Because("broker headers and the answer's own fields ride beside the body under the same limit");
  }

  /// <summary>A transport with a message size limit that records what it was handed.</summary>
  private sealed class LimitedTransport(long? limit) : ITransport {
    public List<(IMessageEnvelope Envelope, TransportDestination Destination, ReadOnlyMemory<byte>? Bytes)> Sent { get; } = [];
    public List<RedeliveryComposite> Composites { get; } = [];
    public long LargestBody { get; private set; }
    public long? MaxMessageSizeBytes => limit;
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      var bytes = preSerializedBytes ?? JsonSerializer.SerializeToUtf8Bytes(envelope, _json.GetTypeInfo(envelope.GetType()));
      if (limit is long max && bytes.Length > max) {
        throw new InvalidOperationException($"MessageSizeExceeded: {bytes.Length} > {max}");
      }
      Sent.Add((envelope, destination, preSerializedBytes));
      LargestBody = Math.Max(LargestBody, bytes.Length);
      if (preSerializedBytes is null && envelope is MessageEnvelope<JsonElement> json) {
        Composites.Add(json.Payload.Deserialize<RedeliveryComposite>(_json)!);
      }
      return Task.CompletedTask;
    }

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
      CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();
  }

  /// <summary>Stands in for the body-offload hook: anything over the transport's limit becomes a small claim.</summary>
  private sealed class ClaimHook : IPostSerializeHook {
    public const string HEADER = "test.is-claim";
    public static readonly byte[] CLAIM = "{\"claim\":true}"u8.ToArray();
    public List<int> Sizes { get; } = [];
    public int Order => 1000;

    public Task<PostSerializeResult> RunAsync(PostSerializeContext context, CancellationToken cancellationToken) {
      Sizes.Add(context.SerializedBytes.Length);
      if (context.TransportMaxMessageSizeBytes is not long max || context.SerializedBytes.Length <= max) {
        return Task.FromResult(new PostSerializeResult());
      }
      return Task.FromResult(new PostSerializeResult {
        NewSerializedBytes = CLAIM,
        AdditionalDestinationMetadata = new Dictionary<string, JsonElement> { [HEADER] = JsonElement.Parse("true") },
      });
    }
  }
}
