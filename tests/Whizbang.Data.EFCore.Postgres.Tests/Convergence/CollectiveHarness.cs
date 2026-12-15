// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>One stamp, as a scenario reads it (#3028 I1): the record, its life (the id of the event that started it), the
/// collective, the handler and model (the apply's entry key), the stamp's order and the anchor it folds after.</summary>
public sealed record StampRow(Guid RowId, Guid LifeId, Guid CollectiveId, string EntryKey, long Seq, Guid? Anchor);

/// <summary>
/// A per-test database for the collective stamping scenarios (#3028, phase 0): the account and ledger perspectives over
/// the EF Core event store, the live collective sink (<see cref="ICollectiveDispatcher"/>), the generated runners with a
/// snapshot after every event and the drivers' collective snapshot fence, the table archive, and reads of the records,
/// stamps, apply records and absence records a scenario asserts on.
/// </summary>
/// <remarks>
/// <para>
/// Live is driven step by step: <see cref="AppendAsync{TEvent}"/> stores an event and stamps its commit sequence (so commit
/// order is the order a scenario appends in), <see cref="FoldAsync(Guid, Guid[])"/> folds named events into a perspective as
/// its worker would, and <see cref="ApplyAsync"/> runs a stored collective through the live sink. Where a scenario needs a
/// sink and a runner (or an archive step) to meet on one record, <see cref="HoldRowAsync"/> and
/// <see cref="WaitForLockWaitersAsync"/> fix the order with a held row lock and the server's own report of who waits on it.
/// </para>
/// <para>
/// The reads of stamps, apply-record columns and absence records follow the schema the design names (#3028 section 7,
/// addendum A.4 and A.7). Until phase 1 creates it they read nothing, so a scenario fails on its assertion, never on a
/// missing table.
/// </para>
/// </remarks>
internal sealed class CollectiveHarness : IAsyncDisposable {
  /// <summary>The account perspective's name.</summary>
  public const string ACCOUNTS = "Whizbang.Data.EFCore.Postgres.Tests.Convergence.StampAccounts";

  /// <summary>The ledger perspective's name.</summary>
  public const string LEDGERS = "Whizbang.Data.EFCore.Postgres.Tests.Convergence.StampLedgers";

  /// <summary>The tenant every scenario's records and collectives belong to unless it names another.</summary>
  public const string TENANT = "tenant-a";

  private static readonly Type[] _streamEventTypes = [
    typeof(StampOpened), typeof(StampCredited), typeof(StampStatusSet), typeof(StampPrioritySet), typeof(StampRegionSet),
    typeof(StampClosed), typeof(StampReopened), typeof(StampRecreated), typeof(StampErased),
  ];

  private readonly string _databaseName;
  private readonly NpgsqlDataSource _dataSource;
  private readonly Dictionary<Guid, ICollectiveEvent> _collectives = [];
  private readonly Dictionary<(Guid Stream, string Perspective), Guid?> _cursors = [];
  private long _minute;

  private CollectiveHarness(string databaseName, string connectionString, NpgsqlDataSource dataSource,
      DbContextOptions<WorkCoordinationDbContext> options) {
    _databaseName = databaseName;
    ConnectionString = connectionString;
    _dataSource = dataSource;
    Options = options;
  }

  /// <summary>The database.</summary>
  public string ConnectionString { get; }

  /// <summary>The context options over the database.</summary>
  public DbContextOptions<WorkCoordinationDbContext> Options { get; }

  /// <summary>The services every runner, the sink and the rebuilder resolve.</summary>
  public ServiceProvider Services { get; private set; } = null!;

  /// <summary>The account table.</summary>
  public string AccountTable { get; private set; } = "";

  /// <summary>The ledger table.</summary>
  public string LedgerTable { get; private set; } = "";

