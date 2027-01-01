// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pgvector;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.EFCore.Postgres.Tests.OutboxStageSends.Owned.Commands;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Chaos;

/// <summary>
/// #2988, end to end: a service started as a consumer starts it, whose own PostgreSQL server is stopped under it while
/// messages arrive, and started again. Receiving stops and the messages stay with the broker, the instance disconnects and
/// refuses new work with the reason, and once the server is back it returns by itself and every message is stored and applied.
/// </summary>
/// <remarks>
/// The server is a container of this test's own. Each step waits for the transition it is about; nothing waits on time, and
/// the instance is never told that the server went or came back.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/OperatingMode/DatastoreConnectionMonitor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/OperatingMode/DatastoreGatedSubscription.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OperatingMode/PostgresDatastoreProbe.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected</docs>
[Category("Integration")]
[Category("Chaos")]
[Category("Shard4")]
public class DatastoreOutageEndToEndTests {
  private const string TOPIC = "inbox";

  private static DedicatedPostgresServer? _server;

  /// <summary>Starts the server and applies the schema, so the test's own bound covers only the outage.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the server holds the schema.</returns>
  [Before(Class)]
  public static async Task ProvisionAsync(CancellationToken cancellationToken) {
    _server = await DedicatedPostgresServer.StartAsync(cancellationToken);
    var builder = new NpgsqlDataSourceBuilder(_server.ConnectionString);
    builder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    builder.EnableDynamicJson();
    builder.UseVector();
    await using var source = builder.Build();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var init = new WorkCoordinationDbContext(new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(source, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    await init.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);
  }

  /// <summary>Removes the server.</summary>
  /// <returns>A task that completes when the container is gone.</returns>
  [After(Class)]
  public static async Task RemoveAsync() {
    if (_server is not null) {
      await _server.DisposeAsync();
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task ADatabaseThatGoesAwayAndComesBack_CostsNoMessage_AndNoRestartAsync(CancellationToken cancellationToken) {
    var server = _server!;
    await using var broker = new Broker();
    using var host = _buildHost(server.ConnectionString, broker);
    var state = host.Services.GetRequiredService<IOperatingState>();
    var modes = new ConcurrentQueue<string>();
    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    state.Changed += snapshot => {
      modes.Enqueue(snapshot.Mode);
      if (snapshot.Mode == OperatingModes.DISCONNECTED) {
        disconnected.TrySetResult();
      } else if (disconnected.Task.IsCompleted) {
        returned.TrySetResult();
      }
    };
    await host.StartAsync(cancellationToken);
    await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
    var applied = new Applied(host);
    var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

    // Before: a message arrives and is applied.
    var before = broker.Send();
    await applied.WaitAsync([before], cancellationToken);

    // The server goes while messages are arriving, and more arrive while it is gone.
    var during = Enumerable.Range(0, 5).Select(_ => broker.Send()).ToList();
    await server.StopAsync(cancellationToken);
    during.AddRange(Enumerable.Range(0, 5).Select(_ => broker.Send()));
    await broker.Paused.WaitAsync(cancellationToken);
    await disconnected.Task.WaitAsync(cancellationToken);

    var refused = await Assert.That(async () =>
      await host.Services.GetRequiredService<IDispatcher>().SendAsync(new OutboxStageOwnedCommand(Guid.CreateVersion7())))
      .Throws<CapabilityDeniedException>();
    await Assert.That(refused!.Message).Contains("WHIZ714").Because("whoever is refused learns that the datastore is unreachable");
    await Assert.That(state.Can(OperatingCapabilities.MESSAGING_CONSUME)).IsFalse();
    await Assert.That(broker.Unsettled).IsGreaterThanOrEqualTo(5).Because("what nothing can store stays with the broker");

    // Back, and told of nothing.
    await server.StartAgainAsync(cancellationToken);
    await returned.Task.WaitAsync(cancellationToken);
    await broker.Resumed.WaitAsync(cancellationToken);
    var after = broker.Send();
    List<Guid> all = [before, .. during, after];
    await applied.WaitAsync(all, cancellationToken);
    await broker.AllSettledAsync(cancellationToken);

    await Assert.That(state.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(modes.Count(m => m == OperatingModes.DISCONNECTED)).IsEqualTo(1);
    await Assert.That(stopping.IsCancellationRequested).IsFalse().Because("no worker took the host down with the database");
    await Assert.That(await _storedAsync(server.ConnectionString, all, cancellationToken)).IsEqualTo(all.Count)
      .Because("every message is in the event store once, those delivered more than once included");
    await host.StopAsync(cancellationToken);
  }

  private static async Task<long> _storedAsync(string connectionString, List<Guid> streams, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*) FROM wh_event_store WHERE stream_id = ANY($1)";
    command.Parameters.AddWithValue(streams.ToArray());
    return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  private static IHost _buildHost(string connectionString, Broker broker) {
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = connectionString,
      ["Whizbang:DatastoreConnection:ProbeInterval"] = "00:00:00.200",
      ["Whizbang:DatastoreConnection:RetryInterval"] = "00:00:00.200",
      ["Whizbang:DatastoreConnection:MinProbeSpacing"] = "00:00:00.050",
      ["Whizbang:DatastoreConnection:FaultWindow"] = "00:00:01",
    });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    // As a transport package registers its transport: behind the guard that pauses and resumes it.
    builder.Services.AddWhizbangTransport(_ => broker);
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic(TOPIC);
        r.Outbox.UseSharedTopic(TOPIC);
      })
      .WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres
      .AddTransportConsumer();
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    return builder.Build();
  }

