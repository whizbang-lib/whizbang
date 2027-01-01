// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Operations;

/// <summary>
/// The Postgres operations ledger (#2724), over the functions of migration 870 on the service's own database, reached
/// through the <see cref="PostgresArchiveConnection"/> both Postgres data layers register. Each call is one statement on
/// its own connection. Writes are made as this instance: a lease is this instance's id, held while it is live.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
internal sealed class PgOperationLedger : IOperationLedger, IOperationLedgerStore {
  private const string COLUMNS = "operation_id, kind, perspective_name, rebuild_mode, stream_ids, requested_by, state, attempts, "
    + "outcome_rebuilt, outcome_already_correct, outcome_refused, outcome_purged, outcome_write_refused, outcome_skipped, "
    + "outcome_failed, last_reason, requested_at, started_at, finished_at, next_attempt_at";

  private readonly PostgresArchiveConnection _database;
  private readonly IServiceInstanceProvider _instance;
  private readonly string _prefix;

  /// <summary>Creates the ledger over the service's own database, writing as <paramref name="instance"/>.</summary>
  public PgOperationLedger(PostgresArchiveConnection database, IServiceInstanceProvider instance) {
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(instance);
    _database = database;
    _instance = instance;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <inheritdoc/>
  public async Task<bool> RequestAsync(OperationRequest request, OperationStart start, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(request);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_operation_request($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)", connection);
    command.Parameters.AddWithValue(request.OperationId);
    command.Parameters.AddWithValue(OperationKinds.PERSPECTIVE_REBUILD);
    command.Parameters.AddWithValue(request.PerspectiveName);
    command.Parameters.AddWithValue((short)request.Mode);
    command.Parameters.Add(_uuids(request.StreamIds));
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Origin.RequestId ?? DBNull.Value });
    command.Parameters.AddWithValue((short)request.Origin.ArchivedData);
    command.Parameters.AddWithValue(request.Origin.RequestedBy ?? OperationRequesters.OPERATOR);
    command.Parameters.AddWithValue(_startText(start));
    command.Parameters.AddWithValue(_instance.InstanceId);
    return ScalarResult.IsTrue(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc/>
  public async Task<ClaimedOperation?> ClaimAsync(int maxAttempts, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT operation_id, perspective_name, rebuild_mode, stream_ids, request_id, archived_data, requested_by, attempts FROM {_prefix}wh_operation_claim($1, $2)",
      connection);
    command.Parameters.AddWithValue(_instance.InstanceId);
    command.Parameters.AddWithValue(maxAttempts);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    var origin = new RebuildOrigin(
      reader.IsDBNull(4) ? null : reader.GetGuid(4), RebuildTrigger.Requested, reader.GetString(6)) {
      ArchivedData = (RebuildArchivedData)reader.GetInt16(5),
    };
    return new ClaimedOperation(
      new OperationRequest(reader.GetGuid(0), reader.GetString(1), (RebuildMode)reader.GetInt16(2),
        reader.IsDBNull(3) ? null : reader.GetFieldValue<Guid[]>(3), origin),
      reader.GetInt32(7));
  }

