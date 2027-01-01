// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using Npgsql;

namespace Whizbang.Tests.PostgresNotifications;

/// <summary>
/// The one way a test waits for a PostgreSQL notification on a LISTENing connection (#3126).
/// </summary>
/// <remarks>
/// <para>
/// A wait that relies on canceling Npgsql's wait can hang (#3124). Npgsql 10.0.1's wait checks its token and then re-arms
/// the read's own cancellation source, and re-arming discards a cancel delivered in between, so the wait goes on reading
/// an idle socket until some other message arrives, and its test hangs to the run's timeout instead of failing at its
/// deadline. So the wait also listens on a wake channel of its own, and when the deadline passes or the caller cancels it
/// sends a notification there from another connection: the notification reaches the listener whether its wait is
/// reading, about to read or has just returned.
/// </para>
/// <para>
/// No test calls <c>NpgsqlConnection.Wait</c> or <c>WaitAsync</c> directly: every test project bans them
/// (<c>BannedSymbols.Tests.Npgsql.txt</c>, RS0030), and a guard test reads every method's IL and fails on a call outside
/// this type or a <see cref="CharacterizesNpgsqlWaitAttribute"/> class.
/// </para>
/// </remarks>
internal static class PgNotificationWait {
  /// <summary>
  /// The wait Npgsql offers: reads the connection until one asynchronous message arrives. The default for the
  /// <c>waitAsync</c> seams, and on its own no guard against a lost cancel.
  /// </summary>
  public static Task NpgsqlWaitAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
#pragma warning disable RS0030 // the helper is the one place a test calls Npgsql's wait, wrapped in the wake (#3126)
    connection.WaitAsync(cancellationToken);
#pragma warning restore RS0030

  /// <summary>
  /// Waits on <paramref name="listener"/> until a notification arrives that <paramref name="match"/> accepts (any
  /// notification when it is null), and returns it; returns null once <paramref name="deadline"/> passes.
  /// </summary>
  /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
  public static Task<NpgsqlNotificationEventArgs?> TryWaitAsync(
      NpgsqlConnection listener, TimeSpan deadline, CancellationToken cancellationToken,
      Func<NpgsqlNotificationEventArgs, bool>? match = null) =>
    TryWaitAsync(listener, deadline, NpgsqlWaitAsync, cancellationToken, match);

  /// <summary>
  /// <see cref="TryWaitAsync(NpgsqlConnection, TimeSpan, CancellationToken, Func{NpgsqlNotificationEventArgs, bool}?)"/>
  /// parked on <paramref name="waitAsync"/> instead of Npgsql's wait, so a test can hand it a wait that never sees its
  /// cancellation, the way Npgsql's sometimes does not.
  /// </summary>
  public static async Task<NpgsqlNotificationEventArgs?> TryWaitAsync(
      NpgsqlConnection listener, TimeSpan deadline, Func<NpgsqlConnection, CancellationToken, Task> waitAsync,
      CancellationToken cancellationToken, Func<NpgsqlNotificationEventArgs, bool>? match = null) {
    var listening = _listening.GetValue(listener, static _ => new Listening());
    if (listening.Claim(match) is { } earlier) {
      return earlier;
    }
    // A wake an earlier wait sent can still be unread on the connection; only this wait's own ends it.
    var waiter = new Waiter(Guid.NewGuid().ToString("N"), match);
    listening.Current = waiter;
    try {
      await listening.EnsureListeningAsync(listener, cancellationToken);
      using var expiry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      var wake = Task.CompletedTask;
      await using (expiry.Token.Register(() => wake = _wakeAsync(listener, listening.WakeChannel, waiter.Token))) {
        expiry.CancelAfter(deadline);
        while (waiter.Matched is null && !waiter.Woken) {
          try {
            await waitAsync(listener, expiry.Token);
          } catch (OperationCanceledException) when (expiry.IsCancellationRequested) {
            // Npgsql saw the cancel this time; the wake sent with it is passed over by a later wait.
            break;
          }
        }
      }
      // Surfaces a wake that failed to send.
      await wake;
    } finally {
      listening.Current = null;
    }
    if (waiter.Matched is { } matched) {
      return matched;
    }
    cancellationToken.ThrowIfCancellationRequested();
    return null;
  }

  private static readonly ConditionalWeakTable<NpgsqlConnection, Listening> _listening = [];

  /// <summary>One wait in progress: what it accepts, and what ended it.</summary>
  private sealed class Waiter(string token, Func<NpgsqlNotificationEventArgs, bool>? match) {
    public string Token { get; } = token;
    public Func<NpgsqlNotificationEventArgs, bool>? Match { get; } = match;
    public NpgsqlNotificationEventArgs? Matched { get; set; }
    public bool Woken { get; set; }
  }

  /// <summary>
  /// What the helper keeps for one connection: its wake channel, and the notifications a wait read beyond the one it
  /// returned. Npgsql's wait hands over one notification per call and leaves the rest for the next, but the LISTEN this
  /// helper sends reads every notification already on the wire; keeping the extra ones gives each later wait the one
  /// Npgsql's own wait would have.
  /// </summary>
  private sealed class Listening {
    private readonly List<NpgsqlNotificationEventArgs> _unclaimed = [];
    private bool _isListening;
    private bool _subscribed;

    public string WakeChannel { get; private set; } = "";
    public Waiter? Current { get; set; }

    /// <summary>Takes the earliest kept notification <paramref name="match"/> accepts.</summary>
    public NpgsqlNotificationEventArgs? Claim(Func<NpgsqlNotificationEventArgs, bool>? match) {
      var index = _unclaimed.FindIndex(e => match?.Invoke(e) ?? true);
      if (index < 0) {
        return null;
      }
      var claimed = _unclaimed[index];
      _unclaimed.RemoveAt(index);
      return claimed;
    }

