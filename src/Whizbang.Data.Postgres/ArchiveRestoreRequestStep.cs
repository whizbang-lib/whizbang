// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that performs queued restores (#1738, WS-3 S9). An append nobody awaits to a stream archived
/// whole, of a type whose policy is <see cref="AppendToArchivedPolicy.AutoRestore"/>, is dead-lettered and queues the
/// stream's restore request in the same transaction. Each cycle this step claims up to <see cref="BATCH_SIZE"/> open
/// requests (oldest first, Restoring from then on) and restores each stream through the registered
/// <see cref="IArchiveStore"/>, so a table archive and a blob archive restore the same way.
/// </summary>
/// <remarks>
/// <para>
/// The outcome is decided by state, never by text. A restore that puts the stream back completes the request inside the
/// store's own SQL (<c>wh_restore_archived_stream</c>): the request reads Restored and the stream's AwaitingRestore dead
/// letters are made due, so the dead-letter recovery worker redrives them. Any other outcome fails the request with the
/// store's status as its error (<c>nothing_archived</c> when the archive was deleted, <c>version_conflict</c>), or the
/// exception's type and message when the store threw; its dead letters are then held for review. One stream's failure
/// never holds back another's restore.
/// </para>
/// <para>
/// Before it claims, each cycle moves up to <see cref="REQUEUE_BATCH_SIZE"/> held writes an archived stream refused under
/// <see cref="AppendToArchivedPolicy.Refuse"/> onto the restore path, once their stream's type restores on append
/// (<c>wh_requeue_archived_dead_letters</c>, #2765): a saga run stream refused that way before its type restored recovers
/// after an upgrade with no operator step.
/// </para>
/// <para>
/// Before it claims, each cycle also holds for review each Pending request whose stream was restored
/// <see cref="StreamLifecycleOptions.MaxRestoresForWaitingAppends"/> times for the same waiting appends, refused again each
/// time (<c>wh_hold_looping_restore_requests</c>, #2802): the request fails with a message saying why and the waiting
/// appends are held for review, instead of a restore that something archives again before they can land.
/// </para>
/// <para>
/// Before it claims, each cycle also makes due again, with a fresh budget, up to <see cref="REVIVE_BATCH_SIZE"/> waiting
/// appends an earlier version held for review because a recovery budget spent before their restore ran out
/// (<c>wh_revive_restored_awaiting_dead_letters</c>, #2860): their stream is restored and open (by the stream ledger's
/// restore time, so a restore request rolled off under its retention does not stop it), they were not tried since, an
/// operator did not hold them, and the loop guard's limit has not been reached, so they land after an upgrade with no
/// operator step. A restore of this version starts the budget of each dead letter it makes due itself.
/// </para>
/// <para>
/// Before it claims, each cycle also settles up to <see cref="SETTLE_BATCH_SIZE"/> dead letters a recovery has already
/// superseded (<c>wh_settle_superseded_dead_letters</c>, #3082): an older copy of a message whose newer copy recovered
/// before a recovery settled its older copies itself, and a held append refused for its archive whose event is stored.
/// So a held copy whose message landed is never left held, and never re-driven by a release of its cohort.
/// </para>
/// <para>
/// It runs in the maintenance cycle, so under the maintainer duty when role assignment manages it. It resolves the
/// database connection (<see cref="PostgresArchiveConnection"/>) and the <see cref="IArchiveStore"/> from the provider
/// each run is handed, as the other maintenance steps do, so building the step (enumerating the maintenance steps) needs
/// neither: a host whose context has no Postgres data source can still list its steps.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/archive-store#restore-requests</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:Step_RestoresEachQueuedStream_AndItsDeadLettersBecomeDueAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:Step_AnArchiveThatIsGone_FailsTheRequest_WithTheStoresStatusAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:Step_ARestoreThatThrows_FailsThatRequest_AndStillRestoresTheNextAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchiveAppendPolicyTests.cs:AddWhizbangPostgres_RegistersTheRestoreRequestStep_AsAMaintenanceStepAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:Step_MovesTheHeldWrite_RestoresItsStream_AndTheRecoveryServiceRedrivesItIntoTheStreamAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AStreamRestoredItsLimitOfTimesForTheSameWaitingAppend_IsHeldForReview_NotRestoredAgainAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:WithNoLifecycleOptionsRegistered_TheLimitIsThreeRestoresAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendHeldBecauseItsBudgetWasSpentBeforeItsRestore_IsDueAgainOnTheNextCycle_AndLandsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:OnlyAWaitingAppendHeldByABudgetSpentBeforeItsRestore_IsDueAgain_OnceAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:WithTheHostsRecoveryOptions_TheBudgetTheWorkerAppliesDecidesWhatIsHeldByTheBudgetAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendWhoseRestoreRequestRolledOff_IsStillRevived_FromItsStreamsRestoreAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AHeldCopyWhoseNewerCopyRecoveredBeforeThisVersion_IsSettledByTheRestoreStepAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AHeldWaitingAppendWhoseEventIsStored_IsSettledByTheRestoreStep_AndOneWhoseEventIsNotStaysHeldAsync</tests>
public sealed partial class ArchiveRestoreRequestStep : IMaintenanceStep {
  /// <summary>
  /// The most requests one cycle restores. A restore copies a whole stream back, so a burst of requests drains over a few
  /// cycles rather than holding one cycle for a long run of restores.
  /// </summary>
  public const int BATCH_SIZE = 20;

