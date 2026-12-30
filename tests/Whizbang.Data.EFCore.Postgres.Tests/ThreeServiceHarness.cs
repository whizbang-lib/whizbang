// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>An event a service writes: its stream, its type and its payload (JSON).</summary>
internal readonly record struct ThreeServiceEmit(Guid Stream, string Type, string Payload);

/// <summary>
/// Three services, A, B and C, over three real Postgres stores (#2959), each with the real integrity receptors of both
/// roles (<see cref="IntegrityServiceNode"/>), so the shapes that need a third service happen through real message flow
/// rather than being written into a store by hand: an event relayed through a middle service, a repair answered by a
/// service that only received the events, one consumer fed by two origins at once, and a forwarding chain.
/// </summary>
/// <remarks>
/// <para>
/// Every hop runs the real path at both ends. A service writes through <c>store_outbox_messages</c> (the dispatcher's
/// flush, with the outbox emit chain). Its outbox is drained by the real <see cref="OutboxDrainWorker"/>, which builds
/// the wire envelope from the store (the source identity a forwarded event keeps comes from there); only the transport
/// is captured. The receiver stores the wire envelope through its inbox and the claim's emit chain. A forward is the
/// middle service queueing a received event 1:1 to its outbox, the store-and-forward path the outbox's
/// source-identity rule serves. A lost delivery is a delivery the test does not make.
/// </para>
/// <para>
/// The integrity protocol runs over the captured transports: every message a service publishes is routed by its
/// destination's address (a service's request topic, or its inbox topic) to the one service that receives there, and
/// pumped until every side is quiet. Nothing waits on a clock.
/// </para>
/// </remarks>
internal sealed class ThreeServiceHarness : IAsyncDisposable {
  public const string A_NAME = "svc-a";
  public const string B_NAME = "svc-b";
  public const string C_NAME = "svc-c";

