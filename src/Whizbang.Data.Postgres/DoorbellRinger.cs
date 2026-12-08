// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Rings the doorbells a hot-path call queued (migration 146): runs <c>ring_doorbells()</c> as its own
/// autocommit statement on the connection the hot call just used, after that call's transaction has
/// committed. PostgreSQL serializes every notifying transaction's commit on one database-wide lock, so
/// the hot functions no longer call <c>pg_notify</c>; they queue, and this rings.
/// </summary>
/// <remarks>
/// <para>
/// A ring never fails the caller. The work the doorbell points at is already committed; a ring that
/// does not happen costs latency until the next ring from any instance or the claim poll, so a failure
/// is logged at Warning with the function name and swallowed.
/// </para>
/// <para>
/// One ringer rings at a time per schema (migration 206, #1336). A call that finds another ringer has
/// the turn returns at once and leaves its doorbell to that ringer, so callers never queue behind each
/// other on the NOTIFY lock. The ringer that has the turn drains: it calls again while a call rang
/// anything, so the function's batch bounds one commit, not the drain, and it stops only on a call that
/// found the queue empty, which is what guarantees it rings every doorbell a busy caller left to it.
/// </para>
/// <para>
/// A hot call rings only when it queued a doorbell (#2937). The first doorbell a transaction queues raises
/// <see cref="QUEUED_NOTICE"/> (migration 1050), which arrives in the call's own response; a caller wraps the call in
/// <see cref="Watch"/> and rings through the watch, which sends nothing when no such notice arrived. A call that queued
/// nothing has nothing of its own to ring, and every caller that queued one rings it, so skipping the round trip leaves
/// no doorbell behind; a doorbell left by a driver that died between its commit and its ring waits for the next ring
/// from any instance, with the claim poll beneath it as before.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
public static partial class DoorbellRinger {
  /// <summary>Command timeout for the ring. The statement touches a handful of rows in an unlogged table.</summary>
  private const int RING_TIMEOUT_SECONDS = 5;

  /// <summary>The bare name of the ring function; callers schema-qualify it where <c>search_path</c> does not resolve it.</summary>
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  public const string FUNCTION_NAME = "ring_doorbells";

  /// <summary>The notice the first doorbell a transaction queues raises (migration 1050, #2937).</summary>
  public const string QUEUED_NOTICE = "whizbang.doorbell_queued=true";
#pragma warning restore CA1707

  /// <summary>
  /// Watches <paramref name="connection"/> for <see cref="QUEUED_NOTICE"/> for as long as the returned watch lives. Wrap
  /// a hot call in it, then ring through <see cref="DoorbellWatch.RingIfQueuedAsync(string, ILogger?, CancellationToken)"/>, which rings only when the call queued a
  /// doorbell (#2937).
  /// </summary>
  /// <param name="connection">The connection the hot call runs on.</param>
  /// <returns>The watch; dispose it once the call has run and rung.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingOnlyWhenQueuedTests.cs:HotPathCallsThatQueueNoDoorbell_RingNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingOnlyWhenQueuedTests.cs:AHotPathCallThatQueuesADoorbell_RingsItAsync</tests>
  public static DoorbellWatch Watch(NpgsqlConnection connection) {
    ArgumentNullException.ThrowIfNull(connection);
    return new DoorbellWatch(connection);
  }

  /// <summary>
  /// Rings queued doorbells on an OPEN connection, one batch per call, until a call rings nothing.
  /// <paramref name="qualifiedFunctionName"/> is the schema-qualified <c>ring_doorbells</c> (or the bare
  /// name where the caller resolves through <c>search_path</c>). Returns the number of distinct
  /// notifications sent, or -1 when a ring failed.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingerTests.cs:RingAsync_MoreQueuedThanOneBatch_KeepsRingingUntilTheQueueIsEmptyAsync</tests>
  public static async Task<int> RingAsync(
      NpgsqlConnection connection,
      string qualifiedFunctionName,
      ILogger? logger,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(qualifiedFunctionName);
    try {
      await using var cmd = connection.CreateWhizbangCommand();
      // The function name is the schema-qualified constant the caller built from its validated schema
      // (or the bare framework name on the Dapper side); it is never user input, and a function name
      // cannot be a bind parameter. Same pattern as the coordinators' schema-qualified calls.
#pragma warning disable S2077
      cmd.CommandText = $"SELECT {qualifiedFunctionName}()";
#pragma warning restore S2077
      cmd.CommandTimeout = RING_TIMEOUT_SECONDS;
      // Each call is its own autocommit transaction, so each batch is delivered as it commits. A call
      // that rang nothing found the queue empty or the turn taken; either way this ringer is done.
      var total = 0;
      int rung;
      do {
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        rung = result is null or DBNull ? 0 : Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
        total += rung;
      } while (rung > 0);
      return total;
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      // Shutdown: the queued doorbells are rung by the next ring from any instance.
      return -1;
    } catch (Exception ex) when (ex is not OutOfMemoryException) {
      if (logger is not null) {
        LogRingFailed(logger, ex, qualifiedFunctionName);
      }
      return -1;
    }
  }

  /// <summary>
  /// How long a doorbell queued inside a caller's own transaction stays owed (#2937): while it is, every watched call in
  /// this process rings after it, whether or not that call queued one, as every call did before 1050. The caller's
  /// transaction commits the doorbell at a time the driver cannot see, so the rings that follow its call are what
  /// deliver it; a transaction still open after this long leaves its doorbell to the next call that queues one, or to
  /// the claim poll.
  /// </summary>
  public static readonly TimeSpan OwedRingWindow = TimeSpan.FromSeconds(30);

