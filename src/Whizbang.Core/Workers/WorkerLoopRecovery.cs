// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// What a long-running worker loop does with an exception that came out of one iteration: name what
/// it was, wait a bounded while, and go on.
/// </summary>
/// <remarks>
/// <para>
/// A loop that lets an exception out of <c>ExecuteAsync</c> stops the host, because the default
/// <c>HostOptions.BackgroundServiceExceptionBehavior</c> is <c>StopHost</c>. That is the right
/// default for a worker that cannot run at all, and the wrong outcome for a deadlock against a
/// sibling instance's schema DDL, which the next attempt would win: an instance leaves a fleet for
/// the length of a restart over a failure that had already passed. Every loop therefore catches per
/// iteration and asks this what it caught — a <see cref="TransientDatabaseFailure"/> is reported
/// with its reason, anything else is reported as the defect it is — and continues either way,
/// because a stopped host reports nothing at all.
/// </para>
/// <para>
/// The wait grows from <see cref="DEFAULT_FLOOR"/> toward <see cref="DEFAULT_CEILING"/> while
/// failures keep coming and snaps back to the floor the moment an iteration succeeds
/// (<see cref="Recovered"/>), so a database that is unreachable is asked about once a ceiling rather
/// than as fast as the loop can spin. It is taken on the caller's <see cref="TimeProvider"/>, so a
/// test drives the backoff instead of living through it. One instance may be shared by several loops
/// of the same worker: the cadence then belongs to the worker rather than to each loop.
/// </para>
/// <para>
/// Each wait is drawn with full jitter under that bound (#2915), so the instances of a fleet that failed together do
/// not retry together. A refused connection (too many connections, or a server not yet accepting them) waits at least
/// <see cref="RefusalFloor"/>, and with an <see cref="Availability"/> the loop also waits out the instance's shared
/// unavailability window and reports to it, so its components back off as one.
/// </para>
/// <para>
/// The reports are the caller's own <c>LoggerMessage</c> methods, passed in, so each worker keeps its
/// own event ids and wording while the decision of which one to use lives here and only here.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/WorkerLoopRecoveryTests.cs</tests>
public sealed class WorkerLoopRecovery {
#pragma warning disable CA1707 // Repo style: public const/static-readonly fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The wait after the first failure of a run.</summary>
  public static readonly TimeSpan DEFAULT_FLOOR = TimeSpan.FromMilliseconds(250);

  /// <summary>The longest wait a run of failures reaches.</summary>
  public static readonly TimeSpan DEFAULT_CEILING = TimeSpan.FromSeconds(30);
#pragma warning restore CA1707

  private readonly TimeProvider _timeProvider;
  private readonly FullJitterBackoff _backoff;
  private readonly Lock _gate = new();

  /// <summary>Creates a recovery with the default backoff bounds.</summary>
  /// <param name="timeProvider">The clock the backoff is waited on.</param>
  public WorkerLoopRecovery(TimeProvider timeProvider)
    : this(timeProvider, DEFAULT_FLOOR, DEFAULT_CEILING) { }

  /// <summary>Creates a recovery with explicit backoff bounds.</summary>
  /// <param name="timeProvider">The clock the backoff is waited on.</param>
  /// <param name="floor">The wait after the first failure of a run.</param>
  /// <param name="ceiling">The longest wait a run of failures reaches.</param>
  public WorkerLoopRecovery(TimeProvider timeProvider, TimeSpan floor, TimeSpan ceiling)
    : this(timeProvider, floor, ceiling, jitter: null) { }

  /// <summary>Creates a recovery with explicit backoff bounds and a fixed random draw.</summary>
  /// <param name="timeProvider">The clock the backoff is waited on.</param>
  /// <param name="floor">The bound of the wait after the first failure of a run.</param>
  /// <param name="ceiling">The largest bound a run of failures reaches.</param>
  /// <param name="jitter">The random draw each wait is taken with, in [0, 1); null draws at random.</param>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/WorkerLoopRecoveryJitterTests.cs</tests>
  public WorkerLoopRecovery(TimeProvider timeProvider, TimeSpan floor, TimeSpan ceiling, Func<double>? jitter) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    _timeProvider = timeProvider;
    _backoff = new FullJitterBackoff(floor, ceiling, jitter);
  }

  /// <summary>
  /// The shortest wait after a refused connection (SQLSTATE 53300 or 57P03). Default
  /// <see cref="DatabaseAvailabilityOptions.DefaultRefusalFloor"/>.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/WorkerLoopRecoveryJitterTests.cs</tests>
  public TimeSpan RefusalFloor { get; init; } = DatabaseAvailabilityOptions.DefaultRefusalFloor;

  /// <summary>
  /// The instance's shared database-unavailable state; null keeps the loop's own backoff only. A failure is reported to
  /// it and its window is waited out; <see cref="Recovered"/> reports success.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/WorkerLoopRecoveryJitterTests.cs</tests>
  public IDatabaseAvailability? Availability { get; init; }

  /// <summary>The bound the next failure's wait is drawn under.</summary>
  public TimeSpan NextBackoff {
    get { lock (_gate) { return _backoff.Bound; } }
  }

  /// <summary>
  /// Reports <paramref name="exception"/> through whichever of the two reports fits what it is.
  /// </summary>
  /// <remarks>
  /// For a loop that already has a cadence of its own and only needs the classification. A loop with
  /// no cadence of its own uses <see cref="RecoverAsync"/>, which adds the wait.
  /// </remarks>
  /// <param name="exception">The exception the loop body threw.</param>
  /// <param name="reportTransient">Reports a database failure that passes, with its classification.</param>
  /// <param name="reportDefect">Reports anything else, which is a defect.</param>
  public static void Report(
      Exception exception,
      Action<TransientDatabaseFailure, Exception> reportTransient,
      Action<Exception> reportDefect) {
    ArgumentNullException.ThrowIfNull(exception);
    ArgumentNullException.ThrowIfNull(reportTransient);
    ArgumentNullException.ThrowIfNull(reportDefect);

    if (TransientDatabaseFailure.TryClassify(exception, out var transient)) {
      reportTransient(transient, exception);
    } else {
      reportDefect(exception);
    }
  }

  /// <summary>
  /// Reports <paramref name="exception"/> and waits the loop's backoff, so the caller can continue.
  /// </summary>
  /// <param name="exception">The exception the loop body threw.</param>
  /// <param name="reportTransient">Reports a database failure that passes, with its classification.</param>
  /// <param name="reportDefect">Reports anything else, which is a defect.</param>
  /// <param name="cancellationToken">The loop's stopping token; cancels the wait.</param>
  /// <returns>A task that completes when the loop may try again.</returns>
  public Task RecoverAsync(
      Exception exception,
      Action<TransientDatabaseFailure, Exception> reportTransient,
      Action<Exception> reportDefect,
      CancellationToken cancellationToken) {
    Report(exception, reportTransient, reportDefect);

    var floor = DatabaseAvailabilityOptions.RefusalFloorFor(exception, RefusalFloor);
    TimeSpan wait;
    lock (_gate) {
      wait = _backoff.Next(floor);
    }
    var shared = Availability?.ReportFailure(exception) ?? TimeSpan.Zero;
    return Task.Delay(shared > wait ? shared : wait, _timeProvider, cancellationToken);
  }

  /// <summary>Snaps the backoff back to its floor: an iteration succeeded, and the database answered it.</summary>
  public void Recovered() {
    lock (_gate) {
      _backoff.Reset();
    }
    Availability?.ReportSuccess();
  }
}
