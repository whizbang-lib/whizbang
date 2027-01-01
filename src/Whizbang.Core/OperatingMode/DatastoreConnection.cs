// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Globalization;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Workers;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// Asks the datastore whether it answers (#2988): opens a connection the way the service's own work does and runs one
/// trivial statement. A database driver registers it; without one the instance never disconnects.
/// </summary>
/// <docs>operations/operating-mode/disconnected#probing</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/DatastoreConnectionMonitorTests.cs</tests>
public interface IDatastoreProbe {
  /// <summary>Completes when the datastore answered; throws the driver's own error when it did not.</summary>
  /// <param name="cancellationToken">Canceled at the probe's timeout, and when the host stops.</param>
  /// <returns>A task that completes when the datastore answered.</returns>
  Task ProbeAsync(CancellationToken cancellationToken);

  /// <summary>
  /// How many statements the datastore has answered this process so far, the probe's own included. A probe that goes
  /// unanswered while this moves met a busy datastore, not a lost one. A probe that cannot tell leaves it at zero.
  /// </summary>
  long AnswersSeen => 0;
}

/// <summary>
/// Why the datastore cannot be reached (#2988): a small closed set, so it is safe as a metric tag. The error's own text
/// is only logged.
/// </summary>
/// <docs>operations/operating-mode/disconnected#reasons</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/DatastoreFailureReasonsTests.cs</tests>
public static class DatastoreFailureReasons {
  /// <summary>The datastore is reachable: what the gauge carries while the instance is connected.</summary>
  public const string NONE = "none";

  /// <summary>Nothing listens at the datastore's address.</summary>
  public const string CONNECTION_REFUSED = "connection_refused";

  /// <summary>No connection, or no answer on one, within the time allowed.</summary>
  public const string CONNECT_TIMEOUT = "connect_timeout";

  /// <summary>The datastore's host name does not resolve, or no route leads to it.</summary>
  public const string HOST_UNREACHABLE = "host_unreachable";

  /// <summary>The datastore refused the credentials.</summary>
  public const string AUTHENTICATION_FAILED = "authentication_failed";

  /// <summary>This instance's own connection pool had no connection to give.</summary>
  public const string POOL_EXHAUSTED = "pool_exhausted";

  /// <summary>The server has no connection slot, or another resource, left.</summary>
  public const string SERVER_OVERLOADED = "server_overloaded";

  /// <summary>The server is shutting down, starting up or recovering.</summary>
  public const string SERVER_SHUTTING_DOWN = "server_shutting_down";

  /// <summary>An open connection was lost.</summary>
  public const string CONNECTION_LOST = "connection_lost";

  /// <summary>Anything else; the log has the error.</summary>
  public const string OTHER = "other";

  /// <summary>Every reason a failure can have.</summary>
  public static IReadOnlyList<string> All { get; } = [
    CONNECTION_REFUSED, CONNECT_TIMEOUT, HOST_UNREACHABLE, AUTHENTICATION_FAILED, POOL_EXHAUSTED, SERVER_OVERLOADED,
    SERVER_SHUTTING_DOWN, CONNECTION_LOST, OTHER,
  ];

  /// <summary>
  /// Whether <paramref name="reason"/> alone proves that the datastore cannot be reached: nothing listens, no route leads
  /// to it, or the server says it is going down or not up yet. Every other reason (a timeout, no connection to give, a
  /// dropped session, refused credentials) is also what a busy datastore, or one session of a healthy one, looks like.
  /// </summary>
  /// <param name="reason">One of <see cref="All"/>.</param>
  /// <returns>Whether it is conclusive.</returns>
  public static bool IsConclusive(string reason) => reason is CONNECTION_REFUSED or HOST_UNREACHABLE or SERVER_SHUTTING_DOWN;

  /// <summary>
  /// The reason an exception stands for, read from the SQLSTATE and the socket error anywhere in it, outermost first.
  /// </summary>
  /// <param name="exception">What the attempt to reach the datastore threw.</param>
  /// <returns>One of <see cref="All"/>.</returns>
  public static string Of(Exception exception) {
    ArgumentNullException.ThrowIfNull(exception);
    for (var current = exception; current is not null; current = current.InnerException) {
      var reason = current switch {
        DbException db => _ofDatabase(db),
        SocketException socket => _ofSocket(socket.SocketErrorCode),
        TimeoutException or OperationCanceledException => CONNECT_TIMEOUT,
        IOException when current.InnerException is null => CONNECTION_LOST,
        _ => null,
      };
      if (reason is not null) {
        return reason;
      }
    }
    return OTHER;
  }

