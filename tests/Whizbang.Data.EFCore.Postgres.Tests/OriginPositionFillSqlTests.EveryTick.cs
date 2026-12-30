// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Configuration;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3217: the position walk asks on every maintenance tick, outside the housekeeping idle gate. The fill ran only in a
/// maintenance pass, which the gate defers while the service is busy; on a consumer that is never idle a pass is forced
/// about once an hour, so the walk topped out near ten batches of 500, 5,000 events an hour, and a history of millions of
/// unpositioned events needed about a month. The walk's asks now run on each tick (the maintenance worker runs every tick
/// step ahead of the gate, MaintenanceWorkerTickStepTests), bounded per tick, and bounded by the asks still waiting for
/// their answer to be filled; applying the answers (the fill, and the rewinds it flags) stays on the gated integrity drain.
/// </summary>
public partial class OriginPositionFillSqlTests {
  /// <summary>
  /// Under defaults, with more held history than a tick asks about, one tick sends WalkBatchesPerTick requests of at most
  /// BatchSize events each, and fills nothing: the positions wait for the answers, which the gated drain applies.
  /// </summary>
  [Test]
  public async Task Tick_UnderDefaults_AsksTheWalksTickBudget_InRequestsOfAtMostTheBatchSize_AndFillsNothingAsync() {
    var defaults = new OriginPositionFillOptions();
    var tickBudget = defaults.WalkBatchesPerTick * defaults.BatchSize;
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var unpositioned = await _heldRowsAsync(conn, origin, tickBudget + defaults.BatchSize);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);
    IMaintenanceTickStep step = new OriginPositionFillStep(NullLogger.Instance);

    await step.RunTickAsync(_tick(services));

