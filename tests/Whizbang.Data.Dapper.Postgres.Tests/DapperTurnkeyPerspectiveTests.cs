// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>Model for the turnkey standard perspective E2E test (#3021).</summary>
public sealed record TurnkeyOrderModel {
  [StreamId]
  public Guid OrderId { get; init; }

  public string Status { get; init; } = "";
  public decimal Total { get; init; }
}

/// <summary>Event creating a turnkey order (#3021).</summary>
public sealed record TurnkeyOrderCreated(
  [property: StreamId] Guid OrderId,
  decimal Total) : IEvent;

/// <summary>Event updating a turnkey order (#3021).</summary>
public sealed record TurnkeyOrderUpdated(
  [property: StreamId] Guid OrderId,
  string Status,
  decimal Total) : IEvent;

/// <summary>Standard single-stream perspective registered turnkey by AddWhizbangPostgres (#3021).</summary>
public sealed class TurnkeyOrderPerspective
    : IPerspectiveFor<TurnkeyOrderModel, TurnkeyOrderCreated, TurnkeyOrderUpdated> {
  public TurnkeyOrderModel Apply(TurnkeyOrderModel currentData, TurnkeyOrderCreated @event) =>
    currentData with { OrderId = @event.OrderId, Status = "Created", Total = @event.Total };

  public TurnkeyOrderModel Apply(TurnkeyOrderModel currentData, TurnkeyOrderUpdated @event) =>
    currentData with { OrderId = @event.OrderId, Status = @event.Status, Total = @event.Total };
}

/// <summary>Nested container verifying '+' CLR perspective names work end-to-end on Dapper (#3021).</summary>
public static class TurnkeyNesting {
  public sealed record NestedOrderModel {
    [StreamId]
    public Guid OrderId { get; init; }

    public string Note { get; init; } = "";
  }

  public sealed record NestedOrderCreated(
    [property: StreamId] Guid OrderId,
    string Note) : IEvent;

  public sealed class NestedOrderPerspective : IPerspectiveFor<NestedOrderModel, NestedOrderCreated> {
    public NestedOrderModel Apply(NestedOrderModel currentData, NestedOrderCreated @event) =>
      currentData with { OrderId = @event.OrderId, Note = @event.Note };
  }
}

/// <summary>
/// Issue #3021 unit/DI verification: <c>AddWhizbangPostgres</c> overloads invoke
/// <see cref="PerspectiveRunnerCallbackRegistry"/> and register <see cref="IPerspectiveStore{TModel}"/>,
/// <see cref="IPerspectiveStoreFactory"/>, <see cref="IPerspectiveRunnerRegistry"/>, and
/// <see cref="IWorkCoordinatorStrategy"/> turnkey with no manual <c>AddPerspectiveRunners</c> call.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPerspectiveStoreFactory.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/PerspectiveRunnerRegistryGenerator.cs</code-under-test>
public class DapperTurnkeyPerspectiveRegistrationTests {
  private const string DUMMY_CS = "Host=localhost;Database=whizbang_di_probe;Username=u;Password=p";
  private static readonly KeyValuePair<string, string>[] _emptyEntries = [];

  [Test]
  public async Task AddWhizbangPostgres_EntriesOverload_RegistersRunnersRegistryAndPerspectiveStoresTurnkeyAsync() {
    var services = _baseServices();
    services.AddWhizbangPostgres(
      DUMMY_CS,
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false,
      _emptyEntries);

    await _assertTurnkeyRegistrationsAsync(services);
  }

  [Test]
  public async Task AddWhizbangPostgres_SchemaSqlOverload_RegistersRunnersRegistryAndPerspectiveStoresTurnkeyAsync() {
    var services = _baseServices();
    services.AddWhizbangPostgres(
      DUMMY_CS,
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false,
      perspectiveSchemaSql: null);

    await _assertTurnkeyRegistrationsAsync(services);
  }

