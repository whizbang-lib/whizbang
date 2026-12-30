// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The stream lifecycle ledger's side of the scheduled disposition of sealed streams (#1734), on Postgres: the functions
/// of migration 280 (<c>wh_schedule_stream_dispositions</c>, <c>wh_set_stream_disposition_due</c>) and 297
/// (<c>wh_due_stream_dispositions</c>, and the end-of-life policies of #1740: <c>wh_stream_policy_candidates</c>, whose
/// run-aware definition of migrations 895 and 896 leaves an open run stream alone (#2765, #2772),
/// <c>wh_stream_disposition_readiness</c>, <c>wh_seal_stream_if_unchanged</c>, <c>wh_set_stream_truncated_through</c>),
/// 1770 (<c>wh_prefix_cut_snapshots</c>, <c>wh_keep_prefix_cut_snapshot</c>: the snapshots a version cap takes before it
/// cuts, #3357), 1791 (<c>wh_unclosed_run_candidates</c>: runs that ended before closed claims were taken, #3355) and 1830
/// (<c>wh_stream_policy_backlog</c>: the streams that wait, counted, #3378)
/// and a read of the stream's perspective cursors. Both drivers register one over
/// their <see cref="PostgresArchiveConnection"/>, so it reaches the same database and schema as the archive store.
/// </summary>
/// <remarks>
/// A stream's recorded type is checked by the database wherever it decides about one (#3359, migration 1790): a stream that
/// holds a run's event is never returned under another type. What the database corrected or kept reaches this class as a
/// warning on its connection, and is logged.
/// </remarks>
/// <param name="database">The service's database.</param>
/// <param name="logger">Logs the streams whose recorded type was corrected, and those kept because it cannot be told.</param>
/// <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDispositionSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamDispositionTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixCutSnapshotSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs</tests>
public sealed partial class PostgresStreamDispositionLedger(
    PostgresArchiveConnection database, ILogger<PostgresStreamDispositionLedger>? logger) : IStreamDispositionLedger {
  /// <summary>A ledger that logs nothing.</summary>
  /// <param name="database">The service's database.</param>
  public PostgresStreamDispositionLedger(PostgresArchiveConnection database) : this(database, null) { }

  // How migration 1790's warnings begin.
  private const string RUN_STREAMS_NOTICE = "whizbang run streams: ";

  // The batches of the walk over the existing rows one call runs.
  private const int MAX_WALK_ROUNDS = 20;

  private readonly ILogger _logger = logger ?? NullLogger<PostgresStreamDispositionLedger>.Instance;
  private readonly PostgresArchiveConnection _database = database ?? throw new ArgumentNullException(nameof(database));

  private string _prefix => _database.Schema is null ? string.Empty : SqlText.Identifier(_database.Schema) + ".";

  /// <inheritdoc />
  public IAsyncDisposable KeepConnectionOpen() => PostgresArchiveConnection.KeepLaneSession();

  /// <inheritdoc />
  public async Task<int> DeclareRunStreamsAsync(
      IReadOnlyList<RunStreamDeclaration> runs, IReadOnlyList<RunStreamEvent> events, int batchSize, DateTimeOffset now,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(runs);
    ArgumentNullException.ThrowIfNull(events);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
    // The event that opens a run is the run stream type itself, so its own name is one of its events.
    (string Type, string Kind, string Name)[] rows = [
      .. runs.Select(r => (r.StreamType, "Event", r.StreamType)),
      .. runs.Select(r => (r.StreamType, "ClosedClaim", r.ClosedClaimKeyPrefix)),
      .. events.Select(e => (e.StreamType ?? string.Empty, e.IsSuffix ? "EventSuffix" : "Event", e.EventType)),
    ];
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using (var declare = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_declare_run_streams($1, $2, $3)", connection)) {
      declare.Parameters.Add(_texts(rows.Select(r => r.Type)));
      declare.Parameters.Add(_texts(rows.Select(r => r.Kind)));
      declare.Parameters.Add(_texts(rows.Select(r => r.Name)));
      _ = await declare.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }
    // Each batch commits on its own. 0: done, or nothing to look for; -1: another instance is walking.
    var visited = 0;
    for (var round = 0; round < MAX_WALK_ROUNDS; round++) {
      await using var walk = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_correct_run_stream_types_batch($1, $2)", connection);
      walk.Parameters.AddWithValue(batchSize);
      walk.Parameters.AddWithValue(now);
      var batch = (int)(await walk.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
      if (batch <= 0) {
        break;
      }
      visited += batch;
    }
    return visited;
  }

  /// <inheritdoc />
  public async Task<int> ScheduleAsync(TimeSpan grace, int limit, DateTimeOffset now, CancellationToken cancellationToken = default) {
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_schedule_stream_dispositions($1, $2, $3)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = grace });
    command.Parameters.AddWithValue(limit);
    command.Parameters.AddWithValue(now);
    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<DueStreamDisposition>> GetDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) {
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT due_stream_id, readiness, due_stream_type FROM {_prefix}wh_due_stream_dispositions($1, $2)", connection);
    command.Parameters.AddWithValue(now);
    command.Parameters.AddWithValue(limit);
    var due = new List<DueStreamDisposition>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      // The SQL answers with the enum's own numbers (0 Ready, 1 Blocked, 2 Held, 3 Done, 4 AwaitingReplay).
      due.Add(new DueStreamDisposition(reader.GetGuid(0), (StreamDispositionReadiness)reader.GetInt32(1), reader.GetString(2)));
    }
    return due;
  }

  /// <inheritdoc />
  public async Task<StreamDispositionBacklog?> GetBacklogAsync(
      IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, int cap, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(policies);
    var claims = policies.SelectMany(p => p.ClosedClaimKeyPrefixes.Select(prefix => (p.StreamType, Prefix: prefix))).ToArray();
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT waiting, capped, oldest_due_at FROM {_prefix}wh_stream_policy_backlog($1, $2, $3, $4, $5, $6, $7, $8, $9)", connection);
    command.Parameters.AddWithValue(now);
    command.Parameters.AddWithValue(cap);
    command.Parameters.Add(_texts(policies.Select(p => p.StreamType)));
    command.Parameters.Add(_bigints(policies.Select(p => _microseconds(p.IdleTtl))));
    command.Parameters.Add(_bigints(policies.Select(p => _microseconds(p.MaxAge))));
    command.Parameters.Add(_bigints(policies.Select(p => p.KeepTailVersions)));
    command.Parameters.Add(_bigints(policies.Select(p => p.TenantByteCap)));
    command.Parameters.Add(_texts(claims.Select(c => c.StreamType)));
    command.Parameters.Add(_texts(claims.Select(c => c.Prefix)));
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new StreamDispositionBacklog(
      new PendingRows(reader.GetInt64(0), reader.GetBoolean(1)),
      await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<StreamCursorPosition>> GetCursorsAsync(Guid streamId, CancellationToken cancellationToken = default) {
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT perspective_name, last_event_id FROM {_prefix}wh_perspective_cursors WHERE stream_id = $1 ORDER BY perspective_name", connection);
    command.Parameters.AddWithValue(streamId);
    var cursors = new List<StreamCursorPosition>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      cursors.Add(new StreamCursorPosition(reader.GetString(0), await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(1)));
    }
    return cursors;
  }

  /// <inheritdoc />
  public async Task SetDueAsync(Guid streamId, DateTimeOffset? due, CancellationToken cancellationToken = default) {
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_set_stream_disposition_due($1, $2)", connection);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = due is { } at ? at : DBNull.Value });
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<StreamPolicyCandidate>> GetPolicyCandidatesAsync(
      IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, int limit, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(policies);
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT candidate_stream_id, candidate_stream_type, end_of_life_trigger, candidate_last_version, through_version " +
      $"FROM {_prefix}wh_stream_policy_candidates($1, $2, $3, $4, $5, $6, $7, $8, $9)", connection);
    command.Parameters.AddWithValue(now);
    command.Parameters.AddWithValue(limit);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = policies.Select(p => p.StreamType).ToArray() });
    command.Parameters.Add(_bigints(policies.Select(p => _microseconds(p.IdleTtl))));
    command.Parameters.Add(_bigints(policies.Select(p => _microseconds(p.MaxAge))));
    command.Parameters.Add(_bigints(policies.Select(p => p.KeepTailVersions)));
    command.Parameters.Add(_bigints(policies.Select(p => p.TenantByteCap)));
    // #2765, #2772 (migration 896): the closed claim prefixes of the run stream types, as (type, prefix) pairs so a type
    // shared by several runs carries each run's prefix; an open run is never ended by a whole-stream trigger.
    var runClaims = policies.SelectMany(p => p.ClosedClaimKeyPrefixes.Select(prefix => (p.StreamType, Prefix: prefix))).ToArray();
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = runClaims.Select(r => r.Prefix).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = runClaims.Select(r => r.StreamType).ToArray() });
    var candidates = new List<StreamPolicyCandidate>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      // The SQL answers with the enum's own numbers (1 IdleTtl, 2 MaxAge, 3 TenantByteCap, 4 VersionCap); only the version
      // cap carries the prefix's last version.
      var through = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? (long?)null : reader.GetInt64(4);
      candidates.Add(new StreamPolicyCandidate(reader.GetGuid(0), reader.GetString(1), (StreamEndOfLifeTrigger)reader.GetInt32(2), reader.GetInt64(3), through));
    }
    return candidates;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<UnclosedRun>> GetUnclosedRunsAsync(
      IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, TimeSpan grace, int limit, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(policies);
    // Keyed on the claim, not on being a run: a service that only receives a run's stream registers no claim prefix, and its
    // triggers already end the stream with no claim.
    var runs = policies.Where(p => p.ClosedClaimKeyPrefixes.Count > 0 && p.RunEndings.Count > 0).ToArray();
    var unclosed = new List<UnclosedRun>();
    if (runs.Length == 0) {
      return unclosed;
    }
    var claims = runs.SelectMany(p => p.ClosedClaimKeyPrefixes.Select(prefix => (p.StreamType, Prefix: prefix))).ToArray();
    var endings = runs.SelectMany(p => p.RunEndings).ToArray();
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT run_stream_id, run_stream_type, end_of_life_trigger, run_last_version, run_state " +
      $"FROM {_prefix}wh_unclosed_run_candidates($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)", connection);
    command.Parameters.AddWithValue(now);
    command.Parameters.AddWithValue(limit);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = grace });
    command.Parameters.Add(_texts(runs.Select(p => p.StreamType)));
    command.Parameters.Add(_bigints(runs.Select(p => _microseconds(p.IdleTtl))));
    command.Parameters.Add(_bigints(runs.Select(p => _microseconds(p.MaxAge))));
    command.Parameters.Add(_bigints(runs.Select(p => p.TenantByteCap)));
    command.Parameters.Add(_texts(claims.Select(c => c.StreamType)));
    command.Parameters.Add(_texts(claims.Select(c => c.Prefix)));
    command.Parameters.Add(_texts(endings.Select(e => e.StreamType)));
    command.Parameters.Add(_texts(endings.Select(e => e.EventType)));
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Boolean, Value = endings.Select(e => e.Reopens).ToArray() });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      // The SQL answers with both enums' own numbers.
      unclosed.Add(new UnclosedRun(
        new StreamPolicyCandidate(reader.GetGuid(0), reader.GetString(1), (StreamEndOfLifeTrigger)reader.GetInt32(2), reader.GetInt64(3), null),
        (UnclosedRunState)reader.GetInt32(4)));
    }
    return unclosed;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyDictionary<Guid, StreamDispositionReadiness>> GetReadinessAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streamIds);
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT ready_stream_id, readiness FROM {_prefix}wh_stream_disposition_readiness($1)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = streamIds.ToArray() });
    var readiness = new Dictionary<Guid, StreamDispositionReadiness>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      readiness[reader.GetGuid(0)] = (StreamDispositionReadiness)reader.GetInt32(1);
    }
    return readiness;
  }

  /// <inheritdoc />
  public async Task<bool> SealIfUnchangedAsync(Guid streamId, long lastVersion, string reason, DateTimeOffset now, CancellationToken cancellationToken = default) {
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_seal_stream_if_unchanged($1, $2, $3, $4)", connection);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(lastVersion);
    command.Parameters.AddWithValue(reason);
    command.Parameters.AddWithValue(now);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task SetTruncatedThroughAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default) {
    await using var connection = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_set_stream_truncated_through($1, $2)", connection);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(throughVersion);
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<PrefixCutSnapshot>> GetPrefixCutSnapshotsAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT cut_perspective_name, snapshot_at_event_id, holds_the_cut FROM {_prefix}wh_prefix_cut_snapshots($1, $2)", connection);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(throughVersion);
    var needed = new List<PrefixCutSnapshot>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var at = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? (Guid?)null : reader.GetGuid(1);
      needed.Add(new PrefixCutSnapshot(reader.GetString(0), at, reader.GetBoolean(2)));
    }
    return needed;
  }

  /// <inheritdoc />
  public async Task<bool> KeepPrefixCutSnapshotAsync(Guid streamId, string perspectiveName, Guid snapshotEventId, CancellationToken cancellationToken = default) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_keep_prefix_cut_snapshot($1, $2, $3)", connection);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(perspectiveName);
    command.Parameters.AddWithValue(snapshotEventId);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // A time span as whole microseconds, the resolution PostgreSQL keeps.
  private static long? _microseconds(TimeSpan? span) => span is { } value ? value.Ticks / TimeSpan.TicksPerMicrosecond : null;

  private static NpgsqlParameter _bigints(IEnumerable<long?> values) =>
    new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = values.ToArray() };

  private static NpgsqlParameter _texts(IEnumerable<string> values) =>
    new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = values.ToArray() };

  // A connection whose run stream warnings are logged. The handler goes with the connection object.
  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    connection.Notice += (_, e) => {
      if (e.Notice.MessageText.StartsWith(RUN_STREAMS_NOTICE, StringComparison.Ordinal)) {
        LogRunStreams(_logger, e.Notice.MessageText[RUN_STREAMS_NOTICE.Length..]);
      }
    };
    return connection;
  }

  [LoggerMessage(Level = LogLevel.Warning, Message = "Stream lifecycle ledger: {Outcome}")]
  private static partial void LogRunStreams(ILogger logger, string outcome);
}
