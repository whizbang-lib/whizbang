// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// The idle ledger re-check (#2115): when the service is idle, re-compares the buckets of ledger rows whose report has
/// gone stale, oldest report first, instead of leaving them for the daily audit.
/// </summary>
/// <remarks>
/// <para>
/// A ledger row clears only when its bucket is compared again, and the routine audit compares a bucket at most once a
/// day. Rows written under an older compare rule (an upgrade that changed the rule) therefore lingered for days, and
/// with automatic repair on, the paced drain turned them into repair requests.
/// </para>
/// <para>
/// Each tick, on the maintainer instance and only once the housekeeping idle gate admits integrity work, claims up to
/// <see cref="StreamIntegrityOptions.LedgerRecheckRowsPerTick"/> rows last reported more than
/// <see cref="StreamIntegrityOptions.LedgerRecheckAfterMinutes"/> ago (oldest first), and asks each row's owner for a
/// stream-level answer over the row's window, marked <see cref="RequestIntegrityManifest.Recheck"/>: rows of one origin,
/// type and window share one request. A row with no window was compared over the whole history and is asked for again
/// over the whole history: an unwindowed answer from the origin's recompute (#2208). The answer is compared like any other (a matching or undecided bucket is removed
/// exactly as the audit removes it), but a re-check never asks for a repair. When no row is that old, a tick claims
/// nothing and sends nothing.
/// </para>
/// <para>
/// #2723: the same tick also claims, once per <see cref="StreamIntegrityOptions.LedgerRecheckAfterMinutes"/>, the type
/// lanes repair gave up on (unhealable, exhausted, or at <see cref="StreamIntegrityOptions.MaxRepairAttemptsPerBucket"/>)
/// and asks each origin, once for all its claimed types, for each type's roll-up over its whole history. A (tenant, type)
/// whose roll-up matches heals its type lane, whatever the seal and the other types, so a gap that has since closed stops
/// holding the seal.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs</tests>
public sealed partial class IntegrityLedgerRecheckWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<StreamIntegrityOptions> options,
    ILogger<IntegrityLedgerRecheckWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService {
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly StreamIntegrityOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly ILogger<IntegrityLedgerRecheckWorker> _logger = ArgumentGuard.NotNull(logger);
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

  /// <summary>
  /// How the loop waits between ticks. Internal for deterministic tests: a test replaces it to release each tick on a
  /// signal it controls instead of racing a clock against the loop reaching its wait.
  /// </summary>
  internal Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; set; }

  /// <inheritdoc />
  protected override Task ExecuteAsync(CancellationToken stoppingToken) => RunLoopAsync(stoppingToken);

  /// <summary>
  /// The tick loop. Internal so a test can run it directly: called directly, it runs synchronously up to its first
  /// wait, so a test knows the loop is waiting without racing the host's start.
  /// </summary>
  internal async Task RunLoopAsync(CancellationToken stoppingToken) {
    var interval = TimeSpan.FromSeconds(Math.Max(1, _options.LedgerRecheckIntervalSeconds));
    while (!stoppingToken.IsCancellationRequested) {
      try {
        await (DelayAsync ?? ((wait, token) => Task.Delay(wait, _time, token)))(interval, stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      }
      try {
        await RecheckTickAsync(_time.GetUtcNow(), stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      } catch (Exception ex) {
        LogTickFailed(_logger, ex);
      }
    }
  }

  /// <summary>
  /// #2657: the events this service holds under the group's origin in the group's surplus buckets, which it may have
  /// written itself, with this service's id: the origin answers which of them it holds as received from here, and only
  /// those move. Both null when there are none, so the request asks for no proof.
  /// </summary>
  private static async Task<(Guid? RequesterServiceId, IReadOnlyList<Guid>? Candidates)> _writtenHereCandidatesAsync(
      IWorkCoordinator coordinator, Guid localServiceId, IEnumerable<IntegrityRepairDrainItem> group,
      CancellationToken cancellationToken) {
    var rows = group.ToList();
    var candidates = await coordinator.IntegritySurplusCandidatesAsync(
      rows[0].OriginServiceId,
      rows.ConvertAll(c => new IntegrityRepairLedger.DivergenceKey(c.OriginServiceId, c.TenantScope, c.EventType, c.StreamId)),
      RequestIntegrityManifest.MAX_WRITTEN_HERE_CANDIDATES, cancellationToken).ConfigureAwait(false);
    return candidates.Count > 0 ? (localServiceId, candidates) : (null, null);
  }

  /// <summary>
  /// One re-check pass now, at the worker's clock: for an operator's manual pass and for tests that drive the re-check
  /// between other steps, as <see cref="RepairDrainWorker.DrainOnceAsync"/> is for the drain.
  /// </summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes when the pass has sent its asks.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs:RecheckOnce_RunsOneTickAtTheWorkersClockAsync</tests>
  public Task RecheckOnceAsync(CancellationToken cancellationToken) => RecheckTickAsync(_time.GetUtcNow(), cancellationToken);

  /// <summary>
  /// One re-check tick: claims the stalest ledger rows and asks their owners to answer them again. Internal for
  /// deterministic tests; the loop above supplies the clock.
  /// </summary>
  /// <param name="now">The tick's instant: the threshold is measured back from it and the claimed rows are stamped with it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  internal async Task RecheckTickAsync(DateTimeOffset now, CancellationToken cancellationToken) {
    if (!_options.LedgerRecheckEnabled || !_options.AuditEnabled) {
      return;
    }
    // #2910: on the maintainer, the re-check runs on a heavy maintenance-lane slot, recycled after it.
    // Skip borrowing the heavy slot when fast in-memory prerequisites are unmet (e.g. no learned origins yet).
    await using var scope = await MaintenanceLaneScope.CreateAsync(
      _scopeFactory,
      MaintenanceLaneSlot.Heavy,
      nameof(IntegrityLedgerRecheckWorker),
      shouldAcquireLane: _hasEligibleTargets,
      cancellationToken).ConfigureAwait(false);
    var services = scope.ServiceProvider;
    if (!MaintainerDuty.IsThisInstancesTurn(services)) {
      return;   // another instance holds the maintainer duty and re-checks the ledger.
    }
    var coordinator = services.GetService<IWorkCoordinator>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var tracker = services.GetService<IntegrityGapTracker>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var replyTopic = RepairTopicResolver.Resolve(_options.RepairTopic, services);
    if (coordinator is null || transport is null || serializer is null || tracker is null
        || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(replyTopic)) {
      return;   // nobody to ask, or no return address: the rows wait for the audit.
    }
    // Directed or not at all: a row is claimed only for an origin whose request topic a checkpoint has taught.
    var origins = tracker.GetOrigins().Where(o => !string.IsNullOrEmpty(o.RequestTopic)).ToList();
    if (origins.Count == 0) {
      return;
    }
    await using var admission = await IntegrityAdmission.TryAdmitAsync(
      services, coordinator, nameof(IntegrityLedgerRecheckWorker), _logger, cancellationToken).ConfigureAwait(false);
    if (!admission.Granted) {
      return;
    }

    var threshold = now - TimeSpan.FromMinutes(_options.LedgerRecheckAfterMinutes);
    // #2742: a claimed row repair gave up on is re-armed on a back-off (a fresh ladder, so the origin is asked again),
    // and a given-up row on a stream archived here whose stored digest equals the origin's is healed by the claim.
    var rearm = IntegrityGivenUpRearm.From(_options);
    // #2903: an answered row whose last ask was not compared within the answer wait is asked again.
    var answerWaitBefore = now - TimeSpan.FromMinutes(_options.LedgerRecheckAnswerWaitMinutes);
    var claimed = await coordinator.IntegrityClaimLedgerRecheckAsync(
      [.. origins.Select(o => o.OriginServiceId)], threshold, answerWaitBefore, now, _options.LedgerRecheckRowsPerTick, rearm,
      cancellationToken).ConfigureAwait(false);
    // #2723: and the type lanes repair gave up on, once per interval: their heal is a proof over the type's whole history.
    var typeLanes = await coordinator.IntegrityClaimTypeLaneRecheckAsync(
      [.. origins.Select(o => o.OriginServiceId)], threshold, rearm, now,
      _options.LedgerRecheckRowsPerTick, cancellationToken).ConfigureAwait(false);
    if (claimed.Count == 0 && typeLanes.Count == 0) {
      return;   // no row is older than the threshold: the re-check has caught up.
    }

    // #2365: the re-check's span; each ask carries its trace link, so the answers join it.
    using var span = IntegrityTracing.StartRecheck(IntegrityTracing.CHECK_LEDGER_RECHECK);
    IntegrityTracing.SetCount(span, IntegrityTracing.ATTR_STREAMS, claimed.Count);
    var metrics = services.GetService<StreamIntegrityMetrics>();
    var byOrigin = origins.ToDictionary(o => o.OriginServiceId, o => (o.OriginServiceName, o.RequestTopic!));
    // One stream-level answer covers every tenant and stream of a type over a window, so rows that share them share one ask.
    // #2262: a re-check's answer passes the generation guard too, so each ask names the generation recorded for its origin
    // (read once per origin: it is the origin's, not the row's).
    var knownGenerations = new Dictionary<Guid, long?>();
    // #2657: this service's own id, which an origin records on the events it received from here; read once per tick.
    var localServiceId = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    foreach (var group in claimed.GroupBy(c => (c.OriginServiceId, c.EventType, c.WindowFrom, c.WindowUntil))) {
      var (originName, requestTopic) = byOrigin[group.Key.OriginServiceId];
      if (!knownGenerations.TryGetValue(group.Key.OriginServiceId, out var knownGeneration)) {
        knownGeneration = await coordinator.GetIntegritySealGenerationAsync(group.Key.OriginServiceId, cancellationToken)
          .ConfigureAwait(false);
        knownGenerations[group.Key.OriginServiceId] = knownGeneration;
      }
      // #2208: a row with no window was compared over the whole history, so it is answered over the whole history: an
      // unwindowed answer from the origin's recompute (a window opened from the start would be cut at the origin's cap and
      // prove only its slice), compared against this service's own whole-history fold of the answered streams.
      var windowed = group.Key.WindowFrom is not null;
      var (requesterServiceId, candidates) = await _writtenHereCandidatesAsync(coordinator, localServiceId, group, cancellationToken)
        .ConfigureAwait(false);
      var envelope = new MessageEnvelope<RequestIntegrityManifest> {
        Priority = Whizbang.Core.Priority.WorkPriority.BACKGROUND,
        MessageId = new MessageId(TrackedGuid.New()),
        Payload = new RequestIntegrityManifest {
          RequesterService = requester,
          Topic = replyTopic,
          EventTypes = [group.Key.EventType],
          Level = ManifestLevel.Streams,
          Windowed = windowed,
          UseRecompute = !windowed,
          SinceSequence = group.Key.WindowFrom ?? 0,
          UntilSequence = group.Key.WindowUntil,
          MaxDigests = windowed ? _options.MaxDigestsPerManifest : null,
          // #2815: the rows' streams, so the origin answers them alone, in one page, however wide the type.
          StreamIds = _streamsOf(windowed, group),
          // #3052: counting their archived history, as the drill-down that recorded the rows counted it, when this store
          // counts its own the same way.
          CountsArchivedHistory = windowed && coordinator.CountsArchivedHistoryInWindows,
          Recheck = true,
          RequesterServiceId = requesterServiceId,
          WrittenHereCandidates = candidates,
          // #2943: and the rows' streams, so an origin that archived them answers what it holds under this lane.
          WrittenHereStreams = _writtenHereStreamsOf(candidates, group),
          KnownOriginGeneration = knownGeneration,
          RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(originName, IntegrityPairSide.Consumer, [group.Key.EventType]),
          RequestId = TrackedGuid.New(),
          TraceParent = IntegrityTracing.CurrentTraceParent,
        },
        Hops = [ControlPlaneHop.Create(typeof(RequestIntegrityManifest), instanceProvider, now)],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        Target = originName,
      };
      var serialized = serializer.SerializeEnvelope(envelope);
      await transport.PublishAsync(serialized.JsonEnvelope,
        IntegrityControlDestination.For(requestTopic, envelope.MessageId.Value, typeof(RequestIntegrityManifest), _options),
        serialized.EnvelopeType, cancellationToken: cancellationToken).ConfigureAwait(false);
      var count = group.Count();
      metrics?.LedgerRowsRechecked.Add(count, new KeyValuePair<string, object?>("origin", originName));
      LogRechecked(_logger, count, group.Key.EventType, originName);
    }

    // The provider is set: the requester checked above is its service name.
    await _recheckTypeLanesAsync(
      coordinator, new RecheckAsker(services, transport, serializer, instanceProvider!, requester, replyTopic, now), typeLanes,
      byOrigin, knownGenerations, metrics, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// #2815: the streams a windowed re-check names, each once whatever its tenants, so the origin answers them alone in one
  /// page; null for a whole-history ask, which the origin answers from its recompute.
  /// </summary>
  private static List<Guid>? _streamsOf(bool windowed, IEnumerable<IntegrityRepairDrainItem> group) =>
    windowed ? [.. group.Select(c => c.StreamId).Distinct()] : null;

  /// <summary>
  /// #2943: the streams of the rows a re-check names written-here candidates for, each once, so the origin answers what
  /// it holds under this service's lane there; null when it names no candidate.
  /// </summary>
  private static List<Guid>? _writtenHereStreamsOf(IReadOnlyList<Guid>? candidates, IEnumerable<IntegrityRepairDrainItem> group) =>
    candidates is null ? null : [.. group.Select(c => c.StreamId).Distinct()];

  /// <summary>Where a tick's asks go from: the scope's services, the transport and serializer, and this service's name,
  /// return address and clock.</summary>
  private sealed record RecheckAsker(
    IServiceProvider Services, ITransport Transport, IEnvelopeSerializer Serializer, IServiceInstanceProvider InstanceProvider,
    string Requester, string ReplyTopic, DateTimeOffset Now);

  /// <summary>
  /// #2723: asks each origin of the claimed type lanes, once for all its claimed types, for each type's roll-up over its
  /// whole history (<see cref="_askTypeLanesAsync"/>), naming the origin generation recorded for it (read once per origin
  /// per tick, shared with the stream-level asks), and counts each claimed type lane as a re-checked row.
  /// </summary>
  private async Task _recheckTypeLanesAsync(
      IWorkCoordinator coordinator, RecheckAsker asker, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> typeLanes,
      Dictionary<Guid, (string OriginServiceName, string RequestTopic)> byOrigin, Dictionary<Guid, long?> knownGenerations,
      StreamIntegrityMetrics? metrics, CancellationToken cancellationToken) {
    foreach (var lanes in typeLanes.GroupBy(k => k.OriginServiceId)) {
      var (originName, requestTopic) = byOrigin[lanes.Key];
      if (!knownGenerations.TryGetValue(lanes.Key, out var knownGeneration)) {
        knownGeneration = await coordinator.GetIntegritySealGenerationAsync(lanes.Key, cancellationToken).ConfigureAwait(false);
        knownGenerations[lanes.Key] = knownGeneration;
      }
      await _askTypeLanesAsync(asker,
        new TypeLaneAsk(originName, requestTopic, knownGeneration, [.. lanes.Select(k => k.EventType).Distinct(StringComparer.Ordinal)]),
        cancellationToken).ConfigureAwait(false);
      var count = lanes.Count();
      metrics?.LedgerRowsRechecked.Add(count, new KeyValuePair<string, object?>("origin", originName));
      LogTypeLanesRechecked(_logger, count, originName);
    }
  }

  /// <summary>One origin's type-lane re-check: where it goes, the generation recorded for it, and the types it asks for.</summary>
  private readonly record struct TypeLaneAsk(string OriginName, string RequestTopic, long? KnownGeneration, IReadOnlyList<string> EventTypes);

  /// <summary>
  /// #2723: asks an origin for the roll-up of each type over its whole history, as a re-check: a type-level answer from
  /// the origin's stored digests, not windowed, so a match proves the type's gap closed whatever the seal and the other
  /// types, and heals its type lanes (#2207). The answer is a compare, never a drill-down or a repair.
  /// </summary>
  private async Task _askTypeLanesAsync(RecheckAsker asker, TypeLaneAsk ask, CancellationToken cancellationToken) {
    var envelope = new MessageEnvelope<RequestIntegrityManifest> {
      Priority = Whizbang.Core.Priority.WorkPriority.BACKGROUND,
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = new RequestIntegrityManifest {
        RequesterService = asker.Requester,
        Topic = asker.ReplyTopic,
        EventTypes = ask.EventTypes,
        Level = ManifestLevel.Types,
        Windowed = false,
        UseRecompute = false,
        Recheck = true,
        KnownOriginGeneration = ask.KnownGeneration,
        RuleFingerprint = IntegrityPairGuard.Resolve(asker.Services).StampFor(ask.OriginName, IntegrityPairSide.Consumer, ask.EventTypes),
        RequestId = TrackedGuid.New(),
        TraceParent = IntegrityTracing.CurrentTraceParent,
      },
      Hops = [ControlPlaneHop.Create(typeof(RequestIntegrityManifest), asker.InstanceProvider, asker.Now)],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      Target = ask.OriginName,
    };
    var serialized = asker.Serializer.SerializeEnvelope(envelope);
    await asker.Transport.PublishAsync(serialized.JsonEnvelope,
      IntegrityControlDestination.For(ask.RequestTopic, envelope.MessageId.Value, typeof(RequestIntegrityManifest), _options),
      serialized.EnvelopeType, cancellationToken: cancellationToken).ConfigureAwait(false);
  }

  private bool _hasEligibleTargets(IServiceProvider services) {
    var coordinator = services.GetService<IWorkCoordinator>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var tracker = services.GetService<IntegrityGapTracker>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var replyTopic = RepairTopicResolver.Resolve(_options.RepairTopic, services);
    if (coordinator is null || transport is null || serializer is null || tracker is null
        || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(replyTopic)) {
      return false;
    }
    return tracker.GetOrigins().Any(o => !string.IsNullOrEmpty(o.RequestTopic));
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Idle ledger re-check tick failed; the rows stay in the ledger and the next tick retries")]
  private static partial void LogTickFailed(ILogger logger, Exception exception);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Idle ledger re-check asked '{OriginServiceName}' to answer {Count} stale row(s) of {EventType} again")]
  private static partial void LogRechecked(ILogger logger, int count, string eventType, string originServiceName);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Idle ledger re-check asked '{OriginServiceName}' for the whole-history roll-up of {Count} type lane(s) repair gave up on (#2723)")]
  private static partial void LogTypeLanesRechecked(ILogger logger, int count, string originServiceName);
}
