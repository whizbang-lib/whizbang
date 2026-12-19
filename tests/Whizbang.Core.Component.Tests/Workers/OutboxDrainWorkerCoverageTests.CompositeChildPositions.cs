// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3216, the producer's side: an ordinary composite has no row in its origin's event store, but its children do (the
/// origin's own fan-out stored each under the id every receiver derives from the composite, its ordinal and its type). The
/// drain sends the composite with each child's commit sequence and stream version by ordinal, read from the store by
/// those ids (<see cref="ICompositeChildPositions"/>), so a receiver stores every child at its origin's position instead
/// of placing it by its derived id. A composite that carries its children's identity is left as it is (its bundle carries
/// their positions, #1628); anything else goes out unchanged.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
public partial class OutboxDrainWorkerCoverageTests {
  private sealed record ChildNoted(string Text) : IEvent;

  private sealed class OrdinaryComposite(params IMessage?[] inner) : ICompositeEvent {
    public IEnumerable<IMessage> InnerEvents => inner!;
  }

  private sealed class IdentityComposite(IMessage inner, Guid id) : IIdentityPreservingComposite {
    public IEnumerable<IMessage> InnerEvents => [inner];
    public IReadOnlyList<Guid> InnerEventIds => [id];
  }

  private sealed class RawComposite : IRawInnerComposite {
    public IEnumerable<IMessage> InnerEvents => [];
    public IReadOnlyList<JsonElement> InnerPayloads { get; } = [JsonElement.Parse("{}")];
    public IReadOnlyList<string> InnerTypeNames { get; } = ["Ns.Noted, Asm"];
  }

