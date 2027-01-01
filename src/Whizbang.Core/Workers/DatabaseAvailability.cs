// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>
/// One instance's shared answer to "is the database taking connections right now?", so the components that connect to
/// it back off together instead of each retrying on a schedule of its own.
/// </summary>
/// <remarks>
/// <para>
/// When the server goes away or refuses connections, every component of an instance (the wake probes, the LISTEN
/// connection, the schema initializer, the startup permits, the worker loops) finds out on its own. Each retrying on its
/// own schedule multiplies the instance's connection attempts by the number of components, and a fleet of instances
/// multiplies that again; a server that is out of memory or out of connection slots is kept down by the attempts
/// themselves. A component reports what its attempt met here: a failure that says the server is unavailable (a lost or
/// refused connection, a server out of resources) opens one backoff window for the whole instance, drawn with full
/// jitter so the fleet does not retry in step, and a component about to connect waits out
/// <see cref="WaitBeforeAttempt"/> first. The first success closes the window.
/// </para>
/// <para>
/// A failure that says nothing about the server's availability (a deadlock, a timeout, a defect) changes nothing here;
/// the component handles it with its own backoff.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures#database-unavailable</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DatabaseAvailabilityTests.cs</tests>
public interface IDatabaseAvailability {
  /// <summary>Whether the database is taking connections, as far as this instance last found.</summary>
  bool IsAvailable { get; }

  /// <summary>
  /// How long a component should wait before its next attempt: zero while the database is available or once the
  /// current backoff window has passed.
  /// </summary>
  TimeSpan WaitBeforeAttempt { get; }

  /// <summary>
  /// Reports a failed attempt. A failure that says the database is unavailable marks it so and returns the wait before
  /// this caller's next attempt (the remainder of the window already open, or a new, longer window); any other failure
  /// leaves the state alone and returns <see cref="TimeSpan.Zero"/>.
  /// </summary>
  /// <param name="exception">What the attempt threw.</param>
  /// <returns>The wait before the next attempt, or zero when the failure is not the database being unavailable.</returns>
  TimeSpan ReportFailure(Exception exception);

  /// <summary>Reports an attempt that reached the database: the state is available again and the backoff resets.</summary>
  void ReportSuccess();

  /// <summary>Raised on every change of <see cref="IsAvailable"/>, with the new value, outside any lock.</summary>
  event Action<bool>? AvailabilityChanged;
}

/// <summary>
/// The backoff the instance's shared <see cref="IDatabaseAvailability"/> waits by, bound from
/// <c>Whizbang:DatabaseAvailability</c>.
/// </summary>
/// <docs>operations/configuration/configuration-reference#databaseavailabilityoptions</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DatabaseAvailabilityTests.cs</tests>
public sealed class DatabaseAvailabilityOptions {
  /// <summary>The configuration section the options bind from.</summary>
  public const string SECTION = "Whizbang:DatabaseAvailability";

  /// <summary>The default <see cref="RefusalFloor"/>: five seconds.</summary>
  public static readonly TimeSpan DefaultRefusalFloor = TimeSpan.FromSeconds(5);

  /// <summary>The bound of the first wait once the database is found unavailable. Default one second.</summary>
  public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromSeconds(1);

  /// <summary>The largest bound a run of unavailability reaches. Default one minute.</summary>
  public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(1);

  /// <summary>
  /// The shortest wait after the server refused the connection outright: too many connections (SQLSTATE 53300) or not
  /// accepting connections yet (57P03, a server starting up or recovering). Retrying sooner only adds to the load that
  /// made it refuse. Default five seconds.
  /// </summary>
  public TimeSpan RefusalFloor { get; set; } = DefaultRefusalFloor;

  /// <summary>The floor a failure asks for: <see cref="RefusalFloor"/> for a refused connection, zero otherwise.</summary>
  /// <param name="exception">What the attempt threw.</param>
  /// <returns>The floor.</returns>
  public TimeSpan FloorFor(Exception exception) => RefusalFloorFor(exception, RefusalFloor);

  /// <summary>The floor a failure asks for, given the refusal floor: the floor for a refused connection, zero otherwise.</summary>
  /// <param name="exception">What the attempt threw.</param>
  /// <param name="refusalFloor">The floor a refused connection asks for.</param>
  /// <returns>The floor.</returns>
  public static TimeSpan RefusalFloorFor(Exception exception, TimeSpan refusalFloor) {
    ArgumentNullException.ThrowIfNull(exception);
    return TransientDatabaseFailure.TryClassify(exception, out var failure) && failure.RefusesConnections
      ? refusalFloor
      : TimeSpan.Zero;
  }
}

