// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Notifications;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres;

/// <summary>One event type an operation's history walk covers.</summary>
/// <param name="EventType">The stored event type name the walk reads (normalized by the SQL).</param>
/// <param name="DefinitionName">The name the type-definition registry knows the type by; a newer definition restarts the
/// walk.</param>
/// <param name="Variant">The operation's setting the walk applies (the superseding group); a change restarts the walk.</param>
/// <docs>fundamentals/events/superseding-events#history-stored-before-the-declaration</docs>
internal record TypeHistoryTarget(string EventType, string DefinitionName, string? Variant);

/// <summary>The window one batch of a walk applies: the type's stamped events after <paramref name="After"/> through
/// <paramref name="Through"/>, in commit order.</summary>
/// <param name="After">The commit sequence the walk had passed, or null at its start.</param>
/// <param name="Through">The window's last commit sequence.</param>
/// <param name="Scanned">The type's events in the window.</param>
/// <param name="ScanSize">The most events a window holds; a window that holds fewer read to the type's end.</param>
internal readonly record struct TypeHistoryWindow(long? After, long Through, long Scanned, int ScanSize);

/// <summary>What one batch's apply did, as the operation's SQL reports it.</summary>
/// <param name="Status">ok, finished, waiting (...), held (...) or skipped (...).</param>
/// <param name="Changed">Events the batch changed.</param>
/// <param name="Queued">Events the batch queued for a reaper.</param>
/// <param name="Blocked">Events the batch left as they were because a rule held them back.</param>
/// <param name="Total">The type's events when the walk started.</param>
/// <param name="Matched">The type's events the walk has read.</param>
internal readonly record struct TypeHistoryBatch(string Status, long Changed, long Queued, long Blocked, long Total, long Matched);

/// <summary>What one cycle did for one type.</summary>
internal readonly record struct TypeHistoryTypeCycle(
  TypeHistoryTarget Target, int Batches, long Scanned, long Changed, long Queued, long Blocked, long Left, long Total,
  bool Finished, string Status);

/// <summary>What one cycle did across every type.</summary>
internal sealed record TypeHistoryWalkResult(
  int Batches, long Scanned, long Changed, long Queued, long Blocked, int TypesFinished, string Status,
  IReadOnlyList<TypeHistoryTypeCycle> Types);

/// <summary>Applies one window of one type's walk, inside the transaction that began it.</summary>
internal delegate Task<TypeHistoryBatch> TypeHistoryApply<in TTarget>(
  NpgsqlTransaction transaction, string prefix, TTarget target, TypeHistoryWindow window, CancellationToken cancellationToken)
  where TTarget : TypeHistoryTarget;