  /// <summary>Which streams both perspectives have applied.</summary>
  private sealed class Applied {
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, HashSet<string>> _by = [];
    private TaskCompletionSource _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Applied(IHost host) =>
      host.Services.GetHostedWorkers().OfType<PerspectiveWorker>().Single().OnPerspectiveEventProcessed += processed => {
        lock (_lock) {
          if (!_by.TryGetValue(processed.StreamId, out var names)) {
            _by[processed.StreamId] = names = [];
          }
          _ = names.Add(processed.PerspectiveName);
          _moved.TrySetResult();
          _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
      };

    public async Task WaitAsync(IReadOnlyList<Guid> streams, CancellationToken cancellationToken) {
      while (true) {
        Task moved;
        lock (_lock) {
          if (streams.All(s => _by.TryGetValue(s, out var names) && names.Count == 2)) {
            return;
          }
          moved = _moved.Task;
        }
        await moved.WaitAsync(cancellationToken);
      }
    }
  }

  /// <summary>
  /// A broker: it keeps every message until its handler completes, delivers it again when the handler fails, and delivers
  /// nothing on a paused subscription.
  /// </summary>
  private sealed class Broker : ITransport, IAsyncDisposable {
    private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();
    private readonly Channel<(Guid Stream, byte[] Body)> _queue = Channel.CreateUnbounded<(Guid, byte[])>();
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();
    private TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _delivering = Task.CompletedTask;
    private int _unsettled;
    private int _disposed;

    public Task Paused => _paused.Task;
    public Task Resumed => _resumed.Task;
    public int Unsettled => Volatile.Read(ref _unsettled);
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Another service's event, on a stream of its own, whose id is returned.</summary>
    public Guid Send() {
      var stream = TrackedGuid.New().Value;
      var envelope = new MessageEnvelope<ConsumerFanoutEvent> {
        MessageId = MessageId.New(),
        Payload = new ConsumerFanoutEvent { StreamId = stream, Title = "outage", ConditionLabels = ["a"] },
        Hops = [new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow, // review-checks:allow a stamp on the message; nothing waits on it or compares it
          Metadata = new Dictionary<string, JsonElement> { ["AggregateId"] = JsonSerializer.SerializeToElement(stream.ToString()) },
          ServiceInstance = new ServiceInstanceInfo { ServiceName = "upstream-svc", InstanceId = TrackedGuid.New().Value, HostName = "host", ProcessId = 1 },
        }],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      };
      lock (_lock) {
        _unsettled++;
      }
      _queue.Writer.TryWrite((stream, JsonSerializer.SerializeToUtf8Bytes(envelope, _json.GetTypeInfo(typeof(MessageEnvelope<ConsumerFanoutEvent>)))));
      return stream;
    }

    public async Task AllSettledAsync(CancellationToken cancellationToken) {
      while (true) {
        Task settled;
        lock (_lock) {
          if (_unsettled == 0) {
            return;
          }
          settled = _settled.Task;
        }
        await settled.WaitAsync(cancellationToken);
      }
    }

    // What this service itself sends is not part of the test.
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      if (destination.Address != TOPIC) {
        return Task.FromResult<ISubscription>(new Subscription());
      }
      var subscription = new Subscription { OnPaused = () => _paused.TrySetResult(), OnResumed = () => _resumed.TrySetResult() };
      _delivering = _deliverAsync(batchHandler, subscription);
      return Task.FromResult<ISubscription>(subscription);
    }

    private async Task _deliverAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> handler, Subscription subscription) {
      var type = EnvelopeTypeNameHelper.Format(
        typeof(ConsumerFanoutEvent).FullName + ", " + typeof(ConsumerFanoutEvent).Assembly.GetName().Name);
      try {
        while (true) {
          await subscription.WhenActiveAsync(_closed.Token);
          var message = await _queue.Reader.ReadAsync(_closed.Token);
          await subscription.WhenActiveAsync(_closed.Token);
          var envelope = (IMessageEnvelope)JsonSerializer.Deserialize(message.Body, _json.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
          try {
            await handler([new TransportMessage(envelope, type)], _closed.Token);
          } catch (Exception) when (!_closed.IsCancellationRequested) {
            // Not settled: it is delivered again.
            _queue.Writer.TryWrite(message);
            continue;
          }
          lock (_lock) {
            _unsettled--;
            _settled.TrySetResult();
            _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
          }
        }
      } catch (OperationCanceledException) when (_closed.IsCancellationRequested) {
        // the broker is closed
      }
    }

    // The host disposes the transport it was given, and so does the test, whichever comes first.
    public async ValueTask DisposeAsync() {
      if (Interlocked.Exchange(ref _disposed, 1) == 0) {
        await _closed.CancelAsync();
        await _delivering;
        _closed.Dispose();
      }
    }
  }

  private sealed class Subscription : ISubscription {
    private volatile TaskCompletionSource _active = _completed();

    public Action OnPaused { get; init; } = static () => { };
    public Action OnResumed { get; init; } = static () => { };
    public bool IsActive => _active.Task.IsCompleted;
#pragma warning disable CS0067 // never raised: this broker stays up
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067

    public Task WhenActiveAsync(CancellationToken cancellationToken) => _active.Task.WaitAsync(cancellationToken);

    public Task PauseAsync() {
      if (IsActive) {
        _active = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OnPaused();
      }
      return Task.CompletedTask;
    }

    public Task ResumeAsync() {
      if (!IsActive) {
        _active.SetResult();
        OnResumed();
      }
      return Task.CompletedTask;
    }

    public void Dispose() => _ = PauseAsync();

    private static TaskCompletionSource _completed() {
      var source = new TaskCompletionSource();
      source.SetResult();
      return source;
    }
  }
}
