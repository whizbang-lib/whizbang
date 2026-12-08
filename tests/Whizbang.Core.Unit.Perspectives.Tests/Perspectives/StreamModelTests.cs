// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Perspectives.RunnerBase;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The stream model a receptor injects (#2640): the fold on read of its perspective, given the events of the stream the
/// open unit of work has emitted and not committed.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PendingStreamEvents.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
public class StreamModelTests {
  private static readonly Guid _stream = TrackedGuid.New().Value;

  [Test]
  public async Task GetAsync_ReturnsTheFoldsModelAsync() {
    var model = new RbModel { Id = _stream, Marks = "folded" };
    var fold = new FakeFold { Result = model };
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(new FakeDeserializer()));

    var read = await streamModel.GetAsync(_stream);

    await Assert.That(read).IsSameReferenceAs(model);
    await Assert.That(fold.StreamIds).IsEquivalentTo([_stream]);
  }

  [Test]
  public async Task GetAsync_WithNoUnitOfWorkOpen_PassesNoPendingEventsAsync() {
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(new FakeDeserializer()));

    _ = await streamModel.GetAsync(_stream);

    await Assert.That(fold.Pending[0]).IsEmpty();
  }

  [Test]
  public async Task GetAsync_PassesTheOpenUnitOfWorksEventsOfThisStream_InTheOrderTheyWereEmittedAsync() {
    var first = new RbMarked { StreamId = _stream, Mark = "1" };
    var second = new RbOther { StreamId = _stream };
    var deserializer = new FakeDeserializer();
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(deserializer));
    var firstMessage = _event(first, deserializer);
    var secondMessage = _event(second, deserializer);

    using (var collecting = DispatchOutboxCollector.BeginCollecting()) {
      collecting.Collector.Add(firstMessage);
      collecting.Collector.Add(secondMessage);
      _ = await streamModel.GetAsync(_stream);
    }

    await Assert.That(fold.Pending[0]).IsEquivalentTo([
      new PendingStreamEvent(firstMessage.MessageId, first),
      new PendingStreamEvent(secondMessage.MessageId, second),
    ]);
  }

  [Test]
  public async Task GetAsync_InANestedUnitOfWork_PassesWhatEveryHoldingUnitHolds_OutermostFirstAsync() {
    // A receptor that publishes and then invokes another locally holds its event in its own unit while the nested one
    // runs in another: both are emitted and not committed, and the nested read must see the outer's event too.
    var outerEvent = new RbMarked { StreamId = _stream, Mark = "outer" };
    var middleEvent = new RbMarked { StreamId = _stream, Mark = "middle" };
    var innerEvent = new RbOther { StreamId = _stream };
    var deserializer = new FakeDeserializer();
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(deserializer));
    var outerMessage = _event(outerEvent, deserializer);
    var middleMessage = _event(middleEvent, deserializer);
    var innerMessage = _event(innerEvent, deserializer);

    using (var outer = DispatchOutboxCollector.BeginCollecting()) {
      outer.Collector.Add(outerMessage);
      using var middle = DispatchOutboxCollector.BeginCollecting();
      middle.Collector.Add(middleMessage);
      using var inner = DispatchOutboxCollector.BeginCollecting();
      inner.Collector.Add(innerMessage);
      _ = await streamModel.GetAsync(_stream);
    }

    await Assert.That(fold.Pending[0]).IsEquivalentTo([
      new PendingStreamEvent(outerMessage.MessageId, outerEvent),
      new PendingStreamEvent(middleMessage.MessageId, middleEvent),
      new PendingStreamEvent(innerMessage.MessageId, innerEvent),
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task GetAsync_FromWorkAReleasedUnitStarted_PassesNoneOfTheReleasedEventsAsync(CancellationToken cancellationToken) {
    // #2944: the released unit's events were written, so they are no longer pending; the fold reads them from the store
    var deserializer = new FakeDeserializer();
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(deserializer));
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unit = DispatchOutboxCollector.BeginCollecting();
    unit.Collector.Add(_event(new RbMarked { StreamId = _stream, Mark = "released" }, deserializer));
    var detached = Task.Run(async () => {
      await released.Task;
      _ = await streamModel.GetAsync(_stream);
    }, CancellationToken.None);
    unit.Dispose();
    released.SetResult();

    await detached.WaitAsync(cancellationToken);

    await Assert.That(fold.Pending[0]).IsEmpty();
  }

  [Test]
  public async Task GetAsync_InAUnitNestedInAReleasedOne_PassesOnlyTheOpenUnitsEventsAsync(CancellationToken cancellationToken) {
    var deserializer = new FakeDeserializer();
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(deserializer));
    var openEvent = new RbMarked { StreamId = _stream, Mark = "open" };
    var openMessage = _event(openEvent, deserializer);
    var nestedOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unit = DispatchOutboxCollector.BeginCollecting();
    unit.Collector.Add(_event(new RbMarked { StreamId = _stream, Mark = "released" }, deserializer));
    var detached = Task.Run(async () => {
      using var nested = DispatchOutboxCollector.BeginCollecting();
      nested.Collector.Add(openMessage);
      nestedOpen.SetResult();
      await released.Task;
      _ = await streamModel.GetAsync(_stream);
    }, CancellationToken.None);
    await nestedOpen.Task.WaitAsync(cancellationToken);
    unit.Dispose();
    released.SetResult();

    await detached.WaitAsync(cancellationToken);

    await Assert.That(fold.Pending[0]).IsEquivalentTo([new PendingStreamEvent(openMessage.MessageId, openEvent)]);
  }

  [Test]
  public async Task GetAsync_InANestedUnitOfWorkThatHoldsNothing_PassesTheOuterUnitsEventsAsync() {
    var outerEvent = new RbMarked { StreamId = _stream, Mark = "outer" };
    var deserializer = new FakeDeserializer();
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(deserializer));
    var outerMessage = _event(outerEvent, deserializer);

    using (var outer = DispatchOutboxCollector.BeginCollecting()) {
      outer.Collector.Add(outerMessage);
      using var inner = DispatchOutboxCollector.BeginCollecting();
      _ = await streamModel.GetAsync(_stream);
    }

    await Assert.That(fold.Pending[0]).IsEquivalentTo([new PendingStreamEvent(outerMessage.MessageId, outerEvent)]);
  }

  [Test]
  public async Task GetAsync_LeavesOutWhatIsNotAnEventOfThisStreamThatThePerspectiveFoldsAsync() {
    var other = TrackedGuid.New().Value;
    var deserializer = new FakeDeserializer();
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(deserializer));

    using (var collecting = DispatchOutboxCollector.BeginCollecting()) {
      collecting.Collector.Add(_event(new RbMarked { StreamId = _stream }, deserializer) with { IsEvent = false });
      collecting.Collector.Add(_event(new RbMarked { StreamId = other }, deserializer) with { StreamId = other });
      collecting.Collector.Add(_event(new RbMarked { StreamId = _stream }, deserializer) with { StreamId = null });
      collecting.Collector.Add(_event(new RbIgnored { StreamId = _stream }, deserializer));
      _ = await streamModel.GetAsync(_stream);
    }

    await Assert.That(fold.Pending[0]).IsEmpty();
    await Assert.That(deserializer.Calls).IsEqualTo(0)
      .Because("only an event of the stream whose type the perspective folds is deserialized");
  }

  [Test]
  public async Task GetAsync_LeavesOutAPayloadThatDoesNotDeserializeToAnEventAsync() {
    var deserializer = new FakeDeserializer { Returns = "not an event" };
    var fold = new FakeFold();
    var streamModel = new StreamModel<RbModel>(fold, _servicesWith(deserializer));

    using (var collecting = DispatchOutboxCollector.BeginCollecting()) {
      collecting.Collector.Add(_event(new RbMarked { StreamId = _stream }, deserializer));
      _ = await streamModel.GetAsync(_stream);
    }

    await Assert.That(fold.Pending[0]).IsEmpty();
    await Assert.That(deserializer.Calls).IsEqualTo(1);
  }

  [Test]
  public async Task GetAsync_DeserializesThePendingEventsWithOneDeserializerAsync() {
    var deserializer = new FakeDeserializer();
    var services = new CountingProvider(_servicesWith(deserializer));
    var streamModel = new StreamModel<RbModel>(new FakeFold(), services);

    using (var collecting = DispatchOutboxCollector.BeginCollecting()) {
      collecting.Collector.Add(_event(new RbMarked { StreamId = _stream }, deserializer));
      collecting.Collector.Add(_event(new RbMarked { StreamId = _stream }, deserializer));
      _ = await streamModel.GetAsync(_stream);
    }

    await Assert.That(services.DeserializerResolves).IsEqualTo(1);
    await Assert.That(deserializer.Calls).IsEqualTo(2);
  }

  [Test]
  public async Task Constructor_RefusesNoFoldOrNoServicesAsync() {
    var services = new ServiceCollection().BuildServiceProvider();

    await Assert.That(() => new StreamModel<RbModel>(null!, services)).Throws<ArgumentNullException>();
    await Assert.That(() => new StreamModel<RbModel>(new FakeFold(), null!)).Throws<ArgumentNullException>();
  }

  // These tests are about the fold the read asks for, not the caller's scope (StreamModelScopeTests), so they read under a
  // Global default scope, which needs no scope context.
  private static ServiceProvider _servicesWith(FakeDeserializer deserializer) =>
    new ServiceCollection()
      .AddSingleton<ILifecycleMessageDeserializer>(deserializer)
      .AddSingleton(Microsoft.Extensions.Options.Options.Create(
        new Whizbang.Core.Configuration.WhizbangCoreOptions { DefaultQueryScope = Whizbang.Core.Lenses.QueryScope.Global }))
      .BuildServiceProvider();

  /// <summary>An outbox message carrying <paramref name="payload"/> as the dispatcher builds one for an event.</summary>
  private static OutboxMessage _event(IEvent payload, FakeDeserializer deserializer) {
    var json = JsonElement.Parse($$"""{"key":"{{TrackedGuid.New().Value}}"}""");
    deserializer.Payloads[json.GetProperty("key").GetString()!] = payload;
    var streamId = payload switch {
      RbMarked marked => marked.StreamId,
      RbOther other => other.StreamId,
      RbIgnored ignored => ignored.StreamId,
      _ => Guid.Empty,
    };
    return new OutboxMessage {
      MessageId = TrackedGuid.New().Value,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.New(),
        Payload = json,
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      },
      Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
      EnvelopeType = "envelope",
      MessageType = TypeNameFormatter.Format(payload.GetType()),
      StreamId = streamId,
      IsEvent = true,
    };
  }

  private sealed class FakeFold : IPerspectiveStreamFold<RbModel> {
    public RbModel? Result { get; init; }
    public List<Guid> StreamIds { get; } = [];
    public List<IReadOnlyList<PendingStreamEvent>> Pending { get; } = [];
    public IReadOnlyList<Type> EventTypes { get; } = [typeof(RbMarked), typeof(RbOther)];

    public Task<RbModel?> FoldAsync(Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException("the stream model asks with options");

    public Task<StreamFold<RbModel>> FoldAsync(Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, StreamFoldOptions options,
        CancellationToken cancellationToken = default) {
      StreamIds.Add(streamId);
      Pending.Add(pendingEvents);
      return Task.FromResult(new StreamFold<RbModel>(Result));
    }
  }

  /// <summary>Deserializes the payloads the test minted, by the key each JSON payload carries.</summary>
  private sealed class FakeDeserializer : ILifecycleMessageDeserializer {
    public Dictionary<string, object> Payloads { get; } = [];
    public object? Returns { get; init; }
    public int Calls { get; private set; }

    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) {
      Calls++;
      return Returns ?? Payloads[jsonElement.GetProperty("key").GetString()!];
    }

    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => throw new NotSupportedException();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => throw new NotSupportedException();
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => throw new NotSupportedException();
  }

  /// <summary>Counts the resolutions of the deserializer.</summary>
  private sealed class CountingProvider(IServiceProvider inner) : IServiceProvider {
    public int DeserializerResolves { get; private set; }

    public object? GetService(Type serviceType) {
      if (serviceType == typeof(ILifecycleMessageDeserializer)) {
        DeserializerResolves++;
      }
      return inner.GetService(serviceType);
    }
  }
}
