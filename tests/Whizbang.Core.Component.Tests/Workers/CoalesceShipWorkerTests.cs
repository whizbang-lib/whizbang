// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Priority;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.Tests.Tags;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Tests for <see cref="CoalesceShipWorker"/> — the generic sliding-window coalesce shipper.
/// Per group and per tick it reads pending stats and folds when the group has gone QUIET
/// (newest single older than SlideSeconds) or gone OVERDUE (oldest older than
/// MaxDelaySeconds), fetching in MaxBatchCount chunks, building the binding's composite, and
/// completing fold + insert atomically through the coordinator seam. Matured strays are
/// RELEASED (group + floor cleared) on startup recovery and as a per-tick backstop.
/// No wall-clock waits: decisions run through <see cref="CoalesceShipWorker.RunOnceAsync"/>
/// with a FakeTimeProvider, mirroring the MaintenanceWorker seam idiom.
/// </summary>
[Category("Workers")]
public class CoalesceShipWorkerTests {
  private static readonly DateTimeOffset _testNow = new(2026, 8, 18, 12, 0, 0, TimeSpan.Zero);

  #region Slide / max-delay firing decisions

  [Test]
  public async Task RunOnce_WhileTheRunPermitIsClosed_FoldsNothingUntilItReopensAsync() {
    // #2045: folding takes the pending singles for this instance, so the shipper obeys the run permit: a tick waits at
    // the permit before reading anything, and the tick is a hold the run-control path waits for.
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new FakeCoalesceCoordinator();
    var tagOptions = new TagOptions();
    tagOptions.Coalesce("record-digest", c => c.SlideSeconds = 15);
    var resolver = new CoalesceGroupResolver(tagOptions, time,
      () => [CoalesceTestTags.TagRegistration(typeof(TestFoldedEvent), "record-digest")]);
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    var worker = _buildWorker(coordinator, resolver, time, permit);
    coordinator.Stats = [_stats("record-digest", count: 3, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = _singles(3);
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Paused, CancellationToken.None);

    var tick = worker.RunOnceAsync(CancellationToken.None);
    await Assert.That(tick.IsCompleted).IsFalse();
    await Assert.That(coordinator.StatsCalls).IsEqualTo(0);

    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Running, CancellationToken.None);
    await tick;
    await Assert.That(coordinator.FetchedGroups).Contains("record-digest");
    await Assert.That(permit.Held).IsEqualTo(0);
    await Assert.That(((Whizbang.Core.RunControl.IObeysRunPermit)worker).RunPermit).IsSameReferenceAs(permit);
  }

