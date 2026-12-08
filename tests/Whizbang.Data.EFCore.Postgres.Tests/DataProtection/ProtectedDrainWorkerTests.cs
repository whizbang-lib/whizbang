// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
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
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>
/// The live perspective worker drain over a protected model (#2918): the claim loop hands the stream to the drain, which
/// applies the event and saves the model sealed, and a lens reads it back in plaintext. The drain resolves a batch's keys
/// before it applies it for the subjects its protected events name; this event is not protected (see
/// <see cref="ProtectedAccountOpened"/>), so it names none, and the first write of the model waits, bounded by
/// <c>Whizbang:DataProtection:KeyFetchTimeout</c>, once for each key it is sealed under (counted by the leases'
/// blocking-fetch seam). The documented limitation this locks: a model whose subject no protected event names waits on its
/// subject's first write.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[Category("Shard4")]
public class ProtectedDrainWorkerTests : EFCoreTestBase {
  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(60);
  private const string EMAIL = "drain@example.com";
  private PerTestDatabase _keys;

  [Before(Test)]
  public async Task CreateKeyDatabaseAsync() => _keys = await PerTestDatabaseFactory.CreateAsync("keys");

  [After(Test)]
  public async Task DropKeyDatabaseAsync() {
    if (_keys.Name is not null) {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(_keys.Name);
    }
  }

  [Test]
  [Timeout(180_000)]
  public async Task TheLiveDrain_SavesTheModelSealed_AndWaitsOnceForEachKeyOfASubjectNoProtectedEventNamedAsync(CancellationToken cancellationToken) {
    await using var pipeline = await _composePipelineAsync();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    await pipeline.StartAsync(cancellationToken);
    var leases = pipeline.Services.GetRequiredService<ProtectedPayloadLeases>();
    var account = (Guid)TrackedGuid.New();

    var applied = pipeline.Applied.WaitAsync(items => items.Contains(account), cancellationToken);
    var opened = new ProtectedAccountOpened {
      AccountId = account,
      Email = EMAIL,
      Nickname = "Dee",
      Score = 7,
      Region = "US",
      OpenedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
    };
    await pipeline.CommitAsync(conn, opened, cancellationToken);
    await applied;

    var row = await conn.ExecuteScalarAsync<string>(
      $"SELECT data::text FROM \"{pipeline.Table}\" WHERE id = @account", new { account }) ?? "";
    await using var scope = pipeline.Services.CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
    var read = await new EFCorePostgresLensQuery<ProtectedAccountModel>(context, pipeline.Table).GetByIdAsync(account, cancellationToken);

    await Assert.That(row).DoesNotContain(EMAIL).And.Contains("\"ct\"");
    await Assert.That(read!.Email).IsEqualTo(EMAIL);
    await Assert.That(read.Nickname).IsEqualTo("Dee");
    await Assert.That(leases.BlockingFetches).IsEqualTo(3)
      .Because("no protected event named the subject, so the first save waits once per key: (PersonalData, Contact), "
        + "(PersonalData) and (Financial); the lens read after it waits for none");
  }

