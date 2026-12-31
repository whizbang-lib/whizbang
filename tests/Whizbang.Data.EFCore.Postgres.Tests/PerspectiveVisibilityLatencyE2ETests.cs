// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Execution;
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
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// End-to-end "commit → perspective-visible" lock through the REAL pipeline: the commit becomes visible by the
/// NOTIFY-driven path, never by a backstop. An event committed via <c>commit_handler_result</c> flows through
/// <c>_emit_event_store_chain</c> (event store + <c>wh_perspective_events</c> + NOTIFY
/// <c>wh_committed</c> + instance-routed work doorbell), the commit-order stamper stamps its
/// <c>commit_sequence</c>, <see cref="ClaimWorker"/> claims the stream, and
/// <see cref="PerspectiveWorker"/> drain-fetches and applies it into <c>wh_per_order</c>.
///
/// <para>The regression this locks out: perspective visibility quantizing to the multi-second
/// backstop cadence instead of the NOTIFY-driven sub-second path. Two known failure shapes:
/// (1) the stamper not waking on <c>wh_committed</c>, leaving events unstamped until
/// <c>get_stream_events</c>' 5 s unstamped grace elapses; (2) a stamp wake that lands while an
/// older same-database transaction holds the ordering fence going back to sleep until the next
/// backstop tick instead of retrying on <see cref="CommitOrderStamperOptions.FencedRetryInterval"/>.</para>
///
/// <para>#3283: these tests asserted an unscaled wall-clock bound (1.5 s, 2.5 s fenced), which a loaded build server
/// broke with nothing wrong (1.75 s). They now assert the path, deterministically: every cadence is the production
/// default EXCEPT the two backstops that could deliver the commit without the NOTIFY path, which are turned off so only
/// that path can. The stamper's poll is an hour, so the row is stamped only by its commit wake (or, fenced, by
/// <see cref="CommitOrderStamperOptions.FencedRetryInterval"/>); a row the 5 s unstamped grace delivered unstamped is caught
/// by the stamp assertion. The claim loop's safety-net poll is off, so the stream is claimed only on a doorbell, and the
/// claim's own doorbell verdict (<see cref="SignalBusLivenessState"/>) must say so. The drain linger, the drain window and
/// every other cadence stay at their defaults. The waits are signals (the apply, the fenced stamp) with deadlines only
/// for failure. How long the path takes is printed, not asserted: a latency number belongs in a benchmark.</para>
/// <para>The fenced test also proves more than it did: with the stamper's 250 ms poll left on, a fenced stamp that went
/// back to sleep was re-stamped by the next poll, so the regression it names could not fail it.</para>
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgCommitOrderStamperWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/commit-sequence</docs>
[Category("Integration")]
[NotInParallel] // Turns backstops off for its own pipeline only; runs alone so a neighbor's commits never wake it.
[Category("Shard1")]
public class PerspectiveVisibilityLatencyE2ETests : EFCoreTestBase {

  /// <summary>
  /// The stamper's backstop poll, long enough that no stamp in these tests can come from it: only the commit's own wake
  /// (and, fenced, the fenced retry) stamps.
  /// </summary>
  private static readonly TimeSpan _noStamperBackstop = TimeSpan.FromHours(1);

  /// <summary>How long a test waits for a signal before failing: a deadline for a broken path, never a pass bound.</summary>
  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(60);

  /// <summary>All real components composed the way a booting pod composes them.</summary>
  private sealed class RealPipeline {
    public required ServiceProvider Services { get; init; }
    public required ServiceInstanceProvider InstanceProvider { get; init; }
    public required PgSharedNotifyConnection SharedConnection { get; init; }
    public required SignalBus Bus { get; init; }
    public required PgWorkNotificationListener Listener { get; init; }
    public required PgCommitOrderStamperWorker Stamper { get; init; }
    public required ClaimWorker ClaimWorker { get; init; }
    public required PerspectiveWorker PerspectiveWorker { get; init; }
    public required Task LeaderElected { get; init; }
    public required SignalBusLivenessState DoorbellVerdicts { get; init; }
  }

