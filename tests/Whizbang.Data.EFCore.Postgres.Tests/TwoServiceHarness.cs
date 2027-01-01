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
using NpgsqlTypes;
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

/// <summary>The audit a cycle runs.</summary>
internal enum TwoServiceAudit {
  /// <summary>The steady-state audit: a windowed type-level manifest from the consumer's seal, drill-down and repair.</summary>
  TypesWindowed,
  /// <summary>The table-driven type-level manifest (no window), drill-down and repair.</summary>
  TypesTable,
  /// <summary>A stream-level manifest straight away, and repair.</summary>
  Streams,
}

/// <summary>An event the origin emits: its stream, type, flags, superseding key and payload (JSON), optionally its own id and
/// the tenant it is written under (its scope's <c>t</c>; null writes it tenantless).</summary>
internal readonly record struct TwoServiceEmit(Guid Stream, string Type, int Flags, string? Key, string Payload, Guid? Id = null,
    string? Tenant = null);

/// <summary>Which way a message on the wire between the two services travels.</summary>
internal enum TwoServiceWireDirection {
  /// <summary>From the consumer to the origin.</summary>
  ToOrigin,

  /// <summary>From the origin to the consumer.</summary>
  ToConsumer,
}

/// <summary>
/// #3010: one message the wire is about to hand to the other service: its direction and its kind (the message type's simple
/// name). A <see cref="TwoServiceHarness.Interceptor"/> sees it first.
/// </summary>
internal readonly record struct TwoServiceWireHop(TwoServiceWireDirection Direction, string Kind);

/// <summary>
/// #3010: the release a side's instances run, as the wire and the store see it. <see cref="Current"/> is this build.
/// <see cref="BeforeTheRound"/> is the release before the integrity convergence round (develop at the round's merge base):
/// derived from the round's diff of the wire messages, the heartbeat and the engine's steps, it answers origin positions
/// without their stream version or the origin's id of a placed child (#2994, #2991), ignores both when it receives them,
/// writes no stream order marker in its heartbeat, and runs no stream order gate (#2994).
/// </summary>
internal enum TwoServiceRelease {
  /// <summary>This build.</summary>
  Current,

  /// <summary>The release before the integrity convergence round.</summary>
  BeforeTheRound,

  /// <summary>
  /// #3169: a release before migrations 1191 and 1192, which cannot place a composite child it holds under another id: it
  /// answers as <see cref="BeforeTheRound"/> does, and answers unknown every asked child it could place only by
  /// correspondence (#2962, #2991), which a later release answers with a position and its own id (#3076).
  /// </summary>
  BeforeCompositeChildPlacement,

  /// <summary>
  /// #3264: a release before #3242 (round 16), which names composite child ids (integrity level 1) and answers stream
  /// versions, but cannot set aside a legacy child the asker also holds under the origin's own id (a twin): under a prefix
  /// whose held set holds a twin the correspondence fails, so it answers unknown every child of that prefix it would place.
  /// </summary>
  BeforeTwinSetAside,

  /// <summary>
  /// #3345: the release before an origin says which of the events it does not hold it purged with their stream: it ignores
  /// where the asker holds an event (<see cref="RequestOriginPositions.HeldPositions"/>) and answers every such event unknown
  /// with nothing more (<see cref="OriginPositionsAnswer.Purged"/> null).
  /// </summary>
  BeforePurgedAnswer,
}

/// <summary>One side's store.</summary>
internal sealed record TwoServiceStore(string Name, string ConnectionString, DbContextOptions<WorkCoordinationDbContext> Options);

/// <summary>What the wire has carried so far: repair requests the consumer sent, divergence reports it raised, events the
/// origin redelivered, and redelivered events the consumer stored.</summary>
internal readonly record struct TwoServiceTally(int RepairRequests, int Reports, int Redelivered, int Restored);

/// <summary>
/// Two services over two real Postgres stores and the real integrity receptors between them: an ORIGIN that emits events
/// through its outbox emit chain, and a CONSUMER that receives them through its inbox and the claim's emit chain. The
/// consumer is the test's own store, so a perspective pipeline composed over it sees what the wire stored. Every cycle
/// is pumped until both sides are quiet; nothing waits on a clock.
/// </summary>
/// <remarks>Taken from the cleanup-and-integrity matrix's two-store harness (#2342); the two are to be merged into one.</remarks>
internal sealed partial class TwoServiceHarness : IAsyncDisposable {
  public const string ORIGIN_NAME = "origin-svc";
  public const string CONSUMER_NAME = "consumer-svc";
  public const string ORIGIN_REQUEST_TOPIC = "origin.requests";
  public const string CONSUMER_TOPIC = "consumer.inbox";
  public const int FLAG_SUPERSEDING = 128;

  private static readonly DateTimeOffset _t0 = new(2025, 6, 1, 12, 0, 0, TimeSpan.Zero);

  private readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();
  private readonly IntegrityWireTransport _originTransport = new();
  private readonly IntegrityWireTransport _consumerTransport = new();
  private readonly IntegrityWireDispatcher _consumerDispatcher = new();
  private readonly IntegrityWireDispatcher _originDispatcher = new();
  private int _processedOriginEvents;
  private IntegrityCheckpointReceptor _consumerCheckpointReceptor = null!;
  // #3010: the consumer's audit worker lives as long as its process, as a host's does: it counts its cycles, and the opt-in
  // checks come due on every Nth of them. A restart starts a new one.
  private (StreamIntegrityOptions Options, IntegrityAuditWorker Worker)? _consumerAuditWorker;
  private IntegrityCheckpointWorker? _originCheckpointWorker;
  private IntegrityGapTracker _consumerTracker = new();
  private readonly List<Guid> _restored = [];
  private readonly List<Guid> _redelivered = [];
  private readonly Dictionary<Guid, (TwoServiceEmit Emit, long Seq, long Version)> _emitted = [];
  private readonly Dictionary<string, EventFlags> _markers;
  private string _originDbName = "";
  private NpgsqlDataSource? _originDataSource;
  private ServiceProvider? _originProvider;
  private ServiceProvider? _consumerProvider;
  private IntegrityManifestRequestReceptor _originRequestReceptor = null!;
  private RedeliveryRequestReceptor _originRedeliveryReceptor = null!;
  private RequestOriginPositionsReceptor _originPositionsReceptor = null!;
  private OriginPositionsAnswerReceptor _consumerPositionsReceptor = null!;
  private BackfillWindowAnswerReceptor _consumerWindowAnswerReceptor = null!;
  private IntegrityManifestReceptor _consumerManifestReceptor = null!;
  private int _processedOrigin;
  private int _processedConsumer;
  private DateTimeOffset _clock = _t0;
  private TimeProvider? _consumerClock;
  private Func<ServiceProvider>? _buildConsumer;
  private Func<ServiceProvider>? _buildOrigin;
  private ILoggerFactory _loggers = NullLoggerFactory.Instance;
  private TwoServiceEngine _engine = new();
  private readonly Dictionary<object, object> _originDeferring = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<object, object> _consumerDeferring = new(ReferenceEqualityComparer.Instance);
  private readonly List<Guid> _dispatchableRedeliveries = [];
  private bool _originBuilt;
  private bool _consumerBuilt;
  private readonly Dictionary<string, Convergence.ConvergenceObjectStore> _objectStores = new(StringComparer.Ordinal);

  private TwoServiceHarness(Dictionary<string, EventFlags> markers) => _markers = markers;

  public TwoServiceStore Origin { get; private set; } = null!;

  /// <summary>The integrity options both sides run with.</summary>
  public StreamIntegrityOptions Options { get; private set; } = null!;
  public TwoServiceStore Consumer { get; private set; } = null!;
  public Guid OriginId { get; private set; }

  /// <summary>The consumer's own service id, which the origin's store records as the origin of what it received from it.</summary>
  public Guid ConsumerId { get; private set; }

  /// <summary>Provisions the origin's store beside the consumer's and wires the real receptors between them.</summary>
  /// <param name="consumerConnectionString">The consumer's store: the test's own.</param>
  /// <param name="consumerOptions">Its context options.</param>
  /// <param name="markers">The flags the consumer's catalog declares, by CLR type name (the part before the comma).</param>
  /// <param name="consumedEventTypes">What the consumer's audit says it consumes (#2349); null keeps the permissive
  /// registry's list.</param>
  /// <param name="consumerClock">The clock the consumer's audit worker runs on; null leaves the system clock.</param>
  /// <param name="originRules">The origin's eligibility rules (#2362); null knows no type, so it compares versions only.</param>
  /// <param name="consumerRules">The consumer's eligibility rules; null knows no type.</param>
  /// <param name="loggerFactory">#3010: what the receptors, workers and steps log to; null logs nothing.</param>
  /// <param name="loadStores">#3010: fills the two stores (origin, consumer) before the services are built over them, as a
  /// convergence snapshot is loaded; null leaves them as migrated.</param>
  /// <param name="engine">#3010: how much of the engine both services run; null runs the receptors and workers only.</param>
  public static async Task<TwoServiceHarness> CreateAsync(
      string consumerConnectionString, DbContextOptions<WorkCoordinationDbContext> consumerOptions,
      Dictionary<string, EventFlags> markers, IReadOnlyList<string>? consumedEventTypes = null, TimeProvider? consumerClock = null,
      IRuleFingerprintSource? originRules = null, IRuleFingerprintSource? consumerRules = null, bool repairDrainEnabled = false,
      StreamIntegrityMetrics? consumerMetrics = null, Action<StreamIntegrityOptions>? configure = null,
      int? originMaxEventsPerRequest = null, ILoggerFactory? loggerFactory = null,
      Func<TwoServiceStore, TwoServiceStore, Task>? loadStores = null, TwoServiceEngine? engine = null) {
    var originDbName = (await EFCoreSchemaTemplate.CreateDatabaseAsync("origin")).Name;
    var h = new TwoServiceHarness(markers) {
      Consumer = new TwoServiceStore("consumer", consumerConnectionString, consumerOptions),
      _originDbName = originDbName,
      _consumerClock = consumerClock,
      _loggers = loggerFactory ?? NullLoggerFactory.Instance,
      _engine = engine ?? new TwoServiceEngine(),
    };
    var cs = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = originDbName,
      Timezone = "UTC",
      IncludeErrorDetail = true,
    }.ConnectionString;
    (h._originDataSource, var originOptions) = EFCoreTestBase.CreateContextOptions(cs);
    h.Origin = new TwoServiceStore("origin", cs, originOptions);
    // #3010: a snapshot is loaded before the services read who they are, so they are the services the snapshot holds.
    if (loadStores is not null) {
      await loadStores(h.Origin, h.Consumer);
    }
    h.OriginId = await h._localServiceIdAsync(h.Origin);
    h.ConsumerId = await h._localServiceIdAsync(h.Consumer);

