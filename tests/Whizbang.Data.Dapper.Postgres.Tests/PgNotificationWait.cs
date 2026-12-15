// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Tests.PostgresNotifications;

/// <summary>
/// The one way a test waits for a PostgreSQL notification on a LISTENing connection (#3126).
/// </summary>
internal static class PgNotificationWait {
  /// <summary>The wait Npgsql offers: reads the connection until one asynchronous message arrives.</summary>
  private static readonly Func<NpgsqlConnection, CancellationToken, Task> _npgsqlWait =
    static (connection, cancellationToken) => connection.WaitAsync(cancellationToken);

  /// <summary>
  /// Waits on <paramref name="listener"/> until a notification arrives that <paramref name="match"/> accepts (any
  /// notification when it is null), and returns it; returns null once <paramref name="deadline"/> passes.
  /// </summary>
  /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
  public static Task<NpgsqlNotificationEventArgs?> TryWaitAsync(
      NpgsqlConnection listener, TimeSpan deadline, CancellationToken cancellationToken,
      Func<NpgsqlNotificationEventArgs, bool>? match = null) =>
    TryWaitAsync(listener, deadline, _npgsqlWait, cancellationToken, match);

  /// <summary>
  /// <see cref="TryWaitAsync(NpgsqlConnection, TimeSpan, CancellationToken, Func{NpgsqlNotificationEventArgs, bool}?)"/>
  /// parked on <paramref name="waitAsync"/> instead of Npgsql's wait, so a test can hand it a wait that never sees its
  /// cancellation, the way Npgsql's sometimes does not.
  /// </summary>
  public static async Task<NpgsqlNotificationEventArgs?> TryWaitAsync(
      NpgsqlConnection listener, TimeSpan deadline, Func<NpgsqlConnection, CancellationToken, Task> waitAsync,
      CancellationToken cancellationToken, Func<NpgsqlNotificationEventArgs, bool>? match = null) {
    NpgsqlNotificationEventArgs? matched = null;
    void onNotification(object sender, NpgsqlNotificationEventArgs e) {
      if (matched is null && (match?.Invoke(e) ?? true)) {
        matched = e;
      }
    }
    using var expiry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    expiry.CancelAfter(deadline);
    listener.Notification += onNotification;
    try {
      while (matched is null && !expiry.IsCancellationRequested) {
        try {
          await waitAsync(listener, expiry.Token);
        } catch (OperationCanceledException) when (expiry.IsCancellationRequested) {
          // The deadline or the caller ended the wait; decided below.
        }
      }
    } finally {
      listener.Notification -= onNotification;
    }
    if (matched is not null) {
      return matched;
    }
    cancellationToken.ThrowIfCancellationRequested();
    return null;
  }

  /// <summary>
  /// Waits as <see cref="TryWaitAsync(NpgsqlConnection, TimeSpan, CancellationToken, Func{NpgsqlNotificationEventArgs, bool}?)"/>
  /// does, and fails with a <see cref="TimeoutException"/> naming <paramref name="expectation"/> when the deadline passes.
  /// </summary>
  public static Task<NpgsqlNotificationEventArgs> ExpectAsync(
      NpgsqlConnection listener, TimeSpan deadline, string expectation, CancellationToken cancellationToken,
      Func<NpgsqlNotificationEventArgs, bool>? match = null) =>
    ExpectAsync(listener, deadline, expectation, _npgsqlWait, cancellationToken, match);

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
  public static Task WaitIgnoringCancellationAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
    connection.WaitAsync(CancellationToken.None);
}