  private async Task<Pipeline> _composePipelineAsync() {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    string table;
    await using (var probe = CreateDbContext()) {
      table = probe.Model.FindEntityType(typeof(PerspectiveRow<ProtectedAccountModel>))!.GetTableName()!;
    }

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging();
    services.AddScoped(sp => new WorkCoordinationDbContext(
      new DbContextOptionsBuilder<WorkCoordinationDbContext>(DbContextOptions).UseApplicationServiceProvider(sp).Options));
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));
    services.AddScoped<IEventStore>(sp => new EFCoreEventStore<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions, protectedPayloads: sp.GetRequiredService<ProtectedPayloadLeases>()));
    services.AddSingleton<IScopeContextAccessor>(new ScopeContextAccessor());
    services.AddOptions<Whizbang.Core.Configuration.WhizbangCoreOptions>();
    services.AddPerspectiveRunners();
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(WorkCoordinationDbContext), typeof(ProtectedAccountModel), table, new PostgresUpsertStrategy());
    services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = _keys.ConnectionString;
      options.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    services.AddMetrics();
    var provider = services.BuildServiceProvider();
    await provider.GetRequiredService<PostgresSubjectKeyStore>().EnsureSchemaAsync();
    await provider.GetServices<Whizbang.Core.Startup.IStartupStep>().OfType<SubjectKeyStoreStartupStep>().Single()
      .ExecuteAsync(CancellationToken.None);
    var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

    var instanceProvider = new ServiceInstanceProvider(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    var harness = new PerspectiveWorkerTestHarness();
    var failures = new Recorder<MessageFailure>();
    var completed = new Recorder<Guid>();
    var deadLetters = new Recorder<Guid>();
    var applied = new Recorder<Guid>();
    var logs = new Recorder<LogRecord>();

    var claimWorker = new ClaimWorker(
      scopeFactory: scopeFactory,
      instanceProvider: instanceProvider,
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
      signalBus: NullSignalBus.Instance);

    var workerOptions = new PerspectiveWorkerOptions { MaxPerspectiveEventAttempts = 3, MaxConcurrentDrainConsumers = 1 };
    var perspectiveWorker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: scopeFactory,
      options: Options.Create(workerOptions),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: provider.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: new RecordingLogger<PerspectiveWorker>(logs),
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: new WorkChannelWriter(),
      rewindOptions: Options.Create(new PerspectiveRewindOptions()),
      perspectiveChannelWriter: harness.ChannelWriter,
      perspectiveCompletionChannel: new WriteThroughCompletionChannel(scopeFactory, completed),
      failureChannel: new WriteThroughFailureChannel(scopeFactory, failures),
      leaseRenewalChannel: new CapturingLeaseRenewalChannel(),
      perspectiveDrainChannel: harness.DrainChannel,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: new RecordingDeadLetterStore(scopeFactory, deadLetters),
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: new NoOpWorkNotificationListener(),
      governor: PerspectiveWorker.CreateDefaultGovernor(workerOptions));
    perspectiveWorker.OnPerspectiveEventProcessed += e => applied.Add(e.StreamId);

    return new Pipeline {
      Services = provider,
      InstanceProvider = instanceProvider,
      ClaimWorker = claimWorker,
      PerspectiveWorker = perspectiveWorker,
      Applied = applied,
      Table = table,
    };
  }

  private sealed class Pipeline : IAsyncDisposable {
    public required ServiceProvider Services { get; init; }
    public required ServiceInstanceProvider InstanceProvider { get; init; }
    public required ClaimWorker ClaimWorker { get; init; }
    public required PerspectiveWorker PerspectiveWorker { get; init; }
    public required Recorder<Guid> Applied { get; init; }
    public required string Table { get; init; }
    private bool _started;

    /// <summary>Registers this instance and the perspective's association with the event type.</summary>
    public async Task RegisterAsync(NpgsqlConnection conn, CancellationToken ct) {
      await using (var reg = conn.CreateCommand()) {
        reg.CommandText = """
          INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
          VALUES (@id, 'protected-drain-svc', 'protected-drain-host', 1, NOW(), NOW(), '{}'::jsonb)
          ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = NOW()
          """;
        reg.Parameters.AddWithValue("id", InstanceProvider.InstanceId);
        await reg.ExecuteNonQueryAsync(ct);
      }
      var eventType = TypeNameFormatter.Format(typeof(ProtectedAccountOpened));
      await using var assoc = conn.CreateCommand();
      assoc.CommandText = """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @eventType, 'perspective', @target, 'protected-drain-svc', @eventType, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      assoc.Parameters.AddWithValue("eventType", eventType);
      assoc.Parameters.AddWithValue("target", TypeNameFormatter.GetPerspectiveName(typeof(ProtectedAccountPerspective)));
      await assoc.ExecuteNonQueryAsync(ct);
    }

    public async Task StartAsync(CancellationToken ct) {
      _started = true;
      await ClaimWorker.StartAsync(ct);
      await PerspectiveWorker.StartAsync(ct);
      await PerspectiveWorker.StartupScanComplete.WaitAsync(_signalDeadline, ct);
    }

    /// <summary>Commits the event, its protected member sealed as the dispatcher seals it, and stamps it.</summary>
    public async Task CommitAsync(NpgsqlConnection conn, ProtectedAccountOpened payload, CancellationToken ct) {
      var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
      var eventId = (Guid)TrackedGuid.New();
      JsonElement sealedPayload;
      using (Services.GetRequiredService<ProtectedPayloadLeases>().EnterForWrite(payload)) {
        sealedPayload = JsonSerializer.SerializeToElement(payload, jsonOptions.GetTypeInfo(typeof(ProtectedAccountOpened)));
      }
      var envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(eventId),
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [],
        Payload = sealedPayload,
      };
      var envelopeJson = JsonSerializer.Serialize(envelope, jsonOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
      var request = $$"""
        {
          "instance_id": "{{InstanceProvider.InstanceId}}",
          "service_name": "{{InstanceProvider.ServiceName}}",
          "host_name": "{{InstanceProvider.HostName}}",
          "process_id": {{InstanceProvider.ProcessId}},
          "new_outbox_messages": [{
            "MessageId": "{{eventId}}",
            "Destination": "account-events",
            "MessageType": "{{TypeNameFormatter.Format(typeof(ProtectedAccountOpened))}}",
            "EnvelopeType": null,
            "Envelope": {{envelopeJson}},
            "Metadata": {},
            "Scope": null,
            "StreamId": "{{payload.AccountId}}",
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
    }

    public async ValueTask DisposeAsync() {
      if (_started) {
        await PerspectiveWorker.StopAsync(CancellationToken.None);
        await ClaimWorker.StopAsync(CancellationToken.None);
      }
      await Services.DisposeAsync();
    }
  }

  /// <summary>Reports each failure to the coordinator before returning, then records it.</summary>
  private sealed class WriteThroughFailureChannel(IServiceScopeFactory scopeFactory, Recorder<MessageFailure> recorded) : IFailureChannel {
    public async ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      await using (var scope = scopeFactory.CreateAsyncScope()) {
        await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>()
          .ReportFailuresAsync(category, [failure], cancellationToken);
      }
      recorded.Add(failure);
    }
  }

  /// <summary>Completes each row and cursor at the coordinator before returning, then records the rows.</summary>
  private sealed class WriteThroughCompletionChannel(IServiceScopeFactory scopeFactory, Recorder<Guid> completed) : IPerspectiveCompletionChannel {
    public ValueTask EnqueueEventWorkIdAsync(Guid eventWorkId, CancellationToken cancellationToken = default) =>
      _completeAsync([], [eventWorkId], cancellationToken);

    public ValueTask EnqueueCursorAsync(PerspectiveCursorCompletion cursor, CancellationToken cancellationToken = default) =>
      _completeAsync([cursor], [], cancellationToken);

    private async ValueTask _completeAsync(PerspectiveCursorCompletion[] cursors, Guid[] workIds, CancellationToken ct) {
      await using (var scope = scopeFactory.CreateAsyncScope()) {
        await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>()
          .CompletePerspectiveAsync(cursors, workIds, debugMode: false, ct);
      }
      foreach (var workId in workIds) {
        completed.Add(workId);
      }
    }
  }

  /// <summary>The Entity Framework dead-letter store, one context per move, recording what it moved.</summary>
  private sealed class RecordingDeadLetterStore(IServiceScopeFactory scopeFactory, Recorder<Guid> moved) : IDeadLetterStore {
    public async Task<Guid?> MoveAsync(Guid deadLetterId, string sourceTable, Guid sourceId, MessageFailureReason failureReason,
        string? errorText, Guid instanceId, string generation, CancellationToken ct = default) {
      await using var scope = scopeFactory.CreateAsyncScope();
      var store = new EFCoreDeadLetterStore<WorkCoordinationDbContext>(
        scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>());
      var result = await store.MoveAsync(deadLetterId, sourceTable, sourceId, failureReason, errorText, instanceId, generation, ct);
      moved.Add(sourceId);
      return result;
    }
  }

  private sealed record LogRecord(LogLevel Level, int EventId, string Message, Exception? Exception);

  private sealed class RecordingLogger<T>(Recorder<LogRecord> records) : ILogger<T> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
      records.Add(new LogRecord(logLevel, eventId.Id, formatter(state, exception), exception));
  }

  /// <summary>
  /// An append-only record that a test can wait on: a wait completes the moment the recorded items satisfy its condition,
  /// so nothing is polled and nothing sleeps.
  /// </summary>
  private sealed class Recorder<T> {
    private readonly Lock _lock = new();
    private readonly List<T> _items = [];
    private readonly List<(int From, Func<IReadOnlyList<T>, bool> Done, TaskCompletionSource Signal)> _waiters = [];

    public void Add(T item) {
      lock (_lock) {
        _items.Add(item);
        for (var i = _waiters.Count - 1; i >= 0; i--) {
          var (from, done, signal) = _waiters[i];
          if (done(_items.GetRange(from, _items.Count - from))) {
            signal.TrySetResult();
            _waiters.RemoveAt(i);
          }
        }
      }
    }


    /// <summary>
    /// Completes when the items recorded (from now on, when <paramref name="fromNow"/>) satisfy <paramref name="done"/>;
    /// fails the test if that has not happened by the deadline.
    /// </summary>
    public Task WaitAsync(Func<IReadOnlyList<T>, bool> done, CancellationToken ct, bool fromNow = false) {
      var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      lock (_lock) {
        var from = fromNow ? _items.Count : 0;
        if (done(_items.GetRange(from, _items.Count - from))) {
          return Task.CompletedTask;
        }
        _waiters.Add((from, done, signal));
      }
      return signal.Task.WaitAsync(_signalDeadline, ct);
    }
  }

}
