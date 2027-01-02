// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// One service of an integrity test over a real Postgres store, with the real integrity receptors of BOTH roles: the
/// origin's (manifest requests, redelivery requests, position requests) and the consumer's (manifests, position answers,
/// window answers, redelivery bundles). A service in a mesh is an origin to the services downstream of it and a consumer
/// of the services upstream of it at once, so every node carries both. What it publishes is captured on its own
/// <see cref="Transport"/> and routed by the harness that owns it; nothing here waits on a clock.
/// </summary>
/// <remarks>
/// <see cref="TwoServiceHarness"/> builds its two services from the same pieces (<see cref="BuildProvider"/> and the
/// store helpers below); <see cref="ThreeServiceHarness"/> builds three nodes.
/// </remarks>
internal sealed class IntegrityServiceNode : IAsyncDisposable {
  private readonly JsonSerializerOptions _json;
  private readonly string? _ownedDatabase;
  private readonly NpgsqlDataSource? _ownedDataSource;
  private ServiceProvider _provider = null!;

  private IntegrityServiceNode(string name, TwoServiceStore store, JsonSerializerOptions json, string? ownedDatabase,
      NpgsqlDataSource? ownedDataSource) {
    Name = name;
    Store = store;
    _json = json;
    _ownedDatabase = ownedDatabase;
    _ownedDataSource = ownedDataSource;
  }

  /// <summary>The service's name, as its instance reports it and as a directed message targets it.</summary>
  public string Name { get; }

  /// <summary>The topic its consumer side receives on: live events, manifests, answers and redelivery bundles.</summary>
  public string InboxTopic => Name + ".inbox";

  /// <summary>The topic its origin side receives requests on (what a consumer's checkpoint records for it).</summary>
  public string RequestTopic => Name + ".requests";

  /// <summary>Its store.</summary>
  public TwoServiceStore Store { get; }

  /// <summary>Its own service id (<c>wh_service_config</c>), which every other store records as the origin of what it wrote.</summary>
  public Guid Id { get; private set; }

  /// <summary>What it published, in order.</summary>
  public IntegrityWireTransport Transport { get; } = new();

  /// <summary>The events it raised (divergence reports among them).</summary>
  public IntegrityWireDispatcher Dispatcher { get; } = new();

  /// <summary>The origins it consumes from, as their checkpoints announced them.</summary>
  public IntegrityGapTracker Tracker { get; } = new();

  /// <summary>How many of <see cref="Transport"/>'s messages the owning harness has routed.</summary>
  public int Routed { get; set; }

  /// <summary>Its services.</summary>
  public ServiceProvider Provider => _provider;

  /// <summary>The redelivered events this node stored, in order.</summary>
  public List<Guid> Restored { get; } = [];

  /// <summary>The events the redelivery bundles it received carried, in order.</summary>
  public List<Guid> Redelivered { get; } = [];

  /// <summary>#2977: the buckets and types the redelivery bundles made this node give up on, counted as each was applied.</summary>
  public int GivenUpFromBundles { get; private set; }

  public IntegrityManifestRequestReceptor ManifestRequests { get; private set; } = null!;
  public RedeliveryRequestReceptor RedeliveryRequests { get; private set; } = null!;
  public RequestOriginPositionsReceptor PositionRequests { get; private set; } = null!;
  public IntegrityManifestReceptor Manifests { get; private set; } = null!;
  public OriginPositionsAnswerReceptor PositionAnswers { get; private set; } = null!;
  public BackfillWindowAnswerReceptor WindowAnswers { get; private set; } = null!;

  /// <summary>The node's pair guard (#2362).</summary>
  public IntegrityPairGuard Guard => _provider.GetRequiredService<IntegrityPairGuard>();

