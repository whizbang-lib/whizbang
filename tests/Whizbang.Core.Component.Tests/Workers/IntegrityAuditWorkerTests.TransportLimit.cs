// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3215: the audit's ask never exceeds the transport's message size limit. Before it, an ask carried the consumer's
/// whole consumed type set and up to 500 stream start questions with no bound on the whole; on Azure Service Bus (256
/// KiB) a type-rich consumer's ask with questions was refused, the audit cycle failed, and no origin after it was asked.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
public partial class IntegrityAuditWorkerTests {
  private static readonly DateTimeOffset _checkpointAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  /// <summary>Azure Service Bus's standard-tier limit, as its transport reports it.</summary>
  private const long SERVICE_BUS_LIMIT = 256L * 1024;

  /// <summary>
  /// Enough consumed types that the ask alone (about 244 KB serialized) fits under the limit less the default headroom
  /// (240 KiB), while its 500 stream start questions (about 19.5 KB) push it past the limit itself (256 KiB).
  /// </summary>
  private const int TYPE_RICH_CONSUMER_TYPES = 2_765;

  [Test]
  public async Task AType_RichConsumersAsk_CarriesTheQuestionsThatFit_AndLeavesTheRestOpenForTheNextAuditAsync() {
    List<Guid> open = [.. Enumerable.Range(0, RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS).Select(_ => TrackedGuid.New().Value)];
    var coordinator = new AuditCoordinator { OpenStreamStarts = [.. open] };
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", _checkpointAt, "origin-a.requests");
    var transport = new CaptureTransport { MaxMessageSizeBytes = SERVICE_BUS_LIMIT };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, new StreamIntegrityOptions(), tracker,
      consumers: new ManyTypesConsumer(TYPE_RICH_CONSUMER_TYPES));

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var published = transport.Published.Single();
    await Assert.That(CaptureTransport.WireSize(published.Envelope)).IsLessThanOrEqualTo(SERVICE_BUS_LIMIT)
      .Because("the ask is measured serialized against the transport's limit before it is sent");
    var ask = _deserializeRequest(published.Envelope);
    await Assert.That(ask.EventTypes!.Count).IsEqualTo(TYPE_RICH_CONSUMER_TYPES)
      .Because("the pair is audited in full: every consumed type is asked about");
    var claim = coordinator.StreamStartClaims.Single();
    await Assert.That(claim.Limit).IsLessThan(RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS)
      .Because("the audit claims only as many questions as fit beside the types, measured with the real serializer");
    await Assert.That(ask.StreamStartQuestions!.Count).IsEqualTo(claim.Limit).And.IsGreaterThan(0);
    await Assert.That(ask.StreamStartQuestions).IsEquivalentTo(claim.Claimed);
    await Assert.That(coordinator.OpenStreamStarts).IsEquivalentTo(open.Skip(claim.Limit))
      .Because("the questions that did not fit stay unclaimed, so the next audit asks them first");
  }

  [Test]
  public async Task AnAskThatCannotFitEvenWithoutQuestions_IsNotSent_ClaimsNoQuestion_AndIsAHealthFactAsync() {
    var coordinator = new AuditCoordinator { OpenStreamStarts = [TrackedGuid.New().Value] };
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", _checkpointAt, "origin-a.requests");
    var transport = new CaptureTransport { MaxMessageSizeBytes = 64L * 1024 };
    var health = new IntegrityWireHealth();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, new StreamIntegrityOptions(), tracker,
      consumers: new ManyTypesConsumer(TYPE_RICH_CONSUMER_TYPES), wireHealth: health);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published).IsEmpty()
      .Because("the transport would refuse it; it is never handed over, so the audit cycle does not fail on it");
    await Assert.That(coordinator.StreamStartClaims.Single().Limit).IsEqualTo(0)
      .Because("no question is claimed for an ask that cannot be sent, so none waits a week to be asked again");
    await Assert.That(coordinator.OpenStreamStarts.Count).IsEqualTo(1);
    var fact = coordinator.HealthFacts.Single(f => f.Fact == Whizbang.Core.Observability.IntegrityHealthFacts.OVERSIZED_INTEGRITY_MESSAGES);
    await Assert.That((fact.Origin, fact.Value)).IsEqualTo((Guid.Empty, 1L))
      .Because("an ask that cannot fit fails loudly as a health fact, not as an audit cycle that throws");
    await Assert.That(health.Failing).IsEqualTo(1);
  }

  /// <summary>A consumer of many event types, each named in the wire form a real contract assembly gives it.</summary>
  private sealed class ManyTypesConsumer(int count) : IConsumerRegistry {
    private readonly List<ConsumedMessageInfo> _types = [.. Enumerable.Range(0, count)
      .Select(i => new ConsumedMessageInfo($"Contracts.Orders.Fulfillment.Events.OrderLineAllocationChanged{i:D5}, Contracts.Orders", IsEvent: true))];
    public bool HasAnyConsumer(string messageType) => _types.Exists(t => t.TypeName == messageType);
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => _types;
  }
}