  private static string? _ofDatabase(DbException exception) => exception.SqlState switch {
    { } state when state.StartsWith("28", StringComparison.Ordinal) => AUTHENTICATION_FAILED,
    { } state when state.StartsWith("57P", StringComparison.Ordinal) => SERVER_SHUTTING_DOWN,
    { } state when state.StartsWith("53", StringComparison.Ordinal) => SERVER_OVERLOADED,
    { } state when state.StartsWith("08", StringComparison.Ordinal) => CONNECTION_LOST,
    // ADO.NET has no code for it: the drivers report their own exhausted pool as a timeout whose message says so.
    _ when exception.Message.Contains("pool has been exhausted", StringComparison.OrdinalIgnoreCase) => POOL_EXHAUSTED,
    _ => null,
  };

  private static string _ofSocket(SocketError error) => error switch {
    SocketError.ConnectionRefused => CONNECTION_REFUSED,
    SocketError.TimedOut => CONNECT_TIMEOUT,
    SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData
      or SocketError.HostUnreachable or SocketError.NetworkUnreachable => HOST_UNREACHABLE,
    _ => CONNECTION_LOST,
  };
}

/// <summary>How the instance watches its datastore (#2988), bound from <c>Whizbang:DatastoreConnection</c>.</summary>
/// <docs>operations/operating-mode/disconnected#settings</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/DatastoreConnectionOptionsTests.cs</tests>
public sealed class DatastoreConnectionOptions {
  /// <summary>The configuration section the options bind from.</summary>
  public const string SECTION = "Whizbang:DatastoreConnection";

  /// <summary>Whether the instance watches its datastore and disconnects when it is lost. Default true.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>How long between probes while the datastore answers. Default five seconds.</summary>
  public TimeSpan ProbeInterval { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>How long between probes while it does not. Default five seconds.</summary>
  public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>How long one probe may take before it counts as failed. Default five seconds.</summary>
  public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>
  /// The shortest time between two probes when the instance's own work reports a failure and asks for one early, and the
  /// time to the next probe after one that went unanswered and proved nothing. Default one second.
  /// </summary>
  public TimeSpan MinProbeSpacing { get; set; } = TimeSpan.FromSeconds(1);

  /// <summary>
  /// How many probes in a row must go unanswered before the datastore counts as unreachable, when nothing proves it (a
  /// timeout, a dropped session, no connection to give). Each is made <see cref="MinProbeSpacing"/> after the last, and
  /// none counts while the instance's own statements are answered. A refused connection, an unreachable host or a server
  /// that is shutting down counts at once. Default three.
  /// </summary>
  public int UnansweredProbes { get; set; } = 3;

  /// <summary>
  /// How long the datastore must stay unreachable, measured from the first failed probe, before the instance enters
  /// Disconnected. Null, the default, uses the health checks' window (<c>Whizbang:Health:FaultAfter</c>, 30 seconds), so
  /// the mode and readiness agree. Pulling messages stops as soon as the datastore counts as unreachable, whatever this is.
  /// </summary>
  public TimeSpan? FaultWindow { get; set; }
}

/// <summary>Rejects a <see cref="DatastoreConnectionOptions"/> setting the monitor could not honor, naming its key.</summary>
/// <docs>operations/operating-mode/disconnected#settings</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/DatastoreConnectionOptionsTests.cs</tests>
public sealed class DatastoreConnectionOptionsValidator : IValidateOptions<DatastoreConnectionOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, DatastoreConnectionOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = new List<string>();
    _positive(failures, nameof(options.ProbeInterval), options.ProbeInterval);
    _positive(failures, nameof(options.RetryInterval), options.RetryInterval);
    _positive(failures, nameof(options.ProbeTimeout), options.ProbeTimeout);
    _notNegative(failures, nameof(options.MinProbeSpacing), options.MinProbeSpacing);
    _notNegative(failures, nameof(options.FaultWindow), options.FaultWindow ?? TimeSpan.Zero);
    if (options.UnansweredProbes < 1) {
      failures.Add(string.Create(CultureInfo.InvariantCulture,
        $"{DatastoreConnectionOptions.SECTION}:{nameof(options.UnansweredProbes)} must be at least one; it is {options.UnansweredProbes}."));
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static void _positive(List<string> failures, string key, TimeSpan value) {
    if (value <= TimeSpan.Zero) {
      failures.Add(_failure(key, "must be greater than zero", value));
    }
  }

  private static void _notNegative(List<string> failures, string key, TimeSpan value) {
    if (value < TimeSpan.Zero) {
      failures.Add(_failure(key, "must not be negative", value));
    }
  }

  private static string _failure(string key, string rule, TimeSpan value) =>
    string.Create(CultureInfo.InvariantCulture, $"{DatastoreConnectionOptions.SECTION}:{key} {rule}; it is {value}.");
}

/// <summary>What this instance last found out about its datastore (#2988).</summary>
/// <param name="Reachable">Whether the datastore answers.</param>
/// <param name="Disconnected">Whether it has been unreachable for the whole fault window, so the instance refuses work.</param>
/// <param name="Reason">Why it cannot be reached (<see cref="DatastoreFailureReasons"/>); <c>none</c> while it can.</param>
/// <param name="Since">When it was first found unreachable; null while it answers.</param>
/// <docs>operations/operating-mode/disconnected</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/DatastoreConnectionMonitorTests.cs</tests>
public sealed record DatastoreCondition(bool Reachable, bool Disconnected, string Reason, DateTimeOffset? Since) {
  /// <summary>The datastore answers.</summary>
  public static DatastoreCondition Connected { get; } = new(true, false, DatastoreFailureReasons.NONE, null);
}

/// <summary>
/// This instance's datastore connection as the transport sees it (#2988). Every subscription the transport guard hands out
/// receives only while it is reachable, so no consumer has to remember to stop. Local to the instance and never
/// persisted: another instance may still reach the datastore.
/// </summary>
/// <docs>operations/operating-mode/disconnected#pulling-stops-first</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/DatastoreGatedSubscriptionTests.cs</tests>
internal sealed class DatastoreConnection {
  private readonly Lock _lock = new();
  private TaskCompletionSource _reachable = _completed();