  // Per database and ring function (one per schema): when a doorbell was last queued inside a caller's own transaction.
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _owedSince =
    new(StringComparer.Ordinal);

  /// <summary>
  /// Whether a hot call queued a doorbell, read from the notice its transaction raised (#2937). See
  /// <see cref="Watch"/>.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingOnlyWhenQueuedTests.cs:AHotPathCallThatQueuesADoorbell_RingsItAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingOnlyWhenQueuedTests.cs:ADoorbellQueuedInsideACallersTransaction_IsRungByTheNextCallsAsync</tests>
  public sealed class DoorbellWatch : IDisposable {
    private readonly NpgsqlConnection _connection;
    private volatile bool _queued;

    internal DoorbellWatch(NpgsqlConnection connection) {
      _connection = connection;
      _connection.Notice += _onNotice;
    }

    /// <summary>Whether a call watched so far queued a doorbell.</summary>
    public bool Queued => _queued;

    /// <summary>
    /// Rings as <see cref="DoorbellRinger.RingAsync"/> does when a watched call queued a doorbell, or one queued inside a
    /// caller's transaction is still owed (<see cref="OwedRingWindow"/>); otherwise sends nothing and returns 0.
    /// </summary>
    /// <param name="qualifiedFunctionName">The schema-qualified <c>ring_doorbells</c>, or the bare name.</param>
    /// <param name="logger">Logs a failed ring.</param>
    /// <param name="cancellationToken">Cancels the ring.</param>
    /// <returns>The number of distinct notifications sent, 0 when nothing was rung, or -1 when a ring failed.</returns>
    public Task<int> RingIfQueuedAsync(string qualifiedFunctionName, ILogger? logger, CancellationToken cancellationToken) =>
      RingIfQueuedAsync(qualifiedFunctionName, insideCallersTransaction: false, logger, TimeProvider.System, cancellationToken);

    /// <summary>
    /// As <see cref="RingIfQueuedAsync(string, ILogger?, CancellationToken)"/>, for a call that may have run inside its caller's
    /// own transaction: there a ring would find nothing committed, so a doorbell the call queued is owed instead, and the
    /// watched calls that follow ring it.
    /// </summary>
    /// <param name="qualifiedFunctionName">The schema-qualified <c>ring_doorbells</c>, or the bare name.</param>
    /// <param name="insideCallersTransaction">Whether the call ran inside a transaction its caller owns.</param>
    /// <param name="logger">Logs a failed ring.</param>
    /// <param name="cancellationToken">Cancels the ring.</param>
    /// <returns>The number of distinct notifications sent, 0 when nothing was rung, or -1 when a ring failed.</returns>
    public Task<int> RingIfQueuedAsync(
        string qualifiedFunctionName, bool insideCallersTransaction, ILogger? logger, CancellationToken cancellationToken) =>
      RingIfQueuedAsync(qualifiedFunctionName, insideCallersTransaction, logger, TimeProvider.System, cancellationToken);

    /// <summary>
    /// As <see cref="RingIfQueuedAsync(string, bool, ILogger?, CancellationToken)"/>, with the clock an owed doorbell ages on.
    /// </summary>
    /// <param name="qualifiedFunctionName">The schema-qualified <c>ring_doorbells</c>, or the bare name.</param>
    /// <param name="insideCallersTransaction">Whether the call ran inside a transaction its caller owns.</param>
    /// <param name="logger">Logs a failed ring.</param>
    /// <param name="time">The clock <see cref="OwedRingWindow"/> is measured on.</param>
    /// <param name="cancellationToken">Cancels the ring.</param>
    /// <returns>The number of distinct notifications sent, 0 when nothing was rung, or -1 when a ring failed.</returns>
    public Task<int> RingIfQueuedAsync(
        string qualifiedFunctionName, bool insideCallersTransaction, ILogger? logger, TimeProvider time,
        CancellationToken cancellationToken) {
      ArgumentNullException.ThrowIfNull(qualifiedFunctionName);
      ArgumentNullException.ThrowIfNull(time);
      var owedKey = $"{_connection.Host}:{_connection.Port}/{_connection.Database}/{qualifiedFunctionName}";
      if (insideCallersTransaction) {
        if (_queued) {
          _owedSince[owedKey] = time.GetTimestamp();
        }
        return Task.FromResult(0);
      }
      return _queued || _isOwed(owedKey, time)
        ? DoorbellRinger.RingAsync(_connection, qualifiedFunctionName, logger, cancellationToken)
        : Task.FromResult(0);
    }

    /// <inheritdoc />
    public void Dispose() => _connection.Notice -= _onNotice;

    private static bool _isOwed(string owedKey, TimeProvider time) {
      if (!_owedSince.TryGetValue(owedKey, out var since)) {
        return false;
      }
      if (time.GetElapsedTime(since) < OwedRingWindow) {
        return true;
      }
      _owedSince.TryRemove(new KeyValuePair<string, long>(owedKey, since));
      return false;
    }

    private void _onNotice(object? sender, NpgsqlNoticeEventArgs e) {
      if (string.Equals(e.Notice.MessageText, QUEUED_NOTICE, StringComparison.Ordinal)) {
        _queued = true;
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Doorbell ring via {Function} failed; the queued doorbells stay queued and ring on the next call from any instance, and the claim poll is the safety net")]
  private static partial void LogRingFailed(ILogger logger, Exception exception, string function);
}