  [Test]
  public async Task AddWhizbangPostgres_ConfigurationOverload_RegistersRunnersRegistryAndPerspectiveStoresTurnkeyAsync() {
    var config = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> {
        ["ConnectionStrings:db"] = DUMMY_CS,
      })
      .Build();
    var services = _baseServices();
    services.AddSingleton<IConfiguration>(config);
    services.AddWhizbangPostgres(
      config,
      "db",
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false,
      _emptyEntries);

    await _assertTurnkeyRegistrationsAsync(services);
  }

  [Test]
  public async Task AddWhizbangPostgres_DoesNotOverrideConsumerRegisteredWorkCoordinatorStrategyAsync() {
    var services = _baseServices();
    var customStrategy = new NoOpWorkCoordinatorStrategy();
    services.AddScoped<IWorkCoordinatorStrategy>(_ => customStrategy);

    services.AddWhizbangPostgres(
      DUMMY_CS,
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false,
      _emptyEntries);

    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var resolved = scope.ServiceProvider.GetRequiredService<IWorkCoordinatorStrategy>();
    await Assert.That(resolved).IsSameReferenceAs(customStrategy);
  }

  [Test]
  public async Task DapperPerspectiveStoreFactory_WithUnregisteredModel_ThrowsInvalidOperationExceptionAsync() {
    var services = _baseServices();
    services.AddWhizbangPostgres(
      DUMMY_CS,
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false,
      _emptyEntries);

    await using var provider = services.BuildServiceProvider();
    var factory = provider.GetRequiredService<IPerspectiveStoreFactory>();
    Assert.Throws<InvalidOperationException>(() => _ = factory.Create<UnregisteredProbeModel>(provider));
    await Task.CompletedTask;
  }

  [Test]
  [Arguments(WorkCoordinatorStrategy.Scoped)]
  [Arguments(WorkCoordinatorStrategy.Interval)]
  [Arguments(WorkCoordinatorStrategy.Batch)]
  public async Task AddWhizbangPostgres_ResolvesConfiguredWorkCoordinatorStrategyAsync(WorkCoordinatorStrategy mode) {
    var services = _baseServices();
    services.Configure<WorkCoordinatorOptions>(o => o.Strategy = mode);
    services.AddWhizbangPostgres(
      DUMMY_CS,
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false,
      _emptyEntries);

    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var strategy = scope.ServiceProvider.GetRequiredService<IWorkCoordinatorStrategy>();
    await Assert.That(strategy).IsNotNull();
  }

  [Test]
  public async Task AddWhizbangPostgres_WithoutPriorAddWhizbang_ResolvesWorkCoordinatorOptionsFromIOptionsAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddOptions<WorkCoordinatorOptions>().Configure(o => o.Strategy = WorkCoordinatorStrategy.Batch);
    services.AddWhizbangPostgres(
      DUMMY_CS,
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false,
      _emptyEntries);

    await using var provider = services.BuildServiceProvider();
    var opts = provider.GetRequiredService<WorkCoordinatorOptions>();
    await Assert.That(opts.Strategy).IsEqualTo(WorkCoordinatorStrategy.Batch);
    await Assert.That(provider.GetRequiredService<PerspectiveWorker>()).IsNotNull();
    await using var scope = provider.CreateAsyncScope();
    await Assert.That(scope.ServiceProvider.GetRequiredService<IWorkCoordinatorStrategy>()).IsNotNull();
    await Assert.That(scope.ServiceProvider.GetRequiredService<IWorkFlusher>()).IsNotNull();
  }

  private static ServiceCollection _baseServices() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbang();
    return services;
  }

  private static async Task _assertTurnkeyRegistrationsAsync(ServiceCollection services) {
    await using var provider = services.BuildServiceProvider();

    var registry = provider.GetService<IPerspectiveRunnerRegistry>();
    await Assert.That(registry).IsNotNull();

    var entries = registry!.GetRegisteredPerspectives();
    await Assert.That(entries.Any(e => e.ClrTypeName == TypeNameFormatter.FormatClrTypeName(typeof(TurnkeyOrderPerspective)))).IsTrue();
    await Assert.That(entries.Any(e => e.ClrTypeName == TypeNameFormatter.FormatClrTypeName(typeof(TurnkeyNesting.NestedOrderPerspective)))).IsTrue();

    await Assert.That(provider.GetService<IPerspectiveStoreFactory>()).IsNotNull();
    await Assert.That(provider.GetService<PerspectiveWorker>()).IsNotNull();

    await using var scope = provider.CreateAsyncScope();
    var store = scope.ServiceProvider.GetService<IPerspectiveStore<TurnkeyOrderModel>>();
    await Assert.That(store).IsNotNull();
    await Assert.That(store).IsTypeOf<DapperPostgresPerspectiveStore<TurnkeyOrderModel>>();

    var nestedStore = scope.ServiceProvider.GetService<IPerspectiveStore<TurnkeyNesting.NestedOrderModel>>();
    await Assert.That(nestedStore).IsNotNull();
    await Assert.That(nestedStore).IsTypeOf<DapperPostgresPerspectiveStore<TurnkeyNesting.NestedOrderModel>>();

    var runnerRegistry = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>();
    var runner = runnerRegistry.GetRunner(TypeNameFormatter.FormatClrTypeName(typeof(TurnkeyOrderPerspective)), scope.ServiceProvider);
    await Assert.That(runner).IsNotNull();
    var nestedRunner = runnerRegistry.GetRunner(TypeNameFormatter.FormatClrTypeName(typeof(TurnkeyNesting.NestedOrderPerspective)), scope.ServiceProvider);
    await Assert.That(nestedRunner).IsNotNull();

    var strategy = scope.ServiceProvider.GetService<IWorkCoordinatorStrategy>();
    await Assert.That(strategy).IsNotNull();
    var flusher = scope.ServiceProvider.GetService<IWorkFlusher>();
    await Assert.That(flusher).IsNotNull();
  }

  private sealed record UnregisteredProbeModel {
    [StreamId]
    public Guid Id { get; init; }
  }

  private sealed class NoOpWorkCoordinatorStrategy : IWorkCoordinatorStrategy, IWorkFlusher {
    public void QueueOutboxMessage(OutboxMessage message) { }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
  }
}

