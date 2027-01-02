// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Workers;

/// <summary>
/// Stream-integrity Phase S: the startup subscription-expansion reconciler. Diffs this service's
/// consumed event types (its consumer registry, #2058) against the persisted consumed-type registry. FIRST boot baselines
/// the whole catalog (nothing existed to miss). A type appearing on a LATER boot is an EXPANSION —
/// history exists this service never received — recorded as Pending and, when
/// <see cref="StreamIntegrityOptions.BackfillOnSubscriptionGrowth"/> (default true), queued for the PACED backfill
/// (<see cref="SubscriptionBackfillWorker"/>, #2092): one backfill per type, for its known domain owner (#2032) or for a
/// broadcast where no owner is usable, walked in bounded windows of STATE-ONLY redelivery; bundles build state without
/// re-firing triggers, and duplicate sources converge by event-id identity. Nothing is sent from here: asking every
/// owner for the whole history of every type at once was a flood. Disabled = expansions stay Pending (the audit
/// surface). Runs once when it starts at Accept commands, and again when a message teaches this process a new name of an event
/// (#3375): what was lost under the name before was compared by no audit, and is asked for then and not at the next start.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/SubscriptionExpansionWorkerTests.cs</tests>
public sealed partial class SubscriptionExpansionWorker(
  IServiceScopeFactory scopeFactory,
  IOptions<StreamIntegrityOptions> options,
  ILogger<SubscriptionExpansionWorker> logger) : BackgroundService {
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly StreamIntegrityOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly ILogger<SubscriptionExpansionWorker> _logger = ArgumentGuard.NotNull(logger);

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    // Followed before the first pass, so a name learned during it has a pass of its own.
    using var wakes = new Whizbang.Core.Async.WakeSet(TimeProvider.System, stoppingToken);
    wakes.Add(_nameLearned);
    LearnedMessageNames.Registered.NewNameLearned += _nameLearned.Set;
    try {
      do {
        await _passAsync(stoppingToken).ConfigureAwait(false);
      } while (!(await wakes.WaitAsync().ConfigureAwait(false)).IsStopped);
    } finally {
      LearnedMessageNames.Registered.NewNameLearned -= _nameLearned.Set;
    }
  }

  private readonly Whizbang.Core.Async.WakeSignal _nameLearned = new();

  private async Task _passAsync(CancellationToken stoppingToken) {
    try {
      await RunOnceAsync(stoppingToken).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      // shutdown: nothing to do
    } catch (Exception ex) {
      // Non-fatal: the expansion stays recorded (or re-detects next boot); the audit phases
      // surface anything left pending.
      LogError(_logger, ex);
    }
  }

  /// <summary>One reconciliation pass: baseline, or detect expansions and request their backfill.</summary>
  public async Task RunOnceAsync(CancellationToken cancellationToken) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var coordinator = services.GetService<IWorkCoordinator>();
    if (coordinator is null) {
      return;   // schema-only / diagnostic hosts: nothing to reconcile with.
    }

    // The consumed event types (#2058): what the consumer registry says this service consumes, receptors included, not
    // the perspective event list, which is empty for a service with no perspectives.
    // The registry keys on the no-assembly CLR name (persisted rows predate any form change and
    // must not re-baseline), but the ORIGIN matches redelivery types against event_type in the
    // assembly-qualified WIRE form — so the outgoing request maps through this table.
    // A type moved to another assembly has one CLR name and a wire form for each.
    // The renamed types are read once for the whole pass. A name learned while the registry is read below would otherwise
    // be among the renames and have no wire form here: registered as asked for, and never asked for. Learned during a pass,
    // it is in none of it, and the pass its own signal wakes asks for it.
    var renamed = RenamedTypeAssociations.From(services.GetService<IMessageTypeCatalog>());
    var wireByClrName = ConsumedMessageTypes.EventTypeNames(services, renamed).ToLookup(TypeNameFormatter.GetFullName, StringComparer.Ordinal);
    var catalogTypes = wireByClrName.Select(wires => wires.Key).ToList();
    if (catalogTypes.Count == 0) {
      return;
    }

    var registered = await coordinator.GetConsumedTypeRegistrationsAsync(cancellationToken).ConfigureAwait(false);
    if (registered.Count == 0) {
      // FIRST boot: the whole catalog baselines — nothing existed before this service to miss.
      await coordinator.RegisterConsumedTypesAsync(catalogTypes, asBaseline: true, cancellationToken).ConfigureAwait(false);
      LogBaselined(_logger, catalogTypes.Count);
      return;
    }

    // A new name that waits to be asked for is as new as one that isn't registered.
    var settled = registered.Where(static r => r.Status != ConsumedTypeBackfillStatus.RenamePending).ToList();
    var registeredNames = settled.Select(r => r.EventType).ToHashSet(StringComparer.Ordinal);
    var newNames = await _reconcileRenamesAsync(coordinator, settled, registeredNames,
      renamed.Where(type => wireByClrName.Contains(TypeNameFormatter.GetFullName(type.CurrentName))), cancellationToken).ConfigureAwait(false);
    await _askForNewNamesAsync(coordinator, newNames, wireByClrName, services.GetService<Observability.StreamIntegrityMetrics>(), cancellationToken).ConfigureAwait(false);
    var expansions = catalogTypes.Where(t => !registeredNames.Contains(t)).ToList();
    if (expansions.Count > 0) {
      await coordinator.RegisterConsumedTypesAsync(expansions, asBaseline: false, cancellationToken).ConfigureAwait(false);
      LogExpansionDetected(_logger, expansions.Count, string.Join(", ", expansions));
    }

    // Everything still Pending: the expansions just registered PLUS any prior boot's leftovers
    // (backfill disabled then, or the request failed) — retry semantics across restarts for free.
    var pending = (await coordinator.GetConsumedTypeRegistrationsAsync(cancellationToken).ConfigureAwait(false))
      .Where(r => r.Status == ConsumedTypeBackfillStatus.Pending)
      .Select(r => r.EventType)
      .ToList();
    if (pending.Count == 0) {
      return;
    }

    // Gated on BOTH the dedicated flag and RepairMode. Every other repair emitter honors
    // RepairMode, and the diagnostics recommend ReportOnly by name to stop repair traffic; a path
    // that ignored it left an operator following that advice watching the traffic continue. A
    // package upgrade changes the consumed-type catalog, so this fires on every service at once
    // from a version bump alone — which is how it became a storm rather than a one-off repair.
    if (!SubscriptionBackfillGate.ShouldRequestBackfill(
          _options.BackfillOnSubscriptionGrowth, _options.RepairMode)) {
      // Recorded, not repaired — the audit reports "pending backfill", never silent divergence.
      LogBackfillDisabled(_logger, pending.Count);
      return;
    }

    // A pending name with no catalog entry (type since removed) passes through unchanged:
    // an unmatched name at the origin is a no-op, same as today.
    var pendingWireForms = pending.SelectMany(p => wireByClrName[p].DefaultIfEmpty(p)).ToList();
    await _enqueueBackfillsAsync(coordinator, pendingWireForms, cancellationToken).ConfigureAwait(false);
    await coordinator.MarkConsumedTypeBackfillRequestedAsync(pending, cancellationToken).ConfigureAwait(false);
    services.GetService<Observability.StreamIntegrityMetrics>()?.BackfillsRequested.Add(pending.Count);
    LogBackfillRequested(_logger, pending.Count);
  }

  /// <summary>
  /// A renamed event is one type under several names. When a former name is registered and the current one is not, this
  /// service consumed the event all along, so the current name joins <paramref name="registeredNames"/> and is no expansion;
  /// neither is a name learned from a message. Both are returned, for <see cref="_askForNewNamesAsync"/>. Any other former name
  /// that is not registered stays an expansion: events stored under it were never asked for.
  /// </summary>
  /// <remarks>
  /// A release before this one registered the current name as an expansion, and its receive gate dropped what was still
  /// sent under the former name while the audit's seal moved past it. That leaves the current name registered after the
  /// former one and not as a baseline, so the former name is asked for once more.
  /// </remarks>
  private async Task<List<string>> _reconcileRenamesAsync(
      IWorkCoordinator coordinator, IReadOnlyList<ConsumedTypeRegistration> registered, HashSet<string> registeredNames,
      IEnumerable<RenamedMessageType> renamed, CancellationToken cancellationToken) {
    var byName = registered.ToDictionary(r => r.EventType, StringComparer.Ordinal);
    var newNames = new List<string>();
    foreach (var type in renamed) {
      var current = TypeNameFormatter.GetFullName(type.CurrentName);
      var formers = type.FormerNames.Select(TypeNameFormatter.GetFullName).Where(byName.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
      if (formers.Count > 0 || byName.ContainsKey(current)) {
        var learned = type.FormerNames.Where(static name => LearnedMessageNames.Registered.Find(name) is not null);
        newNames.AddRange(learned.Select(TypeNameFormatter.GetFullName).Where(registeredNames.Add));
      }
      if (!byName.TryGetValue(current, out var now)) {
        if (formers.Count > 0 && registeredNames.Add(current)) {
          newNames.Add(current);
          LogRenamed(_logger, formers[0], current);
        }
        continue;
      }
      foreach (var former in formers.Where(former => _lostUnderFormerName(byName[former], now))) {
        await coordinator.RequeueConsumedTypeBackfillAsync(former, now.FirstSeenAt!.Value, cancellationToken).ConfigureAwait(false);
        LogRenamedEarlier(_logger, former, current);
      }
    }
    return newNames;
  }

  /// <summary>
  /// Asks for what was sent under each new name of an event this service already consumed (#3375). Its sender can have been
  /// deployed with the rename first: what was lost then, before this service knew the name, was compared by no audit, and the
  /// seal moved past it. Only events under the new name are asked for, which are those since the rename. The name is a baseline
  /// once it was asked for, so the former name's history is not asked for again; until then it is registered as waiting, and each
  /// pass tries again. Asked for first and registered second, a stop in between asks twice and never not at all. Every instance
  /// does this for what it learned: the store keeps one request of each name and owner, whoever asks.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-renamed-event</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceRenamedEventTests.cs:EventsLostBeforeTheirNewNameWasKnown_AreAskedForOnceItIsKnownAsync</tests>
  private async Task _askForNewNamesAsync(
      IWorkCoordinator coordinator, List<string> newNames, ILookup<string, string> wireByClrName, Observability.StreamIntegrityMetrics? metrics,
      CancellationToken cancellationToken) {
    if (newNames.Count == 0) {
      return;
    }
    if (!SubscriptionBackfillGate.ShouldRequestBackfill(_options.BackfillOnSubscriptionGrowth, _options.RepairMode)) {
      await coordinator.RegisterRenamedConsumedTypesAsync(newNames, areAskedFor: false, cancellationToken).ConfigureAwait(false);
      LogBackfillDisabled(_logger, newNames.Count);
      return;
    }
    // A type that only represents a message is sent by nobody under its own name.
    var standIns = MessageRepresentations.Registered.GetAll().Select(static r => TypeNameFormatter.Format(r.Type)).ToHashSet(StringComparer.Ordinal);
    var wireForms = newNames.SelectMany(name => wireByClrName[name]).Where(wire => !standIns.Contains(wire)).ToList();
    await _enqueueBackfillsAsync(coordinator, wireForms, cancellationToken, exceptOwn: true).ConfigureAwait(false);
    await coordinator.RegisterRenamedConsumedTypesAsync(newNames, areAskedFor: true, cancellationToken).ConfigureAwait(false);
    metrics?.BackfillsRequested.Add(newNames.Count);
  }

  private static bool _lostUnderFormerName(ConsumedTypeRegistration former, ConsumedTypeRegistration current) =>
    current.Status != ConsumedTypeBackfillStatus.Baseline
    && former.Status != ConsumedTypeBackfillStatus.Pending
    && former.FirstSeenAt < current.FirstSeenAt
    && !(former.BackfillRequestedAt >= current.FirstSeenAt);

  /// <summary>
  /// #2092: queues one paced backfill per pending type, nothing sent here. #2032: a type whose domain owner is known from
  /// the ownership map, with a request address, is queued for that owner; a type with no usable owner is queued for a
  /// broadcast (the empty owner id). The paced worker then walks each type in bounded windows.
  /// </summary>
  private static async Task _enqueueBackfillsAsync(
      IWorkCoordinator coordinator, List<string> pendingTypes, CancellationToken cancellationToken, bool exceptOwn = false) {
    var ownership = new IntegrityDomainOwnership(
      await coordinator.GetIntegrityDomainClaimsAsync(cancellationToken).ConfigureAwait(false));
    var self = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    var seeds = new List<SubscriptionBackfillSeed>(pendingTypes.Count);
    foreach (var type in pendingTypes) {
      var owner = ownership.FindOwner(type);
      if (exceptOwn && owner is not null && owner.OwnerServiceId == self) {
        continue;   // what this service wrote it has
      }
      if (owner is not null && owner.OwnerServiceId != self && !string.IsNullOrEmpty(owner.RequestTopic)) {
        seeds.Add(new SubscriptionBackfillSeed(owner.OwnerServiceId, owner.OwnerServiceName, type));
      } else {
        seeds.Add(new SubscriptionBackfillSeed(Guid.Empty, string.Empty, type));
      }
    }
    await coordinator.EnqueueSubscriptionBackfillsAsync(seeds, cancellationToken).ConfigureAwait(false);
  }

  [LoggerMessage(EventId = 70, Level = LogLevel.Information,
    Message = "Consumed-type registry baselined with {TypeCount} type(s) (first boot — no backfill)")]
  static partial void LogBaselined(ILogger logger, int typeCount);

  [LoggerMessage(EventId = 71, Level = LogLevel.Warning,
    Message = "Subscription expansion detected: {ExpansionCount} new consumed type(s) [{Types}] — history exists this service never received")]
  static partial void LogExpansionDetected(ILogger logger, int expansionCount, string types);

  [LoggerMessage(EventId = 72, Level = LogLevel.Information,
    Message = "Backfill queued for {PendingCount} expanded type(s): the paced backfill asks each owner, or broadcasts where no owner is known, in bounded windows")]
  static partial void LogBackfillRequested(ILogger logger, int pendingCount);

  [LoggerMessage(EventId = 73, Level = LogLevel.Warning,
    Message = "Backfill disabled — {PendingCount} expanded type(s) stay PENDING (audit surface)")]
  static partial void LogBackfillDisabled(ILogger logger, int pendingCount);

  [LoggerMessage(EventId = 76, Level = LogLevel.Information,
    Message = "Consumed type {FormerName} was renamed to {CurrentName}: its registration carries over, and only what was sent under the new name is asked for")]
  static partial void LogRenamed(ILogger logger, string formerName, string currentName);

  [LoggerMessage(EventId = 77, Level = LogLevel.Warning,
    Message = "Consumed type {CurrentName} was renamed from {FormerName} on an earlier release, which did not receive events sent under the former name; its history is asked for once more")]
  static partial void LogRenamedEarlier(ILogger logger, string formerName, string currentName);

  [LoggerMessage(EventId = 75, Level = LogLevel.Error,
    Message = "Subscription-expansion reconciliation failed; expansions re-detect next boot")]
  static partial void LogError(ILogger logger, Exception exception);
}
