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
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The event the stream model component tests hold: it carries a mark so each pending event is distinct.</summary>
public sealed record StreamModelHeldMarked : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
  public string Mark { get; init; } = "m";
}

/// <summary>The model the stream model component tests read.</summary>
public sealed record StreamModelHeldModel {
  [StreamId]
  public Guid Id { get; init; }
}

/// <summary>
/// The pending events a stream model passes end with the unit that held them (#2944): work a released unit started, or
/// a unit nested in one that already released its writes, never passes the released events as pending. These tests run
/// that work on another flow of control, so they are Component tests; the single-flow ones stay in
/// <c>StreamModelTests</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PendingStreamEvents.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
public class StreamModelComponentTests {
  private static readonly Guid _stream = TrackedGuid.New().Value;

  [Test]
  public async Task GetAsync_FromWorkAReleasedUnitStarted_PassesNoneOfTheReleasedEventsAsync(CancellationToken cancellationToken) {
    // #2944: the released unit's events were written, so they are no longer pending; the fold reads them from the store
    var deserializer = new FakeDeserializer();
    var fold = new FakeFold();
    var streamModel = new StreamModel<StreamModelHeldModel>(fold, _servicesWith(deserializer));
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unit = DispatchOutboxCollector.BeginCollecting();
    unit.Collector.Add(_event(new StreamModelHeldMarked { StreamId = _stream, Mark = "released" }, deserializer));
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
    var streamModel = new StreamModel<StreamModelHeldModel>(fold, _servicesWith(deserializer));
    var openEvent = new StreamModelHeldMarked { StreamId = _stream, Mark = "open" };
    var openMessage = _event(openEvent, deserializer);
    var nestedOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unit = DispatchOutboxCollector.BeginCollecting();
    unit.Collector.Add(_event(new StreamModelHeldMarked { StreamId = _stream, Mark = "released" }, deserializer));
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

  // These tests are about the fold the read asks for, not the caller's scope (StreamModelScopeTests), so they read under a
  // Global default scope, which needs no scope context.
  private static ServiceProvider _servicesWith(FakeDeserializer deserializer) =>
    new ServiceCollection()
      .AddSingleton<ILifecycleMessageDeserializer>(deserializer)
      .AddSingleton(Microsoft.Extensions.Options.Options.Create(
        new Whizbang.Core.Configuration.WhizbangCoreOptions { DefaultQueryScope = Whizbang.Core.Lenses.QueryScope.Global }))
      .BuildServiceProvider();

  /// <summary>An outbox message carrying <paramref name="payload"/> as the dispatcher builds one for an event.</summary>
  private static OutboxMessage _event(StreamModelHeldMarked payload, FakeDeserializer deserializer) {
    var json = JsonElement.Parse($$"""{"key":"{{TrackedGuid.New().Value}}"}""");
    deserializer.Payloads[json.GetProperty("key").GetString()!] = payload;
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
      StreamId = payload.StreamId,
      IsEvent = true,
    };
  }

  private sealed class FakeFold : IPerspectiveStreamFold<StreamModelHeldModel> {
    public List<IReadOnlyList<PendingStreamEvent>> Pending { get; } = [];
    public IReadOnlyList<Type> EventTypes { get; } = [typeof(StreamModelHeldMarked)];

    public Task<StreamModelHeldModel?> FoldAsync(Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException("the stream model asks with options");

    public Task<StreamFold<StreamModelHeldModel>> FoldAsync(Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, StreamFoldOptions options,
        CancellationToken cancellationToken = default) {
      Pending.Add(pendingEvents);
      return Task.FromResult(new StreamFold<StreamModelHeldModel>(null));
    }
  }

  /// <summary>Deserializes the payloads the test minted, by the key each JSON payload carries.</summary>
  private sealed class FakeDeserializer : ILifecycleMessageDeserializer {
    public Dictionary<string, object> Payloads { get; } = [];

    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) =>
      Payloads[jsonElement.GetProperty("key").GetString()!];

    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => throw new NotSupportedException();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => throw new NotSupportedException();
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => throw new NotSupportedException();
  }
}