/// <summary>
/// Issue #3021 end-to-end integration test: a host registering only <c>AddWhizbang()</c> and
/// <c>AddWhizbangPostgres(...)</c> initializes associations, commits events, claims perspective work, runs standard
/// and nested <c>IPerspectiveFor</c> perspectives, and materializes perspective store rows.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/PostgresSchemaInitializer.cs</code-under-test>
[Category("Integration")]
public class DapperTurnkeyPerspectiveTests : PostgresTestBase {
  [Test]
  [Timeout(120000)]
  public async Task Host_WithAddWhizbangAndAddWhizbangPostgresOnly_ProcessesStandardAndNestedPerspectivesEndToEndAsync(
      CancellationToken cancellationToken) {
    // Another test fixture in this assembly declares DapperSharedVectorPerspective, whose DDL expects pgvector.
    await using (var setupConn = new NpgsqlConnection(ConnectionString)) {
      await setupConn.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS vector;");
    }

    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var builder = Host.CreateApplicationBuilder();
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.AddWhizbang();
    builder.Services.AddWhizbangPostgres(
      ConnectionString,
      jsonOptions,
      initializeSchema: true,
      perspectiveEntries: global::Whizbang.Generated.PerspectiveSchemas.Entries);

    using var host = builder.Build();
    await host.StartAsync(cancellationToken);

    try {
      var orderStreamId = TrackedGuid.New().Value;
      var nestedStreamId = TrackedGuid.New().Value;

      var orderCreatedId = TrackedGuid.New().Value;
      var orderUpdatedId = TrackedGuid.New().Value;
      var nestedCreatedId = TrackedGuid.New().Value;

      var signaler = host.Services.GetRequiredService<IPerspectiveSyncSignaler>();
      var orderProcessed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
      var nestedProcessed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);

      using var orderSub = signaler.Subscribe(typeof(TurnkeyOrderPerspective), signal => {
        if (signal.StreamId == orderStreamId && signal.LastEventId == orderUpdatedId) {
          orderProcessed.TrySetResult(signal.LastEventId);
        }
      });
      using var nestedSub = signaler.Subscribe(typeof(TurnkeyNesting.NestedOrderPerspective), signal => {
        if (signal.StreamId == nestedStreamId) {
          nestedProcessed.TrySetResult(signal.LastEventId);
        }
      });

      var instanceInfo = host.Services.GetRequiredService<IServiceInstanceProvider>().ToInfo();
      var coordinator = host.Services.GetRequiredService<IWorkCoordinator>();
      await coordinator.StoreOutboxMessagesAsync(
        [
          _makeEventOutboxMessage(orderCreatedId, orderStreamId, new TurnkeyOrderCreated(orderStreamId, 25.50m), jsonOptions, instanceInfo),
          _makeEventOutboxMessage(orderUpdatedId, orderStreamId, new TurnkeyOrderUpdated(orderStreamId, "Paid", 42.00m), jsonOptions, instanceInfo),
          _makeEventOutboxMessage(nestedCreatedId, nestedStreamId, new TurnkeyNesting.NestedOrderCreated(nestedStreamId, "nested-ok"), jsonOptions, instanceInfo),
        ],
        partitionCount: 100,
        cancellationToken);
      // Mark the outbox copies delivered so ClaimWorker sees only perspective_stream work.
      await coordinator.FlushCompletionsAsync(
        new FlushCompletionsRequest(OutboxIds: [orderCreatedId, orderUpdatedId, nestedCreatedId]),
        cancellationToken);

      await Task.WhenAll(
        orderProcessed.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken),
        nestedProcessed.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken));

      await using var readScope = host.Services.CreateAsyncScope();
      var orderStore = readScope.ServiceProvider.GetRequiredService<IPerspectiveStore<TurnkeyOrderModel>>();
      var orderRow = await orderStore.GetByStreamIdAsync(orderStreamId, cancellationToken);
      await Assert.That(orderRow).IsNotNull();
      await Assert.That(orderRow!.OrderId).IsEqualTo(orderStreamId);
      await Assert.That(orderRow.Status).IsEqualTo("Paid");
      await Assert.That(orderRow.Total).IsEqualTo(42.00m);

      var nestedStore = readScope.ServiceProvider.GetRequiredService<IPerspectiveStore<TurnkeyNesting.NestedOrderModel>>();
      var nestedRow = await nestedStore.GetByStreamIdAsync(nestedStreamId, cancellationToken);
      await Assert.That(nestedRow).IsNotNull();
      await Assert.That(nestedRow!.OrderId).IsEqualTo(nestedStreamId);
      await Assert.That(nestedRow.Note).IsEqualTo("nested-ok");

      // Also confirm wh_message_associations actually holds rows for both perspectives.
      await using var conn = new NpgsqlConnection(ConnectionString);
      var orderAssocCount = await conn.ExecuteScalarAsync<long>(
        "SELECT count(*) FROM wh_message_associations WHERE target_name = @target AND association_type = 'perspective'",
        new { target = TypeNameFormatter.FormatClrTypeName(typeof(TurnkeyOrderPerspective)) });
      await Assert.That(orderAssocCount).IsEqualTo(2L);
    } finally {
      using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
      await host.StopAsync(stopCts.Token);
    }
  }

  private static OutboxMessage _makeEventOutboxMessage<TEvent>(
      Guid messageId,
      Guid streamId,
      TEvent payload,
      JsonSerializerOptions jsonOptions,
      ServiceInstanceInfo instanceInfo) {
    var payloadElement = JsonSerializer.SerializeToElement(payload, jsonOptions);
    var scope = new PerspectiveScope { TenantId = "*", UserId = "system" };
    List<MessageHop> hops = [
      new MessageHop {
        ServiceInstance = instanceInfo,
        Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "*", UserId = "system" }),
      },
    ];
    return new OutboxMessage {
      MessageId = messageId,
      Destination = null,
      Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), payloadElement, hops),
      EnvelopeType = TypeNameFormatter.Format(typeof(MessageEnvelope<TEvent>)),
      MessageType = TypeNameFormatter.Format(typeof(TEvent)),
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = hops },
      Scope = scope,
      StreamId = streamId,
      IsEvent = true,
    };
  }
}
