// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Locks;

/// <summary>#1390: the grant carrier (D4), the options and the contention precedence (D2), and the lock event streams.</summary>
[Category("Locks")]
public sealed class LockGrantCarrierTests {
  [Test]
  public async Task Stamp_AddsTheGrantsToAHop_AndFromHopsReadsTheLatestHopThatCarriesAnyAsync() {
    var op = (Guid)TrackedGuid.New();
    CarriedGrant[] older = [new(1, "a", op)];
    CarriedGrant[] newer = [new(2, "b", null), new(3, "c", op)];
    List<MessageHop> hops = [
      new() { ServiceInstance = ServiceInstanceInfo.Unknown, Metadata = LockGrantCarrier.Stamp(null, older) },
      new() { ServiceInstance = ServiceInstanceInfo.Unknown, Metadata = LockGrantCarrier.Stamp([], newer) },
      new() { ServiceInstance = ServiceInstanceInfo.Unknown },
    ];

    await Assert.That(LockGrantCarrier.FromHops(hops)).IsEquivalentTo(newer);
    await Assert.That(LockGrantCarrier.FromHops(null)).IsEmpty();
    await Assert.That(LockGrantCarrier.Stamp(null, [])).IsNull();
    await Assert.That(() => LockGrantCarrier.Stamp(null, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task StampFrom_StampsTheRunningBodysGrantsAndItsSources_AndNothingWithNeitherAsync() {
    var source = LockTestKit.Envelope("cause", [new CarriedGrant(5, "a", null)]);

    var none = LockGrantCarrier.StampFrom(null, null);
    var fromSource = LockGrantCarrier.StampFrom(null, source);
    var plain = LockGrantCarrier.StampFrom(null, LockTestKit.Envelope("plain"));
    Dictionary<string, System.Text.Json.JsonElement>? fromBody;
    using (LockGrantCarrier.Enter([new CarriedGrant(6, "b", null)])) {
      fromBody = LockGrantCarrier.StampFrom(null, null);
    }

    await Assert.That(none).IsNull();
    await Assert.That(plain).IsNull();
    await Assert.That(fromSource!.ContainsKey(LockGrantCarrier.METADATA_KEY)).IsTrue();
    await Assert.That(fromBody!.ContainsKey(LockGrantCarrier.METADATA_KEY)).IsTrue();
    await Assert.That(LockGrantCarrier.Current).IsEmpty();
  }

  [Test]
  public async Task GrantsOf_JoinsTheBodysTheAttachedAndTheHopsGrants_WithoutRepeatsAsync() {
    var payload = new object();
    LockGrantCarrier.Attach(payload, [new CarriedGrant(1, "a", null)]);
    var envelope = LockTestKit.Envelope(payload, [new CarriedGrant(1, "a", null), new CarriedGrant(2, "b", null)]);

    IReadOnlyList<CarriedGrant> all;
    using (LockGrantCarrier.Enter([new CarriedGrant(3, "c", null)])) {
      all = LockGrantCarrier.GrantsOf(envelope, includeAmbient: true);
    }

    await Assert.That(all.Select(g => g.Token)).IsEquivalentTo([3L, 1L, 2L]);
    await Assert.That(LockGrantCarrier.GrantsOf(null, includeAmbient: false)).IsEmpty();
    await Assert.That(() => LockGrantCarrier.Attach(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => LockGrantCarrier.Attach(payload, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => LockGrantCarrier.Enter(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => LockGrantCarrier.ToJson(null!)).Throws<ArgumentNullException>();
  }
}

/// <summary>#1390 (D2): the contention precedence, leases and the configuration binding.</summary>
[Category("Locks")]
public sealed class LockOptionsTests {
  [Test]
  public async Task Resolve_TheUseThenTheDefinitionThenTheServiceDefault_ThenRejectAsync() {
    var plain = new LockDefinition("p", LockKind.Exclusive, 1);
    var waits = plain with { OnContention = LockContention.Wait, WaitTimeout = TimeSpan.FromSeconds(20) };
    var options = new LockOptions();
    var waitingService = new LockOptions { DefaultContention = LockContention.Wait, MaxWait = TimeSpan.FromSeconds(30) };

    await Assert.That(options.Resolve(plain, LockContention.Unspecified, null).Contention).IsEqualTo(LockContention.Reject);
    await Assert.That(options.Resolve(waits, LockContention.Unspecified, null)).IsEqualTo((LockContention.Wait, TimeSpan.FromSeconds(20)));
    await Assert.That(options.Resolve(waits, LockContention.Reject, null).Contention).IsEqualTo(LockContention.Reject);
    await Assert.That(waitingService.Resolve(plain, LockContention.Unspecified, null)).IsEqualTo((LockContention.Wait, TimeSpan.FromSeconds(30)));
    await Assert.That(waitingService.Resolve(plain, LockContention.Unspecified, TimeSpan.FromHours(1)).Wait).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(() => options.Resolve(null!, LockContention.Unspecified, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task LeaseFor_TheDefinitionsOwn_ElseTheDefaultForItsKindAsync() {
    var options = new LockOptions();

    await Assert.That(options.LeaseFor(new LockDefinition("a", LockKind.Exclusive, 1))).IsEqualTo(options.DefaultLease);
    await Assert.That(options.LeaseFor(new LockDefinition("s", LockKind.Session, 1))).IsEqualTo(options.SessionLease);
    await Assert.That(options.LeaseFor(new LockDefinition("l", LockKind.Exclusive, 1, Lease: TimeSpan.FromSeconds(9)))).IsEqualTo(TimeSpan.FromSeconds(9));
    await Assert.That(() => options.LeaseFor(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Bind_ReadsEverySettingUnderWhizbangLocks_AndKeepsTheDefaultsForTheRestAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Locks:DefaultContention"] = "wait",
      ["Whizbang:Locks:DefaultLease"] = "00:02:00",
      ["Whizbang:Locks:SessionLease"] = "00:00:45",
      ["Whizbang:Locks:MaxWait"] = "00:05:00",
      ["Whizbang:Locks:PickupWindow"] = "00:00:20",
      ["Whizbang:Locks:WaitPollInterval"] = "00:00:01",
      ["Whizbang:Locks:HistoryRetention"] = "1.00:00:00",
      ["Whizbang:Locks:FailoverSuspectWindow"] = "00:02:00",
      ["Whizbang:Locks:ReapBatch"] = "50",
      ["Whizbang:Locks:DeadlockScanLimit"] = "3",
      ["Whizbang:Locks:FailoverTokenGap"] = "99",
      ["Whizbang:Locks:PublishAcquired"] = "true",
      ["Whizbang:Locks:PublishReleased"] = "true",
      ["Whizbang:Locks:PublishWaitStarted"] = "true",
    }).Build();

    var bound = LockOptions.Bind(configuration);
    var defaults = LockOptions.Bind(new ConfigurationBuilder().Build());

    await Assert.That(bound.DefaultContention).IsEqualTo(LockContention.Wait);
    await Assert.That(bound.DefaultLease).IsEqualTo(TimeSpan.FromMinutes(2));
    await Assert.That(bound.SessionLease).IsEqualTo(TimeSpan.FromSeconds(45));
    await Assert.That(bound.MaxWait).IsEqualTo(TimeSpan.FromMinutes(5));
    await Assert.That(bound.PickupWindow).IsEqualTo(TimeSpan.FromSeconds(20));
    await Assert.That(bound.WaitPollInterval).IsEqualTo(TimeSpan.FromSeconds(1));
    await Assert.That(bound.HistoryRetention).IsEqualTo(TimeSpan.FromDays(1));
    await Assert.That(bound.FailoverSuspectWindow).IsEqualTo(TimeSpan.FromMinutes(2));
    await Assert.That(bound.ReapBatch).IsEqualTo(50);
    await Assert.That(bound.DeadlockScanLimit).IsEqualTo(3);
    await Assert.That(bound.FailoverTokenGap).IsEqualTo(99L);
    await Assert.That(bound.PublishAcquired && bound.PublishReleased && bound.PublishWaitStarted).IsTrue();
    await Assert.That(defaults.DefaultContention).IsEqualTo(LockContention.Reject);
    await Assert.That(defaults.PublishAcquired).IsFalse();
    await Assert.That(() => LockOptions.Bind(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task LockEventStreams_RefuseABlankLockOrAMissingScopeOrKeyAsync() {
    await Assert.That(() => LockEventStreams.For(" ", "", "k")).Throws<ArgumentException>();
    await Assert.That(() => LockEventStreams.For("a", null!, "k")).Throws<ArgumentNullException>();
    await Assert.That(() => LockEventStreams.For("a", "", null!)).Throws<ArgumentNullException>();
  }
}

/// <summary>#1390 (12): the operator's surface, the maintenance step, the event sink and the registration.</summary>
[Category("Locks")]
public sealed class LockAdministrationTests {
  [Test]
  public async Task Lists_Holdings_WithTheirWaiters_AndExplainsAKeyWithItsWaitForEdgesAsync() {
    var kit = new LockTestKit();
    var admin = new LockAdministration(kit.Locks, () => null);
    var holder = (Guid)TrackedGuid.New();
    var waiter = (Guid)TrackedGuid.New();
    var behind = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", holder);
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("free", (Guid)TrackedGuid.New());
    LockRequest request = new(TestExclusiveLock.Definition, "", "k", LockMode.Exclusive, 1, TimeSpan.FromMinutes(1));
    _ = await kit.Store.EnqueueAsync(new LockWaitCall(request, waiter, LockHolderKind.Operation, null, Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1)), default);
    _ = await kit.Store.EnqueueAsync(new LockWaitCall(request, behind, LockHolderKind.Operation, null, Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1)), default);

    var holdings = await admin.ListHoldingsAsync("test-exclusive", default);
    var waiters = await admin.ListWaitersAsync(LockFilter.All, default);
    var explained = await admin.ExplainAsync("test-exclusive", "", "k", default);

    await Assert.That(holdings.Single(h => h.LockKey == "k").Waiters).IsEqualTo(2);
    await Assert.That(holdings.Single(h => h.LockKey == "free").OldestWaiterAt.HasValue).IsFalse();
    await Assert.That(waiters.Count).IsEqualTo(2);
    await Assert.That(explained.WaitsFor).Contains((waiter, holder));
    await Assert.That(explained.WaitsFor).Contains((behind, waiter));
  }

  [Test]
  public async Task ForceRelease_IsAudited_AndTellsTheHolder_AndRequiresWhoAndWhyAsync() {
    var kit = new LockTestKit();
    var admin = new LockAdministration(kit.Locks, () => null);
    var op = (Guid)TrackedGuid.New();
    var grant = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", op);
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k2", op);

    var released = await admin.ForceReleaseAsync(grant.Token, "ops@example", "stuck import", default);
    var stale = await admin.ForceReleaseAsync(grant.Token, "ops@example", "again", default);
    var byOperation = await admin.ForceReleaseOperationAsync(op, "ops@example", "cleanup", default);

    await Assert.That(released).IsTrue();
    await Assert.That(stale).IsFalse();
    await Assert.That(byOperation).IsEqualTo(1);
    await Assert.That(kit.Sink.Of<LockForceReleased>()[0].Actor).IsEqualTo("ops@example");
    await Assert.That(kit.Sink.Of<LockLost>().All(l => l.Reason == LockReasons.FORCED)).IsTrue();
    await Assert.That(kit.Memory.GetHistory()[0].Reason).IsEqualTo(LockReasons.FORCED + ": stuck import");
    await Assert.That(async () => await admin.ForceReleaseAsync(grant.Token, " ", "why", default)).Throws<ArgumentException>();
    await Assert.That(async () => await admin.ForceReleaseOperationAsync(op, "who", " ", default)).Throws<ArgumentException>();
  }

  [Test]
  public async Task CancelWait_CancelsAnOperationsWaits_AndRequiresWhoAndWhyAsync() {
    var kit = new LockTestKit();
    var admin = new LockAdministration(kit.Locks, () => null);
    var op = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());
    _ = await kit.Store.EnqueueAsync(new LockWaitCall(new LockRequest(TestExclusiveLock.Definition, "", "k", LockMode.Exclusive, 1, TimeSpan.FromMinutes(1)),
      op, LockHolderKind.Operation, null, Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1)), default);

    var canceled = await admin.CancelWaitAsync(op, "ops@example", "abandoned", default);

    await Assert.That(canceled).IsEqualTo(1);
    await Assert.That(async () => await admin.CancelWaitAsync(op, "", "why", default)).Throws<ArgumentException>();
  }

  [Test]
  public async Task MaintenanceStep_Reaps_ScansForDeadlocks_PurgesAndChecksFailover_EachPartOnItsOwnAsync() {
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch)));
    var kit = new LockTestKit();
    using var meters = new TestMeterFactory();
    var epochs = new Epochs();
    var metrics = new LockMetrics(meters);
    using var expired = new MetricCollector<long>(meters, LockMetrics.METER_NAME, "whizbang.locks.expired");
    using var failovers = new MetricCollector<long>(meters, LockMetrics.METER_NAME, "whizbang.locks.failovers");
    var step = new LockMaintenanceStep(kit.Locks, metrics, epochs, NullLogger<LockMaintenanceStep>.Instance);
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());
    _ = await kit.Store.AcquireAsync(new LockAcquireCall([new LockRequest(TestSlotsLock.Definition with { Permits = 2 }, "", "drift",
      LockMode.Exclusive, 1, TimeSpan.FromDays(1))], (Guid)TrackedGuid.New(), LockHolderKind.Operation, null), default);
    kit.Time.Advance(TimeSpan.FromMinutes(6));

    await step.RunAsync(new ServiceCollection().BuildServiceProvider(), default);
    epochs.Epoch = "timeline-2";
    await step.RunAsync(new ServiceCollection().BuildServiceProvider(), default);
    faulting.FailReap = true;
    await new LockMaintenanceStep(new LockTestKit(store: faulting).Locks, metrics, null, NullLogger<LockMaintenanceStep>.Instance)
      .RunAsync(new ServiceCollection().BuildServiceProvider(), default);

    await Assert.That(step.Name).IsEqualTo("named-locks");
    await Assert.That(expired.GetMeasurementSnapshot().Count).IsEqualTo(1);
    await Assert.That(failovers.GetMeasurementSnapshot().Count).IsEqualTo(1);
    await Assert.That(kit.Sink.Of<LockExpired>().Count).IsEqualTo(1);
    await Assert.That(kit.Sink.Of<LockStoreFailedOver>().Single().Epoch).IsEqualTo("timeline-2");
  }

  [Test]
  public async Task MaintenanceStep_PublishesTheDeadlocksItsScanBreaksAsync() {
    var kit = new LockTestKit();
    using var meters = new TestMeterFactory();
    using var deadlocks = new MetricCollector<long>(meters, LockMetrics.METER_NAME, "whizbang.locks.deadlocks");
    var step = new LockMaintenanceStep(kit.Locks, new LockMetrics(meters), null, NullLogger<LockMaintenanceStep>.Instance);
    var one = (Guid)TrackedGuid.New();
    var two = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("a", one);
    _ = await kit.Locks.AcquireAsync<TestSlotsLock>("b", two, new LockAcquireOptions { Permits = 3 });
    kit.Memory.EnqueueUnchecked(new LockWaitCall(new LockRequest(TestSlotsLock.Definition, "", "b", LockMode.Exclusive, 1, TimeSpan.FromMinutes(1)),
      one, LockHolderKind.Operation, null, Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1)));
    kit.Memory.EnqueueUnchecked(new LockWaitCall(new LockRequest(TestExclusiveLock.Definition, "", "a", LockMode.Exclusive, 1, TimeSpan.FromMinutes(1)),
      two, LockHolderKind.Operation, null, Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1)));

    await step.RunAsync(new ServiceCollection().BuildServiceProvider(), default);

    await Assert.That(deadlocks.GetMeasurementSnapshot().Count).IsEqualTo(1);
    await Assert.That(kit.Sink.Of<LockDeadlockDetected>().Count).IsEqualTo(1);
  }

  [Test]
  public async Task Metrics_WithNoMeterFactory_RecordNothingAsync() {
    var metrics = new LockMetrics(null);

    metrics.Vacated([new LockVacancy(1, "a", "", "k", null, LockHolderKind.Operation, LockReasons.EXPIRED)]);
    metrics.WaitsReaped([new LockRefusedWait(1, "a", "", "k", null, null, null, false, LockReasons.TIMEOUT)]);
    metrics.Deadlock();
    metrics.FailedOver();

    await Assert.That(() => metrics.Vacated(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => metrics.WaitsReaped(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Sink_TellsObserversAndTheLocksLostHandlers_ThenPublishesThroughTheDispatcherAsync() {
    var observer = new Observer();
    var handler = new ExclusiveLostHandler();
    var services = new ServiceCollection()
      .AddSingleton<ILockEventObserver>(observer)
      .AddSingleton<ILockLostHandler>(handler)
      .BuildServiceProvider();
    var sink = new DispatcherLockEventSink(services.GetRequiredService<IServiceScopeFactory>());
    var lost = new LockLost { StreamId = Guid.Empty, LockName = "test-exclusive", ScopeKey = "", Key = "k", Token = 1, Reason = LockReasons.EXPIRED };
    var otherLost = lost with { LockName = "other" };

    await sink.PublishAsync(lost, default);
    await sink.PublishAsync(otherLost, default);
    await sink.PublishAsync(new LockExpired { StreamId = Guid.Empty, LockName = "a", ScopeKey = "", Key = "k", Token = 1 }, default);

    await Assert.That(observer.Seen.Count).IsEqualTo(3);
    await Assert.That(handler.Seen).IsEquivalentTo([lost]);
    await Assert.That(handler.LockName).IsEqualTo("test-exclusive");
    await Assert.That(async () => await sink.PublishAsync(null!, default)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Registration_RegistersTheEngineOnce_AndTheLostHandlersAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddWhizbangLocks();
    services.AddWhizbangLocks();
    services.AddLockLostHandler<ExclusiveLostHandler>();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<ILocks>()).IsSameReferenceAs(provider.GetRequiredService<NamedLocks>());
    await Assert.That(provider.GetRequiredService<INamedLockStore>()).IsTypeOf<InMemoryNamedLockStore>();
    await Assert.That(provider.GetRequiredService<ILockAdmin>()).IsTypeOf<LockAdministration>();
    await Assert.That(provider.GetServices<IMaintenanceStep>().OfType<LockMaintenanceStep>().Count()).IsEqualTo(1);
    using var scope = provider.CreateScope();
    await Assert.That(scope.ServiceProvider.GetServices<ILockLostHandler>().Count()).IsEqualTo(1);
    await Assert.That(scope.ServiceProvider.GetRequiredService<LockInvocationFrame>()).IsNotNull();
    await Assert.That(new ServiceCollection().AddWhizbangLocks().BuildServiceProvider().GetRequiredService<LockOptions>().DefaultContention)
      .IsEqualTo(LockContention.Reject);
    await Assert.That(() => LockServiceCollectionExtensions.AddWhizbangLocks(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => LockServiceCollectionExtensions.AddLockLostHandler<ExclusiveLostHandler>(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Explain_DrawsAnEdgeOnlyFromAnOperationsUngrantedWait_ToAnotherOperationsHoldingAsync() {
    var kit = new LockTestKit();
    var admin = new LockAdministration(kit.Locks, () => null);
    var waiting = (Guid)TrackedGuid.New();
    var granted = (Guid)TrackedGuid.New();
    LockRequest request = new(TestSlotsLock.Definition, "", "x", LockMode.Exclusive, 1, TimeSpan.FromMinutes(1));
    LockWaitCall Wait(Guid? op) => new(request, op, op is null ? LockHolderKind.Session : LockHolderKind.Operation, null,
      Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1));
    // A waiter granted at once (not yet picked up), a session's holding, and the waiting operation's own holding.
    var grantedAtOnce = await kit.Store.EnqueueAsync(Wait(granted), default);
    _ = await kit.Store.AcquireAsync(new LockAcquireCall([request], null, LockHolderKind.Session, null), default);
    _ = await kit.Store.AcquireAsync(new LockAcquireCall([request], waiting, LockHolderKind.Operation, null), default);
    _ = kit.Memory.EnqueueUnchecked(Wait(waiting));
    _ = kit.Memory.EnqueueUnchecked(Wait(null));

    var explained = await admin.ExplainAsync("test-slots", "", "x", default);

    await Assert.That(grantedAtOnce.GrantedToken.HasValue).IsTrue();
    await Assert.That(explained.Waiters.Count).IsEqualTo(3);
    await Assert.That(explained.WaitsFor).IsEquivalentTo([(waiting, granted)]);
  }

  [Test]
  public async Task Metrics_CountEachReapedWait_ByLockAndReasonAsync() {
    using var meters = new TestMeterFactory();
    using var reaped = new MetricCollector<long>(meters, LockMetrics.METER_NAME, "whizbang.locks.waiters_reaped");
    var metrics = new LockMetrics(meters);

    metrics.WaitsReaped([new LockRefusedWait(1, "a", "", "k", null, null, null, false, LockReasons.TIMEOUT)]);

    var measurement = reaped.GetMeasurementSnapshot().Single();
    await Assert.That(measurement.Tags["lock"]).IsEqualTo("a");
    await Assert.That(measurement.Tags["reason"]).IsEqualTo(LockReasons.TIMEOUT);
  }

  [Test]
  public async Task MaintenanceStep_AFailover_NamesTheHoldingsGrantedJustBeforeItAsSuspectAsync() {
    var kit = new LockTestKit();
    var epochs = new Epochs();
    var step = new LockMaintenanceStep(kit.Locks, new LockMetrics(null), epochs, NullLogger<LockMaintenanceStep>.Instance);
    await step.RunAsync(new ServiceCollection().BuildServiceProvider(), default);
    var grant = await kit.Locks.AcquireAsync<TestExclusiveLock>("recent", (Guid)TrackedGuid.New());

    epochs.Epoch = "timeline-2";
    await step.RunAsync(new ServiceCollection().BuildServiceProvider(), default);

    await Assert.That(kit.Sink.Of<LockStoreFailedOver>().Single().SuspectTokens).IsEquivalentTo([grant.Token]);
  }

  private sealed class Epochs : ILockStoreEpochSource {
    public string Epoch { get; set; } = "timeline-1";
    public Task<string> CurrentEpochAsync(CancellationToken cancellationToken) => Task.FromResult(Epoch);
  }

  private sealed class Observer : ILockEventObserver {
    public List<ILockEvent> Seen { get; } = [];
    public ValueTask OnLockEventAsync(ILockEvent lockEvent, CancellationToken cancellationToken) {
      Seen.Add(lockEvent);
      return ValueTask.CompletedTask;
    }
  }

  internal sealed class ExclusiveLostHandler : LockLostHandler<TestExclusiveLock> {
    public List<LockLost> Seen { get; } = [];
    public override ValueTask OnLockLostAsync(LockLost lost, CancellationToken cancellationToken) {
      Seen.Add(lost);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class TestMeterFactory : IMeterFactory {
    private readonly List<Meter> _meters = [];
    public Meter Create(MeterOptions options) {
      var meter = new Meter(new MeterOptions(options.Name) { Version = options.Version, Scope = this });
      _meters.Add(meter);
      return meter;
    }
    public void Dispose() {
      foreach (var meter in _meters) {
        meter.Dispose();
      }
    }
  }
}
