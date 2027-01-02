// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>Runs a command of the coverage verification on the coordinator's connection (#3496).</summary>
internal interface ICoverageCommands {
  /// <summary>Runs <paramref name="operation"/> with a command and the coordinator's schema.</summary>
  /// <typeparam name="T">What the operation returns.</typeparam>
  /// <param name="operation">The operation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the operation returned.</returns>
  Task<T> RunAsync<T>(Func<DbCommand, string, Task<T>> operation, CancellationToken cancellationToken);
}

/// <summary>
/// The coverage audit's mark, open list and full pass (#3496), each method one call of a function of migration 1981.
/// </summary>
/// <docs>resilience/stream-integrity#the-coverage-mark</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs</tests>
[SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "The schema cannot be a parameter and is built from the model's schema, never from input; every value is a bound parameter.")]
internal sealed class EFCorePerspectiveCoverageVerification(ICoverageCommands commands) : IPerspectiveCoverageVerification {
  private const string P_NOW = "p_now";

  /// <inheritdoc />
  public Task<CoverageVerificationState?> OpenAsync(CoverageVerificationRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    return commands.RunAsync(async (cmd, schema) => {
      cmd.CommandText = "SELECT judged_through, pass_step, pass_started_at, pass_urgent, next_stream_id, next_after_version, " +
        "held_types, held_counts, held_through, pass_events, estimated_events " +
        $"FROM {schema}.wh_open_perspective_coverage(@p_now, @p_period, @p_grace, @p_request)";
      _add(cmd, P_NOW, NpgsqlDbType.TimestampTz, request.Now.ToUniversalTime());
      _add(cmd, "p_period", NpgsqlDbType.Interval, request.Period);
      _add(cmd, "p_grace", NpgsqlDbType.Interval, request.Grace);
      _add(cmd, "p_request", NpgsqlDbType.Boolean, request.FullPassNow);
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? _state(reader) : null;
    }, cancellationToken);
  }

  /// <inheritdoc />
  public Task<CoverageIntake> TakeNewEventsAsync(TimeSpan settleWindow, int maxEvents, CancellationToken cancellationToken = default) =>
    commands.RunAsync(async (cmd, schema) => {
      cmd.CommandText = "SELECT events_read, pairs_listed, judged_through, more " +
        $"FROM {schema}.wh_take_perspective_coverage(@p_settle_seconds, @p_max_events)";
      _add(cmd, "p_settle_seconds", NpgsqlDbType.Integer, (int)settleWindow.TotalSeconds);
      _add(cmd, "p_max_events", NpgsqlDbType.Integer, maxEvents);
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
        ? new CoverageIntake(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetBoolean(3))
        : new CoverageIntake(0, 0, 0, false);   // opened by nobody yet
    }, cancellationToken);

