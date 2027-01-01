// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Async;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// Watches this instance's datastore (#2988). A probe that proves it lost (nothing listens, no route, the server going
/// down), or <see cref="DatastoreConnectionOptions.UnansweredProbes"/> in a row that go unanswered while nothing else is
/// answered either, stops the instance pulling messages from the transport, because a message taken while nothing can be
/// stored is a message that can be lost. Once it has been lost for the fault window the instance enters <see cref="OperatingModes.DISCONNECTED"/>: new work is refused with the
/// reason, and readiness takes it out of traffic while liveness stays healthy, so the host is not restarted. Probing goes
/// on throughout, and the first probe that is answered returns the instance to the mode it would otherwise be in.
/// </summary>
/// <remarks>
/// <para>
/// The state is this instance's own. It is never persisted and never sent as a request, so it neither reads as an
/// operator's decision nor changes another instance. An instance cannot tell its own fault from a shared one: in a shared
/// outage every instance disconnects.
/// </para>
/// <para>
/// A busy datastore is not a lost one. The driver's probe does not wait for a connection of the service's pool, and a
/// probe that goes unanswered while the instance's own statements are answered counts for nothing.
/// </para>
/// <para>
/// Telling the operating state is separate from probing. A transition waits for Whizbang's gates and the application's
/// participants, and one of them may itself be waiting on the lost datastore; the probes, and the pull stop, do not wait
/// for it.
/// </para>
/// </remarks>
/// <docs>operations/operating-mode/disconnected</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/DatastoreConnectionMonitorTests.cs</tests>
public sealed partial class DatastoreConnectionMonitor : BackgroundService, IDbMechanismOwner {
  /// <summary>The gauge of the disconnected state: 1 while disconnected, tagged with the reason.</summary>
  public const string DISCONNECTED_GAUGE = "whizbang.operating_mode.disconnected";

  /// <summary>The counter of transitions into and out of the disconnected state, tagged with the direction and the reason.</summary>
  public const string TRANSITIONS_COUNTER = "whizbang.operating_mode.disconnections";

  /// <summary>The histogram of how long each disconnection lasted, in seconds, tagged with the reason.</summary>
  public const string DURATION_HISTOGRAM = "whizbang.operating_mode.disconnection.duration";

  /// <summary>The tag carrying why the datastore cannot be reached (<see cref="DatastoreFailureReasons"/>).</summary>
  public const string REASON_TAG = "reason";

  /// <summary>The tag carrying <see cref="ENTERED"/> or <see cref="LEFT"/>.</summary>
  public const string DIRECTION_TAG = "direction";

  /// <summary>The direction of a transition into the disconnected state, and the name of its span event.</summary>
  public const string ENTERED = "entered";

  /// <summary>The direction of a transition out of the disconnected state, and the name of its span event.</summary>
  public const string LEFT = "left";

  private readonly IDatastoreProbe? _probe;
  private readonly OperatingStateEngine _engine;
  private readonly DatastoreConnection _connection;
  private readonly IDatabaseAvailability _availability;
  private readonly DatastoreConnectionOptions _options;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly Counter<long>? _transitions;
  private readonly Histogram<double>? _duration;
  private readonly WakeSignal _suspicion = new();
  private readonly Lock _lock = new();
  private DatastoreCondition _condition = DatastoreCondition.Connected;
  private DatastoreCondition _applied = DatastoreCondition.Connected;
  private bool _applying;
  private Task? _inFlight;
  // The first of the probes now failing in a row: when, and how many there have been.
  private long _unreachableAt;
  private DateTimeOffset _unreachableSince;
  private int _unanswered;
  private bool _asksAgainSoon;
  private long _answersSeen;
  private volatile bool _watching;
  private string _enteredFor = DatastoreFailureReasons.NONE;