    /// <summary>
    /// LISTENs on the wake channel once per open: closing the connection ends its LISTENs, and a pooled session is reset
    /// with them discarded even when it reopens on the same server process.
    /// </summary>
    public async Task EnsureListeningAsync(NpgsqlConnection listener, CancellationToken cancellationToken) {
      if (!_subscribed) {
        // Subscribed before the LISTEN: a notification already on the wire is raised while that command reads.
        listener.Notification += _onNotification;
        listener.StateChange += (_, change) => _isListening &= change.CurrentState != ConnectionState.Closed;
        _subscribed = true;
      }
      if (_isListening) {
        return;
      }
      // The backend's process id is unique among the server's live sessions, so no other wait hears this one's wake.
      WakeChannel = "wh_test_wake_" + listener.ProcessID.ToString(CultureInfo.InvariantCulture);
      await using (var listen = new NpgsqlCommand($"LISTEN \"{WakeChannel}\"", listener)) {
        await listen.ExecuteNonQueryAsync(cancellationToken);
      }
      _isListening = true;
    }

    private void _onNotification(object sender, NpgsqlNotificationEventArgs e) {
      if (Current is not { } waiter) {
        // Read outside a wait, by the test's own command: Npgsql's wait would not have handed it over either.
        return;
      }
      if (e.Channel == WakeChannel) {
        waiter.Woken |= e.Payload == waiter.Token;
      } else if (waiter.Matched is not null) {
        _unclaimed.Add(e);
      } else if (waiter.Match?.Invoke(e) ?? true) {
        waiter.Matched = e;
      }
    }
  }

  /// <summary>
  /// Sends <paramref name="wakeToken"/> on <paramref name="wakeChannel"/> from a connection of its own, which ends the
  /// listener's wait whether it is reading, about to read or has just returned.
  /// </summary>
  /// <remarks>
  /// The connection is cloned from the listener because its connection string no longer carries the password once open.
  /// It never enlists in an ambient <see cref="System.Transactions.TransactionScope"/>: a wake sent inside the scope
  /// would be held back until the scope commits.
  /// </remarks>
  private static async Task _wakeAsync(NpgsqlConnection listener, string wakeChannel, string wakeToken) {
    var unenlisted = new NpgsqlConnectionStringBuilder(listener.ConnectionString) { Enlist = false }.ConnectionString;
    await using var connection = await listener.CloneWithAsync(unenlisted, CancellationToken.None);
    await connection.OpenAsync(CancellationToken.None);
    await using var notify = new NpgsqlCommand("SELECT pg_notify(@channel, @payload)", connection);
    notify.Parameters.AddWithValue("channel", wakeChannel);
    notify.Parameters.AddWithValue("payload", wakeToken);
    _ = await notify.ExecuteScalarAsync(CancellationToken.None);
  }

  /// <summary>
  /// Waits as <see cref="TryWaitAsync(NpgsqlConnection, TimeSpan, CancellationToken, Func{NpgsqlNotificationEventArgs, bool}?)"/>
  /// does, and fails with a <see cref="TimeoutException"/> naming <paramref name="expectation"/> when the deadline passes.
  /// </summary>
  public static Task<NpgsqlNotificationEventArgs> ExpectAsync(
      NpgsqlConnection listener, TimeSpan deadline, string expectation, CancellationToken cancellationToken,
      Func<NpgsqlNotificationEventArgs, bool>? match = null) =>
    ExpectAsync(listener, deadline, expectation, NpgsqlWaitAsync, cancellationToken, match);

  /// <summary>
  /// <see cref="ExpectAsync(NpgsqlConnection, TimeSpan, string, CancellationToken, Func{NpgsqlNotificationEventArgs, bool}?)"/>
  /// parked on <paramref name="waitAsync"/> instead of Npgsql's wait.
  /// </summary>
  public static async Task<NpgsqlNotificationEventArgs> ExpectAsync(
      NpgsqlConnection listener, TimeSpan deadline, string expectation,
      Func<NpgsqlConnection, CancellationToken, Task> waitAsync, CancellationToken cancellationToken,
      Func<NpgsqlNotificationEventArgs, bool>? match = null) =>
    await TryWaitAsync(listener, deadline, waitAsync, cancellationToken, match)
      ?? throw new TimeoutException(
        $"Expected {expectation}, but no such notification reached the listening connection within {deadline.TotalSeconds:0.###} s.");

  /// <summary>
  /// A wait that never sees its cancellation: what Npgsql's wait does when it loses a cancel (#3124), made certain
  /// instead of rare, for tests that prove a wait still ends.
  /// </summary>
  public static Task<bool> WaitIgnoringCancellationAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
#pragma warning disable RS0030 // the simulated lost cancel tests hand to the helper's seam; never a test's own wait (#3126)
    connection.WaitAsync(Timeout.InfiniteTimeSpan, CancellationToken.None);
#pragma warning restore RS0030
}

/// <summary>
/// Marks a test class that calls Npgsql's wait directly because Npgsql's wait is what it tests, not a way to receive a
/// notification. The guard against direct waits (#3126) passes over the class it marks.
/// </summary>
/// <param name="reason">Why the class needs Npgsql's own wait.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class CharacterizesNpgsqlWaitAttribute(string reason) : Attribute {
  /// <summary>Why the class needs Npgsql's own wait.</summary>
  public string Reason { get; } = reason;
}