/// <summary>
/// The one mechanism every change to a type's stored history goes through (#2205): the superseding reconcile and the
/// ephemeral reclassify (#2206) each supply only what a batch does to its rows. The walker reads the type's own stamped
/// events in commit order through the type's index (<c>wh_type_history_begin</c>), a window of <c>scanSize</c> events per
/// batch and each batch its own transaction, so a type with N events costs ceil(N / scanSize) batches whatever the size of
/// the store. One instance walks a type at a time (the walk's row is taken <c>SKIP LOCKED</c>), a crash resumes from the
/// last committed cursor, and a cycle runs at most <c>maxBatches</c> batches across all its types; a type that is
/// complete, held by another instance or waiting for the stamper spends none of them.
/// </summary>
/// <remarks>
/// <para>
/// <c>scanSize</c> is the size a type's walk starts each cycle with, not one it insists on (#3377). A batch that times out
/// rolled back everything it did and would do so again, so it is retried with half the events it read, down to one, and a
/// batch that took more than half its time limit is followed by a smaller one. The size grows back once batches are well
/// inside that. This is the commit-order stamper's own sizing (<see cref="CommitOrderStampSizer"/>), with the
/// connection's command timeout as the limit, so there is nothing to configure beside the timeout itself. A batch that
/// timed out is one of the cycle's batches, so a cycle is bounded as before.
/// </para>
/// <para>
/// One event that times out alone leaves nothing smaller to try. Its type is left there for the next cycle, the other
/// types are walked, and the cycle then fails with that timeout, so the maintenance worker reports it.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/superseding-events#history-stored-before-the-declaration</docs>
/// <docs>fundamentals/events/superseding-events#a-batch-that-times-out</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkTimeoutSqlTests.cs</tests>
/// <param name="operation">The operation's name, which its rows of <c>wh_type_history_walks</c> are kept under.</param>
/// <param name="scanSize">The most events a batch reads, and what each type's walk starts a cycle with.</param>
/// <param name="maxBatches">The most batches a cycle runs, those that timed out included.</param>
/// <param name="logger">The step's logger: a batch that timed out is logged with what follows it.</param>
/// <param name="timeProvider">The clock a batch is timed by; the system's when the host registered none.</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
internal sealed partial class TypeHistoryWalker(
    string operation, int scanSize, int maxBatches, ILogger logger, TimeProvider? timeProvider) {
  /// <summary>The status of a batch after which the walk goes on.</summary>
  internal const string OK = "ok";

  /// <summary>The status of the batch that completed a walk.</summary>
  internal const string FINISHED = "finished";

  // The status of a cycle whose last batch timed out.
  private const string TIMED_OUT = "held (the last batch ran out of time)";

  // A batch that timed out: the events it read, or was to read when reading its window is what timed out.
  private sealed record TimedOutBatch(long Read, Exception Failure);

  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

  /// <summary>
  /// Walks each target in turn until the cycle's batch budget is spent. Throws the timeout of the first type with an event
  /// that timed out alone, once the other types were walked.
  /// </summary>
  public async Task<TypeHistoryWalkResult> WalkAsync<TTarget>(
      PostgresArchiveConnection database, IReadOnlyList<TTarget> targets, TypeHistoryApply<TTarget> apply,
      CancellationToken cancellationToken) where TTarget : TypeHistoryTarget {
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    var cycles = new List<TypeHistoryTypeCycle>();
    var batches = 0;
    ExceptionDispatchInfo? failure = null;
    foreach (var target in targets) {
      if (batches >= maxBatches) {
        break;
      }
      await _ensureAsync(database, prefix, target, cancellationToken).ConfigureAwait(false);
      var (cycle, gaveUp) = await _walkTypeAsync(database, prefix, target, apply, maxBatches - batches, cancellationToken).ConfigureAwait(false);
      batches += cycle.Batches;
      cycles.Add(cycle);
      failure ??= gaveUp;
    }
    failure?.Throw();
    return new TypeHistoryWalkResult(
      batches, cycles.Sum(c => c.Scanned), cycles.Sum(c => c.Changed), cycles.Sum(c => c.Queued), cycles.Sum(c => c.Blocked),
      cycles.Count(c => c.Finished), cycles.Count == 0 ? OK : cycles[^1].Status, cycles);
  }

  private async Task _ensureAsync(PostgresArchiveConnection database, string prefix, TypeHistoryTarget target, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var ensure = new WhizbangNpgsqlCommand($"SELECT {prefix}wh_type_history_ensure($1, $2, $3, $4)", connection);
    ensure.Parameters.AddWithValue(operation);
    ensure.Parameters.AddWithValue(target.EventType);
    ensure.Parameters.AddWithValue(target.DefinitionName);
    ensure.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)target.Variant ?? DBNull.Value });
    _ = await ensure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // Walks one type until a batch is not ok, the budget left to it is spent, or one event timed out alone (the failure).
  private async Task<(TypeHistoryTypeCycle Cycle, ExceptionDispatchInfo? GaveUp)> _walkTypeAsync<TTarget>(
      PostgresArchiveConnection database, string prefix, TTarget target, TypeHistoryApply<TTarget> apply, int budget,
      CancellationToken cancellationToken) where TTarget : TypeHistoryTarget {
    var cycle = new TypeHistoryTypeCycle(target, 0, 0, 0, 0, 0, 0, 0, false, OK);
    var sizer = new CommitOrderStampSizer(scanSize, scanSize);
    while (cycle.Batches < budget) {
      var (status, scanned, batch, timedOut) = await _batchAsync(database, prefix, target, apply, sizer, cancellationToken).ConfigureAwait(false);
      if (timedOut is not null) {
        cycle = cycle with { Batches = cycle.Batches + 1, Status = TIMED_OUT };
        if (timedOut.Read == 1) {
          LogGaveUp(logger, timedOut.Failure, operation, target.EventType);
          return (cycle, ExceptionDispatchInfo.Capture(timedOut.Failure));
        }
        // Halved past the events the batch read, not just past the size asked for: near a type's end the two differ, and
        // asking for more than are left reads the same events again.
        do {
          sizer.AfterTimeout();
        } while (sizer.Size >= timedOut.Read);
        LogTimedOut(logger, timedOut.Failure, operation, target.EventType, timedOut.Read, sizer.Size);
        continue;
      }
      cycle = cycle with {
        Batches = cycle.Batches + (scanned is null ? 0 : 1),
        Scanned = cycle.Scanned + (scanned ?? 0),
        Changed = cycle.Changed + batch.Changed,
        Queued = cycle.Queued + batch.Queued,
        Blocked = cycle.Blocked + batch.Blocked,
        Left = Math.Max(batch.Total - batch.Matched, 0),
        Total = batch.Total,
        Finished = status == FINISHED,
        Status = status,
      };
      if (status != OK) {
        break;
      }
    }
    return (cycle, null);
  }

  // One batch, one transaction: take the type's walk and its window, apply it. A crash anywhere rolls all of it back.
  // Scanned is null when begin read no window (complete, finished, waiting or skipped): no batch was spent.
  private async Task<(string Status, long? Scanned, TypeHistoryBatch Batch, TimedOutBatch? TimedOut)> _batchAsync<TTarget>(
      PostgresArchiveConnection database, string prefix, TTarget target, TypeHistoryApply<TTarget> apply,
      CommitOrderStampSizer sizer, CancellationToken cancellationToken) where TTarget : TypeHistoryTarget {
    long reading = sizer.Size;
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    var started = _time.GetTimestamp();
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    try {
      var (status, window, total, matched) = await _beginAsync(transaction, prefix, target, sizer.Size, cancellationToken).ConfigureAwait(false);
      if (status != OK) {
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (status, null, new TypeHistoryBatch(status, 0, 0, 0, total, matched), null);
      }
      reading = window.Scanned;
      var batch = await apply(transaction, prefix, target, window, cancellationToken).ConfigureAwait(false);
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
      sizer.AfterCall((int)window.Scanned, _time.GetElapsedTime(started), _budget(connection));
      return (batch.Status, window.Scanned, batch, null);
    } catch (NpgsqlException ex) when (PgCommitOrderStamperWorker.IsTimeout(ex)) {
      return (TIMED_OUT, null, default, new TimedOutBatch(reading, ex));
    }
  }

  // The most a batch should take: half its time limit, so one that doubles in cost still ends inside it.
  private static TimeSpan _budget(NpgsqlConnection connection) =>
    connection.CommandTimeout == 0 ? TimeSpan.MaxValue : TimeSpan.FromSeconds(connection.CommandTimeout) / CommitOrderStampBatch.GROWTH;

  private async Task<(string Status, TypeHistoryWindow Window, long Total, long Matched)> _beginAsync(
      NpgsqlTransaction transaction, string prefix, TypeHistoryTarget target, int size, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT status, after_sequence, through_sequence, rows_scanned, events_total, events_matched " +
      $"FROM {prefix}wh_type_history_begin($1, $2, $3, $4)", transaction.Connection, transaction);
    command.Parameters.AddWithValue(operation);
    command.Parameters.AddWithValue(target.EventType);
    command.Parameters.AddWithValue(target.DefinitionName);
    command.Parameters.AddWithValue(size);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var window = new TypeHistoryWindow(
      reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.IsDBNull(2) ? 0 : reader.GetInt64(2), reader.GetInt64(3), size);
    return (reader.GetString(0), window, reader.GetInt64(4), reader.GetInt64(5));
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The {Operation} history walk of {EventType}: a batch ran out of time and changed nothing; it read {Events} events, the next reads at most {Next}")]
  static partial void LogTimedOut(ILogger logger, Exception exception, string operation, string eventType, long events, int next);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The {Operation} history walk of {EventType}: a batch ran out of time and changed nothing; it read a single event, so the type is left there until the next cycle")]
  static partial void LogGaveUp(ILogger logger, Exception exception, string operation, string eventType);
}
