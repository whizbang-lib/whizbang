// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Transactions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Tests.PostgresNotifications;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3126: the wait every test uses for a PostgreSQL notification must end at its deadline, and when its caller cancels,
/// even when Npgsql's wait misses the cancellation. Npgsql 10.0.1's wait checks its token and then re-arms the read's own
/// cancellation source, and re-arming discards a cancel delivered in between (#3124), so a wait that relied on that cancel
/// alone went on reading an idle socket and hung its test to the five-minute timeout instead of failing at its deadline.
/// </summary>
public class PgNotificationWaitTests : PostgresTestBase {
  /// <summary>Fails a wait that hangs instead of hanging the run; a wait that ends finishes far inside it.</summary>
  private static readonly TimeSpan _hangBound = TimeSpan.FromSeconds(45);

  /// <summary>A deadline nothing will meet: no notification is ever sent, so it passes whatever the timing.</summary>
  private static readonly TimeSpan _shortDeadline = TimeSpan.FromMilliseconds(300);

  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(15);

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_WhenTheWaitMissesTheDeadline_StillReturnsNullAsync(CancellationToken cancellationToken) {
    await using var listener = await _openAsync(cancellationToken);

    var wait = PgNotificationWait.TryWaitAsync(
      listener, _shortDeadline, PgNotificationWait.WaitIgnoringCancellationAsync, cancellationToken);
    var result = await _boundedAsync(wait, "the deadline passed", cancellationToken);

    await Assert.That(result).IsNull()
      .Because("no notification was sent, so the wait ends at its deadline with nothing, even when the cancel is lost");
    await Assert.That(listener.State).IsEqualTo(System.Data.ConnectionState.Open)
      .Because("ending the wait must leave the connection usable");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_WhenTheCallerCancelsAndTheWaitMissesIt_ThrowsCanceledAsync(CancellationToken cancellationToken) {
    await using var listener = await _openAsync(cancellationToken);
    using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var wait = PgNotificationWait.TryWaitAsync(listener, Timeout.InfiniteTimeSpan, (connection, token) => {
      parked.TrySetResult();
      return PgNotificationWait.WaitIgnoringCancellationAsync(connection, token);
    }, caller.Token);
    await parked.Task.WaitAsync(cancellationToken);
    await caller.CancelAsync();

    await Assert.That(async () => await _boundedAsync(wait, "the caller canceled", cancellationToken))
      .Throws<OperationCanceledException>()
      .Because("a canceled caller gets the cancellation, not a wait that never returns");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_InsideATransactionScope_TheWakeIsNotHeldBackByItAsync(CancellationToken cancellationToken) {
    await using var listener = await _openAsync(cancellationToken);
    using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    Task<NpgsqlNotificationEventArgs?> wait;
    // A wake sent from a connection enlisted in this scope would be delivered only when the scope commits, so never.
    using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
      wait = PgNotificationWait.TryWaitAsync(listener, Timeout.InfiniteTimeSpan, (connection, token) => {
        parked.TrySetResult();
        return PgNotificationWait.WaitIgnoringCancellationAsync(connection, token);
      }, caller.Token);
      await parked.Task.WaitAsync(cancellationToken);
      await caller.CancelAsync();
      await Assert.That(async () => await _boundedAsync(wait, "the caller canceled inside a scope", cancellationToken))
        .Throws<OperationCanceledException>();
    }

    await Assert.That(wait.IsCanceled).IsTrue()
      .Because("the wake reached the connection while the ambient scope was still open");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_OnAConnectionFromADataSource_StillEndsAtTheDeadlineAsync(CancellationToken cancellationToken) {
    // A data source's connection reports its string with the password redacted; the wake must still be able to log in.
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    await using var listener = await dataSource.OpenConnectionAsync(cancellationToken);

    var wait = PgNotificationWait.TryWaitAsync(
      listener, _shortDeadline, PgNotificationWait.WaitIgnoringCancellationAsync, cancellationToken);
    var result = await _boundedAsync(wait, "the deadline passed", cancellationToken);

    await Assert.That(result).IsNull();
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_ANotificationArrives_ReturnsItAsync(CancellationToken cancellationToken) {
    var channel = _channel();
    await using var listener = await _openAsync(cancellationToken, channel);
    await _notifyAsync(channel, "hello", cancellationToken);

    var result = await PgNotificationWait.TryWaitAsync(listener, _signalDeadline, cancellationToken);

    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Channel).IsEqualTo(channel);
    await Assert.That(result.Payload).IsEqualTo("hello");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_WithAMatch_SkipsNotificationsItDoesNotAcceptAsync(CancellationToken cancellationToken) {
    var channel = _channel();
    await using var listener = await _openAsync(cancellationToken, channel);
    await _notifyAsync(channel, "not-this-one", cancellationToken);
    await _notifyAsync(channel, "this-one", cancellationToken);

    var result = await PgNotificationWait.TryWaitAsync(
      listener, _signalDeadline, cancellationToken, match: e => e.Payload == "this-one");

    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Payload).IsEqualTo("this-one")
      .Because("a notification the match rejects does not end the wait");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_AWakeLeftFromAnEarlierWait_IsNotTakenForANotificationAsync(CancellationToken cancellationToken) {
    var channel = _channel();
    await using var listener = await _openAsync(cancellationToken, channel);
    // A wait that honors its cancel without reading the socket, so the wake it was sent stays unread for the next wait.
    var first = await PgNotificationWait.TryWaitAsync(
      listener, _shortDeadline, static (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), cancellationToken); // review-checks:allow an infinite delay that ends only on its cancel, not a timing wait
    await _notifyAsync(channel, "real", cancellationToken);

    var second = await PgNotificationWait.TryWaitAsync(listener, _signalDeadline, cancellationToken);

    await Assert.That(first).IsNull();
    await Assert.That(second).IsNotNull();
    await Assert.That(second!.Channel).IsEqualTo(channel)
      .Because("the earlier wait's wake arrives first and must be passed over, not returned");
    await Assert.That(second.Payload).IsEqualTo("real");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_SeveralNotificationsAlreadyPending_EachLaterWaitTakesTheNextAsync(CancellationToken cancellationToken) {
    var channel = _channel();
    await using var listener = await _openAsync(cancellationToken, channel);
    await _notifyAsync(channel, "a", cancellationToken);
    await _notifyAsync(channel, "b", cancellationToken);
    await _notifyAsync(channel, "c", cancellationToken);

    // The first wait's own LISTEN reads all three; the two it does not return are kept, as Npgsql's wait would keep them.
    var first = await PgNotificationWait.TryWaitAsync(listener, _signalDeadline, cancellationToken);
    var matched = await PgNotificationWait.TryWaitAsync(listener, _signalDeadline, cancellationToken, match: e => e.Payload == "c");
    var last = await PgNotificationWait.TryWaitAsync(listener, _signalDeadline, cancellationToken);

    await Assert.That(first?.Payload).IsEqualTo("a");
    await Assert.That(matched?.Payload).IsEqualTo("c").Because("a kept notification the match rejects is passed over, not lost");
    await Assert.That(last?.Payload).IsEqualTo("b");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_ANotificationTheTestsOwnCommandRead_IsNotHandedToALaterWaitAsync(CancellationToken cancellationToken) {
    var channel = _channel();
    await using var listener = await _openAsync(cancellationToken, channel);
    await _notifyAsync(channel, "first", cancellationToken);
    var first = await PgNotificationWait.TryWaitAsync(listener, _signalDeadline, cancellationToken);
    // A session's own notification reaches it when its statement commits, so this command certainly reads it.
    await using (var notifySelf = new NpgsqlCommand($"SELECT pg_notify('{channel}', 'outside')", listener)) {
      _ = await notifySelf.ExecuteScalarAsync(cancellationToken);
    }

    var later = PgNotificationWait.TryWaitAsync(
      listener, _shortDeadline, PgNotificationWait.WaitIgnoringCancellationAsync, cancellationToken);
    var result = await _boundedAsync(later, "the deadline passed", cancellationToken);

    await Assert.That(first?.Payload).IsEqualTo("first");
    await Assert.That(result).IsNull()
      .Because("a notification read outside a wait was the test's own command's, as with Npgsql's wait");
  }

  [Test]
  [Timeout(120_000)]
  public async Task TryWaitAsync_AfterTheConnectionIsReopened_StillEndsAtTheDeadlineAsync(CancellationToken cancellationToken) {
    await using var listener = await _openAsync(cancellationToken);
    var before = await _boundedAsync(PgNotificationWait.TryWaitAsync(
      listener, _shortDeadline, PgNotificationWait.WaitIgnoringCancellationAsync, cancellationToken), "the deadline passed", cancellationToken);
    // Closing ends the wake channel's LISTEN, and a pooled session comes back reset, even on the same server process.
    await listener.CloseAsync();
    await listener.OpenAsync(cancellationToken);

    var after = await _boundedAsync(PgNotificationWait.TryWaitAsync(
      listener, _shortDeadline, PgNotificationWait.WaitIgnoringCancellationAsync, cancellationToken), "the deadline passed", cancellationToken);

    await Assert.That(before).IsNull();
    await Assert.That(after).IsNull().Because("the wait LISTENs on its wake channel again on the reopened session");
  }

  [Test]
  [Timeout(120_000)]
  public async Task ExpectAsync_ANotificationArrives_ReturnsItAsync(CancellationToken cancellationToken) {
    var channel = _channel();
    await using var listener = await _openAsync(cancellationToken, channel);
    await _notifyAsync(channel, "expected", cancellationToken);

    var result = await PgNotificationWait.ExpectAsync(listener, _signalDeadline, "the expected payload", cancellationToken);

    await Assert.That(result.Payload).IsEqualTo("expected");
  }

  [Test]
  [Timeout(120_000)]
  public async Task ExpectAsync_WhenNothingArrivesAndTheWaitMissesTheDeadline_FailsNamingTheExpectationAsync(
      CancellationToken cancellationToken) {
    await using var listener = await _openAsync(cancellationToken);

    var wait = PgNotificationWait.ExpectAsync(listener, _shortDeadline, "the role-released signal",
      PgNotificationWait.WaitIgnoringCancellationAsync, cancellationToken);

    var failure = await Assert.That(async () => await _boundedAsync(wait, "the deadline passed", cancellationToken))
      .Throws<TimeoutException>();
    await Assert.That(failure!.Message).Contains("the role-released signal");
    await Assert.That(failure.Message).Contains("0.3 s");
  }

  private static string _channel() => $"wh_wait_{Guid.NewGuid():N}";

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken, string? channel = null) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    if (channel is not null) {
      await using var listen = new NpgsqlCommand($"LISTEN \"{channel}\"", connection);
      await listen.ExecuteNonQueryAsync(cancellationToken);
    }
    return connection;
  }

  private async Task _notifyAsync(string channel, string payload, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var notify = new NpgsqlCommand("SELECT pg_notify(@channel, @payload)", connection);
    notify.Parameters.AddWithValue(nameof(channel), channel);
    notify.Parameters.AddWithValue(nameof(payload), payload);
    _ = await notify.ExecuteScalarAsync(cancellationToken);
  }

  /// <summary>Awaits <paramref name="wait"/>, failing with what should have ended it if it outlasts the hang bound.</summary>
  private static async Task<T> _boundedAsync<T>(Task<T> wait, string whatShouldEndIt, CancellationToken cancellationToken) {
    try {
      return await wait.WaitAsync(_hangBound, cancellationToken);
    } catch (TimeoutException ex) when (!wait.IsCompleted) {
      throw new InvalidOperationException(
        $"The wait did not end within {_hangBound.TotalSeconds:0} s after {whatShouldEndIt}: it missed its cancellation.", ex);
    }
  }
}