  /// <summary>Creates the monitor.</summary>
  /// <param name="probe">Asks the datastore whether it answers; null (no driver registered one) watches nothing.</param>
  /// <param name="engine">The operating state the finding is imposed on.</param>
  /// <param name="connection">What the transport's subscriptions follow.</param>
  /// <param name="availability">The instance's shared database state: a component that finds it gone asks for an early probe.</param>
  /// <param name="options">The timings.</param>
  /// <param name="faultWindow">The health checks' window, used when the options set none.</param>
  /// <param name="timeProvider">The clock every wait runs on.</param>
  /// <param name="logger">The logger.</param>
  /// <param name="meterFactory">Where the metrics are created; null records none.</param>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A dependency-injection constructor: each parameter is a separate registered service the container supplies.")]
  internal DatastoreConnectionMonitor(
      IDatastoreProbe? probe, OperatingStateEngine engine, DatastoreConnection connection, IDatabaseAvailability availability,
      DatastoreConnectionOptions options, TimeSpan faultWindow, TimeProvider timeProvider,
      ILogger<DatastoreConnectionMonitor> logger, IMeterFactory? meterFactory) {
    ArgumentNullException.ThrowIfNull(engine);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(availability);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(logger);
    _probe = probe;
    _engine = engine;
    _connection = connection;
    _availability = availability;
    _options = options;
    FaultWindow = options.FaultWindow ?? faultWindow;
    _time = timeProvider;
    _logger = logger;
    if (meterFactory is not null) {
      var meter = meterFactory.Create(new MeterOptions(OperatingStateEngine.METER_NAME));
      _ = meter.CreateObservableGauge(DISCONNECTED_GAUGE, () => {
        var condition = Condition;
        return new Measurement<int>(condition.Disconnected ? 1 : 0,
          new KeyValuePair<string, object?>(REASON_TAG, condition.Disconnected ? condition.Reason : DatastoreFailureReasons.NONE));
      }, description: "1 while this instance is disconnected from its datastore and refuses work, tagged reason.");
      _transitions = meter.CreateCounter<long>(TRANSITIONS_COUNTER,
        description: "Transitions into and out of the disconnected state, tagged direction (entered, left) and reason.");
      _duration = meter.CreateHistogram<double>(DURATION_HISTOGRAM, unit: "s",
        description: "How long each disconnection lasted, from the first failed probe to the one answered, tagged reason.");
    }
  }

  /// <summary>The probes are part of the instance's own lifecycle.</summary>
  public DbMechanism DbMechanism => DbMechanism.Lifecycle;

  /// <summary>How long the datastore must stay unreachable before the instance disconnects.</summary>
  public TimeSpan FaultWindow { get; }

  /// <summary>Whether the datastore is being watched and has been asked at least once: <see cref="Condition"/> is then what was found.</summary>
  public bool IsWatching => _watching;

  /// <summary>What the last probe found.</summary>
  public DatastoreCondition Condition {
    get {
      lock (_lock) {
        return _condition;
      }
    }
  }

  /// <summary>
  /// Raised after each probe, with what the instance now knows, once the wait for the next probe is armed: the signal a
  /// monitor or a test waits on.
  /// </summary>
  public event Action<DatastoreCondition> Probed = static _ => { };

