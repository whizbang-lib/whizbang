// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.RunRequests;

namespace Whizbang.Data.Postgres.RunRequests;

/// <summary>
/// The Postgres <see cref="IRunRequestStore"/> (#3290), over <c>wh_run_requests</c> and the functions of migration 1595.
/// Each call is one statement on a connection of its own, opened through <see cref="PostgresArchiveConnection"/>, so it
/// stays on the maintenance lane when the duty holder's tick runs on it. Both Postgres drivers register it.
/// </summary>
/// <param name="database">The service's database and schema.</param>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/RunRequests/DapperRunRequestTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed class PostgresRunRequestStore(PostgresArchiveConnection database) : IRunRequestStore {
  private const string COLUMNS = "request_id, kind, target_role, targets, origin_service_id, skip_idle_gate, waits_for_idle_gate, "
    + "report_back, reason, requested_by, requested_at, status, coalesced_into, claimed_by, lease_until, started_at, completed_at, "
    + "results, error";

  private readonly PostgresArchiveConnection _database = database ?? throw new ArgumentNullException(nameof(database));

  private string _prefix => _database.Schema is null ? string.Empty : SqlText.Identifier(_database.Schema) + ".";

  /// <inheritdoc />
  public async Task<RunRequestSubmitted> SubmitAsync(RunRequestSubmission submission, DateTimeOffset now, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(submission);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    bool recorded;
    await using (var command = new WhizbangNpgsqlCommand(
        $"SELECT recorded FROM {_prefix}wh_submit_run_request($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)", connection)) {
      command.Parameters.AddWithValue(submission.RequestId);
      command.Parameters.AddWithValue(submission.Kind);
      command.Parameters.AddWithValue(submission.TargetRole);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = submission.Targets.ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)submission.OriginServiceId ?? DBNull.Value });
      command.Parameters.AddWithValue(submission.SkipIdleGate);
      command.Parameters.AddWithValue(submission.WaitsForIdleGate);
      command.Parameters.AddWithValue(submission.ReportBack);
      command.Parameters.Add(_text(submission.Reason));
      command.Parameters.Add(_text(submission.RequestedBy));
      command.Parameters.AddWithValue(now);
      command.Parameters.Add(_text(submission.RefusedBecause));
      recorded = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }
    // The submit recorded the row or found it under its id, so it is there to read.
    var stored = (await _getAsync(connection, submission.RequestId, cancellationToken).ConfigureAwait(false))!;
    return new RunRequestSubmitted(stored, recorded);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<RunRequest>> ClaimAsync(RunRequestClaim claim, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(claim);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {COLUMNS} FROM {_prefix}wh_claim_run_requests($1, $2, $3, $4, $5, $6)", connection);
    command.Parameters.AddWithValue(claim.Owner);
    command.Parameters.AddWithValue(claim.TargetRole);
    command.Parameters.AddWithValue(claim.WaitingForIdleGate);
    command.Parameters.AddWithValue(claim.Now);
    command.Parameters.AddWithValue((int)Math.Ceiling(claim.Lease.TotalSeconds));
    command.Parameters.AddWithValue(claim.MaxRequests);
    return await _readAllAsync(command, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<bool> AnyWaitingAsync(string targetRole, bool waitingForIdleGate, DateTimeOffset now, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_run_requests_waiting($1, $2, $3)", connection);
    command.Parameters.AddWithValue(targetRole);
    command.Parameters.AddWithValue(waitingForIdleGate);
    command.Parameters.AddWithValue(now);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<bool> RenewLeaseAsync(Guid requestId, Guid owner, DateTimeOffset leaseUntil, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_renew_run_request_lease($1, $2, $3)", connection);
    command.Parameters.AddWithValue(requestId);
    command.Parameters.AddWithValue(owner);
    command.Parameters.AddWithValue(leaseUntil);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<RunRequest>> CompleteAsync(RunRequestCompletion completion, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(completion);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {COLUMNS} FROM {_prefix}wh_complete_run_request($1, $2, $3, $4, $5, $6)", connection);
    command.Parameters.AddWithValue(completion.RequestId);
    command.Parameters.AddWithValue(completion.Owner);
    command.Parameters.AddWithValue(completion.Status.ToString());
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = ResultsJson(completion.Results) });
    command.Parameters.Add(_text(completion.Error));
    command.Parameters.AddWithValue(completion.Now);
    return await _readAllAsync(command, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<RunRequest?> GetAsync(Guid requestId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    return await _getAsync(connection, requestId, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Each task's outcome as the row stores it: <c>[{"name", "outcome", "durationMs", "detail"}]</c>.</summary>
  /// <param name="results">The outcomes.</param>
  /// <returns>The JSON.</returns>
  internal static string ResultsJson(IReadOnlyList<RunTaskResult> results) {
    var buffer = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartArray();
      foreach (var result in results) {
        writer.WriteStartObject();
        writer.WriteString("name", result.Name);
        writer.WriteString("outcome", result.Outcome.ToString());
        writer.WriteNumber("durationMs", result.DurationMs);
        if (result.Detail is null) {
          writer.WriteNull("detail");
        } else {
          writer.WriteString("detail", result.Detail);
        }
        writer.WriteEndObject();
      }
      writer.WriteEndArray();
    }
    return Encoding.UTF8.GetString(buffer.WrittenSpan);
  }

  /// <summary>Reads the stored outcomes back.</summary>
  /// <param name="json">The stored JSON, or null.</param>
  /// <returns>The outcomes.</returns>
  internal static IReadOnlyList<RunTaskResult> ParseResults(string? json) {
    if (json is null) {
      return [];
    }
    using var document = JsonDocument.Parse(json);
    var results = new List<RunTaskResult>();
    foreach (var element in document.RootElement.EnumerateArray()) {
      results.Add(new RunTaskResult(element.GetProperty("name").GetString()!,
        Enum.Parse<RunTaskOutcome>(element.GetProperty("outcome").GetString()!),
        element.GetProperty("durationMs").GetInt64(), element.GetProperty("detail").GetString()));
    }
    return results;
  }

  private async Task<RunRequest?> _getAsync(NpgsqlConnection connection, Guid requestId, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"SELECT {COLUMNS} FROM {_prefix}wh_run_requests WHERE request_id = $1", connection);
    command.Parameters.AddWithValue(requestId);
    var rows = await _readAllAsync(command, cancellationToken).ConfigureAwait(false);
    return rows.Count == 0 ? null : rows[0];
  }

  private static async Task<IReadOnlyList<RunRequest>> _readAllAsync(WhizbangNpgsqlCommand command, CancellationToken cancellationToken) {
    var rows = new List<RunRequest>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      rows.Add(_read(reader));
    }
    return rows;
  }

  private static RunRequest _read(System.Data.Common.DbDataReader reader) =>
      new() {
        RequestId = reader.GetGuid(0),
        Kind = reader.GetString(1),
        TargetRole = reader.GetString(2),
        Targets = reader.GetFieldValue<string[]>(3),
        OriginServiceId = reader.IsDBNull(4) ? null : reader.GetGuid(4),
        SkipIdleGate = reader.GetBoolean(5),
        WaitsForIdleGate = reader.GetBoolean(6),
        ReportBack = reader.GetBoolean(7),
        Reason = reader.IsDBNull(8) ? null : reader.GetString(8),
        RequestedBy = reader.IsDBNull(9) ? null : reader.GetString(9),
        RequestedAt = reader.GetFieldValue<DateTimeOffset>(10),
        Status = Enum.Parse<RunRequestStatus>(reader.GetString(11)),
        CoalescedInto = reader.IsDBNull(12) ? null : reader.GetGuid(12),
        ClaimedBy = reader.IsDBNull(13) ? null : reader.GetGuid(13),
        LeaseUntil = reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
        StartedAt = reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
        CompletedAt = reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
        Results = ParseResults(reader.IsDBNull(17) ? null : reader.GetString(17)),
        Error = reader.IsDBNull(18) ? null : reader.GetString(18),
      };

  private static NpgsqlParameter _text(string? value) =>
    new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };
}
