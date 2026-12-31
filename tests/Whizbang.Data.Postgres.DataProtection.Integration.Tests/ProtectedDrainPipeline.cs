// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Signals;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Data.Postgres.DataProtection.Integration.Tests.Generated;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// A service database and a subject key database for one test, and the services a protected drain runs on. Each call to
/// <see cref="ServicesAsync"/> builds a service provider of its own over the same databases and key encryption key, so a
/// test can start a flow with nothing cached, as a fresh instance would.
/// </summary>
internal sealed class ProtectedDrainDatabases : IAsyncDisposable {
  internal static readonly TimeSpan SignalDeadline = TimeSpan.FromSeconds(60);
  private const string SERVICE = "protected-drain-svc";

  private readonly PerTestDatabase _service;
  private readonly PerTestDatabase _keys;
  private readonly string _keyEncryptionKey;
  private readonly bool _ownsKeys;
  private readonly List<ServiceProvider> _providers = [];
  private readonly List<NpgsqlDataSource> _dataSources = [];

  private ProtectedDrainDatabases(PerTestDatabase service, PerTestDatabase keys, string? keyEncryptionKey = null) {
    _service = service;
    _keys = keys;
    _ownsKeys = keyEncryptionKey is null;
    _keyEncryptionKey = keyEncryptionKey ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  }

  /// <summary>The service database's connection string.</summary>
  public string ConnectionString => _service.ConnectionString;

