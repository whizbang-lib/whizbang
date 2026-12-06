// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Workers;

/// <summary>
/// The elected partition assigner (#1254): one instance, chosen through the role election, decides which instances
/// are live and publishes the partition assignment every claimer uses, instead of each claimer ranking the peers it
/// believes are alive.
/// </summary>
/// <remarks>
/// <para>
/// Every instance runs this worker and votes for <see cref="PartitionAssignerOptions.ROLE"/>; the holder leads. Each
/// tick of its tenure, one per role renewal interval, it reads the registered instances with the database's one liveness
/// rule's answer for each (<see cref="PartitionAssigner.IsLive"/>, #2027). It publishes when that changes the membership (an
/// alive-lock gained or lost, a heartbeat gone stale or fresh) and the change has settled
/// (<see cref="PartitionAssignerOptions.SettleWindow"/>), when its tenure has not published yet, and on the slow
/// backstop cadence; otherwise it renews the published assignment's lease while it holds its alive-lock. Its heartbeat
/// renews the lease as well, so the lease runs out exactly when the assigner stops being seen.
/// </para>
/// <para>
/// What it publishes is a <see cref="PartitionMap"/> (#2558), changed from the published one as little as balance
/// allows: a join takes about 1/(N+1) of the partitions evenly from the members, a leave spreads its share evenly over
/// the rest, and nothing else moves. A tenure starts from the map already published, whoever published it, so a
/// failover alone moves nothing. Only instances whose startup reports ready are candidates
/// (<c>wh_partition_assignment_candidates</c>, #1638), so a joining instance is given partitions only once it can claim
/// them.
/// </para>
/// <para>
/// Every publish is fenced by the role epoch, and a refused publish, a lost role or a drain request ends the tenure.
/// The assignment it leaves behind stays valid until its lease runs out, and claimers fall back to ranking themselves
/// after that, so a gap between assigners never stops a claim.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/partition-assignment</docs>
/// <tests>tests/Whizbang.Partitioning.Tests/PartitionAssignerWorkerTests.cs:Tick_TheFirstOfATenure_PublishesTheLiveMembersAsync</tests>
/// <tests>tests/Whizbang.Partitioning.Tests/PartitionAssignerWorkerTests.cs:Tick_KJoinsInsideTheSettleWindow_PublishOnceAsync</tests>
/// <tests>tests/Whizbang.Partitioning.Tests/PartitionAssignerWorkerTests.cs:Tick_ANewTenure_StartsFromThePublishedMap_SoItMovesNothingAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignerWorkerPostgresTests.cs:AJoiningInstance_GetsPartitions_OnlyOnceItsStartupReportsReadyAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignerWorkerPostgresTests.cs:TwoInstances_OneIsElected_AndPublishesBothAsync</tests>
public sealed partial class PartitionAssignerWorker : BackgroundService {
  private readonly IDutyElector _elector;
  private readonly IPartitionAssignmentStore _store;
  private readonly IInstanceConnectionModeSource _aliveLock;
  private readonly IServiceInstanceProvider _instance;
  private readonly PartitionAssignerOptions _options;
  private readonly RoleAssignmentOptions _roleOptions;
  private readonly ILogger<PartitionAssignerWorker> _logger;
  private readonly TimeProvider _time;
  private PartitionAssignment? _published;
  private long _publishedAtTimestamp;
  // #2555: whether this tenure has seen the service's ownership-by-map switch on; it is one-way, so it is asked for no more.
  private bool _ownershipByMapOn;
  private const string OWNERSHIP_BY_MAP_OPEN = "open";
  private const string OWNERSHIP_BY_MAP_OPENED = "opened";
  // The tenure's role epoch; zero when this instance is not the assigner (role epochs start at 1).
  private long _epoch;
  // #2558: the map this tenure changes incrementally: the published one when the tenure began, then each it publishes.
  // Null until the tenure's first tick reads it. Read and written only by the tenure's ticks, which run one at a time.
  private PartitionMap? _map;
  // #2558: when (by this clock's timestamp) the members were first seen to differ from the published ones; null while
  // they match. The settle window runs from here.
  private long? _unsettledSince;

