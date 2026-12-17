// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>What one verified-placement cycle sent.</summary>
/// <param name="ProofAsks">Table-level stream asks sent to prove streams.</param>
/// <param name="VerificationAsks">Single-epoch type asks sent to verify placements.</param>
/// <param name="Status"><c>done</c>, <c>budget</c> (the cycle's asks ran out first), or <c>skipped (...)</c>.</param>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs</tests>
public readonly record struct VerifiedPlacementCycle(int ProofAsks, int VerificationAsks, string Status);

/// <summary>
/// #2979: the maintenance step that settles, by verification, the received events an origin purged before it kept
/// per-event positions. The origin answers such an event "unknown" for good while its carried digest still counts it, so
/// after the unknown-answer bound the event would wait for an operator, whose exclusion could not settle it either.
/// </summary>
/// <remarks>
/// <para>
/// For each origin this service audits, a cycle first asks for the stored stream buckets of each type whose held events,
/// answered unknown to <see cref="OriginPositionFillOptions.UnknownAnswersBeforeResolution"/>, sit in a stream with no
/// proof: a table-level stream re-check, whose compare records each bucket the origin's equals as proven
/// (<see cref="VerifiedPlacementStore.RecordProofsAsync"/>). A type is asked at most once per
/// <see cref="OriginPositionFillOptions.UnknownRecheckAfter"/>. It then asks, for each (tenant, type, epoch) of candidates
/// (<see cref="VerifiedPlacementStore.CandidatesAsync"/>), the origin's digest of that one epoch: a windowed type-level
/// re-check aligned to the origin's epochs, recorded before it is sent so its answer is recognized by its request id. The
/// answer places the candidates only when the epoch's fold here with them placed equals it exactly.
/// </para>
/// <para>
/// One cycle sends at most <see cref="OriginPositionFillOptions.MaxPlacementAsksPerCycle"/> asks. An ask not answered
/// within <see cref="OriginPositionFillOptions.LapPause"/> is asked again, and an epoch that did not verify is asked again
/// after <see cref="OriginPositionFillOptions.UnknownRecheckAfter"/>. It runs in the maintenance cycle, idle-gated and on
/// the maintainer turn. Off with <see cref="OriginPositionFillOptions.PlaceVerified"/> or
/// <see cref="OriginPositionFillOptions.Enabled"/> set to <see langword="false"/>.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs</tests>
public sealed partial class VerifiedPlacementStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each cycle that sent something.</param>
  public VerifiedPlacementStep(ILogger logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static VerifiedPlacementStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new VerifiedPlacementStep(services.GetService<ILogger<VerifiedPlacementStep>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public string Name => "verified-placement";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await PlaceAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one cycle and says what it sent.</summary>
  /// <param name="services">The maintenance cycle's services: the database through <see cref="PostgresArchiveConnection"/>,
  /// the options, the origins this service audits (<see cref="IntegrityGapTracker"/>), and the wire.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the cycle sent.</returns>
  public async Task<VerifiedPlacementCycle> PlaceAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var integrity = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    var options = integrity.OriginPositionFill;
    if (!options.Enabled || !options.PlaceVerified) {
      return _skipped("skipped (Whizbang:StreamIntegrity:OriginPositionFill:Enabled or :PlaceVerified is false)");
    }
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
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var now = clock.GetUtcNow();
    var store = new VerifiedPlacementStore(PostgresArchiveConnection.For(services));
    var wire = new Wire(services, transport, serializer, requester, topic, integrity, now);
    var budget = options.MaxPlacementAsksPerCycle;
    var proofs = 0;
    var verifications = 0;
    foreach (var (originId, originName, requestTopic) in tracker.GetOrigins().Where(o => !string.IsNullOrEmpty(o.RequestTopic)).OrderBy(o => o.OriginServiceId)) {
      var origin = new Origin(originId, originName, requestTopic!);
      foreach (var type in await store.UnprovenTypesAsync(originId, options.UnknownAnswersBeforeResolution,
                 now - options.UnknownRecheckAfter, now, budget - proofs - verifications, cancellationToken).ConfigureAwait(false)) {
        await wire.SendAsync(origin, _proofAsk(wire, origin, type, await wire.GenerationAsync(originId, cancellationToken).ConfigureAwait(false)),
          cancellationToken).ConfigureAwait(false);
        proofs++;
        LogProofAsked(_logger, type, originName);
      }
      var groups = await store.CandidatesAsync(originId, options.UnknownAnswersBeforeResolution,
        now - TimeSpan.FromMinutes(integrity.AuditSettleWindowMinutes), now - options.LapPause, now - options.UnknownRecheckAfter,
        budget - proofs - verifications, cancellationToken).ConfigureAwait(false);
      foreach (var group in groups) {
        var requestId = (Guid)TrackedGuid.New();
        // Recorded before it is sent: an answer can outrun the publish, and is recognized only by its request id.
        await store.RecordAskAsync(requestId, originId, group, now, cancellationToken).ConfigureAwait(false);
        await wire.SendAsync(origin,
          _verificationAsk(wire, origin, group, requestId, await wire.GenerationAsync(originId, cancellationToken).ConfigureAwait(false)),
          cancellationToken).ConfigureAwait(false);
        verifications++;
        LogVerificationAsked(_logger, group.EventIds.Count, group.EventType, group.Epoch, originName);
      }
    }
    var status = proofs + verifications >= budget ? "budget" : "done";
    if (proofs + verifications > 0) {
      LogCycle(_logger, status, proofs, verifications);
    }
    return new VerifiedPlacementCycle(proofs, verifications, status);
  }

  private sealed record Origin(Guid Id, string Name, string RequestTopic);

  /// <summary>What a cycle's asks are sent with.</summary>
  private sealed class Wire(
      IServiceProvider services, ITransport transport, IEnvelopeSerializer serializer, string requester, string topic,
      StreamIntegrityOptions options, DateTimeOffset now) {
    private readonly IServiceInstanceProvider? _instanceProvider = services.GetService<IServiceInstanceProvider>();
    private readonly IWorkCoordinator? _coordinator = services.GetService<IWorkCoordinator>();

    public string Requester => requester;
    public string Topic => topic;

    public RuleFingerprint StampFor(string originName, string eventType) =>
      IntegrityPairGuard.Resolve(services).StampFor(originName, IntegrityPairSide.Consumer, [eventType]);

    public async Task<long?> GenerationAsync(Guid originId, CancellationToken cancellationToken) =>
      _coordinator is null ? null : await _coordinator.GetIntegritySealGenerationAsync(originId, cancellationToken).ConfigureAwait(false);

    public async Task SendAsync(Origin origin, RequestIntegrityManifest ask, CancellationToken cancellationToken) {
      var envelope = new MessageEnvelope<RequestIntegrityManifest> {
        Priority = Whizbang.Core.Priority.WorkPriority.BACKGROUND,
        MessageId = new MessageId(TrackedGuid.New()),
        Payload = ask,
        Hops = [ControlPlaneHop.Create(typeof(RequestIntegrityManifest), _instanceProvider, now)],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        Target = origin.Name,
      };
      var serialized = serializer.SerializeEnvelope(envelope);
      await transport.PublishAsync(serialized.JsonEnvelope,
        IntegrityControlDestination.For(origin.RequestTopic, envelope.MessageId.Value, typeof(RequestIntegrityManifest), options),
        serialized.EnvelopeType, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
  }

  // The origin's stored buckets of every stream of the type: a table-level stream re-check, whose compare proves each
  // bucket that matches and never asks for a repair.
  private static RequestIntegrityManifest _proofAsk(Wire wire, Origin origin, string eventType, long? generation) => new() {
    RequesterService = wire.Requester,
    Topic = wire.Topic,
    EventTypes = [eventType],
    Level = ManifestLevel.Streams,
    Windowed = false,
    UseRecompute = false,
    Recheck = true,
    KnownOriginGeneration = generation,
    RuleFingerprint = wire.StampFor(origin.Name, eventType),
    RequestId = TrackedGuid.New(),
    TraceParent = IntegrityTracing.CurrentTraceParent,
  };

  // The origin's digest of exactly one epoch of the type: a windowed type-level re-check aligned to its epochs. It asks two
  // epochs and hints the width of one, so the origin answers the first and marks the answer shortened: a release before
  // #2979 that receives it reads a capped window, which heals no type lane (its window does not reach the origin's head).
  private static RequestIntegrityManifest _verificationAsk(Wire wire, Origin origin, VerifiedPlacementGroup group, Guid requestId,
      long? generation) => new() {
        RequesterService = wire.Requester,
        Topic = wire.Topic,
        EventTypes = [group.EventType],
        Level = ManifestLevel.Types,
        Windowed = true,
        AlignsToEpochs = true,
        SinceSequence = IntegrityEpochGrid.EpochStart(group.Epoch, group.EpochWidth),
        UntilSequence = IntegrityEpochGrid.EpochStart(group.Epoch + 2, group.EpochWidth),
        WindowWidthHint = group.EpochWidth,
        Recheck = true,
        KnownOriginGeneration = generation,
        RuleFingerprint = wire.StampFor(origin.Name, group.EventType),
        RequestId = requestId,
        TraceParent = IntegrityTracing.CurrentTraceParent,
      };

  private VerifiedPlacementCycle _skipped(string status) {
    LogSkipped(_logger, status);
    return new VerifiedPlacementCycle(0, 0, status);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Asked origin '{OriginServiceName}' for its stored stream buckets of {EventType}, to prove the streams holding " +
              "events it answered unknown, so they can be placed by verification (#2979)")]
  static partial void LogProofAsked(ILogger logger, string eventType, string originServiceName);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Asked origin '{OriginServiceName}' for its digest of epoch {Epoch} of {EventType}, to verify placing {Count} " +
              "event(s) it can no longer position there (#2979)")]
  static partial void LogVerificationAsked(ILogger logger, int count, string eventType, long epoch, string originServiceName);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Verified placement {Status}: sent {ProofAsks} proof ask(s) and {VerificationAsks} verification ask(s) (#2979)")]
  static partial void LogCycle(ILogger logger, string status, int proofAsks, int verificationAsks);

  [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Verified placement {Status}")]
  static partial void LogSkipped(ILogger logger, string status);
}
