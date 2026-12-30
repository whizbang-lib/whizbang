// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3335: the replay of unfinished terminal lifecycle stages at a start: how far it looks back, what it says about the
/// events it does not reach, that it leaves the live path's events alone, and that one instance of a service does it at a
/// time.
/// </summary>
public partial class PerspectiveWorkerStartupAndMaintenanceTests {
  private static PerspectiveWorkerOptions _replayOptions(TimeSpan? lookback = null) => new() {
    PollingIntervalMilliseconds = 1_000_000,
    MaxConcurrentDrainConsumers = 1,
    // No wait between two asks for the duty: the tests decide what each ask answers, not when it is made.
    LifecycleReplay = new LifecycleReplayOptions { Lookback = lookback ?? TimeSpan.FromHours(24), DutyRetryInterval = TimeSpan.Zero },
  };

  /// <summary>Starts the worker, waits for its replay to end, and stops it.</summary>
  private static async Task _runReplayAsync(Fixture fx, CancellationToken cancellationToken) {
    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    // The replay is started before the rewind scan, so once the scan has asked, there is a replay to wait for.
    await fx.Coordinator.WaitForRewindQueriesAsync(1, cancellationToken);
    await fx.Worker.LifecycleReplay.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>The events before the window are counted from where the completion markers start, and a warning says how many.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_EventsBeforeTheWindow_AreCountedAndLoggedAsync(CancellationToken cancellationToken) {
    var log = new ReplayLog();
    var coordinator = new StartupCoordinator { OutsideTheWindow = 42 };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), logger: log);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(coordinator.CountedSpans.Single())
      .IsEqualTo((coordinator.DatabaseTime.AddDays(-7), coordinator.DatabaseTime.AddHours(-24)))
      .Because("markers are kept seven days; before that a finished event has none either, and would be counted as lost");
    var warning = log.Entries.Single(e => e.Level == LogLevel.Warning);
    await Assert.That(warning.Message).Contains("42 event(s)").And.Contains("LifecycleReplay:Lookback");
  }

  /// <summary>With nothing outside the window and nothing to replay, a start says nothing about either.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_NothingUnfinished_LogsNothingAsync(CancellationToken cancellationToken) {
    var log = new ReplayLog();
    var fx = _build(new StartupCoordinator(), _registryWithOnePerspective(), _replayOptions(), logger: log);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(log.Entries.Where(e => e.Message.Contains("lifecycle", StringComparison.OrdinalIgnoreCase))).IsEmpty();
  }

  /// <summary>
  /// A look-back longer than completion markers are kept stops where they start: past that, every finished event would read
  /// as unfinished and run its stages again.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_LookbackLongerThanMarkersAreKept_IsCutToThem_AndSaysSoAsync(CancellationToken cancellationToken) {
    var log = new ReplayLog();
    var coordinator = new StartupCoordinator();
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(TimeSpan.FromDays(30)), logger: log, lifecycleCompletionRetentionDays: 3);

    await _runReplayAsync(fx, cancellationToken);

    var markersFrom = coordinator.DatabaseTime.AddDays(-3);
    await Assert.That(coordinator.CapturedWindow).IsEqualTo(new OrphanedLifecycleWindow(markersFrom, coordinator.DatabaseTime));
    await Assert.That(coordinator.CountedSpans.Single()).IsEqualTo((markersFrom, markersFrom));
    await Assert.That(log.Entries.Single(e => e.Level == LogLevel.Warning).Message).Contains("LifecycleCompletionRetentionDays");
  }

  /// <summary>Markers kept forever cut nothing, and the count starts at the oldest of them.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_MarkersKeptForever_LooksBackAsFarAsAskedAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator();
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(TimeSpan.MaxValue), lifecycleCompletionRetentionDays: 0);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(coordinator.CapturedWindow).IsEqualTo(new OrphanedLifecycleWindow(DateTimeOffset.UnixEpoch, coordinator.DatabaseTime));
    await Assert.That(coordinator.CountedSpans.Single()).IsEqualTo(((DateTimeOffset?)null, DateTimeOffset.UnixEpoch));
  }

  /// <summary>A look-back of zero turns the replay off.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_LookbackOfZero_ReadsNothingAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator { Orphans = [_orphan()] };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(TimeSpan.Zero));

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That((coordinator.OrphanQueryCount, coordinator.CountedSpans.Count)).IsEqualTo((0, 0));
  }

  /// <summary>A host with no lifecycle coordinator has no stages to run, so nothing is read.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_NoLifecycleCoordinator_ReadsNothingAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator { Orphans = [_orphan()] };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), registerLifecycleCoordinator: false, registerDutyElector: false);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(coordinator.OrphanQueryCount).IsEqualTo(0);
  }

  /// <summary>
  /// The replay runs beside normal work, so an event it read can be one the live path is finishing, or has finished since:
  /// neither runs its stages a second time.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_AnEventTheLivePathHoldsOrFinished_IsLeftToItAsync(CancellationToken cancellationToken) {
    var (live, finished, orphan) = (_orphan(), _orphan(), _orphan());
    var coordinator = new StartupCoordinator { Orphans = [live, finished, orphan] };
    coordinator.CompletedMeanwhile.Add(finished.EventId);
    var lifecycle = new SpyLifecycleCoordinator();
    lifecycle.TrackedElsewhere.Add(live.EventId);
    var log = new ReplayLog();
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), lifecycleCoordinator: lifecycle, logger: log);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(lifecycle.AdvancedByEvent.Keys).IsEquivalentTo([orphan.EventId]);
    await Assert.That(lifecycle.Abandoned).IsEquivalentTo([orphan.EventId])
      .Because("ending the live path's tracking would end its stages under it");
    await Assert.That(log.Entries.Any(e => e.Message.Contains("of 1 of the 3 event(s)", StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>A receptor that ends in a cancellation of its own fails its event alone; the replay goes on.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_AReceptorsOwnCancellation_FailsThatEventAloneAsync(CancellationToken cancellationToken) {
    var (timedOut, healthy) = (_orphan(), _orphan());
    var coordinator = new StartupCoordinator { Orphans = [timedOut, healthy] };
    var lifecycle = new SpyLifecycleCoordinator { AdvanceFailure = new OperationCanceledException("the receptor's own timeout") };
    lifecycle.ThrowOnAdvanceFor.Add(timedOut.EventId);
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), lifecycleCoordinator: lifecycle);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(coordinator.RecordedLifecycleCompletions).IsEquivalentTo([healthy.EventId]);
  }

  /// <summary>
  /// A stop while an event's stages run ends the replay there, quietly: the event keeps no marker, so the next start
  /// replays it, and its tracking ends.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_StoppedWhileAnEventsStagesRun_EndsThere_WithNoMarkerAsync(CancellationToken cancellationToken) {
    var (stopped, notReached) = (_orphan(), _orphan());
    var log = new ReplayLog();
    using var cts = new CancellationTokenSource();
    var coordinator = new StartupCoordinator { Orphans = [stopped, notReached] };
    var lifecycle = new SpyLifecycleCoordinator { AdvanceFailure = new OperationCanceledException(), OnAdvance = cts.Cancel };
    lifecycle.ThrowOnAdvanceFor.Add(stopped.EventId);
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), lifecycleCoordinator: lifecycle, logger: log);

    await fx.Worker.StartAsync(cts.Token);
    await lifecycle.WaitForAbandonedAsync(1, cancellationToken);
    await fx.Worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(fx.Worker.LifecycleReplay.IsCompletedSuccessfully).IsTrue();
    await Assert.That(coordinator.RecordedLifecycleCompletions).IsEmpty();
    await Assert.That(lifecycle.Abandoned).IsEquivalentTo([stopped.EventId]);
    await Assert.That(log.Entries.Where(e => e.Level >= LogLevel.Warning)).IsEmpty();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>A read that is canceled when nothing stopped the worker is a failed replay, and is logged as one.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_AReadCanceledByItself_IsLoggedAsAFailureAsync(CancellationToken cancellationToken) {
    var log = new ReplayLog();
    var coordinator = new StartupCoordinator { ThrowOnOrphanQuery = true, OrphanQueryFailure = new OperationCanceledException("a timeout of its own") };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), logger: log);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(log.Entries.Count(e => e.Level == LogLevel.Error)).IsEqualTo(1);
  }

  /// <summary>Another instance is replaying: this one asks again until it is its turn, then releases the duty when done.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_AnotherInstanceHasTheDuty_WaitsForItsTurnAsync(CancellationToken cancellationToken) {
    var orphan = _orphan();
    var grant = new ReplayGrant();
    var elector = new ScriptedElector(
      DutyAttempt.Lost(DutyRefusal.Contended, "held by another instance"), DutyAttempt.Lost(DutyRefusal.Halted, "paused"), DutyAttempt.Granted(grant));
    var coordinator = new StartupCoordinator { Orphans = [orphan], OnOrphanQuery = _ => elector.AttemptsAtFirstRead ??= elector.Asked.Count };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), dutyElector: elector);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(elector.Asked).IsEquivalentTo([StartupDuties.LIFECYCLE_REPLAY, StartupDuties.LIFECYCLE_REPLAY, StartupDuties.LIFECYCLE_REPLAY]);
    await Assert.That(elector.AttemptsAtFirstRead).IsEqualTo(3).Because("nothing is read before the duty is held");
    await Assert.That(coordinator.RecordedLifecycleCompletions).IsEquivalentTo([orphan.EventId]);
    await Assert.That(grant.Released).IsTrue().Because("the next instance waits for it");
  }

  /// <summary>An elector that cannot reach its coordination primitive never will: the replay runs without the duty.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_TheDutyCannotBeAskedFor_ReplaysWithoutItAsync(CancellationToken cancellationToken) {
    var orphan = _orphan();
    var coordinator = new StartupCoordinator { Orphans = [orphan] };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(),
      dutyElector: new ScriptedElector(DutyAttempt.Lost(DutyRefusal.Unavailable, "no connection")));

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(coordinator.RecordedLifecycleCompletions).IsEquivalentTo([orphan.EventId])
      .Because("stages that might run twice are better than stages that never run");
  }

  /// <summary>A replay that loses the duty stops, asks for it again, and goes on from the start of the window.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_TheDutyIsLost_StopsAndAsksAgainAsync(CancellationToken cancellationToken) {
    var orphan = _orphan();
    var lost = new ReplayGrant();
    var elector = new ScriptedElector(DutyAttempt.Granted(lost), DutyAttempt.Granted(new ReplayGrant()));
    var coordinator = new StartupCoordinator {
      Orphans = [orphan],
      OnOrphanQuery = asked => {
        if (asked == 1) {
          lost.Lose();
        }
      },
    };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), dutyElector: elector);

    await _runReplayAsync(fx, cancellationToken);

    await Assert.That(elector.Asked.Count).IsEqualTo(2);
    await Assert.That(coordinator.OrphanQueryCount).IsEqualTo(2);
    await Assert.That(coordinator.RecordedLifecycleCompletions).IsEquivalentTo([orphan.EventId]);
  }

  /// <summary>A stop while the duty is held ends the replay quietly and gives the duty back.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Replay_StoppedWhileHoldingTheDuty_EndsQuietly_AndReleasesItAsync(CancellationToken cancellationToken) {
    var grant = new ReplayGrant();
    var log = new ReplayLog();
    using var cts = new CancellationTokenSource();
    var coordinator = new StartupCoordinator { OnOrphanQuery = _ => cts.Cancel() };
    var fx = _build(coordinator, _registryWithOnePerspective(), _replayOptions(), logger: log, dutyElector: new ScriptedElector(DutyAttempt.Granted(grant)));

    await fx.Worker.StartAsync(cts.Token);
    await coordinator.OrphanQueryCalled.Task.WaitAsync(cancellationToken);
    await fx.Worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(fx.Worker.LifecycleReplay.IsCompletedSuccessfully).IsTrue();
    await Assert.That(grant.Released).IsTrue();
    await Assert.That(log.Entries.Where(e => e.Level >= LogLevel.Warning)).IsEmpty();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>The replay's options say how far it looks back and how often it asks for the duty.</summary>
  [Test]
  public async Task ReplayOptions_DefaultToADayAndHalfAMinuteAsync() {
    var options = new PerspectiveWorkerOptions().LifecycleReplay;

    await Assert.That((options.Lookback, options.DutyRetryInterval)).IsEqualTo((TimeSpan.FromHours(24), TimeSpan.FromSeconds(30)));
  }

  /// <summary>Answers each ask with the next attempt of the script.</summary>
  private sealed class ScriptedElector(params DutyAttempt[] script) : IDutyElector {
    private readonly Queue<DutyAttempt> _script = new(script);
    public List<string> Asked { get; } = [];
    /// <summary>How many asks there had been when the first page was read.</summary>
    public int? AttemptsAtFirstRead { get; set; }
    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) {
      Asked.Add(duty);
      return Task.FromResult(_script.Dequeue());
    }
  }

  private sealed class ReplayGrant : IDutyGrant {
    private readonly CancellationTokenSource _lost = new();
    public ReplayGrant() => LostToken = _lost.Token;
    public string Duty => StartupDuties.LIFECYCLE_REPLAY;
    public DateTimeOffset AcquiredAt => DateTimeOffset.UnixEpoch;
    public bool Released { get; private set; }
    public CancellationToken LostToken { get; }
    public void Lose() => _lost.Cancel();
    public Task<bool> VerifyStillHeldAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    public ValueTask DisposeAsync() {
      Released = true;
      _lost.Dispose();
      return ValueTask.CompletedTask;
    }
  }

  private sealed class ReplayLog : ILogger<PerspectiveWorker> {
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Enqueue((logLevel, formatter(state, exception)));
  }
}