  [Test]
  public async Task RunOnce_GroupStillArriving_DoesNotFoldAsync() {
    // Newest single is 5s old with a 15s slide — the window is still open; a fold now would
    // split a burst instead of shipping its entire tail at burst-end.
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    coordinator.Stats = [_stats("record-digest", count: 10, oldestAge: 30, newestAge: 5)];

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.FetchedGroups).IsEmpty();
  }

  [Test]
  public async Task RunOnce_GroupQuiet_FoldsAsync() {
    // Newest single is 20s old with a 15s slide — quiet: the burst ended, fold the tail.
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    coordinator.Stats = [_stats("record-digest", count: 3, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = _singles(3);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.FetchedGroups).Contains("record-digest");
    await Assert.That(coordinator.CompletedFolds.Count).IsEqualTo(1);
    await Assert.That(coordinator.CompletedFolds[0].FoldedIds.Count).IsEqualTo(3);
    await Assert.That(coordinator.CompletedFolds[0].Composites.Length).IsEqualTo(1);
  }

  [Test]
  public async Task RunOnce_ContinuousArrivalsPastMaxDelay_FoldsAnywayAsync() {
    // The slide never goes quiet under continuous arrivals (newest 2s old), but the oldest
    // pending single has blown MaxDelaySeconds — the freshness cap forces an oldest-first ship.
    var (worker, coordinator, _) = _build(configureBinding: c => {
      c.SlideSeconds = 15;
      c.MaxDelaySeconds = 120;
    });
    coordinator.Stats = [_stats("record-digest", count: 5, oldestAge: 130, newestAge: 2)];
    coordinator.PendingSingles["record-digest"] = _singles(5);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.CompletedFolds.Count).IsEqualTo(1);
  }

  [Test]
  public async Task RunOnce_UnboundGroupInStats_IsNotFoldedAsync() {
    // A group present in the table but no longer bound (binding removed / disabled) must not
    // fold — its rows surface via the release backstop when their floors mature.
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    coordinator.Stats = [_stats("unbound-group", count: 4, oldestAge: 500, newestAge: 400)];

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.FetchedGroups).IsEmpty();
    await Assert.That(coordinator.ReleasedGroups).Contains("unbound-group")
      .Because("unbound strays must still degrade to individual shipping, never sit forever");
  }

  #endregion

  #region Chunking

  [Test]
  public async Task RunOnce_PendingLargerThanMaxBatch_FoldsInChunksAsync() {
    // 7 pending with MaxBatchCount 3: the fold loop drains in 3+3+1 — three composites,
    // every single folded exactly once.
    var (worker, coordinator, _) = _build(configureBinding: c => {
      c.SlideSeconds = 15;
      c.MaxBatchCount = 3;
    });
    coordinator.Stats = [_stats("record-digest", count: 7, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = _singles(7);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.CompletedFolds.Count).IsEqualTo(3);
    await Assert.That(coordinator.CompletedFolds[0].FoldedIds.Count).IsEqualTo(3);
    await Assert.That(coordinator.CompletedFolds[1].FoldedIds.Count).IsEqualTo(3);
    await Assert.That(coordinator.CompletedFolds[2].FoldedIds.Count).IsEqualTo(1);
    var allFolded = coordinator.CompletedFolds.SelectMany(f => f.FoldedIds).ToList();
    await Assert.That(allFolded.Count).IsEqualTo(allFolded.Distinct().Count());
  }

  [Test]
  public async Task RunOnce_PendingPayloadsLargerThanMaxBatchBytes_FoldsInChunksAsync() {
    // 4 singles of about 100 KB with a 250 KB byte cap: a composite closes on the single that crosses the cap, so the
    // batch ships as two composites (3 + 1), split by size and not only by count. Unbounded, large singles made one
    // message no broker accepts.
    var (worker, coordinator, _) = _build(configureBinding: c => {
      c.SlideSeconds = 15;
      c.MaxBatchBytes = 250_000;
    });
    coordinator.Stats = [_stats("record-digest", count: 4, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = [.. Enumerable.Range(0, 4).Select(_ => _single("test-topic", payloadChars: 100_000))];

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.CompletedFolds.Sum(f => f.FoldedIds.Count)).IsEqualTo(4);
    await Assert.That(coordinator.CompletedFolds.Sum(f => f.Composites.Length)).IsEqualTo(2)
      .Because("the batch splits once its payload crosses the byte cap, not only at the record count");
  }

  #endregion

  #region Composite building

  [Test]
  public async Task RunOnce_DefaultFactory_BuildsRawCarryCompositeFromSinglesAsync() {
    // The default factory raw-carries each single's stored payload, wire type name, and
    // ORIGINAL message id (identity preservation dedups a race between fold and an
    // individually-shipped floor row at the consumer's inbox).
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    var singles = _singles(2);
    var expectedIds = singles.ConvertAll(m => m.MessageId);
    var expectedType = singles[0].MessageType;
    var expectedDestination = singles[0].Destination;
    coordinator.Stats = [_stats("record-digest", count: 2, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = [.. singles];

    await worker.RunOnceAsync(CancellationToken.None);

    var composite = coordinator.CompletedFolds[0].Composites[0];
    await Assert.That(composite.MessageType).Contains("CoalescedEventsComposite");
    await Assert.That(composite.CoalesceGroup).IsNull()
      .Because("the composite itself ships immediately — it must never re-enter the coalesce pool");
    await Assert.That(composite.ScheduledFor).IsNull();
    await Assert.That(composite.IsEvent).IsFalse()
      .Because("event singles were already event-stored at their own mint — the composite is transport-only");
    await Assert.That(composite.Destination).IsEqualTo(expectedDestination);
    var payload = composite.Envelope.Payload;
    var innerIds = payload.GetProperty("InnerEventIds").EnumerateArray().Select(e => e.GetGuid()).ToList();
    await Assert.That(innerIds).IsEquivalentTo(expectedIds);
    var innerTypes = payload.GetProperty("InnerTypeNames").EnumerateArray().Select(e => e.GetString()).ToList();
    await Assert.That(innerTypes[0]).IsEqualTo(expectedType);
  }

  [Test]
  public async Task RunOnce_BindingFactory_BuildsTheBindingsCompositeAsync() {
    // The binding carries the composite factory (code, not reflection): the built-in audit
    // binding will supply AuditEventsComposite through exactly this seam.
    var (worker, coordinator, _) = _build(configureBinding: c => {
      c.SlideSeconds = 15;
      c.CompositeFactory = batch => new Whizbang.Core.Minting.AuditEventsComposite {
        StreamId = TrackedGuid.New(),
        Atomicity = batch.Atomicity,
        InnerPayloads = [.. batch.Singles.Select(s => s.Envelope.Payload)],
        InnerTypeNames = [.. batch.Singles.Select(s => s.MessageType)],
        InnerEventIds = [.. batch.Singles.Select(s => s.MessageId)]
      };
    });
    coordinator.Stats = [_stats("record-digest", count: 2, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = _singles(2);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.CompletedFolds[0].Composites[0].MessageType).Contains("AuditEventsComposite");
  }

  [Test]
  public async Task RunOnce_MixedDestinations_OneCompositePerDestinationAsync() {
    // A composite has ONE destination; a fetch spanning destinations must split.
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    var singles = new List<OutboxMessage> {
      _single("topic-a"), _single("topic-a"), _single("topic-b")
    };
    coordinator.Stats = [_stats("record-digest", count: 3, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = singles;

    await worker.RunOnceAsync(CancellationToken.None);

    var composites = coordinator.CompletedFolds.SelectMany(f => f.Composites).ToList();
    await Assert.That(composites.Count).IsEqualTo(2);
    await Assert.That(composites.Select(c => c.Destination).Order().ToList())
      .IsEquivalentTo(new List<string?> { "topic-a", "topic-b" });
  }

  #endregion

  #region Release: startup recovery + per-tick backstop

  [Test]
  public async Task StartupRecovery_ReleasesMaturedForEveryEnabledGroupOnceAsync() {
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);

    await worker.RunStartupRecoveryAsync(CancellationToken.None);

    await Assert.That(coordinator.ReleasedGroups).Contains("record-digest")
      .Because("rows that matured while no shipper ran must degrade to individual shipping immediately on recovery");
  }

  [Test]
  public async Task RunOnce_ReleaseBackstopRunsAfterTheFoldPassAsync() {
    // Backstop ordering is load-bearing: fold first (matured rows prefer folding — that is
    // the whole feature), release after (whatever the fold could not claim ships individually).
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    coordinator.Stats = [_stats("record-digest", count: 2, oldestAge: 200, newestAge: 130)];
    coordinator.PendingSingles["record-digest"] = _singles(2);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.CallOrder.IndexOf("fetch:record-digest"))
      .IsLessThan(coordinator.CallOrder.IndexOf("release:record-digest"));
  }

  #endregion

  #region No-binding gating

  [Test]
  public async Task ExecuteAsync_NoEnabledBindings_ParksWithoutTouchingTheCoordinatorAsync() {
    // Bindings finalize after AddWhizbang (EnableAudit may bind later in composition), so the
    // worker is registered unconditionally and gates at ExecuteAsync — the MaintenanceWorker
    // killswitch idiom. With nothing bound it parks; the coordinator is never resolved.
    var coordinator = new FakeCoalesceCoordinator();
    var tagOptions = new TagOptions();  // no bindings at all
    var resolver = new CoalesceGroupResolver(tagOptions, null, () => []);
    var worker = _buildWorker(coordinator, resolver, new FakeTimeProvider(_testNow));
    using var cts = new CancellationTokenSource();
    var statsSignal = coordinator.NextStatsCall();

    await worker.StartAsync(cts.Token);
    // Negative proof follows the MaintenanceWorker precedent: give an (incorrectly) unparked
    // worker a bounded chance to touch the coordinator, then assert it never did.
    await Task.WhenAny(statsSignal, Task.Delay(500, CancellationToken.None));

    await Assert.That(coordinator.StatsCalls).IsEqualTo(0);
    await Assert.That(coordinator.ReleasedGroups).IsEmpty();

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ExecuteAsync_NoResolverAtAll_ParksAsync() {
    var coordinator = new FakeCoalesceCoordinator();
    var worker = _buildWorker(coordinator, resolver: null, new FakeTimeProvider(_testNow));
    using var cts = new CancellationTokenSource();
    var statsSignal = coordinator.NextStatsCall();

    await worker.StartAsync(cts.Token);
    await Task.WhenAny(statsSignal, Task.Delay(500, CancellationToken.None));

    await Assert.That(coordinator.StatsCalls).IsEqualTo(0);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// A worker built without a clock uses the system clock: with nothing bound it parks on that clock and still ends
  /// cleanly when the host stops it. The park's log line is the signal that the body ran, since StartAsync returning
  /// proves only that it was scheduled.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_WithNoClockGiven_ParksOnTheSystemClockAndStopsCleanlyAsync(CancellationToken testToken) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(new FakeCoalesceCoordinator());
    var sp = services.BuildServiceProvider();
    var logger = new ParkedSignalLogger();
    var worker = new CoalesceShipWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      logger: logger,
      compositeFactory: new CompositeFactory());

    await worker.StartAsync(testToken);
    await logger.Parked.WaitAsync(testToken);
    await worker.StopAsync(testToken);

    await Assert.That(worker.ExecuteTask!.Status).IsEqualTo(TaskStatus.RanToCompletion)
      .Because("a stop is the normal way out of the park, on the system clock as on any other");
  }

  /// <summary>Completes when the worker logs that it parked for want of a binding (EventId 2).</summary>
  private sealed class ParkedSignalLogger : Microsoft.Extensions.Logging.ILogger<CoalesceShipWorker> {
    private const int PARKED_EVENT_ID = 2;
    private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Parked => _parked.Task;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
        TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (eventId.Id == PARKED_EVENT_ID) {
        _parked.TrySetResult();
      }
    }
  }

  #endregion

  #region Tick loop (FakeTimeProvider-driven)

  [Test]
  public async Task ExecuteAsync_RunsAFirstTickImmediatelyAfterRecoveryAsync() {
    // The loop runs its first tick right after startup recovery, before any delay — a restart
    // with an already-quiet backlog folds NOW instead of a tick later. The completion signal
    // is the fake coordinator's first stats call; no wall-clock advance is needed, which also
    // keeps this free of the FakeTimeProvider register-after-advance race.
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new FakeCoalesceCoordinator {
      Stats = []
    };
    var tagOptions = new TagOptions();
    tagOptions.Coalesce("record-digest", c => c.SlideSeconds = 15);
    var resolver = new CoalesceGroupResolver(tagOptions, time, () => []);
    var worker = _buildWorker(coordinator, resolver, time);
    using var cts = new CancellationTokenSource();

    var firstStats = coordinator.NextStatsCall();
    await worker.StartAsync(cts.Token);
    await firstStats.WaitAsync(TimeSpan.FromSeconds(5));

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(coordinator.StatsCalls).IsGreaterThanOrEqualTo(1);
    await Assert.That(coordinator.ReleasedGroups).Contains("record-digest")
      .Because("startup recovery released before the first tick ran");
  }


  #region Composite QueuedAt

  /// <summary>
  /// A minted composite is a message written to the outbox like any other, so a
  /// <c>[PopulateTimestamp(TimestampKind.QueuedAt)]</c> property on it carries the time the worker wrote it, from
  /// the worker's clock (#1557).
  /// </summary>
  [Test]
  public async Task RunOnce_CompositeWithQueuedAt_StampsTheTimeItIsWrittenToTheOutboxAsync() {
    var composite = await _foldAsync(c => {
      c.SlideSeconds = 15;
      c.CompositeFactory = _ => new QueuedAtStampedComposite { StreamId = TrackedGuid.New() };
    }, _singles(2));

    // A null property may be left out of the stored form, so absent and null read the same here.
    var queuedAt = composite.Envelope.Payload.EnumerateObject()
      .FirstOrDefault(p => string.Equals(p.Name, nameof(QueuedAtStampedComposite.QueuedAt), StringComparison.OrdinalIgnoreCase)).Value;
    await Assert.That(queuedAt.ValueKind).IsEqualTo(JsonValueKind.String)
      .Because("the composite's stored copy carries the time it was queued");
    await Assert.That(queuedAt.GetDateTimeOffset()).IsEqualTo(_testNow)
      .Because("the stamp is read from the worker's TimeProvider");
  }

  #endregion

  #region Composite priority

  private static List<OutboxMessage> _mixedSingles() =>
    [_single("test-topic", WorkPriority.BACKGROUND), _single("test-topic", WorkPriority.INTERACTIVE), _single("test-topic", WorkPriority.BACKGROUND)];

  private static async Task<OutboxMessage> _foldAsync(Action<CoalescePolicyOptions> configureBinding, List<OutboxMessage> singles) {
    var (worker, coordinator, _) = _build(configureBinding);
    coordinator.Stats = [_stats("record-digest", count: singles.Count, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = [.. singles];
    await worker.RunOnceAsync(CancellationToken.None);
    return coordinator.CompletedFolds[0].Composites[0];
  }

  /// <summary>
  /// A minted composite carries a number folded from its members, on the row and inside the envelope: by default
  /// the most urgent, the same rule the claim folds a stream with, so a bundle is never scheduled behind the
  /// member somebody is waiting on.
  /// </summary>
  [Test]
  public async Task RunOnce_DefaultFold_CompositeCarriesTheMostUrgentMemberAsync() {
    var composite = await _foldAsync(c => c.SlideSeconds = 15, _mixedSingles());

    await Assert.That(composite.Priority).IsEqualTo(WorkPriority.INTERACTIVE)
      .Because("the row's number is what the drain and the store read");
    await Assert.That(composite.Envelope.Priority).IsEqualTo(WorkPriority.INTERACTIVE)
      .Because("the envelope's number is what crosses the wire and what the consumer's fan-out gives every child");
  }

  [Test]
  public async Task RunOnce_LeastUrgentFold_CompositeCarriesTheLeastUrgentMemberAsync() {
    var composite = await _foldAsync(c => c.PriorityFold = CompositePriorityFold.LeastUrgent, _mixedSingles());

    await Assert.That(composite.Priority).IsEqualTo(WorkPriority.BACKGROUND)
      .Because("a binding may decide the bundle waits for its slowest member; an audit digest is one");
    await Assert.That(composite.Envelope.Priority).IsEqualTo(WorkPriority.BACKGROUND);
  }

  [Test]
  public async Task RunOnce_ManualFold_CompositeCarriesTheBindingsNumberAsync() {
    var composite = await _foldAsync(c => {
      c.PriorityFold = CompositePriorityFold.Manual;
      c.PriorityFor = batch => batch.Singles.Count * 10;
    }, _mixedSingles());

    await Assert.That(composite.Priority).IsEqualTo(30)
      .Because("Manual hands the whole decision to the binding's callback, with the batch in hand");
    await Assert.That(composite.Envelope.Priority).IsEqualTo(30);
  }

  [Test]
  public async Task RunOnce_NoMemberDeclared_CompositeStaysUndeclaredAsync() {
    var composite = await _foldAsync(c => c.SlideSeconds = 15, _singles(2));

    await Assert.That(composite.Priority).IsEqualTo(WorkPriority.UNDECLARED)
      .Because("the members were produced before the number existed; the consumer's rules classify the bundle, the worker does not invent a band");
  }

  #endregion

  #endregion

  #region Helpers

  private static (CoalesceShipWorker Worker, FakeCoalesceCoordinator Coordinator, FakeTimeProvider Time) _build(
      Action<CoalescePolicyOptions> configureBinding) {
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new FakeCoalesceCoordinator();
    var tagOptions = new TagOptions();
    tagOptions.Coalesce("record-digest", configureBinding);
    var resolver = new CoalesceGroupResolver(tagOptions, time,
      () => [CoalesceTestTags.TagRegistration(typeof(TestFoldedEvent), "record-digest")]);
    var worker = _buildWorker(coordinator, resolver, time);
    return (worker, coordinator, time);
  }

  private static CoalesceShipWorker _buildWorker(
      IWorkCoordinator coordinator,
      CoalesceGroupResolver? resolver,
      FakeTimeProvider time,
      Whizbang.Core.RunControl.WhizbangRunPermit? permit = null,
      ILogger<CoalesceShipWorker>? logger = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton(new WorkCoordinatorOptions());
    var sp = services.BuildServiceProvider();

    return new CoalesceShipWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      logger: logger ?? NullLogger<CoalesceShipWorker>.Instance,
      compositeFactory: new CompositeFactory(),
      coalesceResolver: resolver,
      timeProvider: time,
      runPermit: permit);
  }

  private static CoalesceGroupStats _stats(string group, long count, int oldestAge, int newestAge) => new() {
    Group = group,
    PendingCount = count,
    OldestCreatedAt = _testNow.AddSeconds(-oldestAge),
    NewestCreatedAt = _testNow.AddSeconds(-newestAge)
  };

  // === Scope carry ===
  //
  // Same defect class as the re-delivery pump: the composite's wire hop was built without a scope,
  // so a folded bundle arrived unscoped and the consumer's fan-out gave every child a null scope.
  // The children are then PERSISTED that way, which no later read can repair.

  [Test]
  public async Task RunOnce_CarriesTheSinglesScopeOntoTheCompositeHopAsync() {
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    var singles = new List<OutboxMessage> { _scopedSingle("test-topic", "tenant-a"), _scopedSingle("test-topic", "tenant-a") };
    coordinator.Stats = [_stats("record-digest", count: 2, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = [.. singles];

    await worker.RunOnceAsync(CancellationToken.None);

    var composite = coordinator.CompletedFolds[0].Composites[0];
    var hop = composite.Metadata.Hops[0];
    await Assert.That(hop.Scope).IsNotNull()
      .Because("the folded singles carried a scope; dropping it here persists every fanned-out "
             + "child unscoped, and a perspective requiring a security context parks them all");
    await Assert.That(hop.Scope!.ApplyTo(null).Scope.TenantId).IsEqualTo("tenant-a");
  }

  [Test]
  public async Task RunOnce_NeverFoldsDifferentScopesIntoOneCompositeAsync() {
    // One composite carries ONE hop scope. Folding two tenants together could only stamp one of
    // them, shipping one tenant's event under the other's authority.
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    var singles = new List<OutboxMessage> { _scopedSingle("test-topic", "tenant-a"), _scopedSingle("test-topic", "tenant-b") };
    coordinator.Stats = [_stats("record-digest", count: 2, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = [.. singles];

    await worker.RunOnceAsync(CancellationToken.None);

    var composites = coordinator.CompletedFolds.SelectMany(f => f.Composites).ToList();
    await Assert.That(composites.Count).IsEqualTo(2)
      .Because("two scopes cannot share one bundle without mis-attributing one of them");
    var tenants = composites
      .Select(c => c.Metadata.Hops[0].Scope?.ApplyTo(null).Scope.TenantId ?? "<unscoped>")
      .OrderBy(t => t, StringComparer.Ordinal).ToList();
    await Assert.That(tenants).IsEquivalentTo(["tenant-a", "tenant-b"]);
  }

  [Test]
  public async Task RunOnce_LeavesTheCompositeUnscopedWhenSinglesHadNoScopeAsync() {
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    coordinator.Stats = [_stats("record-digest", count: 2, oldestAge: 40, newestAge: 20)];
    coordinator.PendingSingles["record-digest"] = [.. _singles(2)];

    await worker.RunOnceAsync(CancellationToken.None);

    var composite = coordinator.CompletedFolds[0].Composites[0];
    await Assert.That(composite.Metadata.Hops[0].Scope).IsNull()
      .Because("unscoped singles must fold into an unscoped composite — inventing an authority "
             + "here would be worse than the failure it hides");
  }

  private static OutboxMessage _scopedSingle(string destination, string tenantId) {
    var single = _single(destination);
    var hop = new MessageHop {
      Type = HopType.Current,
      Timestamp = _testNow,
      ServiceInstance = ServiceInstanceInfo.Unknown,
      Scope = ScopeDelta.FromPerspectiveScope(new PerspectiveScope { TenantId = tenantId, UserId = "user-1" }),
    };
    return single with {
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = single.Envelope.MessageId,
        Payload = single.Envelope.Payload,
        Hops = [hop],
        DispatchContext = single.Envelope.DispatchContext,
      },
      Metadata = new EnvelopeMetadata { MessageId = single.Envelope.MessageId, Hops = [hop] },
    };
  }

  private static List<OutboxMessage> _singles(int count) =>
    [.. Enumerable.Range(0, count).Select(_ => _single("test-topic"))];

  private static OutboxMessage _single(string destination, int priority = 0, int payloadChars = 0) {
    var envelope = new MessageEnvelope<JsonElement> {
      Priority = priority,
      MessageId = MessageId.New(),
      Payload = JsonSerializer.SerializeToElement(new { record = payloadChars == 0 ? "data" : new string('x', payloadChars) }),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox }
    };
    return new OutboxMessage {
      MessageId = envelope.MessageId.Value,
      Destination = destination,
      Envelope = envelope,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
      EnvelopeType = "TestEnvelopeType",
      StreamId = Guid.NewGuid(),
      IsEvent = false,
      MessageType = "TestNamespace.TestFoldedEvent, TestAssembly",
      CoalesceGroup = "record-digest",
      ScheduledFor = _testNow.AddSeconds(60),
      Priority = priority,
    };
  }

  internal sealed record TestFoldedEvent : IEvent;

  internal sealed class FakeCoalesceCoordinator : IWorkCoordinator {
    public IReadOnlyList<CoalesceGroupStats> Stats { get; set; } = [];
    public Dictionary<string, List<OutboxMessage>> PendingSingles { get; } = [];
    public List<string> FetchedGroups { get; } = [];
    public List<string> ReleasedGroups { get; } = [];
    public List<(IReadOnlyList<Guid> FoldedIds, OutboxMessage[] Composites)> CompletedFolds { get; } = [];
    public List<string> CallOrder { get; } = [];
    public int StatsCalls { get; private set; }

    private TaskCompletionSource _statsSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task NextStatsCall() {
      _statsSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
      return _statsSignal.Task;
    }

    public Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(CancellationToken cancellationToken = default) {
      StatsCalls++;
      CallOrder.Add("stats");
      _statsSignal.TrySetResult();
      return Task.FromResult(Stats);
    }

    public string? FoldThrowsForGroup { get; set; }
    public Task<IReadOnlyList<OutboxMessage>> FetchPendingCoalesceAsync(string group, int limit, CancellationToken cancellationToken = default) {
      if (group == FoldThrowsForGroup) {
        return Task.FromException<IReadOnlyList<OutboxMessage>>(new InvalidOperationException("simulated fold failure"));
      }
      FetchedGroups.Add(group);
      CallOrder.Add($"fetch:{group}");
      if (!PendingSingles.TryGetValue(group, out var pending) || pending.Count == 0) {
        return Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
      }
      var take = pending.Take(limit).ToList();
      pending.RemoveRange(0, take.Count);
      return Task.FromResult<IReadOnlyList<OutboxMessage>>(take);
    }

    public Task CompleteCoalesceFoldAsync(IReadOnlyList<Guid> foldedIds, OutboxMessage[] compositeMessages, int partitionCount, CancellationToken cancellationToken = default) {
      CompletedFolds.Add((foldedIds, compositeMessages));
      CallOrder.Add("complete");
      return Task.CompletedTask;
    }

    public Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default) {
      ReleasedGroups.Add(group);
      CallOrder.Add($"release:{group}");
      return Task.FromResult(0);
    }

    // Required abstract members of IWorkCoordinator
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default)
      => Task.FromResult(new WorkCoordinatorStatistics());

    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default)
      => Task.CompletedTask;

    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default)
      => Task.CompletedTask;

    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default)
      => Task.CompletedTask;

    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
      => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  #endregion

  #region Loop resilience

  // The shipper is the only thing that folds coalesce rows and the only thing that releases them
  // when folding is not possible. If a transient coordinator failure ends the loop nothing
  // notices — the worker is still "running", the backlog just stops draining, and the rows sit
  // there until someone restarts the process. So each step has to survive its own failure and
  // come back on the next tick.

  private sealed class FlakyCoalesceCoordinator(int statsFailures, int releaseFailures) : IWorkCoordinator {
    private int _statsLeft = statsFailures;
    private int _releaseLeft = releaseFailures;

    public int StatsAttempts { get; private set; }
    public int ReleaseAttempts { get; private set; }
    public TaskCompletionSource StatsSucceeded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseSucceeded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(
        CancellationToken cancellationToken = default) {
      StatsAttempts++;
      if (_statsLeft-- > 0) {
        return Task.FromException<IReadOnlyList<CoalesceGroupStats>>(
          new InvalidOperationException("transient coordinator outage"));
      }
      StatsSucceeded.TrySetResult();
      return Task.FromResult<IReadOnlyList<CoalesceGroupStats>>([]);
    }

    public Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default) {
      ReleaseAttempts++;
      if (_releaseLeft-- > 0) {
        return Task.FromException<int>(new InvalidOperationException("release failed"));
      }
      ReleaseSucceeded.TrySetResult();
      return Task.FromResult(0);
    }

    // The rest of IWorkCoordinator is default-implemented; only the abstract members need bodies.
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default)
      => Task.FromResult(new WorkCoordinatorStatistics());
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(
        Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
      => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
  }

  private static CoalesceGroupResolver _oneGroupResolver(FakeTimeProvider time, string group = "record-digest") {
    var tagOptions = new TagOptions();
    tagOptions.Coalesce(group, c => c.SlideSeconds = 15);
    return new CoalesceGroupResolver(tagOptions, time, () => []);
  }

  /// <summary>
  /// A failing startup recovery is logged and the loop still starts ticking.
  /// </summary>
  /// <remarks>
  /// Recovery runs against a coordinator that has just come up alongside this process, so it is
  /// the single most likely step to hit a cold connection. Letting that end ExecuteAsync would
  /// mean a database blip during rollout silently disables coalesce shipping for the life of
  /// the pod.
  /// </remarks>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_StartupRecoveryFails_TheLoopStillRunsAsync(CancellationToken testToken) {
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new FlakyCoalesceCoordinator(statsFailures: 0, releaseFailures: 1);
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time);
    using var cts = new CancellationTokenSource();

    await worker.StartAsync(cts.Token);
    await coordinator.StatsSucceeded.Task.WaitAsync(TimeSpan.FromSeconds(10), testToken);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(coordinator.ReleaseAttempts).IsGreaterThanOrEqualTo(1)
      .Because("recovery ran and failed");
    await Assert.That(coordinator.StatsAttempts).IsGreaterThanOrEqualTo(1)
      .Because("a failed recovery must not stop the first tick — otherwise a cold-start blip "
             + "disables shipping until the process restarts");
  }

  /// <summary>
  /// A failing tick is logged and the loop keeps ticking.
  /// </summary>
  /// <remarks>
  /// There is no other path that drains these rows, so an ended loop is an unbounded backlog
  /// reported as a healthy worker.
  /// </remarks>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_ATickFails_TheLoopKeepsTickingAsync(CancellationToken testToken) {
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new FlakyCoalesceCoordinator(statsFailures: 2, releaseFailures: 0);
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time);
    using var cts = new CancellationTokenSource();

    await worker.StartAsync(cts.Token);
    // Ticks pace on a timer the FakeTimeProvider owns; advance until a stats call succeeds.
    while (!coordinator.StatsSucceeded.Task.IsCompleted && !cts.IsCancellationRequested) {
      time.Advance(TimeSpan.FromSeconds(30));
      await Task.Delay(20, testToken);
    }
    await coordinator.StatsSucceeded.Task.WaitAsync(TimeSpan.FromSeconds(10), testToken);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(coordinator.StatsAttempts).IsGreaterThanOrEqualTo(3)
      .Because("two ticks failed and a third ran — one failure must not end the loop");
  }

  /// <summary>
  /// Cancellation during the loop ends it cleanly rather than faulting.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_CanceledMidLoop_StopsWithoutFaultingAsync(CancellationToken testToken) {
    // Shutdown cancels the stopping token while the worker may be inside a coordinator call.
    // A fault here surfaces as a failed host shutdown, which reads as a crash.
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new FlakyCoalesceCoordinator(statsFailures: 0, releaseFailures: 0);
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time);
    using var cts = new CancellationTokenSource();

    await worker.StartAsync(cts.Token);
    await coordinator.StatsSucceeded.Task.WaitAsync(TimeSpan.FromSeconds(10), testToken);
    var executeTask = worker.ExecuteTask;

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(executeTask!.IsCompleted).IsTrue();
    await Assert.That(executeTask.IsFaulted).IsFalse()
      .Because("a faulted ExecuteAsync turns an ordinary shutdown into a reported crash");
  }

  #endregion

  [Test]
  public async Task RunOnce_FullGroup_FoldsImmediately_NoDeadlineWaitAsync() {
    // #668 H1: under sustained arrivals the slide never goes quiet, so the ONLY trigger
    // was the MaxDelay deadline — steady-state pending grew to arrival_rate x MaxDelay
    // (observed: 15.5k rows behind a bulk ingest). A group holding a full chunk is due
    // NOW: the fold has nothing to gain by waiting and a window of backlog to lose.
    var (worker, coordinator, _) = _build(configureBinding: c => {
      c.SlideSeconds = 15;
      c.MaxDelaySeconds = 120;
      c.MaxBatchCount = 5;
    });
    coordinator.Stats = [_stats("record-digest", count: 5, oldestAge: 3, newestAge: 1)];
    coordinator.PendingSingles["record-digest"] = _singles(5);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.CompletedFolds.Count).IsEqualTo(1)
      .Because("a full chunk folds immediately — the deadline is a floor for SMALL groups, "
             + "not a governor that lets a storm accumulate two minutes of backlog");
  }

  [Test]
  public async Task RunOnce_OneGroupFoldThrows_OtherGroupsAndReleaseStillRunAsync() {
    // #668 H2: the fold loop had no per-group isolation — one group's deterministic
    // failure (a missing composite JsonTypeInfo, say) aborted the whole tick, skipping
    // every other group's fold AND the release backstop, wedging ALL coalesce-pending
    // rows forever (claims exclude them by design; the worker is their only exit).
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new FakeCoalesceCoordinator();
    var tagOptions = new TagOptions();
    tagOptions.Coalesce("record-digest", c => { c.SlideSeconds = 15; c.MaxDelaySeconds = 120; });
    tagOptions.Coalesce("poison-group", c => { c.SlideSeconds = 15; c.MaxDelaySeconds = 120; });
    var resolver = new CoalesceGroupResolver(tagOptions, time,
      () => [
        CoalesceTestTags.TagRegistration(typeof(TestFoldedEvent), "record-digest"),
        CoalesceTestTags.TagRegistration(typeof(TestFoldedEvent), "poison-group"),
      ]);
    var worker = _buildWorker(coordinator, resolver, time);
    coordinator.Stats = [
      _stats("poison-group", count: 3, oldestAge: 130, newestAge: 125),
      _stats("record-digest", count: 3, oldestAge: 130, newestAge: 125),
    ];
    coordinator.FoldThrowsForGroup = "poison-group";
    coordinator.PendingSingles["poison-group"] = _singles(3);
    coordinator.PendingSingles["record-digest"] = _singles(3);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.CompletedFolds.Count).IsEqualTo(1)
      .Because("the healthy group folds despite the poison one — per-group isolation");
    await Assert.That(coordinator.ReleasedGroups.Count).IsEqualTo(2)
      .Because("the release backstop runs for every group regardless — it is the LAST exit "
             + "for rows claims cannot see, and a fold failure must never close it");
  }


  [Test]
  public async Task RunOnce_Fold_RecordsEachSinglesOwnStreamOnTheCompositeAsync() {
    // #596 producer half: the composite must CARRY the folded singles' stream identities so
    // the receiver's expansion can restore them — without this, hundreds of source streams
    // collapse onto the composite's one stream and serialize behind a single drain lane.
    var (worker, coordinator, _) = _build(configureBinding: c => c.SlideSeconds = 15);
    coordinator.Stats = [_stats("record-digest", count: 2, oldestAge: 40, newestAge: 20)];
    var singles = _singles(2);
    // Capture BEFORE the run: the fake's fetch drains the shared list, and iterating it
    // afterwards silently asserts nothing.
    var expectedStreams = singles.ConvertAll(m => m.StreamId);
    coordinator.PendingSingles["record-digest"] = singles;

    await worker.RunOnceAsync(CancellationToken.None);

    var composite = coordinator.CompletedFolds.Single().Composites.Single();
    var envelopeJson = composite.Envelope.Payload.GetRawText();
    await Assert.That(expectedStreams.Count).IsEqualTo(2);
    foreach (var expected in expectedStreams) {
      await Assert.That(envelopeJson).Contains(expected.ToString()!)
        .Because("each folded single's stream id rides the wire — the composite is transport "
               + "packaging, not a stream-identity rewrite");
    }
  }

  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_TransientDbTickAndRecoveryFailures_LogWarningNotErrorAsync(CancellationToken testToken) {
    var time = new SignalingTimeProvider(_testNow);
    var logger = new CapturingCoalesceLogger();
    var coordinator = new TransientThenHealthyCoalesceCoordinator(
      recoveryFailure: new FakeTransientDbException("query_wait_timeout", "08P01", isTransient: true),
      tickFailure: new FakeTransientDbException("query_wait_timeout", "08P01", isTransient: true));
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time, logger: logger);
    using var cts = new CancellationTokenSource();

    await worker.StartAsync(cts.Token);
    await time.WaitForTimerAsync(testToken);
    time.Advance(TimeSpan.FromSeconds(30));
    await coordinator.StatsSucceeded.Task.WaitAsync(TimeSpan.FromSeconds(10), testToken);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var errors = logger.Entries.Where(e => e.Level == LogLevel.Error).ToList();
    var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
    await Assert.That(errors).IsEmpty()
      .Because("transient database/pool saturation (08P01) that recovers on the next tick is a Warning, not an unhandled application Error");
    await Assert.That(warnings.Count).IsGreaterThanOrEqualTo(2)
      .Because("both the transient recovery failure and the transient tick failure are logged at Warning with their SQLSTATE/reason");
    await Assert.That(warnings.All(w => w.Message.Contains("08P01", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_NonTransientTickFailure_StillLogsErrorAsync(CancellationToken testToken) {
    var time = new SignalingTimeProvider(_testNow);
    var logger = new CapturingCoalesceLogger();
    var coordinator = new TransientThenHealthyCoalesceCoordinator(
      recoveryFailure: null,
      tickFailure: new InvalidOperationException("bug in coordinator"));
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time, logger: logger);
    using var cts = new CancellationTokenSource();

    await worker.StartAsync(cts.Token);
    await time.WaitForTimerAsync(testToken);
    time.Advance(TimeSpan.FromSeconds(30));
    await coordinator.StatsSucceeded.Task.WaitAsync(TimeSpan.FromSeconds(10), testToken);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Error)).IsTrue()
      .Because("a non-transient defect must still log at Error");
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Standard constructors are present; test exception is thrown in-process and never serialized.")]
  private sealed class FakeTransientDbException : DbException {
    public FakeTransientDbException() { }
    public FakeTransientDbException(string message) : base(message) { }
    public FakeTransientDbException(string message, Exception innerException) : base(message, innerException) { }
    public FakeTransientDbException(string message, string sqlState, bool isTransient) : base(message) {
      SqlState = sqlState;
      IsTransient = isTransient;
    }

    public override string? SqlState { get; }
    public override bool IsTransient { get; }
  }

  private sealed class CapturingCoalesceLogger : ILogger<CoalesceShipWorker> {
    private readonly Lock _lock = new();
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_lock) {
        Entries.Add((logLevel, formatter(state, exception)));
      }
    }
  }

  private sealed class SignalingTimeProvider(DateTimeOffset startDateTime) : FakeTimeProvider(startDateTime) {
    private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _timerCreated.TrySetResult();
      return timer;
    }
    public Task WaitForTimerAsync(CancellationToken ct) => _timerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
  }

  private sealed class TransientThenHealthyCoalesceCoordinator(Exception? recoveryFailure, Exception? tickFailure) : IWorkCoordinator {
    private int _recoveryAttempts;
    private int _statsAttempts;
    public TaskCompletionSource StatsSucceeded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(CancellationToken cancellationToken = default) {
      if (Interlocked.Increment(ref _statsAttempts) == 1 && tickFailure is not null) {
        return Task.FromException<IReadOnlyList<CoalesceGroupStats>>(tickFailure);
      }
      StatsSucceeded.TrySetResult();
      return Task.FromResult<IReadOnlyList<CoalesceGroupStats>>([]);
    }

    public Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default) {
      if (Interlocked.Increment(ref _recoveryAttempts) == 1 && recoveryFailure is not null) {
        return Task.FromException<int>(recoveryFailure);
      }
      return Task.FromResult(0);
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
  }

}

/// <summary>A composite that records when it was written to the outbox (#1557).</summary>
public sealed class QueuedAtStampedComposite : CompositeEventBase {
  [Whizbang.Core.Attributes.PopulateTimestamp(Whizbang.Core.Attributes.TimestampKind.QueuedAt)]
  public DateTimeOffset? QueuedAt { get; set; }
}