    var both = new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.AutoRepairCapped,
      AuditSettleWindowMinutes = 0,
      // Every cycle is news: no cooldown and no backoff hide a divergence or a repeated repair.
      DivergenceReportCooldownMinutes = 0,
      RepairRequestBackoffSeconds = 0,
      MaxRepairAttemptsPerBucket = 1000,
      PublishReportEvents = true,
      // The compare dispatches its repairs inline, so a cycle is one audit; with the drain on (the default in a real
      // service), the audit records its deficits and RunConsumerDrainAsync sends them.
      RepairDrainEnabled = repairDrainEnabled,
      RepairDrainRatePerSecond = 1000,
    };
    configure?.Invoke(both);
    h.Options = both;
    h._buildOrigin = () => h._buildProvider(h.Origin, h._originTransport, h._originDispatcher, ORIGIN_NAME, both, tracker: null,
      clock: h._engine.OriginClock, rules: originRules,
      pump: originMaxEventsPerRequest is int cap ? new RedeliveryPumpOptions { MaxEventsPerRequest = cap } : null,
      ownedDomains: h._engine.OriginOwnedDomains);
    h._originProvider = h._buildOrigin();
    h._consumerTracker.RecordCheckpoint(h.OriginId, ORIGIN_NAME, DateTimeOffset.UnixEpoch, ORIGIN_REQUEST_TOPIC);
    h._buildConsumer = () => h._buildProvider(h.Consumer, h._consumerTransport, h._consumerDispatcher, CONSUMER_NAME, both, h._consumerTracker,
      consumedEventTypes, consumerClock, consumerRules, consumerMetrics);
    h._consumerProvider = h._buildConsumer();
    h._makeOriginReceptors();
    h._makeConsumerReceptors();
    return h;
  }

  /// <summary>
  /// #2377: the consumer restarts. Its services, and with them its pair guard, are built again over the same store, so
  /// whatever the guard knew in memory is gone and only what the store kept carries over. #3010: every receptor, the audit
  /// worker and the delivery registry are new too, as a new process has them; deliveries the old process recorded and did
  /// not handle are handled by the new one.
  /// </summary>
  /// <param name="forgetGaps">#3497: the new process starts with an empty gap tracker, as a deployed one does, and knows its
  /// origins and pending gaps only from what the store kept; otherwise the harness keeps the tracker, which knows the origin
  /// before any checkpoint arrived.</param>
  public async Task RestartConsumerAsync(bool forgetGaps = false) {
    await _consumerProvider!.DisposeAsync();
    if (forgetGaps) {
      _consumerTracker = new IntegrityGapTracker();
    }
    _consumerProvider = _buildConsumer!();
    _consumerAuditWorker = null;
    _makeConsumerReceptors();
  }

  /// <summary>
  /// #3010: the origin restarts (or is redeployed with the same build): its services are built again over the same store, so
  /// its receptors' and checkpoint worker's memory is gone and only what its store kept carries over. Deliveries the old
  /// process recorded and did not handle are handled by the new one.
  /// </summary>
  public async Task RestartOriginAsync() {
    await _originProvider!.DisposeAsync();
    _originProvider = _buildOrigin!();
    _originCheckpointWorker = null;
    _makeOriginReceptors();
    // #3067: a restarted origin says hello again when its instance takes the maintainer role.
    await SayOriginHelloAsync();
  }

  /// <summary>
  /// #3067: the origin's addressed-delivery hello, said when it starts and when an instance of it takes the maintainer role,
  /// as the consumer's handshake records it: the integrity capability the origin's release announces, written through the
  /// consumer's directory store (<see cref="Whizbang.Data.Postgres.Addressing.PgConsumerDirectoryStore"/>), as the
  /// handshake writes it. A release before the round announces none. The handshake itself, and its wire, are the addressed
  /// delivery's tests'; the harness runs no broker topic for it.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  public Task SayOriginHelloAsync(CancellationToken cancellationToken = default) =>
    new Whizbang.Data.Postgres.Addressing.PgConsumerDirectoryStore(
        Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Notifications.WhizbangNotificationOptions()),
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
        new Whizbang.Data.Postgres.Notifications.DriverConnectionStringFallback(Consumer.ConnectionString))
      .RecordIntegrityLevelAsync(ORIGIN_NAME, OriginRelease switch {
        TwoServiceRelease.Current or TwoServiceRelease.BeforePurgedAnswer => Whizbang.Core.Addressing.IntegrityCapability.MAX,
        TwoServiceRelease.BeforeTwinSetAside => Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS,
        _ => Whizbang.Core.Addressing.IntegrityCapability.NONE,
      }, cancellationToken);

  /// <summary>How many times each side has restarted (#3010).</summary>
  public (int Origin, int Consumer) Restarts { get; private set; }

  private void _makeOriginReceptors() {
    var scopes = _originProvider!.GetRequiredService<IServiceScopeFactory>();
    _originRequestReceptor = new IntegrityManifestRequestReceptor(scopes, _loggers.CreateLogger<IntegrityManifestRequestReceptor>());
    _originRedeliveryReceptor = new RedeliveryRequestReceptor(scopes, _loggers.CreateLogger<RedeliveryRequestReceptor>());
    _originPositionsReceptor = new RequestOriginPositionsReceptor(scopes, _loggers.CreateLogger<RequestOriginPositionsReceptor>());
    _originDeferring.Clear();
    if (_engine.DeferDeliveries) {
      // A host registers every integrity receptor at startup, so a delivery an earlier process recorded finds its handler.
      _ = _toOrigin<RequestIntegrityManifest>(_originRequestReceptor);
      _ = _toOrigin<RequestRedeliveryCommand>(_originRedeliveryReceptor);
      _ = _toOrigin<RequestOriginPositions>(_originPositionsReceptor);
    }
    Restarts = Restarts with { Origin = Restarts.Origin + (_originBuilt ? 1 : 0) };
    _originBuilt = true;
  }

  private void _makeConsumerReceptors() {
    var scopes = _consumerProvider!.GetRequiredService<IServiceScopeFactory>();
    _consumerManifestReceptor = new IntegrityManifestReceptor(scopes, _loggers.CreateLogger<IntegrityManifestReceptor>());
    _consumerPositionsReceptor = new OriginPositionsAnswerReceptor(scopes, _loggers.CreateLogger<OriginPositionsAnswerReceptor>());
    _consumerWindowAnswerReceptor = new BackfillWindowAnswerReceptor(scopes, _loggers.CreateLogger<BackfillWindowAnswerReceptor>());
    _consumerCheckpointReceptor = new IntegrityCheckpointReceptor(scopes, _loggers.CreateLogger<IntegrityCheckpointReceptor>());
    _consumerDeferring.Clear();
    if (_engine.DeferDeliveries) {
      _ = _toConsumer<IntegrityManifest>(_consumerManifestReceptor);
      _ = _toConsumer<OriginPositionsAnswer>(_consumerPositionsReceptor);
      _ = _toConsumer<BackfillWindowAnswer>(_consumerWindowAnswerReceptor);
      _ = _toConsumer<IntegrityCheckpoint>(_consumerCheckpointReceptor);
    }
    Restarts = Restarts with { Consumer = Restarts.Consumer + (_consumerBuilt ? 1 : 0) };
    _consumerBuilt = true;
  }

  public async ValueTask DisposeAsync() {
    if (_originProvider is not null) {
      await _originProvider.DisposeAsync();
    }
    if (_consumerProvider is not null) {
      await _consumerProvider.DisposeAsync();
    }
    if (_originDataSource is not null) {
      await _originDataSource.DisposeAsync();
    }
    if (_originDbName.Length > 0) {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(Origin.ConnectionString));
      await PerTestDatabaseFactory.DropAsync(_originDbName);
    }
  }

  // ----- writing -----

  /// <summary>Emits the events on the origin through the outbox emit chain, as one batch, then stamps their commit
  /// sequences. Ids are ordered, so a later event is also the newer one by id and by the origin's sequence, unless an
  /// event names its own id (a derived one, which sorts at its cause).</summary>
  public async Task<Guid[]> EmitAsync(params TwoServiceEmit[] events) {
    var ids = await _emitOnAsync(Origin, events);
    await using var conn = await _openAsync(Origin);
    for (var i = 0; i < events.Length; i++) {
      var seq = await _scalarAsync(conn, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", ids[i]));
      var version = await _scalarAsync(conn, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", ids[i]));
      _emitted[ids[i]] = (events[i], seq, version);
    }
    return ids;
  }

  /// <summary>
  /// Events the CONSUMER writes itself (its own lane, no origin) through its own outbox emit chain, as a service that
  /// appends an audit event of its own to a stream for each event it receives on it, so the consumer numbers the stream
  /// differently from the origin. Returns the ids.
  /// </summary>
  public Task<Guid[]> EmitOnConsumerAsync(params TwoServiceEmit[] events) => _emitOnAsync(Consumer, events);

  private async Task<Guid[]> _emitOnAsync(TwoServiceStore store, TwoServiceEmit[] events) {
    Guid[] minted = [.. Enumerable.Range(0, events.Length).Select(_ => (Guid)TrackedGuid.New()).Order()];
    Guid[] ids = [.. events.Select((e, i) => e.Id ?? minted[i])];
    _clock = _clock.AddMinutes(1);
    await using var conn = await _openAsync(store);
    var instanceId = (Guid)TrackedGuid.New();
    var name = store == Origin ? ORIGIN_NAME : CONSUMER_NAME;
    object writer = _engine.WriterHops ? name : DBNull.Value;
    for (var i = 0; i < events.Length; i++) {
      await _executeAsync(conn, """
        INSERT INTO wh_outbox
          (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
           status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
        VALUES
          (@id, 'two-service-topic', @type, 'env',
           jsonb_build_object('p', @payload::jsonb) || CASE WHEN @writer::text IS NULL THEN '{}'::jsonb
             ELSE jsonb_build_object('h', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', @writer::text)))) END,
           CASE WHEN @key::text IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('sk', @key::text) END,
           CASE WHEN @tenant::text IS NULL THEN NULL ELSE jsonb_build_object('t', @tenant::text) END,
           1, 0, @inst, @lease, 0, @sid, true, @flags, @now)
        """,
        ("id", ids[i]), ("type", events[i].Type), ("payload", events[i].Payload), ("key", (object?)events[i].Key ?? DBNull.Value),
        ("inst", instanceId), ("lease", _clock.AddMinutes(5)), ("sid", events[i].Stream), ("flags", events[i].Flags), ("now", _clock),
        ("writer", writer), ("tenant", (object?)events[i].Tenant ?? DBNull.Value));
    }
    await using (var emit = conn.CreateCommand()) {
      emit.CommandText = "SELECT _emit_event_store_chain(@ids, @inst, @lease, @now, 10000)";
      emit.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
      emit.Parameters.AddWithValue("inst", instanceId);
      emit.Parameters.AddWithValue("lease", _clock.AddMinutes(5));
      emit.Parameters.AddWithValue("now", _clock);
      _ = await emit.ExecuteScalarAsync();
    }
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    return ids;
  }

  /// <summary>Delivers emitted events to the consumer live, in the order given: through its inbox, with the key and flags
  /// the wire carries and the origin's identity. <paramref name="withSequence"/> false delivers them without the origin's
  /// commit sequence (zero on the wire), as an origin that does not stamp one sends them (held without a sequence). Returns the ids
  /// stored. <paramref name="withStreamVersion"/> true also carries the version the origin appended each event at
  /// (#2800), as a live delivery from a current origin does.</summary>
  public async Task<List<Guid>> DeliverAsync(IReadOnlyList<Guid> ids, bool withSequence = true, bool withStreamVersion = false) {
    var stored = new List<Guid>();
    foreach (var id in ids) {
      var (e, seq, version) = _emitted[id];
      stored.AddRange(await _storeOnConsumerAsync(
        [_inboxRow(id, e, withSequence ? seq : 0, restoreIfMissing: false, withStreamVersion ? version : null)]));
    }
    return stored;
  }

  /// <summary>
  /// #3216: delivers emitted events to the consumer as the children of one ordinary composite the origin published, through
  /// the receiver's real expansion (<see cref="CompositeInboxFanout.TryExpand"/>): each child is stored with no origin
  /// position (the composite carries none), the fan-out flag, and the lineage hop naming the composite. The events must have
  /// been emitted under the ids the expansion derives, <see cref="CompositeChildIdentity.ForChild(Guid, int, string)"/> of
  /// the composite, their ordinal and their type, as the origin's own fan-out stores them. Returns the ids stored.
  /// <paramref name="withOriginPositions"/> true sends the composite as a producer of this release does: carrying each
  /// child's commit sequence and stream version, read from the origin's store by the producer's own lookup
  /// (<see cref="PostgresCompositeChildPositions"/>).
  /// </summary>
  public async Task<List<Guid>> DeliverAsCompositeChildrenAsync(Guid compositeId, IReadOnlyList<Guid> ids, bool withOriginPositions = false) {
    var children = ids.Select(id => _emitted[id].Emit).ToList();
    List<JsonElement> payloads = [.. children.Select(e => JsonElement.Parse(e.Payload))];
    var composite = new TwoServiceOrdinaryComposite(payloads, [.. children.Select(e => e.Type)], [.. children.Select(e => e.Stream)]);
    List<long>? sequences = null;
    List<long>? versions = null;
    if (withOriginPositions) {
      var lookup = new PostgresCompositeChildPositions(new PostgresArchiveConnection(async _ => await _openAsync(Origin), Schema: null));
      var positions = await lookup.PositionsOfAsync(ids);
      sequences = [.. ids.Select(id => positions.TryGetValue(id, out var p) ? p.CommitSequence : 0)];
      versions = [.. ids.Select(id => positions.TryGetValue(id, out var p) ? p.StreamVersion : 0)];
    }
    var source = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(compositeId),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      SourceServiceId = OriginId,
      InnerSourceCommitSequences = sequences,
      InnerSourceStreamVersions = versions,
    };
    await using var scope = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(_json))
      .BuildServiceProvider();
    var expanded = CompositeInboxFanout.TryExpand(composite, source, scope);
    if (expanded.Outcome != CompositeInboxFanout.FanoutOutcome.Expanded
        || !expanded.Children.Select(c => c.MessageId).SequenceEqual(ids)) {
      throw new InvalidOperationException(
        $"the expansion derived {string.Join(", ", expanded.Children.Select(c => c.MessageId))} ({expanded.Outcome}), not the emitted ids");
    }
    return await _storeOnConsumerAsync([.. expanded.Children]);
  }

  /// <summary>
  /// #3010: delivers emitted events to the consumer as <see cref="DeliverAsync"/> does, in batches of
  /// <paramref name="batch"/> through one inbox store and one claim pass each, as a busy consumer receives them. Returns the
  /// ids stored.
  /// </summary>
  public async Task<List<Guid>> DeliverInBatchesAsync(IReadOnlyList<Guid> ids, bool withSequence = true, bool withStreamVersion = false,
      int batch = 500) {
    var stored = new List<Guid>();
    foreach (var chunk in ids.Chunk(Math.Max(1, batch))) {
      stored.AddRange(await _storeOnConsumerAsync([.. chunk.Select(id => {
        var (e, seq, version) = _emitted[id];
        return _inboxRow(id, e, withSequence ? seq : 0, restoreIfMissing: false, withStreamVersion ? version : null);
      })]));
    }
    return stored;
  }

  /// <summary>
  /// #3044: emitted events reach the consumer's inbox through its store (the deduplication row and the inbox row, in one
  /// transaction, as every arrival) and no claim takes them: they wait in the inbox, unleased, unstored.
  /// </summary>
  public async Task DeliverToTheInboxWithoutClaimingAsync(IReadOnlyList<Guid> ids, bool withSequence = true, bool withStreamVersion = true) {
    _clock = _clock.AddMinutes(1);
    await using var ctx = new WorkCoordinationDbContext(Consumer.Options);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json);
    await coordinator.StoreInboxMessagesAsync([.. ids.Select(id => {
      var (e, seq, version) = _emitted[id];
      return _inboxRow(id, e, withSequence ? seq : 0, restoreIfMissing: false, withStreamVersion ? version : null);
    })], partitionCount: 100);
  }

  /// <summary>
  /// #2962: delivers an emitted event to the consumer under another id, as a receiver that derived its own id for a
  /// composite's child before #2266 holds the origin's event. <paramref name="withSequence"/> false delivers it without the
  /// origin's commit sequence, as such a child was held. <paramref name="payload"/>, when given, is the body the receiver
  /// stored in place of the origin's (#3242). Returns the ids stored.
  /// </summary>
  public Task<List<Guid>> DeliverUnderAsync(Guid emitted, Guid storedAs, bool withSequence = true, string? payload = null) {
    var (e, seq, _) = _emitted[emitted];
    // #3242: a receiver that derived the event itself stored the body it rendered, not the origin's.
    var stored = payload is null ? e : e with { Payload = payload };
    return _storeOnConsumerAsync([_inboxRow(storedAs, stored, withSequence ? seq : 0, restoreIfMissing: false)]);
  }

  private InboxMessage _inboxRow(Guid id, TwoServiceEmit e, long seq, bool restoreIfMissing, long? streamVersion = null) {
    using var payload = JsonDocument.Parse(e.Payload);
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(id),
      Payload = payload.RootElement.Clone(),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      SourceServiceId = OriginId,
      SourceCommitSequence = seq,
      SourceStreamVersion = streamVersion,
    };
    return new InboxMessage {
      MessageId = id,
      HandlerName = "TwoServiceHandler",
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = e.Type,
      StreamId = e.Stream,
      IsEvent = true,
      Flags = (EventFlags)e.Flags,
      Scope = e.Tenant is null ? null : new Whizbang.Core.Lenses.PerspectiveScope { TenantId = e.Tenant },
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [], SupersedingKey = e.Key },
      SourceServiceId = OriginId,
      SourceCommitSequence = seq,
      SourceStreamVersion = streamVersion,
      RestoreIfMissing = restoreIfMissing,
    };
  }

  /// <summary>Stores rows in the consumer's inbox and runs the claim's emit chain over them; returns the ids that reached
  /// the event store.</summary>
  private async Task<List<Guid>> _storeOnConsumerAsync(InboxMessage[] rows, Func<Task>? afterInbox = null) {
    if (rows.Length == 0) {
      // #3052: a bundle that carries no event is still committed and reconciled, as the inbox worker commits an empty
      // composite and reconciles it: an answer that names what it cannot bring (#2703, #3052) arrives that way.
      if (afterInbox is not null) {
        await afterInbox();
      }
      return [];
    }
    _clock = _clock.AddMinutes(1);
    await using var ctx = new WorkCoordinationDbContext(Consumer.Options);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json);
    await coordinator.StoreInboxMessagesAsync(rows, partitionCount: 100);
    if (afterInbox is not null) {
      await afterInbox();
    }
    await using var conn = await _openAsync(Consumer);
    Guid[] ids = [.. rows.Select(r => r.MessageId)];
    if (afterInbox is not null) {
      _dispatchableRedeliveries.AddRange(await _dispatchableAlreadyStoredAsync(conn, ids));
    }
    var before = await _idsPresentAsync(conn, ids);
    var instanceId = (Guid)TrackedGuid.New();
    await _executeAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      ("inst", instanceId), ("ids", ids));
    await _executeAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', @now, 4)",
      ("inst", instanceId), ("now", _clock));
    // Settled inbox rows leave, so a later redelivery of the same id is judged by the event store, as in production.
    await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    var after = await _idsPresentAsync(conn, ids);
    return [.. after.Except(before)];
  }

  /// <summary>
  /// Of <paramref name="ids"/>, the inbox rows the store took as dispatchable work (unprocessed) for an event its event
  /// store or its archive already holds, in id order.
  /// </summary>
  private static async Task<List<Guid>> _dispatchableAlreadyStoredAsync(NpgsqlConnection conn, Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT s.message_id
      FROM wh_inbox_state s
      JOIN wh_inbox i ON i.message_id = s.message_id
      WHERE s.message_id = ANY(@ids)
        AND s.processed_at IS NULL
        -- #3044: an event the consumer archived is held as surely as one it stores.
        AND (EXISTS (SELECT 1 FROM wh_event_store e WHERE e.event_id = s.message_id)
             OR EXISTS (SELECT 1 FROM wh_event_archive a WHERE a.event_id = s.message_id))
      ORDER BY s.message_id
      """;
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    var found = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      found.Add(reader.GetGuid(0));
    }
    return found;
  }

  private static Task<HashSet<Guid>> _idsPresentAsync(NpgsqlConnection conn, Guid[] ids) => IntegrityServiceNode.IdsPresentAsync(conn, ids);

  // ----- the audit -----

  /// <summary>One audit cycle of the given kind over the given types, pumped until both sides are quiet.</summary>
  public Task AuditAsync(TwoServiceAudit audit, params string[] eventTypes) => AuditAsync(audit, stampRules: true, eventTypes);

  /// <summary>One audit cycle; <paramref name="stampRules"/> false asks as a consumer on a release that predates the rule
  /// fingerprint (#2362), with none.</summary>
  public async Task AuditAsync(TwoServiceAudit audit, bool stampRules, params string[] eventTypes) {
    var ask = new RequestIntegrityManifest {
      RuleFingerprint = stampRules ? _wire(ConsumerGuard.StampFor(ORIGIN_NAME, IntegrityPairSide.Consumer, eventTypes)) : null,
      RequesterService = CONSUMER_NAME,
      Topic = CONSUMER_TOPIC,
      EventTypes = eventTypes,
      Level = audit == TwoServiceAudit.Streams ? ManifestLevel.Streams : ManifestLevel.Types,
      Windowed = audit == TwoServiceAudit.TypesWindowed,
      // As the audit worker asks (#2927): an answer aligned to the origin's epoch grid is read as asked.
      AlignsToEpochs = audit == TwoServiceAudit.TypesWindowed,
      SinceSequence = audit == TwoServiceAudit.TypesWindowed ? await SealAsync() : 0,
    };
    await _originRequestReceptor.HandleAsync(ask);
    await _pumpUntilQuietAsync();
  }

  /// <summary>How far the consumer's seal for the origin has advanced (0 when it has none).</summary>
  public async Task<long> SealAsync() {
    await using var conn = await _openAsync(Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT sealed_through FROM wh_integrity_seals WHERE origin_service_id = @o";
    cmd.Parameters.AddWithValue("o", OriginId);
    var v = await cmd.ExecuteScalarAsync();
    return v is null or DBNull ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// One cycle of the consumer's real audit worker (#2349) with <paramref name="options"/>, pumped until both sides are
  /// quiet. The cycle claim is released first, as the claim window's passing would release it: each call is one cycle.
  /// </summary>
  public async Task RunConsumerAuditAsync(StreamIntegrityOptions options) {
    await ExecuteAsync(Consumer, "DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
    if (_consumerAuditWorker is not { } kept || !ReferenceEquals(kept.Options, options)) {
      kept = (options, new IntegrityAuditWorker(
        _consumerProvider!.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(options), _loggers.CreateLogger<IntegrityAuditWorker>()));
      _consumerAuditWorker = kept;
    }
    await kept.Worker.RunAuditOnceAsync(CancellationToken.None);
    await _pumpUntilQuietAsync();
  }

  /// <summary>
  /// #2544: one maintenance cycle of the consumer's origin-position fill, pumped until both sides are quiet: the consumer
  /// asks the origin for the positions of the events it holds without one, and the origin's answer fills them.
  /// </summary>
  public async Task<OriginPositionFillCycle> RunConsumerPositionFillAsync() {
    OriginPositionFillCycle cycle;
    // #3010: the scope ends before the pump, so a restart on the wire never disposes the services under an open scope.
    await using (var scope = _consumerProvider!.CreateAsyncScope()) {
      cycle = await new OriginPositionFillStep(_loggers.CreateLogger<OriginPositionFillStep>()).FillAsync(scope.ServiceProvider, CancellationToken.None);
    }
    await _pumpUntilQuietAsync();
    return cycle;
  }

  /// <summary>
  /// #2979: one maintenance cycle of the consumer's verified placement, pumped until both sides are quiet: the consumer asks
  /// the origin to prove the streams holding events it answered unknown, or to verify an epoch they belong to, and the
  /// answers record the proofs and settle the placements.
  /// </summary>
  public async Task<VerifiedPlacementCycle> RunConsumerVerifiedPlacementAsync() {
    VerifiedPlacementCycle cycle;
    await using (var scope = _consumerProvider!.CreateAsyncScope()) {
      cycle = await new VerifiedPlacementStep(_loggers.CreateLogger<VerifiedPlacementStep>()).PlaceAsync(scope.ServiceProvider, CancellationToken.None);
    }
    await _pumpUntilQuietAsync();
    return cycle;
  }

  /// <summary>
  /// One pass of the consumer's paced repair drain (#2365), pumped until both sides are quiet: the deficits an audit
  /// recorded are requested of the origin, and its answers applied. <paramref name="at"/> is the drain's clock (#2664);
  /// null runs it on the system clock.
  /// </summary>
  public async Task RunConsumerDrainAsync(DateTimeOffset? at = null) {
    var worker = new RepairDrainWorker(
      _consumerProvider!.GetRequiredService<IServiceScopeFactory>(),
      _consumerProvider!.GetRequiredService<IOptions<StreamIntegrityOptions>>(), _loggers.CreateLogger<RepairDrainWorker>(),
      at is DateTimeOffset now ? new IntegrityServiceNode.FixedClock(now) : null);
    await worker.DrainOnceAsync(CancellationToken.None);
    await _pumpUntilQuietAsync();
  }

  /// <summary>
  /// #2657: one tick of the consumer's idle ledger re-check, pumped until both sides are quiet. It runs at an instant far
  /// past every report, so every ledger row is stale enough to be re-checked.
  /// </summary>
  public Task RunConsumerRecheckAsync() => RunConsumerRecheckAsync(new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));

  /// <summary>
  /// #3010: one tick of the consumer's idle ledger re-check at <paramref name="at"/>, pumped until both sides are quiet, so a
  /// run on an advancing clock re-checks exactly the rows that are due then.
  /// </summary>
  public async Task RunConsumerRecheckAsync(DateTimeOffset at) {
    var worker = new IntegrityLedgerRecheckWorker(
      _consumerProvider!.GetRequiredService<IServiceScopeFactory>(),
      _consumerProvider!.GetRequiredService<IOptions<StreamIntegrityOptions>>(), _loggers.CreateLogger<IntegrityLedgerRecheckWorker>(),
      new IntegrityServiceNode.FixedClock(at));
    await worker.RecheckOnceAsync(CancellationToken.None);
    await _pumpUntilQuietAsync();
  }

  /// <summary>
  /// #3010: one maintenance cycle of the consumer's integrity exclusion step (#2588), pumped until both sides are quiet: the
  /// queued exclusion requests are applied and the exclusions that wait on their origin are asked.
  /// </summary>
  public async Task<IntegrityExclusionCycle> RunConsumerExclusionStepAsync() {
    IntegrityExclusionCycle cycle;
    await using (var scope = _consumerProvider!.CreateAsyncScope()) {
      cycle = await new IntegrityExclusionStep(_loggers.CreateLogger<IntegrityExclusionStep>())
        .ApplyAsync(scope.ServiceProvider, CancellationToken.None);
    }
    await _pumpUntilQuietAsync();
    return cycle;
  }

  /// <summary>
  /// #3010: the maintenance cycle's digest-epoch closure on one store (<c>MaintenanceWorker</c>, migration 092), through the
  /// cycle the worker runs (<see cref="DigestEpochClosureCycle"/>, #3087: one epoch per statement up to the configured cap,
  /// then the heal queue once) with no settle window. The store's width setting is the scenario's, so none is written.
  /// Returns the epochs closed.
  /// </summary>
  public async Task<int> CloseDigestEpochsAsync(TwoServiceStore store) {
    await using var ctx = new WorkCoordinationDbContext(store.Options);
    return await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json)
      .CloseDigestEpochCycleAsync(0, Options.Sealing.MaxClosuresPerCycle, epochWidth: null, CancellationToken.None);
  }

  /// <summary>
  /// #2994: records, through the store's coordinator, the heartbeat of an instance of this build, whose metadata says it
  /// orders an origin's events by their origin stream version: the store then counts one live instance that has reached
  /// stream order rule 2. Returns whether the heartbeat was accepted.
  /// </summary>
  public Task<bool> RecordThisBuildsHeartbeatAsync(TwoServiceStore store) =>
    RecordHeartbeatAsync(store, (Guid)TrackedGuid.New(), TwoServiceRelease.Current);

  /// <summary>
  /// #3010: one heartbeat of the instance <paramref name="instanceId"/> on <paramref name="store"/>, as the release it runs
  /// writes it. This build's heartbeat goes through the store's coordinator with every marker this build writes; a release
  /// before the round writes the same metadata without the stream order marker (#2994), through the same registry
  /// function, so the gate counts it as an instance that orders by commit sequence. Returns whether it was accepted.
  /// </summary>
  public async Task<bool> RecordHeartbeatAsync(TwoServiceStore store, Guid instanceId, TwoServiceRelease release) {
    var request = new HeartbeatRequest(instanceId, store.Name, "convergence-host", 1);
    if (release == TwoServiceRelease.Current) {
      await using var ctx = new WorkCoordinationDbContext(store.Options);
      return await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json).RecordHeartbeatAsync(request);
    }
    return await CountAsync(store,
      "SELECT CASE WHEN record_heartbeat(@id, @svc, 'convergence-host-before-the-round', 1, @meta::jsonb - @marker) THEN 1 ELSE 0 END",
      ("id", instanceId), ("svc", store.Name), ("meta", request.MetadataJson()),
      ("marker", HeartbeatRequest.STREAM_ORDER_LEVEL_KEY)) == 1;
  }

  /// <summary>
  /// #3010: the instance stops: its last heartbeat is moved a day back, so the one liveness rule no longer calls it live, as
  /// an instance that stopped beating is judged once its window passes.
  /// </summary>
  public static Task StopInstanceAsync(TwoServiceStore store, Guid instanceId) => ExecuteAsync(store,
    "UPDATE wh_service_instances SET last_heartbeat_at = now() - INTERVAL '1 day' WHERE instance_id = @id", ("id", instanceId));

  /// <summary>
  /// #3007: the redelivered events the consumer already stored that its inbox nevertheless took as new, dispatchable work
  /// (not settled at receipt), in arrival order. A state-only row counts: perspectives still apply it. Integrity traffic
  /// must never become handler work.
  /// </summary>
  public IReadOnlyList<Guid> DispatchableRedeliveries => _dispatchableRedeliveries;

  /// <summary>
  /// #2657: the origin holds one of its stored events as received from <paramref name="from"/>, not as its own: the
  /// event's origin becomes that service and the stream's digest buckets are refolded by lane, so the origin's own lane
  /// no longer counts it.
  /// </summary>
  public async Task RecordAsReceivedOnTheOriginAsync(Guid eventId, Guid from) {
    await using var conn = await _openAsync(Origin);
    await _executeAsync(conn, "UPDATE wh_event_store SET origin_service_id = @o, origin_commit_sequence = NULL WHERE event_id = @e",
      ("o", from), ("e", eventId));
    await _executeAsync(conn, """
      DELETE FROM wh_stream_digests d USING wh_event_store e WHERE e.event_id = @e AND d.stream_id = e.stream_id;
      SELECT _wh_fold_stream_digests(
        array_agg(COALESCE(s.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
        array_agg(COALESCE(s.scope ->> 't', '')), array_agg(s.event_type), array_agg(s.stream_id), array_agg(s.event_id), 'fold', NOW())
      FROM wh_event_store s WHERE s.stream_id = (SELECT stream_id FROM wh_event_store WHERE event_id = @e);
      """, ("e", eventId));
  }

  /// <summary>
  /// The origin's checkpoint reaches the consumer: its highest stamped position, as the checkpoint announces it, received
  /// at the consumer's clock (the harness clock when the consumer runs on none).
  /// </summary>
  public async Task CheckpointAsync() {
    long head;
    await using (var conn = await _openAsync(Origin)) {
      head = await _scalarAsync(conn, "SELECT COALESCE(MAX(commit_sequence), 0) FROM wh_event_store");
    }
    await using var ctx = new WorkCoordinationDbContext(Consumer.Options);
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json)
      .IntegrityRecordOriginCheckpointAsync(OriginId, ORIGIN_NAME, ORIGIN_REQUEST_TOPIC, _consumerClock?.GetUtcNow() ?? _clock, head);
  }

  /// <summary>
  /// The origin rewrites history a consumer verified (#2365): the rewrite is noted from position 0 and the generation
  /// bumped, as a reclassification or a refold does.
  /// </summary>
  public Task RewriteOriginHistoryAsync() => RewriteOriginHistoryAsync(0);

  /// <summary>
  /// #3010: the origin rewrites its history from <paramref name="from"/> on, through the engine's rewrite note and generation
  /// bump (migration 408), as a refold or a reclassification of history at that position does.
  /// </summary>
  public Task RewriteOriginHistoryAsync(long from) => ExecuteAsync(Origin,
    "DO $$ BEGIN PERFORM _wh_note_origin_rewrite(" + from.ToString(CultureInfo.InvariantCulture) + "); PERFORM _wh_bump_origin_generation(); END $$");

  /// <summary>
  /// #3024: the origin refolds the sealed epoch of its own lane that holds <paramref name="position"/> and finds the epoch's
  /// stored fold changed, as a correction of events in it does: the engine's own refold (<c>_wh_fold_digest_epoch</c>) records
  /// the rewrite of the epoch's types, and the generation is bumped. The stored fold is changed and refolded in one
  /// transaction, so the history the consumer re-verifies is the history it verified before: only what the rewrite record
  /// makes the consumer re-verify is measured.
  /// </summary>
  public Task RefoldOriginEpochAsync(long position) => ExecuteAsync(Origin, $$"""
    DO $$
    DECLARE
      v_width BIGINT;
      v_through BIGINT;
      v_epoch BIGINT;
    BEGIN
      SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
      FROM wh_digest_epoch_frontiers f WHERE f.origin_service_id = '00000000-0000-0000-0000-000000000000'::uuid;
      v_epoch := {{position.ToString(CultureInfo.InvariantCulture)}} / v_width;
      IF v_width IS NULL OR v_epoch > v_through THEN
        RAISE EXCEPTION 'the epoch holding % is not sealed at the origin', v_epoch * v_width;
      END IF;
      UPDATE wh_digest_epochs SET digest_lo = digest_lo # 1
      WHERE origin_service_id = '00000000-0000-0000-0000-000000000000'::uuid AND epoch_id = v_epoch;
      PERFORM _wh_fold_digest_epoch('00000000-0000-0000-0000-000000000000'::uuid, v_epoch, v_width, NOW());
      PERFORM _wh_bump_origin_generation();
    END $$
    """);

  /// <summary>The origin's pair guard (#2362).</summary>
  public IntegrityPairGuard OriginGuard => _originProvider!.GetRequiredService<IntegrityPairGuard>();

  /// <summary>The consumer's pair guard (#2362).</summary>
  public IntegrityPairGuard ConsumerGuard => _consumerProvider!.GetRequiredService<IntegrityPairGuard>();

  /// <summary>True makes the origin answer as a release that predates the rule fingerprint (#2362): its manifests carry
  /// none.</summary>
  public bool OriginPredatesRuleFingerprint { get; set; }

  /// <summary>
  /// #2615: the origin runs a release before negotiation (give it rules that support one version): it sends no range or
  /// forms, and compares only the version a message is stamped under, so the messages of the pair carry neither.
  /// </summary>
  public bool OriginPredatesNegotiation { get; set; }

  /// <summary>
  /// #3044: the origin runs a release before stream start questions: its answers carry no
  /// <see cref="IntegrityManifest.StreamStarts"/>, whatever the ask asked.
  /// </summary>
  public bool OriginPredatesStreamStarts { get; set; }

  /// <summary>
  /// #3293: the origin runs a release before answers assembled across chunks: its answers name no
  /// <see cref="IntegrityManifest.AnswerId"/>, <see cref="IntegrityManifest.ChunkIndex"/> or
  /// <see cref="IntegrityManifest.AnswerDigestCount"/>, so a window it answers in several chunks is never certified. An origin
  /// on any <see cref="OriginRelease"/> but <see cref="TwoServiceRelease.Current"/> answers so too.
  /// </summary>
  public bool OriginPredatesChunkAssembly { get; set; }

  /// <summary>#2615: the consumer runs a release before negotiation, as <see cref="OriginPredatesNegotiation"/>.</summary>
  public bool ConsumerPredatesNegotiation { get; set; }

  /// <summary>
  /// A fingerprint as the wire between the two carries it: a side on a release before negotiation neither writes the range
  /// and forms nor reads them, so with either such side they are gone.
  /// </summary>
  private RuleFingerprint? _wire(RuleFingerprint? fingerprint) =>
    fingerprint is not null && (OriginPredatesNegotiation || ConsumerPredatesNegotiation)
      ? fingerprint with {
        MinSemanticsVersion = null,
        MaxSemanticsVersion = null,
        MinEligibilitySqlVersion = null,
        MaxEligibilitySqlVersion = null,
        Forms = [],
      }
      : fingerprint;

  /// <summary>The manifest asks the consumer has sent so far.</summary>
  public int ManifestAsks() =>
    _consumerTransport.Published.Count(p => p.EnvelopeType?.Contains("RequestIntegrityManifest", StringComparison.Ordinal) == true);

  /// <summary>An operator's redelivery request for whole streams.</summary>
  public async Task OperatorRedeliverAsync(IReadOnlyList<Guid> streams, string[] types) {
    await _originRedeliveryReceptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = _wire(ConsumerGuard.StampFor(ORIGIN_NAME, IntegrityPairSide.Consumer, types)),
      RequesterService = CONSUMER_NAME,
      Topic = CONSUMER_TOPIC,
      StreamIds = streams,
      EventTypes = types,
      OperatorRequested = true,
    });
    await _pumpUntilQuietAsync();
  }

  /// <summary>
  /// #3010: sees every message before the wire hands it to the other service, and may restart either side first (a process
  /// that goes down with the message in flight on a durable bus receives it once it is back). Returning false loses the
  /// message, as a transport that does not keep it would; null hands everything over.
  /// </summary>
  public Func<TwoServiceWireHop, Task<bool>>? Interceptor { get; set; }

  /// <summary>#3010: the release the origin's instances run; <see cref="TwoServiceRelease.Current"/> unless a run says otherwise.</summary>
  public TwoServiceRelease OriginRelease { get; set; }

  /// <summary>#3010: the release the consumer's instances run.</summary>
  public TwoServiceRelease ConsumerRelease { get; set; }

  /// <summary>#3010: the messages the wire lost (an <see cref="Interceptor"/> returned false), by kind, in order.</summary>
  public IReadOnlyList<TwoServiceWireHop> Lost => _lost;

  private readonly List<TwoServiceWireHop> _lost = [];

  /// <summary>Hands one message over, unless the interceptor loses it; the receptor is read after the interceptor ran.</summary>
  private async Task _handOverAsync(TwoServiceWireDirection direction, string kind, Func<Task> deliver) {
    var hop = new TwoServiceWireHop(direction, kind);
    if (Interceptor is { } intercept && !await intercept(hop)) {
      _lost.Add(hop);
      return;
    }
    await deliver();
  }

  /// <summary>
  /// #3010: an origin positions answer as the release on each side writes and reads it: a release before the round answers
  /// no stream version and no origin id for a placed child, and ignores both when it receives them (#2994, #2991). #3087:
  /// the integrity level is the answering instance's, so only an origin of that release answers none; a consumer of it
  /// that receives a level reads it no differently from the fields it ignores.
  /// </summary>
  private OriginPositionsAnswer _asReleased(OriginPositionsAnswer answer) {
    if (OriginRelease == TwoServiceRelease.Current && ConsumerRelease == TwoServiceRelease.Current) {
      return answer;
    }
    if (OriginRelease == TwoServiceRelease.BeforePurgedAnswer) {
      return answer with { Purged = null };
    }
    if (OriginRelease == TwoServiceRelease.BeforeTwinSetAside) {
      return _beforeTwinSetAside(answer with { Purged = null });
    }
    var level = OriginRelease == TwoServiceRelease.Current ? answer.IntegrityLevel : Whizbang.Core.Addressing.IntegrityCapability.NONE;
    // #3169: a release that cannot place composite children answers unknown what only correspondence places.
    var unplaceable = OriginRelease == TwoServiceRelease.BeforeCompositeChildPlacement
      ? answer.Positions.Where(p => p.OriginEventId is not null).ToList()
      : [];
    return answer with {
      Purged = null,
      AnswersStreamVersions = false,
      IntegrityLevel = level,
      Positions = [.. answer.Positions.Except(unplaceable).Select(p => p with { StreamVersion = null, OriginEventId = null })],
      Unknown = [.. answer.Unknown, .. unplaceable.Select(p => p.EventId)],
    };
  }

  /// <summary>
  /// #3264: the answer as a release before the twin set-aside gives it: at the level that names composite child ids, and
  /// unknown for every child it placed by correspondence under a prefix whose held set (the ask's
  /// <see cref="RequestOriginPositions.HeldUnderAskedPrefixes"/>) holds two copies of one child, the receiver's legacy copy
  /// and the origin's own (same prefix, ordinal field and version-free type).
  /// </summary>
  private OriginPositionsAnswer _beforeTwinSetAside(OriginPositionsAnswer answer) {
    var held = PositionAsks().LastOrDefault(a => a.RequestId == answer.RequestId)?.HeldUnderAskedPrefixes ?? [];
    var twinned = held.GroupBy(h => (Key: h.EventId.ToString("N")[..23], h.EventType)).Where(g => g.Count() > 1)
      .Select(g => g.Key.Key[..20]).ToHashSet(StringComparer.Ordinal);
    var unplaceable = answer.Positions
      .Where(p => p.OriginEventId is not null && twinned.Contains(p.EventId.ToString("N")[..20])).ToList();
    return answer with {
      IntegrityLevel = Math.Min(answer.IntegrityLevel, Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS),
      Positions = [.. answer.Positions.Except(unplaceable)],
      Unknown = [.. answer.Unknown, .. unplaceable.Select(p => p.EventId)],
    };
  }

  private async Task _pumpUntilQuietAsync() {
    for (var guard = 0; guard < 200; guard++) {
      var progressed = false;
      while (_processedOriginEvents < _originDispatcher.Published.Count) {
        // #3010: what the origin published through its dispatcher: a checkpoint falls back to it when no event topic
        // carries it.
        var published = _originDispatcher.Published[_processedOriginEvents++];
        progressed = true;
        if (published is IntegrityCheckpoint checkpoint) {
          await _handOverAsync(TwoServiceWireDirection.ToConsumer, nameof(IntegrityCheckpoint),
            async () => await _toConsumer<IntegrityCheckpoint>(_consumerCheckpointReceptor).HandleAsync(checkpoint));
        }
      }
      while (_processedOrigin < _originTransport.Published.Count) {
        var (envelope, _, envelopeType) = _originTransport.Published[_processedOrigin++];
        progressed = true;
        if (envelopeType?.Contains(nameof(IntegrityCheckpoint), StringComparison.Ordinal) == true) {
          await _handOverAsync(TwoServiceWireDirection.ToConsumer, nameof(IntegrityCheckpoint),
            async () => await _toConsumer<IntegrityCheckpoint>(_consumerCheckpointReceptor).HandleAsync(_payload<IntegrityCheckpoint>(envelope)));
        } else if (envelopeType?.Contains("RedeliveryComposite", StringComparison.Ordinal) == true) {
          await _handOverAsync(TwoServiceWireDirection.ToConsumer, "RedeliveryComposite", () => _applyBundleAsync(envelope));
        } else if (envelopeType?.Contains(nameof(OriginPositionsAnswer), StringComparison.Ordinal) == true) {
          await _handOverAsync(TwoServiceWireDirection.ToConsumer, nameof(OriginPositionsAnswer),
            async () => await _toConsumer<OriginPositionsAnswer>(_consumerPositionsReceptor).HandleAsync(_asReleased(_payload<OriginPositionsAnswer>(envelope))));
        } else if (envelopeType?.Contains(nameof(BackfillWindowAnswer), StringComparison.Ordinal) == true) {
          await _handOverAsync(TwoServiceWireDirection.ToConsumer, nameof(BackfillWindowAnswer),
            async () => await _toConsumer<BackfillWindowAnswer>(_consumerWindowAnswerReceptor).HandleAsync(_payload<BackfillWindowAnswer>(envelope)));
        } else if (envelopeType?.Contains("IntegrityManifest", StringComparison.Ordinal) == true) {
          var manifest = _payload<IntegrityManifest>(envelope);
          if (OriginPredatesStreamStarts) {
            manifest = manifest with { StreamStarts = null };
          }
          // #3293: every release before that one predates answers assembled across chunks.
          if (OriginPredatesChunkAssembly || OriginRelease is not (TwoServiceRelease.Current or TwoServiceRelease.BeforePurgedAnswer)) {
            manifest = manifest with { AnswerId = null, ChunkIndex = null, AnswerDigestCount = null };
          }
          await _handOverAsync(TwoServiceWireDirection.ToConsumer, nameof(IntegrityManifest),
            async () => await _toConsumer<IntegrityManifest>(_consumerManifestReceptor).HandleAsync(OriginPredatesRuleFingerprint
              ? manifest with { RuleFingerprint = null }
              : manifest with { RuleFingerprint = _wire(manifest.RuleFingerprint) }));
        }
      }
      while (_processedConsumer < _consumerTransport.Published.Count) {
        var (envelope, _, envelopeType) = _consumerTransport.Published[_processedConsumer++];
        progressed = true;
        if (envelopeType?.Contains("RequestIntegrityManifest", StringComparison.Ordinal) == true) {
          var request = _payload<RequestIntegrityManifest>(envelope);
          await _handOverAsync(TwoServiceWireDirection.ToOrigin, nameof(RequestIntegrityManifest),
            async () => await _toOrigin<RequestIntegrityManifest>(_originRequestReceptor)
              .HandleAsync(request with { RuleFingerprint = _wire(request.RuleFingerprint) }));
        } else if (envelopeType?.Contains("RequestRedeliveryCommand", StringComparison.Ordinal) == true) {
          var command = _payload<RequestRedeliveryCommand>(envelope);
          await _handOverAsync(TwoServiceWireDirection.ToOrigin, nameof(RequestRedeliveryCommand),
            async () => await _toOrigin<RequestRedeliveryCommand>(_originRedeliveryReceptor)
              .HandleAsync(command with { RuleFingerprint = _wire(command.RuleFingerprint) }));
        } else if (envelopeType?.Contains(nameof(RequestOriginPositions), StringComparison.Ordinal) == true) {
          await _handOverAsync(TwoServiceWireDirection.ToOrigin, nameof(RequestOriginPositions),
            async () => await _toOrigin<RequestOriginPositions>(_originPositionsReceptor).HandleAsync(_payload<RequestOriginPositions>(envelope)));
        }
      }
      // #3010: with the delivery queue on, what the wire delivered was recorded; each side's drain handles it.
      if (_engine.DeferDeliveries) {
        progressed |= await _drainDeliveriesAsync(_originProvider!) > 0;
        progressed |= await _drainDeliveriesAsync(_consumerProvider!) > 0;
      }
      // #3497: a drain pass also rechecks the consumer's pending gaps, and a repair that asks for leaves through the wire.
      progressed |= _processedOriginEvents < _originDispatcher.Published.Count || _processedOrigin < _originTransport.Published.Count
        || _processedConsumer < _consumerTransport.Published.Count;
      if (!progressed) {
        return;
      }
    }
    throw new InvalidOperationException("the wire did not quiesce: the protocol is not converging");
  }

  /// <summary>
  /// #3010: the receptor a message to the origin is handed to: the receptor itself, or, with the delivery queue on, the
  /// deferring receptor the integrity registration wraps it in, which records the delivery for the drain.
  /// </summary>
  private IReceptor<T> _toOrigin<T>(IReceptor<T> receptor) where T : IMessage =>
    _engine.DeferDeliveries ? _deferred<T>(_originDeferring, receptor, _originProvider!) : receptor;

  private IReceptor<T> _toConsumer<T>(IReceptor<T> receptor) where T : IMessage =>
    _engine.DeferDeliveries ? _deferred<T>(_consumerDeferring, receptor, _consumerProvider!) : receptor;

  private static IReceptor<T> _deferred<T>(Dictionary<object, object> wrapped, IReceptor<T> receptor, ServiceProvider provider)
      where T : IMessage {
    if (!wrapped.TryGetValue(receptor, out var deferring)) {
      var captured = new CapturedReceptors();
      captured.RegisterIntegrityReceptor(receptor, provider, provider.GetRequiredService<IServiceScopeFactory>());
      deferring = captured.Only<T>();
      wrapped[receptor] = deferring;
    }
    return (IReceptor<T>)deferring;
  }

  /// <summary>#3010: drain passes of one side's integrity delivery queue until a pass handles nothing; the deliveries handled.</summary>
  private async Task<int> _drainDeliveriesAsync(ServiceProvider provider) {
    var worker = new IntegrityDeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(Options), provider.GetRequiredService<IntegrityDeliveryRegistry>(),
      _loggers.CreateLogger<IntegrityDeliveryWorker>(), provider.GetService<TimeProvider>());
    var handled = 0;
    for (var pass = await worker.DrainOnceAsync(CancellationToken.None); pass > 0; pass = await worker.DrainOnceAsync(CancellationToken.None)) {
      handled += pass;
    }
    return handled;
  }

  /// <summary>The receptor registry the integrity registration wraps a receptor into; it keeps what it was handed.</summary>
  private sealed class CapturedReceptors : IReceptorRegistry {
    private readonly Dictionary<Type, object> _byMessage = [];

    public IReceptor<T> Only<T>() where T : IMessage => (IReceptor<T>)_byMessage[typeof(T)];

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      _byMessage[typeof(TMessage)] = receptor;

    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage {
      // Integrity receptors answer nothing.
    }

    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;

    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>A redelivery bundle reaches the consumer: expanded by the real composite fan-out, stored by the inbox.</summary>
  private async Task _applyBundleAsync(IMessageEnvelope envelope) {
    var bundle = _payload<RedeliveryComposite>(envelope);
    _redelivered.AddRange(bundle.InnerEventIds);
    using var scope = _consumerProvider!.CreateScope();
    var result = CompositeInboxFanout.TryExpand(bundle, envelope, scope.ServiceProvider);
    if (result.Outcome != CompositeInboxFanout.FanoutOutcome.Expanded) {
      throw new InvalidOperationException($"the redelivery bundle did not expand: {result.Outcome} {result.Detail}");
    }
    // As the inbox worker does once the children are committed: the bundle's answer is recorded and the redelivery
    // reconciled.
    var children = result.Children.Where(c => c.SourceServiceId == bundle.OriginServiceId).ToList();
    _restored.AddRange(await _storeOnConsumerAsync([.. result.Children], async () =>
      _ = await RedeliveryReconciler.ReconcileAsync(bundle, children, scope.ServiceProvider,
        _loggers.CreateLogger(nameof(RedeliveryReconciler)), _clock, RedeliveryReconciler.OriginServiceNameOf(envelope))));
  }

  private T _payload<T>(IMessageEnvelope envelope) =>
    (T)JsonSerializer.Deserialize(((MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(), _json.GetTypeInfo(typeof(T)))!;

  /// <summary>What the wire has carried so far.</summary>
  public TwoServiceTally Tally() {
    var repairs = 0;
    foreach (var (_, _, type) in _consumerTransport.Published) {
      if (type?.Contains("RequestRedeliveryCommand", StringComparison.Ordinal) == true) {
        repairs++;
      }
    }
    var reports = _consumerDispatcher.Published.OfType<IntegrityDivergenceDetected>().Count();
    return new TwoServiceTally(repairs, reports, _redelivered.Count, _restored.Count);
  }

  /// <summary>#2615: the manifest asks the consumer's workers have sent so far.</summary>
  public List<RequestIntegrityManifest> ManifestAskRequests() => [.. _consumerTransport.Published
    .Where(p => p.EnvelopeType?.Contains("RequestIntegrityManifest", StringComparison.Ordinal) == true)
    .Select(p => _payload<RequestIntegrityManifest>(p.Envelope))];

  /// <summary>#3010: the origin-position asks the consumer has sent so far, in order.</summary>
  public List<RequestOriginPositions> PositionAsks() => [.. _consumerTransport.Published
    .Where(p => p.EnvelopeType?.Contains(nameof(RequestOriginPositions), StringComparison.Ordinal) == true)
    .Select(p => _payload<RequestOriginPositions>(p.Envelope))];

  /// <summary>The redelivery requests the consumer has sent so far (#2365).</summary>
  public List<RequestRedeliveryCommand> RedeliveryRequests() => [.. _consumerTransport.Published
    .Where(p => p.EnvelopeType?.Contains("RequestRedeliveryCommand", StringComparison.Ordinal) == true)
    .Select(p => _payload<RequestRedeliveryCommand>(p.Envelope))];

  /// <summary>#3054: the integrity manifests (the answers) the origin has sent so far, in order.</summary>
  public List<IntegrityManifest> ManifestAnswers() => [.. _originTransport.Published
    .Where(p => p.EnvelopeType?.Contains("IntegrityManifest", StringComparison.Ordinal) == true
      && !p.EnvelopeType.Contains("RequestIntegrityManifest", StringComparison.Ordinal))
    .Select(p => _payload<IntegrityManifest>(p.Envelope))];

  /// <summary>The redelivery bundles the origin has sent so far (#2365).</summary>
  public List<RedeliveryComposite> RedeliveryBundles() => [.. _originTransport.Published
    .Where(p => p.EnvelopeType?.Contains("RedeliveryComposite", StringComparison.Ordinal) == true)
    .Select(p => _payload<RedeliveryComposite>(p.Envelope))];

  /// <summary>
  /// #3169: every message either side has sent toward a receiver so far, each as the receiver's gate reads it: an envelope
  /// put on the wire, with its payload read back as the type it was sent as (an unresolved one keeps its JSON payload), and
  /// an event published through a side's dispatcher from a background worker, in an envelope carrying no hop, as no scope
  /// was ambient there. <c>From</c> names the side that sent it.
  /// </summary>
  public List<(string From, IMessageEnvelope Envelope)> WireTraffic() {
    var traffic = new List<(string, IMessageEnvelope)>();
    foreach (var (side, transport) in new[] { ("origin", _originTransport), ("consumer", _consumerTransport) }) {
      foreach (var (envelope, _, type) in transport.Published.ToList()) {
        traffic.Add((side, _asSent(envelope, type)));
      }
    }
    foreach (var (side, dispatcher) in new[] { ("origin", _originDispatcher), ("consumer", _consumerDispatcher) }) {
      foreach (var message in dispatcher.Published.ToList()) {
        traffic.Add((side, new MessageEnvelope<object> {
          MessageId = MessageId.New(),
          Payload = message,
          Hops = [],
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        }));
      }
    }
    return traffic;
  }

  /// <summary>An envelope put on the wire with its JSON payload read back as the type its envelope type names.</summary>
  private IMessageEnvelope _asSent(IMessageEnvelope envelope, string? envelopeType) {
    if (envelope is not MessageEnvelope<JsonElement> json || envelopeType is null) {
      return envelope;
    }
    var open = envelopeType.IndexOf("[[", StringComparison.Ordinal);
    var close = open < 0 ? -1 : envelopeType.IndexOf("]]", open, StringComparison.Ordinal);
    var type = close < 0 ? null : Type.GetType(envelopeType[(open + 2)..close]);
    if (type is null) {
      return envelope;
    }
    return new MessageEnvelope<object> {
      MessageId = json.MessageId,
      Payload = JsonSerializer.Deserialize(json.Payload.GetRawText(), _json.GetTypeInfo(type))!,
      Hops = json.Hops,
      DispatchContext = json.DispatchContext,
    };
  }

  /// <summary>The events redelivered so far, in order.</summary>
  public IReadOnlyList<Guid> Redelivered => _redelivered;

  public async Task<bool> ConsumerHoldsAsync(Guid eventId) {
    await using var conn = await _openAsync(Consumer);
    return await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_store WHERE event_id = @id", ("id", eventId)) == 1;
  }

  /// <summary>A count read from a store.</summary>
  public static async Task<long> CountAsync(TwoServiceStore store, string sql, params (string Name, object Value)[] parameters) {
    await using var conn = await _openAsync(store);
    return await _scalarAsync(conn, sql, parameters);
  }

  /// <summary>A statement run on a store for its effect.</summary>
  public static async Task ExecuteAsync(TwoServiceStore store, string sql, params (string Name, object Value)[] parameters) {
    await using var conn = await _openAsync(store);
    await _executeAsync(conn, sql, parameters);
  }

  /// <summary>Every event a store holds of the streams, as id:version, ordered by id.</summary>
  public static async Task<string> FingerprintAsync(TwoServiceStore store, IReadOnlyList<Guid> streams) {
    await using var conn = await _openAsync(store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(es.event_id || ':' || es.version, ',' ORDER BY es.event_id), '')
      FROM wh_event_store es WHERE es.stream_id = ANY(@s)
      """;
    cmd.Parameters.AddWithValue("s", streams.ToArray());
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Each event a store holds of the stream: id, version, flags, key and the origin's sequence, for a diagnosis.</summary>
  /// <summary>
  /// #2615: every row of one of the harness's own tables as text, in a fixed order, so a test can tell whether anything in
  /// it changed. <paramref name="table"/> is a table name the test names, never input.
  /// </summary>
  public static async Task<string> DescribeTableAsync(TwoServiceStore store, string table) {
    await using var conn = await _openAsync(store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT COALESCE(string_agg(t::text, ';' ORDER BY t::text), '') FROM {table} t";
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  public static async Task<string> DescribeAsync(TwoServiceStore store, Guid stream) {
    await using var conn = await _openAsync(store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(format('%s v%s flags %s key %s oseq %s', event_id, version, flags, supersede_key,
        origin_commit_sequence), '; ' ORDER BY version), '')
      FROM wh_event_store WHERE stream_id = @s
      """;
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private Task<Guid> _localServiceIdAsync(TwoServiceStore store) => IntegrityServiceNode.LocalServiceIdAsync(store, _json);

  /// <summary>One side's services, built as every integrity harness builds a service (<see cref="IntegrityServiceNode.BuildProvider"/>).</summary>
  private ServiceProvider _buildProvider(
      TwoServiceStore store, IntegrityWireTransport transport, IntegrityWireDispatcher dispatcher, string serviceName,
      StreamIntegrityOptions options, IntegrityGapTracker? tracker,
      IReadOnlyList<string>? consumedEventTypes = null, TimeProvider? clock = null, IRuleFingerprintSource? rules = null,
      StreamIntegrityMetrics? metrics = null, RedeliveryPumpOptions? pump = null, IReadOnlyList<string>? ownedDomains = null) =>
    IntegrityServiceNode.BuildProvider(new IntegrityProviderSpec(store, transport, dispatcher, serviceName, options, tracker, CONSUMER_TOPIC,
      _json, _markers) {
      ConsumedEventTypes = consumedEventTypes,
      KeepsOnlyConsumed = _engine.ConsumerKeepsOnlyConsumed,
      Clock = clock,
      Rules = rules,
      Metrics = metrics,
      Pump = pump,
      Maintenance = _engine.Maintenance,
      DeferDeliveries = _engine.DeferDeliveries,
      ArchiveObjects = _engine.ObjectArchives ? _objectStoreOf(serviceName, clock) : null,
      OwnedDomains = ownedDomains,
      Catalog = _engine.Catalog,
      Loggers = _loggers,
    });

  /// <summary>
  /// #3010: one side's object store, made once for the harness's life: it is storage outside the service, so a restart
  /// finds the objects the earlier process wrote.
  /// </summary>
  private Convergence.ConvergenceObjectStore _objectStoreOf(string serviceName, TimeProvider? clock) {
    if (!_objectStores.TryGetValue(serviceName, out var store)) {
      store = new Convergence.ConvergenceObjectStore(clock ?? TimeProvider.System, serviceName); // review-checks:allow the side's own clock: with none injected its services read the system clock, as a host's do, and the store stamps with the clock they read
      _objectStores[serviceName] = store;
    }
    return store;
  }

  /// <summary>
  /// #3010: one pass of the origin's own checkpoint worker, as a host runs it: it advances the origin's checkpoint window and
  /// publishes the checkpoint, with the domains the origin owns, which the wire hands to the consumer's checkpoint receptor.
  /// The worker is kept for the harness's life, as a host keeps it (it remembers when it last sent a heartbeat).
  /// </summary>
  public async Task RunOriginCheckpointAsync() {
    _originCheckpointWorker ??= new IntegrityCheckpointWorker(_originProvider!.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(Options), _loggers.CreateLogger<IntegrityCheckpointWorker>(),
      _originProvider!.GetService<TimeProvider>());
    await _originCheckpointWorker.RunCheckpointOnceAsync(CancellationToken.None);
    await _pumpUntilQuietAsync();
  }

  /// <summary>
  /// #3497: the checkpoints the origin has sent, over either route its worker takes (its event topics, or its dispatcher when
  /// no topic carries one).
  /// </summary>
  public int CheckpointsSent() => _originDispatcher.Published.OfType<IntegrityCheckpoint>().Count()
    + _originTransport.Published.Count(p => p.EnvelopeType?.Contains(nameof(IntegrityCheckpoint), StringComparison.Ordinal) == true);

  /// <summary>
  /// #3497: both sides' delivery drains run with nothing new on the wire, as the maintainer's drain passes every few seconds
  /// do on an idle service, until the wire is quiet.
  /// </summary>
  public Task RunDeliveryDrainsAsync() => _pumpUntilQuietAsync();

  /// <summary>
  /// #3010: one maintenance step of one side, through its own entry point (<see cref="IMaintenanceStep.RunAsync"/>), with
  /// the side's services in scope, then pumped until both sides are quiet.
  /// </summary>
  public async Task RunMaintenanceStepAsync(TwoServiceStore side, Func<IServiceProvider, IMaintenanceStep> make, long pass) {
    var provider = ReferenceEquals(side, Origin) ? _originProvider! : _consumerProvider!;
    await using (var scope = provider.CreateAsyncScope()) {
      var clock = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System; // review-checks:allow the side's own clock: with none injected the step's services read the system clock, as a host's do
      await make(scope.ServiceProvider).RunAsync(new MaintenanceRunContext {
        Services = scope.ServiceProvider,
        Trigger = MaintenanceRunTrigger.Interval,
        Admission = MaintenanceRunAdmission.Settled,
        StartedAt = clock.GetUtcNow(),
        Pass = pass,
      });
    }
    await _pumpUntilQuietAsync();
  }

  /// <summary>
  /// #3010: archives a whole stream on one side through the archive store that side's services hold (the table, or the
  /// object archive coordinator over its object store). Requires the maintenance services.
  /// </summary>
  public async Task<string> ArchiveWholeStreamAsync(TwoServiceStore side, Guid stream) {
    var provider = ReferenceEquals(side, Origin) ? _originProvider! : _consumerProvider!;
    var result = await provider.GetRequiredService<Whizbang.Core.Archival.IArchiveStore>()
      .WriteAsync(Whizbang.Core.Archival.ArchiveBatch.WholeStream(stream));
    return result.Status;
  }

  /// <summary>
  /// #3046: archives, on one side, the stream holding that side's latest event of <paramref name="eventType"/> as a release
  /// before cuts carried their digest (460) did: the events and their bodies move to the archive and the stream's buckets
  /// go, carrying nothing, and the sealed epochs they sat in are refolded without them and the generation moves. Written
  /// by hand, since today's archive carries its digest and refuses a stream above the sealed end.
  /// </summary>
  /// <returns>The stream archived.</returns>
  public static async Task<Guid> ArchiveAsAnEarlierReleaseDidAsync(TwoServiceStore side, string eventType) {
    await using var conn = await _openAsync(side);
    Guid stream;
    await using (var pick = conn.CreateCommand()) {
      pick.CommandText = """
        SELECT es.stream_id FROM wh_event_store es
        WHERE es.event_type = @t AND es.origin_service_id IS NULL
        ORDER BY es.commit_sequence DESC LIMIT 1
        """;
      pick.Parameters.AddWithValue("t", eventType);
      stream = (Guid)(await pick.ExecuteScalarAsync())!;
    }
    await using var tx = await conn.BeginTransactionAsync();
    await _executeAsync(conn, """
      DO $archive$
      DECLARE
        v_stream UUID := '{{STREAM}}'::uuid;
        v_min BIGINT;
        v_max BIGINT;
        v_width BIGINT;
      BEGIN
        SELECT MIN(es.commit_sequence), MAX(es.commit_sequence) INTO v_min, v_max
        FROM wh_event_store es WHERE es.stream_id = v_stream AND es.origin_service_id IS NULL;
        INSERT INTO wh_event_archive
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at,
           flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version)
        SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type, eb.event_data, eb.metadata, es.scope,
               es.version, es.created_at, es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence,
               es.insert_order, es.origin_stream_version
        FROM wh_event_store es LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
        WHERE es.stream_id = v_stream;
        INSERT INTO wh_event_archive_cursors (stream_id, perspective_name, cursor_row)
        SELECT c.stream_id, c.perspective_name, to_jsonb(c) FROM wh_perspective_cursors c WHERE c.stream_id = v_stream;
        DELETE FROM wh_perspective_cursors c WHERE c.stream_id = v_stream;
        DELETE FROM wh_perspective_events pe WHERE pe.stream_id = v_stream;
        DELETE FROM wh_event_body eb USING wh_event_store es WHERE eb.event_id = es.event_id AND es.stream_id = v_stream;
        DELETE FROM wh_stream_digests d WHERE d.stream_id = v_stream;
        DELETE FROM wh_event_store es WHERE es.stream_id = v_stream;
        UPDATE wh_stream_lifecycle l SET state = 'Archived', approx_bytes = 0 WHERE l.stream_id = v_stream;
        SELECT f.epoch_width INTO v_width
        FROM wh_digest_epoch_frontiers f WHERE f.origin_service_id = '00000000-0000-0000-0000-000000000000'::uuid;
        IF v_width IS NOT NULL AND v_min IS NOT NULL
           AND refold_digest_epochs('00000000-0000-0000-0000-000000000000'::uuid, v_min / v_width, v_max / v_width) > 0 THEN
          PERFORM _wh_bump_origin_generation();
        END IF;
      END
      $archive$
      """.Replace("{{STREAM}}", stream.ToString(), StringComparison.Ordinal));
    await tx.CommitAsync();
    return stream;
  }

  /// <summary>#3010: the logger factory the harness's engine pieces log to.</summary>
  public ILoggerFactory Loggers => _loggers;

  private static Task<NpgsqlConnection> _openAsync(TwoServiceStore store) => IntegrityServiceNode.OpenAsync(store);

  private static Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) =>
    IntegrityServiceNode.ExecuteAsync(conn, sql, parameters);

  private static Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) =>
    IntegrityServiceNode.ScalarAsync(conn, sql, parameters);
}

/// <summary>
/// #3010: how much of the engine a <see cref="TwoServiceHarness"/> runs beyond its receptors and workers.
/// </summary>
/// <param name="OriginClock">The clock the origin's services read; null leaves the system clock.</param>
/// <param name="Maintenance">Register what the maintenance steps reach (archive store, purger, disposition ledger,
/// re-sequencer), so <see cref="TwoServiceHarness.RunMaintenanceStepAsync"/> runs them against real services.</param>
/// <param name="DeferDeliveries">Route the wire through the integrity delivery queue: each message is recorded by the
/// receptor's deferring wrapper and handled by the side's delivery drain, as a deployed service handles it.</param>
/// <param name="ObjectArchives">Archive each side to an object store of its own through the engine's object archive
/// coordinator, instead of the archive table.</param>
/// <param name="OriginOwnedDomains">The domains the origin's routing owns, which its checkpoints announce.</param>
/// <param name="Catalog">The message-type catalog both services' generators would register; null registers none.</param>
/// <param name="WriterHops">Whether an emitted event's first hop names the service that wrote it, as every real envelope's does.</param>
/// <param name="ConsumerKeepsOnlyConsumed">#3046: the consumer's receive boundary keeps only the types it consumes, as a
/// generated consumer registry's does; otherwise it keeps everything it receives.</param>
internal sealed record TwoServiceEngine(
    TimeProvider? OriginClock = null, bool Maintenance = false, bool DeferDeliveries = false, bool ObjectArchives = false,
    IReadOnlyList<string>? OriginOwnedDomains = null, IMessageTypeCatalog? Catalog = null, bool WriterHops = false,
    bool ConsumerKeepsOnlyConsumed = false);

/// <summary>
/// #3216: an ordinary composite as the receiver reads it off the wire: its children's payloads and type names, and the
/// stream each was stored on, with no carried ids or positions (it preserves no identity).
/// </summary>
internal sealed class TwoServiceOrdinaryComposite(
    IReadOnlyList<JsonElement> payloads, IReadOnlyList<string> typeNames, IReadOnlyList<Guid> streams) : IRawInnerComposite {
  public IEnumerable<IMessage> InnerEvents => [];
  public IReadOnlyList<JsonElement> InnerPayloads => payloads;
  public IReadOnlyList<string> InnerTypeNames => typeNames;
  public IReadOnlyList<Guid>? InnerStreamIds => streams;
}
