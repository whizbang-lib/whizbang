// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Stream-integrity Phase B: the origin-side checkpoint publisher advances the watermark through
/// the coordinator (one winner per window) and publishes one <see cref="IntegrityCheckpoint"/>
/// carrying the origin's identity and the window's per-(tenant, type) counts — INCLUDING empty
/// windows, because a missing checkpoint is the consumer's liveness alarm.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityCheckpointWorker.cs</code-under-test>
public class IntegrityCheckpointWorkerTests {

  /// <summary>
  /// Upper bound on every wait for a worker-emitted signal. Generous on purpose: it is a deadlock
  /// guard, not a timing assumption — the signals themselves are what the tests synchronize on.
  /// </summary>
  private static readonly TimeSpan _wait = TimeSpan.FromSeconds(20);

  [Test]
  public async Task RunCheckpointOnce_PublishesWindowWithOriginIdentityAsync() {
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow {
        FromCommitSequence = 5,
        ToCommitSequence = 9,
        Buckets = [
          new CheckpointBucket { TenantScope = "tenant-a", EventType = "Contracts.ThingCreated", Count = 3 },
          new CheckpointBucket { TenantScope = null, EventType = "Contracts.ProbeHappened", Count = 1 },
        ]
      }
    };
    var dispatcher = new CaptureDispatcher();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc");

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    var checkpoint = (IntegrityCheckpoint)dispatcher.Published.Single();
    await Assert.That(checkpoint.OriginServiceId).IsEqualTo(coordinator.LocalServiceId);
    await Assert.That(checkpoint.CheckpointStreamId).IsEqualTo(coordinator.LocalServiceId)
      .Because("one homogeneous ephemeral checkpoint stream per origin — the stream IS the origin.");
    await Assert.That(checkpoint.OriginServiceName).IsEqualTo("origin-svc")
      .Because("the service NAME is the directed-message Target a consumer repairs through.");
    await Assert.That(checkpoint.FromCommitSequence).IsEqualTo(5L);
    await Assert.That(checkpoint.ToCommitSequence).IsEqualTo(9L);
    await Assert.That(checkpoint.Buckets.Count).IsEqualTo(2);
    await Assert.That(checkpoint.Buckets[0].Count).IsEqualTo(3);
  }

  [Test]
  public async Task RunCheckpointOnce_CarriesThisServicesKeepSetHash_AndNoneWithoutAddressedDeliveryAsync() {
    // #2847, C18: the drift net rides the checkpoint with no new traffic; the field is additive, so the integrity rule
    // semantics do not move.
    var window = new IntegrityCheckpointWindow { FromCommitSequence = 1, ToCommitSequence = 2 };
    var withFleet = new CaptureDispatcher();
    var without = new CaptureDispatcher();

    await _buildWorker(new CheckpointCoordinator { Window = window }, withFleet, serviceName: "origin-svc", fleet: new HashedFleet("hash-o"))
      .RunCheckpointOnceAsync(CancellationToken.None);
    await _buildWorker(new CheckpointCoordinator { Window = window }, without, serviceName: "origin-svc")
      .RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(((IntegrityCheckpoint)withFleet.Published.Single()).DirectoryHash).IsEqualTo("hash-o");
    await Assert.That(((IntegrityCheckpoint)without.Published.Single()).DirectoryHash).IsNull();
  }

  private sealed class HashedFleet(string hash) : Whizbang.Core.Addressing.IAddressedDeliveryFleet {
    public string? OwnKeepSetHash => hash;

    public Task<Whizbang.Core.Addressing.AddressedDeliveryRetirement> RetireAsync(string serviceName, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

    public Task ObservePeerHashAsync(string serviceName, string? keepSetHash, CancellationToken cancellationToken) => Task.CompletedTask;
  }

  [Test]
  public async Task RunCheckpointOnce_EmptyWindow_StillPublishesAsync() {
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 }
    };
    var dispatcher = new CaptureDispatcher();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc");

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    var checkpoint = (IntegrityCheckpoint)dispatcher.Published.Single();
    await Assert.That(checkpoint.Buckets).IsEmpty()
      .Because("the first quiet window after a start still checkpoints (#2348: later ones wait for the heartbeat): " +
               "ABSENCE is the liveness alarm, so silence past the heartbeat must always be abnormal.");
  }

  [Test]
  public async Task RunCheckpointOnce_NullWindow_PublishesNothingAsync() {
    var coordinator = new CheckpointCoordinator { Window = null };
    var dispatcher = new CaptureDispatcher();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc");

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(dispatcher.Published).IsEmpty()
      .Because("null = unsupported engine OR another instance won this window's advance — " +
               "publishing would double-checkpoint the window.");
  }

  [Test]
  public async Task RunCheckpointOnce_ServiceIdentityNotYetKnown_PublishesNothingAndKeepsTheWindowAsync() {
    var coordinator = new CheckpointCoordinator {
      LocalServiceId = Guid.Empty,
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 5, ToCommitSequence = 9 }
    };
    var dispatcher = new CaptureDispatcher();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc");

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(dispatcher.Published).IsEmpty()
      .Because("the checkpoint stream IS the origin's id; with no id there is no stream to publish on, " +
               "and publishing anyway throws every cycle.");
    await Assert.That(coordinator.AdvanceCalls).IsEqualTo(0)
      .Because("advancing the watermark without publishing would lose that window's counts; " +
               "the next cycle, once the identity is known, checkpoints it instead.");
  }

  [Test]
  public async Task RunCheckpointOnce_WithTransport_PublishesToOwnEventTopicsAsync() {
    // THE ROUTING FIX: namespace-routing the checkpoint sends it to a control-plane topic no
    // consumer subscribes to (verified live: zero subscriptions — every checkpoint dropped at the
    // broker, origin tracking empty, the deep audit permanently inert). The checkpoint must ride
    // the ORIGIN'S OWN event topics — the ones its consumers already subscribe to — one publish
    // per DISTINCT topic across the origin's audited event types.
    var ordersType = typeof(CheckpointTopicProbes.Orders.OrdersProbeEvent);
    var usersType = typeof(CheckpointTopicProbes.Users.UsersProbeEvent);
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow {
        FromCommitSequence = 5,
        ToCommitSequence = 9,
        Buckets = [
          new CheckpointBucket { TenantScope = "tenant-a", EventType = TypeNameFormatter.Format(ordersType), Count = 3 },
        ]
      },
      // A historically-emitted type absent from this quiet window still gets coverage —
      // consumers of ITS topic need the heartbeat too.
      OwnAuditedEventTypes = [TypeNameFormatter.Format(ordersType), TypeNameFormatter.Format(usersType)],
    };
    var dispatcher = new CaptureDispatcher();
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc",
      transport: transport, catalog: new Catalog(ordersType, usersType));

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    var addresses = transport.Published.Select(p => p.Destination.Address).Order().ToList();
    await Assert.That(addresses).IsEquivalentTo([
      "whizbang.core.tests.workers.checkpointtopicprobes.orders",
      "whizbang.core.tests.workers.checkpointtopicprobes.users",
    ]).Because("one checkpoint per DISTINCT topic of the origin's audited event types (window " +
               "buckets UNION historical own-lane types) — exactly the topics its consumers " +
               "already subscribe to.");
    await Assert.That(transport.Published.All(p => p.EnvelopeType!.Contains(nameof(IntegrityCheckpoint)))).IsTrue();
    await Assert.That(transport.Published.All(p =>
        p.Destination.Metadata?["StreamId"].GetString() == coordinator.LocalServiceId.ToString())).IsTrue()
      .Because("session-enabled subscriptions dead-letter sessionless deliveries — every fan-out " +
               "destination must carry the checkpoint stream (the origin id) as its session key.");
    var payload = System.Text.Json.JsonSerializer.Deserialize<IntegrityCheckpoint>(
      ((MessageEnvelope<System.Text.Json.JsonElement>)transport.Published[0].Envelope).Payload.GetRawText(),
      JsonContextRegistry.CreateCombinedOptions())!;
    await Assert.That(payload.RequestTopic).IsEqualTo("origin.requests")
      .Because("the checkpoint carries the ORIGIN'S OWN request address (a topic it consumes) — " +
               "the only party that can name an origin-reachable topic is the origin itself.");
    await Assert.That(dispatcher.Published).IsEmpty()
      .Because("the namespace-routed publish went to a topic with no subscribers — it must be " +
               "replaced, not duplicated.");
  }

  [Test]
  public async Task RunCheckpointOnce_RegistryRoutedHost_PublishesToOwnEventTopicsAsync() {
    // Production hosts may route via the generated ITopicRegistry (+ optional topic routing
    // strategy) with NO IOutboxRoutingStrategy registered — the dispatcher supports both layers,
    // so the checkpoint fan-out must too, or those hosts silently fall back to the dead
    // namespace-routed publish this fix exists to replace.
    var ordersType = typeof(CheckpointTopicProbes.Orders.OrdersProbeEvent);
    var usersType = typeof(CheckpointTopicProbes.Users.UsersProbeEvent);
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 },
      OwnAuditedEventTypes = [TypeNameFormatter.Format(ordersType), TypeNameFormatter.Format(usersType)],
    };
    var dispatcher = new CaptureDispatcher();
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc",
      transport: transport, catalog: new Catalog(ordersType, usersType),
      outboxRouting: false, topicRegistry: new TopicRegistry(
        (ordersType, "app.orders"), (usersType, "app.users")));

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    var addresses = transport.Published.Select(p => p.Destination.Address).Order().ToList();
    await Assert.That(addresses).IsEquivalentTo(["app.orders", "app.users"])
      .Because("the fan-out honors the registry + topic-routing layer exactly as the dispatcher " +
               "does when no outbox routing strategy is registered.");
    await Assert.That(transport.Published.All(p =>
        p.Destination.Metadata?["StreamId"].GetString() == coordinator.LocalServiceId.ToString())).IsTrue()
      .Because("the registry-routed path needs the session key just as much as the strategy path.");
    await Assert.That(dispatcher.Published).IsEmpty();
  }

  [Test]
  public async Task RunCheckpointOnce_TransportButNoResolvableTypes_FallsBackToDispatcherAsync() {
    // No catalog (or nothing resolvable) means no topics can be derived — publish through the
    // dispatcher as before rather than silently dropping the heartbeat.
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 }
    };
    var dispatcher = new CaptureDispatcher();
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc",
      transport: transport, catalog: null);

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published).IsEmpty();
    var checkpoint = (IntegrityCheckpoint)dispatcher.Published.Single();
    await Assert.That(checkpoint.Buckets).IsEmpty();
  }

  [Test]
  public async Task ControlPlaneDestination_For_StampsSessionAndRoutingKeyAsync() {
    // Shared-inbox subscriptions filter on the message Subject (sys.Label) by namespace — a
    // publish with no routing key gets Subject "message" and is silently dropped by the broker
    // rule (no logs, no DLQ). The destination must carry the "{namespace}.{typename}" Subject.
    var streamId = TrackedGuid.New().Value;

    var destination = Whizbang.Core.Transports.ControlPlaneDestination.For(
      "inbox", streamId, typeof(IntegrityCheckpoint));

    await Assert.That(destination.Address).IsEqualTo("inbox");
    await Assert.That(destination.RoutingKey).IsEqualTo("whizbang.core.messaging.integritycheckpoint")
      .Because("the Subject is the ONLY thing the shared-inbox broker filter can match.");
    await Assert.That(destination.Metadata?["StreamId"].GetString()).IsEqualTo(streamId.ToString());
  }

  // ── helpers / fakes ─────────────────────────────────────────────────────

  // ========================================
  // Control class — TTL minted through mint.Checkpoints (topology arc phase 9)
  // ========================================

  [Test]
  public async Task RunCheckpointOnce_StampsTheMintedTtlOnEveryDestinationAsync() {
    // The worker does not compute a lifetime: it asks mint.Checkpoints, naming the cadence it runs on and, as the least a
    // checkpoint may live, how long it can be silent (#3497).
    var ordersType = typeof(CheckpointTopicProbes.Orders.OrdersProbeEvent);
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 5, ToCommitSequence = 9 },
      OwnAuditedEventTypes = [TypeNameFormatter.Format(ordersType)],
    };
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), serviceName: "origin-svc",
      transport: transport, catalog: new Catalog(ordersType),
      integrityOptions: new StreamIntegrityOptions { CheckpointIntervalSeconds = 60 });

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published).IsNotEmpty();
    foreach (var (_, Destination, _) in transport.Published) {
      await Assert.That(ControlMessageTtl.FromMetadata(Destination.Metadata))
        .IsEqualTo(TimeSpan.FromMinutes(17))
        .Because("the heartbeat plus two intervals: what a consumer waits before it calls this origin stale");
    }
  }

  [Test]
  public async Task RunCheckpointOnce_TtlTracksTheConfiguredCadenceAsync() {
    // The derivation is relative, not a constant: a host that slows its checkpoints must not end
    // up expiring them before the next one is even emitted.
    var ordersType = typeof(CheckpointTopicProbes.Orders.OrdersProbeEvent);
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 1, ToCommitSequence = 2 },
      OwnAuditedEventTypes = [TypeNameFormatter.Format(ordersType)],
    };
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), serviceName: "origin-svc",
      transport: transport, catalog: new Catalog(ordersType),
      integrityOptions: new StreamIntegrityOptions { CheckpointIntervalSeconds = 600 });

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(ControlMessageTtl.FromMetadata(transport.Published[0].Destination.Metadata))
      .IsEqualTo(TimeSpan.FromMinutes(35)).Because("15 minutes of heartbeat plus two intervals of ten");
  }

  [Test]
  public async Task RunCheckpointOnce_ControlClassDisabled_StampsNoTtlAsync() {
    // Killswitch parity with the transports: the pre-phase-9 destination shape exactly.
    var ordersType = typeof(CheckpointTopicProbes.Orders.OrdersProbeEvent);
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 1, ToCommitSequence = 2 },
      OwnAuditedEventTypes = [TypeNameFormatter.Format(ordersType)],
    };
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), serviceName: "origin-svc",
      transport: transport, catalog: new Catalog(ordersType),
      controlClass: new ControlClassOptions { Enabled = false });

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published).IsNotEmpty();
    await Assert.That(ControlMessageTtl.FromMetadata(transport.Published[0].Destination.Metadata)).IsNull();
  }

  [Test]
  public async Task RunCheckpointOnce_TtlStampDoesNotDisturbTheSessionKeyAsync() {
    // ControlPlaneDestination.WithSession REPLACES the metadata bag wholesale; stamping a TTL
    // after it must not become the thing that loses the session key (a sessionless delivery to a
    // session-enabled subscription is dead-lettered, silently).
    var ordersType = typeof(CheckpointTopicProbes.Orders.OrdersProbeEvent);
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 1, ToCommitSequence = 2 },
      OwnAuditedEventTypes = [TypeNameFormatter.Format(ordersType)],
    };
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), serviceName: "origin-svc",
      transport: transport, catalog: new Catalog(ordersType));

    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published[0].Destination.Metadata!["StreamId"].GetString())
      .IsEqualTo(coordinator.LocalServiceId.ToString());
    await Assert.That(ControlMessageTtl.FromMetadata(transport.Published[0].Destination.Metadata))
      .IsEqualTo(TimeSpan.FromMinutes(17));
  }

  [Test]
  public async Task WhenCheckpointsAreDisabled_TheWorkerParksInsteadOfExitingAsync() {
    // Returning would let the host observe a BackgroundService completing on its own, which reads
    // as a crashed worker. Parking keeps a deliberately-disabled checkpointer distinguishable from
    // one that died — and checkpoints are what let a consumer prove it has seen everything an
    // origin published, so the difference matters.
    //
    // The disabled branch's first statement is a log, which is the only thing it does before
    // parking; waiting on it is what makes "parked" distinguishable from "never scheduled", since
    // StartAsync merely dispatches ExecuteAsync to the thread pool.
    var logSignal = new FirstLogSignal();
    var worker = _buildWorker(
      new CheckpointCoordinator(), new CaptureDispatcher(), "svc",
      integrityOptions: new StreamIntegrityOptions { CheckpointsEnabled = false },
      logger: logSignal);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await logSignal.Logged.WaitAsync(_wait);

    // The claim in the name, asserted directly: the worker is still running here, not finished.
    await Assert.That(worker.ExecuteTask!.IsCompleted).IsFalse()
      .Because("a disabled checkpointer must PARK — a BackgroundService that completes on its own "
             + "is indistinguishable, to the host, from one that crashed");

    await worker.StopAsync(CancellationToken.None);
    await Assert.That(worker.ExecuteTask!.IsFaulted).IsFalse()
      .Because("unparking on shutdown is an ordinary stop, not a fault to report");
  }

  /// <summary>
  /// #2348: a checkpoint goes out when this service wrote an event a checkpoint counts since the last window. A window that
  /// holds none is not published until <see cref="StreamIntegrityOptions.CheckpointHeartbeatMinutes"/> has
  /// passed since the last one sent, so an idle origin sends a heartbeat every 15 minutes instead of a checkpoint every
  /// minute, and a consumer can still tell silence from loss. A moved window goes out on the next cycle, heartbeat or not.
  /// #3497 covers the window whose watermark rose over nothing this service wrote.
  /// </summary>
  /// <docs>resilience/stream-integrity#checkpoints-go-out-on-change</docs>
  [Test]
  public async Task RunCheckpointOnce_AnUnmovedWindow_WaitsForTheHeartbeat_AndAMovedOneGoesAtOnceAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero));
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 }
    };
    var dispatcher = new CaptureDispatcher();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc",
      integrityOptions: new StreamIntegrityOptions { CheckpointIntervalSeconds = 60, CheckpointHeartbeatMinutes = 15 },
      clock: clock);

    await worker.RunCheckpointOnceAsync(CancellationToken.None);   // the first one always goes: nothing sent yet
    var afterFirst = dispatcher.Published.Count;
    for (var minute = 1; minute < 15; minute++) {
      clock.Advance(TimeSpan.FromMinutes(1));
      await worker.RunCheckpointOnceAsync(CancellationToken.None);
    }
    var beforeHeartbeat = dispatcher.Published.Count;
    clock.Advance(TimeSpan.FromMinutes(1));
    await worker.RunCheckpointOnceAsync(CancellationToken.None);   // 15 minutes since the last one sent
    var afterHeartbeat = dispatcher.Published.Count;
    clock.Advance(TimeSpan.FromMinutes(1));
    coordinator.Window = new IntegrityCheckpointWindow {
      FromCommitSequence = 9,
      ToCommitSequence = 12,
      Buckets = [new CheckpointBucket { EventType = "Contracts.ThingCreated", Count = 1 }],
    };
    await worker.RunCheckpointOnceAsync(CancellationToken.None);   // an event this service wrote is in the window

    await Assert.That(afterFirst).IsEqualTo(1);
    await Assert.That(beforeHeartbeat).IsEqualTo(1).Because("an unmoved window is not sent before the heartbeat is due");
    await Assert.That(afterHeartbeat).IsEqualTo(2).Because("the heartbeat goes once 15 minutes passed since the last one sent");
    await Assert.That(dispatcher.Published.Count).IsEqualTo(3).Because("a moved window goes at once");
    await Assert.That(coordinator.AdvanceCalls).IsEqualTo(17).Because("every cycle still advances the watermark");
  }

  /// <summary>
  /// #3497: the watermark also rises over what this service received (a checkpoint from another service among it). A window
  /// that counts nothing this service wrote is not news: it waits for the heartbeat, and the watermark still advances.
  /// </summary>
  /// <docs>resilience/stream-integrity#checkpoints-go-out-on-change</docs>
  [Test]
  public async Task RunCheckpointOnce_AWatermarkThatRoseOverNothingCounted_WaitsForTheHeartbeatAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero));
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 }
    };
    var dispatcher = new CaptureDispatcher();
    var worker = _buildWorker(coordinator, dispatcher, serviceName: "origin-svc",
      integrityOptions: new StreamIntegrityOptions { CheckpointIntervalSeconds = 60, CheckpointHeartbeatMinutes = 15 },
      clock: clock);
    await worker.RunCheckpointOnceAsync(CancellationToken.None);   // the first after a start always goes

    for (var minute = 1; minute < 15; minute++) {
      clock.Advance(TimeSpan.FromMinutes(1));
      coordinator.Window = new IntegrityCheckpointWindow { FromCommitSequence = 8 + minute, ToCommitSequence = 9 + minute };
      await worker.RunCheckpointOnceAsync(CancellationToken.None);
    }
    var beforeHeartbeat = dispatcher.Published.Count;
    clock.Advance(TimeSpan.FromMinutes(1));
    coordinator.Window = new IntegrityCheckpointWindow { FromCommitSequence = 23, ToCommitSequence = 24 };
    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    await Assert.That(beforeHeartbeat).IsEqualTo(1)
      .Because("a received checkpoint raises the watermark; answering it with one of our own keeps two idle services sending forever");
    await Assert.That(dispatcher.Published.Count).IsEqualTo(2).Because("the heartbeat still goes once it is due");
    await Assert.That(((IntegrityCheckpoint)dispatcher.Published[1]).ToCommitSequence).IsEqualTo(24L)
      .Because("the heartbeat announces the watermark as it stands, over the windows that were not sent");
    await Assert.That(coordinator.AdvanceCalls).IsEqualTo(16).Because("every cycle still advances the watermark");
  }

  /// <summary>
  /// #2348: an origin that sends heartbeats is not stale between them. A consumer calls an origin stale only once its
  /// heartbeat plus two intervals have passed without a checkpoint, not after three intervals as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#checkpoints-go-out-on-change</docs>
  [Test]
  public async Task RunCheckpointOnce_AnOriginQuietForLessThanItsHeartbeat_IsNotStaleAsync() {
    var now = new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
    var clock = new FakeTimeProvider(now);
    var tracker = new IntegrityGapTracker();
    var quiet = TrackedGuid.New().Value;
    var gone = TrackedGuid.New().Value;
    tracker.RecordCheckpoint(quiet, "quiet-svc", now.AddMinutes(-14), "quiet.requests");
    tracker.RecordCheckpoint(gone, "gone-svc", now.AddMinutes(-18), "gone.requests");
    var logger = new FakeLogger<IntegrityCheckpointWorker>();
    var worker = _buildWorker(new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 }
    }, new CaptureDispatcher(), serviceName: "origin-svc",
      integrityOptions: new StreamIntegrityOptions { CheckpointIntervalSeconds = 60, CheckpointHeartbeatMinutes = 15 },
      logger: logger, clock: clock, tracker: tracker);

    await worker.RunCheckpointOnceAsync(CancellationToken.None);
    clock.Advance(TimeSpan.FromMinutes(1));
    var justStarted = _staleWarnings(logger).Count;
    clock.Advance(TimeSpan.FromMinutes(1.5));
    await worker.RunCheckpointOnceAsync(CancellationToken.None);

    var stale = logger.Collector.GetSnapshot().Select(r => r.Message).Where(m => m.Contains("has not checkpointed", StringComparison.Ordinal)).ToList();
    await Assert.That(justStarted).IsEqualTo(0)
      .Because("#3497: a consumer that just started has not yet read the checkpoints that waited for it");
    await Assert.That(stale.Count).IsEqualTo(1).Because("only the origin silent past its heartbeat plus two intervals is stale");
    await Assert.That(stale[0]).Contains("gone-svc");
  }

  /// <summary>
  /// #3497: a consumer that is down when a heartbeat goes out finds it waiting at the broker, and never calls the live origin
  /// stale, not in its first cycle either, before it read what waited.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-checkpoint-outlives-a-consumers-absence</docs>
  [Test]
  public async Task AConsumerDownForMinutesAroundAHeartbeat_NeverCallsTheLiveOriginStaleAsync() {
    var start = new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
    var clock = new FakeTimeProvider(start);
    var ordersType = typeof(CheckpointTopicProbes.Orders.OrdersProbeEvent);
    var originCoordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 },
      OwnAuditedEventTypes = [TypeNameFormatter.Format(ordersType)],
    };
    var wire = new CaptureTransport();
    var origin = _buildWorker(originCoordinator, new CaptureDispatcher(), serviceName: "live-svc",
      transport: wire, catalog: new Catalog(ordersType), clock: clock);
    var logger = new FakeLogger<IntegrityCheckpointWorker>();
    var tracker = new IntegrityGapTracker();
    var consumer = _consumer(tracker, logger, clock);
    var waiting = new List<DateTimeOffset>();   // when each checkpoint at the broker expires
    var sent = 0;

    for (var minute = 0; minute <= 45; minute++) {
      await origin.RunCheckpointOnceAsync(CancellationToken.None);
      for (; sent < wire.Published.Count; sent++) {
        waiting.Add(clock.GetUtcNow() + ControlMessageTtl.FromMetadata(wire.Published[sent].Destination.Metadata)!.Value);
      }
      if (minute == 19) {
        // A new process: what it knows is what the store kept, the checkpoint of minute 0.
        tracker = new IntegrityGapTracker();
        tracker.RecordCheckpoint(originCoordinator.LocalServiceId, "live-svc", start, "live.requests");
        consumer = _consumer(tracker, logger, clock);
      }
      if (minute is < 14 or >= 19) {
        await consumer.RunCheckpointOnceAsync(CancellationToken.None);
        if (waiting.Exists(expires => expires > clock.GetUtcNow())) {
          tracker.RecordCheckpoint(originCoordinator.LocalServiceId, "live-svc", clock.GetUtcNow(), "live.requests");
        }
        waiting.Clear();
      }
      clock.Advance(TimeSpan.FromMinutes(1));
    }

    await Assert.That(sent).IsEqualTo(4).Because("precondition: the start and the heartbeats of minutes 15, 30 and 45");
    await Assert.That(_staleWarnings(logger)).IsEmpty()
      .Because("the heartbeat of minute 15 waited for the consumer, down from minute 14 to 19");
  }

  /// <summary>
  /// #3497: an origin that is really gone is called stale at the time it was before: its heartbeat plus two intervals after
  /// its last checkpoint. A consumer that started since waits two intervals first, and then says so.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-checkpoint-outlives-a-consumers-absence</docs>
  [Test]
  [Arguments(0, 18)]    // running all along: the first cycle past 17 minutes
  [Arguments(30, 33)]   // started at minute 30: the first cycle past two intervals
  public async Task AnOriginThatIsGone_IsCalledStale_AtTheBoundAsync(int consumerStarts, int firstWarning) {
    var start = new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
    var clock = new FakeTimeProvider(start.AddMinutes(consumerStarts));
    var logger = new FakeLogger<IntegrityCheckpointWorker>();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "gone-svc", start, "gone.requests");
    var consumer = _consumer(tracker, logger, clock);

    var minute = consumerStarts;
    for (; minute < 60 && _staleWarnings(logger).Count == 0; minute++) {
      await consumer.RunCheckpointOnceAsync(CancellationToken.None);
      clock.Advance(TimeSpan.FromMinutes(1));
    }

    await Assert.That(minute - 1).IsEqualTo(firstWarning);
    await Assert.That(_staleWarnings(logger)[0]).Contains("gone-svc");
  }

  private static List<string> _staleWarnings(FakeLogger<IntegrityCheckpointWorker> logger) =>
    [.. logger.Collector.GetSnapshot().Select(r => r.Message).Where(m => m.Contains("has not checkpointed", StringComparison.Ordinal))];

  /// <summary>A consumer's checkpoint worker, which watches its origins; it has nothing of its own to say.</summary>
  private static IntegrityCheckpointWorker _consumer(IntegrityGapTracker tracker, ILogger<IntegrityCheckpointWorker> logger, TimeProvider clock) =>
    _buildWorker(new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow { FromCommitSequence = 9, ToCommitSequence = 9 }
    }, new CaptureDispatcher(), serviceName: "consumer-svc", logger: logger, clock: clock, tracker: tracker);

  /// <summary>#2348: the heartbeat defaults to 15 minutes.</summary>
  [Test]
  public async Task Options_CheckpointHeartbeatMinutes_DefaultsTo15Async() =>
    await Assert.That(new StreamIntegrityOptions().CheckpointHeartbeatMinutes).IsEqualTo(15);

  private static IntegrityCheckpointWorker _buildWorker(
      CheckpointCoordinator coordinator, CaptureDispatcher dispatcher, string serviceName,
      CaptureTransport? transport = null, IMessageTypeCatalog? catalog = null,
      bool outboxRouting = true, ITopicRegistry? topicRegistry = null,
      ControlClassOptions? controlClass = null, StreamIntegrityOptions? integrityOptions = null,
      ILogger<IntegrityCheckpointWorker>? logger = null, TimeProvider? clock = null, IntegrityGapTracker? tracker = null,
      Whizbang.Core.Addressing.IAddressedDeliveryFleet? fleet = null) {
    var services = new ServiceCollection();
    if (fleet is not null) {
      services.AddSingleton(fleet);
    }
    if (tracker is not null) {
      services.AddSingleton(tracker);
    }
    services.AddSingleton<ICheckpointMint>(new CheckpointMint(
      Options.Create(controlClass ?? new ControlClassOptions())));
    services.AddScoped<IWorkCoordinator>(_ => coordinator);
    services.AddSingleton<IDispatcher>(dispatcher);
    services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider(serviceName));
    if (transport is not null) {
      services.AddSingleton<ITransport>(transport);
      services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()));
      if (outboxRouting) {
        services.AddSingleton<IOutboxRoutingStrategy>(new DomainTopicOutboxStrategy());
      }
      var consumerOptions = new TransportConsumerOptions();
      consumerOptions.Destinations.Add(new TransportDestination("origin.requests"));
      services.AddSingleton(consumerOptions);
    }
    if (topicRegistry is not null) {
      services.AddSingleton(topicRegistry);
    }
    if (catalog is not null) {
      services.AddSingleton(catalog);
    }
    var sp = services.BuildServiceProvider();
    return new IntegrityCheckpointWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(integrityOptions ?? new StreamIntegrityOptions()),
      logger ?? NullLogger<IntegrityCheckpointWorker>.Instance,
      clock);
  }

  private sealed class CheckpointCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    private int _advanceCalls;

    public IntegrityCheckpointWindow? Window { get; set; }
    public Guid LocalServiceId { get; init; } = TrackedGuid.New().Value;
    public int AdvanceCalls => Volatile.Read(ref _advanceCalls);
    public List<string> OwnAuditedEventTypes { get; init; } = [];

    public Task<IReadOnlyList<string>> GetOwnAuditedEventTypesAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<string>>([.. OwnAuditedEventTypes]);

    public Task<IntegrityCheckpointWindow?> AdvanceIntegrityCheckpointAsync(CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _advanceCalls);
      return Task.FromResult(Window);
    }

    public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(LocalServiceId);
  }

  private sealed class CaptureDispatcher : FakeDispatcher, IDispatcher {
    public List<object> Published { get; } = [];

    public new Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData) {
      Published.Add(eventData!);
      return Task.FromResult<IDeliveryReceipt>(new FakeDeliveryReceipt());
    }
  }

  private sealed class InstanceProvider(string serviceName) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New().Value;
    public string ServiceName => serviceName;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  private sealed class TopicRegistry(params (Type Type, string Topic)[] map) : ITopicRegistry {
    public string? GetBaseTopic(Type messageType) =>
      map.Where(m => m.Type == messageType).Select(m => m.Topic).FirstOrDefault();
  }

  private sealed class Catalog(params Type[] eventTypes) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() =>
      [.. eventTypes.Select(t => new MessageTypeCatalogEntry(t, TypeNameFormatter.Format(t), "event", null))];
  }

  private sealed class CaptureTransport : ITransport {
    public List<(IMessageEnvelope Envelope, TransportDestination Destination, string? EnvelopeType)> Published { get; } = [];
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      lock (Published) {
        Published.Add((envelope, destination, envelopeType));
      }
      return Task.CompletedTask;
    }
    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
  }

  // ============================================================
  // Lifecycle and consumer-side liveness
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_WhenCheckpointsAreDisabled_ParksWithoutPublishingAsync(
      CancellationToken testToken) {
    // Checkpoints are what let every other service detect that this one's stream diverged, so
    // turning them off is a deliberate choice — and it has to mean nothing is published rather
    // than a worker that quietly still runs.
    var coordinator = new CheckpointCoordinator();
    var dispatcher = new CaptureDispatcher();
    // The disabled-path log is ExecuteAsync's first statement, so it is the proof the body ran.
    // Cancelling straight after StartAsync — which only SCHEDULES ExecuteAsync — can leave the
    // work item never dequeued at all, and the empty-dispatcher assertion below would then be
    // satisfied by a worker that never existed rather than one that declined to publish.
    var logSignal = new FirstLogSignal();
    var worker = _buildWorker(coordinator, dispatcher, "origin-svc",
      integrityOptions: new StreamIntegrityOptions { CheckpointsEnabled = false },
      logger: logSignal);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await logSignal.Logged.WaitAsync(testToken);
    var executeTask = worker.ExecuteTask!;
    await cts.CancelAsync();
    await executeTask.WaitAsync(_wait, testToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(executeTask.IsCompleted).IsTrue();
    await Assert.That(executeTask.IsFaulted).IsFalse()
      .Because("parking is not an error — a faulted worker reads as a crash on shutdown");
    await Assert.That(dispatcher.Published).IsEmpty()
      .Because("the worker demonstrably entered its body and still published nothing, which is "
             + "what the disabled flag has to mean");
  }

  [Test]
  [Timeout(30000)]
  public async Task RunCheckpointOnce_ReportsOriginsWhoseCheckpointsStoppedArrivingAsync(
      CancellationToken testToken) {
    // Every service is both origin and consumer. An origin that has gone quiet is itself an
    // integrity signal — its streams may be diverging with nothing left to announce it — so the
    // absence has to be reported rather than simply read as "no gaps".
    var coordinator = new CheckpointCoordinator {
      Window = new IntegrityCheckpointWindow {
        FromCommitSequence = 1,
        ToCommitSequence = 10,
        Buckets = [],
      },
    };
    var dispatcher = new CaptureDispatcher();
    var tracker = new IntegrityGapTracker();
    var staleOrigin = Guid.CreateVersion7();
    tracker.RecordCheckpoint(staleOrigin, "quiet-origin", DateTimeOffset.UtcNow.AddHours(-2));

    var services = new ServiceCollection();
    services.AddSingleton<ICheckpointMint>(new CheckpointMint(Options.Create(new ControlClassOptions())));
    services.AddScoped<IWorkCoordinator>(_ => coordinator);
    services.AddSingleton<IDispatcher>(dispatcher);
    services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider("origin-svc"));
    services.AddSingleton(tracker);
    var sp = services.BuildServiceProvider();

    var worker = new IntegrityCheckpointWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new StreamIntegrityOptions { CheckpointIntervalSeconds = 1 }),
      NullLogger<IntegrityCheckpointWorker>.Instance);

    await worker.RunCheckpointOnceAsync(testToken);

    var stale = tracker.GetStaleOrigins(TimeSpan.FromSeconds(3), DateTimeOffset.UtcNow);
    await Assert.That(stale.Any(o => o.OriginServiceId == staleOrigin)).IsTrue()
      .Because("an origin that stopped checkpointing is an integrity signal, not silence");
  }

  [Test]
  [Timeout(30000)]
  public async Task RunCheckpointOnce_OnAHostWithNoCoordinator_IsInertAsync(
      CancellationToken testToken) {
    // Schema-only and diagnostic hosts build the worker but have nothing to checkpoint with.
    // A dispatcher IS present, so the missing coordinator is the only thing making this host
    // different from a checkpointing one — and it is what the assertion below pins.
    var dispatcher = new CaptureDispatcher();
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider("origin-svc"));
    services.AddSingleton<IDispatcher>(dispatcher);
    var sp = services.BuildServiceProvider();

    var worker = new IntegrityCheckpointWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new StreamIntegrityOptions()),
      NullLogger<IntegrityCheckpointWorker>.Instance);

    await worker.RunCheckpointOnceAsync(testToken);

    await Assert.That(dispatcher.Published).IsEmpty()
      .Because("With no coordinator there is no advanced window and no watermark to describe, so "
             + "the worker must publish NOTHING — a checkpoint invented without one would claim "
             + "an empty commit range consumers would read as 'this origin has no gaps'.");
  }

  /// <summary>
  /// Counts checkpoint cycles and can fail the first one. The completion sources are what the
  /// loop tests wait on, so nothing waits on a duration.
  /// </summary>
  private sealed class CountingCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);
    public bool ThrowOnFirstCall { get; init; }
    public TaskCompletionSource FirstCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(TrackedGuid.New().Value);

    public Task<IReadOnlyList<string>> GetOwnAuditedEventTypesAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IntegrityCheckpointWindow?> AdvanceIntegrityCheckpointAsync(CancellationToken cancellationToken = default) {
      var n = Interlocked.Increment(ref _calls);

      if (n == 1) {
        FirstCall.TrySetResult();
        if (ThrowOnFirstCall) {
          throw new InvalidOperationException("transient checkpoint failure");
        }
      } else if (n == 2) {
        SecondCall.TrySetResult();
      }

      return Task.FromResult<IntegrityCheckpointWindow?>(null);
    }
  }

  private static IntegrityCheckpointWorker _loopWorker(
      CountingCoordinator coordinator, StreamIntegrityOptions options,
      ILogger<IntegrityCheckpointWorker>? logger = null) {
    var services = new ServiceCollection();
    services.AddScoped<IWorkCoordinator>(_ => coordinator);
    services.AddSingleton<IDispatcher>(new CaptureDispatcher());
    services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider("origin-svc"));
    var sp = services.BuildServiceProvider();

    return new IntegrityCheckpointWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(options),
      logger ?? NullLogger<IntegrityCheckpointWorker>.Instance);
  }

  /// <summary>
  /// Completes on the worker's first log call. On the checkpoints-disabled path that log is
  /// <c>ExecuteAsync</c>'s very first statement, so it is a deterministic "the body ran" signal for
  /// a branch whose only other observable is that nothing happens.
  /// </summary>
  private sealed class FirstLogSignal : ILogger<IntegrityCheckpointWorker> {
    private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Logged => _logged.Task;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
        TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      _logged.TrySetResult();
  }

  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_WhenACycleThrows_KeepsCheckpointingAsync(CancellationToken testToken) {
    // A checkpoint cycle talks to the database, so a transient fault there is expected. If the
    // loop let it escape, the worker would die silently for the remaining life of the process
    // and stream-integrity watermarks would simply stop advancing -- the failure looks like a
    // system with nothing to report rather than one that stopped reporting.
    var coordinator = new CountingCoordinator { ThrowOnFirstCall = true };
    var worker = _loopWorker(
      coordinator,
      new StreamIntegrityOptions { CheckpointIntervalSeconds = 1 });

    await worker.StartAsync(testToken);
    try {
      // Waits on the second cycle happening, not on any interval elapsing.
      await coordinator.SecondCall.Task.WaitAsync(TimeSpan.FromSeconds(20), testToken);
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(coordinator.Calls).IsGreaterThanOrEqualTo(2)
      .Because("the cycle after a failed one still has to run; one bad checkpoint is not a "
             + "reason to stop checkpointing");
  }

  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_WhenCheckpointsDisabled_RunsNoneAsync(CancellationToken testToken) {
    // Both halves in one test so the negative cannot pass vacuously: the enabled worker proves
    // this fixture really does drive cycles, and the disabled one then proves the flag is what
    // stops them rather than the fixture never having worked.
    var enabledCoordinator = new CountingCoordinator();
    var enabled = _loopWorker(
      enabledCoordinator,
      new StreamIntegrityOptions { CheckpointIntervalSeconds = 1 });

    await enabled.StartAsync(testToken);
    try {
      await enabledCoordinator.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(20), testToken);
    } finally {
      await enabled.StopAsync(CancellationToken.None);
    }

    await Assert.That(enabledCoordinator.Calls).IsGreaterThanOrEqualTo(1);

    var disabledCoordinator = new CountingCoordinator();
    // The disabled worker's first act is its "checkpoints disabled" log; waiting on it is what
    // makes the zero-cycle assertion below mean "the worker ran and declined to checkpoint"
    // instead of "StopAsync canceled the stopping token before the body was ever dequeued".
    var disabledLog = new FirstLogSignal();
    var disabled = _loopWorker(
      disabledCoordinator,
      new StreamIntegrityOptions { CheckpointsEnabled = false, CheckpointIntervalSeconds = 1 },
      logger: disabledLog);

    await disabled.StartAsync(testToken);
    await disabledLog.Logged.WaitAsync(testToken);
    await disabled.StopAsync(CancellationToken.None);

    await Assert.That(disabledCoordinator.Calls).IsEqualTo(0)
      .Because("checkpoints turned off means none are written, not merely fewer");
  }

}