  /// <summary>Creates the database (a copy of the run's migrated template) and the services.</summary>
  /// <param name="configure">Further registrations, such as <see cref="CollectiveDefaults"/> or a batch size.</param>
  public static async Task<CollectiveHarness> CreateAsync(Action<IServiceCollection>? configure = null) {
    // The account's records can be evicted (H38), as a model with a row cap's can: a fold that finds its record missing
    // reads the stream's history as a wake and folds it whole. The cap is never reached; the harness evicts by hand.
    PerspectiveRowCapRegistry.Register(typeof(StampAccount), int.MaxValue, scopeKey: null);
    await Whizbang.Testing.Containers.SharedPostgresContainer.InitializeAsync();
    var database = await EFCoreSchemaTemplate.CreateDatabaseAsync("cst");
    var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) {
      Timezone = "UTC",
      IncludeErrorDetail = true,
    }.ConnectionString;
    var (dataSource, options) = EFCoreTestBase.CreateContextOptions(connectionString);
    var harness = new CollectiveHarness(database.Name, connectionString, dataSource, options);
    harness.Services = harness._services(configure);
    await using (var context = new WorkCoordinationDbContext(options)) {
      harness.AccountTable = context.Model.FindEntityType(typeof(PerspectiveRow<StampAccount>))!.GetTableName()!;
      harness.LedgerTable = context.Model.FindEntityType(typeof(PerspectiveRow<StampLedger>))!.GetTableName()!;
    }
    // As a host starts: each model a collective handler names is registered before any apply, so an eviction records
    // its record's absence from the first (#3028, owner decision 2026-12-15).
    await new Whizbang.Data.Postgres.Collective.CollectiveModelRegistrationStartupStep(harness.Services).ExecuteAsync(CancellationToken.None);
    return harness;
  }

  private ServiceProvider _services(Action<IServiceCollection>? configure) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped(_ => new WorkCoordinationDbContext(Options));
    services.AddScoped<DbContext>(sp => sp.GetRequiredService<WorkCoordinationDbContext>());
    var archiveConnection = new PostgresArchiveConnection(_dataSource.OpenConnectionAsync, Schema: null);
    services.AddSingleton(archiveConnection);
    services.AddSingleton<IArchivedStreamExtents>(new PostgresArchivedStreamExtents(archiveConnection));
    services.AddScoped<IEventStoreQuery>(sp => new EFCoreFilterableEventStoreQuery(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddSingleton<IPerspectiveSnapshotStore>(new EFCorePerspectiveSnapshotStore(_dataSource));
    services.AddSingleton<ICollectiveSnapshotFence>(new PostgresCollectiveSnapshotFence(archiveConnection));
    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
      new PerspectiveSnapshotOptions { Enabled = true, SnapshotEveryNEvents = 1, MaxSnapshotsPerStream = 100 }));
    ModelRegistrationRegistry.InvokeRegistration(services, typeof(WorkCoordinationDbContext), new PostgresUpsertStrategy());
    // After the driver's registration, which registers the plain store: the archive seam wraps it, as the driver's
    // decoration does in a host. Registered before it, the plain store replaced it and nothing read through the archive.
    services.AddScoped<IEventStore>(sp => new ArchiveAwareEventStoreDecorator(
      new EFCoreEventStore<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>()), Archive(), readThrough: true));

    services.AddScoped<StampAccounts>();
    services.AddScoped<StampLedgers>();
    services.AddScoped<StampCollectiveHandlers>();
    services.AddScoped<StampFlagOpenHandler>();
    var assembly = typeof(CollectiveHarness).Assembly;
    services.AddScoped(assembly.GetTypes().Single(t => t.Name == "StampAccountsRunner"));
    services.AddScoped(assembly.GetTypes().Single(t => t.Name == "StampLedgersRunner"));
    services.AddSingleton(typeof(IPerspectiveRunnerRegistry), assembly.GetTypes().Single(t =>
      t.Name == "PerspectiveRunnerRegistry" && t.Namespace == "Whizbang.Data.EFCore.Postgres.Tests.Generated"));
    services.AddScoped<IReceptorInvoker>(_ => new NoOpReceptorInvoker());
    services.AddScoped<IPerspectiveCheckpointCompleter>(sp =>
      new EFCorePostgresPerspectiveCheckpointCompleter(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddSingleton<IPerspectiveRebuilder, PerspectiveRebuilder>();
    services.AddSingleton(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    Generated.CollectiveApplyRegistryExtensions.AddCollectiveApplyRegistry(services);
    services.AddCollectiveEventsEFCore<WorkCoordinationDbContext>();
    services.AddCollectiveExecutorEFCore<StampAccount>();
    services.AddCollectiveExecutorEFCore<StampLedger>();
    configure?.Invoke(services);
    return services.BuildServiceProvider();
  }

  /// <summary>Opens a connection to the database, as the stores and the stream purger take one.</summary>
  public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
    _dataSource.OpenConnectionAsync(cancellationToken);

  /// <summary>The table archive store over the database.</summary>
  public PostgresTableArchiveStore Archive() => new(_dataSource.OpenConnectionAsync);

  // ===== Live =====

  /// <summary>
  /// Stores a stream event and stamps its commit sequence, so the store's commit order is the order of these calls. The
  /// event carries <paramref name="tenant"/> as its scope, and a business time a minute after the last.
  /// </summary>
  /// <returns>The event's id.</returns>
  public async Task<Guid> AppendAsync<TEvent>(Guid stream, TEvent payload, string tenant = TENANT, Guid? eventId = null)
      where TEvent : IEvent {
    var id = eventId ?? Guid.CreateVersion7();
    await using (var scope = Services.CreateAsyncScope()) {
      await scope.ServiceProvider.GetRequiredService<IEventStore>().AppendAsync(stream, new MessageEnvelope<TEvent> {
        MessageId = new MessageId(id),
        Payload = payload,
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [new MessageHop {
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UnixEpoch.AddDays(1).AddMinutes(++_minute),
          Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = tenant }),
        }],
      });
    }
    // The direct append writes no scope column (the scope travels in the hops); the outbox emit chain a deployed host
    // stores through writes it, and the replay finds a tenant's collectives by it. Stored as that chain stores it.
    await ExecuteAsync("UPDATE wh_event_store SET scope = jsonb_build_object('t', @t) WHERE event_id = @e", ("t", tenant), ("e", id));
    // The stream lifecycle ledger records the tenant the same chain stores; a replay lists a tenant's archived collective
    // streams by it.
    await ExecuteAsync("UPDATE wh_stream_lifecycle SET tenant = @t WHERE stream_id = @s AND tenant IS NULL", ("t", tenant), ("s", stream));
    await StampedAsync(id);
    return id;
  }

  /// <summary>
  /// Drives the commit-order stamper until <paramref name="eventId"/> carries its commit sequence, so each event appended
  /// is stamped before the next exists and commit order is the order the scenario appends in, every run. The stamper
  /// stamps only rows past the cluster's visibility horizon, which an open transaction of any database on the server can
  /// hold back, so one step can leave the event unstamped. Each step is one call of the stamper, which reports whether this
  /// event is stamped; there is no wait between steps. The 30 seconds are a hang guard only: past them it fails naming the
  /// event rather than let a scenario run on an order it did not set.
  /// </summary>
  public async Task StampedAsync(Guid eventId) {
    var guard = System.Diagnostics.Stopwatch.StartNew(); // review-checks:allow: a hang guard only; nothing waits on elapsed time or asserts it
    // One step: a stamper call, then the event's stamp read in a statement of its own (a statement does not see the
    // stamps its own function call wrote).
    while (true) {
      await ExecuteAsync("SELECT stamp_pending_commit_sequences()");
      if (await ScalarAsync<bool>("SELECT commit_sequence IS NOT NULL FROM wh_event_store WHERE event_id = @e", ("e", eventId))) {
        return;
      }
      if (guard.Elapsed > TimeSpan.FromSeconds(30)) {
        throw new InvalidOperationException($"Event {eventId} was not stamped within 30 seconds; the stamper's horizon never passed it.");
      }
    }
  }

  /// <summary>An account opened and credited, stored in that order; the events in stream order.</summary>
  public async Task<(Guid Account, Guid[] Events)> OpenCreditedAsync(params decimal[] credits) {
    var a = Guid.CreateVersion7();
    var events = new List<Guid> { await AppendAsync(a, new StampOpened(a)) };
    foreach (var credit in credits) {
      events.Add(await AppendAsync(a, new StampCredited(a, credit)));
    }
    return (a, [.. events]);
  }

  /// <summary>
  /// Accounts opened and credited 100 each and folded live, in the order the sink's batches take them (their ids' text),
  /// in <paramref name="tenant"/>.
  /// </summary>
  public async Task<(Guid[] Rows, Guid[][] Events)> OpenRowsInIdOrderAsync(int count, string tenant = TENANT) {
    var rows = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7())
      .OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToArray();
    var events = new Guid[count][];
    for (var i = 0; i < count; i++) {
      events[i] = [await AppendAsync(rows[i], new StampOpened(rows[i]), tenant), await AppendAsync(rows[i], new StampCredited(rows[i], 100m), tenant)];
      await FoldAsync(rows[i], events[i]);
    }
    return (rows, events);
  }

  /// <summary>
  /// Places a late event just before the stream's last event: a history change below events folded already. The stream's
  /// events are <paramref name="events"/> at versions 1 to n, and the late event was stored after them.
  /// </summary>
  public async Task PlaceBeforeLastAsync(Guid[] events, Guid late) {
    var lastVersion = events.Length;
    await PlaceAtVersionAsync(late, 1000);
    await PlaceAtVersionAsync(events[^1], lastVersion + 1);
    await PlaceAtVersionAsync(late, lastVersion);
  }

  /// <summary>The stamps' anchors, a missing one as the empty guid.</summary>
  public static IReadOnlyList<Guid> Anchors(IEnumerable<StampRow> stamps) => [.. stamps.Select(s => s.Anchor ?? Guid.Empty)];

  /// <summary>Stores a collective on its own stream (or its ordering key's) and stamps its commit sequence.</summary>
  /// <returns>The collective's event id.</returns>
  public async Task<Guid> AppendCollectiveAsync<TCollective>(TCollective collective, Guid? eventId = null)
      where TCollective : CollectiveEventBase {
    if (collective.StreamId == Guid.Empty && string.IsNullOrWhiteSpace(collective.OrderingKey)) {
      collective.StreamId = Guid.CreateVersion7();
    }
    var id = await AppendAsync(collective.StreamId, collective, eventId: eventId);
    _collectives[id] = collective;
    // As the store routes it: queued for the sink until its apply completes (a departure lists it as in flight).
    await QueueAsync(id);
    return id;
  }

  /// <summary>A collective scoped to <paramref name="tenant"/>.</summary>
  public static TenantCollectiveScope Scope(string tenant = TENANT) => new(tenant);

  /// <summary>Folds the named events of <paramref name="stream"/> into the accounts perspective, as its worker would.</summary>
  public Task FoldAsync(Guid stream, params Guid[] events) => FoldAsync(stream, ACCOUNTS, events);

  /// <summary>
  /// Folds the named events of <paramref name="stream"/> into <paramref name="perspective"/>, after its cursor, and moves its
  /// cursor (the parked cursor an archive step reads).
  /// </summary>
  public async Task FoldAsync(Guid stream, string perspective, params Guid[] events) {
    await using var scope = Services.CreateAsyncScope();
    var all = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in scope.ServiceProvider.GetRequiredService<IEventStore>()
        .ReadPolymorphicAsync(stream, null, _streamEventTypes)) {
      all.Add(envelope);
    }
    var batch = all.Where(e => events.Contains(e.MessageId.Value)).ToList();
    if (batch.Count != events.Length) {
      throw new InvalidOperationException(
        $"Only {batch.Count} of the {events.Length} events to fold are stored on stream {stream}; the scenario is malformed.");
    }
    var runner = _runner(scope.ServiceProvider, perspective);
    var cursor = _cursors.GetValueOrDefault((stream, perspective));
    var completion = await runner.RunWithEventsAsync(stream, perspective, cursor, batch, CancellationToken.None);
    _cursors[(stream, perspective)] = completion.LastEventId;
    await ExecuteAsync("""
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      VALUES (@s, @p, @e, 0, NOW())
      ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = EXCLUDED.last_event_id, processed_at = NOW()
      """, ("s", stream), ("p", perspective), ("e", completion.LastEventId));
  }

  /// <summary>Runs a stored collective through the live sink, every handler of it, batch by batch.</summary>
  /// <param name="collectiveId">The collective's event id.</param>
  /// <returns>What the sink did.</returns>
  public async Task<CollectiveDispatchResult> ApplyAsync(Guid collectiveId) {
    await using var scope = Services.CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
    var result = await scope.ServiceProvider.GetRequiredService<ICollectiveDispatcher>()
      .DispatchAsync(_collectives[collectiveId], collectiveId, context, cancellationToken: CancellationToken.None);
    // The sink's work row completes with the dispatch, as the perspective worker completes it.
    await ExecuteAsync(
      "UPDATE wh_perspective_events SET processed_at = now() WHERE event_id = @e AND perspective_name = '__collective__' AND processed_at IS NULL",
      ("e", collectiveId));
    return result;
  }

  /// <summary>
  /// Runs a stored collective through the live sink and abandons it after <paramref name="batches"/> committed batches, as
  /// a crash or a dead letter leaves it: its record says how far it got, and a later <see cref="ApplyAsync"/> resumes it.
  /// </summary>
  public async Task ApplyPartwayAsync(Guid collectiveId, int batches) {
    var committed = 0;
    using var abandon = new CancellationTokenSource();
    await using var scope = Services.CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
    try {
      _ = await scope.ServiceProvider.GetRequiredService<ICollectiveDispatcher>().DispatchAsync(
        _collectives[collectiveId], collectiveId, context,
        onBatchApplied: async _ => {
          if (++committed >= batches) {
            await abandon.CancelAsync();
          }
        },
        cancellationToken: abandon.Token);
    } catch (OperationCanceledException) when (abandon.IsCancellationRequested) {
      return;
    }
    throw new InvalidOperationException($"The apply finished in fewer than {batches} batches; the scenario's premise is broken.");
  }

  /// <summary>
  /// Replaces the services, as a release with different registrations or defaults does: the next fold, apply, rewind and
  /// rebuild run under them. The database and the stored events stay.
  /// </summary>
  public async Task ReconfigureAsync(Action<IServiceCollection> configure) {
    await Services.DisposeAsync();
    Services = _services(configure);
  }

  /// <summary>
  /// Brings back the record of a stream whose archive dropped it (the <c>Drop</c> policy, an eviction) when its stream
  /// returns: the perspective's worker folds the stream again, from its start, with no cursor.
  /// </summary>
  public async Task RefoldAllAsync(Guid stream, string perspective = ACCOUNTS) {
    _cursors.Remove((stream, perspective));
    await FoldAsync(stream, perspective, [.. await StreamOrderAsync(stream)]);
  }

  /// <summary>Queues a stored collective for the sink without applying it (its work row, as the store writes it).</summary>
  public Task QueueAsync(Guid collectiveId) => ExecuteAsync(
    "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at) "
    + "SELECT gen_random_uuid(), @s, '__collective__', @e, 0, 1, 0, now() WHERE NOT EXISTS ("
    + "SELECT 1 FROM wh_perspective_events q WHERE q.event_id = @e AND q.perspective_name = '__collective__')",
    ("s", ((CollectiveEventBase)_collectives[collectiveId]).StreamId), ("e", collectiveId));

  /// <summary>
  /// Runs every flagged rewind, as the flagged-rewind drain does: each cursor whose status carries RewindRequired is rewound
  /// from its trigger, and the flag cleared as the drain's completion clears it. A return (a restore, a new generation, a
  /// wake) flags its record, and the catch-up runs inside this rewind (#3028 addendum A.7).
  /// </summary>
  /// <returns>How many rewinds ran.</returns>
  public async Task<int> DrainRewindsAsync() {
    var flagged = new List<(Guid Stream, string Perspective, Guid Trigger, bool Parked)>();
    await using (var connection = await _dataSource.OpenConnectionAsync()) {
      // A cursor an archive parked (a new generation resumes from it) is flagged where it is parked, and the worker that
      // resumes from it (wh_perspective_resume_cursors) rewinds first, then writes its own live cursor (#3028 H36).
      await using var command = new NpgsqlCommand(
        "SELECT stream_id, perspective_name, rewind_trigger_event_id, FALSE FROM wh_perspective_cursors "
        + "WHERE (status & 32) <> 0 AND rewind_trigger_event_id IS NOT NULL AND perspective_name = ANY(@p) "
        + "UNION ALL SELECT p.stream_id, p.perspective_name, (p.cursor_row ->> 'rewind_trigger_event_id')::uuid, TRUE "
        + "FROM wh_event_archive_cursors p JOIN wh_stream_lifecycle l ON l.stream_id = p.stream_id AND l.state = 'Active' "
        + "WHERE ((p.cursor_row ->> 'status')::int & 32) <> 0 AND p.cursor_row ->> 'rewind_trigger_event_id' IS NOT NULL "
        + "AND p.perspective_name = ANY(@p) AND NOT EXISTS (SELECT 1 FROM wh_perspective_cursors c "
        + "WHERE c.stream_id = p.stream_id AND c.perspective_name = p.perspective_name)", connection);
      command.Parameters.AddWithValue("p", new[] { ACCOUNTS, LEDGERS });
      await using var reader = await command.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        flagged.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetBoolean(3)));
      }
    }
    foreach (var (stream, perspective, trigger, parked) in flagged) {
      var completion = await RewindAsync(stream, trigger, perspective);
      if (parked) {
        // As the worker's completion does: the run's own live cursor, where the rewind folded through.
        _cursors[(stream, perspective)] = completion.LastEventId;
        await ExecuteAsync(
          "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at) "
          + "VALUES (@s, @p, @e, 0, NOW()) ON CONFLICT (stream_id, perspective_name) DO NOTHING",
          ("s", stream), ("p", perspective), ("e", completion.LastEventId));
        continue;
      }
      await ExecuteAsync(
        // As a completion does: a catch-up still pending keeps the flag and its trigger (#3028 A.7).
        "UPDATE wh_perspective_cursors SET status = CASE WHEN catch_up_pending THEN status ELSE status & ~32 END, "
        + "rewind_trigger_event_id = CASE WHEN catch_up_pending THEN rewind_trigger_event_id END, history_changed_at = NULL "
        + "WHERE stream_id = @s AND perspective_name = @p",
        ("s", stream), ("p", perspective));
    }
    return flagged.Count;
  }

  /// <summary>Rewinds a perspective's record from the latest snapshot before <paramref name="trigger"/>, as a flagged rewind does.</summary>
  public async Task<PerspectiveCursorCompletion> RewindAsync(Guid stream, Guid trigger, string perspective = ACCOUNTS) {
    await using var scope = Services.CreateAsyncScope();
    return await _runner(scope.ServiceProvider, perspective).RewindAndRunAsync(stream, perspective, trigger, CancellationToken.None);
  }

  /// <summary>
  /// Rebuilds a perspective's record from the stream's start through the rebuilder, reading the stream's archived history too
  /// (<see cref="RebuildArchivedData.IncludeAll"/>): the verdict compares live with the record its whole history makes.
  /// </summary>
  public async Task RebuildAsync(Guid stream, string perspective = ACCOUNTS) {
    var result = await RebuildResultAsync(stream, perspective);
    if (!result.Success) {
      throw new InvalidOperationException($"The rebuild of {stream} failed: {result.Error}");
    }
  }

  /// <summary>Rebuilds a record as <see cref="RebuildAsync"/> does, and returns what the rebuilder reported.</summary>
  public Task<RebuildResult> RebuildResultAsync(Guid stream, string perspective = ACCOUNTS) =>
    Services.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(
      perspective, [stream], new RebuildOrigin { ArchivedData = RebuildArchivedData.IncludeAll }, CancellationToken.None);

  /// <summary>
  /// Removes a stored event, as a removal does (a retired type's purge): a cursor resting on it moves to the event before
  /// it through the hand-on every removal shares, which also flags the rewind from there (#3028 I3).
  /// </summary>
  public async Task RemoveEventAsync(Guid stream, Guid eventId) {
    var order = await StreamOrderAsync(stream);
    var before = order.TakeWhile(e => e != eventId).LastOrDefault();
    await ExecuteAsync("SELECT _wh_hand_on_cursors(ARRAY[@e]::uuid[], ARRAY[@s]::uuid[], FALSE)", ("e", eventId), ("s", stream));
    foreach (var key in _cursors.Where(c => c.Value == eventId).Select(c => c.Key).ToList()) {
      _cursors[key] = before;
    }
    await ExecuteAsync("DELETE FROM wh_perspective_snapshots WHERE snapshot_event_id = @e", ("e", eventId));
    await ExecuteAsync("DELETE FROM wh_event_store WHERE event_id = @e", ("e", eventId));
  }

  /// <summary>Moves an event to a stream version of a scenario's choosing: a late arrival placed before events folded already.</summary>
  public Task PlaceAtVersionAsync(Guid eventId, long version) =>
    ExecuteAsync("UPDATE wh_event_store SET version = @v WHERE event_id = @e", ("v", version), ("e", eventId));

  /// <summary>Writes a snapshot of <paramref name="model"/> at <paramref name="atEvent"/>, as the runner writes one.</summary>
  public async Task SnapshotAsync(Guid stream, Guid atEvent, StampAccount model, long? collectivesThrough = null) {
    var typeInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<StampAccount>)
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(StampAccount));
    using var modelData = System.Text.Json.JsonSerializer.SerializeToDocument(model, typeInfo);
    using var data = SnapshotEnvelope.Wrap(modelData.RootElement, Whizbang.Core.Serialization.SerializationVersion.CURRENT);
    await new EFCorePerspectiveSnapshotStore(_dataSource)
      .CreateSnapshotAsync(stream, ACCOUNTS, atEvent, null, data, collectivesThrough);
  }

  // ===== Archive, eviction, policies =====

  /// <summary>Archives a stream whole.</summary>
  public async Task ArchiveWholeAsync(Guid stream) {
    var result = await Archive().WriteAsync(ArchiveBatch.WholeStream(stream));
    if (result.Status != ArchiveStatus.ARCHIVED) {
      throw new InvalidOperationException($"The archive of stream {stream} ended {result.Status}; the scenario's premise is broken.");
    }
  }

  /// <summary>Archives a stream's prefix through <paramref name="throughVersion"/>.</summary>
  public async Task ArchivePrefixAsync(Guid stream, long throughVersion) {
    var result = await Archive().WriteAsync(ArchiveBatch.Prefix(stream, throughVersion));
    if (result.Status != ArchiveStatus.ARCHIVED) {
      throw new InvalidOperationException($"The prefix archive of stream {stream} ended {result.Status}; the scenario's premise is broken.");
    }
  }

  /// <summary>Restores a stream archived whole.</summary>
  public async Task RestoreAsync(Guid stream) {
    var result = await Archive().RestoreAsync(stream);
    if (result.Status != ArchiveStatus.RESTORED) {
      throw new InvalidOperationException($"The restore of stream {stream} ended {result.Status}; the scenario's premise is broken.");
    }
  }

  /// <summary>
  /// Deletes a stream's archive as <c>wh_delete_stream_archive</c> does, without asking the collective-stream gate (#3028
  /// D8): the state an archive removed by hand, or before the gate existed, leaves, which a replay must still meet safely.
  /// </summary>
  public Task DeleteArchiveAroundTheGateAsync(Guid stream) => ExecuteAsync("""
    DELETE FROM wh_event_archive WHERE stream_id = @s;
    DELETE FROM wh_event_archive_cursors WHERE stream_id = @s;
    DELETE FROM wh_event_archive_rows WHERE stream_id = @s;
    UPDATE wh_stream_lifecycle SET archive_locator = NULL,
      archive_deleted_at = CASE WHEN archive_locator IS NOT NULL THEN NOW() ELSE archive_deleted_at END
    WHERE stream_id = @s
    """, ("s", stream));

  /// <summary>
  /// Brings a stream archived whole back and lets its record catch up: the restore, then (under <c>Drop</c>) the record
  /// folded again, then the flagged rewinds the return left.
  /// </summary>
  public async Task ReturnAsync(Guid stream, ArchivedStreamRowPolicy policy) {
    await RestoreAsync(stream);
    if (policy == ArchivedStreamRowPolicy.Drop) {
      await RefoldAllAsync(stream);
    }
    await DrainRewindsAsync();
  }

  /// <summary>
  /// Declares the account perspective's policy for rows of archived streams, with the registry row the archive step reads
  /// the table from.
  /// </summary>
  public async Task SetRowPolicyAsync(ArchivedStreamRowPolicy policy, string perspective = ACCOUNTS) {
    await _registerAsync(perspective);
    await using var connection = await _dataSource.OpenConnectionAsync();
    await RetentionSettingsWriter.WriteAsync(connection, "wh_settings", [ArchivedStreamRowPolicies.SettingFor([
      new KeyValuePair<string, ArchivedStreamRowPolicy>(perspective, policy)])], CancellationToken.None);
  }

  // The registry row a host writes at startup for the perspective's table, which the archive and eviction steps read the
  // table's perspectives and model from.
  private Task _registerAsync(string perspective) {
    var table = perspective == ACCOUNTS ? AccountTable : LedgerTable;
    var model = perspective == ACCOUNTS ? typeof(StampAccount).FullName : typeof(StampLedger).FullName;
    return ExecuteAsync("SELECT * FROM reconcile_perspective_registry(@p::jsonb, @svc)",
      ("p", $$"""[{"ClrTypeName":"{{model}}","TableName":"{{table}}","SchemaJson":{},"SchemaHash":"h","ServiceName":"stamping","PerspectiveName":"{{perspective}}"}]"""),
      ("svc", "stamping"));
  }

  /// <summary>Sets what an append to an archived stream of <paramref name="stream"/>'s type does.</summary>
  public async Task SetAppendPolicyAsync(Guid stream, AppendToArchivedPolicy policy) {
    var streamType = await ScalarAsync<string>("SELECT stream_type FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream));
    await ExecuteAsync("SELECT wh_sync_stream_type_policies(ARRAY[@t], ARRAY[@p])", ("t", streamType!), ("p", policy.ToString()));
  }

  /// <summary>
  /// Evicts the account record as row retention does: the record deleted with the companions an eviction removes (its
  /// cursors, and every snapshot but the latest, which the wake rebuilds it from).
  /// </summary>
  public async Task EvictAsync(Guid stream) {
    await _registerAsync(ACCOUNTS);
    await ExecuteAsync($"DELETE FROM {AccountTable} WHERE id = @s", ("s", stream));
    await ExecuteAsync("SELECT _wh_evict_perspective_row_companions(@t, ARRAY[@s]::uuid[])", ("t", AccountTable), ("s", stream));
    _cursors.Remove((stream, ACCOUNTS));
  }

  // ===== Held transactions =====

  /// <summary>Holds the account record of <paramref name="stream"/> (every life of it) with a row lock in an open transaction.</summary>
  public async Task<RowHold> HoldRowAsync(Guid stream) {
    var connection = await _dataSource.OpenConnectionAsync();
    var transaction = await connection.BeginTransactionAsync();
    await using (var command = new NpgsqlCommand($"SELECT id FROM {AccountTable} WHERE id = @s FOR UPDATE", connection, transaction)) {
      command.Parameters.AddWithValue("s", stream);
      await command.ExecuteNonQueryAsync();
    }
    return new RowHold(connection, transaction);
  }

  /// <summary>
  /// Waits for the server's own report that <paramref name="count"/> sessions of this database wait on a lock: the signal a
  /// statement blocked behind a held row cannot give itself. Bounded; a statement that finishes without waiting breaks
  /// the scenario's premise, and is reported as such.
  /// </summary>
  public async Task WaitForLockWaitersAsync(int count, params Task[] running) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(
      "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
    var guard = System.Diagnostics.Stopwatch.StartNew(); // review-checks:allow: a hang guard only; nothing waits on elapsed time or asserts it
    while (guard.Elapsed < TimeSpan.FromSeconds(60)) {
      if (running.FirstOrDefault(t => t.IsCompleted) is { } finished) {
        await finished;
        throw new InvalidOperationException("A statement finished without waiting on the held record; the scenario's premise is broken.");
      }
      if (Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) >= count) {
        return;
      }
    }
    throw new TimeoutException($"{count} sessions never waited on a lock within a minute.");
  }

  // ===== Reads =====

  /// <summary>Every record of the stream in the account table, ordered by key: the live one first, then deleted lives.</summary>
  public Task<IReadOnlyList<StoredLife>> LivesAsync(Guid stream, string perspective = ACCOUNTS) =>
    _livesAsync(perspective == ACCOUNTS ? AccountTable : LedgerTable, stream);

  /// <summary>The live account record's document, or null when the stream has none.</summary>
  public async Task<string?> RowAsync(Guid stream, string perspective = ACCOUNTS) =>
    (await LivesAsync(stream, perspective)).FirstOrDefault(l => l.DeletedId == Guid.Empty)?.Data;

  /// <summary>The live account record's version, which every write of it bumps once (the runner's, an apply's).</summary>
  public async Task<int> VersionAsync(Guid stream) =>
    await ScalarAsync<int>(
      $"SELECT version FROM {AccountTable} WHERE id = @s AND deleted_id = '00000000-0000-0000-0000-000000000000'", ("s", stream));

  /// <summary>One field of the live account record, as text.</summary>
  public Task<string?> FieldAsync(Guid stream, string field, string perspective = ACCOUNTS) =>
    ScalarAsync<string>(
      $"SELECT data->>'{field}' FROM {(perspective == ACCOUNTS ? AccountTable : LedgerTable)} WHERE id = @s AND deleted_id = '00000000-0000-0000-0000-000000000000'",
      ("s", stream));

  /// <summary>
  /// The record's stamps in stamp order, wherever they are kept: <c>wh_collective_stamps</c> for hot history and, once its
  /// anchors are archived, <c>wh_collective_stamps_archive</c> beside the archive (#3028 D4), joined to the apply records
  /// (#3028 section 7). Empty while the table does not exist.
  /// </summary>
  public async Task<IReadOnlyList<StampRow>> StampsAsync(Guid row) {
    if (!await TableExistsAsync("wh_collective_stamps")) {
      return [];
    }
    var archived = await TableExistsAsync("wh_collective_stamps_archive")
      ? " UNION ALL SELECT row_id, life_id, apply_id, seq, anchor_event_id FROM wh_collective_stamps_archive"
      : "";
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand($"""
      SELECT s.row_id, s.life_id, p.event_id, p.entry_key, s.seq, s.anchor_event_id
      FROM (SELECT row_id, life_id, apply_id, seq, anchor_event_id FROM wh_collective_stamps{archived}) s
      JOIN wh_collective_apply_progress p ON p.apply_id = s.apply_id
      WHERE s.row_id = @r ORDER BY s.seq
      """, connection);
    command.Parameters.AddWithValue("r", row);
    await using var reader = await command.ExecuteReaderAsync();
    var stamps = new List<StampRow>();
    while (await reader.ReadAsync()) {
      stamps.Add(new StampRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetInt64(4),
        await reader.IsDBNullAsync(5) ? null : reader.GetGuid(5)));
    }
    return stamps;
  }

  /// <summary>The stamps of <paramref name="collectiveId"/> on <paramref name="row"/>.</summary>
  public async Task<IReadOnlyList<StampRow>> StampsAsync(Guid row, Guid collectiveId) =>
    [.. (await StampsAsync(row)).Where(s => s.CollectiveId == collectiveId)];

  /// <summary>
  /// One column of a collective's apply records as text (#3028 addendum A.4: <c>options</c>, <c>coverage</c>,
  /// <c>options_fp</c>, <c>stamps</c>, ...); null while the column does not exist or no record has it.
  /// </summary>
  public async Task<string?> ApplyRecordAsync(Guid collectiveId, string column, string entryKeyLike = "%") {
    var exists = await ScalarAsync<long>(
      "SELECT count(*) FROM information_schema.columns WHERE table_name = 'wh_collective_apply_progress' AND column_name = @c",
      ("c", column));
    return exists == 0
      ? null
      : await ScalarAsync<string>(
        $"SELECT {column}::text FROM wh_collective_apply_progress WHERE event_id = @e AND entry_key LIKE @k ORDER BY entry_key LIMIT 1",
        ("e", collectiveId), ("k", entryKeyLike));
  }

  /// <summary>
  /// The seqs of the record's stamps in one table: <c>wh_collective_stamps</c> (hot) or <c>wh_collective_stamps_archive</c>
  /// (#3028 D4); empty while the table does not exist.
  /// </summary>
  public async Task<IReadOnlyList<long>> StampSeqsInAsync(string table, Guid row) {
    if (!await TableExistsAsync(table)) {
      return [];
    }
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand($"SELECT seq FROM {table} WHERE row_id = @r ORDER BY seq", connection);
    command.Parameters.AddWithValue("r", row);
    var seqs = new List<long>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      seqs.Add(reader.GetInt64(0));
    }
    return seqs;
  }

  /// <summary>How many absence records (#3028 addendum A.7) the record has; zero while the table does not exist.</summary>
  public async Task<long> AbsencesAsync(Guid row, bool openOnly = false) {
    if (!await TableExistsAsync("wh_collective_absences")) {
      return 0L;
    }
    var open = openOnly ? " AND returned_mark IS NULL" : "";
    return await ScalarAsync<long>("SELECT count(*) FROM wh_collective_absences WHERE row_id = @r" + open, ("r", row));
  }

  /// <summary>Whether a table exists in the database.</summary>
  public async Task<bool> TableExistsAsync(string table) =>
    await ScalarAsync<bool>(
      "SELECT EXISTS (SELECT 1 FROM pg_class WHERE relname = @t AND relkind IN ('r', 'p') AND pg_table_is_visible(oid))", ("t", table));

  /// <summary>The snapshot events of the stream's record in a perspective, in the order they were taken.</summary>
  public async Task<IReadOnlyList<Guid>> SnapshotEventsAsync(Guid stream, string perspective = ACCOUNTS) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(
      "SELECT snapshot_event_id FROM wh_perspective_snapshots WHERE stream_id = @s AND perspective_name = @p ORDER BY sequence_number, snapshot_event_id",
      connection);
    command.Parameters.AddWithValue("s", stream);
    command.Parameters.AddWithValue("p", perspective);
    await using var reader = await command.ExecuteReaderAsync();
    var events = new List<Guid>();
    while (await reader.ReadAsync()) {
      events.Add(reader.GetGuid(0));
    }
    return events;
  }

  /// <summary>The stream's stored events in stream order.</summary>
  public async Task<IReadOnlyList<Guid>> StreamOrderAsync(Guid stream) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand("SELECT event_id FROM wh_event_store WHERE stream_id = @s ORDER BY version", connection);
    command.Parameters.AddWithValue("s", stream);
    await using var reader = await command.ExecuteReaderAsync();
    var events = new List<Guid>();
    while (await reader.ReadAsync()) {
      events.Add(reader.GetGuid(0));
    }
    return events;
  }

  /// <summary>Takes the read-model verdict for the streams' account records.</summary>
  public Task<CollectiveVerdict> VerdictAsync(params Guid[] streams) => CollectiveVerdict.OfAsync(this, ACCOUNTS, streams);

  /// <summary>Takes the read-model verdict for the streams' records in <paramref name="perspective"/>.</summary>
  public Task<CollectiveVerdict> VerdictAsync(string perspective, params Guid[] streams) =>
    CollectiveVerdict.OfAsync(this, perspective, streams);

  /// <summary>
  /// One key of a collective's recorded options (#3028 addendum A.4), from the first of its apply records whose entry key
  /// matches; null while the column does not exist or the record has no such key.
  /// </summary>
  public async Task<string?> RecordedOptionAsync(Guid collectiveId, string key, string entryKeyLike = "%") {
    var exists = await ScalarAsync<long>(
      "SELECT count(*) FROM information_schema.columns WHERE table_name = 'wh_collective_apply_progress' AND column_name = 'options'");
    return exists == 0
      ? null
      : await ScalarAsync<string>(
        "SELECT options->>@key FROM wh_collective_apply_progress WHERE event_id = @e AND entry_key LIKE @k ORDER BY entry_key LIMIT 1",
        ("key", key), ("e", collectiveId), ("k", entryKeyLike));
  }

  /// <summary>Runs a statement.</summary>
  public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    await command.ExecuteNonQueryAsync();
  }

  /// <summary>Reads one value.</summary>
  public async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    var result = await command.ExecuteScalarAsync();
    return result is null or DBNull ? default : (T)result;
  }

  private async Task<IReadOnlyList<StoredLife>> _livesAsync(string table, Guid stream) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(
      $"SELECT deleted_id, deleted_at, data::text FROM {table} WHERE id = @id ORDER BY deleted_id", connection);
    command.Parameters.AddWithValue("id", stream);
    await using var reader = await command.ExecuteReaderAsync();
    var lives = new List<StoredLife>();
    while (await reader.ReadAsync()) {
      lives.Add(new StoredLife(reader.GetGuid(0), await reader.IsDBNullAsync(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
        reader.GetString(2)));
    }
    return lives;
  }

  private static IPerspectiveRunner _runner(IServiceProvider services, string perspective) =>
    services.GetRequiredService<IPerspectiveRunnerRegistry>().GetRunner(perspective, services)
      ?? throw new InvalidOperationException($"No runner is registered for {perspective}.");

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    await Services.DisposeAsync();
    await _dataSource.DisposeAsync();
    NpgsqlConnection.ClearPool(new NpgsqlConnection(ConnectionString));
    await Whizbang.Testing.Containers.PerTestDatabaseFactory.DropAsync(_databaseName);
  }

  private sealed class NoOpReceptorInvoker : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage,
        ILifecycleContext? context = null, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }
}