/// <summary>
/// Rejects a <see cref="DatabaseAvailabilityOptions"/> setting no backoff could honor, naming its configuration key.
/// </summary>
/// <docs>operations/configuration/configuration-reference#databaseavailabilityoptions</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DatabaseAvailabilityTests.cs</tests>
public sealed class DatabaseAvailabilityOptionsValidator : IValidateOptions<DatabaseAvailabilityOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, DatabaseAvailabilityOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = new List<string>();
    if (options.InitialBackoff <= TimeSpan.Zero) {
      failures.Add(_failure(nameof(options.InitialBackoff), "must be greater than zero", options.InitialBackoff));
    }
    if (options.MaxBackoff < options.InitialBackoff) {
      failures.Add(_failure(nameof(options.MaxBackoff), "must be at least InitialBackoff", options.MaxBackoff));
    }
    if (options.RefusalFloor < TimeSpan.Zero) {
      failures.Add(_failure(nameof(options.RefusalFloor), "must not be negative", options.RefusalFloor));
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static string _failure(string key, string rule, object value) =>
    string.Create(CultureInfo.InvariantCulture, $"{DatabaseAvailabilityOptions.SECTION}:{key} {rule}; it is {value}.");
}

/// <summary>The default <see cref="IDatabaseAvailability"/>: one per instance, on the instance's clock.</summary>
/// <docs>fundamentals/workers/transient-database-failures#database-unavailable</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DatabaseAvailabilityTests.cs</tests>
public sealed class DatabaseAvailability : IDatabaseAvailability {
  private readonly TimeProvider _time;
  private readonly TimeSpan _refusalFloor;
  private readonly FullJitterBackoff _backoff;
  private readonly Lock _gate = new();
  private bool _available = true;
  private DateTimeOffset _retryAt;

  /// <summary>Creates the state, available.</summary>
  /// <param name="options">The backoff.</param>
  /// <param name="timeProvider">The clock windows are measured on.</param>
  /// <param name="jitter">The random draw, in [0, 1); null draws at random. A test fixes it.</param>
  public DatabaseAvailability(DatabaseAvailabilityOptions options, TimeProvider timeProvider, Func<double>? jitter = null) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(timeProvider);
    _time = timeProvider;
    _refusalFloor = options.RefusalFloor;
    _backoff = new FullJitterBackoff(options.InitialBackoff, options.MaxBackoff, jitter);
  }

  /// <inheritdoc />
  public event Action<bool>? AvailabilityChanged;

  /// <inheritdoc />
  public bool IsAvailable {
    get { lock (_gate) { return _available; } }
  }

  /// <inheritdoc />
  public TimeSpan WaitBeforeAttempt {
    get {
      lock (_gate) {
        return _available ? TimeSpan.Zero : _remaining(_time.GetUtcNow());
      }
    }
  }

  /// <inheritdoc />
  public TimeSpan ReportFailure(Exception exception) {
    ArgumentNullException.ThrowIfNull(exception);
    if (!TransientDatabaseFailure.TryClassify(exception, out var failure) || !failure.MeansDatabaseUnavailable) {
      return TimeSpan.Zero;
    }
    bool changed;
    TimeSpan wait;
    lock (_gate) {
      var now = _time.GetUtcNow();
      changed = _available;
      _available = false;
      wait = _remaining(now);
      if (wait == TimeSpan.Zero) {
        // No window open, or the last one passed and this attempt failed again: a new, longer window.
        wait = _backoff.Next(failure.RefusesConnections ? _refusalFloor : TimeSpan.Zero);
        _retryAt = now + wait;
      }
    }
    if (changed) {
      AvailabilityChanged?.Invoke(false);
    }
    return wait;
  }

  /// <inheritdoc />
  public void ReportSuccess() {
    lock (_gate) {
      if (_available) {
        return;
      }
      _available = true;
      _retryAt = default;
      _backoff.Reset();
    }
    AvailabilityChanged?.Invoke(true);
  }

  private TimeSpan _remaining(DateTimeOffset now) => _retryAt > now ? _retryAt - now : TimeSpan.Zero;
}
