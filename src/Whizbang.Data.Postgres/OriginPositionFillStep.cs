// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>What one origin-position fill cycle did.</summary>
/// <param name="Batches">The batches the walk took.</param>
/// <param name="Requested">Events named in the requests sent.</param>
/// <param name="Status"><c>caught-up</c> (no origin is due), <c>budget</c> (the cycle's batch budget ran out first), or
/// <c>skipped (...)</c>.</param>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_AsksEachOriginInBoundedBatches_CountsAndLogsEachAsync</tests>
public readonly record struct OriginPositionFillCycle(int Batches, long Requested, string Status);

/// <summary>
/// The maintenance step that asks origins for the commit sequences of the events this service received from them without
/// one (#2544). Such an event sits in no audit window, so the windows it belongs to stay undecided and the seal for the
/// origin cannot advance; only the origin knows the position.
/// </summary>
/// <remarks>
/// <para>
/// Each cycle publishes the per-origin count still waiting (<c>whizbang.stream_integrity.origin_positions_unfilled</c>),
/// then takes up to <see cref="OriginPositionFillOptions.MaxBatchesPerCycle"/> batches of
/// <see cref="OriginPositionFillOptions.BatchSize"/> held rows (<see cref="OriginPositionStore.AskAsync"/>), each one
/// origin's next rows after its durable cursor, and sends each as a <see cref="RequestOriginPositions"/> directed at that
/// origin's announced request address, the way the audit sends a manifest request. Once one origin's count reaches
/// <see cref="OriginPositionFillOptions.CatchUpBacklog"/>, the cycle takes up to
/// <see cref="OriginPositionFillOptions.CatchUpMaxBatchesPerCycle"/> batches of the same size instead (#2817). The origin answers with
/// <see cref="OriginPositionsAnswer"/>; the answer's receptor fills the positions. A batch whose origin this service does
/// not audit (no request address) is not sent: its rows are asked again on the walk's next lap.
/// </para>
/// <para>
/// It runs in the maintenance cycle, so it is idle-gated and runs only on the maintainer turn: under a bulk import the
/// cycle is deferred like the rest of maintenance, and once admitted its read is bounded by its batch budget. Off with
/// <see cref="OriginPositionFillOptions.Enabled"/> set to <see langword="false"/>.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillE2ETests.cs</tests>
public sealed partial class OriginPositionFillStep : IMaintenanceStep {
  private const string CAUGHT_UP = "caught-up";
  private const string BUDGET = "budget";

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each batch.</param>
  public OriginPositionFillStep(ILogger logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_IsSkipped_WhenOffOrWithoutTheWire_AndItsArgumentsAreCheckedAsync</tests>
  public static OriginPositionFillStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new OriginPositionFillStep(services.GetService<ILogger<OriginPositionFillStep>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public string Name => "origin-position-fill";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await FillAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one cycle and says what it did.</summary>
  /// <param name="services">The maintenance cycle's services: the database through <see cref="PostgresArchiveConnection"/>,
  /// the options, the origins this service audits (<see cref="IntegrityGapTracker"/>), and the wire.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the cycle did.</returns>
  public async Task<OriginPositionFillCycle> FillAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var integrity = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    var options = integrity.OriginPositionFill;
    if (!options.Enabled) {
      return _skipped("skipped (Whizbang:StreamIntegrity:OriginPositionFill:Enabled=false)");
    }
    var store = new OriginPositionStore(services.GetRequiredService<PostgresArchiveConnection>());
    var metrics = services.GetService<StreamIntegrityMetrics>();
    var unfilled = await store.UnfilledAsync(cancellationToken).ConfigureAwait(false);
    metrics?.UpdateUnfilledOriginPositions(unfilled);

    var tracker = services.GetService<IntegrityGapTracker>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var topic = RepairTopicResolver.Resolve(integrity.RepairTopic, services);
    if (tracker is null || transport is null || serializer is null || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(topic)) {
      return _skipped("skipped (no integrity wire: an origin tracker, transport, serializer, service name and reply address are all needed)");
    }
    var coordinator = services.GetService<IWorkCoordinator>();
    if (coordinator is not null) {
      await tracker.EnsureHydratedAsync(coordinator, cancellationToken).ConfigureAwait(false);
    }
    var origins = tracker.GetOrigins()
      .Where(o => !string.IsNullOrEmpty(o.RequestTopic))
      .ToDictionary(o => o.OriginServiceId, o => (Name: o.OriginServiceName, Topic: o.RequestTopic!));
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;

    var budget = _budget(options, unfilled);
    var batches = 0;
    long requested = 0;
    // #2588: the pending exclusions are asked first, through the same exchange: until its origin says where it holds an
    // excluded event, the event's buckets are undecided. Then the held rows the walk reaches.
    var exclusions = new IntegrityExclusionStore(services.GetRequiredService<PostgresArchiveConnection>());
    var sources = new AskSources(exclusions, store, options, clock);
    while (batches < budget) {
      var ask = await sources.NextAsync(cancellationToken).ConfigureAwait(false);
      if (ask is null) {
        return new OriginPositionFillCycle(batches, requested, CAUGHT_UP);
      }
      batches++;
      if (ask.EventIds.Count == 0) {
        continue;
      }
      if (!origins.TryGetValue(ask.OriginServiceId, out var origin)) {
        LogNotAudited(_logger, ask.EventIds.Count, ask.OriginServiceId);
        continue;
      }
      var envelope = new MessageEnvelope<RequestOriginPositions> {
        Priority = Whizbang.Core.Priority.WorkPriority.BACKGROUND,
        MessageId = new MessageId(TrackedGuid.New()),
        Payload = new RequestOriginPositions {
          RequesterService = requester,
          Topic = topic,
          EventIds = ask.EventIds,
          RequestId = TrackedGuid.New(),
        },
        Hops = [ControlPlaneHop.Create(typeof(RequestOriginPositions), instanceProvider, clock.GetUtcNow())],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        Target = origin.Name,
      };
      var serialized = serializer.SerializeEnvelope(envelope);
      await transport.PublishAsync(serialized.JsonEnvelope,
        IntegrityControlDestination.For(origin.Topic, ask.OriginServiceId, typeof(RequestOriginPositions), integrity),
        serialized.EnvelopeType, cancellationToken: cancellationToken).ConfigureAwait(false);
      requested += ask.EventIds.Count;
      metrics?.OriginPositionsRequested.Add(ask.EventIds.Count, new KeyValuePair<string, object?>("origin", origin.Name));
      LogAsked(_logger, ask.EventIds.Count, origin.Name, ask.OriginServiceId, ask.LapEnded);
    }
    return new OriginPositionFillCycle(batches, requested, BUDGET);
  }

  /// <summary>
  /// The batches one cycle asks for, in order: the pending exclusions first (#2588), then the copies counted at an
  /// inherited place their origin has not confirmed (#2865, whose answer carries the place), then the held rows the walk
  /// reaches. A source that answers nothing is not asked again in the cycle.
  /// </summary>
  private sealed class AskSources(
      IntegrityExclusionStore exclusions, OriginPositionStore store, OriginPositionFillOptions options, TimeProvider clock) {
    private bool _exclusionsCaughtUp;
    private bool _placesCaughtUp;

    public async Task<OriginPositionAsk?> NextAsync(CancellationToken cancellationToken) {
      if (!_exclusionsCaughtUp) {
        var exclusion = await exclusions.AskAsync(options.BatchSize, options.LapPause, clock.GetUtcNow(), cancellationToken)
          .ConfigureAwait(false);
        if (exclusion is not null) {
          return exclusion;
        }
        _exclusionsCaughtUp = true;
      }
      if (!_placesCaughtUp) {
        var places = await store.AskPlacesAsync(options.BatchSize, options.UnknownRecheckAfter, clock.GetUtcNow(), cancellationToken)
          .ConfigureAwait(false);
        if (places is not null) {
          return places;
        }
        _placesCaughtUp = true;
      }
      return await store.AskAsync(options.BatchSize, options.LapPause, options.UnknownRecheckAfter, clock.GetUtcNow(), cancellationToken)
        .ConfigureAwait(false);
    }
  }

  // #2817: the base budget, or the catch-up budget (never smaller) once one origin's backlog reaches the mark. The batch
  // size is the same either way, so each answer's fill stays as small as a normal one; only the requests per cycle grow.
  private int _budget(OriginPositionFillOptions options, IReadOnlyList<(Guid OriginServiceId, long Unfilled)> unfilled) {
    var (largestOrigin, largestUnfilled) = unfilled.OrderByDescending(u => u.Unfilled).FirstOrDefault();
    if (largestUnfilled < options.CatchUpBacklog) {
      return options.MaxBatchesPerCycle;
    }
    var budget = Math.Max(options.MaxBatchesPerCycle, options.CatchUpMaxBatchesPerCycle);
    LogCatchingUp(_logger, budget, largestOrigin, largestUnfilled, options.CatchUpBacklog);
    return budget;
  }

  private OriginPositionFillCycle _skipped(string status) {
    LogSkipped(_logger, status);
    return new OriginPositionFillCycle(0, 0, status);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Asked origin '{OriginServiceName}' ({OriginServiceId}) for the commit sequences of {Count} received event(s) " +
              "stored without one; lap ended: {LapEnded} (#2544)")]
  static partial void LogAsked(ILogger logger, int count, string originServiceName, Guid originServiceId, bool lapEnded);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "{Count} received event(s) from origin {OriginServiceId} are stored without its commit sequence, but this " +
              "service does not audit that origin (no checkpoint with a request address), so they are not asked for (#2544)")]
  static partial void LogNotAudited(ILogger logger, int count, Guid originServiceId);

  [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Origin position fill {Status}")]
  static partial void LogSkipped(ILogger logger, string status);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Origin position fill catching up: this cycle sends up to {Budget} request(s), as origin {OriginServiceId} " +
              "holds {Unfilled} received event(s) without a position, at or above the catch-up mark of {CatchUpBacklog} (#2817)")]
  static partial void LogCatchingUp(ILogger logger, int budget, Guid originServiceId, long unfilled, long catchUpBacklog);
}