/// <summary>Registrations a scenario's release adds.</summary>
internal static class CollectiveHarnessServices {
  /// <summary>Applies collectives <paramref name="rows"/> rows a batch, so an apply passes rows one batch at a time.</summary>
  public static IServiceCollection AddCollectiveBatchSize(this IServiceCollection services, int rows) =>
    services.AddSingleton(new CollectiveDefaults { BatchSize = rows });

  /// <summary>The consumer's collective defaults (#3028 addendum A.3, layer 2 in code).</summary>
  public static IServiceCollection AddCollectiveDefaults(this IServiceCollection services, Action<CollectiveDefaults> configure) =>
    services.Configure(configure);
}

/// <summary>A row lock held in an open transaction; disposing it releases the lock.</summary>
internal sealed class RowHold(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable {
  /// <summary>Releases the lock.</summary>
  public async ValueTask DisposeAsync() {
    await transaction.RollbackAsync();
    await transaction.DisposeAsync();
    await connection.DisposeAsync();
  }
}

/// <summary>
/// The read-model verdict for collectives (#3028 section 8): at quiescence a stream's records as live application left
/// them equal the records a rewind from each of the stream's snapshots produces, and the records a rebuild produces.
/// Every record of the stream (its life key, when it was deleted, and its document) is compared.
/// </summary>
internal sealed class CollectiveVerdict {
  /// <summary>The records live application left, per stream.</summary>
  public Dictionary<Guid, IReadOnlyList<StoredLife>> Live { get; } = [];

  /// <summary>Each rewind's or rebuild's records that differ from live.</summary>
  public List<string> Differences { get; } = [];

  /// <summary>How many snapshots a rewind started from, over every stream.</summary>
  public int RewoundSnapshots { get; private set; }

  /// <summary>Whether every rewind and every rebuild produced the live records.</summary>
  public bool Converges => Differences.Count == 0;

  /// <summary>Takes the verdict: live, a rewind from each snapshot (triggered by the event after it), then a rebuild.</summary>
  public static async Task<CollectiveVerdict> OfAsync(CollectiveHarness harness, string perspective, IReadOnlyList<Guid> streams) {
    var verdict = new CollectiveVerdict();
    foreach (var stream in streams) {
      verdict.Live[stream] = await harness.LivesAsync(stream, perspective);
    }
    foreach (var stream in streams) {
      var order = await harness.StreamOrderAsync(stream);
      if (order.Count > 0) {
        // A rewind from the stream's start: a replay through the rewind path, whatever snapshots exist.
        await harness.RewindAsync(stream, order[0], perspective);
        verdict._compare(stream, $"rewind of {stream} from its start", await harness.LivesAsync(stream, perspective));
      }
      foreach (var snapshot in (await harness.SnapshotEventsAsync(stream, perspective)).Distinct()) {
        var at = order.ToList().IndexOf(snapshot);
        if (at < 0 || at == order.Count - 1) {
          continue;
        }
        await harness.RewindAsync(stream, order[at + 1], perspective);
        verdict.RewoundSnapshots++;
        verdict._compare(stream, $"rewind of {stream} from the snapshot at event {at + 1} of {order.Count}",
          await harness.LivesAsync(stream, perspective));
      }
      await harness.RebuildAsync(stream, perspective);
      verdict._compare(stream, $"rebuild of {stream}", await harness.LivesAsync(stream, perspective));
    }
    return verdict;
  }

  /// <summary>What the verdict found, for an assertion message.</summary>
  public override string ToString() =>
    "live: " + string.Join(" | ", Live.Select(l => $"{l.Key}: [{string.Join("; ", l.Value.Select(_describe))}]"))
      + $"; {RewoundSnapshots} rewind(s); differences: " + (Differences.Count == 0 ? "none" : string.Join(" | ", Differences));

  private void _compare(Guid stream, string what, IReadOnlyList<StoredLife> produced) {
    if (!produced.SequenceEqual(Live[stream])) {
      Differences.Add($"{what}: [{string.Join("; ", produced.Select(_describe))}]");
    }
  }

  private static string _describe(StoredLife life) => $"{life.DeletedId} {life.Data}";
}

/// <summary>
/// The operations later phases of #3028 add, named where a scenario calls them. Each fails with the phase that lands it,
/// so a scenario that reaches one is RED for that reason and nothing else; the phase replaces the body with the real call.
/// </summary>
internal static class CollectivePhases {
  /// <summary>
  /// P5: prunes stamps below each record's replay floor, refusing any above it (#3028 D4, bounds row 8): the maintenance
  /// step's batches of <paramref name="budget"/> stamps, run until its pass reaches the end.
  /// </summary>
  /// <returns>How many stamps it pruned.</returns>
  public static async Task<long> PruneStampsAsync(CollectiveHarness harness, int budget) =>
    (await new CollectiveStampPruneStep(NullLogger.Instance,
        new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero))).PruneAsync(
      harness.Services.GetRequiredService<PostgresArchiveConnection>(),
      new CollectiveDefaults { StampPruneBatchSize = budget, StampPruneMaxBatchesPerCycle = int.MaxValue },
      metrics: null, CancellationToken.None)).Pruned;

  /// <summary>
  /// P5: an operator purge of a collective's stream, refused while stamps or open absences depend on it (#3028 D8): the
  /// operator stream purge, unforced.
  /// </summary>
  public static async Task PurgeCollectiveStreamAsync(CollectiveHarness harness, Guid collectiveStream) {
    var request = new StreamPurgeRequest {
      StreamIds = [collectiveStream],
      RequestedBy = "convergence-harness",
      Reason = "#3028 D8 scenario",
    };
    _ = await new PostgresStreamPurger(harness.OpenConnectionAsync).PurgeAsync(request);
  }

  /// <summary>
  /// P7: the one-time legacy settling pass (#3028 D5), through the registered <see cref="ICollectiveLegacySettling"/>: a dry
  /// run returns the records whose stored value differs from the settled one, the pass the records it settled.
  /// </summary>
  public static async Task<long> SettleLegacyAsync(CollectiveHarness harness, bool dryRun) {
    var result = await harness.Services.GetRequiredService<ICollectiveLegacySettling>().SettleAsync(typeof(StampAccount), dryRun);
    return dryRun ? result.Differing : result.SettledRows;
  }

  /// <summary>
  /// Makes every recorded apply one an earlier release recorded (#3028 I6): no stamps, and no stamping state, model, tenant,
  /// options or fingerprints on its record.
  /// </summary>
  public static async Task MakeLegacyAsync(CollectiveHarness harness) {
    await harness.ExecuteAsync("DELETE FROM wh_collective_stamps");
    await harness.ExecuteAsync(
      "UPDATE wh_collective_apply_progress SET stamped = FALSE, stamps = 0, stamped_through_id = NULL, model_key = NULL, tenant = NULL, "
      + "coverage = NULL, options = NULL, options_fp = NULL, predicate_fp = NULL, setters_fp = NULL");
  }

  /// <summary>P6: the recapture of <paramref name="applies"/> (#3028 addendum A.6), through the registered <see cref="ICollectiveRecapture"/>.</summary>
  public static Task<CollectiveRecaptureResult> RecaptureAsync(
      CollectiveHarness harness, IReadOnlyList<Guid>? applies, bool dryRun) =>
    harness.Services.GetService<ICollectiveRecapture>() is { } recapture
      ? recapture.RunAsync(typeof(StampAccount), applies, dryRun)
      : throw new NotImplementedException("#3028 P6: no ICollectiveRecapture is registered; recapture does not exist yet.");

  /// <summary>
  /// P3: marks a record's history changed at <paramref name="atEvent"/> and runs the rewinds it flags, as a late event's
  /// flag does: every cursor of the stream is flagged with the event as its trigger and its change point (#3028 I3).
  /// </summary>
  public static async Task HistoryChangedAsync(CollectiveHarness harness, Guid stream, Guid atEvent) {
    await harness.ExecuteAsync(
      "UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = @e, history_changed_at = @e WHERE stream_id = @s",
      ("s", stream), ("e", atEvent));
    _ = await harness.DrainRewindsAsync();
  }
}
