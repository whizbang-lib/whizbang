// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Startup;

/// <summary>
/// Holds the roles that have duty work, and runs that work when this instance becomes the holder
/// (#966: the acquisition hook, requirement 7). Every pass either verifies the role it holds, which
/// renews the lease from this loop, or votes for a role it does not hold, and then runs every owed
/// piece of work that is due.
/// </summary>
/// <remarks>
/// <para>
/// This loop is the liveness signal. A handler that hangs stops the loop, so the lease stops being
/// renewed and the role lapses to another instance, whose own pass finishes the work. The stuck
/// instance cannot mark the work done afterwards, because completion is fenced by its epoch.
/// </para>
/// <para>
/// A pass runs once per <see cref="RoleAssignmentOptions.RenewInterval"/>, and at once when a
/// release is announced on the signal bus (<see cref="Whizbang.Core.Signals.RoleReleasedSignal"/>, #2046), so a
/// graceful hand-off does not wait for the next pass. On stop, held roles are released.
/// </para>
/// <para>
/// Which instance runs work is the vote's call, not this loop's: work owed during a rolling deploy
/// runs when the old holder stops and a new instance wins the role, which is the gap a single
/// startup-time attempt left open. Every role not held is voted for in one call, which the role
/// elector turns into one statement.
/// </para>
/// <para>
/// Work that belongs to winning a role rather than to holding it (<see cref="IDutyAcquisitionHandler"/>,
/// #1351: the maintainer's vacuum) runs once on the pass that wins the role, before its owed work.
/// </para>
/// <para>
/// A grant that observes it was lost (<see cref="IDutyGrant.LostToken"/>, #2140) cancels the acquisition and owed work
/// running under it at once, and <see cref="Holds"/> answers false from that moment, so exclusive work never runs on
/// two instances because this one had not reached its next verify.
/// </para>
/// <para>
/// A newer-version instance can ask this holder to drain (<see cref="IDutyGrant.DrainRequested"/>):
/// the loop finishes the piece of work it is on, then releases the role so the newer release takes
/// it over at once. The migrator is never held here: it is held for one migration at a time.
/// </para>
/// </remarks>
/// <docs>operations/startup/capabilities-and-duties#the-holder-loop</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Startup/DutyHolderWorkerTests.cs</tests>
public sealed partial class DutyHolderWorker : BackgroundService {
  private readonly IDutyElector _elector;
  private readonly IPendingDutyWorkStore _store;
  private readonly Dictionary<(string Role, string Key), IDutyWorkHandler> _handlers;
  private readonly ILookup<string, IDutyAcquisitionHandler> _onAcquired;
  private readonly IReadOnlyList<string> _roles;
  private readonly RoleAssignmentOptions _options;
  private readonly ILogger<DutyHolderWorker> _logger;
  private readonly Whizbang.Core.Signals.ISignalBus? _signalBus;
  private readonly RoleAssignmentMetrics? _metrics;
  private readonly TimeProvider _time;
  private readonly Dictionary<string, IDutyGrant> _held = new(StringComparer.Ordinal);
  // How many times each role was won here; read by other workers while a pass runs.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _tenures = new(StringComparer.Ordinal);
  private readonly SemaphoreSlim _passGate = new(1, 1);
  private readonly Whizbang.Core.Async.WakeSignal _wake = new();

