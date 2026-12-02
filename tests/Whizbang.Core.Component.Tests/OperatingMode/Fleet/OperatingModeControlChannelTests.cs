// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode.Fleet;

/// <summary>
/// #2713: the control topic's sender publishes a fleet request at once and every event in the order it was emitted, each
/// as a JSON envelope naming its own type.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeControlChannelTests {
  private sealed class CapturingTransport : ITransport {
    public List<(IMessageEnvelope Envelope, TransportDestination Destination, string? EnvelopeType)> Published { get; } = [];
    public Func<IMessageEnvelope, Exception?> Fail { get; set; } = _ => null;
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      if (Fail(envelope) is { } failure) {
        return Task.FromException(failure);
      }
      lock (Published) {
        Published.Add((envelope, destination, envelopeType));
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

  private static OperatingModeControlTopicChannel _channel(CapturingTransport transport) =>
    new(transport, new EnvelopeSerializer(), () => new OperatingModeIdentity("billing", Engines.InstanceOf("billing")),
      new ServiceInstanceProvider(Engines.InstanceOf("billing"), "billing", "host", 1),
      new FakeTimeProvider(DateTimeOffset.UnixEpoch), NullLogger<OperatingModeControlTopicChannel>.Instance);

  private static readonly Guid _id = Guid.Parse("22222222-2222-4222-8222-222222222222");
  private static readonly DateTimeOffset _at = DateTimeOffset.UnixEpoch;
  private static readonly Guid _stream = OperatingModeEventStreams.For("billing");

  private static IOperatingModeEvent[] _everyEvent() => [
    new OperatingModeChangeRequested {
      StreamId = _stream, Service = "billing", Instance = _id, OccurredAt = _at, RequestId = _id, TargetMode = ISOLATED,
      Actor = "operator-1", Reason = "incident", FleetSequence = 3, Services = ["billing"],
    },
    new OperatingModeChanged {
      StreamId = _stream, Service = "billing", Instance = _id, OccurredAt = _at, From = NORMAL, To = ISOLATED,
      Source = OperatingStateSource.Fleet, Reason = "incident", Actor = "operator-1", RequestId = _id, FleetSequence = 3,
      EffectiveCapabilities = [new EffectiveCapability(OperatingCapabilities.EXTERNAL, CapabilityOutcome.Suppress)],
    },
    new OperatingModeChangeRejected {
      StreamId = _stream, Service = "billing", Instance = _id, OccurredAt = _at, RequestId = _id, FleetSequence = 3,
      Kind = OperatingModeRejectionKind.Stale, Reason = "stale",
    },
    new EnvironmentRestoreDetected {
      StreamId = _stream, Service = "billing", Instance = _id, OccurredAt = _at, RecordedBindingId = _id, Recorded = "there",
      Current = "here", Outcome = EnvironmentFenceVerdict.RestoredCopy,
    },
    new EnvironmentRebound {
      StreamId = _stream, Service = "billing", Instance = _id, OccurredAt = _at, FromBinding = _id, ToBinding = Guid.Empty,
      Actor = "operator-1", Reason = "promoted",
    },
  ];

  [Test]
  public async Task PublishAsync_SendsTheRequestAsAJsonEnvelopeNamingItsTypeAsync() {
    var transport = new CapturingTransport();
    await using var channel = _channel(transport);
    var request = new RequestOperatingModeChange(ISOLATED, OperatingModeScope.Only("orders"), "incident", "operator-1", _id, 7, _at);

    await channel.PublishAsync(request, CancellationToken.None);

    var (envelope, destination, envelopeType) = transport.Published.Single();
    await Assert.That(envelope.Payload).IsTypeOf<JsonElement>();
    await Assert.That(OperatingModeControlTopic.PayloadTypeOf(envelopeType)).IsEqualTo(typeof(RequestOperatingModeChange));
    await Assert.That(destination.Address).IsEqualTo(OperatingModeControlTopic.NAME);
    await Assert.That(OperatingModeControlTopic.IsControlMessage(envelope, envelopeType)).IsTrue();
    var roundTrip = (RequestOperatingModeChange)new EnvelopeSerializer().DeserializeMessage(
      (MessageEnvelope<JsonElement>)envelope, TypeNameFormatter.Format(typeof(RequestOperatingModeChange)));
    await Assert.That(roundTrip.Scope.Services!.Single()).IsEqualTo("orders");
    await Assert.That(roundTrip.FleetSequence).IsEqualTo(7);
    await Assert.That(roundTrip.ExpiresAt).IsEqualTo(_at);
    // The hop names the publishing instance: the channel always holds one (it is required, never null).
    await Assert.That(envelope.Hops.Single().ServiceInstance.ServiceName).IsEqualTo("billing");
    await Assert.That(async () => await channel.PublishAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeControlTopicChannel(transport, new EnvelopeSerializer(),
      () => new OperatingModeIdentity("billing", Guid.Empty), null!, new FakeTimeProvider(DateTimeOffset.UnixEpoch),
      NullLogger<OperatingModeControlTopicChannel>.Instance)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task OnEventAsync_PublishesEveryEventInOrder_AndAFailureDoesNotStopTheNextAsync() {
    var transport = new CapturingTransport();
    var events = _everyEvent();
    // The second event fails to publish; the rest go.
    var publishes = 0;
    transport.Fail = _ => Interlocked.Increment(ref publishes) == 2 ? new InvalidOperationException("broker down") : null;
    var channel = _channel(transport);
    var handled = new List<(IOperatingModeEvent Event, Exception? Failure)>();
    var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    channel.EventHandled += (e, failure) => {
      lock (handled) {
        handled.Add((e, failure));
        if (handled.Count == events.Length + 1) {
          all.TrySetResult();
        }
      }
    };

    foreach (var e in events) {
      await channel.OnEventAsync(e, CancellationToken.None);
    }
    await channel.OnEventAsync(new UnknownOperatingModeEvent(), CancellationToken.None);
    await all.Task;
    await channel.DisposeAsync();

    await Assert.That(handled.Select(h => h.Event)).IsEquivalentTo([.. events, handled[^1].Event], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(handled[1].Failure!.Message).IsEqualTo("broker down");
    await Assert.That(handled[^1].Failure).IsTypeOf<NotSupportedException>();
    await Assert.That(transport.Published.Select(p => OperatingModeControlTopic.PayloadTypeOf(p.EnvelopeType)!)).IsEquivalentTo(
      [typeof(OperatingModeChangeRequested), typeof(OperatingModeChangeRejected), typeof(EnvironmentRestoreDetected), typeof(EnvironmentRebound)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(async () => await channel.OnEventAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    // Completed at disposal: a late event is not queued.
    await channel.OnEventAsync(events[0], CancellationToken.None);
  }

  [Test]
  public async Task DisposeAsync_WithNothingQueued_CompletesAsync() {
    var channel = _channel(new CapturingTransport());
    await channel.DisposeAsync();
    await Assert.That(channel).IsNotNull();
  }
}

/// <summary>An operating-mode event the control topic does not carry.</summary>
internal sealed record UnknownOperatingModeEvent : IOperatingModeEvent {
  [Whizbang.Core.StreamId]
  public Guid StreamId { get; init; }
  public string Service => "billing";
  public Guid Instance => Guid.Empty;
  public DateTimeOffset OccurredAt => DateTimeOffset.UnixEpoch;
}
