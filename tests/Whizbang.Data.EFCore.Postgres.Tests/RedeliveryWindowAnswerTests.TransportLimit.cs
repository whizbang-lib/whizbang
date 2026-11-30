// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2704: the origin answers a redelivery request whose events include one too large for the transport: every other
/// event ships, the oversized one is refused and counted, and with body offload configured it ships as a claim instead.
/// </summary>
public partial class RedeliveryWindowAnswerTests {
  private static readonly JsonSerializerOptions _limitJson = JsonContextRegistry.CreateCombinedOptions();

  [Test]
  public async Task Ordinary_AnEventLargerThanTheTransportLimit_IsRefusedAndCounted_AndTheRestIsAnsweredAsync() {
    var small = _evt(_s1, 1, 1);
    var oversized = _evt(_s2, 1, 2) with { EventData = "{\"pad\":\"" + new string('x', 300 * 1024) + "\"}" };
    var coordinator = new WindowCoordinator { Events = [small, oversized] };
    var transport = new LimitedTransport(256 * 1024);
    var metrics = _metrics(out var meterServices);
    await using var ownedMeters = meterServices;
    using var refused = new MetricProbe(metrics.RedeliveryEventsRefused.Instrument, "reason");
    await using var sp = _limitedProvider(coordinator, transport, metrics, offload: false);

    await _receptor(sp).HandleAsync(_ordinary());

    await Assert.That(transport.EventIds).IsEquivalentTo([small.EventId])
      .Because("the request is answered with everything that fits, not failed whole (#2704)");
    await Assert.That(refused.Total("too_large")).IsEqualTo(1L);
  }

  [Test]
  public async Task Ordinary_WithBodyOffloadConfigured_TheOversizedEventShipsThroughTheHookChainAsync() {
    var oversized = _evt(_s2, 1, 2) with { EventData = "{\"pad\":\"" + new string('x', 300 * 1024) + "\"}" };
    var coordinator = new WindowCoordinator { Events = [oversized] };
    var transport = new LimitedTransport(256 * 1024);
    var metrics = _metrics(out var meterServices);
    await using var ownedMeters = meterServices;
    using var refused = new MetricProbe(metrics.RedeliveryEventsRefused.Instrument, "reason");
    await using var sp = _limitedProvider(coordinator, transport, metrics, offload: true);

    await _receptor(sp).HandleAsync(_ordinary());

    await Assert.That(transport.Claims).IsEqualTo(1).Because("the registered hook chain substituted the claim");
    await Assert.That(refused.Total("too_large")).IsEqualTo(0L);
  }

  [Test]
  public async Task Window_AnEventLargerThanTheTransportLimit_IsRefused_AndTheWindowIsStillAnsweredAsync() {
    var small = _evt(_s1, 1, 1);
    var oversized = _evt(_s2, 1, 2) with { EventData = "{\"pad\":\"" + new string('x', 300 * 1024) + "\"}" };
    var coordinator = new WindowCoordinator { Events = [small, oversized] };
    var transport = new LimitedTransport(256 * 1024);
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<ITransport>(transport);
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(_limitJson));
    services.AddSingleton(new RedeliveryPumpOptions());
    services.AddSingleton(Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped }));
    services.AddSingleton<IServiceInstanceProvider>(new NamedInstance("orders-svc"));
    await using var sp = services.BuildServiceProvider();

    await _receptor(sp).HandleAsync(_window(TrackedGuid.New().Value, window: 1, from: null, max: 100));

    await Assert.That(transport.EventIds).IsEquivalentTo([small.EventId])
      .Because("a window with an event too large for the transport still ships the rest, with no metrics registered");
    await Assert.That(transport.Answers).IsEqualTo(1).Because("the window is answered, so the backfill moves on");
  }

  private static RequestRedeliveryCommand _ordinary() => new() {
    EventTypes = ["Contracts.ProbeHappened"],
    RequesterService = "damaged-svc",
    Topic = "inbox.whizbang.service.damaged-svc",
    OperatorRequested = true,
  };

  private static ServiceProvider _limitedProvider(WindowCoordinator coordinator, LimitedTransport transport,
      StreamIntegrityMetrics metrics, bool offload) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<ITransport>(transport);
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(_limitJson));
    services.AddSingleton(_limitJson);
    services.AddSingleton(new RedeliveryPumpOptions());
    services.AddSingleton(Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped }));
    services.AddSingleton<IServiceInstanceProvider>(new NamedInstance("orders-svc"));
    services.AddSingleton(metrics);
    if (offload) {
      services.AddSingleton(new PostSerializeHookChain([new ClaimEverythingOversized()]));
      services.Configure<MessageBodyOffloadOptions>(o => o.ProviderName = "memory");
    }
    return services.BuildServiceProvider();
  }

  /// <summary>Stands in for the body-offload hook: bytes over the transport's limit become a small claim.</summary>
  private sealed class ClaimEverythingOversized : IPostSerializeHook {
    public int Order => 1000;

    public Task<PostSerializeResult> RunAsync(PostSerializeContext context, CancellationToken cancellationToken) =>
      Task.FromResult(context.TransportMaxMessageSizeBytes is long max && context.SerializedBytes.Length > max
        ? new PostSerializeResult { NewSerializedBytes = "{\"claim\":true}"u8.ToArray() }
        : new PostSerializeResult());
  }

  /// <summary>A transport with a message size limit that fails a larger message as a broker does.</summary>
  private sealed class LimitedTransport(long limit) : ITransport {
    public List<Guid> EventIds { get; } = [];
    public int Claims { get; private set; }
    public int Answers { get; private set; }
    public long? MaxMessageSizeBytes => limit;
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      var bytes = preSerializedBytes ?? JsonSerializer.SerializeToUtf8Bytes(envelope, _limitJson.GetTypeInfo(envelope.GetType()));
      if (bytes.Length > limit) {
        throw new InvalidOperationException($"MessageSizeExceeded: {bytes.Length} > {limit}");
      }
      using var document = JsonDocument.Parse(bytes);
      if (document.RootElement.TryGetProperty("claim", out _)) {
        Claims++;
      } else if (envelopeType?.Contains(nameof(BackfillWindowAnswer), StringComparison.Ordinal) == true) {
        Answers++;
      } else if (envelope is MessageEnvelope<JsonElement> json
          && json.Payload.ValueKind == JsonValueKind.Object
          && json.Payload.Deserialize<RedeliveryComposite>(_limitJson) is { InnerEventIds.Count: > 0 } composite) {
        EventIds.AddRange(composite.InnerEventIds);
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
}
