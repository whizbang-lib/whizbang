// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The Postgres <see cref="IClosedRunReclaimer"/>, shared by both drivers: one call of <c>wh_reclaim_closed_saga_run</c>
/// per batch, on a connection of its own, so the statement is a transaction of its own and never joins a caller's.
/// </summary>
/// <remarks>
/// The function decides everything: it locks the run's closed claim, checks the grace on the database clock, and only then
/// purges or seals the item streams and truncates the run stream's prefix, in the same transaction. This class passes the
/// request through and reads back what happened.
/// </remarks>
/// <param name="openConnection">Opens a connection to the service's database.</param>
/// <param name="schema">The schema, unquoted; null resolves the function through the connection's search path, as the
/// driver's other stores do.</param>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "The only interpolated text is the schema prefix, quoted by SqlText.Identifier. Every value is a bound parameter.")]
public sealed class PostgresClosedRunReclaimer(
  Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection,
  string? schema = null) : IClosedRunReclaimer {

  /// <inheritdoc />
  public async Task<ClosedRunReclaimResult> ReclaimAsync(ClosedRunReclaimRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    ArgumentException.ThrowIfNullOrWhiteSpace(request.ClosedClaimKey);
    if (request.RunStreamId is not null && string.IsNullOrWhiteSpace(request.ClosingEventType)) {
      throw new ArgumentException("A batch that truncates the run stream must name the closing event's type.", nameof(request));
    }
    var prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

    await using var connection = await openConnection(cancellationToken).ConfigureAwait(false);
    await using var call = new WhizbangNpgsqlCommand(
      $"SELECT reclaim_status, eligible_at, item_streams, events_truncated FROM {prefix}wh_reclaim_closed_saga_run($1, $2, $3, $4, $5, $6, $7)",
      connection);
    call.Parameters.Add(new NpgsqlParameter { Value = request.ClosedClaimKey, NpgsqlDbType = NpgsqlDbType.Text });
    call.Parameters.Add(new NpgsqlParameter { Value = request.Grace, NpgsqlDbType = NpgsqlDbType.Interval });
    call.Parameters.Add(new NpgsqlParameter { Value = (object?)request.RunStreamId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
    call.Parameters.Add(new NpgsqlParameter { Value = (object?)request.ClosingEventType ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
    call.Parameters.Add(new NpgsqlParameter { Value = request.ItemStreamIds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    call.Parameters.Add(new NpgsqlParameter { Value = DispositionName(request.Disposition), NpgsqlDbType = NpgsqlDbType.Text });
    call.Parameters.Add(new NpgsqlParameter { Value = request.BatchIndex, NpgsqlDbType = NpgsqlDbType.Integer });

    await using var reader = await call.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new ClosedRunReclaimResult(
      StatusOf(reader.GetString(0)),
      await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(1),
      reader.GetInt64(2),
      reader.GetInt64(3));
  }

  /// <inheritdoc />
  /// <remarks>
  /// One call of <c>wh_scan_closed_saga_runs</c> on a connection of its own: it reads the window of closed claims through
  /// their own index and returns each with whether its reclaim claim is held. A claim whose key ends in no run id is read,
  /// so the next window resumes after it, and never named.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaimer_WithASchema_ScansThroughTheFunctionInThatSchemaAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaimer_ScanWithoutAWindowOrAClosingEventType_IsRefusedBeforeConnectingAsync</tests>
  public async Task<ClosedRunScan?> ScanClosedRunsAsync(
      string? after, int window, string closingEventType, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window);
    ArgumentException.ThrowIfNullOrWhiteSpace(closingEventType);
    var prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

    await using var connection = await openConnection(cancellationToken).ConfigureAwait(false);
    await using var call = new WhizbangNpgsqlCommand(
      $"SELECT closed_claim_key, saga_name, run_id, closed_at, reclaim_armed, tenant_id, entity_id FROM {prefix}wh_scan_closed_saga_runs($1, $2, $3)",
      connection);
    call.Parameters.Add(new NpgsqlParameter { Value = (object?)after ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
    call.Parameters.Add(new NpgsqlParameter { Value = window, NpgsqlDbType = NpgsqlDbType.Integer });
    call.Parameters.Add(new NpgsqlParameter { Value = closingEventType, NpgsqlDbType = NpgsqlDbType.Text });

    var unarmed = new List<UnarmedClosedRun>();
    var read = 0;
    string? last = null;
    await using var reader = await call.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      read++;
      last = reader.GetString(0);
      if (reader.GetBoolean(4) || await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)) {
        continue;
      }
      unarmed.Add(new UnarmedClosedRun(
        reader.GetString(1),
        reader.GetGuid(2),
        reader.GetFieldValue<DateTimeOffset>(3),
        await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(5),
        await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? Guid.Empty : reader.GetGuid(6)));
    }
    return new ClosedRunScan(unarmed, read < window ? null : last);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Release_AClosedRunWhoseTriggerDeadLettered_IsNamedToBeArmedAgainInItsTenantAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Release_ARunWithNoClosingEvent_IsNamedWithNoTenantAndTheEmptyEntity_ThroughTheSchemaAsync</tests>
  public async Task<IReadOnlyList<UnarmedClosedRun>?> ReleaseDeadLetteredReclaimsAsync(
      string triggerType, IReadOnlyCollection<string> sagaNames, string closingEventType, int limit, int maxRearms,
      CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(triggerType);
    ArgumentNullException.ThrowIfNull(sagaNames);
    ArgumentException.ThrowIfNullOrWhiteSpace(closingEventType);
    var prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

    await using var connection = await openConnection(cancellationToken).ConfigureAwait(false);
    await using var call = new WhizbangNpgsqlCommand(
      $"SELECT saga_name, run_id, closed_at, tenant_id, entity_id FROM {prefix}wh_release_dead_lettered_saga_reclaims($1, $2, $3, $4, $5)",
      connection);
    call.Parameters.Add(new NpgsqlParameter { Value = triggerType, NpgsqlDbType = NpgsqlDbType.Text });
    call.Parameters.Add(new NpgsqlParameter { Value = sagaNames.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
    call.Parameters.Add(new NpgsqlParameter { Value = closingEventType, NpgsqlDbType = NpgsqlDbType.Text });
    call.Parameters.Add(new NpgsqlParameter { Value = limit, NpgsqlDbType = NpgsqlDbType.Integer });
    call.Parameters.Add(new NpgsqlParameter { Value = maxRearms, NpgsqlDbType = NpgsqlDbType.Integer });

    var released = new List<UnarmedClosedRun>();
    await using var reader = await call.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      released.Add(new UnarmedClosedRun(
        reader.GetString(0),
        reader.GetGuid(1),
        reader.GetFieldValue<DateTimeOffset>(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
        await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? Guid.Empty : reader.GetGuid(4)));
    }
    return released;
  }

  /// <summary>The disposition as the function names it.</summary>
  /// <param name="disposition">The disposition.</param>
  internal static string DispositionName(ClosedRunDisposition disposition) =>
    disposition == ClosedRunDisposition.Archive ? "Archive" : "Delete";

  /// <summary>
  /// The function's status as the contract names it. A status this build does not know (a newer function) is
  /// <see cref="ClosedRunReclaimStatus.Unrecognized"/>, which callers treat as a deferral, never as success.
  /// </summary>
  /// <param name="status">The status the function returned.</param>
  internal static ClosedRunReclaimStatus StatusOf(string status) =>
    _statuses.TryGetValue(status, out var known) ? known : ClosedRunReclaimStatus.Unrecognized;

  private static readonly FrozenDictionary<string, ClosedRunReclaimStatus> _statuses =
    new Dictionary<string, ClosedRunReclaimStatus>(StringComparer.Ordinal) {
      ["reclaimed"] = ClosedRunReclaimStatus.Reclaimed,
      ["not_eligible"] = ClosedRunReclaimStatus.NotEligible,
      ["debug_skipped"] = ClosedRunReclaimStatus.DebugSkipped,
      ["blocked"] = ClosedRunReclaimStatus.Blocked,
      ["held"] = ClosedRunReclaimStatus.Held,
      ["cursor_behind"] = ClosedRunReclaimStatus.CursorBehind,
      ["awaiting_seal"] = ClosedRunReclaimStatus.AwaitingSeal,
      ["no_closing_event"] = ClosedRunReclaimStatus.NoClosingEvent,
      ["awaiting_replay"] = ClosedRunReclaimStatus.AwaitingReplay,
    }.ToFrozenDictionary(StringComparer.Ordinal);
}