  /// <summary>Creates the worker.</summary>
  /// <param name="elector">The role election.</param>
  /// <param name="store">The assignment store.</param>
  /// <param name="aliveLock">This instance's connection mode and alive-lock, whose tick renews the assignment's lease.</param>
  /// <param name="instance">This instance's identity.</param>
  /// <param name="options">The assigner's options.</param>
  /// <param name="roleOptions">The role election's options: whether the role is managed, and its renew interval.</param>
  /// <param name="logger">Logger.</param>
  /// <param name="timeProvider">The clock; the system clock by default.</param>
  public PartitionAssignerWorker(
      IDutyElector elector,
      IPartitionAssignmentStore store,
      IInstanceConnectionModeSource aliveLock,
      IServiceInstanceProvider instance,
      IOptions<PartitionAssignerOptions> options,
      IOptions<RoleAssignmentOptions> roleOptions,
      ILogger<PartitionAssignerWorker> logger,
      TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(elector);
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(aliveLock);
    ArgumentNullException.ThrowIfNull(instance);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(roleOptions);
    ArgumentNullException.ThrowIfNull(logger);
    _elector = elector;
    _store = store;
    _aliveLock = aliveLock;
    _instance = instance;
    _options = options.Value;
    _roleOptions = roleOptions.Value;
    _logger = logger;
    _time = timeProvider ?? TimeProvider.System;
  }

  /// <summary>Whether this instance is the assigner now.</summary>
  public bool IsAssigner => Interlocked.Read(ref _epoch) > 0;

  /// <summary>The role epoch of this instance's tenure as assigner, or null when it is not the assigner.</summary>
  public long? Epoch => Interlocked.Read(ref _epoch) is var epoch and > 0 ? epoch : null;

  /// <summary>What this instance last published as assigner, or null.</summary>
  public PartitionAssignment? LastPublished => Volatile.Read(ref _published);

  /// <summary>Raised when this instance becomes the assigner, with its role epoch. Must not block.</summary>
  public event Action<long>? OnBecameAssigner;

  /// <summary>Raised when this instance's tenure as assigner ends, with the epoch it held. Must not block.</summary>
  public event Action<long>? OnStoppedAssigning;

  /// <summary>Raised after every evaluation of a tenure, whether or not it published. Must not block.</summary>
  public event Action<PartitionAssignerEvaluation>? OnEvaluated;