  /// <summary>
  /// A node over a database of its own, copied from the run's migrated template and dropped when the node is disposed.
  /// </summary>
  public static async Task<IntegrityServiceNode> CreateOwnedAsync(string name, IntegrityNodeOptions options) {
    var database = (await EFCoreSchemaTemplate.CreateDatabaseAsync(new string([.. name.Where(char.IsAsciiLetterOrDigit)]))).Name;
    var cs = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = database,
      Timezone = "UTC",
      IncludeErrorDetail = true,
    }.ConnectionString;
    var (dataSource, contextOptions) = EFCoreTestBase.CreateContextOptions(cs);
    var node = new IntegrityServiceNode(name, new TwoServiceStore(name, cs, contextOptions), options.Json, database, dataSource);
    await node._startAsync(options);
    return node;
  }

  /// <summary>A node over a store the caller owns (a test's own database).</summary>
  public static async Task<IntegrityServiceNode> CreateOverAsync(string name, TwoServiceStore store, IntegrityNodeOptions options) {
    var node = new IntegrityServiceNode(name, store, options.Json, ownedDatabase: null, ownedDataSource: null);
    await node._startAsync(options);
    return node;
  }

  private async Task _startAsync(IntegrityNodeOptions options) {
    Id = await LocalServiceIdAsync(Store, _json);
    _provider = BuildProvider(new IntegrityProviderSpec(Store, Transport, Dispatcher, Name, options.Integrity, Tracker, InboxTopic, _json,
      options.Markers) {
      ConsumedEventTypes = options.ConsumedEventTypes,
      Rules = options.Rules,
      Pump = options.Pump,
      Maintenance = options.ArchiveObjects is not null,
      ArchiveObjects = options.ArchiveObjects?.Invoke(Name),
    });
    _bindReceptors();
  }

  private void _bindReceptors() {
    var scopes = _provider.GetRequiredService<IServiceScopeFactory>();
    ManifestRequests = new IntegrityManifestRequestReceptor(scopes, NullLogger<IntegrityManifestRequestReceptor>.Instance);
    RedeliveryRequests = new RedeliveryRequestReceptor(scopes, NullLogger<RedeliveryRequestReceptor>.Instance);
    PositionRequests = new RequestOriginPositionsReceptor(scopes, NullLogger<RequestOriginPositionsReceptor>.Instance);
    Manifests = new IntegrityManifestReceptor(scopes, NullLogger<IntegrityManifestReceptor>.Instance);
    PositionAnswers = new OriginPositionsAnswerReceptor(scopes, NullLogger<OriginPositionsAnswerReceptor>.Instance);
    WindowAnswers = new BackfillWindowAnswerReceptor(scopes, NullLogger<BackfillWindowAnswerReceptor>.Instance);
  }

  /// <summary>
  /// The node learns of <paramref name="origin"/> as its checkpoints announce it: its id, its name and the topic it takes
  /// requests on. From then on the node's audit asks it.
  /// </summary>
  public void Consumes(IntegrityServiceNode origin) =>
    Tracker.RecordCheckpoint(origin.Id, origin.Name, DateTimeOffset.UnixEpoch, origin.RequestTopic);

  /// <summary>True when this node receives on <paramref name="address"/>.</summary>
  public bool ReceivesOn(string address) =>
    string.Equals(address, InboxTopic, StringComparison.Ordinal) || string.Equals(address, RequestTopic, StringComparison.Ordinal);

  /// <summary>
  /// One integrity message reaches this node: handed to the receptor its type names, as the node's transport consumer
  /// would. A message type no receptor here takes is an error of the harness, never silently dropped.
  /// </summary>
  public async Task ReceiveAsync(IMessageEnvelope envelope, string? envelopeType, DateTimeOffset now) {
    if (_is(envelopeType, nameof(RedeliveryComposite))) {
      await ApplyBundleAsync(envelope, now);
    } else if (_is(envelopeType, nameof(OriginPositionsAnswer))) {
      await PositionAnswers.HandleAsync(Payload<OriginPositionsAnswer>(envelope));
    } else if (_is(envelopeType, nameof(BackfillWindowAnswer))) {
      await WindowAnswers.HandleAsync(Payload<BackfillWindowAnswer>(envelope));
    } else if (_is(envelopeType, nameof(RequestIntegrityManifest))) {
      await ManifestRequests.HandleAsync(Payload<RequestIntegrityManifest>(envelope));
    } else if (_is(envelopeType, nameof(RequestRedeliveryCommand))) {
      await RedeliveryRequests.HandleAsync(Payload<RequestRedeliveryCommand>(envelope));
    } else if (_is(envelopeType, nameof(RequestOriginPositions))) {
      await PositionRequests.HandleAsync(Payload<RequestOriginPositions>(envelope));
    } else if (_is(envelopeType, nameof(IntegrityManifest))) {
      await Manifests.HandleAsync(Payload<IntegrityManifest>(envelope));
    } else {
      throw new InvalidOperationException($"{Name} has no receptor for {envelopeType}");
    }
  }

  // Requests are matched before the answers whose names they contain (RequestIntegrityManifest holds IntegrityManifest).
  private static bool _is(string? envelopeType, string name) => envelopeType?.Contains(name, StringComparison.Ordinal) == true;

  /// <summary>A redelivery bundle reaches this node: expanded by the real composite fan-out, stored by the inbox.</summary>
  public async Task ApplyBundleAsync(IMessageEnvelope envelope, DateTimeOffset now) {
    var bundle = Payload<RedeliveryComposite>(envelope);
    Redelivered.AddRange(bundle.InnerEventIds);
    using var scope = _provider.CreateScope();
    var result = CompositeInboxFanout.TryExpand(bundle, envelope, scope.ServiceProvider);
    if (result.Outcome != CompositeInboxFanout.FanoutOutcome.Expanded) {
      throw new InvalidOperationException($"the redelivery bundle did not expand at {Name}: {result.Outcome} {result.Detail}");
    }
    // As the inbox worker does once the children are committed: the bundle's answer is recorded and the redelivery
    // reconciled.
    var children = result.Children.Where(c => c.SourceServiceId == bundle.OriginServiceId).ToList();
    Restored.AddRange(await StoreReceivedAsync([.. result.Children], now, async () =>
      GivenUpFromBundles += (await RedeliveryReconciler.ReconcileAsync(bundle, children, scope.ServiceProvider,
        NullLogger.Instance, now, RedeliveryReconciler.OriginServiceNameOf(envelope))).MarkedUnhealable));
  }

  /// <summary>
  /// Stores rows in this node's inbox and runs the claim's emit chain over them, as the work batch does; settled inbox rows
  /// leave, so a later redelivery of the same id is judged by the event store, as in production. Returns the ids that
  /// reached the event store.
  /// </summary>
  public async Task<List<Guid>> StoreReceivedAsync(InboxMessage[] rows, DateTimeOffset now, Func<Task>? afterInbox = null) {
    if (rows.Length == 0) {
      return [];
    }
    await using (var ctx = new WorkCoordinationDbContext(Store.Options)) {
      await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json).StoreInboxMessagesAsync(rows, partitionCount: 100);
    }
    if (afterInbox is not null) {
      await afterInbox();
    }
    await using var conn = await OpenAsync(Store);
    Guid[] ids = [.. rows.Select(r => r.MessageId)];
    var before = await IdsPresentAsync(conn, ids);
    var instanceId = (Guid)TrackedGuid.New();
    await ExecuteAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      ("inst", instanceId), ("ids", ids));
    await ExecuteAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', @now, 4)",
      ("inst", instanceId), ("now", now));
    await ExecuteAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", ("ids", ids));
    await ExecuteAsync(conn, "DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", ("ids", ids));
    await ExecuteAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    var after = await IdsPresentAsync(conn, ids);
    return [.. after.Except(before)];
  }

  /// <summary>A message's payload, read with the node's JSON options.</summary>
  public T Payload<T>(IMessageEnvelope envelope) =>
    (T)JsonSerializer.Deserialize(((MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(), _json.GetTypeInfo(typeof(T)))!;

  /// <summary>The messages of a type this node published, in order.</summary>
  public List<T> PublishedOf<T>() => [.. Transport.Published
    .Where(p => _is(p.EnvelopeType, typeof(T).Name) && !_is(p.EnvelopeType, "Request" + typeof(T).Name))
    .Select(p => Payload<T>(p.Envelope))];

  public async ValueTask DisposeAsync() {
    await _provider.DisposeAsync();
    if (_ownedDataSource is not null) {
      await _ownedDataSource.DisposeAsync();
    }
    if (_ownedDatabase is not null) {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(Store.ConnectionString));
      await PerTestDatabaseFactory.DropAsync(_ownedDatabase);
    }
  }

  // ===== the pieces both harnesses build their services from =====

  /// <summary>A store's own service id (<c>wh_service_config</c>).</summary>
  public static async Task<Guid> LocalServiceIdAsync(TwoServiceStore store, JsonSerializerOptions json) {
    await using var ctx = new WorkCoordinationDbContext(store.Options);
    return await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, json).GetLocalServiceIdAsync();
  }

  /// <summary>
  /// One service's integrity services over its store, as the turnkey registration gives them: its rules and pair guard,
  /// the maintenance cycle's connection, the coordinator, the wire, the durable repair ledger, what it consumes, the
  /// catalog's flags and the origins it has heard from.
  /// </summary>
  public static ServiceProvider BuildProvider(IntegrityProviderSpec spec) {
    var services = new ServiceCollection();
    if (spec.Pump is not null) {
      services.AddSingleton(spec.Pump);
    }
    if (spec.Metrics is not null) {
      services.AddSingleton(spec.Metrics);
    }
    // #2362: each side's rules and its own pair guard, as the turnkey registration gives every service.
    services.AddSingleton(spec.Rules ?? CatalogRuleFingerprintSource.Empty);
    services.AddSingleton(sp => new IntegrityPairGuard(sp.GetRequiredService<IRuleFingerprintSource>(), Options.Create(spec.Options),
      NullLogger<IntegrityPairGuard>.Instance, sp.GetService<TimeProvider>()));
    // #2544: the maintenance-cycle integrity work reaches each side's own database the way the driver registers it.
    var store = spec.Store;
    services.AddSingleton(new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(store.ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public"));
    var json = spec.Json;
    services.AddScoped<IWorkCoordinator>(_ =>
      new EFCoreWorkCoordinator<WorkCoordinationDbContext>(new WorkCoordinationDbContext(store.Options), json));
    services.AddSingleton<ITransport>(spec.Transport);
    services.AddSingleton<IDispatcher>(spec.Dispatcher);
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(json));
    services.AddSingleton<IServiceInstanceProvider>(new IntegrityWireInstance(spec.ServiceName));
    // #3087: the capability the Postgres driver registers, which the hello, the answers and the heartbeat carry: the highest
    // this release knows (#3264).
    services.AddSingleton(new Whizbang.Core.Addressing.IntegrityCapabilityAnnouncement(
      Whizbang.Core.Addressing.IntegrityCapability.MAX));
    services.AddSingleton(Options.Create(spec.Options));
    // The durable, coordinator-backed ledger the turnkey registration uses.
    services.AddSingleton<IIntegrityRepairLedger>(sp =>
      new CoordinatorIntegrityRepairLedger(sp.GetRequiredService<IServiceScopeFactory>()));
    services.AddSingleton<IConsumerRegistry>(new Whizbang.Testing.Workers.PermissiveReceptorRegistryQuery());
    if (spec.ConsumedEventTypes is not null) {
      services.AddSingleton<IConsumerRegistry>(new ConsumedTypes(spec.ConsumedEventTypes, spec.KeepsOnlyConsumed));
    }
    if (spec.Clock is not null) {
      services.AddSingleton(spec.Clock);
    }
    // The consumer's catalog: what the fan-out derives a redelivered child's flags from, by its type name.
    services.AddSingleton<IEventMarkerResolver>(new Markers(spec.Markers));
    if (spec.Tracker is not null) {
      services.AddSingleton(spec.Tracker);
    }
    var consumerOptions = new TransportConsumerOptions();
    consumerOptions.Destinations.Add(new TransportDestination(spec.ConsumerTopic));
    services.AddSingleton(consumerOptions);
    if (spec.Maintenance) {
      _addMaintenance(services, store, spec.ArchiveObjects);
    }
    if (spec.DeferDeliveries) {
      services.AddSingleton<IntegrityDeliveryRegistry>();
      // #3497: what the drain rechecks pending gaps through, as the driver registers it.
      services.AddSingleton<IIntegrityGapRecheck>(sp => new IntegrityCheckpointReceptor(
        sp.GetRequiredService<IServiceScopeFactory>(), spec.Loggers.CreateLogger<IntegrityCheckpointReceptor>()));
    }
    if (spec.Catalog is { } catalog) {
      // #3010: the message-type catalog a host's generator registers, and the opt-in that settles ephemeral history the
      // catalog declares (a host that declares a type ephemeral after storing it turns it on).
      services.AddSingleton(catalog);
      services.AddSingleton(Options.Create(new Whizbang.Core.Configuration.EphemeralOptions { ReconcileHistoricalOnStartup = true }));
    }
    if (spec.OwnedDomains is { Count: > 0 } owned) {
      // #3010: the domains this service owns, as its routing declares them: its checkpoint announces them, and every
      // service that hears it knows who authors those types.
      services.AddSingleton(Options.Create(new Whizbang.Core.Routing.RoutingOptions().OwnDomains([.. owned])));
    }
    return services.BuildServiceProvider();
  }

  /// <summary>
  /// #3010: what the maintenance steps of the convergence cycle reach, as the turnkey registration gives them: the archive
  /// store, the purger and the disposition ledger, the received-stream re-sequencer, the lifecycle and maintenance options,
  /// and the store's context.
  /// </summary>
  private static void _addMaintenance(ServiceCollection services, TwoServiceStore store, Whizbang.Core.Archival.IArchiveObjectStore? objects) {
    async ValueTask<NpgsqlConnection> open(CancellationToken ct) {
      var connection = new NpgsqlConnection(store.ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }
    if (objects is null) {
      services.AddSingleton<Whizbang.Core.Archival.IArchiveStore>(new PostgresTableArchiveStore(open));
    } else {
      // An object archive: the engine's coordinator over the side's own object store, on the side's clock.
      services.AddSingleton<Whizbang.Core.Archival.IArchiveStore>(sp => new PostgresObjectArchiveStore(
        sp.GetRequiredService<PostgresArchiveConnection>(), objects, timeProvider: sp.GetService<TimeProvider>()));
    }
    services.AddSingleton<IStreamPurger>(new PostgresStreamPurger(open));
    services.AddSingleton<Whizbang.Core.Lifecycle.IStreamDispositionLedger>(sp =>
      new PostgresStreamDispositionLedger(sp.GetRequiredService<PostgresArchiveConnection>()));
    services.AddSingleton<IReceivedStreamResequencer>(new PostgresReceivedStreamResequencer(open));
    services.AddSingleton(Options.Create(new Whizbang.Core.Archival.StreamLifecycleOptions()));
    services.AddSingleton(Options.Create(new MaintenanceWorkerOptions()));
    services.AddScoped(_ => new WorkCoordinationDbContext(store.Options));
  }

  public static async Task<NpgsqlConnection> OpenAsync(TwoServiceStore store) {
    var conn = new NpgsqlConnection(store.ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  public static async Task ExecuteAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  public static async Task<long> ScalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  public static async Task<HashSet<Guid>> IdsPresentAsync(NpgsqlConnection conn, Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_store WHERE event_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    var set = new HashSet<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      set.Add(reader.GetGuid(0));
    }
    return set;
  }

  /// <summary>A clock that always reads one instant.</summary>
  public sealed class FixedClock(DateTimeOffset now) : TimeProvider {
    public override DateTimeOffset GetUtcNow() => now;
  }

  /// <summary>A consumer that consumes exactly the given event types, and keeps everything it receives, or (#3046) with
  /// <paramref name="keepsOnlyConsumed"/>, only those types, as a generated registry answers both from the same data.</summary>
  private sealed class ConsumedTypes(IReadOnlyList<string> types, bool keepsOnlyConsumed) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) =>
      !keepsOnlyConsumed || types.Any(t => string.Equals(RuleTypeName.Of(t), RuleTypeName.Of(messageType), StringComparison.Ordinal));

    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [.. types.Select(t => new ConsumedMessageInfo(t, IsEvent: true))];
  }

  /// <summary>The flags the consumer's catalog declares, by CLR name, as a generated catalog would answer.</summary>
  private sealed class Markers(Dictionary<string, EventFlags> byName) : IEventMarkerResolver {
    public EventFlags? Resolve(string clrTypeName) => byName.TryGetValue(clrTypeName, out var flags) ? flags : null;

    public EventFlags? Resolve(Type type) => null;
  }
}