  /// <inheritdoc/>
  public async Task<bool> FinishAsync(
      Guid operationId, OperationState state, OperationOutcome? outcome, string? reason, TimeSpan? retryAfter,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_operation_finish($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)", connection);
    command.Parameters.AddWithValue(operationId);
    command.Parameters.AddWithValue(_instance.InstanceId);
    command.Parameters.AddWithValue(StateText(state));
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)reason ?? DBNull.Value });
    command.Parameters.Add(_count(outcome?.Rebuilt));
    command.Parameters.Add(_count(outcome?.AlreadyCorrect));
    command.Parameters.Add(_count(outcome?.Refused));
    command.Parameters.Add(_count(outcome?.Purged));
    command.Parameters.Add(_count(outcome?.WriteRefused));
    command.Parameters.Add(_count(outcome?.Skipped));
    command.Parameters.Add(_count(outcome?.Failed));
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = (object?)retryAfter ?? DBNull.Value });
    return ScalarResult.IsTrue(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc/>
  public async Task<bool> ReleaseAsync(Guid operationId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_operation_release($1, $2)", connection);
    command.Parameters.AddWithValue(operationId);
    command.Parameters.AddWithValue(_instance.InstanceId);
    return ScalarResult.IsTrue(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc/>
  public async Task<int> SettleRunsAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_operation_settle_runs()", connection);
    return ScalarResult.IntOrZero(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc/>
  public async Task<int> ReapAsync(TimeSpan retention, int limit, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_operation_reap($1, $2)", connection);
    command.Parameters.AddWithValue(retention);
    command.Parameters.AddWithValue(limit);
    return ScalarResult.IntOrZero(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc/>
  public async Task<OperationRecord?> ReadOperationAsync(Guid operationId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {COLUMNS} FROM {_prefix}wh_operation_read($1)", connection);
    command.Parameters.AddWithValue(operationId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? _record(reader) : null;
  }

  /// <inheritdoc/>
  public async Task<StreamRebuildRecord?> ReadLastStreamRebuildAsync(string perspectiveName, Guid streamId, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(perspectiveName);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {COLUMNS}, events_since FROM {_prefix}wh_operation_last_stream_rebuild($1, $2)", connection);
    command.Parameters.AddWithValue(perspectiveName);
    command.Parameters.AddWithValue(streamId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? new StreamRebuildRecord(_record(reader), reader.GetBoolean(20))
      : null;
  }

  /// <summary>The ledger's text for a state.</summary>
  internal static string StateText(OperationState state) => state switch {
    OperationState.Requested => "requested",
    OperationState.Running => "running",
    OperationState.Succeeded => "succeeded",
    OperationState.Failed => "failed",
    OperationState.Refused => "refused",
    OperationState.Abandoned => "abandoned",
    _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Not an operation state."),
  };

  /// <summary>The state a ledger text names.</summary>
  internal static OperationState StateOf(string text) => text switch {
    "requested" => OperationState.Requested,
    "running" => OperationState.Running,
    "succeeded" => OperationState.Succeeded,
    "failed" => OperationState.Failed,
    "refused" => OperationState.Refused,
    "abandoned" => OperationState.Abandoned,
    _ => throw new ArgumentOutOfRangeException(nameof(text), text, "Not an operation state."),
  };

  private static string _startText(OperationStart start) => start switch {
    OperationStart.Queued => "queued",
    OperationStart.RunHere => "here",
    OperationStart.Routed => "routed",
    _ => throw new ArgumentOutOfRangeException(nameof(start), start, "Not an operation start."),
  };

  private static NpgsqlParameter _uuids(IReadOnlyList<Guid>? ids) =>
    new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)ids?.ToArray() ?? DBNull.Value };

  private static NpgsqlParameter _count(int? value) =>
    new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)value ?? DBNull.Value };

  private static OperationRecord _record(NpgsqlDataReader reader) {
    // The outcome counts are written together, so the first one says whether an attempt has finished
    var outcome = reader.IsDBNull(8)
      ? null
      : new OperationOutcome(reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11),
        reader.GetInt32(12), reader.GetInt32(13), reader.GetInt32(14));
    return new OperationRecord(
      OperationId: reader.GetGuid(0),
      Kind: reader.GetString(1),
      PerspectiveName: reader.GetString(2),
      Mode: (RebuildMode)reader.GetInt16(3),
      StreamIds: reader.IsDBNull(4) ? null : reader.GetFieldValue<Guid[]>(4),
      RequestedBy: reader.GetString(5),
      State: StateOf(reader.GetString(6)),
      Attempts: reader.GetInt32(7),
      LastOutcome: outcome,
      LastReason: reader.IsDBNull(15) ? null : reader.GetString(15),
      RequestedAt: reader.GetFieldValue<DateTimeOffset>(16),
      StartedAt: reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
      FinishedAt: reader.IsDBNull(18) ? null : reader.GetFieldValue<DateTimeOffset>(18),
      NextAttemptAt: reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19));
  }
}
