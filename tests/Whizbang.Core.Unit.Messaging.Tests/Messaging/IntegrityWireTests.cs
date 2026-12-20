// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3215: every directed integrity control message is measured serialized against the transport's limit and split until
/// each part fits; a part that cannot fit is not sent, is logged, and is counted in the service's
/// <c>oversized_integrity_messages</c> health fact.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityWire.cs</code-under-test>
public class IntegrityWireTests {
  private static readonly IntegrityWireAddress _origin = new("origin-a", "origin-a.requests", null);

  [Test]
  public async Task AMessageThatFits_IsSentWhole_ToTheAddressee_KeyedByItsOwnIdAsync() {
    var transport = new LimitedTransport { MaxMessageSizeBytes = 256 * 1024 };
    var wire = _wire(transport);

    var sent = await wire.PublishAsync(_positionsAsk(10), _origin);

    await Assert.That(sent).IsEqualTo(new IntegrityWireSent(1, 0));
    var (envelope, destination, envelopeType) = transport.Published.Single();
    await Assert.That(envelope.Target).IsEqualTo("origin-a");
    await Assert.That(envelope.Priority).IsEqualTo(Whizbang.Core.Priority.WorkPriority.BACKGROUND);
    await Assert.That(destination.Address).IsEqualTo("origin-a.requests");
    await Assert.That(destination.Metadata!["StreamId"].GetString()).IsEqualTo(envelope.MessageId.Value.ToString())
      .Because("with no session key given, each message is keyed by its own id");
    await Assert.That(ControlMessageTtl.FromMetadata(destination.Metadata)).IsEqualTo(TimeSpan.FromMinutes(60))
      .Because("the wire builds the integrity destination, with its time to live");
    await Assert.That(envelopeType).IsNotNull();
  }

  [Test]
  public async Task ATransportWithNoLimit_IsSentEveryMessageWhole_HoweverLargeAsync() {
    var transport = new LimitedTransport();
    var wire = _wire(transport);

    var sent = await wire.PublishAsync(_positionsAsk(5_000), _origin with { SessionStreamId = Guid.Empty });

    await Assert.That(sent).IsEqualTo(new IntegrityWireSent(1, 0));
    await Assert.That(wire.Limit).IsNull();
    await Assert.That(transport.Published.Single().Destination.Metadata!["StreamId"].GetString()).IsEqualTo(Guid.Empty.ToString());
  }