  /// <summary>Raised after each publish, with the assignment as the store recorded it. Must not block.</summary>
  public event Action<PartitionAssignment>? OnPublished;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (!_roleOptions.Manages(PartitionAssignerOptions.ROLE)) {
      return;
    }
    _options.Validate();
    while (!stoppingToken.IsCancellationRequested) {
      try {
        var attempt = await _elector.TryAcquireAsync(PartitionAssignerOptions.ROLE, stoppingToken).ConfigureAwait(false);
        if (attempt.Grant is { } grant) {
          await _leadAsync(grant, stoppingToken).ConfigureAwait(false);
        }
      } catch (Exception ex) {
        // A failed vote or tenure is reported and the worker votes again; it never stops the host. A vote cut short by
        // shutdown lands here too, and the loop then ends on the stopping token.
        LogIterationFailed(_logger, ex);
      }
      await _pauseAsync(stoppingToken).ConfigureAwait(false);
    }
  }

  /// <summary>One renewal interval, or less when the host stops; never throws.</summary>
  private async Task _pauseAsync(CancellationToken stoppingToken) =>
    await Task.Delay(_roleOptions.RenewInterval, _time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

  private async Task _leadAsync(IDutyGrant grant, CancellationToken stoppingToken) {
    await using (grant.ConfigureAwait(false)) {
      if (grant.Epoch is not { } epoch) {
        // Without an epoch nothing can be fenced, so this elector cannot host the assigner.
        LogNoEpoch(_logger);
        return;
      }
      _begin(epoch);
      try {
        while (!stoppingToken.IsCancellationRequested && await _tickOrKeepAsync(grant, stoppingToken).ConfigureAwait(false)) {
          await _pauseAsync(stoppingToken).ConfigureAwait(false);
          if (!await grant.VerifyStillHeldAsync(stoppingToken).ConfigureAwait(false) || grant.DrainRequested) {
            break;
          }
        }
      } finally {
        _end(epoch);
      }
    }
  }

  /// <summary>A failed tick is logged and the tenure goes on: a transient read error is no reason to give the role back.</summary>
  private async Task<bool> _tickOrKeepAsync(IDutyGrant grant, CancellationToken stoppingToken) {
    try {
      return await TickAsync(grant, stoppingToken).ConfigureAwait(false);
    } catch (Exception ex) {
      // A tick cut short by shutdown lands here too; the tenure loop then ends on the stopping token.
      LogTickFailed(_logger, ex);
      return true;
    }
  }

  /// <summary>
  /// One evaluation of a tenure: read the candidates and the published map, judge them, publish when that calls for it
  /// (or when the map this tenure published is no longer the published one, #2873), and otherwise renew the lease while
  /// the alive-lock is held. Returns false when the tenure has ended (the fence refused the publish).
  /// </summary>
  /// <tests>tests/Whizbang.Partitioning.Tests/PartitionAssignerWorkerTests.cs:Tick_WhenThePublishedMapIsGone_PublishesItAgainAtOnce_AndAsksForTheSwitchAgainAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignerWorkerPostgresTests.cs:ALoneAssigner_WhoseMapIsRemovedUnderIt_PublishesItAgainOnItsNextTick_AndOwnsEveryPartitionAgainAsync</tests>
  /// <param name="grant">The tenure's grant; its epoch fences the publish.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Whether the tenure continues.</returns>
  internal async Task<bool> TickAsync(IDutyGrant grant, CancellationToken cancellationToken) {
    var epoch = grant.Epoch ?? throw new InvalidOperationException("A tenure needs an epoch.");
    if (Epoch != epoch) {
      _begin(epoch);
    }
    var self = _instance.InstanceId;
    var candidates = await _store.ReadCandidatesAsync(cancellationToken).ConfigureAwait(false);
    var members = PartitionAssigner.LiveMembers(candidates, self);
    // #2558: a tenure continues from the published map, whoever published it, so a failover alone moves nothing.
    var stored = (await _store.ReadAsync(cancellationToken).ConfigureAwait(false))?.Assignment;
    _map ??= PartitionMap.FromPublished(stored);
    var published = LastPublished;
    if (published is not null && (stored is null || stored.Epoch != published.Epoch || stored.Revision != published.Revision)) {
      // #2873: the map this tenure published is gone or was replaced (the service's tables reset under it, say). Every
      // claimer waits for a valid map, so it is published again now, not at the next membership change or backstop; the
      // switch may have gone with it, so it is asked for again. A newer epoch's map means a deposed tenure, whose publish
      // the role epoch refuses.
      LogPublishedMapGone(_logger, published.Epoch, published.Revision);
      published = null;
      Volatile.Write(ref _published, null);
      Volatile.Write(ref _ownershipByMapOn, false);
    }
    var sincePublished = published is null ? TimeSpan.MaxValue : _time.GetElapsedTime(Volatile.Read(ref _publishedAtTimestamp));
    var evaluation = PartitionAssigner.Evaluate(members, published, epoch, sincePublished, _unsettledFor(members, published), _options);

    if (evaluation.Publishes) {
      var map = _map.Rebalance(members);
      var assignment = await _store.PublishAsync(
        PartitionAssignerOptions.ROLE, self, epoch, map, _options.AssignmentLease, _options.HandoverDeadline,
        cancellationToken).ConfigureAwait(false);
      if (assignment is null) {
        LogFenced(_logger, epoch);
        _raiseEvaluated(evaluation);
        return false;
      }
      var moved = _map.MovesTo(map);
      _map = map;
      _unsettledSince = null;
      Volatile.Write(ref _published, assignment);
      Volatile.Write(ref _publishedAtTimestamp, _time.GetTimestamp());
      LogPublished(_logger, assignment.Epoch, assignment.Revision, assignment.Members.Count, moved, evaluation.Reason);
      OnPublished?.Invoke(assignment);
    } else if (_aliveLock.IsAliveLockHeld) {
      // The alive-lock is this assigner's liveness, so its tick renews the lease; the heartbeat renews it as well.
      _ = await _store.RenewAsync(self, epoch, cancellationToken).ConfigureAwait(false);
    }
    if (!await _openOwnershipByMapAsync(self, epoch, cancellationToken).ConfigureAwait(false)
        || !await _completeExpiredHandoversAsync(self, epoch, cancellationToken).ConfigureAwait(false)) {
      LogFenced(_logger, epoch);
      _raiseEvaluated(evaluation);
      return false;
    }
    _raiseEvaluated(evaluation);
    return true;
  }

  /// <summary>
  /// #2557: once the service owns by map, every tick completes the handovers past their deadline, so a partition whose
  /// old owner is stuck or cut off moves after the deadline whether or not anything else changed. Returns false when the
  /// fence refused the request (the tenure has ended).
  /// </summary>
  private async Task<bool> _completeExpiredHandoversAsync(Guid self, long epoch, CancellationToken cancellationToken) {
    if (!Volatile.Read(ref _ownershipByMapOn)) {
      return true;
    }
    var flipped = await _store.CompleteExpiredHandoversAsync(self, epoch, cancellationToken).ConfigureAwait(false);
    if (flipped is null) {
      return false;
    }
    if (flipped > 0) {
      LogHandoversExpired(_logger, flipped.Value, _options.HandoverDeadline);
    }
    return true;
  }

  /// <summary>
  /// #2555: while ownership by map is wanted and not yet on, asks the database for the service's switch after the
  /// publish. The switch is one-way, so once the answer says it is on, this tenure asks no more. Returns false when the
  /// fence refused the request (the tenure has ended).
  /// </summary>
  private async Task<bool> _openOwnershipByMapAsync(Guid self, long epoch, CancellationToken cancellationToken) {
    if (!_options.OwnershipByMap || Volatile.Read(ref _ownershipByMapOn)) {
      return true;
    }
    var answer = await _store.OpenOwnershipByMapAsync(self, epoch, cancellationToken).ConfigureAwait(false);
    if (answer is null) {
      return false;
    }
    if (answer is OWNERSHIP_BY_MAP_OPEN or OWNERSHIP_BY_MAP_OPENED) {
      Volatile.Write(ref _ownershipByMapOn, true);
      LogOwnershipByMap(_logger, answer);
    } else {
      LogOwnershipByMapClosed(_logger, answer);
    }
    return true;
  }

  private void _raiseEvaluated(PartitionAssignerEvaluation evaluation) => OnEvaluated?.Invoke(evaluation);

  /// <summary>
  /// How long the members have differed from the published ones (#2558): measured from the first tick that saw them
  /// differ, and cleared as soon as they match again, so a change that reverts inside the window publishes nothing.
  /// </summary>
  private TimeSpan _unsettledFor(IReadOnlyList<Guid> members, PartitionAssignment? published) {
    // Nothing published yet, or the members match it: nothing is settling.
    if (published?.Members.SequenceEqual(members) != false) {
      _unsettledSince = null;
      return TimeSpan.Zero;
    }
    _unsettledSince ??= _time.GetTimestamp();
    return _time.GetElapsedTime(_unsettledSince.Value);
  }

  private void _begin(long epoch) {
    _ = Interlocked.Exchange(ref _epoch, epoch);
    Volatile.Write(ref _published, null);
    Volatile.Write(ref _ownershipByMapOn, false);
    _map = null;
    _unsettledSince = null;
    LogBecameAssigner(_logger, epoch);
    OnBecameAssigner?.Invoke(epoch);
  }

  private void _end(long epoch) {
    _ = Interlocked.Exchange(ref _epoch, 0);
    LogStoppedAssigning(_logger, epoch);
    OnStoppedAssigning?.Invoke(epoch);
  }

  [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
    Message = "Completed {Count} partition handover(s) past their {Deadline} deadline: their old owner did not acknowledge, so its late writes are fenced and the new owner replays what it held.")]
  static partial void LogHandoversExpired(ILogger logger, int count, TimeSpan deadline);

  [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
    Message = "The partition assignment {Epoch}:{Revision} this assigner published is no longer the published one (removed or replaced under it); publishing it again now, so claims do not wait for a valid map.")]
  static partial void LogPublishedMapGone(ILogger logger, long epoch, long revision);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "This instance is the partition assigner at epoch {Epoch}.")]
  static partial void LogBecameAssigner(ILogger logger, long epoch);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "This instance stopped being the partition assigner (epoch {Epoch}).")]
  static partial void LogStoppedAssigning(ILogger logger, long epoch);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Published partition assignment {Epoch}:{Revision} with {MemberCount} members, moving {MovedPartitions} partitions ({Reason}).")]
  static partial void LogPublished(ILogger logger, long epoch, long revision, int memberCount, int movedPartitions, PartitionAssignerReason reason);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "The partition assignment publish at epoch {Epoch} was refused: this instance no longer holds the role. The tenure ends.")]
  static partial void LogFenced(ILogger logger, long epoch);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "The role election granted the partition assigner role without an epoch, so its publishes cannot be fenced; the role is given back.")]
  static partial void LogNoEpoch(ILogger logger);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "A partition assigner iteration failed; it votes again after the renew interval.")]
  static partial void LogIterationFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "Ownership by map is on for this service ({Answer}): every claim decides through the partition ownership table.")]
  static partial void LogOwnershipByMap(ILogger logger, string answer);

  [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "Ownership by map stays off for now: {Reason}.")]
  static partial void LogOwnershipByMapClosed(ILogger logger, string reason);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "A partition assigner evaluation failed; the published assignment stands and the next tick tries again.")]
  static partial void LogTickFailed(ILogger logger, Exception exception);
}