  /// <summary>Creates both databases and the service's schema.</summary>
  public static async Task<ProtectedDrainDatabases> CreateAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var databases = new ProtectedDrainDatabases(
      await PerTestDatabaseFactory.CreateAsync("pdrain"), await PerTestDatabaseFactory.CreateAsync("pdkeys"));
    await databases._initializeAsync();
    return databases;
  }

  /// <summary>
  /// A second service: a database of its own, sharing <paramref name="keys"/>'s subject key database and key encryption
  /// key, as every service of a deployment shares one key store (#2980). The owner drops the key database.
  /// </summary>
  public static async Task<ProtectedDrainDatabases> CreateSharingKeysAsync(ProtectedDrainDatabases keys) {
    var databases = new ProtectedDrainDatabases(await PerTestDatabaseFactory.CreateAsync("pdrain"), keys._keys, keys._keyEncryptionKey);
    await databases._initializeAsync();
    return databases;
  }

  private async Task _initializeAsync() {
    await using (var context = new ProtectedDrainDbContext(_contextOptions())) {
      await context.EnsureWhizbangDatabaseInitializedAsync();
    }
    // The read models' own erasure locator (#2980), as the drivers' startup step adds it.
    await new PerspectiveSubjectIdsStartupStep(_openService, schema: null).ExecuteAsync(CancellationToken.None);
  }

  private async ValueTask<NpgsqlConnection> _openService(CancellationToken ct) {
    var connection = new NpgsqlConnection(_service.ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }

  /// <summary>The subject key database's connection string.</summary>
  public string KeyConnectionString => _keys.ConnectionString;

  private DbContextOptions<ProtectedDrainDbContext> _contextOptions(IServiceProvider? applicationServices = null) {
    var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(_service.ConnectionString) { Timezone = "UTC" }.ConnectionString);
    builder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    builder.EnableDynamicJson();
    var dataSource = builder.Build();
    _dataSources.Add(dataSource);
    var options = new DbContextOptionsBuilder<ProtectedDrainDbContext>()
      .UseNpgsql(dataSource, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
    if (applicationServices is not null) {
      options.UseApplicationServiceProvider(applicationServices);
    }
    return options.Options;
  }

  /// <summary>The model's table.</summary>
  public async Task<string> TableAsync() => await TableAsync<EnrollmentModel>();

  /// <summary>The table of <typeparamref name="TModel"/>.</summary>
  public async Task<string> TableAsync<TModel>() where TModel : class {
    await using var probe = new ProtectedDrainDbContext(_contextOptions());
    return probe.Model.FindEntityType(typeof(PerspectiveRow<TModel>))!.GetTableName()!;
  }

  /// <summary>
  /// A service provider of its own: a key cache that holds nothing yet, the stores, the generated runners, and a snapshot
  /// taken at every event.
  /// </summary>
  public async Task<ServiceProvider> ServicesAsync(
      Func<ISubjectKeyStore, ISubjectKeyStore>? wrapKeyStore = null, Action<IServiceCollection>? configure = null) {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var table = await TableAsync();
    var snapshotSource = new NpgsqlDataSourceBuilder(_service.ConnectionString).Build();
    _dataSources.Add(snapshotSource);

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging();
    // First, so a test's own registration (a clock it drives, retention policies) wins over the turnkey ones below.
    configure?.Invoke(services);
    services.AddScoped(sp => new ProtectedDrainDbContext(_contextOptions(sp)));
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<ProtectedDrainDbContext>(
      sp.GetRequiredService<ProtectedDrainDbContext>(), jsonOptions));
    services.AddScoped<IEventStore>(sp => new EFCoreEventStore<ProtectedDrainDbContext>(
      sp.GetRequiredService<ProtectedDrainDbContext>(), jsonOptions, protectedPayloads: sp.GetRequiredService<ProtectedPayloadLeases>()));
    services.AddSingleton<IScopeContextAccessor>(new ScopeContextAccessor());
    services.AddOptions<Whizbang.Core.Configuration.WhizbangCoreOptions>();
    services.Configure<PerspectiveSnapshotOptions>(o => o.SnapshotEveryNEvents = 1);
    services.Replace(ServiceDescriptor.Singleton<IPerspectiveSnapshotStore>(new EFCorePerspectiveSnapshotStore(snapshotSource, null)));
    services.AddPerspectiveRunners();
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(ProtectedDrainDbContext), typeof(EnrollmentModel), table, new PostgresUpsertStrategy());
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(ProtectedDrainDbContext), typeof(ContactCardModel), await TableAsync<ContactCardModel>(), new PostgresUpsertStrategy());
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(ProtectedDrainDbContext), typeof(DirectoryEntryModel), await TableAsync<DirectoryEntryModel>(), new PostgresUpsertStrategy());
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(ProtectedDrainDbContext), typeof(MembershipCardModel), await TableAsync<MembershipCardModel>(), new PostgresUpsertStrategy());
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(ProtectedDrainDbContext), typeof(BadgeModel), await TableAsync<BadgeModel>(), new PostgresUpsertStrategy());
    services.TryAddSingleton<IPerspectiveRebuilder, PerspectiveRebuilder>();
    // A rebuild flushes the write-behind models of the perspective worker the container registers; this harness builds its
    // workers by hand (ProtectedDrainWorkers), so the container's own, never started, is not registered.
    services.RemoveAll<PerspectiveWorker>();
    // The erasure cascade's work in this service's database (#2980), as both drivers register it.
    var erasureStore = new PostgresSubjectErasureStore(_openService, timeProvider: services
      .Where(d => d.ServiceType == typeof(ErasureClock)).Select(d => (ErasureClock)d.ImplementationInstance!).SingleOrDefault());
    services.AddSingleton(erasureStore);
    services.AddSingleton<ISubjectStreamLocator>(erasureStore);
    services.AddSingleton<ISubjectErasureLedger>(erasureStore);
    services.AddSingleton<ISubjectErasureRows>(erasureStore);
    // #3089: the re-encryption's documents, from the same store, wrapped by a test that registers a wrapper.
    services.AddSingleton<ISubjectKeyReencryptionStore>(sp =>
      sp.GetService<Func<ISubjectKeyReencryptionStore, ISubjectKeyReencryptionStore>>() is { } wrap ? wrap(erasureStore) : erasureStore);
    // #3009: the temporal engine's schedules and the named locks in this service's database, and the pending scheduled
    // erasures read back from the schedules, as both drivers register them.
    var notifications = Options.Create(new WhizbangNotificationOptions { DirectConnectionString = _service.ConnectionString });
    var noConfiguration = new ConfigurationBuilder().Build();
    services.AddSingleton<Whizbang.Core.Temporal.IScheduleManager>(new Whizbang.Data.Postgres.Notifications.PgScheduleManager(
      notifications, noConfiguration, ProtectedDrainWorkers.Instance, Options.Create(new ClaimWorkerOptions()),
      Options.Create(new Whizbang.Core.Temporal.TemporalOptions()),
      NullLogger<Whizbang.Data.Postgres.Notifications.PgScheduleManager>.Instance));
    services.AddSingleton<IPendingSubjectErasureCatalog>(new PostgresPendingSubjectErasureCatalog(_openService));
    // The instance the named locks hold as: the one the harness registers as live.
    services.AddSingleton<IServiceInstanceProvider>(ProtectedDrainWorkers.Instance);
    services.AddSingleton<Whizbang.Core.Locks.INamedLockStore>(
      new Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore(notifications, noConfiguration));
    services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = _keys.ConnectionString;
      options.KeyEncryptionKey = _keyEncryptionKey;
    });
    if (wrapKeyStore is not null) {
      services.AddWhizbangSubjectKeyStore(sp => wrapKeyStore(sp.GetRequiredService<PostgresSubjectKeyStore>()));
    }
    services.AddMetrics();
    var provider = services.BuildServiceProvider();
    _providers.Add(provider);
    await provider.GetRequiredService<PostgresSubjectKeyStore>().EnsureSchemaAsync();
    await provider.GetServices<Whizbang.Core.Startup.IStartupStep>().OfType<SubjectKeyStoreStartupStep>().Single()
      .ExecuteAsync(CancellationToken.None);
    return provider;
  }

  /// <summary>Records this instance and both events' association with the perspective.</summary>
  public static async Task RegisterAsync(NpgsqlConnection conn, ServiceInstanceProvider instance, CancellationToken ct) {
    await using (var reg = conn.CreateCommand()) {
      reg.CommandText = $$"""
        INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
        VALUES (@id, '{{SERVICE}}', 'protected-drain-host', 1, NOW(), NOW(), '{}'::jsonb)
        ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = NOW()
        """;
      reg.Parameters.AddWithValue("id", instance.InstanceId);
      await reg.ExecuteNonQueryAsync(ct);
    }
    foreach (var (eventType, perspective) in new[] {
        (typeof(EnrollmentOpened), PerspectiveName), (typeof(EnrollmentRestated), PerspectiveName),
        (typeof(MemberRegistered), TypeNameFormatter.GetPerspectiveName(typeof(ContactCardPerspective))),
        (typeof(MemberRegistered), TypeNameFormatter.GetPerspectiveName(typeof(DirectoryEntryPerspective))),
        (typeof(CardIssued), TypeNameFormatter.GetPerspectiveName(typeof(MembershipCardPerspective))),
        (typeof(BadgeIssued), TypeNameFormatter.GetPerspectiveName(typeof(BadgePerspective))) }) {
      await using var assoc = conn.CreateCommand();
      assoc.CommandText = $"""
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @eventType, 'perspective', @target, '{SERVICE}', @eventType, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      assoc.Parameters.AddWithValue("eventType", TypeNameFormatter.Format(eventType));
      assoc.Parameters.AddWithValue("target", perspective);
      await assoc.ExecuteNonQueryAsync(ct);
    }
  }

  /// <summary>The perspective's name.</summary>
  public static string PerspectiveName => TypeNameFormatter.GetPerspectiveName(typeof(EnrollmentPerspective));

  /// <summary>
  /// Commits an event on <paramref name="streamId"/>, its protected members sealed as the dispatcher seals them, and stamps
  /// it. Returns its id.
  /// </summary>
  public static async Task<Guid> CommitAsync<TEvent>(
      IServiceProvider services, NpgsqlConnection conn, ServiceInstanceProvider instance, Guid streamId, TEvent payload,
      CancellationToken ct) where TEvent : notnull {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var eventId = (Guid)TrackedGuid.New();
    JsonElement sealedPayload;
    using (services.GetRequiredService<ProtectedPayloadLeases>().EnterForWrite(payload)) {
      sealedPayload = JsonSerializer.SerializeToElement(payload, jsonOptions.GetTypeInfo(typeof(TEvent)));
    }
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(eventId),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
      Payload = sealedPayload,
    };
    var envelopeJson = JsonSerializer.Serialize(envelope, jsonOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
    // The subjects a protected event names, stamped as the dispatcher stamps them ("ds"), which the store copies into
    // wh_event_store.subject_ids: the erasure cascade's locator (#2980).
    var subjects = ProtectedTypes.SubjectIdsOf(payload) ?? [];
    var metadata = subjects.Count == 0
      ? "{}"
      : "{\"ds\": [" + string.Join(", ", subjects.Select(s => "\"" + s + "\"")) + "]}";
    var request = $$"""
      {
        "instance_id": "{{instance.InstanceId}}",
        "service_name": "{{instance.ServiceName}}",
        "host_name": "{{instance.HostName}}",
        "process_id": {{instance.ProcessId}},
        "new_outbox_messages": [{
          "MessageId": "{{eventId}}",
          "Destination": "enrollment-events",
          "MessageType": "{{TypeNameFormatter.Format(typeof(TEvent))}}",
          "EnvelopeType": null,
          "Envelope": {{envelopeJson}},
          "Metadata": {{metadata}},
          "Scope": null,
          "StreamId": "{{streamId}}",
          "IsEvent": true
        }]
      }
      """;
    await using (var call = conn.CreateCommand()) {
      call.CommandText = "SELECT commit_handler_result(@req::jsonb)";
      call.Parameters.AddWithValue("req", request);
      _ = await call.ExecuteScalarAsync(ct);
    }
    await using var stamp = conn.CreateCommand();
    stamp.CommandText = "SELECT stamp_pending_commit_sequences(10000, false)";
    _ = await stamp.ExecuteScalarAsync(ct);
    return eventId;
  }

  /// <summary>Text the service database holds anywhere in <paramref name="table"/>.</summary>
  public async Task<string> TextOfAsync(string table, CancellationToken ct) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    await using var command = conn.CreateCommand();
    command.CommandText = $"SELECT coalesce(string_agg(row_to_json(t)::text, ''), '') FROM \"{table}\" t";
    return (string)(await command.ExecuteScalarAsync(ct))!;
  }

  public async ValueTask DisposeAsync() {
    foreach (var provider in _providers) {
      await provider.DisposeAsync();
    }
    foreach (var dataSource in _dataSources) {
      await dataSource.DisposeAsync();
    }
    NpgsqlConnection.ClearAllPools();
    await PerTestDatabaseFactory.DropAsync(_service.Name);
    if (_ownsKeys) {
      await PerTestDatabaseFactory.DropAsync(_keys.Name);
    }
  }
}

/// <summary>The claim loop and the perspective worker of one service provider, with what the drain applies recorded.</summary>
internal sealed class ProtectedDrainWorkers : IAsyncDisposable {
  private bool _started;

  private ProtectedDrainWorkers(ClaimWorker claimWorker, PerspectiveWorker perspectiveWorker, Recorder<Guid> applied) {
    ClaimWorker = claimWorker;
    PerspectiveWorker = perspectiveWorker;
    Applied = applied;
  }

  public ClaimWorker ClaimWorker { get; }

  public PerspectiveWorker PerspectiveWorker { get; }

  /// <summary>The streams the drain applied an event of.</summary>
  public Recorder<Guid> Applied { get; }

  /// <summary>The instance both workers run as.</summary>
  public static ServiceInstanceProvider Instance { get; } = new(new ConfigurationBuilder().AddInMemoryCollection([]).Build());

  public static ProtectedDrainWorkers Create(IServiceProvider provider) {
    var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
    var harness = new PerspectiveWorkerTestHarness();
    var applied = new Recorder<Guid>();
    var claimWorker = new ClaimWorker(
      scopeFactory: scopeFactory,
      instanceProvider: Instance,
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 50,
        PollingMaxIntervalMilliseconds = 200,
        AdaptiveClaimWindow = false,
        AdaptiveOutstandingBudget = false,
        MaxStreamsPerBatch = 100,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: harness.ChannelWriter,
      perspectiveDrainChannel: harness.DrainChannel,
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: NullNotifySignalingGate.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);
    var workerOptions = new PerspectiveWorkerOptions { MaxPerspectiveEventAttempts = 3, MaxConcurrentDrainConsumers = 1 };
    var perspectiveWorker = new PerspectiveWorker(
      instanceProvider: Instance,
      scopeFactory: scopeFactory,
      options: Options.Create(workerOptions),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: provider.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: new WorkChannelWriter(),
      rewindOptions: Options.Create(new PerspectiveRewindOptions()),
      perspectiveChannelWriter: harness.ChannelWriter,
      perspectiveCompletionChannel: new WriteThroughCompletionChannel(scopeFactory),
      failureChannel: new WriteThroughFailureChannel(scopeFactory),
      leaseRenewalChannel: new CapturingLeaseRenewalChannel(),
      perspectiveDrainChannel: harness.DrainChannel,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: new ScopedDeadLetterStore(scopeFactory),
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: new NoOpWorkNotificationListener(),
      governor: PerspectiveWorker.CreateDefaultGovernor(workerOptions));
    perspectiveWorker.OnPerspectiveEventProcessed += e => applied.Add(e.StreamId);
    return new ProtectedDrainWorkers(claimWorker, perspectiveWorker, applied);
  }

  public async Task StartAsync(CancellationToken ct) {
    _started = true;
    await ClaimWorker.StartAsync(ct);
    await PerspectiveWorker.StartAsync(ct);
    await PerspectiveWorker.StartupScanComplete.WaitAsync(ProtectedDrainDatabases.SignalDeadline, ct);
  }

  public async ValueTask DisposeAsync() {
    if (_started) {
      await PerspectiveWorker.StopAsync(CancellationToken.None);
      await ClaimWorker.StopAsync(CancellationToken.None);
    }
  }

  /// <summary>Reports each failure to the coordinator before returning.</summary>
  private sealed class WriteThroughFailureChannel(IServiceScopeFactory scopeFactory) : IFailureChannel {
    public async ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      await using var scope = scopeFactory.CreateAsyncScope();
      await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>().ReportFailuresAsync(category, [failure], cancellationToken);
    }
  }

  /// <summary>Completes each row and cursor at the coordinator before returning.</summary>
  private sealed class WriteThroughCompletionChannel(IServiceScopeFactory scopeFactory) : IPerspectiveCompletionChannel {
    public ValueTask EnqueueEventWorkIdAsync(Guid eventWorkId, CancellationToken cancellationToken = default) =>
      _completeAsync([], [eventWorkId], cancellationToken);

    public ValueTask EnqueueCursorAsync(PerspectiveCursorCompletion cursor, CancellationToken cancellationToken = default) =>
      _completeAsync([cursor], [], cancellationToken);

    private async ValueTask _completeAsync(PerspectiveCursorCompletion[] cursors, Guid[] workIds, CancellationToken ct) {
      await using var scope = scopeFactory.CreateAsyncScope();
      await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>().CompletePerspectiveAsync(cursors, workIds, debugMode: false, ct);
    }
  }

  /// <summary>The Entity Framework dead-letter store, one context per move.</summary>
  private sealed class ScopedDeadLetterStore(IServiceScopeFactory scopeFactory) : IDeadLetterStore {
    public async Task<Guid?> MoveAsync(Guid deadLetterId, string sourceTable, Guid sourceId, MessageFailureReason failureReason,
        string? errorText, Guid instanceId, string generation, CancellationToken ct = default) {
      await using var scope = scopeFactory.CreateAsyncScope();
      var store = new EFCoreDeadLetterStore<ProtectedDrainDbContext>(scope.ServiceProvider.GetRequiredService<ProtectedDrainDbContext>());
      return await store.MoveAsync(deadLetterId, sourceTable, sourceId, failureReason, errorText, instanceId, generation, ct);
    }
  }
}

/// <summary>
/// An append-only record that a test can wait on: a wait completes the moment the recorded items satisfy its condition, so
/// nothing is polled and nothing sleeps.
/// </summary>
internal sealed class Recorder<T> {
  private readonly Lock _lock = new();
  private readonly List<T> _items = [];
  private readonly List<(Func<IReadOnlyList<T>, bool> Done, TaskCompletionSource Signal)> _waiters = [];

  public void Add(T item) {
    lock (_lock) {
      _items.Add(item);
      for (var i = _waiters.Count - 1; i >= 0; i--) {
        var (done, signal) = _waiters[i];
        if (done(_items)) {
          signal.TrySetResult();
          _waiters.RemoveAt(i);
        }
      }
    }
  }

  /// <summary>Completes when the recorded items satisfy <paramref name="done"/>; fails the test if not by the deadline.</summary>
  public Task WaitAsync(Func<IReadOnlyList<T>, bool> done, CancellationToken ct) {
    var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    lock (_lock) {
      if (done(_items)) {
        return Task.CompletedTask;
      }
      _waiters.Add((done, signal));
    }
    return signal.Task.WaitAsync(ProtectedDrainDatabases.SignalDeadline, ct);
  }
}
