// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// #1586: the slim stored form of envelope metadata keeps what readers take from a stored event (message id,
/// message timestamp, correlation, causation, scope, ephemeral TTL) and drops the rest, and it reads back through
/// the source-generated context without a service instance on its hop.
/// </summary>
/// <docs>messaging/message-envelopes#stored-form</docs>
[Category("Observability")]
public class EnvelopeMetadataSlimFormTests {
  // The options stored metadata is written and read with: the generated contexts plus the id converters.
  private static readonly JsonSerializerOptions _stored = JsonContextRegistry.CreateCombinedOptions();
  private static readonly DateTimeOffset _sent = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly MessageId _id = MessageId.From(Guid.Parse("01900000-0000-7000-8000-000000000001"));
  private static readonly MessageId _cause = MessageId.From(Guid.Parse("01900000-0000-7000-8000-000000000002"));
  private static readonly CorrelationId _correlation = CorrelationId.FromExternal(Guid.Parse("01900000-0000-7000-8000-000000000003"));

  private static readonly ServiceInstanceInfo _instance = new() {
    ServiceName = "orders",
    InstanceId = Guid.Parse("01900000-0000-7000-8000-000000000004"),
    HostName = "host-1",
    ProcessId = 42,
  };

  private static EnvelopeMetadata _full() => new() {
    MessageId = _id,
    EphemeralTtlSeconds = 3600,
    SupersedingKey = "model-a",
    SupersedingGroup = "model-state",
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
    ReceptorInvocations = [],
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        ServiceInstance = _instance,
        Timestamp = _sent,
        Topic = "orders",
        StreamId = "order-1",
        CorrelationId = _correlation,
        CausationId = _cause,
        TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        CallerMemberName = "Place",
        CallerFilePath = "/src/Orders.cs",
        CallerLineNumber = 10,
        ExecutionStrategy = "Serial",
        PartitionIndex = 3,
        SequenceNumber = 7,
        Duration = TimeSpan.FromMilliseconds(5),
        Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "tenant-a" }),
      },
      new MessageHop {
        Type = HopType.Causation,
        ServiceInstance = _instance,
        Timestamp = _sent.AddSeconds(1),
        Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "causation-tenant" }),
      },
      new MessageHop {
        Type = HopType.Current,
        ServiceInstance = _instance,
        Timestamp = _sent.AddSeconds(2),
        StreamId = "order-1",
        Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "tenant-a", UserId = "user-b" }),
      },
    ],
  };

  [Test]
  public async Task ToSlim_KeepsWhatReadersTakeFromAStoredEventAsync() {
    var full = _full();
    var slim = full.ToSlim();
    var fullEnvelope = _envelope(full);
    var slimEnvelope = _envelope(slim);

    await Assert.That(slim.MessageId).IsEqualTo(_id);
    await Assert.That(slim.EphemeralTtlSeconds).IsEqualTo(3600);
    await Assert.That(slim.SupersedingKey).IsEqualTo("model-a")
      .Because("the emit chain stamps the superseding key from the stored metadata, so the slim form must keep it");
    await Assert.That(slim.SupersedingGroup).IsEqualTo("model-state")
      .Because("#2124: the group is stamped beside the key, and the SQL slim form keeps every key it does not know");
    await Assert.That(slimEnvelope.GetMessageTimestamp()).IsEqualTo(fullEnvelope.GetMessageTimestamp());
    await Assert.That(slimEnvelope.GetCorrelationId()).IsEqualTo(fullEnvelope.GetCorrelationId());
    await Assert.That(slimEnvelope.GetCausationId()).IsEqualTo(fullEnvelope.GetCausationId());

    var fullScope = EnvelopeContextExtractor.ExtractScope(full.Hops);
    var slimScope = EnvelopeContextExtractor.ExtractScope(slim.Hops);
    await Assert.That(slimScope!.Scope?.TenantId).IsEqualTo(fullScope!.Scope?.TenantId);
    await Assert.That(slimScope.Scope?.UserId).IsEqualTo("user-b")
      .Because("the scope is folded over every Current hop, so a value an earlier hop set and a later one changed reads the same");
    await Assert.That(slimScope.Scope?.TenantId).IsEqualTo("tenant-a")
      .Because("a causation hop's scope is not part of the event's scope, slim or full");
  }

  [Test]
  public async Task ToSlim_KeepsTheVersionThePayloadWasWrittenAs_WithHopsAndWithoutAsync() {
    // #3372: it decides how the payload is read, years after the hops stopped mattering.
    var stamp = new MessageContractStamp { Key = "sales/order", Version = 3 };

    await Assert.That(new EnvelopeMetadata { MessageId = _id, Hops = _full().Hops, Contract = stamp }.ToSlim().Contract).IsEqualTo(stamp);
    var slim = new EnvelopeMetadata { MessageId = _id, Hops = [], Contract = stamp }.ToSlim();
    await Assert.That(slim.Contract).IsEqualTo(stamp);
    await Assert.That(JsonSerializer.Deserialize(JsonSerializer.Serialize(slim, _metadataInfo), _metadataInfo)!.Contract).IsEqualTo(stamp);
    await Assert.That(JsonSerializer.Serialize(_full().ToSlim(), _metadataInfo)).DoesNotContain("\"cv\"").Because("an event that never changed stores nothing new");
  }

  [Test]
  public async Task ToSlim_DropsEverythingElseAsync() {
    var slim = _full().ToSlim();
    var hop = slim.Hops.Single();

    await Assert.That(hop.Type).IsEqualTo(HopType.Current);
    await Assert.That(hop.StreamId).IsEqualTo("order-1");
    await Assert.That(hop.ServiceInstance).IsEqualTo(ServiceInstanceInfo.Unknown);
    await Assert.That(hop.TraceParent).IsEqualTo("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")
      .Because("#1725: the first hop's trace parent is kept, so perspective spans keep joining the event's trace");
    await Assert.That(hop.CallerMemberName).IsNull();
    await Assert.That(hop.Topic).IsEmpty();
    await Assert.That(slim.DispatchContext).IsNull();
    await Assert.That(slim.ReceptorInvocations).IsNull();

    var json = JsonSerializer.Serialize(slim, _metadataInfo);
    await Assert.That(json).DoesNotContain("\"si\"")
      .Because("an unknown service instance is not written, which is most of a hop's bytes");
    await Assert.That(json.Length).IsLessThan(JsonSerializer.Serialize(_full(), _metadataInfo).Length / 2);
  }

  [Test]
  public async Task SlimDocument_RoundTripsThroughTheGeneratedContextAsync() {
    var slim = _full().ToSlim();

    var json = JsonSerializer.Serialize(slim, _metadataInfo);
    var read = JsonSerializer.Deserialize(json, _metadataInfo)!;

    await Assert.That(read.MessageId).IsEqualTo(_id);
    await Assert.That(read.SupersedingGroup).IsEqualTo("model-state");
    await Assert.That(json).Contains("\"sg\":\"model-state\"").Because("the emit chains read the group as 'sg'");
    await Assert.That(read.Hops.Single().ServiceInstance).IsEqualTo(ServiceInstanceInfo.Unknown);
    await Assert.That(read.Hops.Single().CorrelationId).IsEqualTo(_correlation);
    await Assert.That(read.Hops.Single().Timestamp).IsEqualTo(_sent);
    await Assert.That(EnvelopeContextExtractor.ExtractScope(read.Hops)!.Scope?.UserId).IsEqualTo("user-b");
  }

  [Test]
  public async Task ToSlim_NoHopsOrNoScope_KeepsTheMessageIdAloneAsync() {
    var empty = new EnvelopeMetadata { MessageId = _id, Hops = [], SupersedingKey = "k", SupersedingGroup = "g" }.ToSlim();
    var unscoped = new EnvelopeMetadata {
      MessageId = _id,
      Hops = [new MessageHop { ServiceInstance = _instance, Timestamp = _sent }],
    }.ToSlim();

    await Assert.That(empty.Hops).IsEmpty();
    await Assert.That(empty.SupersedingKey).IsEqualTo("k").Because("a hop-less document keeps the superseding key too");
    await Assert.That(empty.SupersedingGroup).IsEqualTo("g");
    await Assert.That(unscoped.Hops.Single().Scope).IsNull();
    await Assert.That(unscoped.Hops.Single().Timestamp).IsEqualTo(_sent);
  }

  private static JsonTypeInfo<EnvelopeMetadata> _metadataInfo =>
    (JsonTypeInfo<EnvelopeMetadata>)_stored.GetTypeInfo(typeof(EnvelopeMetadata));

  private static MessageEnvelope<JsonElement> _envelope(EnvelopeMetadata metadata) => new() {
    MessageId = metadata.MessageId,
    Payload = default,
    Hops = metadata.Hops,
    DispatchContext = metadata.DispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };
}