  /// <summary>Creates the worker.</summary>
  /// <param name="elector">The elector that decides who holds each role.</param>
  /// <param name="store">The owed duty work.</param>
  /// <param name="handlers">What runs each kind of owed work.</param>
  /// <param name="acquisitionHandlers">What runs when this instance wins a role (#1351).</param>
  /// <param name="options">Role-assignment tuning; only roles it manages are held here.</param>
  /// <param name="logger">Logger.</param>
  /// <param name="signalBus">The signal bus, for release announcements (#2046). Required, and
  /// null only by an explicit choice: without it a hand-off waits for the next pass instead of
  /// waking one.</param>
  /// <param name="metrics">Optional meters.</param>
  /// <param name="timeProvider">Optional clock for the pass cadence.</param>
#pragma warning disable S107 // DI-injection constructor: every parameter is a registered service or an optional seam
  public DutyHolderWorker(
      IDutyElector elector,
      IPendingDutyWorkStore store,
      IEnumerable<IDutyWorkHandler> handlers,
      IEnumerable<IDutyAcquisitionHandler> acquisitionHandlers,
      IOptions<RoleAssignmentOptions> options,
      ILogger<DutyHolderWorker> logger,
      Whizbang.Core.Signals.ISignalBus? signalBus,
      RoleAssignmentMetrics? metrics = null,
      TimeProvider? timeProvider = null) {
#pragma warning restore S107
    ArgumentNullException.ThrowIfNull(elector);
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(handlers);
    ArgumentNullException.ThrowIfNull(acquisitionHandlers);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(logger);
    _elector = elector;
    _store = store;
    _options = options.Value;
    _logger = logger;
    _signalBus = signalBus;
    _metrics = metrics;
    _time = timeProvider ?? TimeProvider.System;
    // First registration of a (role, key) wins, so a host can override a framework handler by
    // registering its own first.
    _handlers = [];
    foreach (var handler in handlers.Where(h => _options.Manages(h.Role) && !_options.IsEpisodic(h.Role))) {
      _ = _handlers.TryAdd((handler.Role, handler.WorkKey), handler);
    }
    _onAcquired = acquisitionHandlers
      .Where(h => _options.Manages(h.Role) && !_options.IsEpisodic(h.Role))
      .ToLookup(h => h.Role, StringComparer.Ordinal);
    // A role is held when something runs under it: owed work, or work that belongs to acquiring it.
    _roles = [.. _handlers.Keys.Select(k => k.Role).Concat(_onAcquired.Select(g => g.Key))
      .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
  }

  /// <summary>The roles this worker holds work for.</summary>
  public IReadOnlyList<string> Roles => _roles;

  /// <summary>
  /// Whether this instance currently holds <paramref name="role"/>: won on a pass and not lost since, which a grant that
  /// observes its loss reports at once (#2140), without waiting for the next pass.
  /// </summary>
  /// <param name="role">The role.</param>
  /// <returns>True when held.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Startup/DutyHolderWorkerTests.cs:Holds_TurnsFalseTheMomentTheGrantIsLost_WithoutWaitingForAPassAsync</tests>
  public bool Holds(string role) => _held.TryGetValue(role, out var grant) && !grant.LostToken.IsCancellationRequested;

  /// <summary>
  /// How many times this instance has won <paramref name="role"/>; 0 when it never did. What it kept in memory for the role
  /// may be another holder's past once this has moved (#3497). Already moved when <see cref="Holds"/> first answers true.
  /// </summary>
  /// <param name="role">The role.</param>
  /// <returns>The count.</returns>
  /// <docs>operations/startup/capabilities-and-duties#watching-the-holder-loop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Startup/DutyHolderWorkerTests.cs:TenureOf_MovesEachTimeTheRoleIsWonAsync</tests>
  public long TenureOf(string role) => _tenures.GetValueOrDefault(role);

  /// <summary>
  /// Raised when this instance wins a role, with the role, once it is recorded as held: from then on
  /// <see cref="Holds"/> returns true for it. Raised on the pass that won it, before the role's
  /// acquisition and owed work run. Must not block.
  /// </summary>
  /// <docs>operations/startup/capabilities-and-duties#watching-the-holder-loop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Startup/DutyHolderWorkerTests.cs:TheHostedLoop_PassesOnItsInterval_WakesOnARelease_AndReleasesOnStopAsync</tests>
  public event Action<string>? OnBecameHolder;

  /// <summary>
  /// Raised, on the caller's thread, each time the next pass is asked to run at once instead of at
  /// the next interval: a release of a role this worker holds or votes for was announced (one held
  /// only for its acquisition work included), or <see cref="Wake"/> was called. A release of any
  /// other role does not raise it. Must not block.
  /// </summary>
  /// <docs>operations/startup/capabilities-and-duties#watching-the-holder-loop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Startup/DutyHolderWorkerTests.cs:TheHostedLoop_PassesOnItsInterval_WakesOnARelease_AndReleasesOnStopAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Startup/DutyHolderWorkerTests.cs:TheHostedLoop_ARelease_OfARoleHeldOnlyForItsAcquisitionWork_WakesAPassAsync</tests>
  public event Action? OnWakeRequested;

  /// <summary>Runs the next pass at once instead of at the next interval.</summary>
  public void Wake() {
    _wake.Set();
    OnWakeRequested?.Invoke();
  }

  /// <summary>
  /// One pass over every role: keep or win it, then run its owed work. Public as the deterministic
  /// seam; the hosted loop calls exactly this.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  public async Task RunOnceAsync(CancellationToken cancellationToken) {
    await _passGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      var unheld = new List<string>();
      foreach (var role in _roles) {
        if (!await _keepAsync(role, cancellationToken).ConfigureAwait(false)) {
          unheld.Add(role);
        }
      }
      var won = await _voteAsync(unheld, cancellationToken).ConfigureAwait(false);
      foreach (var role in _roles) {
        if (_held.TryGetValue(role, out var grant)
            && await _runUnderAsync(role, grant, won.Contains(role), cancellationToken).ConfigureAwait(false)) {
          await _drainIfAskedAsync(role, cancellationToken).ConfigureAwait(false);
        }
      }
    } finally {
      _passGate.Release();
    }
  }

  /// <summary>Releases every role this worker holds.</summary>
  public async Task ReleaseHeldAsync() {
    await _passGate.WaitAsync().ConfigureAwait(false);
    try {
      foreach (var grant in _held.Values) {
        await grant.DisposeAsync().ConfigureAwait(false);
      }
      _held.Clear();
    } finally {
      _passGate.Release();
    }
  }

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    using var subscription = _signalBus?.Subscribe<Whizbang.Core.Signals.RoleReleasedSignal>(_onReleased);
    using var wakes = new Whizbang.Core.Async.WakeSet(_time, stoppingToken);
    wakes.Add(_wake);
    // The loop ends only through a stop: a canceled pass breaks out below, and the wake set observes the stopping
    // token, so its wait reports IsStopped. A loop-top token check would be a branch nothing can take.
    do {
      // A release announced during the pass wakes the next one (one announced before it is served by it), and the
      // cadence is measured from the start of this pass.
      _wake.Consume();
      wakes.StartTimeout(_options.RenewInterval);
      try {
        await RunOnceAsync(stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        break;
      }
    } while (!(await wakes.WaitAsync().ConfigureAwait(false)).IsStopped);
  }

  /// <inheritdoc />
  public override async Task StopAsync(CancellationToken cancellationToken) {
    await base.StopAsync(cancellationToken).ConfigureAwait(false);
    await ReleaseHeldAsync().ConfigureAwait(false);
  }

  /// <inheritdoc />
  public override void Dispose() {
    _passGate.Dispose();
    base.Dispose();
  }

  /// <summary>Keeps a role this instance holds, which renews it. False when it is not held (any more).</summary>
  private async Task<bool> _keepAsync(string role, CancellationToken cancellationToken) {
    if (!_held.TryGetValue(role, out var held)) {
      return false;
    }
    if (await held.VerifyStillHeldAsync(cancellationToken).ConfigureAwait(false)) {
      return true;
    }
    _ = _held.Remove(role);
    await held.DisposeAsync().ConfigureAwait(false);
    LogNoLongerHolder(_logger, role);
    return false;
  }

  /// <summary>Votes for every role not held, in one call. Returns the roles this vote won.</summary>
  private async Task<HashSet<string>> _voteAsync(List<string> roles, CancellationToken cancellationToken) {
    var won = new HashSet<string>(StringComparer.Ordinal);
    if (roles.Count == 0) {
      return won;
    }
    IReadOnlyList<DutyAttempt> attempts;
    try {
      attempts = await _elector.TryAcquireManyAsync(roles, cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      throw;
#pragma warning disable CA1031 // a vote that could not run is retried on the next pass; it is logged, not swallowed
    } catch (Exception ex) {
#pragma warning restore CA1031
      LogVoteFailed(_logger, string.Join(", ", roles), ex);
      return won;
    }
    for (var i = 0; i < roles.Count; i++) {
      if (attempts[i].Grant is { } grant) {
        _ = _tenures.AddOrUpdate(roles[i], 1, (_, won) => won + 1);   // before Holds can answer true (#3497)
        _held[roles[i]] = grant;
        _ = won.Add(roles[i]);
        LogBecameHolder(_logger, roles[i], grant.Epoch);
        OnBecameHolder?.Invoke(roles[i]);
      }
    }
    return won;
  }

  /// <summary>
  /// Runs a held role's acquisition work (when this pass won it) and its owed work, under a token the grant's loss
  /// cancels (#2140). False when the grant was lost meanwhile: the work stopped, and the role is let go.
  /// </summary>
  private async Task<bool> _runUnderAsync(string role, IDutyGrant grant, bool won, CancellationToken cancellationToken) {
    using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, grant.LostToken);
    try {
      if (won) {
        await _runOnAcquiredAsync(role, grant, work.Token).ConfigureAwait(false);
      }
      await _runOwedAsync(role, grant, work.Token).ConfigureAwait(false);
      return true;
      // Every other cancellation inside is caught and logged by the work itself, so one that reaches here while the
      // host is not stopping is the grant's loss.
    } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
      _ = _held.Remove(role);
      await grant.DisposeAsync().ConfigureAwait(false);
      LogLostDuringWork(_logger, role, grant.Epoch);
      return false;
    }
  }

  /// <summary>Runs the work that belongs to winning <paramref name="role"/>; a failure is logged, and the role kept.</summary>
  private async Task _runOnAcquiredAsync(string role, IDutyGrant grant, CancellationToken cancellationToken) {
    foreach (var handler in _onAcquired[role]) {
      try {
        await handler.OnAcquiredAsync(grant, cancellationToken).ConfigureAwait(false);
      } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
        throw;
#pragma warning disable CA1031 // runs again on the next acquisition; logged, not swallowed
      } catch (Exception ex) {
#pragma warning restore CA1031
        LogAcquisitionHandlerFailed(_logger, TypeNameFormatter.ForLog(handler.GetType()), role, ex);
      }
    }
  }

  /// <summary>A newer-version instance asked for the role: the step is finished, so release it now.</summary>
  private async Task _drainIfAskedAsync(string role, CancellationToken cancellationToken) {
    if (!_held.TryGetValue(role, out var grant) || !grant.DrainRequested) {
      return;
    }
    cancellationToken.ThrowIfCancellationRequested();
    _ = _held.Remove(role);
    await grant.DisposeAsync().ConfigureAwait(false);
    _metrics?.Drains.Add(1, RoleAssignmentMetrics.RoleTag(role));
    LogDrained(_logger, role, grant.Epoch);
  }

  /// <summary>The acquisition hook: runs every due piece of owed work this instance has a handler for.</summary>
  private async Task _runOwedAsync(string role, IDutyGrant grant, CancellationToken cancellationToken) {
    IReadOnlyList<PendingDutyWork> owed;
    try {
      owed = await _store.ListOwedAsync(role, cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      throw;
#pragma warning disable CA1031 // retried on the next pass; logged, not swallowed
    } catch (Exception ex) {
#pragma warning restore CA1031
      LogListFailed(_logger, role, ex);
      return;
    }

    foreach (var work in owed) {
      if (!work.IsDue || !_handlers.TryGetValue((role, work.WorkKey), out var handler)) {
        // Backing off after a failure, or owed by a version of the service that has a handler this
        // one does not: leave it for a holder that can run it.
        continue;
      }
      // Before each unit of exclusive work, as the grant contract asks. A loss stops the pass; the
      // next pass votes again.
      if (!await grant.VerifyStillHeldAsync(cancellationToken).ConfigureAwait(false)) {
        return;
      }
      if (!await _runOneAsync(work, handler, grant, cancellationToken).ConfigureAwait(false)) {
        // The fence refused this grant: that is proof the role is gone, whatever the grant's own
        // throttled answer would say for the rest of its renew interval. Let it go now.
        _ = _held.Remove(role);
        await grant.DisposeAsync().ConfigureAwait(false);
        LogNoLongerHolder(_logger, role);
        return;
      }
      if (grant.DrainRequested) {
        return;   // the step is done; the caller releases the role for the newer instance
      }
    }
  }

  /// <summary>Runs one piece of work and records how it ended. False when the grant was fenced.</summary>
  private async Task<bool> _runOneAsync(
      PendingDutyWork work, IDutyWorkHandler handler, IDutyGrant grant, CancellationToken cancellationToken) {
    DutyWorkResult result;
    try {
      result = await handler.RunAsync(grant, cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      throw;
#pragma warning disable CA1031 // recorded against the work as its last error; the work stays owed
    } catch (Exception ex) {
#pragma warning restore CA1031
      result = DutyWorkResult.NotDone($"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}");
    }
    if (result.Status == DutyWorkStatus.Deferred) {
      return true;   // not attempted, so nothing to record; a later pass runs it
    }

    string outcome;
    try {
      if (result.Status == DutyWorkStatus.Done) {
        var completion = await _store.CompleteAsync(work, grant, cancellationToken).ConfigureAwait(false);
        outcome = completion switch {
          DutyWorkCompletion.Completed => RoleAssignmentMetrics.OUTCOME_COMPLETED,
          DutyWorkCompletion.OwedAgain => RoleAssignmentMetrics.OUTCOME_LEFT_OWED,
          _ => RoleAssignmentMetrics.OUTCOME_FENCED,
        };
      } else {
        var detail = result.Detail ?? "not done";
        var recorded = await _store.RecordFailureAsync(work, grant, detail, cancellationToken).ConfigureAwait(false);
        outcome = recorded ? RoleAssignmentMetrics.OUTCOME_LEFT_OWED : RoleAssignmentMetrics.OUTCOME_FENCED;
        LogWorkNotDone(_logger, work.Role, work.WorkKey, detail);
      }
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      throw;
#pragma warning disable CA1031 // the work stays owed and runs again; logged, not swallowed
    } catch (Exception ex) {
#pragma warning restore CA1031
      LogRecordFailed(_logger, work.Role, work.WorkKey, ex);
      outcome = RoleAssignmentMetrics.OUTCOME_LEFT_OWED;
    }

    _metrics?.WorkRuns.Add(1, RoleAssignmentMetrics.RoleTag(work.Role),
      new KeyValuePair<string, object?>(RoleAssignmentMetrics.OUTCOME_TAG, outcome));
    if (outcome == RoleAssignmentMetrics.OUTCOME_FENCED) {
      LogFenced(_logger, work.Role, work.WorkKey);
      return false;
    }
    if (outcome == RoleAssignmentMetrics.OUTCOME_COMPLETED) {
      LogWorkCompleted(_logger, work.Role, work.WorkKey, grant.Epoch);
    }
    return true;
  }

  private ValueTask _onReleased(Whizbang.Core.Signals.RoleReleasedSignal released) {
    // Every role this worker holds or votes for, including one held only for its acquisition
    // work (#1711): a hand-off of such a role must not wait for the next interval either.
    if (_roles.Contains(released.Role, StringComparer.Ordinal)) {
      Wake();
    }
    return ValueTask.CompletedTask;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "DutyHolderWorker: this instance holds role '{Role}' (epoch {Epoch}); running its owed duty work")]
  static partial void LogBecameHolder(ILogger logger, string role, long? epoch);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: this instance no longer holds role '{Role}'; voting again")]
  static partial void LogNoLongerHolder(ILogger logger, string role);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: the vote for role '{Role}' could not run; retrying on the next pass")]
  static partial void LogVoteFailed(ILogger logger, string role, Exception ex);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: the owed work for role '{Role}' could not be listed; retrying on the next pass")]
  static partial void LogListFailed(ILogger logger, string role, Exception ex);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: owed work '{WorkKey}' for role '{Role}' is not done and stays owed: {Detail}")]
  static partial void LogWorkNotDone(ILogger logger, string role, string workKey, string detail);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: the outcome of owed work '{WorkKey}' for role '{Role}' could not be recorded; it stays owed")]
  static partial void LogRecordFailed(ILogger logger, string role, string workKey, Exception ex);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: role '{Role}' was lost while running owed work '{WorkKey}'; the next holder finishes it")]
  static partial void LogFenced(ILogger logger, string role, string workKey);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "DutyHolderWorker: owed work '{WorkKey}' for role '{Role}' is done (epoch {Epoch})")]
  static partial void LogWorkCompleted(ILogger logger, string role, string workKey, long? epoch);

  [LoggerMessage(EventId = 9, Level = LogLevel.Information,
    Message = "DutyHolderWorker: released role '{Role}' (epoch {Epoch}) because a newer-version instance asked it to drain")]
  static partial void LogDrained(ILogger logger, string role, long? epoch);

  [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: {Handler} failed on acquiring role '{Role}'; the role is kept, and it runs again the next time the role is acquired")]
  static partial void LogAcquisitionHandlerFailed(ILogger logger, string handler, string role, Exception ex);

  [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
    Message = "DutyHolderWorker: role '{Role}' (epoch {Epoch}) was lost while its work ran; that work was stopped so it cannot overlap the next holder's, and the next pass votes again")]
  static partial void LogLostDuringWork(ILogger logger, string role, long? epoch);
}