  /// <summary>
  /// The most refused writes one cycle moves onto the restore path (#2765): dead letters an archived stream refused while
  /// its type refused, held for review, whose type now restores on append. Bounded, so a large backlog after an upgrade
  /// drains over a few cycles; each moved write's stream joins the restore requests this step claims.
  /// </summary>
  public const int REQUEUE_BATCH_SIZE = 100;

  /// <summary>
  /// The most held waiting appends one cycle makes due again (#2860): those an earlier version held for review because a
  /// budget spent before their restore ran out. Bounded, so a backlog after an upgrade drains over a few cycles.
  /// </summary>
  public const int REVIVE_BATCH_SIZE = 100;

  /// <summary>
  /// The most superseded dead letters one cycle settles (#3082): held copies whose message a newer copy's recovery, or
  /// another path, already stored. Bounded, so the residue an upgrade finds drains over a few cycles.
  /// </summary>
  public const int SETTLE_BATCH_SIZE = 100;

  private readonly TimeProvider _timeProvider;
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="timeProvider">The clock the request times are written from.</param>
  /// <param name="logger">Logs each restore's outcome.</param>
  public ArchiveRestoreRequestStep(TimeProvider timeProvider, ILogger<ArchiveRestoreRequestStep> logger) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(logger);
    _timeProvider = timeProvider;
    _logger = logger;
  }

  /// <summary>
  /// Builds the step from a host's services, as both drivers register it: on the host's <see cref="TimeProvider"/> when
  /// one is registered and the system clock otherwise, logging to the host's logger when it has logging and discarding
  /// the log when it has none. A host can therefore list its maintenance steps whatever it registers.
  /// </summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <docs>fundamentals/events/archive-store#restore-requests</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:FromServices_WithAHostClockAndLogger_WritesTheRequestTimesFromThatClock_AndLogsTheOutcomeToThatLoggerAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:FromServices_WithNoClockOrLogger_RunsOnTheSystemClock_WithoutLoggingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:FromServices_RefusesNoServicesAsync</tests>
  public static ArchiveRestoreRequestStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new ArchiveRestoreRequestStep(
      services.GetService<TimeProvider>() ?? TimeProvider.System,
      services.GetService<ILogger<ArchiveRestoreRequestStep>>() ?? NullLogger<ArchiveRestoreRequestStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "archive-restore-requests";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = PostgresArchiveConnection.For(services);
    var store = services.GetRequiredService<IArchiveStore>();
    // #2765: a write an archived stream refused while its type refused, and still held, restores once the type restores
    // (a saga run stream after an upgrade), so its request is queued before this cycle claims requests.
    var requeued = await _requeueAsync(database, cancellationToken).ConfigureAwait(false);
    if (requeued > 0) {
      LogRequeued(_logger, requeued);
    }
    // #2802: a stream restored its limit of times for the same waiting appends, refused again each time, is held for
    // review rather than restored again: something archives it again before they can land.
    var limit = services.GetService<IOptions<StreamLifecycleOptions>>()?.Value.MaxRestoresForWaitingAppends
      ?? StreamLifecycleOptions.DEFAULT_MAX_RESTORES_FOR_WAITING_APPENDS;
    foreach (var (streamId, restores) in await _holdLoopingAsync(database, limit, cancellationToken).ConfigureAwait(false)) {
      LogHeldLooping(_logger, streamId, restores);
    }
    // #2860: a waiting append held only because a budget spent before its restore ran out is due again, once.
    var revived = await _reviveAsync(database, _awaitingRestoreBudget(services), limit, cancellationToken).ConfigureAwait(false);
    if (revived > 0) {
      LogRevived(_logger, revived);
    }
    // #3082: a held copy whose message already landed is settled, so it is neither held work nor re-driven again.
    var settled = await _settleSupersededAsync(database, cancellationToken).ConfigureAwait(false);
    if (settled > 0) {
      LogSettledSuperseded(_logger, settled);
    }
    foreach (var streamId in await _claimAsync(database, cancellationToken).ConfigureAwait(false)) {
      string? failure;
      try {
        var result = await store.RestoreAsync(streamId, cancellationToken).ConfigureAwait(false);
        failure = string.Equals(result.Status, ArchiveStatus.RESTORED, StringComparison.Ordinal) ? null : result.Status;
      } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
        throw;
      } catch (Exception ex) {
        failure = $"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}";
        LogRestoreThrew(_logger, streamId, ex);
      }
      if (failure is null) {
        LogRestored(_logger, streamId);
        continue;
      }
      // A nothing_archived for a stream another restore already put back was completed by that restore's SQL, so the
      // request is no longer open and this fails nothing.
      if (await _failAsync(database, streamId, failure, cancellationToken).ConfigureAwait(false)) {
        LogRestoreFailed(_logger, streamId, failure);
      }
    }
  }

  private static string _prefix(PostgresArchiveConnection database) =>
    database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";

  private async Task<List<Guid>> _claimAsync(PostgresArchiveConnection database, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT stream_id FROM {_prefix(database)}wh_claim_archive_restore_requests($1, $2)", connection);
    command.Parameters.AddWithValue(BATCH_SIZE);
    command.Parameters.AddWithValue(_timeProvider.GetUtcNow());
    var claimed = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      claimed.Add(reader.GetGuid(0));
    }
    return claimed;
  }

  private async Task<int> _requeueAsync(PostgresArchiveConnection database, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix(database)}wh_requeue_archived_dead_letters($1, $2)", connection);
    command.Parameters.AddWithValue(REQUEUE_BATCH_SIZE);
    command.Parameters.AddWithValue(_timeProvider.GetUtcNow());
    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private async Task<List<(Guid StreamId, int Restores)>> _holdLoopingAsync(
      PostgresArchiveConnection database, int limit, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT held_stream_id, restores FROM {_prefix(database)}wh_hold_looping_restore_requests($1, $2)", connection);
    command.Parameters.AddWithValue(limit);
    command.Parameters.AddWithValue(_timeProvider.GetUtcNow());
    var held = new List<(Guid, int)>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      held.Add((reader.GetGuid(0), reader.GetInt32(1)));
    }
    return held;
  }

  // The AwaitingRestore budget the recovery worker applies: the host's rule for the reason, or its Unknown rule when it
  // gives the reason none, as DefaultDeadLetterRecoveryPolicy reads it.
  private static int _awaitingRestoreBudget(IServiceProvider services) {
    var recovery = services.GetService<IOptions<DeadLetterRecoveryOptions>>()?.Value ?? new DeadLetterRecoveryOptions();
    return recovery.PolicyByReason.TryGetValue(MessageFailureReason.AwaitingRestore, out var rule)
      ? rule.MaxRecoveryAttempts
      : recovery.PolicyByReason[MessageFailureReason.Unknown].MaxRecoveryAttempts;
  }

  private async Task<int> _reviveAsync(PostgresArchiveConnection database, int budget, int limit, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix(database)}wh_revive_restored_awaiting_dead_letters($1, $2, $3, $4)", connection);
    command.Parameters.AddWithValue(REVIVE_BATCH_SIZE);
    command.Parameters.AddWithValue(budget);
    command.Parameters.AddWithValue(limit);
    command.Parameters.AddWithValue(_timeProvider.GetUtcNow());
    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private async Task<int> _settleSupersededAsync(PostgresArchiveConnection database, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix(database)}wh_settle_superseded_dead_letters($1, $2)", connection);
    command.Parameters.AddWithValue(SETTLE_BATCH_SIZE);
    command.Parameters.AddWithValue(_timeProvider.GetUtcNow());
    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private async Task<bool> _failAsync(PostgresArchiveConnection database, Guid streamId, string error, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix(database)}wh_fail_archive_restore_request($1, $2, $3)", connection);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(error);
    command.Parameters.AddWithValue(_timeProvider.GetUtcNow());
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Moved {Count} write(s) an archived stream refused onto its restore: their stream's type now restores on append (AppendToArchived AutoRestore)")]
  static partial void LogRequeued(ILogger logger, int count);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Restore request for archived stream {StreamId} held for review: it was restored {Restores} times for the same waiting appends, and each time they were refused again before they landed (AppendToArchived AutoRestore). Find why the stream is archived again before its waiting appends replay, then restore it and retry them")]
  static partial void LogHeldLooping(ILogger logger, Guid streamId, int restores);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Made {Count} waiting write(s) due again with a fresh recovery budget: their stream was restored and is open, and they were held only because attempts spent before the restore ran out")]
  static partial void LogRevived(ILogger logger, int count);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Settled {Count} held dead letter(s) as superseded: their message was already stored, by a newer copy's recovery or another path")]
  static partial void LogSettledSuperseded(ILogger logger, int count);

  [LoggerMessage(Level = LogLevel.Information, Message = "Restored archived stream {StreamId} for its queued restore request; its awaiting dead letters are due for recovery")]
  static partial void LogRestored(ILogger logger, Guid streamId);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Restore request for archived stream {StreamId} failed ({Error}); its awaiting dead letters are held for review")]
  static partial void LogRestoreFailed(ILogger logger, Guid streamId, string error);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Restoring archived stream {StreamId} for its queued restore request threw")]
  static partial void LogRestoreThrew(ILogger logger, Guid streamId, Exception exception);
}
