// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.ValueObjects;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Locks the bridge between <see cref="ISagaEventEmitter"/> and
/// <see cref="IDispatcher"/> — specifically that
/// <c>PublishAsync(TEvent, DateTimeOffset?)</c> with a non-null scheduledFor
/// routes through the dispatcher's options overload with
/// <see cref="DispatchOptions.ScheduledFor"/> populated, and that null
/// scheduledFor falls back to the simple PublishAsync path so the immediate-
/// dispatch contract is preserved verbatim.
/// </summary>
[Category("Unit")]
[Category("Saga")]
public class DispatcherSagaEventEmitterTests {

  /// <summary>A test-only event to drive the dispatcher's generic surface.</summary>
  public sealed class TestEvent : IEvent {
    [StreamId] public Guid EntityId { get; set; }
    public Guid MessageId { get; set; } = TrackedGuid.New().Value;
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? CorrelationId { get; set; }
    public Guid? CausationId { get; set; }
  }

  [Test]
  public async Task PublishAsync_WithScheduledFor_RoutesThroughOptionsOverloadAsync() {
    var fireAt = DateTimeOffset.UtcNow.AddMinutes(7);
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);

    await emitter.PublishAsync(new TestEvent(), fireAt);

    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(1)
      .Because("Non-null scheduledFor must route through PublishAsync(event, DispatchOptions).");
    await Assert.That(dispatcher.SimpleCallCount).IsEqualTo(0)
      .Because("The simple PublishAsync overload must NOT be called when scheduledFor is non-null.");
    await Assert.That(dispatcher.LastCapturedOptions).IsNotNull();
    await Assert.That(dispatcher.LastCapturedOptions!.ScheduledFor)
      .IsEqualTo((DateTimeOffset?)fireAt)
      .Because("DispatchOptions.ScheduledFor must equal the value supplied to the emitter.");
  }

  [Test]
  public async Task PublishAsync_WithNullScheduledFor_FallsBackToImmediatePathAsync() {
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);

    await emitter.PublishAsync(new TestEvent(), scheduledFor: null);

    await Assert.That(dispatcher.SimpleCallCount).IsEqualTo(1)
      .Because("Null scheduledFor means immediate dispatch — go through the simple PublishAsync overload.");
    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(0)
      .Because("Don't pay for the options object allocation when scheduledFor is null.");
  }

  [Test]
  public async Task PublishAsync_NoSchedulingOverload_DelegatesToDispatcherAsync() {
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);

    await emitter.PublishAsync(new TestEvent());

    await Assert.That(dispatcher.SimpleCallCount).IsEqualTo(1);
    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(0);
  }

  /// <summary>
  /// The stranded-saga sweep publishes from a maintenance worker with no request of its own; the tick
  /// must reach the dispatcher as the system acting in the saga's tenant, claim-keyed.
  /// </summary>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task PublishOnceInTenantAsync_PublishesAsTheSystemInThatTenantAsync() {
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);

    var won = await ((ISagaEventEmitter)emitter).PublishOnceInTenantAsync("tenant-a", "sweep:1", new TestEvent(), CancellationToken.None);

    await Assert.That(won).IsTrue();
    await Assert.That(dispatcher.LastPublishOnceClaimKey).IsEqualTo("sweep:1");
    await Assert.That(dispatcher.LastPublishOnceScope?.TenantId).IsEqualTo("tenant-a")
      .Because("the tick is handled where it is received, in the scope it was published with");
    await Assert.That(dispatcher.LastPublishOnceScope?.UserId).IsEqualTo("SYSTEM");
  }

  /// <summary>Sagas that are not tenant-scoped are swept for all tenants.</summary>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task PublishOnceInTenantAsync_NoTenant_PublishesForAllTenantsAsync() {
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);

    await ((ISagaEventEmitter)emitter).PublishOnceInTenantAsync(null, "sweep:2", new TestEvent(), CancellationToken.None);

    await Assert.That(dispatcher.LastPublishOnceScope?.TenantId).IsEqualTo(Whizbang.Core.Lenses.TenantConstants.AllTenants);
  }

  /// <summary>
  /// The sweep's reads come before its publish and go through tenant-scoped lenses; the work must run
  /// as the system in the saga's tenant, and the worker's own context must come back afterwards.
  /// </summary>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task RunInTenantAsync_RunsTheWorkAsTheSystemInThatTenantAsync() {
    Whizbang.Core.Security.ScopeContextAccessor.CurrentContext = null;
    Whizbang.Core.Security.ScopeContextAccessor.CurrentInitiatingContext = null;
    var emitter = new DispatcherSagaEventEmitter(new RecordingDispatcher());
    var accessor = new Whizbang.Core.Security.ScopeContextAccessor();

    var seen = await ((ISagaEventEmitter)emitter).RunInTenantAsync(
      "tenant-a", _ => Task.FromResult(accessor.Current?.Scope), CancellationToken.None);

    await Assert.That(seen?.TenantId).IsEqualTo("tenant-a")
      .Because("a tenant-scoped lens throws when no ambient tenant is present");
    await Assert.That(seen?.UserId).IsEqualTo("SYSTEM");
    await Assert.That(Whizbang.Core.Security.ScopeContextAccessor.CurrentContext).IsNull()
      .Because("the next saga in the sweep may belong to another tenant");
  }

  /// <summary>
  /// A run with no tenant is worked as the system for all tenants, the context
  /// <see cref="DispatcherSagaEventEmitter.PublishOnceInTenantAsync{TEvent}"/> gives no tenant (#3162): the sweep that
  /// calls it runs on a maintenance worker with no context of its own, and a trigger published inside the work with none
  /// was refused by its receiver and dead-lettered.
  /// </summary>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task RunInTenantAsync_NoTenant_RunsTheWorkAsTheSystemForAllTenantsAsync() {
    Whizbang.Core.Security.ScopeContextAccessor.CurrentContext = null;
    Whizbang.Core.Security.ScopeContextAccessor.CurrentInitiatingContext = null;
    var emitter = new DispatcherSagaEventEmitter(new RecordingDispatcher());
    using var cts = new CancellationTokenSource();

    var (scope, token) = await ((ISagaEventEmitter)emitter).RunInTenantAsync(
      null, ct => Task.FromResult((Whizbang.Core.Security.ScopeContextAccessor.CurrentContext?.Scope, ct)), cts.Token);

    await Assert.That(scope?.UserId).IsEqualTo("SYSTEM")
      .Because("work with no tenant and no caller must still publish with a context a strict receiver accepts");
    await Assert.That(scope?.TenantId).IsEqualTo(Whizbang.Core.Lenses.TenantConstants.AllTenants);
    await Assert.That(token).IsEqualTo(cts.Token);
    await Assert.That(Whizbang.Core.Security.ScopeContextAccessor.CurrentContext).IsNull()
      .Because("the caller's own context comes back afterwards");
  }

  [Test]
  public async Task RunInTenantAsync_NullWork_ThrowsAsync() {
    var emitter = new DispatcherSagaEventEmitter(new RecordingDispatcher());

    await Assert.That(async () => await ((ISagaEventEmitter)emitter).RunInTenantAsync<int>("tenant-a", null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task PublishOnceAsync_ForwardsClaimKeyAndEventToDispatcherAsync() {
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);
    const string key = "saga-completed:bulk-job:abc";
    var evt = new TestEvent();

    var result = await emitter.PublishOnceAsync(key, evt, CancellationToken.None);

    await Assert.That(dispatcher.PublishOnceCallCount).IsEqualTo(1)
      .Because("PublishOnceAsync must route through IDispatcher.PublishOnceAsync exactly.");
    await Assert.That(dispatcher.LastPublishOnceClaimKey).IsEqualTo(key);
    await Assert.That(result).IsTrue();
  }

  [Test]
  public async Task Constructor_NullDispatcher_ThrowsAsync() {
    DispatcherSagaEventEmitter? _ = null;
    await Assert.That(() => _ = new DispatcherSagaEventEmitter(null!)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => _ = new DispatcherSagaEventEmitter(null!, new Claims())).ThrowsExactly<ArgumentNullException>();
  }

  /// <summary>Claims are read from and released in the claim store <c>PublishOnceAsync</c> claims in.</summary>
  [Test]
  public async Task FindClaimedAndRelease_GoToTheClaimStoreAsync() {
    var claims = new Claims { Held = { "held" } };
    var emitter = new DispatcherSagaEventEmitter(new RecordingDispatcher(), claims);

    var found = await emitter.FindClaimedAsync(["held", "free"], CancellationToken.None);
    var released = await emitter.ReleaseClaimAsync("held", CancellationToken.None);

    await Assert.That(found).IsEquivalentTo(["held"]);
    await Assert.That(released).IsTrue();
    await Assert.That(claims.Held).IsEmpty();
  }

  /// <summary>
  /// A closed run's reclaim goes to the driver's reclaimer, request and answer unchanged; with no reclaimer the emitter
  /// answers null, which the saga service reads as "cannot reclaim here" (#2695). The container picks the reclaiming
  /// constructor when the driver registers a reclaimer.
  /// </summary>
  [Test]
  public async Task ReclaimClosedRunAsync_PassesTheRequestToTheReclaimer_OrReturnsNullWithoutOneAsync() {
    var reclaimer = new RecordingReclaimer();
    var withReclaimer = new DispatcherSagaEventEmitter(new RecordingDispatcher(), new Claims(), reclaimer);
    var request = new Whizbang.Core.Messaging.ClosedRunReclaimRequest { ClosedClaimKey = "saga-closed:s:1", Grace = TimeSpan.FromDays(7) };

    var answer = await withReclaimer.ReclaimClosedRunAsync(request, CancellationToken.None);

    await Assert.That(reclaimer.Requests).IsEquivalentTo([request]);
    await Assert.That(answer).IsSameReferenceAs(reclaimer.Answer);
    await Assert.That(await new DispatcherSagaEventEmitter(new RecordingDispatcher(), new Claims(), reclaimer: null)
      .ReclaimClosedRunAsync(request, CancellationToken.None)).IsNull();
    await Assert.That(await new DispatcherSagaEventEmitter(new RecordingDispatcher()).ReclaimClosedRunAsync(request, CancellationToken.None)).IsNull();

    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Whizbang.Core.IDispatcher>(services, new RecordingDispatcher());
    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Whizbang.Core.Dispatch.IClaimedEmissionStore>(services, new Claims());
    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Whizbang.Core.Messaging.IClosedRunReclaimer>(services, reclaimer);
    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<ISagaEventEmitter, DispatcherSagaEventEmitter>(services);
    await using var sp = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
    var resolved = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ISagaEventEmitter>(sp);
    await Assert.That(await resolved.ReclaimClosedRunAsync(request, CancellationToken.None)).IsSameReferenceAs(reclaimer.Answer)
      .Because("the container builds the emitter with the driver's reclaimer");
  }

  /// <summary>
  /// The closed-run scan goes to the driver's reclaimer, asking about the closing event in the form the event store holds
  /// it (#2762); with no reclaimer, or the emitter's and the reclaimer's own defaults, it cannot tell.
  /// </summary>
  [Test]
  public async Task ScanClosedRunsAsync_AsksTheReclaimerForTheClosingEventsType_OrReturnsNullWithoutOneAsync() {
    var reclaimer = new ScanningReclaimer();
    ISagaEventEmitter emitter = new DispatcherSagaEventEmitter(new RecordingDispatcher(), new Claims(), reclaimer);

    var scan = await emitter.ScanClosedRunsAsync("saga-closed:s:after", 25, CancellationToken.None);

    await Assert.That(scan).IsSameReferenceAs(reclaimer.Answer);
    await Assert.That(reclaimer.Scans).IsEquivalentTo(new (string?, int, string)[] { ("saga-closed:s:after", 25, Whizbang.Core.TypeNameFormatter.Format(typeof(SagaClosedEvent))) });
    await Assert.That(await ((ISagaEventEmitter)new DispatcherSagaEventEmitter(new RecordingDispatcher(), new Claims(), reclaimer: null))
      .ScanClosedRunsAsync(null, 25, CancellationToken.None)).IsNull();
    await Assert.That(await ((ISagaEventEmitter)new OnceOnlyEmitter()).ScanClosedRunsAsync(null, 25, CancellationToken.None)).IsNull()
      .Because("an emitter written before the scan existed cannot tell");
    await Assert.That(await ((Whizbang.Core.Messaging.IClosedRunReclaimer)new RecordingReclaimer())
      .ScanClosedRunsAsync(null, 25, "t", CancellationToken.None)).IsNull()
      .Because("a reclaimer written before the scan existed cannot tell");
  }

  [Test]
  public async Task ReleaseDeadLetteredReclaimsAsync_AsksTheReclaimerForTheTriggerAndClosingTypes_OrReturnsNullWithoutOneAsync() {
    var reclaimer = new ScanningReclaimer();
    ISagaEventEmitter emitter = new DispatcherSagaEventEmitter(new RecordingDispatcher(), new Claims(), reclaimer);

    var released = await emitter.ReleaseDeadLetteredReclaimsAsync(["SagaA"], 10, 3, CancellationToken.None);

    await Assert.That(released).IsSameReferenceAs(reclaimer.Released);
    var (triggerType, sagaNames, closingEventType, limit, maxRearms) = reclaimer.Releases.Single();
    await Assert.That(triggerType).IsEqualTo(Whizbang.Core.TypeNameFormatter.Format(typeof(SagaReclaimDueEvent)));
    await Assert.That(closingEventType).IsEqualTo(Whizbang.Core.TypeNameFormatter.Format(typeof(SagaClosedEvent)));
    await Assert.That(sagaNames).IsEquivalentTo(["SagaA"]);
    await Assert.That(limit).IsEqualTo(10);
    await Assert.That(maxRearms).IsEqualTo(3);
    await Assert.That(await ((ISagaEventEmitter)new DispatcherSagaEventEmitter(new RecordingDispatcher(), new Claims(), reclaimer: null))
      .ReleaseDeadLetteredReclaimsAsync(["SagaA"], 10, 3, CancellationToken.None)).IsNull();
    await Assert.That(await ((ISagaEventEmitter)new OnceOnlyEmitter()).ReleaseDeadLetteredReclaimsAsync(["SagaA"], 10, 3, CancellationToken.None)).IsNull()
      .Because("an emitter written before the release existed cannot tell");
    await Assert.That(await ((Whizbang.Core.Messaging.IClosedRunReclaimer)new RecordingReclaimer())
      .ReleaseDeadLetteredReclaimsAsync("t", ["SagaA"], "c", 10, 3, CancellationToken.None)).IsNull()
      .Because("a reclaimer written before the release existed cannot tell");
  }

  private sealed class ScanningReclaimer : Whizbang.Core.Messaging.IClosedRunReclaimer {
    public List<(string? After, int Window, string ClosingEventType)> Scans { get; } = [];
    public Whizbang.Core.Messaging.ClosedRunScan Answer { get; } = new([], null);
    public List<(string TriggerType, IReadOnlyCollection<string> SagaNames, string ClosingEventType, int Limit, int MaxRearms)> Releases { get; } = [];
    public IReadOnlyList<Whizbang.Core.Messaging.UnarmedClosedRun> Released { get; } = [];

    public Task<IReadOnlyList<Whizbang.Core.Messaging.UnarmedClosedRun>?> ReleaseDeadLetteredReclaimsAsync(
        string triggerType, IReadOnlyCollection<string> sagaNames, string closingEventType, int limit, int maxRearms,
        CancellationToken cancellationToken = default) {
      Releases.Add((triggerType, sagaNames, closingEventType, limit, maxRearms));
      return Task.FromResult<IReadOnlyList<Whizbang.Core.Messaging.UnarmedClosedRun>?>(Released);
    }

    public Task<Whizbang.Core.Messaging.ClosedRunReclaimResult> ReclaimAsync(
        Whizbang.Core.Messaging.ClosedRunReclaimRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Whizbang.Core.Messaging.ClosedRunScan?> ScanClosedRunsAsync(
        string? after, int window, string closingEventType, CancellationToken cancellationToken = default) {
      Scans.Add((after, window, closingEventType));
      return Task.FromResult<Whizbang.Core.Messaging.ClosedRunScan?>(Answer);
    }
  }

  private sealed class RecordingReclaimer : Whizbang.Core.Messaging.IClosedRunReclaimer {
    public List<Whizbang.Core.Messaging.ClosedRunReclaimRequest> Requests { get; } = [];
    public Whizbang.Core.Messaging.ClosedRunReclaimResult Answer { get; } =
      new(Whizbang.Core.Messaging.ClosedRunReclaimStatus.Reclaimed, DateTimeOffset.UnixEpoch, 1, 2);

    public Task<Whizbang.Core.Messaging.ClosedRunReclaimResult> ReclaimAsync(
        Whizbang.Core.Messaging.ClosedRunReclaimRequest request, CancellationToken cancellationToken = default) {
      Requests.Add(request);
      return Task.FromResult(Answer);
    }
  }

  /// <summary>
  /// A claim store that cannot say which keys are held reads as none held, and one with no claim
  /// store at all reads and releases nothing.
  /// </summary>
  [Test]
  public async Task FindClaimed_StoreCannotTellOrNoStore_ReadsAsNoneHeldAsync() {
    var cannotTell = new DispatcherSagaEventEmitter(new RecordingDispatcher(), new ClaimOnlyStore());
    var noStore = new DispatcherSagaEventEmitter(new RecordingDispatcher());

    await Assert.That(await cannotTell.FindClaimedAsync(["k"], CancellationToken.None)).IsEmpty();
    await Assert.That(await cannotTell.ReleaseClaimAsync("k", CancellationToken.None)).IsFalse();
    await Assert.That(await noStore.FindClaimedAsync(["k"], CancellationToken.None)).IsEmpty();
    await Assert.That(await noStore.ReleaseClaimAsync("k", CancellationToken.None)).IsFalse();
  }

  /// <summary>
  /// A publish that names its holder goes through the dispatcher's holder overload, and the holder is read
  /// back from the claim store; with no store, or one that cannot tell, there is no holder to read.
  /// </summary>
  [Test]
  public async Task PublishOnceWithAHolder_AndGetClaimHolder_GoThroughTheDispatcherAndTheStoreAsync() {
    var dispatcher = new RecordingDispatcher();
    var holder = Guid.CreateVersion7();
    var claims = new Claims { Holders = { ["held"] = holder } };
    var emitter = new DispatcherSagaEventEmitter(dispatcher, claims);

    var won = await emitter.PublishOnceAsync("saga-completed:s:1", new TestEvent(), holder, CancellationToken.None);

    await Assert.That(won).IsTrue();
    await Assert.That(dispatcher.PublishOnceHolders["saga-completed:s:1"]).IsEqualTo(holder);
    await Assert.That(await emitter.GetClaimHolderAsync("held", CancellationToken.None)).IsEqualTo((Guid?)holder);
    await Assert.That(await new DispatcherSagaEventEmitter(dispatcher).GetClaimHolderAsync("held", CancellationToken.None)).IsNull();
    await Assert.That(await new DispatcherSagaEventEmitter(dispatcher, new ClaimOnlyStore()).GetClaimHolderAsync("held", CancellationToken.None)).IsNull();
  }

  /// <summary>
  /// An emitter written before holders existed still publishes once when asked with a holder, through its
  /// own once-only publish, and names no holder when asked for one.
  /// </summary>
  [Test]
  public async Task EmitterDefaults_HolderPublishDelegates_AndNoHolderIsReadAsync() {
    var minimal = new OnceOnlyEmitter();
    ISagaEventEmitter emitter = minimal;

    var won = await emitter.PublishOnceAsync("k", new TestEvent(), Guid.CreateVersion7(), CancellationToken.None);

    await Assert.That(won).IsTrue();
    await Assert.That(minimal.Keys).IsEquivalentTo(["k"]);
    await Assert.That(await emitter.GetClaimHolderAsync("k", CancellationToken.None)).IsNull();
  }

  /// <summary>
  /// A scheduled once-only publish claims in the store, then publishes through the options overload on the schedule; a
  /// second one for the same key publishes nothing.
  /// </summary>
  [Test]
  public async Task ScheduledPublishOnce_ClaimsThenPublishesOnSchedule_OnceAsync() {
    var dispatcher = new RecordingDispatcher();
    var claims = new Claims();
    var emitter = new DispatcherSagaEventEmitter(dispatcher, claims);
    var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(2);

    var first = await emitter.PublishOnceAsync("saga-deadline:S:1", new TestEvent(), at, CancellationToken.None);
    var second = await emitter.PublishOnceAsync("saga-deadline:S:1", new TestEvent(), at, CancellationToken.None);

    await Assert.That((first, second)).IsEqualTo((true, false));
    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(1);
    await Assert.That(dispatcher.LastCapturedOptions!.ScheduledFor).IsEqualTo((DateTimeOffset?)at);
    await Assert.That(claims.Held).Contains("saga-deadline:S:1");
  }

  /// <summary>
  /// A scheduled trigger armed by background work with no context of its own (the stranded-saga sweep arming a run with
  /// no tenant) is published as the system for all tenants (#2864). Published in no context at all, it failed every
  /// lifecycle stage of the flush that stored it under a strict security policy, and fired later in its receptor still
  /// without one.
  /// </summary>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task ScheduledPublishOnce_WithNoContext_IsPublishedAsTheSystemForAllTenantsAsync() {
    Whizbang.Core.Security.ScopeContextAccessor.CurrentContext = null;
    Whizbang.Core.Security.ScopeContextAccessor.CurrentInitiatingContext = null;
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher, new Claims());

    _ = await emitter.PublishOnceAsync("saga-reclaim:S:1", new TestEvent(), new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

    await Assert.That(dispatcher.LastOptionsScope?.UserId).IsEqualTo("SYSTEM")
      .Because("the trigger must carry a context its lifecycle stages and its receptor can establish");
    await Assert.That(dispatcher.LastOptionsScope?.TenantId).IsEqualTo(Whizbang.Core.Lenses.TenantConstants.AllTenants);
    await Assert.That(Whizbang.Core.Security.ScopeContextAccessor.CurrentContext).IsNull()
      .Because("the caller's own context comes back afterwards");
  }

  /// <summary>The same for a scheduled publish without a claim (a reclaim deferred to a later time).</summary>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task ScheduledPublish_WithNoContext_IsPublishedAsTheSystemForAllTenantsAsync() {
    Whizbang.Core.Security.ScopeContextAccessor.CurrentContext = null;
    Whizbang.Core.Security.ScopeContextAccessor.CurrentInitiatingContext = null;
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);

    await emitter.PublishAsync(new TestEvent(), new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero));

    await Assert.That(dispatcher.LastOptionsScope?.UserId).IsEqualTo("SYSTEM");
    await Assert.That(dispatcher.LastOptionsScope?.TenantId).IsEqualTo(Whizbang.Core.Lenses.TenantConstants.AllTenants);
  }

  /// <summary>
  /// A scheduled trigger published in a context (the run's tenant, or the receptor a deferred reclaim runs in) keeps it:
  /// only a publish with no context at all is given the system's.
  /// </summary>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task ScheduledPublishOnce_InTheCallersContext_IsPublishedInItAsync() {
    Whizbang.Core.Security.ScopeContextAccessor.CurrentContext = null;
    Whizbang.Core.Security.ScopeContextAccessor.CurrentInitiatingContext = null;
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher, new Claims());

    _ = await ((ISagaEventEmitter)emitter).RunInTenantAsync("tenant-a",
      ct => emitter.PublishOnceAsync("saga-reclaim:S:2", new TestEvent(), new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), ct),
      CancellationToken.None);

    await Assert.That(dispatcher.LastOptionsScope?.TenantId).IsEqualTo("tenant-a")
      .Because("a run's trigger is published in the run's tenant");
  }

  /// <summary>A scheduled publish that fails gives its claim back, so a retry can arm it, and the failure propagates.</summary>
  [Test]
  public async Task ScheduledPublishOnce_PublishFails_GivesTheClaimBackAsync() {
    var dispatcher = new RecordingDispatcher { FailOptionsPublish = new InvalidOperationException("outbox down") };
    var claims = new Claims();
    var emitter = new DispatcherSagaEventEmitter(dispatcher, claims);

    await Assert.That(() => emitter.PublishOnceAsync("k", new TestEvent(), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), CancellationToken.None))
      .ThrowsExactly<InvalidOperationException>();

    await Assert.That(claims.Held).IsEmpty();
  }

  /// <summary>With no claim store the publish is made on schedule without a claim; a failure still propagates.</summary>
  [Test]
  public async Task ScheduledPublishOnce_NoClaimStore_PublishesOnScheduleAsync() {
    var dispatcher = new RecordingDispatcher();
    var emitter = new DispatcherSagaEventEmitter(dispatcher);
    var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddHours(1);

    var published = await emitter.PublishOnceAsync("k", new TestEvent(), at, CancellationToken.None);
    dispatcher.FailOptionsPublish = new InvalidOperationException("outbox down");

    await Assert.That(published).IsTrue();
    await Assert.That(dispatcher.LastCapturedOptions!.ScheduledFor).IsEqualTo((DateTimeOffset?)at);
    await Assert.That(() => emitter.PublishOnceAsync("k", new TestEvent(), at, CancellationToken.None)).ThrowsExactly<InvalidOperationException>();
  }

  /// <summary>
  /// An emitter written before scheduled claims existed publishes on schedule, through its own scheduled publish, and
  /// reports that it published.
  /// </summary>
  [Test]
  public async Task EmitterDefaults_ScheduledPublishOnce_PublishesOnScheduleWithoutAClaimAsync() {
    var minimal = new OnceOnlyEmitter();
    ISagaEventEmitter emitter = minimal;

    var published = await emitter.PublishOnceAsync("k", new TestEvent(), DateTimeOffset.UnixEpoch, CancellationToken.None);

    await Assert.That(published).IsTrue();
    await Assert.That(minimal.Keys).IsEmpty().Because("no claim is taken");
    await Assert.That(minimal.Plain).IsEqualTo(1);
  }

  private sealed class OnceOnlyEmitter : ISagaEventEmitter {
    public List<string> Keys { get; } = [];
    public int Plain { get; private set; }
    public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent {
      Plain++;
      return Task.CompletedTask;
    }
    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent {
      Keys.Add(claimKey);
      return Task.FromResult(true);
    }
  }

  private sealed class Claims : IClaimedEmissionStore {
    public HashSet<string> Held { get; } = [];
    public Dictionary<string, Guid> Holders { get; } = new(StringComparer.Ordinal);
    public Task<Guid?> GetClaimedByAsync(string claimKey, CancellationToken cancellationToken)
      => Task.FromResult(Holders.TryGetValue(claimKey, out var holder) ? holder : (Guid?)null);
    public Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken)
      => Task.FromResult(Held.Add(claimKey));
    public Task<IReadOnlySet<string>?> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken)
      => Task.FromResult<IReadOnlySet<string>?>(claimKeys.Where(Held.Contains).ToHashSet());
    public Task<bool> ReleaseAsync(string claimKey, CancellationToken cancellationToken)
      => Task.FromResult(Held.Remove(claimKey));
  }

  /// <summary>A claim store written before claims could be read back: it only claims.</summary>
  private sealed class ClaimOnlyStore : IClaimedEmissionStore {
    public Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken)
      => Task.FromResult(true);
  }
}