    var requests = transport.Published.ConvertAll(p => _request(p));
    await Assert.That(requests.Count).IsEqualTo(defaults.WalkBatchesPerTick)
      .Because("the walk asks its tick budget on a tick the idle gate would defer");
    await Assert.That(requests.TrueForAll(r => r.EventIds.Count <= defaults.BatchSize)).IsTrue()
      .Because("each request still names at most BatchSize events");
    var walked = requests.SelectMany(r => r.EventIds).ToHashSet();
    await Assert.That(walked.Count).IsEqualTo(tickBudget);
    await Assert.That(walked.IsSubsetOf(unpositioned)).IsTrue();
    await Assert.That(await _filledAsync(conn, origin)).IsEqualTo(0L)
      .Because("a tick only asks; the answers are filled, and their rewinds flagged, on the gated integrity drain");
    await Assert.That(step.Name).IsEqualTo("origin-position-walk");
  }

  /// <summary>
  /// A busy consumer: the gate defers every pass, and the answers wait for the gated drain. Each tick asks up to its
  /// budget until the requests waiting for their answer to be filled reach MaxOutstandingWalkAsks; then a tick asks
  /// nothing, and fills nothing. The drain applying one answer fills its events and frees its place, so the next tick asks
  /// one more; a request whose answer never came stops counting after OutstandingWalkAskExpiry.
  /// </summary>
  [Test]
  public async Task Ticks_WhileTheGateDefers_AskEveryTick_UpToTheOutstandingBound_AndAgainAsTheDrainFillsAnswersAsync() {
    var options = new StreamIntegrityOptions {
      OriginPositionFill = { BatchSize = 50, MaxRowsReadPerBatch = 50, WalkBatchesPerTick = 3, MaxOutstandingWalkAsks = 7 },
    };
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _heldRowsAsync(conn, origin, 1_000);
    var transport = new IntegrityWireTransport();
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    await using var services = _servicesWithAskWindow(options, transport, origin, clock);
    IMaintenanceTickStep step = new OriginPositionFillStep(NullLogger.Instance);
    var perTick = new List<int>();

    for (var tick = 0; tick < 4; tick++) {
      var before = transport.Published.Count;
      await step.RunTickAsync(_tick(services, clock));
      perTick.Add(transport.Published.Count - before);
      clock.Advance(TimeSpan.FromMinutes(10));
    }

    await Assert.That(string.Join(",", perTick)).IsEqualTo("3,3,1,0")
      .Because("each tick asks its budget of three, until seven requests wait for their answers; then it asks none");
    await Assert.That(await _filledAsync(conn, origin)).IsEqualTo(0L).Because("nothing is filled before the drain applies an answer");

    var first = _request(transport.Published[0]);
    await new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<OriginPositionsAnswerReceptor>.Instance).HandleAsync(new OriginPositionsAnswer {
        OriginServiceId = origin,
        OriginServiceName = "origin-svc",
        RequestId = first.RequestId,
        Positions = [.. first.EventIds.Select((id, i) => new OriginPosition(id, 100_000 + i))],
      });
    await Assert.That(await _filledAsync(conn, origin)).IsEqualTo((long)first.EventIds.Count)
      .Because("the drain, not the tick, fills an answer's events");

    var afterDrain = transport.Published.Count;
    await step.RunTickAsync(_tick(services, clock));
    await Assert.That(transport.Published.Count - afterDrain).IsEqualTo(1)
      .Because("the filled answer freed one place under the bound, so the next tick asks one request");

    clock.Advance(options.OriginPositionFill.OutstandingWalkAskExpiry);
    var afterExpiry = transport.Published.Count;
    await step.RunTickAsync(_tick(services, clock));
    await Assert.That(transport.Published.Count - afterExpiry).IsEqualTo(3)
      .Because("requests whose answers never came stop holding the bound after the expiry");
    await Assert.That(transport.Published.ConvertAll(p => _request(p)).TrueForAll(r => r.EventIds.Count <= 50)).IsTrue();
  }

  /// <summary>
  /// The gated pass's walk asks count toward the bound too, so a catching-up pass that sent many requests holds the ticks
  /// until their answers are filled.
  /// </summary>
  [Test]
  public async Task APassesWalkAsks_CountTowardTheBound_SoTheNextTickWaitsForTheirAnswersAsync() {
    var options = new StreamIntegrityOptions {
      OriginPositionFill = { BatchSize = 50, MaxRowsReadPerBatch = 50, MaxBatchesPerCycle = 4, WalkBatchesPerTick = 3, MaxOutstandingWalkAsks = 4 },
    };
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _heldRowsAsync(conn, origin, 1_000);
    var transport = new IntegrityWireTransport();
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    await using var services = _servicesWithAskWindow(options, transport, origin, clock);
    var step = new OriginPositionFillStep(NullLogger.Instance);

    var pass = await step.FillAsync(services, CancellationToken.None);
    var afterPass = transport.Published.Count;
    var tick = await step.WalkAsync(services, CancellationToken.None);

    await Assert.That(pass.Batches).IsEqualTo(4).Because("no re-ask is due, so the pass's four batches are the walk's");
    await Assert.That(transport.Published.Count).IsEqualTo(afterPass).Because("the pass's four requests fill the bound of four");
    await Assert.That(tick.Batches).IsEqualTo(0);
    await Assert.That(tick.Outstanding).IsEqualTo(4);
    await Assert.That(tick.Status).StartsWith("held");
  }

  /// <summary>
  /// #3217: the cycle's line says what the walk asked apart from the re-asks, so an operator can tell whether the walk is
  /// getting asks; the requested counter carries the same split in its <c>source</c> tag.
  /// </summary>
  [Test]
  public async Task Pass_LogsTheWalksAsksApartFromTheReasks_AndTagsTheRequestedCounterBySourceAsync() {
    var defaults = new OriginPositionFillOptions();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _identityStreamOfAsync(conn, origin, defaults.BatchSize);
    _ = await _heldRowsAsync(conn, origin, defaults.BatchSize * 2);
    var transport = new IntegrityWireTransport();
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var bySource = new Dictionary<string, long>(StringComparer.Ordinal);
    using var listener = _listenBySource(meters, bySource);
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(
      new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics);
    var logger = new ListLogger();

    var cycle = await new OriginPositionFillStep(logger).FillAsync(services, CancellationToken.None);

    var lines = string.Join("\n", logger.Entries.Select(e => e.Message));
    await Assert.That(cycle.Requested).IsEqualTo((long)defaults.BatchSize * 3)
      .Because($"the walk asked about both batches of held rows and the re-asks about the placed children; logged:\n{lines}");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
        && e.Message.Contains($"the walk asked about {defaults.BatchSize * 2} received event(s) in ", StringComparison.Ordinal)
        && e.Message.Contains($"the re-asks about {defaults.BatchSize} in ", StringComparison.Ordinal)))
      .IsEqualTo(1).Because($"the line counted the walk and the re-asks together, so a walk that asked nothing could not be told apart; logged:\n{lines}");
    listener.RecordObservableInstruments();
    await Assert.That(bySource.GetValueOrDefault("walk")).IsEqualTo((long)defaults.BatchSize * 2);
    await Assert.That(bySource.GetValueOrDefault("reask")).IsEqualTo((long)defaults.BatchSize);
  }

  /// <summary>A tick logs what the walk asked, and says so when the bound holds it.</summary>
  [Test]
  public async Task Tick_LogsWhatTheWalkAsked_AndWhenTheBoundHoldsItAsync() {
    var options = new StreamIntegrityOptions {
      OriginPositionFill = { BatchSize = 50, MaxRowsReadPerBatch = 50, WalkBatchesPerTick = 2, MaxOutstandingWalkAsks = 2 },
    };
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _heldRowsAsync(conn, origin, 500);
    var transport = new IntegrityWireTransport();
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    await using var services = _servicesWithAskWindow(options, transport, origin, clock);
    var logger = new ListLogger();
    var step = new OriginPositionFillStep(logger);

    var asked = await step.WalkAsync(services, CancellationToken.None);
    var held = await step.WalkAsync(services, CancellationToken.None);

    await Assert.That(asked).IsEqualTo(new OriginPositionWalkTick(2, 100, 2, "budget"));
    await Assert.That(held).IsEqualTo(new OriginPositionWalkTick(0, 0, 2, "held"));
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
        && e.Message.Contains("walk asked about 100 received event(s) in 2 batch(es)", StringComparison.Ordinal)
        && e.Message.Contains("2 walk request(s) wait for their answers to be filled, of at most 2", StringComparison.Ordinal)))
      .IsEqualTo(1);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
        && e.Message.Contains("asked nothing this tick: 2 walk request(s) wait for their answers to be filled", StringComparison.Ordinal)
        && e.Message.Contains("MaxOutstandingWalkAsks", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("a walk the bound holds says so, apart from one with nothing to ask");
  }

  [Test]
  public async Task Tick_AsksNothing_WhenTheFillIsOff_TheTickBudgetIsZero_TheWireIsMissing_OrNothingIsHeldAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var transport = new IntegrityWireTransport();
    var step = new OriginPositionFillStep(NullLogger.Instance);
    await using var off = _services(new StreamIntegrityOptions { OriginPositionFill = { Enabled = false } }, transport, _tracker(origin), null);
    await using var zero = _services(new StreamIntegrityOptions { OriginPositionFill = { WalkBatchesPerTick = 0 } }, transport, _tracker(origin), null);
    await using var noWire = _services(new StreamIntegrityOptions(), null, null, null);
    await using var nothingHeld = _services(new StreamIntegrityOptions(), transport, _tracker(origin), null);

    await Assert.That((await step.WalkAsync(off, CancellationToken.None)).Status).IsEqualTo("skipped (Whizbang:StreamIntegrity:OriginPositionFill:Enabled=false)");
    await Assert.That((await step.WalkAsync(zero, CancellationToken.None)).Status).IsEqualTo("skipped (Whizbang:StreamIntegrity:OriginPositionFill:WalkBatchesPerTick=0)");
    await Assert.That((await step.WalkAsync(noWire, CancellationToken.None)).Status).StartsWith("skipped (no integrity wire");
    await Assert.That(await step.WalkAsync(nothingHeld, CancellationToken.None)).IsEqualTo(new OriginPositionWalkTick(0, 0, 0, "caught-up"));
    await using var bare = new ServiceCollection().AddSingleton(_connection()).BuildServiceProvider();
    await Assert.That((await step.WalkAsync(bare, CancellationToken.None)).Status).StartsWith("skipped (no integrity wire")
      .Because("a host that registered no options runs the tick with the defaults, and without the wire asks nothing");
    await Assert.That(transport.Published).IsEmpty();
    await Assert.That(() => step.WalkAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => ((IMaintenanceTickStep)step).RunTickAsync(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// A tick on a host that registered its work coordinator and no clock: the origin tracker is hydrated from the store
  /// first, as in a pass, and the tick runs on the system clock.
  /// </summary>
  [Test]
  public async Task Tick_OnAHostWithItsCoordinatorAndNoClock_HydratesTheTracker_AndRunsOnTheSystemClockAsync() {
    var transport = new IntegrityWireTransport();
    var coordinator = new HydratingCoordinator();
    var collection = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Microsoft.Extensions.Options.Options.Create(new StreamIntegrityOptions()))
      .AddSingleton<IWorkCoordinator>(coordinator)
      .AddSingleton<Whizbang.Core.Transports.ITransport>(transport)
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()))
      .AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(new IntegrityWireInstance("consumer-svc"))
      .AddSingleton(new IntegrityGapTracker());
    var consumer = new TransportConsumerOptions();
    consumer.Destinations.Add(new Whizbang.Core.Transports.TransportDestination("consumer.inbox"));
    collection.AddSingleton(consumer);
    await using var services = collection.BuildServiceProvider();

    var tick = await new OriginPositionFillStep(NullLogger.Instance).WalkAsync(services, CancellationToken.None);

    await Assert.That(coordinator.Loads).IsEqualTo(1).Because("the tracker is hydrated from the store before the tick reads its origins");
    await Assert.That(tick).IsEqualTo(new OriginPositionWalkTick(0, 0, 0, "caught-up"));
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheWalkAsATickStep_AndOneAskWindowAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var ticks = scope.ServiceProvider.GetServices<IMaintenanceTickStep>().OfType<OriginPositionFillStep>().ToList();

    await Assert.That(ticks.Count).IsEqualTo(1).Because("turnkey: the walk asks on every tick with no wiring");
    await Assert.That(provider.GetService<OriginPositionAskWindow>()).IsNotNull()
      .And.IsSameReferenceAs(provider.GetService<OriginPositionAskWindow>())
      .Because("the ticks, the passes and the answer receptor count one set of outstanding requests");
  }

  /// <summary>
  /// The window counts a walk request until its answer is applied or it reaches the expiry; an answer that names no
  /// request, or another request, changes nothing.
  /// </summary>
  [Test]
  public async Task AskWindow_CountsARequestUntilItsAnswerOrItsExpiry_AndIgnoresAnswersToOtherRequestsAsync() {
    var window = new OriginPositionAskWindow();
    var sentAt = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    var expiry = TimeSpan.FromHours(4);
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    window.Sent(first, sentAt);
    window.Sent(second, sentAt.AddMinutes(10));

    window.Answered(null);
    window.Answered(TrackedGuid.New().Value);
    await Assert.That(window.Outstanding(sentAt, expiry)).IsEqualTo(2)
      .Because("an answer without a request id, or to another kind of request, frees nothing");

    window.Answered(first);
    await Assert.That(window.Outstanding(sentAt, expiry)).IsEqualTo(1);
    await Assert.That(window.Outstanding(sentAt.AddMinutes(10) + expiry - TimeSpan.FromTicks(1), expiry)).IsEqualTo(1)
      .Because("a request still within its expiry holds its place");
    await Assert.That(window.Outstanding(sentAt.AddMinutes(10) + expiry, expiry)).IsEqualTo(0)
      .Because("at the expiry a request whose answer never came is forgotten");
  }

  // ── helpers ──────────────────────────────────────────────────────────

  private static MaintenanceTickContext _tick(IServiceProvider services, TimeProvider? clock = null) => new() {
    Services = services,
    StartedAt = clock?.GetUtcNow() ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
    Interval = TimeSpan.FromMinutes(10),
    CancellationToken = CancellationToken.None,
  };

  // The ask window and the clock, as the driver registers them: shared by the tick, the pass and the answer receptor.
  private ServiceProvider _servicesWithAskWindow(StreamIntegrityOptions options, IntegrityWireTransport transport, Guid origin,
      FakeTimeProvider clock) {
    var collection = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Microsoft.Extensions.Options.Options.Create(options))
      .AddSingleton<TimeProvider>(clock)
      .AddSingleton(new OriginPositionAskWindow())
      .AddSingleton<Whizbang.Core.Transports.ITransport>(transport)
      .AddSingleton<Whizbang.Core.Messaging.IEnvelopeSerializer>(
        new Whizbang.Core.Messaging.EnvelopeSerializer(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()))
      .AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(new IntegrityWireInstance("consumer-svc"))
      .AddSingleton(_tracker(origin));
    var consumer = new Whizbang.Core.Workers.TransportConsumerOptions();
    consumer.Destinations.Add(new Whizbang.Core.Transports.TransportDestination("consumer.inbox"));
    collection.AddSingleton(consumer);
    return collection.BuildServiceProvider();
  }

  private static async Task<long> _filledAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM wh_event_store WHERE origin_service_id = @o AND origin_commit_sequence IS NOT NULL AND aggregate_type = 'TestAggregate' AND version = 1 AND stream_id = event_id";
    cmd.Parameters.AddWithValue("o", origin);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  // A coordinator whose store holds no tracker state; counts the loads.
  private sealed class HydratingCoordinator : IWorkCoordinator {
    public int Loads { get; private set; }
    public Task<IntegrityGapTrackerState?> IntegrityLoadGapTrackerStateAsync(CancellationToken cancellationToken = default) {
      Loads++;
      return Task.FromResult<IntegrityGapTrackerState?>(null);
    }
    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private static System.Diagnostics.Metrics.MeterListener _listenBySource(ServiceProvider meters, Dictionary<string, long> bySource) {
    var factory = meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
    var listener = new System.Diagnostics.Metrics.MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name == "whizbang.stream_integrity.origin_positions_requested") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "source" && tag.Value is string source) {
          bySource[source] = bySource.GetValueOrDefault(source) + value;
        }
      }
    });
    listener.Start();
    return listener;
  }
}