  /// <inheritdoc />
  public Task<CoverageListing> ReadListedAsync(Guid fromStream, int maxStreams, CancellationToken cancellationToken = default) =>
    commands.RunAsync(async (cmd, schema) => {
      cmd.CommandText = $"SELECT stream_id, perspective_name, mark, next_stream_id FROM {schema}.wh_listed_perspective_coverage(@p_from, @p_max_streams)";
      _add(cmd, "p_from", NpgsqlDbType.Uuid, fromStream);
      _add(cmd, "p_max_streams", NpgsqlDbType.Integer, maxStreams);
      var pairs = new List<CoverageListedPair>();
      Guid? next = null;
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        next = _listed(reader, pairs);
      }
      return new CoverageListing(pairs, next);
    }, cancellationToken);

  /// <inheritdoc />
  public Task SettleAsync(
      CoverageFindings findings, IReadOnlyList<CoverageListedPair> judged, DateTimeOffset now, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(findings);
    ArgumentNullException.ThrowIfNull(judged);
    return commands.RunAsync(async (cmd, schema) => {
      cmd.CommandText = $"SELECT {schema}.wh_settle_perspective_coverage(@p_found_streams, @p_found_names, @p_found_counts, " +
        "@p_judged_streams, @p_judged_names, @p_judged_marks, @p_now)";
      _addFindings(cmd, findings);
      _add(cmd, "p_judged_streams", NpgsqlDbType.Array | NpgsqlDbType.Uuid, judged.Select(j => j.StreamId).ToArray());
      _add(cmd, "p_judged_names", NpgsqlDbType.Array | NpgsqlDbType.Text, judged.Select(j => j.PerspectiveName).ToArray());
      _add(cmd, "p_judged_marks", NpgsqlDbType.Array | NpgsqlDbType.Bigint, judged.Select(j => j.Mark).ToArray());
      _add(cmd, P_NOW, NpgsqlDbType.TimestampTz, now.ToUniversalTime());
      return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }, cancellationToken);
  }

  /// <inheritdoc />
  public Task<CoveragePassStep> RecordPassPageAsync(
      long readAtStep, CoverageWalkPage page, DateTimeOffset now, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(page);
    return commands.RunAsync(async (cmd, schema) => {
      cmd.CommandText = "SELECT recorded, completed, pass_step, pairs_found, next_stream_id, next_after_version, held_types, held_counts, " +
        $"held_through FROM {schema}.wh_record_perspective_coverage_page(@p_step, @p_found_streams, @p_found_names, @p_found_counts, " +
        "@p_next_stream, @p_next_after_version, @p_held_types, @p_held_counts, @p_held_through, @p_events, @p_now)";
      var held = page.Next?.Held ?? [];
      _add(cmd, "p_step", NpgsqlDbType.Bigint, readAtStep);
      _addFindings(cmd, new CoverageFindings(page.Gaps, page.Waiting));
      _add(cmd, "p_next_stream", NpgsqlDbType.Uuid, page.Next?.StreamId);
      _add(cmd, "p_next_after_version", NpgsqlDbType.Integer, page.Next?.AfterVersion);
      _add(cmd, "p_held_types", NpgsqlDbType.Array | NpgsqlDbType.Text, held.Select(h => h.EventType).ToArray());
      _add(cmd, "p_held_counts", NpgsqlDbType.Array | NpgsqlDbType.Bigint, held.Select(h => h.EventCount).ToArray());
      _add(cmd, "p_held_through", NpgsqlDbType.Array | NpgsqlDbType.Bigint, held.Select(h => h.FoldsThrough).ToArray());
      _add(cmd, "p_events", NpgsqlDbType.Bigint, (long)page.EventsRead);
      _add(cmd, P_NOW, NpgsqlDbType.TimestampTz, now.ToUniversalTime());
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      return new CoveragePassStep(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetInt64(2), _position(reader, 4), reader.GetInt64(3));
    }, cancellationToken);
  }

  /// <inheritdoc />
  public Task<CoverageVerificationStatus?> ReadStatusAsync(CancellationToken cancellationToken = default) =>
    commands.RunAsync((cmd, schema) => ReadStatusAsync(cmd, schema, cancellationToken), cancellationToken);

  /// <summary>Reads the status on a command the caller holds: the health report reads it beside its own findings.</summary>
  /// <param name="cmd">The command; its text and parameters are replaced.</param>
  /// <param name="schema">The coordinator's schema.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The status; null before the first audit.</returns>
  internal static async Task<CoverageVerificationStatus?> ReadStatusAsync(DbCommand cmd, string schema, CancellationToken cancellationToken) {
    cmd.Parameters.Clear();
    cmd.CommandText = "SELECT judged_through, gap_streams, gap_pairs, waiting_pairs, pass_started_at, pass_urgent, pass_events, " +
      "estimated_events, last_pass_completed_at, last_pass_pairs_found, last_clean_pass_at, requests_pending " +
      $"FROM {schema}.wh_perspective_coverage_status()";
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? _status(reader) : null;
  }

  private static CoverageVerificationState _state(DbDataReader reader) => new(
    reader.GetInt64(0),
    reader.IsDBNull(2)
      ? null
      : new CoveragePass(reader.GetInt64(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetBoolean(3), _position(reader, 4),
          reader.GetInt64(9), reader.GetInt64(10)));

  // Adds the row's pair, if it has one, and returns where the next page starts, which every row says.
  private static Guid? _listed(DbDataReader reader, List<CoverageListedPair> pairs) {
    if (!reader.IsDBNull(0)) {
      pairs.Add(new CoverageListedPair(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2)));
    }
    return reader.IsDBNull(3) ? null : reader.GetGuid(3);
  }

  private static CoverageVerificationStatus _status(DbDataReader reader) => new() {
    JudgedThrough = reader.IsDBNull(0) ? null : reader.GetInt64(0),
    GapStreams = reader.GetInt64(1),
    GapPairs = reader.GetInt64(2),
    WaitingPairs = reader.GetInt64(3),
    PassStartedAt = _time(reader, 4),
    PassUrgent = reader.GetBoolean(5),
    PassEvents = reader.GetInt64(6),
    EstimatedEvents = reader.GetInt64(7),
    LastPassCompletedAt = _time(reader, 8),
    LastPassPairsFound = reader.IsDBNull(9) ? null : reader.GetInt64(9),
    LastCleanPassAt = _time(reader, 10),
    RequestsPending = reader.GetInt64(11),
  };

  private static DateTimeOffset? _time(DbDataReader reader, int column) =>
    reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);

  // The position in five columns from "first" on: the stream, the version, and what was found in the stream so far.
  private static CoverageWalkPosition _position(DbDataReader reader, int first) {
    var types = reader.GetFieldValue<string[]>(first + 2);
    var counts = reader.GetFieldValue<long[]>(first + 3);
    var through = reader.GetFieldValue<long[]>(first + 4);
    return new CoverageWalkPosition(reader.GetGuid(first), reader.IsDBNull(first + 1) ? null : reader.GetInt32(first + 1), string.Empty,
      [.. types.Select((type, i) => new CoverageWalkHeldType(type, counts[i], through[i]))]);
  }

  private static void _addFindings(DbCommand cmd, CoverageFindings findings) {
    _add(cmd, "p_found_streams", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
      findings.Gaps.Select(g => g.StreamId).Concat(findings.Waiting.Select(w => w.StreamId)).ToArray());
    _add(cmd, "p_found_names", NpgsqlDbType.Array | NpgsqlDbType.Text,
      findings.Gaps.Select(g => g.PerspectiveName).Concat(findings.Waiting.Select(w => w.PerspectiveName)).ToArray());
    _add(cmd, "p_found_counts", NpgsqlDbType.Array | NpgsqlDbType.Bigint,
      findings.Gaps.Select(g => (long?)g.EventCount).Concat(findings.Waiting.Select(_ => (long?)null)).ToArray());
  }

  private static void _add(DbCommand cmd, string name, NpgsqlDbType type, object? value) =>
    cmd.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
}