  [Test]
  public async Task AMessageOverTheLimit_IsSplitIntoPartsThatEachFit_EachWithItsOwnIdAsync() {
    var transport = new LimitedTransport { MaxMessageSizeBytes = 20_000 };
    var wire = _wire(transport, new StreamIntegrityOptions { ControlMessageHeadroomBytes = 1_000 });
    var ask = _positionsAsk(2_000);

    var sent = await wire.PublishAsync(ask, _origin);

    await Assert.That(sent.Parts).IsGreaterThan(1);
    await Assert.That(sent.Oversized).IsEqualTo(0);
    await Assert.That(transport.Published.Max(p => LimitedTransport.WireSize(p.Envelope))).IsLessThanOrEqualTo(19_000)
      .Because("each part fits the limit less the headroom kept for the broker's properties");
    await Assert.That(transport.Published.Select(p => p.Envelope.MessageId).Distinct().Count()).IsEqualTo(sent.Parts);
    List<Guid> asked = [.. transport.Published.SelectMany(p => _payload<RequestOriginPositions>(p.Envelope).EventIds)];
    await Assert.That(asked).IsEquivalentTo(ask.EventIds, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the parts ask about every event once, in order");
  }

  [Test]
  public async Task APartThatCannotFit_IsNotSent_IsLogged_AndCountedInTheHealthFactAsync() {
    var transport = new LimitedTransport { MaxMessageSizeBytes = 20_000 };
    var coordinator = new FactCoordinator();
    var health = new IntegrityWireHealth();
    var logger = new FakeLogger<IntegrityWire>();
    var wire = _wire(transport, health: health, coordinator: coordinator, logger: logger);

    var sent = await wire.PublishAsync(_redelivery(2_000), _origin);

    await Assert.That(sent).IsEqualTo(new IntegrityWireSent(0, 1));
    await Assert.That(transport.Published).IsEmpty()
      .Because("the transport would refuse it; it is never handed over to be retried and dropped");
    await Assert.That(health.Failing).IsEqualTo(1);
    var (origin, fact, value, _) = coordinator.Facts.Single();
    await Assert.That((origin, fact, value)).IsEqualTo((Guid.Empty, IntegrityHealthFacts.OVERSIZED_INTEGRITY_MESSAGES, 1L))
      .Because("a service-wide fact: the number of addressees whose last message of a kind could not be sent");
    var line = logger.Collector.GetSnapshot().Single();
    await Assert.That(line.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(line.Message).Contains("redelivery request").And.Contains("'origin-a'").And.Contains("20000");
  }

  [Test]
  public async Task TheHealthFact_IsRecordedWhenTheCountChanges_AndOnceAtStartAsync() {
    var transport = new LimitedTransport { MaxMessageSizeBytes = 20_000 };
    var coordinator = new FactCoordinator();
    var health = new IntegrityWireHealth();
    var wire = _wire(transport, health: health, coordinator: coordinator);

    await wire.PublishAsync(_redelivery(1), _origin);               // first send: records 0, replacing what a past process left
    await wire.PublishAsync(_redelivery(1), _origin);               // unchanged: nothing recorded
    await wire.PublishAsync(_redelivery(2_000), _origin);           // oversized: 1
    await wire.PublishAsync(_redelivery(2_000), _origin);           // still 1: nothing recorded
    await wire.PublishAsync(_redelivery(2_000), _origin with { Target = null });   // a broadcast: its address is the addressee
    await wire.PublishAsync(_redelivery(1), _origin);               // fits again: back to 1

    await Assert.That(coordinator.Facts.Select(f => f.Value)).IsEquivalentTo([0L, 1L, 2L, 1L],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task WithoutAStore_TheCountIsKept_AndNothingRecordedAsync() {
    var health = new IntegrityWireHealth();
    var wire = _wire(new LimitedTransport { MaxMessageSizeBytes = 20_000 }, health: health);

    await wire.PublishAsync(_redelivery(2_000), _origin);

    await Assert.That(health.Failing).IsEqualTo(1);
  }

  [Test]
  public async Task AFailedRecord_IsLogged_AndRecordedAgainOnTheNextSendAsync() {
    var coordinator = new FactCoordinator { Failure = new InvalidOperationException("store down") };
    var logger = new FakeLogger<IntegrityWire>();
    var wire = _wire(new LimitedTransport { MaxMessageSizeBytes = 20_000 }, health: new IntegrityWireHealth(),
      coordinator: coordinator, logger: logger);

    await wire.PublishAsync(_redelivery(1), _origin);
    coordinator.Failure = null;
    await wire.PublishAsync(_redelivery(1), _origin);

    await Assert.That(logger.Collector.GetSnapshot().Single().Message).Contains("oversized_integrity_messages");
    await Assert.That(coordinator.Facts.Single().Value).IsEqualTo(0L)
      .Because("a count that was not recorded is not taken as recorded");
  }

  [Test]
  public async Task ACanceledRecord_IsRethrown_AndRecordedAgainOnTheNextSendAsync() {
    var coordinator = new FactCoordinator { Failure = new OperationCanceledException() };
    var wire = _wire(new LimitedTransport { MaxMessageSizeBytes = 20_000 }, health: new IntegrityWireHealth(), coordinator: coordinator);

    await Assert.That(async () => await wire.PublishAsync(_redelivery(1), _origin)).Throws<OperationCanceledException>();
    coordinator.Failure = null;
    await wire.PublishAsync(_redelivery(1), _origin);

    await Assert.That(coordinator.Facts.Single().Value).IsEqualTo(0L);
  }

  [Test]
  public async Task AMessageForSeveralDestinations_IsMeasuredOnce_AndEachPartSentToEveryOneAsync() {
    var transport = new LimitedTransport { MaxMessageSizeBytes = 20_000 };
    var wire = _wire(transport, new StreamIntegrityOptions { ControlMessageHeadroomBytes = 0 });
    TransportDestination[] topics = [new("orders.events"), new("billing.events")];

    var sent = await wire.PublishAsync(_positionsAsk(1_000), target: null, topics);

    await Assert.That(sent.Parts).IsGreaterThan(1);
    await Assert.That(transport.Published.Count).IsEqualTo(sent.Parts * 2);
    await Assert.That(transport.Published.Select(p => p.Destination.Address).Distinct()).IsEquivalentTo(["orders.events", "billing.events"]);
    await Assert.That(transport.Published.All(p => p.Envelope.Target is null)).IsTrue();
  }

  [Test]
  public async Task AMessageForSeveralDestinations_ThatCannotFit_NamesTheFirstAsItsAddresseeAsync() {
    var health = new IntegrityWireHealth();
    var logger = new FakeLogger<IntegrityWire>();
    var wire = _wire(new LimitedTransport { MaxMessageSizeBytes = 20_000 }, health: health, logger: logger);

    var sent = await wire.PublishAsync(_redelivery(2_000), target: null, [new TransportDestination("orders.events")]);

    await Assert.That(sent).IsEqualTo(new IntegrityWireSent(0, 1));
    await Assert.That(logger.Collector.GetSnapshot().Single().Message).Contains("'orders.events'");
    await Assert.That(health.Failing).IsEqualTo(1);
  }

  [Test]
  public async Task AMessageForNoDestination_IsRefusedAsync() {
    var wire = _wire(new LimitedTransport());

    await Assert.That(() => wire.PublishAsync(_positionsAsk(1), "origin-a", [])).Throws<ArgumentException>();
    await Assert.That(() => wire.PublishAsync(_positionsAsk(1), "origin-a", (IReadOnlyCollection<TransportDestination>)null!))
      .Throws<ArgumentNullException>();
    await Assert.That(() => wire.PublishAsync<RequestOriginPositions>(null!, "origin-a", [new TransportDestination("t")]))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Fits_MeasuresTheWholeMessage_AndIsTrueWithoutALimitAsync() {
    var limited = _wire(new LimitedTransport { MaxMessageSizeBytes = 20_000 });

    await Assert.That(limited.Fits(_positionsAsk(1), "origin-a")).IsTrue();
    await Assert.That(limited.Fits(_positionsAsk(2_000), "origin-a")).IsFalse();
    await Assert.That(_wire(new LimitedTransport()).Fits(_positionsAsk(2_000), "origin-a")).IsTrue();
    await Assert.That(() => limited.Fits<RequestOriginPositions>(null!, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AMessageTypeWithNoRule_IsRefusedAsync() {
    var wire = _wire(new LimitedTransport());

    await Assert.That(async () => await wire.PublishAsync(new UnruledControlMessage(), _origin))
      .Throws<InvalidOperationException>().WithMessageContaining("IntegrityWireRules");
  }

  [Test]
  public async Task MostThatFit_FindsTheLargestCountThatFits_ByMeasuringAsync() {
    var wire = _wire(new LimitedTransport { MaxMessageSizeBytes = 20_000 }, new StreamIntegrityOptions { ControlMessageHeadroomBytes = 0 });
    var fit = wire.MostThatFit(2_000, _positionsAsk, "origin-a");

    await Assert.That(fit).IsGreaterThan(0).And.IsLessThan(2_000);
    await Assert.That(_size(_positionsAsk(fit))).IsLessThanOrEqualTo(20_000);
    await Assert.That(_size(_positionsAsk(fit + 1))).IsGreaterThan(20_000)
      .Because("one more would not fit: the count is the largest, found by measuring the serialized message");
  }

  [Test]
  public async Task MostThatFit_IsTheMost_WhenItFitsOrThereIsNoLimit_AndZeroWhenNoneFitsAsync() {
    var limited = _wire(new LimitedTransport { MaxMessageSizeBytes = 20_000 });
    var unlimited = _wire(new LimitedTransport());

    await Assert.That(limited.MostThatFit(10, _positionsAsk, "origin-a")).IsEqualTo(10);
    await Assert.That(unlimited.MostThatFit(100_000, _positionsAsk, "origin-a")).IsEqualTo(100_000);
    await Assert.That(limited.MostThatFit(0, _positionsAsk, "origin-a")).IsEqualTo(0);
    await Assert.That(limited.MostThatFit(-3, _positionsAsk, "origin-a")).IsEqualTo(0);
    await Assert.That(limited.MostThatFit(10, n => _redelivery(2_000 + n), "origin-a")).IsEqualTo(0)
      .Because("when even none fits, nothing is claimed for the message");
  }

  [Test]
  public async Task TheLimit_IsTheTransportsLessTheHeadroom_NeverAddingRoomAsync() {
    var transport = new LimitedTransport { MaxMessageSizeBytes = 100_000 };

    await Assert.That(_wire(transport).Limit).IsEqualTo(100_000 - 16_384);
    await Assert.That(_wire(transport, new StreamIntegrityOptions { ControlMessageHeadroomBytes = -5 }).Limit).IsEqualTo(100_000);
  }

  [Test]
  public async Task From_ResolvesTheInstance_Clock_Health_Store_AndLogFromTheScopeAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
    var coordinator = new FactCoordinator();
    var health = new IntegrityWireHealth();
    var services = new ServiceCollection()
      .AddSingleton<TimeProvider>(clock)
      .AddSingleton(health)
      .AddSingleton<IWorkCoordinator>(coordinator)
      .BuildServiceProvider();
    var transport = new LimitedTransport { MaxMessageSizeBytes = 20_000 };
    var wire = IntegrityWire.From(services, transport, _serializer, new StreamIntegrityOptions());

    await wire.PublishAsync(_redelivery(2_000), _origin);
    await wire.PublishAsync(_positionsAsk(1), _origin);

    await Assert.That(coordinator.Facts.Single().At).IsEqualTo(clock.GetUtcNow());
    await Assert.That(transport.Published.Single().Envelope.Hops.Single().Timestamp).IsEqualTo(clock.GetUtcNow());
  }

  [Test]
  public async Task From_StampsTheScopesInstance_AndPrefersTheSendersOwnClockAsync() {
    var registered = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
    var own = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 8, 30, 0, TimeSpan.Zero));
    var instance = new ServiceInstanceProvider(TrackedGuid.New().Value, "origin-b", "host-b", 7);
    var services = new ServiceCollection()
      .AddLogging()
      .AddSingleton<TimeProvider>(registered)
      .AddSingleton<IServiceInstanceProvider>(instance)
      .BuildServiceProvider();
    var transport = new LimitedTransport();

    await IntegrityWire.From(services, transport, _serializer, new StreamIntegrityOptions(), own).PublishAsync(_positionsAsk(1), _origin);

    var hop = transport.Published.Single().Envelope.Hops.Single();
    await Assert.That(hop.ServiceInstance.ServiceName).IsEqualTo("origin-b");
    await Assert.That(hop.ServiceInstance.InstanceId).IsEqualTo(instance.InstanceId);
    await Assert.That(hop.Timestamp).IsEqualTo(own.GetUtcNow());
  }

  [Test]
  public async Task From_AnEmptyContainer_StampsAnUnknownInstanceOnTheSystemClockAsync() {
    var services = new ServiceCollection().BuildServiceProvider();
    var transport = new LimitedTransport();
    var before = TimeProvider.System.GetUtcNow(); // review-checks:allow the test proves an empty container falls back to the system clock

    var sent = await IntegrityWire.From(services, transport, _serializer, new StreamIntegrityOptions())
      .PublishAsync(_positionsAsk(1), _origin);

    var hop = transport.Published.Single().Envelope.Hops.Single();
    await Assert.That(sent.Parts).IsEqualTo(1);
    await Assert.That(hop.ServiceInstance.ServiceName).IsEqualTo(ServiceInstanceInfo.Unknown.ServiceName);
    await Assert.That(hop.ServiceInstance.InstanceId).IsEqualTo(ServiceInstanceInfo.Unknown.InstanceId);
    await Assert.That(hop.Timestamp).IsGreaterThanOrEqualTo(before);
    await Assert.That(hop.Timestamp).IsLessThanOrEqualTo(TimeProvider.System.GetUtcNow()); // review-checks:allow the system clock is the fallback under test
  }

  [Test]
  public async Task Constructor_RequiresTheInstance_Clock_AndLogAsync() {
    var transport = new LimitedTransport();
    var options = new StreamIntegrityOptions();
    var unknown = UnknownServiceInstanceProvider.Instance;
    var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    await Assert.That(() => new IntegrityWire(transport, _serializer, options, null!, _clock, null, null, log))
      .Throws<ArgumentNullException>().WithParameterName("instanceProvider");
    await Assert.That(() => new IntegrityWire(transport, _serializer, options, unknown, null!, null, null, log))
      .Throws<ArgumentNullException>().WithParameterName("clock");
    await Assert.That(() => new IntegrityWire(transport, _serializer, options, unknown, _clock, null, null, null!))
      .Throws<ArgumentNullException>().WithParameterName("logger");
  }

  [Test]
  public async Task ArgumentsAreCheckedAsync() {
    var wire = _wire(new LimitedTransport());

    await Assert.That(() => IntegrityWire.From(null!, new LimitedTransport(), _serializer, new StreamIntegrityOptions()))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await wire.PublishAsync<RequestOriginPositions>(null!, _origin)).Throws<ArgumentNullException>();
    await Assert.That(async () => await wire.PublishAsync(_positionsAsk(1), _origin with { Address = "" })).Throws<ArgumentException>();
    await Assert.That(() => wire.MostThatFit<RequestOriginPositions>(1, null!, null)).Throws<ArgumentNullException>();
  }

  // ── helpers ────────────────────────────────────────────────────────────────

  private static readonly EnvelopeSerializer _serializer = new(JsonContextRegistry.CreateCombinedOptions());
  private static readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

  private static IntegrityWire _wire(LimitedTransport transport, StreamIntegrityOptions? options = null,
      IntegrityWireHealth? health = null, IWorkCoordinator? coordinator = null, ILogger? logger = null) =>
    new(transport, _serializer, options ?? new StreamIntegrityOptions(), UnknownServiceInstanceProvider.Instance, _clock,
      health, coordinator, logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

  private static RequestOriginPositions _positionsAsk(int events) => new() {
    RequesterService = "consumer-a",
    Topic = "consumer-a.inbox",
    EventIds = [.. Enumerable.Range(0, events).Select(_ => TrackedGuid.New().Value)],
  };

  private static RequestRedeliveryCommand _redelivery(int events) => new() {
    RequesterService = "consumer-a",
    Topic = "consumer-a.inbox",
    EventIds = [.. Enumerable.Range(0, events).Select(_ => TrackedGuid.New().Value)],
  };

  // The message as the wire builds it, serialized as the transport receives it.
  private static long _size<T>(T payload) where T : class, IControlPlaneMessage {
    var envelope = new MessageEnvelope<T> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = payload,
      Hops = [ControlPlaneHop.Create(typeof(T), null, DateTimeOffset.UnixEpoch)],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
      Target = "origin-a",
      Priority = Whizbang.Core.Priority.WorkPriority.BACKGROUND,
    };
    return LimitedTransport.WireSize(_serializer.SerializeEnvelope(envelope).JsonEnvelope);
  }

  private static T _payload<T>(IMessageEnvelope envelope) =>
    (T)JsonSerializer.Deserialize(((MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(),
      JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(T)))!;

  /// <summary>A control-plane message the integrity loop does not send.</summary>
  private sealed record UnruledControlMessage : IControlPlaneMessage;

  /// <summary>A transport that records what it is handed and refuses a message over its limit, as a broker does.</summary>
  private sealed class LimitedTransport : ITransport {
    public List<(IMessageEnvelope Envelope, TransportDestination Destination, string? EnvelopeType)> Published { get; } = [];
    public long? MaxMessageSizeBytes { get; init; }
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      if (MaxMessageSizeBytes is long max && WireSize(envelope) > max) {
        return Task.FromException(new InvalidOperationException("MessageSizeExceeded"));
      }
      Published.Add((envelope, destination, envelopeType));
      return Task.CompletedTask;
    }
    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();

    public static long WireSize(IMessageEnvelope envelope) =>
      JsonSerializer.SerializeToUtf8Bytes(envelope, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(envelope.GetType())).Length;
  }

  /// <summary>Records the health facts written; a set failure makes each write throw it.</summary>
  private sealed class FactCoordinator : IWorkCoordinator {
    public List<(Guid Origin, string Fact, long Value, DateTimeOffset At)> Facts { get; } = [];
    public Exception? Failure { get; set; }

    public Task IntegrityRecordHealthFactAsync(Guid originServiceId, string fact, long value, DateTimeOffset at,
        CancellationToken cancellationToken = default) {
      if (Failure is { } failure) {
        return Task.FromException(failure);
      }
      Facts.Add((originServiceId, fact, value, at));
      return Task.CompletedTask;
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      throw new NotImplementedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) =>
      throw new NotImplementedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) =>
      throw new NotImplementedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) =>
      throw new NotImplementedException();
  }
}