  /// <summary>The lifecycle deserializer the drain resolves a row's typed payload with, answering with a fixed message.</summary>
  private sealed class FixedPayloadDeserializer(object payload) : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => payload;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => payload;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => payload;
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => payload;
  }

  private sealed class FakeChildPositions(IReadOnlyDictionary<Guid, CompositeChildPosition> stored, Exception? failure = null)
      : ICompositeChildPositions {
    public ConcurrentQueue<IReadOnlyList<Guid>> Asked { get; } = new();

    public Task<IReadOnlyDictionary<Guid, CompositeChildPosition>> PositionsOfAsync(IReadOnlyList<Guid> childIds,
        CancellationToken cancellationToken = default) {
      Asked.Enqueue(childIds);
      if (failure is not null) {
        throw failure;
      }
      return Task.FromResult<IReadOnlyDictionary<Guid, CompositeChildPosition>>(
        childIds.Where(stored.ContainsKey).ToDictionary(id => id, id => stored[id]));
    }
  }

  private sealed class CapturingLogger : ILogger<OutboxDrainWorker> {
    public ConcurrentQueue<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Enqueue((logLevel, formatter(state, exception), exception));
  }

  private static (OutboxDrainWorker Worker, PublishStrategy Single, BulkSuccessStrategy Bulk) _compositeWorker(object payload,
      ICompositeChildPositions? positions, bool bulk, ILogger<OutboxDrainWorker>? logger = null) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    if (positions is not null) {
      services.AddSingleton(positions);
    }
    var single = new PublishStrategy();
    var many = new BulkSuccessStrategy();
    var worker = _buildDirectCallWorker(new FailureChannel(), publish: bulk ? many : single,
      deserializer: new FixedPayloadDeserializer(payload), sp: services.BuildServiceProvider(), logger: logger);
    return (worker, single, many);
  }

  private static async Task<MessageEnvelope<JsonElement>> _publishedAsync(object payload, ICompositeChildPositions? positions, bool bulk,
      Guid compositeId, ILogger<OutboxDrainWorker>? logger = null) {
    var (worker, single, many) = _compositeWorker(payload, positions, bulk, logger);
    var row = _row(compositeId, (Guid)TrackedGuid.New());
    if (bulk) {
      await worker.PublishBulkAsync([row], CancellationToken.None);
      return (MessageEnvelope<JsonElement>)many.BatchCalls.Single().Single().Envelope;
    }
    await Assert.That(await worker.PublishOneAsync(row, CancellationToken.None)).IsTrue();
    return (MessageEnvelope<JsonElement>)single.Published.Single().Envelope;
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AnOrdinaryComposite_GoesOutWithEachStoredChildsPosition_ByOrdinalAsync(bool bulk) {
    var compositeId = (Guid)TrackedGuid.New();
    var first = CompositeChildIdentity.ForChild(compositeId, 0, typeof(ChildNoted));
    var third = CompositeChildIdentity.ForChild(compositeId, 2, typeof(ChildNoted));
    var fourth = CompositeChildIdentity.ForChild(compositeId, 3, typeof(ChildNoted));
    var positions = new FakeChildPositions(new Dictionary<Guid, CompositeChildPosition> {
      [first] = new(101, 4),
      [third] = new(0, 6),   // stored, not yet stamped
    });

    var envelope = await _publishedAsync(
      new OrdinaryComposite(new ChildNoted("a"), null, new ChildNoted("c"), new ChildNoted("d")), positions, bulk, compositeId);

    await Assert.That(positions.Asked.Single()).IsEquivalentTo(new[] { first, third, fourth })
      .Because("the children are asked for by the ids the origin's fan-out stored them under; a null inner has none");
    await Assert.That(envelope.InnerSourceCommitSequences).IsEquivalentTo(new long[] { 101, 0, 0, 0 });
    await Assert.That(envelope.InnerSourceStreamVersions).IsEquivalentTo(new long[] { 4, 0, 6, 0 })
      .Because("each list runs by ordinal; zero is no position: a null inner, an unstamped sequence, a child not found");
    await Assert.That(envelope.SourceCommitSequence).IsEqualTo(0L).Because("the composite itself still has no position");
  }

  [Test]
  public async Task AnOrdinaryCompositeWithNoStoredChild_GoesOutUnchangedAsync() {
    var compositeId = (Guid)TrackedGuid.New();

    var envelope = await _publishedAsync(new OrdinaryComposite(new ChildNoted("a")),
      new FakeChildPositions(new Dictionary<Guid, CompositeChildPosition>()), bulk: true, compositeId);

    await Assert.That(envelope.InnerSourceCommitSequences).IsNull()
      .Because("a composite this service did not fan out itself (one it does not own) has nothing to send");
    await Assert.That(envelope.InnerSourceStreamVersions).IsNull();
  }

  [Test]
  public async Task AMessageThatIsNoOrdinaryComposite_IsNeverLookedUpAsync() {
    var positions = new FakeChildPositions(new Dictionary<Guid, CompositeChildPosition>());

    foreach (var payload in new object[] { new ChildNoted("plain"), new IdentityComposite(new ChildNoted("x"), (Guid)TrackedGuid.New()), new RawComposite() }) {
      var envelope = await _publishedAsync(payload, positions, bulk: false, (Guid)TrackedGuid.New());
      await Assert.That(envelope.InnerSourceCommitSequences).IsNull();
    }

    await Assert.That(positions.Asked).IsEmpty()
      .Because("an event has its own position, and a bundle that carries its children's ids carries their positions (#1628)");
  }

  [Test]
  public async Task WithNoPositionSourceRegistered_TheCompositeGoesOutUnchangedAsync() {
    var envelope = await _publishedAsync(new OrdinaryComposite(new ChildNoted("a")), positions: null, bulk: true, (Guid)TrackedGuid.New());

    await Assert.That(envelope.InnerSourceCommitSequences).IsNull();
  }

  /// <summary>
  /// The positions are an improvement on what a receiver can work out alone, never a condition of sending: a lookup that
  /// fails is logged with the composite it was for and the composite goes out as an older producer sends it.
  /// </summary>
  [Test]
  public async Task ALookupThatFails_IsLogged_AndTheCompositeGoesOutWithoutPositionsAsync() {
    var compositeId = (Guid)TrackedGuid.New();
    var logger = new CapturingLogger();

    var envelope = await _publishedAsync(new OrdinaryComposite(new ChildNoted("a")),
      new FakeChildPositions(new Dictionary<Guid, CompositeChildPosition>(), new InvalidOperationException("store down")),
      bulk: true, compositeId, logger);

    await Assert.That(envelope.InnerSourceCommitSequences).IsNull();
    var logged = logger.Entries.Single(e => e.Error?.Message == "store down");
    await Assert.That(logged.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(logged.Message).Contains(compositeId.ToString());
  }
}