  private readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();
  // The instants a receipt and a checkpoint are recorded at. The database compares them only against later real times (a
  // lease the claim set at NOW() plus five minutes, a settle window against NOW()), so a fixed instant in the past reads
  // as settled and inside every lease, as TwoServiceHarness's clock does. Each use advances it, so they stay ordered.
  private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero));
  private readonly Dictionary<IntegrityServiceNode, (ServiceProvider Provider, IServiceInstanceProvider Instance)> _drains = [];
  private readonly Dictionary<(IntegrityServiceNode Publisher, Guid Id), OutboxWork> _wire = [];

  private readonly Dictionary<string, Convergence.ConvergenceObjectStore> _archiveObjects = new(StringComparer.Ordinal);

  private ThreeServiceHarness() { }

  public IntegrityServiceNode A { get; private set; } = null!;
  public IntegrityServiceNode B { get; private set; } = null!;
  public IntegrityServiceNode C { get; private set; } = null!;

  /// <summary>The three services, in order.</summary>
  public IReadOnlyList<IntegrityServiceNode> Nodes => [A, B, C];

  /// <summary>
  /// Provisions A and B on databases of their own and C over the test's database, wires the real receptors and the
  /// topology (B consumes A; C consumes A and B), and gives
  /// each service the integrity options every cycle of a test runs with: every cycle is news (no cooldown, no backoff),
  /// the audit settles at once, and repairs are dispatched inline unless <paramref name="configure"/> turns the drain on.
  /// </summary>
  /// <param name="cConnectionString">C's store: the test's own.</param>
  /// <param name="cOptions">Its context options.</param>
  /// <param name="consumedEventTypes">The event types every service consumes (and audits).</param>
  /// <param name="configure">Adjusts the integrity options every service runs with.</param>
  /// <param name="markers">The flags every service's catalog declares, by CLR type name (the part before the comma).</param>
  /// <param name="pump">What every service's redelivery answers are bounded by; null runs the defaults.</param>
  /// <param name="objectArchives">Every service archives to an object store of its own (<see cref="ArchiveObjectsOf"/>)
  /// through the engine's object archive coordinator, and reads its answers through it; false uses the archive table.</param>
  public static async Task<ThreeServiceHarness> CreateAsync(
      string cConnectionString, DbContextOptions<WorkCoordinationDbContext> cOptions, IReadOnlyList<string> consumedEventTypes,
      Action<StreamIntegrityOptions>? configure = null, Dictionary<string, EventFlags>? markers = null,
      RedeliveryPumpOptions? pump = null, bool objectArchives = false) {
    var integrity = new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.AutoRepairCapped,
      AuditSettleWindowMinutes = 0,
      DivergenceReportCooldownMinutes = 0,
      RepairRequestBackoffSeconds = 0,
      MaxRepairAttemptsPerBucket = 1000,
      PublishReportEvents = true,
      RepairDrainEnabled = false,
      RepairDrainRatePerSecond = 1000,
    };
    configure?.Invoke(integrity);
    var h = new ThreeServiceHarness();
    var options = new IntegrityNodeOptions(integrity, h._json) {
      ConsumedEventTypes = consumedEventTypes,
      Markers = markers ?? [],
      Pump = pump,
      ArchiveObjects = objectArchives ? h._makeArchiveObjects : null,
    };
    try {
      h.A = await IntegrityServiceNode.CreateOwnedAsync(A_NAME, options);
      h.B = await IntegrityServiceNode.CreateOwnedAsync(B_NAME, options);
      h.C = await IntegrityServiceNode.CreateOverAsync(C_NAME, new TwoServiceStore(C_NAME, cConnectionString, cOptions), options);
      foreach (var node in h.Nodes) {
        h._drains[node] = h._buildDrainProvider(node);
      }
      // The topology, as each consumer's checkpoints announce its origins: B consumes A, and C consumes A and B. A relay
      // reaches C through B, but C also hears A's checkpoints, as a consumer of a type hears its author's.
      h.B.Consumes(h.A);
      h.C.Consumes(h.A);
      h.C.Consumes(h.B);
    } catch {
      await h.DisposeAsync();
      throw;
    }
    return h;
  }

  /// <summary>#2977: the object store <paramref name="node"/> archives to. Only with <c>objectArchives</c>.</summary>
  public Convergence.ConvergenceObjectStore ArchiveObjectsOf(IntegrityServiceNode node) => _archiveObjects[node.Name];

  private Convergence.ConvergenceObjectStore _makeArchiveObjects(string name) =>
    _archiveObjects[name] = new Convergence.ConvergenceObjectStore(_clock, name);

  /// <summary>
  /// #2977: <paramref name="node"/> archives <paramref name="stream"/> whole through the archive store its services hold.
  /// Requires <c>objectArchives</c>.
  /// </summary>
  public static async Task ArchiveWholeAsync(IntegrityServiceNode node, Guid stream) {
    var result = await node.Provider.GetRequiredService<Whizbang.Core.Archival.IArchiveStore>()
      .WriteAsync(Whizbang.Core.Archival.ArchiveBatch.WholeStream(stream));
    var live = await CountAsync(node.Store, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s", ("s", stream));
    if (live != 0) {
      throw new InvalidOperationException($"{node.Name} did not archive stream {stream} whole: {result.Status}, {live} event(s) still live");
    }
  }

  public async ValueTask DisposeAsync() {
    foreach (var (provider, _) in _drains.Values) {
      await provider.DisposeAsync();
    }
    foreach (var node in new[] { A, B, C }) {
      if (node is not null) {
        await node.DisposeAsync();
      }
    }
  }

  // ===== live flow =====

  /// <summary>
  /// <paramref name="writer"/> writes the events as one dispatch flush does: through <c>store_outbox_messages</c>, which
  /// stores them in its outbox and copies them into its event store. Ids are minted in order, so a later event is the
  /// newer one. Returns the ids.
  /// </summary>
  public async Task<Guid[]> WriteAsync(IntegrityServiceNode writer, params ThreeServiceEmit[] events) {
    Guid[] ids = [.. Enumerable.Range(0, events.Length).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var instance = _drains[writer].Instance.ToInfo();
    var messages = new OutboxMessage[events.Length];
    for (var i = 0; i < events.Length; i++) {
      using var payload = JsonDocument.Parse(events[i].Payload);
      var envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(ids[i]),
        Payload = payload.RootElement.Clone(),
        Hops = [new MessageHop { ServiceInstance = instance, Topic = writer.Name + ".events", StreamId = events[i].Stream.ToString() }],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      };
      messages[i] = _outboxMessage(writer, envelope, events[i].Type, events[i].Stream);
    }
    await _storeOutboxAsync(writer, messages);
    return ids;
  }

  /// <summary>
  /// <paramref name="relay"/> forwards events it received 1:1: it queues each event its store holds, under the same id,
  /// with the body and the hops it stored, to its own outbox, whether it received the event live or through a repair.
  /// Its event store already holds them (as received), so the copy stores nothing new there; its drain then publishes
  /// them with the identity its store recorded for them.
  /// </summary>
  public async Task ForwardAsync(IntegrityServiceNode relay, IReadOnlyList<Guid> ids) {
    var instance = _drains[relay].Instance.ToInfo();
    var messages = new List<OutboxMessage>();
    await using var conn = await IntegrityServiceNode.OpenAsync(relay.Store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT e.event_id, e.stream_id, e.event_type, b.event_data::text, COALESCE(b.metadata -> 'Hops', '[]'::jsonb)::text
      FROM unnest(@ids) WITH ORDINALITY AS i(id, n) JOIN wh_event_store e ON e.event_id = i.id JOIN wh_event_body b ON b.event_id = e.event_id
      ORDER BY i.n
      """;
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    await using (var reader = await cmd.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        var stream = reader.GetGuid(1);
        using var payload = JsonDocument.Parse(reader.GetString(3));
        var hops = (List<MessageHop>)JsonSerializer.Deserialize(reader.GetString(4), _json.GetTypeInfo(typeof(List<MessageHop>)))!;
        var envelope = new MessageEnvelope<JsonElement> {
          MessageId = MessageId.From(reader.GetGuid(0)),
          Payload = payload.RootElement.Clone(),
          Hops = [.. hops, new MessageHop { ServiceInstance = instance, Topic = relay.Name + ".events", StreamId = stream.ToString() }],
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        };
        messages.Add(_outboxMessage(relay, envelope, reader.GetString(2), stream));
      }
    }
    if (messages.Count != ids.Count) {
      throw new InvalidOperationException($"{relay.Name} holds {messages.Count} of the {ids.Count} events it was asked to forward");
    }
    await _storeOutboxAsync(relay, [.. messages]);
  }

  /// <summary>
  /// <paramref name="publisher"/>'s REAL outbox drain worker publishes the given rows of its outbox, as its claim hands
  /// them over: leased to its instance, commit sequences stamped. What the worker hands the transport is kept as the wire
  /// copy a receiver gets. Returns the published work, in the order published.
  /// </summary>
  public async Task<IReadOnlyList<OutboxWork>> PublishAsync(IntegrityServiceNode publisher, IReadOnlyList<Guid> ids) {
    var (provider, instance) = _drains[publisher];
    foreach (var id in ids) {
      await OutboxDrainHarness.LeaseAsync(publisher.Store.ConnectionString, instance, id);
    }
    var streams = await _streamsOfAsync(publisher, ids);
    var published = await OutboxDrainHarness.DrainAllAndCaptureAsync(provider, _json, ids, streams);
    foreach (var work in published) {
      _wire[(publisher, work.MessageId)] = work;
    }
    return published;
  }

  /// <summary>
  /// The wire carries <paramref name="publisher"/>'s published copies of <paramref name="ids"/> to
  /// <paramref name="receiver"/>, in the order given: each is serialized and read back (as the transport and the inbox do)
  /// and stored through the receiver's inbox and the claim's emit chain, with the source identity the envelope carries.
  /// Returns the ids stored.
  /// </summary>
  public async Task<List<Guid>> DeliverAsync(IntegrityServiceNode publisher, IntegrityServiceNode receiver, IReadOnlyList<Guid> ids) {
    var stored = new List<Guid>();
    foreach (var id in ids) {
      var work = _wire[(publisher, id)];
      var text = JsonSerializer.Serialize(work.Envelope, _json.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
      var envelope = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(text, _json.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
      // As ReceivedInboxMessageBuilder builds a received row: the envelope's source identity, the stream it was stored on.
      var row = new InboxMessage {
        MessageId = id,
        HandlerName = TypeNameFormatter.GetSimpleName(work.MessageType) + "Handler",
        Envelope = envelope,
        EnvelopeType = work.EnvelopeType,
        MessageType = work.MessageType,
        StreamId = work.StreamId!.Value,
        IsEvent = work.IsEvent,
        Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [.. envelope.Hops], DispatchContext = envelope.DispatchContext },
        SourceServiceId = envelope.SourceServiceId,
        SourceCommitSequence = envelope.SourceCommitSequence,
        SourceStreamVersion = envelope.SourceStreamVersion,
        Flags = _flags(receiver, envelope.Payload, work.MessageType),
      };
      stored.AddRange(await receiver.StoreReceivedAsync([row], _tick()));
    }
    return stored;
  }

  /// <summary>Writes the events on <paramref name="writer"/>, publishes them, and delivers them to every receiver.</summary>
  public async Task<Guid[]> WriteAndDeliverAsync(IntegrityServiceNode writer, IntegrityServiceNode[] receivers, params ThreeServiceEmit[] events) {
    var ids = await WriteAsync(writer, events);
    await PublishAsync(writer, ids);
    foreach (var receiver in receivers) {
      await DeliverAsync(writer, receiver, ids);
    }
    return ids;
  }

  private OutboxMessage _outboxMessage(IntegrityServiceNode writer, MessageEnvelope<JsonElement> envelope, string type, Guid stream) => new() {
    MessageId = envelope.MessageId.Value,
    Destination = writer.Name + ".events",
    Envelope = envelope,
    Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [.. envelope.Hops], DispatchContext = envelope.DispatchContext },
    EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
    MessageType = type,
    StreamId = stream,
    IsEvent = true,
    Flags = _flags(writer, envelope.Payload, type),
  };

  /// <summary>The flags a service's catalog gives an event, as both the dispatcher and the inbox derive them.</summary>
  private static EventFlags _flags(IntegrityServiceNode node, JsonElement payload, string type) =>
    EventFlagsDeriver.Derive(payload, type, node.Provider.GetService<IEventMarkerResolver>(), ephemeralModeResolver: null);

  private async Task _storeOutboxAsync(IntegrityServiceNode writer, OutboxMessage[] messages) {
    await using var ctx = new WorkCoordinationDbContext(writer.Store.Options);
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json).StoreOutboxMessagesAsync(messages, partitionCount: 100);
  }

  private static async Task<Guid[]> _streamsOfAsync(IntegrityServiceNode node, IReadOnlyList<Guid> ids) {
    await using var conn = await IntegrityServiceNode.OpenAsync(node.Store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT DISTINCT stream_id FROM wh_outbox WHERE message_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    var streams = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      streams.Add(reader.GetGuid(0));
    }
    return [.. streams];
  }

  /// <summary>The services a service's outbox drain worker runs with, over its store.</summary>
  private (ServiceProvider, IServiceInstanceProvider) _buildDrainProvider(IntegrityServiceNode node) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    var instance = new ServiceInstanceProvider(TrackedGuid.New(), node.Name, node.Name + "-host", 1);
    services.AddSingleton<IServiceInstanceProvider>(instance);
    var store = node.Store;
    services.AddScoped(_ => new WorkCoordinationDbContext(store.Options));
    services.AddSingleton(_json);
    services.AddSingleton<IEnvelopeSerializer, EnvelopeSerializer>();
    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
    var json = _json;
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), json));
    services.AddReceptors();
    services.AddWhizbangLifecycleMessageDeserializer();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();
    return (services.BuildServiceProvider(), instance);
  }

  // ===== the integrity protocol =====

  /// <summary>
  /// <paramref name="consumer"/> asks <paramref name="origin"/> for one manifest of the given kind over the given types,
  /// as its audit asks, and the mesh is pumped until every side is quiet.
  /// </summary>
  public async Task AuditAsync(IntegrityServiceNode consumer, IntegrityServiceNode origin, TwoServiceAudit audit, params string[] eventTypes) {
    var ask = new RequestIntegrityManifest {
      RuleFingerprint = consumer.Guard.StampFor(origin.Name, IntegrityPairSide.Consumer, eventTypes),
      RequesterService = consumer.Name,
      Topic = consumer.InboxTopic,
      EventTypes = eventTypes,
      Level = audit == TwoServiceAudit.Streams ? ManifestLevel.Streams : ManifestLevel.Types,
      Windowed = audit == TwoServiceAudit.TypesWindowed,
      AlignsToEpochs = audit == TwoServiceAudit.TypesWindowed,
      SinceSequence = audit == TwoServiceAudit.TypesWindowed ? await SealAsync(consumer, origin) : 0,
    };
    await origin.ManifestRequests.HandleAsync(ask);
    await PumpUntilQuietAsync();
  }

  /// <summary>
  /// One cycle of <paramref name="consumer"/>'s real audit worker, which asks every origin it has heard from, pumped
  /// until every side is quiet. The cycle claim is released first, as the claim window's passing would release it.
  /// </summary>
  public async Task RunAuditAsync(IntegrityServiceNode consumer, StreamIntegrityOptions options) {
    await ExecuteAsync(consumer.Store, "DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
    var worker = new IntegrityAuditWorker(
      consumer.Provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(options), NullLogger<IntegrityAuditWorker>.Instance);
    await worker.RunAuditOnceAsync(CancellationToken.None);
    await PumpUntilQuietAsync();
  }

  /// <summary>One pass of <paramref name="consumer"/>'s paced repair drain, pumped until every side is quiet.</summary>
  public async Task RunDrainAsync(IntegrityServiceNode consumer) {
    var worker = new RepairDrainWorker(
      consumer.Provider.GetRequiredService<IServiceScopeFactory>(),
      consumer.Provider.GetRequiredService<IOptions<StreamIntegrityOptions>>(), NullLogger<RepairDrainWorker>.Instance);
    await worker.DrainOnceAsync(CancellationToken.None);
    await PumpUntilQuietAsync();
  }

  /// <summary>
  /// <paramref name="consumer"/> asks <paramref name="origin"/> to redeliver whole streams of the given types, as an
  /// operator's repair does, and the mesh is pumped until every side is quiet.
  /// </summary>
  public async Task RequestRedeliveryAsync(IntegrityServiceNode consumer, IntegrityServiceNode origin, IReadOnlyList<Guid> streams,
      params string[] eventTypes) {
    await origin.RedeliveryRequests.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = consumer.Guard.StampFor(origin.Name, IntegrityPairSide.Consumer, eventTypes),
      RequesterService = consumer.Name,
      Topic = consumer.InboxTopic,
      StreamIds = streams,
      EventTypes = eventTypes,
      OperatorRequested = true,
    });
    await PumpUntilQuietAsync();
  }

  /// <summary>
  /// <paramref name="origin"/>'s checkpoint reaches <paramref name="consumer"/>: the origin advances its checkpoint
  /// window as its checkpoint worker does (a watermark it keeps, so a head it announced stays announced after the history
  /// under it is cut), and the consumer records the window's end as received.
  /// </summary>
  public async Task CheckpointAsync(IntegrityServiceNode origin, IntegrityServiceNode consumer) {
    IntegrityCheckpointWindow window;
    await using (var originCtx = new WorkCoordinationDbContext(origin.Store.Options)) {
      window = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(originCtx, _json).AdvanceIntegrityCheckpointAsync()
        ?? throw new InvalidOperationException($"{origin.Name} advanced no checkpoint window");
    }
    await using var ctx = new WorkCoordinationDbContext(consumer.Store.Options);
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json)
      .IntegrityRecordOriginCheckpointAsync(origin.Id, origin.Name, origin.RequestTopic, _tick(), window.ToCommitSequence);
  }

  /// <summary>How far <paramref name="consumer"/>'s seal for <paramref name="origin"/> has advanced (0 when it has none).</summary>
  public static Task<long> SealAsync(IntegrityServiceNode consumer, IntegrityServiceNode origin) =>
    CountAsync(consumer.Store, "SELECT COALESCE((SELECT sealed_through FROM wh_integrity_seals WHERE origin_service_id = @o), 0)",
      ("o", origin.Id));

  /// <summary>
  /// Routes every message any service has published to the service that receives on its destination's address, until
  /// no service publishes anything more. A directed message whose target is not the receiving service is a routing error
  /// of the harness, never dropped.
  /// </summary>
  public async Task PumpUntilQuietAsync() {
    for (var guard = 0; guard < 400; guard++) {
      var progressed = false;
      foreach (var node in Nodes) {
        while (node.Routed < node.Transport.Published.Count) {
          var (envelope, destination, envelopeType) = node.Transport.Published[node.Routed++];
          progressed = true;
          var target = Nodes.Single(n => n.ReceivesOn(destination.Address));
          if (envelope is MessageEnvelope<JsonElement> { Target: { } named } && !string.Equals(named, target.Name, StringComparison.Ordinal)) {
            throw new InvalidOperationException($"{node.Name} sent {envelopeType} to {destination.Address} directed at {named}");
          }
          await target.ReceiveAsync(envelope, envelopeType, _tick());
        }
      }
      if (!progressed) {
        return;
      }
    }
    throw new InvalidOperationException("the wire did not quiesce: the protocol is not converging");
  }

  /// <summary>The harness clock, a minute on from its last reading.</summary>
  private DateTimeOffset _tick() {
    _clock.Advance(TimeSpan.FromMinutes(1));
    return _clock.GetUtcNow();
  }

  /// <summary>The redelivery bundles <paramref name="answerer"/> has sent so far.</summary>
  public static List<RedeliveryComposite> BundlesFrom(IntegrityServiceNode answerer) => answerer.PublishedOf<RedeliveryComposite>();

  /// <summary>The repair requests <paramref name="consumer"/> has sent to <paramref name="origin"/> so far.</summary>
  public static List<RequestRedeliveryCommand> RepairsAsked(IntegrityServiceNode consumer, IntegrityServiceNode origin) => [.. consumer.Transport.Published
    .Where(p => p.Destination.Address == origin.RequestTopic && p.EnvelopeType?.Contains(nameof(RequestRedeliveryCommand), StringComparison.Ordinal) == true)
    .Select(p => consumer.Payload<RequestRedeliveryCommand>(p.Envelope))];

  // ===== reading the stores =====

  /// <summary>A count read from a store.</summary>
  public static async Task<long> CountAsync(TwoServiceStore store, string sql, params (string Name, object Value)[] parameters) {
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    return await IntegrityServiceNode.ScalarAsync(conn, sql, parameters);
  }

  /// <summary>A statement run on a store for its effect.</summary>
  public static async Task ExecuteAsync(TwoServiceStore store, string sql, params (string Name, object Value)[] parameters) {
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    await IntegrityServiceNode.ExecuteAsync(conn, sql, parameters);
  }

  /// <summary>
  /// The origin a store recorded for each of the events, as id=origin, ordered by id: <c>own</c> for an event the store
  /// holds as written there, <c>missing</c> for one it does not hold.
  /// </summary>
  public static async Task<string> OriginsAsync(IntegrityServiceNode node, IReadOnlyList<Guid> ids) {
    await using var conn = await IntegrityServiceNode.OpenAsync(node.Store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT string_agg(i.id::text || '=' || CASE WHEN e.event_id IS NULL THEN 'missing'
                                                  WHEN e.origin_service_id IS NULL THEN 'own'
                                                  ELSE e.origin_service_id::text END, ',' ORDER BY i.id)
      FROM unnest(@ids) AS i(id) LEFT JOIN wh_event_store e ON e.event_id = i.id
      """;
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The same events, each with the origin given, in the form <see cref="OriginsAsync"/> reads.</summary>
  public static string Expected(IReadOnlyList<Guid> ids, string origin) =>
    string.Join(',', ids.Order().Select(id => id.ToString() + "=" + origin));

  /// <summary>Each event a store holds of the stream: id, version, origin, origin position and version, for a diagnosis.</summary>
  public static async Task<string> DescribeAsync(IntegrityServiceNode node, Guid stream) {
    await using var conn = await IntegrityServiceNode.OpenAsync(node.Store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(format('%s v%s origin %s oseq %s over %s', event_id, version, origin_service_id,
        origin_commit_sequence, origin_stream_version), '; ' ORDER BY version), '')
      FROM wh_event_store WHERE stream_id = @s
      """;
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>
  /// The events a store's digests count in one origin's lane of a stream (the lane id the empty id for its own events).
  /// </summary>
  public static Task<long> LaneCountAsync(IntegrityServiceNode node, Guid stream, Guid lane) =>
    CountAsync(node.Store, "SELECT COALESCE(SUM(event_count), 0) FROM wh_stream_digests WHERE stream_id = @s AND origin_service_id = @o",
      ("s", stream), ("o", lane));

  /// <summary>The ledger rows a store holds against one origin, as text, for a diagnosis.</summary>
  public static async Task<string> LedgerAsync(IntegrityServiceNode node) {
    await using var conn = await IntegrityServiceNode.OpenAsync(node.Store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(string_agg(t::text, ';' ORDER BY t::text), '') FROM wh_integrity_ledger t";
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
