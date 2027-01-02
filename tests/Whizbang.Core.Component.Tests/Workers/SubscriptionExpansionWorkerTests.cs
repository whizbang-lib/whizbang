// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

using ExpandedEvent = Whizbang.Core.Tests.Workers.SubscriptionExpansionTestEvents.ExpandedEvent;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Stream-integrity Phase S: the startup subscription-expansion reconciler. First boot BASELINES
/// the whole catalog (no backfill — nothing existed to miss); a type appearing on a later boot is
/// an EXPANSION: registered Pending and queued for the paced backfill (#2092), which walks each type's history in
/// bounded windows. Disabled = expansions stay Pending (the audit surface).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/SubscriptionExpansionWorker.cs</code-under-test>
public class SubscriptionExpansionWorkerTests {

  private static readonly string _expandedType = TypeNameFormatter.FormatClrTypeName(typeof(ExpandedEvent));
  private static readonly string _expandedWireType = TypeNameFormatter.Format(typeof(ExpandedEvent));

  [Test]
  public async Task FirstBoot_BaselinesWholeCatalog_NoBackfillAsync() {
    var coordinator = new RegistryCoordinator();   // empty registry = first boot
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, transport);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry[_expandedType]).IsEqualTo(ConsumedTypeBackfillStatus.Baseline)
      .Because("first boot means nothing existed before this service to miss — baseline, no backfill.");
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task Expansion_QueuesAPacedBackfillAndMarksRequested_SendingNothingAtOnceAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry["Contracts.PriorType"] = ConsumedTypeBackfillStatus.Baseline;   // prior boot
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, transport, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped });

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry[_expandedType]).IsEqualTo(ConsumedTypeBackfillStatus.Requested)
      .Because("the expansion registered Pending and transitioned to Requested once its backfill was queued.");
    await Assert.That(coordinator.Seeds).IsEquivalentTo([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, _expandedWireType)])
      .Because("the registry keys on the no-assembly CLR name (persisted rows must not re-baseline), " +
               "but the ORIGIN matches event_type in the assembly-qualified wire form, so the queued backfill carries that form.");
    await Assert.That(transport.Published).IsEmpty()
      .Because("#2092: the paced backfill sends bounded windows; nothing asks for a whole history at once.");
  }

  [Test]
  public async Task Disabled_RecordsPendingWithoutRequestingAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry["Contracts.PriorType"] = ConsumedTypeBackfillStatus.Baseline;
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, transport,
      new StreamIntegrityOptions { BackfillOnSubscriptionGrowth = false });

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry[_expandedType]).IsEqualTo(ConsumedTypeBackfillStatus.Pending)
      .Because("disabling backfill still RECORDS the expansion — the audit reports 'pending backfill', " +
               "never silent divergence.");
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task MissingTransport_StillQueuesTheBackfill_ThePacedWorkerSendsLaterAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry["Contracts.PriorType"] = ConsumedTypeBackfillStatus.Baseline;
    var worker = _buildWorker(coordinator, transport: null, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped });

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry[_expandedType]).IsEqualTo(ConsumedTypeBackfillStatus.Requested)
      .Because("queuing needs only the store; the paced worker sends each window once the transport is there.");
    await Assert.That(coordinator.Seeds).Count().IsEqualTo(1);
  }

  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_AFailedPassIsNonFatalAsync(CancellationToken testToken) {
    // This runs at startup, before the app serves. A reconcile that cannot reach the registry
    // must cost the pass, not the process: the expansion stays recorded and is re-detected next
    // boot, and the audit phases surface anything still pending. Faulting here would take a
    // healthy service out of rotation over a transient read.
    var coordinator = new RegistryCoordinator { FailReads = true };
    var worker = _buildWorker(coordinator, transport: null);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coordinator.Failures.Reader.ReadAsync(testToken);
    await worker.StopAsync(testToken);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(worker.ExecuteTask!.Status).IsEqualTo(TaskStatus.RanToCompletion)
      .Because("a startup reconcile failure is logged and swallowed; a faulted hosted service "
             + "stops the host from ever serving");
  }

  // ── #2058: the consumed set is what the service consumes, not what its perspectives fold ──

  [Test]
  public async Task FirstBoot_NoPerspectives_BaselinesTheEventAReceptorConsumesAsync() {
    var coordinator = new RegistryCoordinator();
    var worker = _buildWorker(coordinator, new CaptureTransport(), perspectives: null);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry.Keys).Contains(_expandedType)
      .Because("a service with no perspectives still consumes the events its receptors handle; it must baseline them, " +
               "or a later expansion is never detected and never backfilled");
  }

  [Test]
  public async Task FirstBoot_PerspectiveConsumer_AlsoBaselinesAReceptorOnlyEvent_ButNoCommandAsync() {
    var coordinator = new RegistryCoordinator();
    var worker = _buildWorker(coordinator, new CaptureTransport(), perspectives: new TypeProvider(),
      consumed: [
        new ConsumedMessageInfo(_expandedWireType, IsEvent: true),
        new ConsumedMessageInfo(RECEPTOR_ONLY_WIRE_TYPE, IsEvent: true),
        new ConsumedMessageInfo("Contracts.ShipOrder, Contracts", IsEvent: false),
      ]);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry.Keys).IsEquivalentTo([_expandedType, "Contracts.ReceptorOnlyEvent"])
      .Because("an event only a receptor consumes is part of the consumed set; a command is not an event and has no history to backfill");
  }

  /// <summary>
  /// The first pass after an upgrade to the consumer registry finds the receptor-only events the perspective list never
  /// named. They are expansions (#2064 stores them only from now on, so their history was never stored here), the
  /// backfill asks for them under the existing caps, and the backfill metric counts them.
  /// </summary>
  [Test]
  [NotInParallel("Metrics")]
  public async Task FirstPassAfterUpgrade_AReceptorOnlyEvent_IsAnExpansion_RequestedAndCountedAsync() {
    using var factory = new Whizbang.Core.Tests.Observability.TestMeterFactory();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(factory));
    using var helper = new Whizbang.Core.Tests.Observability.MetricAssertionHelper(factory.CreatedMeters[0]);
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[_expandedType] = ConsumedTypeBackfillStatus.Baseline;   // the perspective's type, before the upgrade
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, transport, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      perspectives: new TypeProvider(),
      consumed: [
        new ConsumedMessageInfo(_expandedWireType, IsEvent: true),
        new ConsumedMessageInfo(RECEPTOR_ONLY_WIRE_TYPE, IsEvent: true),
      ],
      metrics: metrics);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry["Contracts.ReceptorOnlyEvent"]).IsEqualTo(ConsumedTypeBackfillStatus.Requested);
    await Assert.That(helper.GetByName("whizbang.stream_integrity.backfills_requested").Sum(m => m.Value)).IsEqualTo(1d)
      .Because("an operator sees the post-upgrade backfill on the backfill metric");
  }

  // ── a renamed event is one type under several names ──

  private const string FORMER_WIRE_TYPE = "Legacy.Sales.ExpandedEvent, Legacy.Sales";
  private const string FORMER_TYPE = "Legacy.Sales.ExpandedEvent";
  private static readonly DateTimeOffset _firstRelease = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _laterRelease = _firstRelease.AddDays(30);

  private static SubscriptionExpansionWorker _renamedWorker(RegistryCoordinator coordinator) =>
    _buildWorker(coordinator, new CaptureTransport(), new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      catalog: new RenamedCatalog());

  [Test]
  public async Task ARename_IsNotAnExpansion_AndAsksOnceForWhatWasSentUnderTheNewNameAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[FORMER_TYPE] = ConsumedTypeBackfillStatus.Baseline;

    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);
    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Registry[_expandedType]).IsEqualTo(ConsumedTypeBackfillStatus.Baseline)
      .Because("this service has consumed the event all along, under the name it had");
    await Assert.That(coordinator.Seeds).IsEquivalentTo([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, _expandedWireType)])
      .Because("#3375: what was lost under the new name before this service knew it is asked for, and nothing under the former one");
  }

  /// <summary>With repair turned off nothing is asked for, and the name is recorded as waiting: the start after it is turned on asks.</summary>
  [Test]
  public async Task ARename_WithRepairOff_IsAskedForOnceRepairIsOnAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[FORMER_TYPE] = ConsumedTypeBackfillStatus.Baseline;
    var off = _buildWorker(coordinator, new CaptureTransport(), new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, catalog: new RenamedCatalog());

    await off.RunOnceAsync(CancellationToken.None);
    await Assert.That(coordinator.Seeds).IsEmpty();
    await Assert.That(coordinator.Registry[_expandedType]).IsEqualTo(ConsumedTypeBackfillStatus.RenamePending).Because("what may be missing is visible");

    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);
    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);
    await Assert.That(coordinator.Seeds.Select(s => s.EventType)).IsEquivalentTo([_expandedWireType]);
    await Assert.That(coordinator.Registry[_expandedType]).IsEqualTo(ConsumedTypeBackfillStatus.Baseline);
  }

  private sealed record LearnedWhileRunningEvent : IEvent;

  /// <summary>
  /// #3375: a service can run for weeks. The message that teaches it a name has it ask then for what was lost under the name, and a
  /// failure to ask is not the message's: the next name learned, or the next start, asks for both.
  /// </summary>
  [Test]
  [Timeout(30_000)]
  public async Task ANameLearnedWhileRunning_IsAskedForThen_AndAgainAfterAFailureAsync(CancellationToken cancellationToken) {
    MessageContracts.Registered.RegisterKey(typeof(LearnedWhileRunningEvent), "expansion/running");
    string learn() {
      var name = $"Shop.Expanded.Running{Guid.CreateVersion7():N}, Shop.Contracts";
      LearnedMessageNames.Registered.Learn(name, new MessageContractStamp { Key = "expansion/running", Version = 1 });
      return name;
    }
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[TypeNameFormatter.FormatClrTypeName(typeof(LearnedWhileRunningEvent))] = ConsumedTypeBackfillStatus.Baseline;
    using var worker = _buildWorker(coordinator, new CaptureTransport(), new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      consumed: [new ConsumedMessageInfo(TypeNameFormatter.Format(typeof(LearnedWhileRunningEvent)), IsEvent: true)]);
    coordinator.FailReads = true;
    await worker.StartAsync(cancellationToken);
    await coordinator.Failures.Reader.ReadAsync(cancellationToken);
    var first = learn();
    await coordinator.Failures.Reader.ReadAsync(cancellationToken);

    coordinator.FailReads = false;
    var second = learn();
    var asked = new HashSet<string>(StringComparer.Ordinal);
    while (!asked.Contains(first) || !asked.Contains(second)) {
      asked.Add(await coordinator.Asked.Reader.ReadAsync(cancellationToken));
    }
    await worker.StopAsync(CancellationToken.None);
  }

  private sealed record LearnedMidPassEvent : IEvent;

  /// <summary>
  /// #3375: a name learned while a pass reads the registry is asked for by the pass that follows. The pass it was learned in
  /// read the names before, so it has no wire form to ask under: it must not record the name as asked for.
  /// </summary>
  [Test]
  public async Task ANameLearnedDuringAPass_IsAskedForByTheNextOne_NeverRegisteredUnaskedAsync() {
    MessageContracts.Registered.RegisterKey(typeof(LearnedMidPassEvent), "expansion/mid-pass");
    var name = $"Shop.Expanded.MidPass{Guid.CreateVersion7():N}";
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[TypeNameFormatter.FormatClrTypeName(typeof(LearnedMidPassEvent))] = ConsumedTypeBackfillStatus.Baseline;
    coordinator.OnNextRead(() => LearnedMessageNames.Registered.Learn($"{name}, Shop.Contracts", new MessageContractStamp { Key = "expansion/mid-pass", Version = 1 }));
    SubscriptionExpansionWorker start() => _buildWorker(coordinator, new CaptureTransport(), new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      consumed: [new ConsumedMessageInfo(TypeNameFormatter.Format(typeof(LearnedMidPassEvent)), IsEvent: true)]);

    using (var during = start()) {
      await during.RunOnceAsync(CancellationToken.None);
    }
    await Assert.That(coordinator.Registry.ContainsKey(name)).IsFalse()
      .Because("the pass that read the names before this one was learned has no wire form to ask under, so it records nothing of it");
    await Assert.That(coordinator.Seeds).IsEmpty();

    using (var after = start()) {
      await after.RunOnceAsync(CancellationToken.None);
    }
    await Assert.That(coordinator.Seeds.Select(s => s.EventType)).IsEquivalentTo([$"{name}, Shop.Contracts"]);
    await Assert.That(coordinator.Registry[name]).IsEqualTo(ConsumedTypeBackfillStatus.Baseline);
  }

  /// <summary>#3375: a name learned from a message is asked for too, by a service that isn't deployed with the rename yet.</summary>
  [Test]
  public async Task ALearnedName_IsAskedForOnce_AndIsNoExpansionAsync() {
    var learned = $"Shop.Expanded.Renamed{Guid.CreateVersion7():N}";
    MessageContracts.Registered.RegisterKey(typeof(LearnedExpandedEvent), "expansion/learned");
    LearnedMessageNames.Registered.Learn($"{learned}, Shop.Contracts", new MessageContractStamp { Key = "expansion/learned", Version = 1 });
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[TypeNameFormatter.FormatClrTypeName(typeof(LearnedExpandedEvent))] = ConsumedTypeBackfillStatus.Baseline;
    SubscriptionExpansionWorker start() => _buildWorker(coordinator, new CaptureTransport(), new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      consumed: [new ConsumedMessageInfo(TypeNameFormatter.Format(typeof(LearnedExpandedEvent)), IsEvent: true)]);

    await start().RunOnceAsync(CancellationToken.None);
    await start().RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Seeds.Select(s => s.EventType)).IsEquivalentTo([$"{learned}, Shop.Contracts"]);
    await Assert.That(coordinator.Registry[learned]).IsEqualTo(ConsumedTypeBackfillStatus.Baseline)
      .Because("as an expansion, the deploy that brings the rename would ask for the whole history under the former name");
  }

  private sealed record LearnedExpandedEvent : IEvent;

  [Test]
  public async Task AFormerNameNeverAskedFor_IsBackfilled_WhenOnlyTheCurrentNameIsRegisteredAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[_expandedType] = ConsumedTypeBackfillStatus.Baseline;

    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Seeds).IsEquivalentTo([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, FORMER_WIRE_TYPE)])
      .Because("history stored under the former name was never asked for, and an origin matches the stored name");
  }

  [Test]
  public async Task ANewlyConsumedRenamedEvent_IsBackfilledUnderEveryNameAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry["Contracts.PriorType"] = ConsumedTypeBackfillStatus.Baseline;

    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Seeds.Select(s => s.EventType)).IsEquivalentTo([_expandedWireType, FORMER_WIRE_TYPE]);
  }

  /// <summary>
  /// A release before this one took the new name for a new type, and its receive gate dropped events still sent under the
  /// former one. The audit's seal may have moved past them, so the former name is asked for once more, and only once.
  /// </summary>
  [Test]
  public async Task ARenameAnEarlierReleaseTookForANewType_BackfillsTheFormerName_OnceAsync() {
    var coordinator = new RegistryCoordinator { Clock = _laterRelease.AddDays(1) };
    coordinator.Registry[FORMER_TYPE] = ConsumedTypeBackfillStatus.Baseline;
    coordinator.FirstSeen[FORMER_TYPE] = _firstRelease;
    coordinator.Registry[_expandedType] = ConsumedTypeBackfillStatus.Requested;
    coordinator.FirstSeen[_expandedType] = _laterRelease;

    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);
    var first = coordinator.Seeds.ToList();
    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);

    await Assert.That(first).IsEquivalentTo([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, FORMER_WIRE_TYPE)]);
    await Assert.That(coordinator.Seeds).Count().IsEqualTo(1).Because("the next start finds it asked for since the rename");
  }

  /// <summary>
  /// The former name is asked for again only when events under it can have been dropped: it was registered before the
  /// current name, which an earlier release took for a new type. Registered in no known order, or after the current name,
  /// nothing was dropped under it; and one still waiting to be asked for is asked for anyway.
  /// </summary>
  [Test]
  [Arguments(ConsumedTypeBackfillStatus.Baseline, 0, 30, true)]
  [Arguments(ConsumedTypeBackfillStatus.Pending, 0, 30, false)]
  [Arguments(ConsumedTypeBackfillStatus.Baseline, 30, 0, false)]
  [Arguments(ConsumedTypeBackfillStatus.Baseline, 30, 30, false)]
  [Arguments(ConsumedTypeBackfillStatus.Baseline, null, 30, false)]
  [Arguments(ConsumedTypeBackfillStatus.Baseline, 0, null, false)]
  public async Task AFormerName_IsAskedForAgain_OnlyWhenItWasRegisteredBeforeTheCurrentOne_AndIsNotWaitingAlreadyAsync(
      ConsumedTypeBackfillStatus formerStatus, int? formerSeenOnDay, int? currentSeenOnDay, bool isAskedForAgain) {
    var coordinator = new RegistryCoordinator { Clock = _laterRelease.AddDays(1) };
    coordinator.Registry[FORMER_TYPE] = formerStatus;
    coordinator.Registry[_expandedType] = ConsumedTypeBackfillStatus.Requested;
    if (formerSeenOnDay is { } formerDay) {
      coordinator.FirstSeen[FORMER_TYPE] = _firstRelease.AddDays(formerDay);
    }
    if (currentSeenOnDay is { } currentDay) {
      coordinator.FirstSeen[_expandedType] = _firstRelease.AddDays(currentDay);
    }

    await _renamedWorker(coordinator).RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Requeued).IsEquivalentTo(isAskedForAgain ? [FORMER_TYPE] : Array.Empty<string>());
  }

  /// <summary>What is asked for under a new name is a backfill an operator sees on the backfill metric, like any other.</summary>
  [Test]
  [NotInParallel("Metrics")]
  public async Task ARename_WithStreamIntegrityMetrics_CountsTheNameAskedForAsync() {
    using var factory = new Whizbang.Core.Tests.Observability.TestMeterFactory();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(factory));
    using var helper = new Whizbang.Core.Tests.Observability.MetricAssertionHelper(factory.CreatedMeters[0]);
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[FORMER_TYPE] = ConsumedTypeBackfillStatus.Baseline;
    var worker = _buildWorker(coordinator, new CaptureTransport(), new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      metrics: metrics, catalog: new RenamedCatalog());

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Seeds.Select(s => s.EventType)).IsEquivalentTo([_expandedWireType]);
    await Assert.That(helper.GetByName("whizbang.stream_integrity.backfills_requested").Sum(m => m.Value)).IsEqualTo(1d)
      .Because("one name was asked for, and nothing else was pending");
  }

  private const string REPRESENTED_WIRE_TYPE = "Elsewhere.Backfill.OrderTaken, Elsewhere.Contracts";

  private sealed record TakenForShipping : IEvent;

  private static SubscriptionExpansionWorker _representingWorker(RegistryCoordinator coordinator) {
    MessageRepresentations.Registered.Register(new(REPRESENTED_WIRE_TYPE, 0, typeof(TakenForShipping), [], []));
    return _buildWorker(coordinator, new CaptureTransport(), new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      consumed: [new ConsumedMessageInfo(TypeNameFormatter.Format(typeof(TakenForShipping)), IsEvent: true)]);
  }

  /// <summary>#3374: a local type that starts to represent a message is a new consumption, asked for by the name its origin stored.</summary>
  [Test]
  public async Task AMessageNewlyRepresented_IsBackfilledUnderItsOwnNameAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry[TypeNameFormatter.GetFullName(TypeNameFormatter.Format(typeof(TakenForShipping)))] = ConsumedTypeBackfillStatus.Baseline;

    await _representingWorker(coordinator).RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Seeds).IsEquivalentTo([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, REPRESENTED_WIRE_TYPE)]);
  }

  /// <summary>#3374: a service that replaces a shared type with one of its own has had the events all along.</summary>
  [Test]
  public async Task ATypeSwappedForAStandIn_IsNotAnExpansion_AndBackfillsNothingAsync() {
    var coordinator = new RegistryCoordinator();
    coordinator.Registry["Elsewhere.Backfill.OrderTaken"] = ConsumedTypeBackfillStatus.Baseline;

    await _representingWorker(coordinator).RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Seeds).IsEmpty();
  }

  // ── helpers / fakes ─────────────────────────────────────────────────────

  private const string RECEPTOR_ONLY_WIRE_TYPE = "Contracts.ReceptorOnlyEvent, Contracts";

  private static SubscriptionExpansionWorker _buildWorker(
      RegistryCoordinator coordinator, CaptureTransport? transport, StreamIntegrityOptions? options = null,
      IEventTypeProvider? perspectives = null, ConsumedMessageInfo[]? consumed = null,
      StreamIntegrityMetrics? metrics = null, IMessageTypeCatalog? catalog = null) {
    var services = new ServiceCollection();
    if (catalog is not null) {
      services.AddSingleton(catalog);
    }
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    services.AddScoped<IWorkCoordinator>(_ => coordinator);
    if (perspectives is not null) {
      services.AddSingleton(perspectives);
    }
    services.AddSingleton<IConsumerRegistry>(new ConsumedRegistry(
      consumed ?? [new ConsumedMessageInfo(_expandedWireType, IsEvent: true)]));
    if (transport is not null) {
      services.AddSingleton<ITransport>(transport);
    }
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider("expanded-svc"));
    var consumerOptions = new TransportConsumerOptions();
    consumerOptions.Destinations.Add(new TransportDestination("inbox"));
    services.AddSingleton(consumerOptions);
    var sp = services.BuildServiceProvider();
    return new SubscriptionExpansionWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(options ?? new StreamIntegrityOptions()),
      NullLogger<SubscriptionExpansionWorker>.Instance);
  }

  /// <summary>The consumer registry: what this service consumes.</summary>
  private sealed class ConsumedRegistry(ConsumedMessageInfo[] consumed) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => consumed.Any(c => c.TypeName == messageType);
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => consumed;
  }

  /// <summary>The expanded event, renamed since some of its history was stored.</summary>
  private sealed class RenamedCatalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() =>
      [new MessageTypeCatalogEntry(typeof(ExpandedEvent), _expandedType, "event", null) { FormerNames = [FORMER_WIRE_TYPE] }];
  }

  /// <summary>The perspective event types: the perspectives fold the expanded event.</summary>
  private sealed class TypeProvider : IEventTypeProvider {
    public IReadOnlyList<Type> GetEventTypes() => [typeof(ExpandedEvent)];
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

  /// <summary>In-memory consumed-type registry with the production status semantics.</summary>
  private sealed class RegistryCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public Dictionary<string, ConsumedTypeBackfillStatus> Registry { get; } = [];
    public List<SubscriptionBackfillSeed> Seeds { get; } = [];
    public Dictionary<string, DateTimeOffset> FirstSeen { get; } = [];
    public Dictionary<string, DateTimeOffset> RequestedAt { get; } = [];
    public DateTimeOffset Clock { get; init; } = _firstRelease;

    /// <summary>Each former name the worker asked to have requested again.</summary>
    public List<string> Requeued { get; } = [];

    public Task RequeueConsumedTypeBackfillAsync(string eventType, DateTimeOffset notRequestedSince, CancellationToken cancellationToken = default) {
      Requeued.Add(eventType);
      if (!RequestedAt.TryGetValue(eventType, out var asked) || asked < notRequestedSince) {
        Registry[eventType] = ConsumedTypeBackfillStatus.Pending;
      }
      return Task.CompletedTask;
    }

    public Task EnqueueSubscriptionBackfillsAsync(IReadOnlyList<SubscriptionBackfillSeed> seeds, CancellationToken cancellationToken = default) {
      Seeds.AddRange(seeds);
      foreach (var seed in seeds) {
        Asked.Writer.TryWrite(seed.EventType);
      }
      return Task.CompletedTask;
    }

    /// <summary>Set to make the registry read throw, as a database outage at startup would.</summary>
    public bool FailReads { get; set; }

    /// <summary>One entry for each read that failed: a signal the body emits.</summary>
    public System.Threading.Channels.Channel<bool> Failures { get; } = System.Threading.Channels.Channel.CreateUnbounded<bool>();

    /// <summary>Each event type that was asked for, by its stored name.</summary>
    public System.Threading.Channels.Channel<string> Asked { get; } = System.Threading.Channels.Channel.CreateUnbounded<string>();

    public Task RegisterRenamedConsumedTypesAsync(IReadOnlyList<string> eventTypes, bool areAskedFor, CancellationToken cancellationToken = default) {
      foreach (var type in eventTypes) {
        if (!Registry.TryGetValue(type, out var status) || status == ConsumedTypeBackfillStatus.RenamePending) {
          Registry[type] = areAskedFor ? ConsumedTypeBackfillStatus.Baseline : ConsumedTypeBackfillStatus.RenamePending;
          FirstSeen[type] = Clock;
        }
      }
      return Task.CompletedTask;
    }

    private Action? _onNextRead;

    /// <summary>Runs <paramref name="action"/> inside the next registry read, once: what happens while a pass is reading.</summary>
    public void OnNextRead(Action action) => _onNextRead = action;

    public Task<IReadOnlyList<ConsumedTypeRegistration>> GetConsumedTypeRegistrationsAsync(CancellationToken cancellationToken = default) {
      Interlocked.Exchange(ref _onNextRead, null)?.Invoke();
      if (FailReads) {
        Failures.Writer.TryWrite(true);
      }
      return _registrationsAsync();
    }

    private Task<IReadOnlyList<ConsumedTypeRegistration>> _registrationsAsync() =>
      FailReads
        ? Task.FromException<IReadOnlyList<ConsumedTypeRegistration>>(
            new InvalidOperationException("registry unavailable"))
        : Task.FromResult<IReadOnlyList<ConsumedTypeRegistration>>(
            [.. Registry.Select(kv => new ConsumedTypeRegistration {
              EventType = kv.Key, Status = kv.Value,
              FirstSeenAt = FirstSeen.TryGetValue(kv.Key, out var seen) ? seen : null,
              BackfillRequestedAt = RequestedAt.TryGetValue(kv.Key, out var asked) ? asked : null,
            })]);

    public Task RegisterConsumedTypesAsync(IReadOnlyList<string> eventTypes, bool asBaseline, CancellationToken cancellationToken = default) {
      foreach (var type in eventTypes) {
        if (Registry.TryAdd(type, asBaseline ? ConsumedTypeBackfillStatus.Baseline : ConsumedTypeBackfillStatus.Pending)) {
          FirstSeen[type] = Clock;
        }
      }
      return Task.CompletedTask;
    }

    public Task MarkConsumedTypeBackfillRequestedAsync(IReadOnlyList<string> eventTypes, CancellationToken cancellationToken = default) {
      foreach (var type in eventTypes) {
        if (Registry.TryGetValue(type, out var status) && status == ConsumedTypeBackfillStatus.Pending) {
          Registry[type] = ConsumedTypeBackfillStatus.Requested;
          RequestedAt[type] = Clock;
        }
      }
      return Task.CompletedTask;
    }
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
}
