// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Unit tests (no Postgres) for the stream-integrity R1b bridge: <see cref="RedeliveryRequestReceptor"/>
/// turns a received <see cref="RequestRedeliveryCommand"/> into a coordinator selection pumped back to
/// the wire as composites targeted at the requester, with the requester's MaxEvents clamped by the
/// origin's <see cref="RedeliveryPumpOptions.MaxEventsPerRequest"/>; and
/// <see cref="RedeliveryRequestReceptorRegistrar"/> runtime-registers it at the three default stages.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/RedeliveryRequestReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/RedeliveryRequestReceptorRegistrar.cs</code-under-test>
[NotInParallel("RedeliveryBuildGate")]   // the receptor's per-process build gate is shared state
[Category("Shard1")]
public partial class RedeliveryRequestReceptorTests {

  [Test]
  public async Task Receptor_MapsSelectionAndPublishesTargetedCompositesAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var streamId = TrackedGuid.New().Value;
    var e1 = TrackedGuid.New().Value;
    var e2 = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(streamId, e1, 1), _evt(streamId, e2, 2)];
    await using var sp = _buildProvider(coordinator, transport, serializer);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    var typeFilter = new List<string> { "Contracts.ProbeHappened" };
    var streamFilter = new List<Guid> { streamId };
    await receptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      TenantScope = "tenant-a",
      EventTypes = typeFilter,
      StreamIds = streamFilter,
      FromCommitSequence = 10,
      ToCommitSequence = 99,
      MaxEvents = 5,
      RequesterService = "damaged-svc",
      Topic = "events-topic",
      StateOnly = true
    });

    var request = coordinator.Requests[0];
    await Assert.That(request.TenantScope).IsEqualTo("tenant-a");
    await Assert.That(request.EventTypes).IsEquivalentTo(typeFilter);
    await Assert.That(request.StreamIds).IsEquivalentTo(streamFilter);
    await Assert.That(request.FromCommitSequence).IsEqualTo(10L);
    await Assert.That(request.ToCommitSequence).IsEqualTo(99L);
    await Assert.That(request.MaxEvents).IsEqualTo(5)
      .Because("a requested cap below the origin's cap passes through unclamped.");

    await Assert.That(transport.Published.Count).IsEqualTo(1);
    var (envelope, destination, _) = transport.Published[0];
    await Assert.That(destination.Address).IsEqualTo("events-topic");
    await Assert.That(ControlMessageTtl.FromMetadata(destination.Metadata)).IsEqualTo(TimeSpan.FromMinutes(60))
      .Because("#2078: a redelivery answer is an integrity control message, so it expires at the broker");
    await Assert.That(envelope.Target).IsEqualTo("damaged-svc")
      .Because("re-delivery bundles are DIRECTED at the requester — every other consumer discards them.");
    var composite = serializer.Captured[0].Payload;
    await Assert.That(composite.InnerEventIds).IsEquivalentTo([e1, e2])
      .Because("original event ids ride the bundle — identity is what makes convergence idempotent.");
    await Assert.That(composite.OriginServiceId).IsEqualTo(coordinator.LocalServiceId)
      .Because("the receptor names THIS origin on the bundle so repaired children recount under " +
               "the origin identity Phase B accounting keys on.");
    await Assert.That(composite.InnerCommitSequences).IsEquivalentTo([(long?)1, 2])
      .Because("each child's ORIGINAL commit sequence rides the bundle.");
    await Assert.That(transport.Published[0].Envelope.StateOnly).IsTrue()
      .Because("the requester's StateOnly intent (backfill vs repair) rides through to the bundles.");
  }

  [Test]
  public async Task Receptor_ClampsMaxEventsToTheOriginCapAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    await using var sp = _buildProvider(coordinator, transport,
      options: new RedeliveryPumpOptions { MaxEventsPerRequest = 100 });
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      MaxEvents = 50_000,
      RequesterService = "svc",
      Topic = "t"
    });
    await Assert.That(coordinator.Requests[0].MaxEvents).IsEqualTo(100)
      .Because("the origin owns its storm cap — a requester can never raise it " +
               "(SelectPageSize defaults above this cap, so the first page IS the cap).");

    await receptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      MaxEvents = null,
      RequesterService = "svc",
      Topic = "t"
    });
    await Assert.That(coordinator.LastRequest!.MaxEvents).IsEqualTo(100)
      .Because("an unspecified request cap defaults to the origin's configured cap.");
  }

  [Test]
  public async Task Receptor_PagesWideSelections_KeysetAdvancesAndEverythingPublishesAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var s1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    var s2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    var ids = new[] {
      TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value,
      TrackedGuid.New().Value, TrackedGuid.New().Value
    };
    coordinator.Selection = [
      _evt(s1, ids[0], 1), _evt(s1, ids[1], 2), _evt(s1, ids[2], 3),
      _evt(s2, ids[3], 1), _evt(s2, ids[4], 2)
    ];
    await using var sp = _buildProvider(coordinator, transport, serializer,
      new RedeliveryPumpOptions { SelectPageSize = 2, MaxEventsPerRequest = 100 });
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand { RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)), RequesterService = "svc", Topic = "t" });

    // Memory bound: every select asked for at most one page.
    foreach (var request in coordinator.Requests) {
      await Assert.That(request.MaxEvents).IsEqualTo(2)
        .Because("the origin selects in pages — materializing the whole cap at once has OOM-killed " +
                 "origins answering their first full audit.");
    }
    await Assert.That(coordinator.Requests[0].AfterStreamId).IsNull();
    await Assert.That(coordinator.Requests[1].AfterStreamId).IsEqualTo(s1);
    await Assert.That(coordinator.Requests[1].AfterVersion).IsEqualTo(2L)
      .Because("each page continues strictly after the previous page's last (stream, version).");

    var innerIds = serializer.Captured.SelectMany(c => c.Payload.InnerEventIds!).ToList();
    await Assert.That(innerIds).IsEquivalentTo(ids)
      .Because("paging must not lose or duplicate any selected event across page boundaries.");
  }

  [Test]
  public async Task Receptor_ConcurrentRequests_BuildOneAtATimeAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    coordinator.BlockFirstSelect = release;
    // The service's own gate, so no other build in the process can hold it.
    var buildGate = new RedeliveryBuildGate();
    await using var sp = _buildProvider(coordinator, transport, buildGate: buildGate);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    // A builds: it holds the gate and parks inside its select.
    var taskA = _handleAsync(receptor, new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      EventTypes = ["A"],
      RequesterService = "svc-a",
      Topic = "t"
    });
    await coordinator.FirstSelectEntered.Task;
    await Assert.That(buildGate.Building).IsTrue();

    // B arrives while A builds: it waits at the gate, and its select has not begun.
    var taskB = _handleAsync(receptor, new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      EventTypes = ["B"],
      RequesterService = "svc-b",
      Topic = "t"
    });
    await buildGate.WhenQueuedAsync(1);
    await Assert.That(coordinator.SelectLog).IsEquivalentTo(["A"])
      .Because("one repair build at a time per service: concurrent request bursts multiplying " +
               "page+serialization footprints is exactly what OOM-killed origins.");

    release.SetResult();
    await taskA;
    await taskB;
    await Assert.That(coordinator.SelectLog[0]).IsEqualTo("A");
    await Assert.That(coordinator.SelectLog).Contains("B")
      .Because("the queued request still runs to completion once the gate frees.");
    await Assert.That(buildGate.Building).IsFalse();
  }

  [Test]
  public async Task Receptor_EmptySelection_AnswersWithOneEmptyBundleAsync() {
    var coordinator = new SelectingCoordinator();   // Selection stays empty
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    await using var sp = _buildProvider(coordinator, transport, serializer);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand { RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)), RequesterService = "svc", Topic = "t" });

    await Assert.That(transport.Published.Count).IsEqualTo(1)
      .Because("#2703: a request is always answered; nothing selected is an empty answer, never silence");
    var bundle = serializer.Captured.Single().Payload;
    await Assert.That(bundle.InnerEventIds).IsEmpty();
    await Assert.That((bundle.AnswerContinues, bundle.AnswerBundleCount)).IsEqualTo((false, (int?)1));
    await Assert.That(bundle.NotServedEventTypes).IsNull().Because("the request named no type");
  }

  [Test]
  public async Task Receptor_MissingInfrastructure_IsInertAsync() {
    // Transport and serializer ARE wired; the coordinator — the piece that decides WHAT to ship —
    // is not. Wiring the one component that can show a side effect is what makes "inert" observable
    // rather than merely "did not throw": an empty provider has nothing to publish through.
    var transport = new CaptureTransport();
    var services = new ServiceCollection();
    services.AddSingleton<ITransport>(transport);
    services.AddSingleton<IEnvelopeSerializer>(new CaptureSerializer());
    services.AddSingleton(Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped }));
    await using var sp = services.BuildServiceProvider();
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    // Must not throw — a host without the re-delivery infrastructure ignores the command.
    await receptor.HandleAsync(new RequestRedeliveryCommand { RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)), RequesterService = "svc", Topic = "t" });

    await Assert.That(transport.Published).IsEmpty()
      .Because("an origin that cannot select anything has nothing to repair with — it must ignore the "
             + "request outright, never ship an empty or half-built bundle the requester would then "
             + "count as a repair.");
  }

  [Test]
  public async Task Registrar_RegistersReceptorAtThreeDefaultStagesAsync() {
    var registry = new RecordingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    await using var sp = services.BuildServiceProvider();
    var registrar = new RedeliveryRequestReceptorRegistrar(
      sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance,
      NullLogger<AuditRebuildRequestReceptor>.Instance, NullLogger<BackfillWindowAnswerReceptor>.Instance);

    await registrar.StartAsync(CancellationToken.None);

    var redelivery = registry.Registered.Where(r => r.Msg == typeof(RequestRedeliveryCommand)).ToList();
    await Assert.That(redelivery.Count).IsEqualTo(3);
    var stages = new HashSet<LifecycleStage>();
    foreach (var (_, stage) in redelivery) {
      stages.Add(stage);
    }
    await Assert.That(stages.Contains(LifecycleStage.LocalImmediateInline)).IsTrue();
    await Assert.That(stages.Contains(LifecycleStage.PreOutboxInline)).IsTrue();
    await Assert.That(stages.Contains(LifecycleStage.PostInboxInline)).IsTrue()
      .Because("A receptor without [FireAt] fires at all three default stages, so the command reaches it " +
               "in-process (operator) and over the inbox (damaged consumer).");
  }

  [Test]
  public async Task Registrar_RegistersTheAuditRebuildReceptorAtTheSameThreeStagesAsync() {
    var registry = new RecordingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    await using var sp = services.BuildServiceProvider();
    var registrar = new RedeliveryRequestReceptorRegistrar(
      sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance,
      NullLogger<AuditRebuildRequestReceptor>.Instance, NullLogger<BackfillWindowAnswerReceptor>.Instance);

    await registrar.StartAsync(CancellationToken.None);

    var stages = registry.Registered.Where(r => r.Msg == typeof(Whizbang.Core.Commands.System.RequestAuditRebuildCommand))
      .Select(r => r.Stage).ToList();
    await Assert.That(stages).IsEquivalentTo([
      LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline, LifecycleStage.PostInboxInline])
      .Because("an audit rebuild is asked of the origin in-process by an operator or over the inbox by the audit service (#1724)");
  }

  /// <summary>
  /// Renamed from <c>Registrar_NoRegistry_IsInertAsync</c>: with no registry present there is nothing
  /// for the registrar to touch and therefore nothing observable to call inert. Completing startup is
  /// the whole guarantee — schema-only and diagnostic hosts have no registry and must still boot.
  /// </summary>
  [Test]
  public async Task Registrar_NoRegistry_DoesNotThrowAsync() {
    var services = new ServiceCollection();   // no IReceptorRegistry
    await using var sp = services.BuildServiceProvider();

    // Guard the premise: if anything ever starts supplying an IReceptorRegistry by default this test
    // would quietly switch to exercising the registering path while still passing under a name that
    // promises the opposite.
    await Assert.That(sp.GetService<IReceptorRegistry>()).IsNull();

    var registrar = new RedeliveryRequestReceptorRegistrar(
      sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance,
      NullLogger<AuditRebuildRequestReceptor>.Instance, NullLogger<BackfillWindowAnswerReceptor>.Instance);

    await registrar.StartAsync(CancellationToken.None);   // must not throw
  }

  // ── helpers / fakes ─────────────────────────────────────────────────────

  private static RequestRedeliveryCommand _request(Guid streamId) => new() {
    RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
    TenantScope = "tenant-a",
    EventTypes = ["Contracts.ProbeHappened"],
    StreamIds = [streamId],
    FromCommitSequence = 1,
    ToCommitSequence = 99,
    MaxEvents = 5,
    RequesterService = "damaged-svc",
    Topic = "events-topic",
    StateOnly = true
  };

  [Test]
  public async Task Receptor_UnderReportOnly_DeclinesTheRequestWithoutSelectingOrShippingAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var streamId = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(streamId, TrackedGuid.New().Value, 1)];
    await using var sp = _buildProvider(coordinator, transport, repairMode: IntegrityRepairMode.ReportOnly);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(_request(streamId));

    await Assert.That(transport.Published).IsEmpty()
      .Because("report-only is bilateral: an origin that opted down from repair ships no bundles");
    await Assert.That(coordinator.Requests).IsEmpty()
      .Because("declining costs nothing: no selection is attempted, and returning completes the row so it is never retried");
  }

  /// <summary>
  /// Report-only opts out of AUTOMATIC repair. A request an operator made for named streams (#1028) is served, and
  /// the bundles say so, so the report-only receiver applies them too.
  /// </summary>
  [Test]
  public async Task Receptor_UnderReportOnly_ServesAnOperatorRequest_AndMarksItsBundlesAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var streamId = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(streamId, TrackedGuid.New().Value, 1)];
    await using var sp = _buildProvider(coordinator, transport, serializer, repairMode: IntegrityRepairMode.ReportOnly);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(_request(streamId) with { OperatorRequested = true });

    await Assert.That(transport.Published).Count().IsEqualTo(1);
    await Assert.That(coordinator.Requests[0].StreamIds).IsEquivalentTo([streamId]);
    await Assert.That(serializer.Captured.Select(c => c.Payload.OperatorRequested)).IsEquivalentTo([true]);
  }

  /// <summary>
  /// #2867: every answer selects only events this service wrote (#2032), so every bundle says its writer answered, and a
  /// receiver counts that claim like a first hop instead of giving the children to their namespace's owner.
  /// </summary>
  [Test]
  public async Task Receptor_MarksEveryBundleAnsweredByItsWriterAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var streamId = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(streamId, TrackedGuid.New().Value, 1)];
    await using var sp = _buildProvider(coordinator, transport, serializer, repairMode: IntegrityRepairMode.ReportOnly);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(_request(streamId) with { OperatorRequested = true });

    await Assert.That(coordinator.Requests[0].AuthoredBy).IsNotNull().Because("precondition: the selection is the writer's own");
    await Assert.That(serializer.Captured.Select(c => c.Payload.AnsweredByWriter)).IsEquivalentTo([true]);
  }

  [Test]
  public async Task Receptor_WithNoIntegrityOptionsRegistered_DeclinesAsTheReportOnlyDefaultAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var streamId = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(streamId, TrackedGuid.New().Value, 1)];
    await using var sp = _buildProvider(coordinator, transport, repairMode: null);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(_request(streamId));

    await Assert.That(transport.Published).IsEmpty()
      .Because("absent options read as the report-only default; serving repair is the opt-in");
    await Assert.That(coordinator.Requests).IsEmpty();
  }

  /// <summary>
  /// An operator request is served even with no integrity options registered (#1028), and its answer still expires at
  /// the broker, after the default integrity time to live (#2078).
  /// </summary>
  [Test]
  public async Task Receptor_AnOperatorRequest_WithNoIntegrityOptions_AnswersWithTheDefaultTimeToLiveAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var streamId = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(streamId, TrackedGuid.New().Value, 1)];
    await using var sp = _buildProvider(coordinator, transport, repairMode: null);
    var receptor = new RedeliveryRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(_request(streamId) with { OperatorRequested = true });

    await Assert.That(transport.Published).Count().IsEqualTo(1);
    await Assert.That(ControlMessageTtl.FromMetadata(transport.Published[0].Destination.Metadata))
      .IsEqualTo(TimeSpan.FromMinutes(new StreamIntegrityOptions().ControlMessageTimeToLiveMinutes))
      .Because("with no options registered the answer takes the default integrity time to live");
  }

  // A request handled as a task the test can hold while it watches the gate.
  private static async Task _handleAsync(RedeliveryRequestReceptor receptor, RequestRedeliveryCommand command) =>
    await receptor.HandleAsync(command);

  private static ServiceProvider _buildProvider(
      SelectingCoordinator coordinator, CaptureTransport transport,
      CaptureSerializer? serializer = null, RedeliveryPumpOptions? options = null,
      IntegrityRepairMode? repairMode = IntegrityRepairMode.AutoRepairCapped, RedeliveryBuildGate? buildGate = null) {
    var services = new ServiceCollection();
    if (buildGate is not null) {
      services.AddSingleton(buildGate);
    }
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<ITransport>(transport);
    services.AddSingleton<IEnvelopeSerializer>(serializer ?? new CaptureSerializer());
    if (options is not null) {
      services.AddSingleton(options);
    }
    // Report-only is bilateral, so the existing tests opt this origin in explicitly; pass null to
    // leave the options unregistered and exercise the default.
    if (repairMode is { } mode) {
      services.AddSingleton(Options.Create(new StreamIntegrityOptions { RepairMode = mode }));
    }
    return services.BuildServiceProvider();
  }

  private static RedeliveryEvent _evt(Guid streamId, Guid eventId, long version) => new() {
    EventId = eventId,
    StreamId = streamId,
    Version = version,
    CommitSequence = version,
    EventType = "Contracts.ProbeHappened",
    EventData = /*lang=json,strict*/ "{\"seeded\":true}",
    Metadata = "{}",
    Scope = null,
    Flags = 0
  };

  /// <summary>
  /// Captures every selection request and serves the canned selection with the REAL keyset-paging
  /// contract: rows strictly after (AfterStreamId, AfterVersion), at most MaxEvents. Optionally
  /// blocks the first select on <see cref="BlockFirstSelect"/> and logs a per-request tag
  /// (the request's first EventTypes entry) for interleaving assertions.
  /// </summary>
  private sealed class SelectingCoordinator : IWorkCoordinator {
    public RedeliveryRequest? LastRequest { get; private set; }
    public List<RedeliveryRequest> Requests { get; } = [];
    public List<string> SelectLog { get; } = [];
    public TaskCompletionSource? BlockFirstSelect { get; set; }
    /// <summary>Completes when the first select begins: the request making it holds the build gate.</summary>
    public TaskCompletionSource FirstSelectEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IReadOnlyList<RedeliveryEvent> Selection { get; set; } = [];
    /// <summary>Filter by the request's streams, as the real selection does (off for the tests that predate it).</summary>
    public bool HonorStreams { get; set; }
    public Guid LocalServiceId { get; } = TrackedGuid.New().Value;
    /// <summary>#3052: the streams this origin purged, and each ask of them.</summary>
    public IReadOnlyList<Guid> Purged { get; set; } = [];
    public Exception? PurgedFailure { get; set; }
    public List<Guid[]> PurgedAsks { get; } = [];
    private int _selectCalls;

    public Task<IReadOnlyList<Guid>> IntegrityPurgedStreamsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) {
      PurgedAsks.Add([.. streamIds]);
      return PurgedFailure is not null
        ? Task.FromException<IReadOnlyList<Guid>>(PurgedFailure)
        : Task.FromResult<IReadOnlyList<Guid>>([.. Purged.Where(streamIds.Contains)]);
    }

    public async Task<IReadOnlyList<RedeliveryEvent>> SelectRedeliveryEventsAsync(RedeliveryRequest request, CancellationToken cancellationToken = default) {
      lock (Requests) {
        LastRequest = request;
        Requests.Add(request);
        SelectLog.Add(request.EventTypes is { Count: > 0 } t ? t[0] : "-");
      }
      if (Interlocked.Increment(ref _selectCalls) == 1) {
        FirstSelectEntered.TrySetResult();
        if (BlockFirstSelect is { } gate) {
          await gate.Task;
        }
      }
      IEnumerable<RedeliveryEvent> query = Selection;
      // #2103: the event and stream filters the real selection applies.
      if (request.EventIds is { } eventIds) {
        query = query.Where(e => eventIds.Contains(e.EventId));
      }
      if (HonorStreams && request.StreamIds is { } streamIds) {
        query = query.Where(e => streamIds.Contains(e.StreamId));
      }
      if (request.AfterStreamId is { } afterStream) {
        var afterVersion = request.AfterVersion ?? 0L;
        query = query.Where(e => e.StreamId.CompareTo(afterStream) > 0
          || (e.StreamId == afterStream && e.Version > afterVersion));
      }
      return [.. query.Take(request.MaxEvents)];
    }

    public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(LocalServiceId);

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1172:Unused method parameters should be removed", Justification = "The signature is the contract the fake implements; the parameter belongs to the interface.")]
    public static Task<List<PerspectiveCursorInfo>> GetPerspectiveCursorsBatchAsync(IEnumerable<(Guid streamId, string perspectiveName)> requests, CancellationToken ct = default) => Task.FromResult(new List<PerspectiveCursorInfo>());
    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
  }

  /// <summary>Captures the typed composite envelope at the serializer seam and returns a
  /// field-copied JsonElement envelope, as the real serializer does.</summary>
  private sealed class CaptureSerializer : IEnvelopeSerializer {
    public List<IMessageEnvelope<RedeliveryComposite>> Captured { get; } = [];

    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      Captured.Add((IMessageEnvelope<RedeliveryComposite>)envelope);
      var payloadType = envelope.Payload!.GetType();
      return new SerializedEnvelope(
        new MessageEnvelope<System.Text.Json.JsonElement> {
          MessageId = envelope.MessageId,
          Payload = default,
          Hops = [.. envelope.Hops],
          DispatchContext = envelope.DispatchContext,
          Target = envelope.Target,
          StateOnly = envelope.StateOnly
        },
        $"Whizbang.Core.Observability.MessageEnvelope`1[[{payloadType.AssemblyQualifiedName}]], Whizbang.Core",
        payloadType.AssemblyQualifiedName!);
    }

    public object DeserializeMessage(MessageEnvelope<System.Text.Json.JsonElement> jsonEnvelope, string messageTypeName) =>
      throw new NotSupportedException();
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

  private sealed class RecordingRegistry : IReceptorRegistry {
    public List<(Type Msg, LifecycleStage Stage)> Registered { get; } = [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      Registered.Add((typeof(TMessage), stage));
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  // ── #2032: redelivery ships only what this origin authored ──────────────

  private static ServiceProvider _buildOwningProvider(
      SelectingCoordinator coordinator, CaptureTransport transport, CaptureSerializer serializer, string serviceName,
      Whizbang.Core.Observability.StreamIntegrityMetrics? metrics = null, params string[] ownedDomains) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<ITransport>(transport);
    services.AddSingleton<IEnvelopeSerializer>(serializer);
    services.AddSingleton(new RedeliveryPumpOptions { SelectPageSize = 2, MaxEventsPerRequest = 100 });
    services.AddSingleton(Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped }));
    services.AddSingleton<IServiceInstanceProvider>(new NamedInstance(serviceName));
    services.AddSingleton(Options.Create(new Whizbang.Core.Routing.RoutingOptions().OwnDomains(ownedDomains)));
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Receptor_ARequestThisServiceMadeItself_IsIgnoredAsync() {
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new Whizbang.Core.Observability.WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    var ignored = new List<(long Value, string? Reason)>();
    using var listener = new System.Diagnostics.Metrics.MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (ReferenceEquals(instrument.Meter, metrics.GapsDetected.Meter) && instrument.Name == "whizbang.stream_integrity.redelivery_requests_ignored") {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      string? reason = null;
      foreach (var tag in tags) {
        if (tag.Key == "reason") {
          reason = tag.Value as string;
        }
      }
      lock (ignored) {
        ignored.Add((value, reason));
      }
    });
    listener.Start();
    var coordinator = new SelectingCoordinator { Selection = [_evt(TrackedGuid.New().Value, TrackedGuid.New().Value, 1)] };
    var transport = new CaptureTransport();
    await using var sp = _buildOwningProvider(coordinator, transport, new CaptureSerializer(), "orders-svc", metrics);
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand { RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)), RequesterService = "Orders-Svc", Topic = "inbox", StateOnly = true });
    listener.RecordObservableInstruments();

    await Assert.That(coordinator.Requests).IsEmpty()
      .Because("a backfill broadcast on a shared topic reaches its sender too; answering it re-ships the sender's own store to itself");
    await Assert.That(transport.Published).IsEmpty();
    await Assert.That(ignored[^1]).IsEqualTo((1L, (string?)"own_request"));
  }

  [Test]
  public async Task Receptor_ARequestThisServiceMadeItself_IsIgnored_OnAHostWithoutMetricsAsync() {
    var coordinator = new SelectingCoordinator { Selection = [_evt(TrackedGuid.New().Value, TrackedGuid.New().Value, 1)] };
    var transport = new CaptureTransport();
    await using var sp = _buildOwningProvider(coordinator, transport, new CaptureSerializer(), "orders-svc");
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand { RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)), RequesterService = "orders-svc", Topic = "inbox", StateOnly = true });

    await Assert.That(coordinator.Requests).IsEmpty();
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task Receptor_AsksTheSelectionForEventsThisServiceAuthoredAsync() {
    var coordinator = new SelectingCoordinator { Selection = [_evt(TrackedGuid.New().Value, TrackedGuid.New().Value, 1)] };
    await using var sp = _buildOwningProvider(coordinator, new CaptureTransport(), new CaptureSerializer(), "orders-svc");
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand { RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)), RequesterService = "damaged-svc", Topic = "inbox" });

    await Assert.That(coordinator.Requests[0].AuthoredBy).IsEqualTo("orders-svc")
      .Because("the bundle names this service as origin, so it may carry only events this service wrote");
  }

  [Test]
  public async Task Receptor_ShipsOnlyEventsOfOwnedTypes_AndPagesPastTheRestAsync() {
    var coordinator = new SelectingCoordinator();
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var s1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    var s2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    var foreign1 = TrackedGuid.New().Value;
    var foreign2 = TrackedGuid.New().Value;
    var owned = TrackedGuid.New().Value;
    coordinator.Selection = [
      _evt(s1, foreign1, 1) with { EventType = "App.Contracts.Billing.Raised, App.Contracts" },
      _evt(s1, foreign2, 2) with { EventType = "App.Contracts.Billing.Raised, App.Contracts" },
      _evt(s2, owned, 1) with { EventType = "App.Contracts.Orders.Placed, App.Contracts" },
    ];
    await using var sp = _buildOwningProvider(coordinator, transport, serializer, "orders-svc", ownedDomains: "App.Contracts.Orders");
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand { RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)), RequesterService = "damaged-svc", Topic = "inbox" });

    await Assert.That(serializer.Captured.SelectMany(c => c.Payload.InnerEventIds)).IsEquivalentTo([owned])
      .Because("events of a type this service does not own were authored elsewhere; receivers refuse them (#1844)");
    await Assert.That(coordinator.Requests.Count).IsGreaterThanOrEqualTo(2)
      .Because("a page of only foreign events still advances the keyset, so the owned events behind it are reached");
  }

  private sealed class NamedInstance(string serviceName) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.Parse("0d000000-0000-0000-0000-00000000000d");
    public string ServiceName => serviceName;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  // ── #2103: a repair that names its missing events ──────────────────────

  [Test]
  public async Task Receptor_NamedEvents_ShipsExactlyThoseEventsAsync() {
    var coordinator = new SelectingCoordinator { HonorStreams = true };
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var stream = TrackedGuid.New().Value;
    var (held, missing) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    coordinator.Selection = [_evt(stream, held, 1), _evt(stream, missing, 2)];
    await using var sp = _buildProvider(coordinator, transport, serializer);
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      StreamIds = [stream],
      EventIds = [missing],
      FromCommitSequence = 0,
      ToCommitSequence = 99,
      RequesterService = "damaged-svc",
      Topic = "events-topic",
    });

    await Assert.That(serializer.Captured.SelectMany(c => c.Payload.InnerEventIds).ToList()).IsEquivalentTo([missing])
      .Because("the stream missing one event receives exactly that event");
    await Assert.That(coordinator.Requests.All(r => r.EventIds is { Count: 1 } ids && ids[0] == missing)).IsTrue()
      .Because("every page of the selection names the missing event; no stream is asked for whole");
  }

  [Test]
  public async Task Receptor_ANamedEventItDoesNotHold_AnswersThatStreamOverTheWindowAsync() {
    var coordinator = new SelectingCoordinator { HonorStreams = true };
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var (named, unnamed) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var (e1, e2, e3) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    coordinator.Selection = [_evt(named, e1, 1), _evt(unnamed, e2, 1), _evt(unnamed, e3, 2)];
    await using var sp = _buildProvider(coordinator, transport, serializer);
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      StreamIds = [named, unnamed],
      EventIds = [e1, TrackedGuid.New().Value],
      FromCommitSequence = 0,
      ToCommitSequence = 99,
      RequesterService = "damaged-svc",
      Topic = "events-topic",
    });

    await Assert.That(serializer.Captured.SelectMany(c => c.Payload.InnerEventIds).Order().ToList())
      .IsEquivalentTo(new[] { e1, e2, e3 }.Order().ToList())
      .Because("the named event ships alone; a stream whose named event this store does not hold is synced whole");
    var fallback = coordinator.Requests.First(r => r.EventIds is null);
    await Assert.That(fallback.StreamIds).IsEquivalentTo([unnamed]);
    await Assert.That(fallback.ToCommitSequence).IsEqualTo(99L).Because("over the request's window");
  }

  [Test]
  public async Task Receptor_EveryNamedEventFound_SyncsNoStreamWholeAsync() {
    var coordinator = new SelectingCoordinator { HonorStreams = true };
    var serializer = new CaptureSerializer();
    var stream = TrackedGuid.New().Value;
    var e1 = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(stream, e1, 1)];
    await using var sp = _buildProvider(coordinator, new CaptureTransport(), serializer);
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      StreamIds = [stream],
      EventIds = [e1],
      RequesterService = "damaged-svc",
      Topic = "events-topic",
    });

    await Assert.That(coordinator.Requests.Any(r => r.EventIds is null)).IsFalse().Because("nothing is left to sync by range");
  }

  [Test]
  public async Task Receptor_NamedEventsWithoutStreams_ShipsWhatItFinds_AndSyncsNothingWholeAsync() {
    var coordinator = new SelectingCoordinator { HonorStreams = true };
    var serializer = new CaptureSerializer();
    var stream = TrackedGuid.New().Value;
    var e1 = TrackedGuid.New().Value;
    coordinator.Selection = [_evt(stream, e1, 1)];
    await using var sp = _buildProvider(coordinator, new CaptureTransport(), serializer);
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestRedeliveryCommand {
      RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      EventIds = [e1, TrackedGuid.New().Value],
      RequesterService = "damaged-svc",
      Topic = "events-topic",
    });

    await Assert.That(serializer.Captured.SelectMany(c => c.Payload.InnerEventIds).ToList()).IsEquivalentTo([e1]);
    await Assert.That(coordinator.Requests.Any(r => r.EventIds is null)).IsFalse()
      .Because("with no streams named there is no stream to answer over the window");
  }
}