  private RealPipeline _composePipeline() {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging();
    services.AddScoped(_ => CreateDbContext());
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));
    services.AddScoped<IEventStore>(sp => new EFCoreEventStore<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));
    services.AddSingleton<IScopeContextAccessor>(new ScopeContextAccessor());
    services.AddOptions<Whizbang.Core.Configuration.WhizbangCoreOptions>();
    // The REAL generated runner registry (OrderPerspective ← SampleOrderCreatedEvent) — the same
    // registration production wiring invokes via the module-initializer callback. Registers
    // IPerspectiveRunnerRegistry + IEventTypeProvider + the scoped runners.
    services.AddPerspectiveRunners();
    // The real perspective persistence surface: IPerspectiveStore<Order> upserting wh_per_order.
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(WorkCoordinationDbContext), typeof(Order), "wh_per_order",
      new PostgresUpsertStrategy());
    var provider = services.BuildServiceProvider();
    var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

    var gate = new SchemaReadyGate();
    gate.MarkReady();

    var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
    // ONE instance identity everywhere: the listener's wh_work_i_<id> channel, the claim loop,
    // the perspective drain fetch, and the commit's instance_id must agree or leases and
    // doorbells route past each other.
    var instanceProvider = new ServiceInstanceProvider(config);

    // Production defaults on purpose — this test locks latency under real cadences; do not
    // neuter. Only the connection string + signaling mode are set; no polling overrides.
    var notificationOptions = new WhizbangNotificationOptions {
      DirectConnectionString = ConnectionString,
      SignalingMode = WorkSignalingMode.ListenNotify
    };

    var sharedConnection = new PgSharedNotifyConnection(
      Options.Create(notificationOptions),
      config,
      instanceProvider,
      NullLogger<PgSharedNotifyConnection>.Instance,
      connectionStringFallback: null,
      timeProvider: null);
    // #2046: the work listener and the stamper hear their doorbells on the instance's signal bus.
    var transport = new PostgresSignalTransport(
      Options.Create(notificationOptions), config, sharedConnection, instanceProvider,
      NullLogger<PostgresSignalTransport>.Instance);
    var bus = new SignalBus([transport], []);
    var listener = new PgWorkNotificationListener(bus, sharedConnection, NullLogger<PgWorkNotificationListener>.Instance);

    // Production defaults (FencedRetryInterval 250 ms, LeaderElectionRetry 1.5 s) except the backstop poll (#3283): an
    // hour, so a stamp here can only come from the commit wake or the fenced retry, the paths these tests lock.
    var stamper = new PgCommitOrderStamperWorker(
      Options.Create(notificationOptions),
      Options.Create(new CommitOrderStamperOptions { PollingInterval = _noStamperBackstop }),
      config,
      bus,
      NullLogger<PgCommitOrderStamperWorker>.Instance,
      dutyElector: new Whizbang.Data.EFCore.Postgres.Tests.TestSupport.GrantingDutyElector());
    var leaderTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    stamper.OnBecameLeader += () => leaderTcs.TrySetResult();

    // Same concrete channel classes production DI wires (WorkerPipelineExtensions): ClaimWorker
    // writes claimed perspective stream ids into the SAME IPerspectiveDrainChannel instance the
    // PerspectiveWorker consumes.
    var harness = new PerspectiveWorkerTestHarness();

    // Production defaults except the safety-net poll (#3283): off, so with the NOTIFY gate healthy the stream can only be
    // claimed on its doorbell. The drain linger (tight polls for a while after fresh work) stays on: it is part of the
    // fast path, the pickup for a claim that ran before the stamp. The NOTIFY signaling gate is wired exactly as
    // production DI wires it (INotifySignalingGate → the PgSharedNotifyConnection singleton). The doorbell verdicts are
    // the claim loop's own record of whether a discovery was rung or found by a poll.
    var doorbellVerdicts = new SignalBusLivenessState();
    var claimWorker = new ClaimWorker(
      scopeFactory: scopeFactory,
      instanceProvider: instanceProvider,
      notificationListener: listener,
      options: Options.Create(new ClaimWorkerOptions { EnableSafetyNetPoll = false }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: harness.ChannelWriter,
      perspectiveDrainChannel: harness.DrainChannel,
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: sharedConnection,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance,
      busLiveness: doorbellVerdicts);

    // Production defaults on purpose (300 ms drain sliding window, 4 drain consumers,
    // burst-driven wake via the NOTIFY listener) — this test locks latency under real
    // cadences; do not neuter.
    var perspectiveWorker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: scopeFactory,
      options: Options.Create(new PerspectiveWorkerOptions()),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(NullLogger<InstantCompletionStrategy>.Instance),
      // The registry registration above also registers the real event-type provider; the worker used to
      // pick it up lazily from a scope, which the required parameter no longer does.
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
      perspectiveCompletionChannel: harness.CompletionCapture,
      failureChannel: harness.FailureCapture,
      leaseRenewalChannel: new CapturingLeaseRenewalChannel(),
      perspectiveDrainChannel: harness.DrainChannel,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: listener,
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(new PerspectiveWorkerOptions())).Value));

    return new RealPipeline {
      Services = provider,
      InstanceProvider = instanceProvider,
      SharedConnection = sharedConnection,
      Bus = bus,
      Listener = listener,
      Stamper = stamper,
      ClaimWorker = claimWorker,
      PerspectiveWorker = perspectiveWorker,
      LeaderElected = leaderTcs.Task,
      DoorbellVerdicts = doorbellVerdicts
    };
  }

  /// <summary>
  /// Startup sequence + readiness gates (bounded waits, all BEFORE the measurement window —
  /// same style as ClaimWorkerNotificationWakeIntegrationTests). If the NOTIFY gate is
  /// unhealthy everything falls back to tight polling and the measured numbers lie, so the
  /// health asserts here refuse to open the measurement window.
  /// </summary>
  private static async Task _startAndAwaitReadyAsync(RealPipeline pipeline, CancellationToken ct) {
    await ((IHostedService)pipeline.SharedConnection).StartAsync(ct);
    await pipeline.Bus.StartAsync(ct);
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    while (!pipeline.SharedConnection.IsAvailable && DateTimeOffset.UtcNow < deadline) { await Task.Delay(50, ct); }
    await ((IHostedService)pipeline.Listener).StartAsync(ct);

    await pipeline.Stamper.StartAsync(ct);
    await pipeline.LeaderElected.WaitAsync(TimeSpan.FromSeconds(15), ct);

    await pipeline.ClaimWorker.StartAsync(ct);
    await pipeline.PerspectiveWorker.StartAsync(ct);
    await pipeline.PerspectiveWorker.StartupScanComplete.WaitAsync(TimeSpan.FromSeconds(15), ct);
    while (!pipeline.Listener.IsHealthy && DateTimeOffset.UtcNow < deadline) { await Task.Delay(50, ct); }

    await Assert.That(pipeline.SharedConnection.IsAvailable).IsTrue()
      .Because("an unavailable shared NOTIFY connection degrades every worker to backstop polling — the latency measurement would lie");
    await Assert.That(pipeline.Listener.IsHealthy).IsTrue()
      .Because("an unhealthy listener degrades ClaimWorker/PerspectiveWorker to backstop polling — the latency measurement would lie");
  }

  /// <summary>
  /// Stops everything in reverse start order. Each step is bounded, so a component that does not stop
  /// fails the test naming it, instead of running into the test's own timeout with no clue where it hung.
  /// </summary>
  private static async Task _stopAsync(RealPipeline pipeline) {
    await _stopStepAsync("PerspectiveWorker", () => pipeline.PerspectiveWorker.StopAsync(CancellationToken.None));
    await _stopStepAsync("ClaimWorker", () => pipeline.ClaimWorker.StopAsync(CancellationToken.None));
    await _stopStepAsync("commit-order stamper", () => pipeline.Stamper.StopAsync(CancellationToken.None));
    await _stopStepAsync("notification listener", () => ((IHostedService)pipeline.Listener).StopAsync(CancellationToken.None));
    await _stopStepAsync("shared notify connection", () => ((IHostedService)pipeline.SharedConnection).StopAsync(CancellationToken.None));
    await _stopStepAsync("service provider", () => pipeline.Services.DisposeAsync().AsTask());
  }

  private static async Task _stopStepAsync(string component, Func<Task> stop) {
    try {
      await stop().WaitAsync(TimeSpan.FromSeconds(30));
    } catch (TimeoutException ex) {
      throw new TimeoutException($"The {component} did not stop within 30 s during teardown.", ex);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task CommitToPerspectiveVisible_IsStampedByTheCommitWake_AndClaimedOnItsDoorbellAsync(CancellationToken cancellationToken) {
    var pipeline = _composePipeline();
    try {
      await using var conn = new NpgsqlConnection(ConnectionString);
      await conn.OpenAsync(cancellationToken);
      await _registerInstanceAsync(conn, pipeline.InstanceProvider.InstanceId);
      await _seedPerspectiveAssociationAsync(conn);

      await _startAndAwaitReadyAsync(pipeline, cancellationToken);

      var streamId = (Guid)TrackedGuid.New();
      var eventId = (Guid)TrackedGuid.New();
      var applied = _appliedSignal(pipeline, streamId, out var sw);

      var request = _buildCommitRequest(pipeline.InstanceProvider, streamId, eventId);
      sw.Start();
      await _commitViaHandlerResultAsync(conn, request, cancellationToken);

      var elapsed = await _awaitSignalAsync(applied, "the perspective worker to apply the committed event", cancellationToken);
      Console.WriteLine($"commit → perspective-visible: {elapsed.TotalMilliseconds:F0} ms (printed, not asserted)");

      await _assertDeliveredByTheNotifyPathAsync(pipeline, conn, streamId, eventId,
        stampedBy: "the stamper's wake on the commit's wh_committed NOTIFY, the only stamp path left on", cancellationToken);
    } finally {
      await _stopAsync(pipeline);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task CommitToPerspectiveVisible_FencedByOpenSameDbTransaction_IsStampedByTheFencedRetryAsync(CancellationToken cancellationToken) {
    var pipeline = _composePipeline();
    try {
      await using var conn = new NpgsqlConnection(ConnectionString);
      await conn.OpenAsync(cancellationToken);
      await _registerInstanceAsync(conn, pipeline.InstanceProvider.InstanceId);
      await _seedPerspectiveAssociationAsync(conn);

      await _startAndAwaitReadyAsync(pipeline, cancellationToken);

      // The fence: a same-database write transaction opened BEFORE the commit. The temp-table
      // INSERT forces xid assignment, so the per-database ordering fence holds every row
      // committed after this point unstamped until the blocker resolves.
      await using var blockerConn = new NpgsqlConnection(ConnectionString);
      await blockerConn.OpenAsync(cancellationToken);
      await using var blockerTx = await blockerConn.BeginTransactionAsync(cancellationToken);
      await using (var blockerCmd = blockerConn.CreateCommand()) {
        blockerCmd.Transaction = blockerTx;
        blockerCmd.CommandText =
          "CREATE TEMP TABLE wh_fence_blocker(x int) ON COMMIT DROP; INSERT INTO wh_fence_blocker VALUES (1)";
        _ = await blockerCmd.ExecuteNonQueryAsync(cancellationToken);
      }

      var streamId = (Guid)TrackedGuid.New();
      var eventId = (Guid)TrackedGuid.New();
      var applied = _appliedSignal(pipeline, streamId, out var sw);
      // The signal the fence held: a stamp that found the row pending and stamped nothing. Nothing else was pending
      // before the commit, so the first such stamp is the commit's own wake meeting the fence.
      var fencedStamp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      pipeline.Stamper.OnStampCompleted += stamped => {
        if (stamped == 0) {
          fencedStamp.TrySetResult();
        }
      };

      var request = _buildCommitRequest(pipeline.InstanceProvider, streamId, eventId);
      sw.Start();
      await _commitViaHandlerResultAsync(conn, request, cancellationToken);

      // The rollback waits on that signal, not on a sleep: the commit's wake has now fired and stamped nothing, and it
      // will not repeat. With the stamper's poll an hour, only the fenced retry can stamp the row after this.
      await fencedStamp.Task.WaitAsync(_signalDeadline, cancellationToken);
      await blockerTx.RollbackAsync(cancellationToken);

      var elapsed = await _awaitSignalAsync(applied, "the perspective worker to apply the fenced event", cancellationToken);
      Console.WriteLine($"commit → perspective-visible (fenced): {elapsed.TotalMilliseconds:F0} ms (printed, not asserted)");

      await _assertDeliveredByTheNotifyPathAsync(pipeline, conn, streamId, eventId,
        stampedBy: "the fenced retry (CommitOrderStamperOptions.FencedRetryInterval) after the fence cleared; a stamp "
          + "that went back to sleep instead would wait out the backstop, and visibility would quantize to it (issue #677)",
        cancellationToken);
    } finally {
      await _stopAsync(pipeline);
    }
  }

  /// <summary>Completes with the time since <paramref name="sw"/> started when the stream's event has been applied.</summary>
  private static TaskCompletionSource<TimeSpan> _appliedSignal(RealPipeline pipeline, Guid streamId, out Stopwatch sw) { // review-checks:allow a print-only stopwatch: the elapsed time is reported, never asserted (#3283)
    var watch = new Stopwatch(); // review-checks:allow the elapsed time is printed for a reader, never asserted (#3283)
    sw = watch; // review-checks:allow the same print-only stopwatch, handed to the caller to start
    var applied = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
    pipeline.PerspectiveWorker.OnPerspectiveEventProcessed += e => {
      if (e.StreamId == streamId) {
        applied.TrySetResult(watch.Elapsed);
      }
    };
    return applied;
  }

  private static async Task<TimeSpan> _awaitSignalAsync(TaskCompletionSource<TimeSpan> signal, string what, CancellationToken ct) {
    try {
      return await signal.Task.WaitAsync(_signalDeadline, ct);
    } catch (TimeoutException ex) {
      throw new TimeoutException(
        $"Waited {_signalDeadline} for {what}. With the backstops off, only the NOTIFY-driven path delivers it: "
        + "a path that does not wake never delivers.", ex);
    }
  }

  /// <summary>
  /// The applied event came by the NOTIFY-driven path: it was stamped (so the 5 s unstamped grace did not deliver it
  /// unstamped), and the claim that found its stream was rung by a doorbell, not discovered by a poll.
  /// </summary>
  private static async Task _assertDeliveredByTheNotifyPathAsync(
      RealPipeline pipeline, NpgsqlConnection conn, Guid streamId, Guid eventId, string stampedBy, CancellationToken ct) {
    await Assert.That((await _commitSequenceAsync(conn, eventId, ct)).HasValue).IsTrue()
      .Because($"the event must be stamped by {stampedBy}; an unstamped apply is the 5 s grace backstop delivering it");
    await Assert.That(pipeline.DoorbellVerdicts.DoorbellEvaluations).IsGreaterThanOrEqualTo(1)
      .Because("the claim that found the stream judged how it was found");
    await Assert.That(pipeline.DoorbellVerdicts.ConsecutiveMissedDoorbells).IsEqualTo(0)
      .Because("the stream was claimed on its doorbell (wh_committed → instance-routed work NOTIFY), not found by a poll");
    await Assert.That(await _countOrderRowsAsync(conn, streamId, ct)).IsEqualTo(1L)
      .Because("the completion signal fires after the wh_per_order upsert committed, so the row must be readable");
  }

  // ============================================================================
  // helpers
  // ============================================================================

  /// <summary>
  /// claim_work only hands work to registered instances; register the pipeline's identity
  /// before any worker starts (ClaimWorker's initial heartbeat would also do this, but the
  /// commit's owner-routed NOTIFY must already resolve to a live instance).
  /// </summary>
  private static async Task _registerInstanceAsync(NpgsqlConnection conn, Guid instanceId) {
    await using var reg = conn.CreateCommand();
    reg.CommandText = @"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'latency-svc', 'latency-host', 1, NOW(), NOW(), '{}'::jsonb)
      ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = NOW()";
    reg.Parameters.AddWithValue("id", instanceId);
    await reg.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Registers the perspective association so _emit_event_store_chain auto-creates the
  /// wh_perspective_events row for OrderPerspective when the event lands in wh_event_store.
  /// Uses the framework's own type-name helpers so the stored strings match what the
  /// generated registry and the SQL normalizer produce.
  /// </summary>
  private static async Task _seedPerspectiveAssociationAsync(NpgsqlConnection conn) {
    var eventType = TypeNameFormatter.Format(typeof(SampleOrderCreatedEvent));
    var perspectiveName = TypeNameFormatter.GetPerspectiveName(typeof(OrderPerspective));
    await using var assoc = conn.CreateCommand();
    assoc.CommandText = @"
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name,
         normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @eventType, 'perspective', @target, 'latency-svc',
              @eventType, NOW(), NOW())
      ON CONFLICT DO NOTHING";
    assoc.Parameters.AddWithValue("eventType", eventType);
    assoc.Parameters.AddWithValue("target", perspectiveName);
    await assoc.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Builds the commit_handler_result request carrying one handler-emitted event. The envelope
  /// is a REAL MessageEnvelope serialized with the combined JSON options, so the payload the
  /// SQL chain extracts into wh_event_body round-trips through the drain path's typed
  /// deserialization into SampleOrderCreatedEvent.
  /// </summary>
  private static string _buildCommitRequest(IServiceInstanceProvider instance, Guid streamId, Guid eventId) {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var payload = new SampleOrderCreatedEvent { OrderId = new TestOrderId(streamId), Amount = 118.42m };
    var payloadJson = JsonSerializer.Serialize(payload, jsonOptions.GetTypeInfo(typeof(SampleOrderCreatedEvent)));
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(eventId),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
      Payload = JsonElement.Parse(payloadJson)
    };
    var envelopeJson = JsonSerializer.Serialize(envelope, jsonOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
    var eventType = TypeNameFormatter.Format(typeof(SampleOrderCreatedEvent));

    return $$"""
      {
        "instance_id": "{{instance.InstanceId}}",
        "service_name": "{{instance.ServiceName}}",
        "host_name": "{{instance.HostName}}",
        "process_id": {{instance.ProcessId}},
        "new_outbox_messages": [{
          "MessageId": "{{eventId}}",
          "Destination": "order-events",
          "MessageType": "{{eventType}}",
          "EnvelopeType": null,
          "Envelope": {{envelopeJson}},
          "Metadata": {},
          "Scope": null,
          "StreamId": "{{streamId}}",
          "IsEvent": true
        }]
      }
      """;
  }

  /// <summary>The real write path: one atomic commit_handler_result call.</summary>
  private static async Task _commitViaHandlerResultAsync(NpgsqlConnection conn, string request, CancellationToken ct) {
    await using var call = conn.CreateCommand();
    call.CommandText = "SELECT commit_handler_result(@req::jsonb)";
    call.Parameters.AddWithValue("req", request);
    _ = await call.ExecuteScalarAsync(ct);
    // 146 (#720): the commit queued its doorbells; the coordinator rings right after the commit, and
    // this raw call models that ring so the measured latency is the production path's.
    // Rings the way the driver rings: DoorbellRinger loops until a call rings nothing. A single raw
    // call rings one batch and stops, and since migration 206 a second ringer that finds the turn
    // held returns at once trusting the holder to drain, so a raw holder can strand a doorbell (#1344).
    _ = await DoorbellRinger.RingAsync(conn, DoorbellRinger.FUNCTION_NAME, null, ct);
  }

  private static async Task<long?> _commitSequenceAsync(NpgsqlConnection conn, Guid eventId, CancellationToken ct) {
    await using var read = conn.CreateCommand();
    read.CommandText = "SELECT commit_sequence FROM wh_event_store WHERE event_id = @eid";
    read.Parameters.AddWithValue("eid", eventId);
    return await read.ExecuteScalarAsync(ct) is long sequence ? sequence : null;
  }

  private static async Task<long> _countOrderRowsAsync(NpgsqlConnection conn, Guid streamId, CancellationToken ct) {
    await using var verify = conn.CreateCommand();
    verify.CommandText = "SELECT count(*) FROM wh_per_order WHERE id = @sid";
    verify.Parameters.AddWithValue("sid", streamId);
    return (long)(await verify.ExecuteScalarAsync(ct))!;
  }
}
