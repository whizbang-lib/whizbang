// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Serialization;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// #2713 on RabbitMQ, against a real broker: two services, each with its own transport and its own subscription to
/// the operating-mode control topic. A fleet request one sends is applied by both, the one already Isolated (its
/// messaging held) included, and each service's fleet view hears the other's report.
/// </summary>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
public sealed class OperatingModeFleetIntegrationTests {
  private readonly List<IConnection> _connections = [];

  [After(Test)]
  public async Task CloseConnectionsAsync() {
    foreach (var connection in _connections) {
      await connection.DisposeAsync();
    }
    _connections.Clear();
  }

  /// <summary>The in-process fleet view, signaling when a given service reports a given request.</summary>
  private sealed class SignalingFleetStore : IOperatingFleetStore {
    private readonly InMemoryOperatingFleetStore _inner = new();
    private readonly List<(string Service, Guid RequestId, TaskCompletionSource Signal)> _waits = [];

    public async Task RecordAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
      await _inner.RecordAsync(operatingModeEvent, cancellationToken);
      if (operatingModeEvent is OperatingModeChanged { RequestId: { } requestId } changed) {
        lock (_waits) {
          foreach (var wait in _waits.Where(w => w.Service == changed.Service && w.RequestId == requestId)) {
            wait.Signal.TrySetResult();
          }
        }
      }
    }

    public async Task WhenReportedAsync(string service, Guid requestId) {
      var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      lock (_waits) {
        _waits.Add((service, requestId, signal));
      }
      // A report heard before the wait began counts too.
      var heard = await _inner.ReadRequestAsync(requestId, CancellationToken.None);
      if (heard?.Answers.Any(a => a.Service == service && !a.Rejected) == true) {
        signal.TrySetResult();
      }
      await signal.Task;
    }

    public Task<IReadOnlyList<OperatingFleetInstance>> ReadInstancesAsync(CancellationToken cancellationToken) => _inner.ReadInstancesAsync(cancellationToken);

    public Task<OperatingFleetRequest?> ReadRequestAsync(Guid requestId, CancellationToken cancellationToken) =>
      _inner.ReadRequestAsync(requestId, cancellationToken);
  }

  private sealed class Service : IAsyncDisposable {
    public required SignalingFleetStore Store { get; init; }
    public required ServiceProvider Provider { get; init; }
    public OperatingStateEngine Engine => Provider.GetRequiredService<OperatingStateEngine>();
    public OperatingModeControlTopicWorker Worker => Provider.GetRequiredService<OperatingModeControlTopicWorker>();
    public IOperatingFleetState Fleet => Provider.GetRequiredService<IOperatingFleetState>();

    public async ValueTask DisposeAsync() {
      await Worker.StopAsync(CancellationToken.None);
      await Provider.DisposeAsync();
    }
  }

  private async Task<Service> _startAsync(string name, string mode, string connectionString) {
    var services = new ServiceCollection();
    services.AddLogging();
    var store = new SignalingFleetStore();
    services.AddSingleton<IOperatingFleetStore>(store);
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { [OperatingModeOptions.MODE_KEY] = mode }).Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.NewGuid(), name, "host", 1));
    var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync();
    _connections.Add(connection);
    var transport = new RabbitMQTransport(connection, JsonContextRegistry.CreateCombinedOptions(),
      new RabbitMQChannelPool(connection, maxChannels: 5), new RabbitMQOptions(), logger: null);
    await transport.InitializeAsync();
    services.AddWhizbangTransport(_ => transport);
    var service = new Service { Provider = services.BuildServiceProvider(), Store = store };
    var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    service.Worker.Subscribed += () => subscribed.TrySetResult();
    await service.Worker.StartAsync(CancellationToken.None);
    await subscribed.Task;
    return service;
  }

  private static Task<OperatingStateTransition> _nextTransition(OperatingStateEngine engine) {
    var next = new TaskCompletionSource<OperatingStateTransition>(TaskCreationOptions.RunContinuationsAsynchronously);
    engine.Transitioned += t => next.TrySetResult(t);
    return next.Task;
  }

  [Test]
  [Timeout(120_000)]
  public async Task RequestFleetAsync_TightensEveryService_AndEachEmitsOperatingModeChanged_OnRabbitMqAsync(CancellationToken cancellationToken) {
    await SharedRabbitMqContainer.InitializeOrSkipAsync(cancellationToken);
    var run = Guid.NewGuid().ToString("N")[..8];
    // A fleet request reaches every service bound to the broker-wide control topic: on the shared broker's default virtual
    // host that is every other suite's services too, and the durable queues this test declares would keep collecting every
    // later suite's requests. The test runs on a virtual host of its own, deleted with everything in it when it is done.
    await using var broker = await RabbitMqTestVirtualHost.CreateAsync("opm-" + run, cancellationToken);
    await using var alpha = await _startAsync("opm-alpha-" + run, OperatingModes.NORMAL, broker.ConnectionString);
    // Already Isolated: its messaging is held, and its control topic is still consumed.
    await using var beta = await _startAsync("opm-beta-" + run, OperatingModes.ISOLATED, broker.ConnectionString);
    await Assert.That(beta.Engine.Can(OperatingCapabilities.MESSAGING_CONSUME)).IsFalse();
    var alphaTightened = _nextTransition(alpha.Engine);

    var result = await alpha.Engine.RequestFleetAsync(OperatingModes.ISOLATED, OperatingModeScope.AllServices, "incident", "operator-1", cancellationToken);
    var transition = await alphaTightened;
    // Beta applies it too (its mode stays Isolated) and reports it on the topic, where alpha hears it.
    await alpha.Store.WhenReportedAsync("opm-beta-" + run, result.RequestId);

    await Assert.That(result.Published).IsTrue();
    await Assert.That(transition.To.Mode).IsEqualTo(OperatingModes.ISOLATED);
    await Assert.That(await alpha.Fleet.StragglersAsync(result.RequestId, cancellationToken)).IsEmpty();
    var instances = (await alpha.Fleet.GetAsync(cancellationToken)).Instances;
    await Assert.That(instances.Select(i => i.Service)).Contains("opm-beta-" + run);
    await Assert.That(beta.Engine.Current.Impositions.Any(i => i.Source == OperatingStateSource.Fleet)).IsTrue();
  }
}