/// <summary>What one service's integrity services are built over (<see cref="IntegrityServiceNode.BuildProvider"/>).</summary>
internal sealed record IntegrityProviderSpec(
    TwoServiceStore Store, IntegrityWireTransport Transport, IntegrityWireDispatcher Dispatcher, string ServiceName,
    StreamIntegrityOptions Options, IntegrityGapTracker? Tracker, string ConsumerTopic, JsonSerializerOptions Json,
    Dictionary<string, EventFlags> Markers) {
  public IReadOnlyList<string>? ConsumedEventTypes { get; init; }

  /// <summary>#3046: the consumer keeps only the types it consumes (<see cref="TwoServiceEngine.ConsumerKeepsOnlyConsumed"/>).</summary>
  public bool KeepsOnlyConsumed { get; init; }
  public TimeProvider? Clock { get; init; }
  public IRuleFingerprintSource? Rules { get; init; }
  public StreamIntegrityMetrics? Metrics { get; init; }
  public RedeliveryPumpOptions? Pump { get; init; }

  /// <summary>#3010: register what the convergence cycle's maintenance steps reach.</summary>
  public bool Maintenance { get; init; }

  /// <summary>#3010: register the integrity delivery registry, so integrity messages are recorded and drained.</summary>
  public bool DeferDeliveries { get; init; }

  /// <summary>#3497: what the service's own components log to; nothing by default.</summary>
  public ILoggerFactory Loggers { get; init; } = NullLoggerFactory.Instance;

  /// <summary>#3010: the message-type catalog the service's generator would register; null registers none.</summary>
  public IMessageTypeCatalog? Catalog { get; init; }

  /// <summary>#3010: the domains this service owns (its routing's owned namespaces); null or empty owns none.</summary>
  public IReadOnlyList<string>? OwnedDomains { get; init; }

  /// <summary>#3010: archive to this object store through the engine's object archive coordinator; null archives to the table.</summary>
  public Whizbang.Core.Archival.IArchiveObjectStore? ArchiveObjects { get; init; }
}

/// <summary>How a node of a mesh is configured.</summary>
internal sealed record IntegrityNodeOptions(StreamIntegrityOptions Integrity, JsonSerializerOptions Json) {
  public Dictionary<string, EventFlags> Markers { get; init; } = [];
  public IReadOnlyList<string>? ConsumedEventTypes { get; init; }
  public IRuleFingerprintSource? Rules { get; init; }

  /// <summary>#2977: what each node's redelivery answers are bounded by; null runs the defaults.</summary>
  public RedeliveryPumpOptions? Pump { get; init; }

  /// <summary>
  /// #2977: the object store each node archives to and reads through, made once per node by its name; null leaves the nodes
  /// on the archive table.
  /// </summary>
  public Func<string, Whizbang.Core.Archival.IArchiveObjectStore>? ArchiveObjects { get; init; }
}
