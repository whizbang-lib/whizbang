// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.AutoPopulate;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Priority;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// The generic tag-bound coalesce shipper: a true sliding window per coalesce group. Each tick
/// it reads per-group pending stats and folds a group when it has gone QUIET (newest pending
/// single older than the binding's SlideSeconds — a burst's entire tail ships at burst-end) or
/// OVERDUE (oldest older than MaxDelaySeconds — the freshness cap forces an oldest-first ship
/// under continuous arrivals). Folds fetch in MaxBatchCount chunks, build the binding's
/// composite (default: raw-carry <see cref="CoalescedEventsComposite"/>; the built-in audit
/// binding supplies <c>AuditEventsComposite</c>), and complete fold + composite insert in one
/// transaction through <see cref="IWorkCoordinator.CompleteCoalesceFoldAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Recovery / backstop.</b> On startup the worker releases every enabled group's matured
/// rows once (rows whose floor elapsed while no shipper ran degrade to individual shipping
/// immediately), and each tick — AFTER the fold pass, because matured rows prefer folding —
/// releases whatever the fold could not claim, including rows of groups that are no longer
/// bound. Releases are counted via a Warning log; OTel meters (pending-per-group gauge,
/// folds/ships/deadline-degrades counters, coalesce latency histogram) are a later increment —
/// see the tag-bound-coalescing proposal, increment 6.
/// </para>
/// <para>
/// <b>Gating.</b> Registered unconditionally (the worker-pipeline idiom — coalesce bindings
/// finalize after AddWhizbang, e.g. when <c>EnableAudit()</c> registers the built-in audit
/// binding later in composition), the worker parks at ExecuteAsync when no enabled binding
/// exists: the coordinator is never touched, no tick ever runs.
/// </para>
/// <para>
/// <b>Run control (#2045).</b> Folding takes the pending singles for this instance, so each tick is a hold of the
/// instance's run permit: no tick starts while the permit is closed, and the run-control path waits for the tick in hand.
/// </para>
/// </remarks>
/// <docs>fundamentals/messages/message-tags#coalescing</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_GroupQuiet_FoldsAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_ContinuousArrivalsPastMaxDelay_FoldsAnywayAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_PendingLargerThanMaxBatch_FoldsInChunksAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:ExecuteAsync_NoEnabledBindings_ParksWithoutTouchingTheCoordinatorAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:ExecuteAsync_WithNoClockGiven_ParksOnTheSystemClockAndStopsCleanlyAsync</tests>
public sealed partial class CoalesceShipWorker(
  IServiceScopeFactory scopeFactory,
  IServiceInstanceProvider instanceProvider,
  ILogger<CoalesceShipWorker> logger,
  ICompositeFactory compositeFactory,
  CoalesceGroupResolver? coalesceResolver = null,
  TimeProvider? timeProvider = null,
  Whizbang.Core.RunControl.WhizbangRunPermit? runPermit = null) : BackgroundService, Whizbang.Core.RunControl.IObeysRunPermit {
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly CoalesceGroupResolver? _coalesceResolver = coalesceResolver;
  private readonly ILogger<CoalesceShipWorker> _logger = logger;
  private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
  private readonly IServiceInstanceProvider _instanceProvider = instanceProvider;
  private readonly ICompositeFactory _compositeFactory = compositeFactory;

  /// <summary>The run permit each tick takes a hold of (#2045).</summary>
  public Whizbang.Core.RunControl.WhizbangRunPermit RunPermit { get; } = runPermit ?? new Whizbang.Core.RunControl.WhizbangRunPermit();

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (_coalesceResolver?.HasEnabledBindings != true) {
      // No enabled coalesce binding — the feature is unused in this host. Park (keep
      // ExecuteTask alive, the MaintenanceWorker killswitch idiom) rather than exit, so a
      // health probe never mistakes "unused" for "crashed".
      LogParkedNoBindings(_logger);
      try {
        await Task.Delay(Timeout.InfiniteTimeSpan, _timeProvider, stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      return;
    }

    var groups = string.Join(", ", _enabledGroups());
    LogStarted(_logger, groups);

    // Startup recovery: rows whose floor matured while no shipper ran degrade to individual
    // shipping NOW rather than waiting out a tick.
    try {
      await RunStartupRecoveryAsync(stoppingToken).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      return;
    } catch (Exception ex) {
      WorkerLoopRecovery.Report(
        ex,
        (transient, e) => LogRecoveryTransientFailed(_logger, e, transient.Reason, transient.SqlStateOrNone),
        e => LogRecoveryFailed(_logger, e));
    }

    // First tick runs immediately after recovery: a restart with an already-quiet backlog
    // folds NOW instead of one tick later. Subsequent ticks pace on the interval.
    var tick = _computeTickInterval();
    while (!stoppingToken.IsCancellationRequested) {
      try {
        await RunOnceAsync(stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      } catch (Exception ex) {
        WorkerLoopRecovery.Report(
          ex,
          (transient, e) => LogTickTransientFailed(_logger, e, transient.Reason, transient.SqlStateOrNone),
          e => LogTickFailed(_logger, e));
      }

      try {
        await Task.Delay(tick, _timeProvider, stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      }
    }
  }

  /// <summary>
  /// Startup recovery: one release pass over every enabled group. Internal seam for tests.
  /// </summary>
  internal async Task RunStartupRecoveryAsync(CancellationToken cancellationToken) {
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    foreach (var group in _enabledGroups()) {
      var released = await coordinator.ReleaseMaturedCoalesceAsync(group, cancellationToken).ConfigureAwait(false);
      if (released > 0) {
        LogReleasedMatured(_logger, released, group);
      }
    }
  }

  /// <summary>
  /// One tick: per-group stats → fold the due groups (quiet or overdue) in MaxBatchCount
  /// chunks → release-matured backstop pass. Internal seam so tests drive decisions without
  /// wall-clock waits.
  /// </summary>
  internal async Task RunOnceAsync(CancellationToken cancellationToken) {
    using var hold = await RunPermit.EnterAsync(cancellationToken).ConfigureAwait(false);
    using var scope = _scopeFactory.CreateScope();
    var sp = scope.ServiceProvider;
    var coordinator = sp.GetRequiredService<IWorkCoordinator>();
    var serializer = sp.GetRequiredService<IEnvelopeSerializer>();
    var partitionCount = sp.GetService<WorkCoordinatorOptions>()?.PartitionCount ?? 10_000;

    var stats = await coordinator.GetPendingCoalesceGroupStatsAsync(cancellationToken).ConfigureAwait(false);
    var now = _timeProvider.GetUtcNow();

    // Fold pass FIRST: matured rows prefer folding — batching them is the whole feature.
    // Unbound/disabled strays and empty groups are skipped here; they surface via the release backstop below.
    foreach (var (groupStats, binding) in stats
        .Select(g => (Stats: g, Binding: _coalesceResolver!.GetBinding(g.Group)))
        .Where(pair => pair.Binding is not null && pair.Stats.PendingCount > 0)) {
      var quiet = now - groupStats.NewestCreatedAt >= TimeSpan.FromSeconds(binding!.SlideSeconds);
      var overdue = now - groupStats.OldestCreatedAt >= TimeSpan.FromSeconds(binding.MaxDelaySeconds);
      // #668: under sustained arrivals the slide never goes quiet, so the deadline was the
      // ONLY trigger — steady-state pending grew to arrival_rate x MaxDelaySeconds (a bulk
      // ingest accumulated 15.5k rows). A group holding a full chunk is due NOW: waiting
      // gains nothing and loses a window of backlog. The deadline remains the floor for
      // small groups; this makes folding CONTINUOUS under exactly the load composites
      // exist for.
      var full = groupStats.PendingCount >= binding.MaxBatchCount;
      if (quiet || overdue || full) {
        try {
          await _foldGroupAsync(coordinator, serializer, groupStats.Group, binding, partitionCount, cancellationToken).ConfigureAwait(false);
        } catch (OperationCanceledException) {
          throw;
        } catch (Exception ex) {
          // #668: per-group isolation. Claims exclude coalesce-pending rows by design — this
          // worker is their ONLY exit — so one group's deterministic failure (a missing
          // composite JsonTypeInfo, a transient store error) must never abort the other
          // groups' folds or the release backstop below. Logged with the group named; the
          // rows stay claim-invisible until the fold heals or the release floor frees them.
          LogFoldFailed(_logger, groupStats.Group, ex);
        }
      }
    }

    // Release backstop AFTER the fold: whatever a fold could not claim (or belongs to a group
    // nobody binds anymore) and has blown its floor ships individually — degraded, never lost.
    foreach (var group in stats.Select(groupStats => groupStats.Group)) {
      var released = await coordinator.ReleaseMaturedCoalesceAsync(group, cancellationToken).ConfigureAwait(false);
      if (released > 0) {
        LogReleasedMatured(_logger, released, group);
      }
    }
  }

  private async Task _foldGroupAsync(
      IWorkCoordinator coordinator,
      IEnvelopeSerializer serializer,
      string group,
      CoalescePolicyOptions binding,
      int partitionCount,
      CancellationToken cancellationToken) {
    while (!cancellationToken.IsCancellationRequested) {
      var singles = await coordinator.FetchPendingCoalesceAsync(group, binding.MaxBatchCount, cancellationToken).ConfigureAwait(false);
      if (singles.Count == 0) {
        break;
      }

      // A composite has ONE destination — the mint splits a mixed fetch per destination (the
      // singles' stamped Destination IS the routing strategy's GetDestination projection, so the
      // key preserves same-key ⇔ same-destination) and invokes the binding's family factory once
      // per plan. The fetch is already bounded by MaxBatchCount; passing it as the count cap
      // documents the bound at the splitter.
      var plans = _compositeFactory.Create(new CompositeMintRequest<OutboxMessage> {
        Constituents = singles,
        // Destination AND scope. A composite carries ONE hop scope, so folding two scopes into one
        // bundle could only stamp it with one of them -- shipping one tenant's event under another
        // tenant's authority. Note the destination is now read from the constituents rather than
        // from GroupKey, which this split would otherwise corrupt.
        GroupKey = CompositeGroupKey.FromKey<OutboxMessage>(m => $"{m.Destination}|{_scopeKey(m)}"),
        MaxConstituentsPerComposite = binding.MaxBatchCount,
        // And by size: an audit single carries the original message's body, so a count cap alone let 500 large
        // singles become one message no broker accepts
        MaxBytesPerComposite = binding.MaxBatchBytes,
        ConstituentSizeBytes = static m => m.Envelope.Payload.GetRawText().Length,
        BuildComposite = batch => (binding.CompositeFactory ?? BuildDefaultComposite)(new CoalesceFoldBatch {
          Group = group,
          Singles = batch.Constituents,
          Atomicity = binding.Atomicity
        }),
      });

      foreach (var plan in plans) {
        // Scope-uniform and destination-uniform by construction (see GroupKey), so any constituent
        // answers for the bundle.
        var first = plan.Constituents[0];
        // Priority step 1: the composite carries a number folded from its members, per the binding's rule.
        var priority = FoldPriority(binding, new CoalesceFoldBatch {
          Group = group,
          Singles = plan.Constituents,
          Atomicity = binding.Atomicity
        });
        var compositeMessage = _buildCompositeOutboxMessage(
          serializer, plan.Composite, first.Destination, _scopeOf(first), priority);

        await coordinator.CompleteCoalesceFoldAsync(
          [.. plan.Constituents.Select(m => m.MessageId)],
          [compositeMessage],
          partitionCount,
          cancellationToken).ConfigureAwait(false);

        LogFolded(_logger, plan.Constituents.Count, group, compositeMessage.MessageId);
      }

      if (singles.Count < binding.MaxBatchCount) {
        break;  // the group has drained below one chunk
      }
    }
  }

  /// <summary>
  /// The default composite factory: the generic raw-carry <see cref="CoalescedEventsComposite"/>
  /// carrying each single's stored payload, wire type name, ORIGINAL message id, stream, and position in this
  /// service's commit lane (#1628).
  /// </summary>
  /// <param name="batch">The fold batch.</param>
  /// <returns>The built composite.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamResolutionParityTests.cs:StoredStream_IsTheStreamTheProducerStoredItOnAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoalescedChildOriginSequenceTests.cs:BuildDefaultComposite_CarriesEachSinglesCommitSequenceInFoldOrderAsync</tests>
  public static CompositeEventBase BuildDefaultComposite(CoalesceFoldBatch batch) {
    ArgumentNullException.ThrowIfNull(batch);
    return new CoalescedEventsComposite {
      StreamId = TrackedGuid.New(),
      Atomicity = batch.Atomicity,
      InnerPayloads = [.. batch.Singles.Select(m => m.Envelope.Payload)],
      InnerTypeNames = [.. batch.Singles.Select(m => m.MessageType)],
      InnerEventIds = [.. batch.Singles.Select(m => m.MessageId)],
      // #596: each single's OWN stream rides the wire, so the receiver's expansion restores
      // per-stream identity instead of collapsing every child onto the composite's stream.
      InnerStreamIds = [.. batch.Singles.Select(m => m.StreamId ?? Guid.Empty)],
      // #1628: each single's position in this service's commit lane rides the wire, so each child carries the
      // sequence a direct delivery of its single would, not the composite's (zero: a composite is never event-stored).
      InnerCommitSequences = [.. batch.Singles.Select(m => m.SourceCommitSequence)],
      // #2800: and each single's stream version, so a child of a single folded before its stamp still has a position.
      InnerStreamVersions = [.. batch.Singles.Select(m => m.SourceStreamVersion)],
      // #2832: and each single's derivation fingerprint, read from its stored envelope, so its child is compared like a
      // direct delivery at every receiver: a repeat is silent, another emission under its id is refused.
      InnerDerivationFingerprints = [.. batch.Singles.Select(m => m.Envelope.DerivationFingerprint)],
      // #3372: and the version each single's payload was written as.
      InnerContracts = MessageContractStamp.ListOf(batch.Singles.Select(m => m.Envelope.Contract))
    };
  }

  /// <summary>
  /// The number a minted composite carries, folded from its members by the binding's
  /// <see cref="CoalescePolicyOptions.PriorityFold"/>: the most urgent member by default (the rule the claim
  /// folds a stream with), the least urgent, or the binding's own <see cref="CoalescePolicyOptions.PriorityFor"/>
  /// callback. A Manual binding without a callback leaves the composite undeclared, so the consumer's rules
  /// classify it; the worker never invents a band. The members were declared through the producer hooks when
  /// they were produced, so the fold is a function of their numbers and consults no hook of its own.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#composites</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_DefaultFold_CompositeCarriesTheMostUrgentMemberAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_LeastUrgentFold_CompositeCarriesTheLeastUrgentMemberAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_ManualFold_CompositeCarriesTheBindingsNumberAsync</tests>
  internal static int FoldPriority(CoalescePolicyOptions binding, CoalesceFoldBatch batch) {
    ArgumentNullException.ThrowIfNull(binding);
    ArgumentNullException.ThrowIfNull(batch);
    return binding.PriorityFold switch {
      CompositePriorityFold.LeastUrgent => WorkPriority.LeastUrgent(batch.Singles),
      CompositePriorityFold.Manual => binding.PriorityFor?.Invoke(batch) ?? WorkPriority.UNDECLARED,
      _ => WorkPriority.MostUrgent(batch.Singles),
    };
  }

  private OutboxMessage _buildCompositeOutboxMessage(
      IEnvelopeSerializer serializer,
      CompositeEventBase composite,
      string? destination,
      ScopeDelta? scope,
      int priority) {
    // QueuedAt is the time the composite is written to the outbox, as for every other outbox copy (#1557).
    var queuedAt = _timeProvider.GetUtcNow();
    var envelope = new MessageEnvelope<CompositeEventBase> {
      Priority = priority,
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = (CompositeEventBase)AutoPopulatePopulatorRegistry.PopulateQueued(composite, queuedAt),
      Hops = [
        new MessageHop {
          ServiceInstance = _instanceProvider.ToInfoOrUnknown(),
          Type = HopType.Current,
          Timestamp = queuedAt,
          // The folded singles' scope, carried forward. The consumer's fan-out derives every
          // child's scope from this hop and PERSISTS it, so an unscoped bundle leaves behind
          // children that no later read can repair.
          Scope = scope
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox }
    };

    // The outbox's composite seam: typed → MessageEnvelope<JsonElement> + payload-derived wire
    // type names (the runtime composite type, not CompositeEventBase — the serializer resolves
    // the payload's concrete JsonTypeInfo, so binding-supplied composites ride source-gen too).
    var serialized = serializer.SerializeEnvelope(envelope);

    return new OutboxMessage {
      MessageId = envelope.MessageId.Value,
      Destination = destination,
      Envelope = serialized.JsonEnvelope,
      Metadata = new EnvelopeMetadata {
        MessageId = envelope.MessageId,
        Hops = envelope.CopyHops(),
        Contract = serialized.JsonEnvelope.Contract,
      },
      EnvelopeType = serialized.EnvelopeType,
      StreamId = composite.StreamId,
      // Transport-only: event singles were already event-stored at their own mint; the
      // composite must not re-enter the event store. CoalesceGroup stays null BY DESIGN —
      // the composite ships immediately, never back into the pool it just drained.
      IsEvent = false,
      MessageType = serialized.MessageType,
      Priority = priority
    };
  }

  private IReadOnlyList<string> _enabledGroups() =>
    _coalesceResolver is null
      ? []
      : [.. _coalesceResolver.EnabledGroups];

  private TimeSpan _computeTickInterval() {
    // min(SlideSeconds)/3, floor 1s: three chances to observe a quiet window before it could
    // have elapsed, without hot-polling.
    var minSlide = int.MaxValue;
    foreach (var group in _enabledGroups()) {
      var binding = _coalesceResolver!.GetBinding(group);
      if (binding is not null && binding.SlideSeconds < minSlide) {
        minSlide = binding.SlideSeconds;
      }
    }
    var seconds = minSlide == int.MaxValue ? 5 : Math.Max(1, minSlide / 3);
    return TimeSpan.FromSeconds(seconds);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "CoalesceShipWorker started; enabled groups: {Groups}")]
  static partial void LogStarted(ILogger logger, string groups);

  [LoggerMessage(EventId = 2, Level = LogLevel.Debug,
    Message = "CoalesceShipWorker parked: no enabled coalesce bindings in this host")]
  static partial void LogParkedNoBindings(ILogger logger);

  [LoggerMessage(EventId = 7, Level = LogLevel.Error,
    Message = "CoalesceShipWorker fold failed for group '{Group}' — other groups and the release backstop still ran; "
            + "the group's rows remain claim-invisible until the fold heals or the release floor frees them")]
  static partial void LogFoldFailed(ILogger logger, string group, Exception ex);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Released {Count} matured coalesce-pending singles for group '{Group}' to individual shipping (deadline degrade — the fold did not get to them in time)")]
  static partial void LogReleasedMatured(ILogger logger, int count, string group);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Folded {Count} pending singles of group '{Group}' into composite {CompositeMessageId}")]
  static partial void LogFolded(ILogger logger, int count, string group, Guid compositeMessageId);

  [LoggerMessage(EventId = 5, Level = LogLevel.Error,
    Message = "CoalesceShipWorker tick failed; will retry next tick")]
  static partial void LogTickFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 6, Level = LogLevel.Error,
    Message = "CoalesceShipWorker startup recovery release failed; per-tick backstop will retry")]
  static partial void LogRecoveryFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 8, Level = LogLevel.Warning,
    Message = "CoalesceShipWorker tick hit transient database failure ({Reason}, SQLSTATE {SqlState}); will retry next tick")]
  static partial void LogTickTransientFailed(ILogger logger, Exception ex, string reason, string sqlState);

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "CoalesceShipWorker startup recovery hit transient database failure ({Reason}, SQLSTATE {SqlState}); per-tick backstop will retry")]
  static partial void LogRecoveryTransientFailed(ILogger logger, Exception ex, string reason, string sqlState);
  /// <summary>The scope carried by a pending single, or null when it had none.</summary>
  private static ScopeDelta? _scopeOf(OutboxMessage message) =>
    message.Metadata.Hops.Count > 0 ? message.Metadata.Hops[0].Scope : null;

  /// <summary>
  /// Stable grouping key for a single's scope, so a fold never spans two of them.
  /// </summary>
  /// <remarks>
  /// Compares the RESOLVED scope values rather than the delta itself: two deltas can be structurally
  /// different and still resolve to the same authority, and splitting those apart would fragment
  /// folds for no benefit.
  /// </remarks>
  private static string _scopeKey(OutboxMessage message) {
    var scope = _scopeOf(message)?.ApplyTo(null).Scope;
    return scope is null
      ? string.Empty
      : $"{scope.TenantId}|{scope.UserId}|{scope.CustomerId}|{scope.OrganizationId}";
  }
}