  /// <summary>Raised when the operating state and the transport reflect the latest finding.</summary>
  public event Action<DatastoreCondition> Applied = static _ => { };

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (_probe is not { } probe || !_options.Enabled) {
      LogNotWatching(_logger, _probe is null ? "no database driver registered a probe" : DatastoreConnectionOptions.SECTION + ":Enabled is false");
      return;
    }
    _connection.Suspected += _suspicion.Set;
    _availability.AvailabilityChanged += _onAvailabilityChanged;
    using var wakes = new WakeSet(_time, stoppingToken);
    var suspected = wakes.Add(_suspicion);
    try {
      while (true) {
        _suspicion.Consume();
        var probedAt = _time.GetTimestamp();
        if (_unanswered == 0) {
          // What was answered before a probe says nothing about it; within a run of unanswered ones, everything since the first does.
          _answersSeen = probe.AnswersSeen;
        }
        var failure = await _probeAsync(probe, stoppingToken).ConfigureAwait(false);
        if (stoppingToken.IsCancellationRequested) {
          // A probe the stop cut short says nothing about the datastore.
          return;
        }
        var condition = _record(failure, probe.AnswersSeen);
        _watching = true;
        wakes.StartTimeout(_untilNextProbe(condition));
        Probed(condition);
        var wake = await wakes.WaitAsync().ConfigureAwait(false);
        if (wake.IsStopped || (wake.Woke(suspected) && !await _spaceAsync(probedAt, stoppingToken).ConfigureAwait(false))) {
          return;
        }
      }
    } finally {
      _watching = false;
      _connection.Suspected -= _suspicion.Set;
      _availability.AvailabilityChanged -= _onAvailabilityChanged;
    }
  }

  private void _onAvailabilityChanged(bool available) {
    if (!available) {
      _suspicion.Set();
    }
  }

  /// <summary>Waits out what is left of the spacing after the last probe. False when stopping.</summary>
  private async Task<bool> _spaceAsync(long probedAt, CancellationToken stoppingToken) {
    var remaining = _options.MinProbeSpacing - _time.GetElapsedTime(probedAt);
    if (remaining > TimeSpan.Zero) {
      await Task.Delay(remaining, _time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
    return !stoppingToken.IsCancellationRequested;
  }

  private TimeSpan _untilNextProbe(DatastoreCondition condition) {
    if (_asksAgainSoon) {
      return _options.MinProbeSpacing;
    }
    if (condition.Reachable) {
      return _options.ProbeInterval;
    }
    if (condition.Disconnected) {
      return _options.RetryInterval;
    }
    // The window's end is judged by a probe made then, not by one made up to an interval before it.
    var window = FaultWindow - _time.GetElapsedTime(_unreachableAt);
    return TimeSpan.FromTicks(Math.Clamp(window.Ticks, 0, _options.RetryInterval.Ticks));
  }

  /// <summary>
  /// One probe, bounded by its timeout: null when the datastore answered, otherwise what went wrong. At most one is
  /// running: a driver that does not observe its token (a login against a server that went quiet) is waited for again
  /// rather than joined by a second connection attempt.
  /// </summary>
  private async Task<Exception?> _probeAsync(IDatastoreProbe probe, CancellationToken stoppingToken) {
    if (_inFlight is not { IsCompleted: false }) {
      // Nobody waited for the end of a probe that outlived its timeout; its failure is not news.
      _ = _inFlight?.Exception;
      _inFlight = _runAsync(probe, stoppingToken);
    }
    try {
      await _inFlight.WaitAsync(_options.ProbeTimeout, _time, stoppingToken).ConfigureAwait(false);
      return null;
    } catch (Exception ex) {
      return ex;
    }
  }

  private async Task _runAsync(IDatastoreProbe probe, CancellationToken stoppingToken) {
    using var deadline = new CancellationTokenSource(_options.ProbeTimeout, _time);
    using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
    await probe.ProbeAsync(either.Token).ConfigureAwait(false);
  }

  private DatastoreCondition _record(Exception? failure, long answersSeen) {
    var before = Condition;
    // A probe that went unanswered while the instance's own statements were answered met a busy datastore, not a lost one.
    var othersAnswered = answersSeen != _answersSeen;
    _asksAgainSoon = false;
    var reason = failure is null ? null : DatastoreFailureReasons.Of(failure);
    DatastoreCondition after;
    if (reason is null || (othersAnswered && !DatastoreFailureReasons.IsConclusive(reason))) {
      after = DatastoreCondition.Connected;
      _unanswered = 0;
      if (failure is not null) {
        LogBusy(_logger, failure);
      }
    } else {
      if (_unanswered++ == 0) {
        _unreachableAt = _time.GetTimestamp();
        _unreachableSince = _time.GetUtcNow();
      }
      if (before.Reachable && !DatastoreFailureReasons.IsConclusive(reason) && _unanswered < _options.UnansweredProbes) {
        // Nothing proves it yet, and nothing else was answered either: asked again at once rather than acted on.
        LogUnanswered(_logger, failure, reason, _unanswered, _options.UnansweredProbes);
        _asksAgainSoon = true;
        return before;
      }
      after = new DatastoreCondition(
        Reachable: false,
        Disconnected: before.Disconnected || _time.GetElapsedTime(_unreachableAt) >= FaultWindow,
        reason,
        _unreachableSince);
    }
    lock (_lock) {
      _condition = after;
      if (!after.Reachable) {
        _ = _connection.Mark(reachable: false);
      }
    }
    if (!after.Reachable) {
      // Before anything else, and without waiting for anything: nothing more is pulled. Said again on every failed probe,
      // so a subscription that could not be paused is paused now.
      _connection.Notify();
    }
    _report(before, after, failure);
    _apply();
    return after;
  }

  private void _report(DatastoreCondition before, DatastoreCondition after, Exception? failure) {
    if (before.Reachable && !after.Reachable) {
      LogUnreachable(_logger, failure, after.Reason, FaultWindow);
    }
    if (!before.Disconnected && after.Disconnected) {
      _enteredFor = after.Reason;
      LogDisconnected(_logger, failure, OperatingModeDiagnostics.DatastoreDisconnected.ToString(), after.Reason,
        _time.GetElapsedTime(_unreachableAt));
      _count(ENTERED, after.Reason);
      _trace(ENTERED, after.Reason, failure);
    }
    if (!before.Reachable && after.Reachable) {
      var lasted = _time.GetElapsedTime(_unreachableAt);
      LogReachable(_logger, lasted, before.Reason);
      if (before.Disconnected) {
        _count(LEFT, _enteredFor);
        _duration?.Record(lasted.TotalSeconds, new KeyValuePair<string, object?>(REASON_TAG, _enteredFor));
        _trace(LEFT, _enteredFor, failure: null);
      }
    }
  }

  private void _count(string direction, string reason) =>
    _transitions?.Add(1, new KeyValuePair<string, object?>(DIRECTION_TAG, direction), new KeyValuePair<string, object?>(REASON_TAG, reason));

  /// <summary>The transition as a span of its own with one event: nothing else is running here that could carry it.</summary>
  private static void _trace(string direction, string reason, Exception? failure) {
    using var activity = WhizbangActivitySource.Hosting.StartActivity("OperatingMode.Disconnected");
    if (activity is null) {
      return;
    }
    var tags = new ActivityTagsCollection { [REASON_TAG] = reason };
    if (failure is not null) {
      tags["exception.type"] = TypeNameFormatter.DisplayName(failure.GetType());
      tags["exception.message"] = failure.Message;
      _ = activity.SetStatus(ActivityStatusCode.Error, reason);
    }
    _ = activity.AddEvent(new ActivityEvent(direction, tags: tags));
  }

  /// <summary>
  /// Brings the operating state in line with the latest finding, one transition at a time and without holding up the
  /// probes. A finding that could not be applied is tried again after the next probe.
  /// </summary>
  private void _apply() {
    lock (_lock) {
      if (_applying || (_condition == _applied && _condition.Reachable == _connection.IsReachable)) {
        return;
      }
      _applying = true;
    }
    _ = Task.Run(_applyAsync, CancellationToken.None);
  }

  private async Task _applyAsync() {
    while (true) {
      DatastoreCondition next;
      bool settled;
      var resumes = false;
      lock (_lock) {
        next = _condition;
        settled = next == _applied;
        if (settled) {
          _applying = false;
          // Pulling resumes last, once the operating state allows it again, and only on the finding that still holds.
          resumes = next.Reachable && _connection.Mark(reachable: true);
        }
      }
      if (settled) {
        if (resumes) {
          _connection.Notify();
        }
        Applied(next);
        return;
      }
      try {
        await _engine.ApplyDatastoreAsync(next, CancellationToken.None).ConfigureAwait(false);
      } catch (Exception ex) {
        lock (_lock) {
          _applying = false;
        }
        LogNotApplied(_logger, ex);
        return;
      }
      lock (_lock) {
        _applied = next;
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "The datastore's connection is not watched: {Why}")]
  static partial void LogNotWatching(ILogger logger, string why);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "The datastore cannot be reached ({Reason}); no message is pulled from the transport until it answers, and this "
            + "instance disconnects if it does not within {FaultWindow}")]
  static partial void LogUnreachable(ILogger logger, Exception? exception, string reason, TimeSpan faultWindow);

  [LoggerMessage(EventId = 3, Level = LogLevel.Error,
    Message = "{Diagnostic} ({Reason}, for {UnreachableFor}). It refuses new work, keeps probing and returns by itself")]
  static partial void LogDisconnected(ILogger logger, Exception? exception, string diagnostic, string reason, TimeSpan unreachableFor);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "The datastore answers again after {UnreachableFor} (last reason {Reason}); this instance takes work again")]
  static partial void LogReachable(ILogger logger, TimeSpan unreachableFor, string reason);

  [LoggerMessage(EventId = 6, Level = LogLevel.Debug,
    Message = "The datastore's probe went unanswered while this instance's own statements were answered: it is busy, not lost")]
  static partial void LogBusy(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 7, Level = LogLevel.Information,
    Message = "The datastore's probe went unanswered ({Reason}, {Unanswered} of {Limit} in a row); it is asked again before anything is done")]
  static partial void LogUnanswered(ILogger logger, Exception? exception, string reason, int unanswered, int limit);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "The operating state could not be brought in line with the datastore's connection; it is tried again after the next probe")]
  static partial void LogNotApplied(ILogger logger, Exception exception);
}