  /// <summary>Whether messages may be pulled: the datastore answers, and the operating state has been told so.</summary>
  public bool IsReachable {
    get {
      lock (_lock) {
        return _reachable.Task.IsCompleted;
      }
    }
  }

  /// <summary>
  /// Raised when reachability changes, and again on each failed probe while it is lost, so a subscription that could not
  /// be paused is paused by the next one. A handler reads <see cref="IsReachable"/>, never an order of calls.
  /// </summary>
  public event Action Changed = static () => { };

  /// <summary>Raised when the instance's own work met a database failure: the monitor probes early instead of waiting.</summary>
  public event Action Suspected = static () => { };

  /// <summary>Completes when the datastore is reachable: at once when it is.</summary>
  /// <param name="cancellationToken">Ends the wait.</param>
  /// <returns>A task that completes when it is reachable.</returns>
  public Task WhenReachableAsync(CancellationToken cancellationToken) {
    lock (_lock) {
      return _reachable.Task.WaitAsync(cancellationToken);
    }
  }

  /// <summary>Asks for an early probe when <paramref name="exception"/> is the database failing; anything else says nothing.</summary>
  /// <param name="exception">What the work threw.</param>
  public void Suspect(Exception exception) {
    if (TransientDatabaseFailure.IsTransient(exception)) {
      Suspected();
    }
  }

  /// <summary>Records what the monitor found, telling nobody yet: <see cref="Notify"/> does.</summary>
  /// <param name="reachable">Whether the datastore answers.</param>
  /// <returns>Whether that is a change.</returns>
  internal bool Mark(bool reachable) {
    lock (_lock) {
      if (reachable) {
        return _reachable.TrySetResult();
      }
      if (!_reachable.Task.IsCompleted) {
        return false;
      }
      _reachable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      return true;
    }
  }

  /// <summary>Has every subscription follow what was last recorded.</summary>
  internal void Notify() => Changed();

  private static TaskCompletionSource _completed() {
    var completed = new TaskCompletionSource();
    completed.SetResult();
    return completed;
  }
}
