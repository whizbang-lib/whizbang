// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Addressing;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Benchmarks;

/// <summary>
/// The per-publish cost of addressed-delivery stamping (#2847): one publish through the registered transport (the
/// operating-mode guard over the stamping decorator over a transport that does nothing), with stamping turned off and
/// with a settled directory that names three recipients for the published type. The destination carries one metadata
/// entry, as the outbox's does (its stream id), so the stamped publish copies it.
/// </summary>
[MemoryDiagnoser]
[MarkdownExporter]
public class AddressedStampingBenchmarks {
  private const string PROBE_TYPE = "Company.Contracts.Orders.Events.OrderPlaced, Company.Contracts.Orders";

  [Params(false, true)]
  public bool Stamping { get; set; }

  private ServiceProvider _provider = null!;
  private ITransport _transport = null!;
  private MessageEnvelope<JsonElement> _envelope = null!;
  private TransportDestination _destination = null!;
  private string _envelopeType = null!;

  [GlobalSetup]
  public void Setup() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:AddressedDelivery:Enabled"] = Stamping ? "true" : "false",
    }).Build());
    services.AddWhizbangTransport(_ => new NothingTransport());
    _provider = services.BuildServiceProvider();
    _transport = _provider.GetRequiredService<ITransport>();
    var handler = _provider.GetServices<IControlTopicMessageHandler>().Single(h => h.MessageType == typeof(ConsumerDirectoryAdvertisement));
    foreach (var service in new[] { "billing", "shipping", "analytics" }) {
      handler.HandleAsync(new ConsumerDirectoryAdvertisement {
        StreamId = ConsumerDirectoryAdvertisement.StreamFor(service),
        ServiceName = service,
        Generation = 1,
        Types = [PROBE_TYPE],
      }, CancellationToken.None).GetAwaiter().GetResult();
    }
    _envelope = new MessageEnvelope<JsonElement> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    _envelopeType = EnvelopeTypeNameHelper.Format(PROBE_TYPE);
    _destination = new TransportDestination("company.contracts.orders.events", "orders.placed",
      new Dictionary<string, JsonElement> { ["StreamId"] = JsonElement.Parse("\"0193d1c0-0000-7000-8000-000000000001\"") });
  }

  [GlobalCleanup]
  public void Cleanup() => _provider.DisposeAsync().AsTask().GetAwaiter().GetResult();

  [Benchmark]
  public Task Publish() => _transport.PublishAsync(_envelope, _destination, _envelopeType);

  private sealed class NothingTransport : ITransport {
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) =>
      Task.FromResult<ISubscription>(null!);

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
      Task.FromResult<IMessageEnvelope>(null!);
  }
}
