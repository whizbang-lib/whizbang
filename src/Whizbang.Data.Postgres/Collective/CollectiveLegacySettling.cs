// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Settles the collective applies of a model recorded before stamping, once (#3028 D5, I6): each is decided on every record
/// at its commit-order cut, in memory, the rule a replay folds it by today, and recorded as stamps, so every replay after it
/// folds the recorded decision and none evaluates its predicate again.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Dry run first.</strong> A dry run replays each record in memory with the legacy applies decided at their cut and
/// counts the records whose stored value differs from the settled one (the divergences the rule before stamping leaves),
/// writing nothing.
/// </para>
/// <para>
/// <strong>The pass.</strong> The pass captures the model's completed legacy applies when it starts, then walks the model's
/// records in id order, <see cref="CollectiveDefaults.RecaptureBatchSize"/> a page and at most
/// <see cref="CollectiveDefaults.MaxBatchesPerCycle"/> pages a cycle. Each record is rewound from its stream's start with the
/// legacy applies decided again at their cut: the row, a stamp for each apply that reaches it and the deletion of one that
/// no longer does are written in one statement, guarded by the row's version. The replay also writes the record's real life
/// id (the id of the event that started its life) into its metadata, and the record's earlier stamps, filed under the
/// placeholder life a record written before life ids carries, are moved to it in the same page. The pass stores its cursor
/// after each page, so an interrupted pass resumes there, and a record settled twice is settled to the same stamps. When it
/// passes the last record its applies are recorded stamped.
/// </para>
/// <para>
/// An apply recorded before the model key and tenant were recorded on applies is given them from its entry key and its
/// collective's scope when the pass starts.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#settling-legacy-applies</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveLegacySettlingTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingRetentionTests.cs:H29_LegacyCollectiveAppliedBeforeTheFloor_SettledAfterADryRunCount_RowsAgreeAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only identifiers quoted by PgIdentifier are formatted in; every value is a bound parameter.")]
public sealed partial class CollectiveLegacySettling : ICollectiveLegacySettling {
  private const string MODEL_NAME_PARAMETER = "model_name";
  private const string PASS_ID_PARAMETER = "pass_id";

  private readonly IServiceProvider _services;
  private readonly PostgresArchiveConnection _database;
  private readonly CollectiveDefaults _defaults;
  private readonly PerspectiveMetrics? _metrics;
  private readonly ILogger _logger;

  /// <summary>Creates the settling pass over the scope's services and the service's database.</summary>
  /// <param name="services">The scope's services: the runners and the runner registry.</param>
  /// <param name="database">The service's database.</param>
  public CollectiveLegacySettling(IServiceProvider services, PostgresArchiveConnection database) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(database);
    _services = services;
    _database = database;
    _defaults = services.GetService<CollectiveDefaults>() ?? CollectiveDefaults.BuiltIn();
    _metrics = services.GetService<PerspectiveMetrics>();
    _logger = services.GetService<ILogger<CollectiveLegacySettling>>() ?? NullLogger<CollectiveLegacySettling>.Instance;
  }

  /// <inheritdoc/>
  public async Task<CollectiveLegacySettleResult> SettleAsync(Type modelType, bool dryRun, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(modelType);
    cancellationToken.ThrowIfCancellationRequested();
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    var perspectives = _perspectivesOf(model);
    await _recordModelAndTenantAsync(model, cancellationToken).ConfigureAwait(false);
    if (dryRun) {
      var applies = await _legacyAppliesAsync(model, captured: null, cancellationToken).ConfigureAwait(false);
      return await _dryRunAsync(model, perspectives, applies, cancellationToken).ConfigureAwait(false);
    }
    var pass = await _openPassAsync(model, cancellationToken).ConfigureAwait(false);
    while (!pass.Finished) {
      pass = await _cycleAsync(pass, model, perspectives, cancellationToken).ConfigureAwait(false);
    }
    return new CollectiveLegacySettleResult(pass.Applies.Count, Differing: 0, pass.SettledRows);
  }

  /// <summary>
  /// Moves every open settling pass of this database on by one cycle: the maintenance step's body
  /// (<see cref="CollectiveOpenPassesStep"/>), so a pass an operator started completes without being asked again, within the
  /// same per-cycle budget.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many passes were open.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveLegacySettlingTests.cs:AnInterruptedPass_IsResumedByTheMaintenanceStep_ACycleAtATimeAsync</tests>
  public async Task<int> ContinueOpenPassesAsync(CancellationToken cancellationToken = default) {
    var open = new List<(long PassId, string Model)>();
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT s.pass_id, m.model_name FROM {_table(CollectiveTables.LEGACY_SETTLES)} s "
        + $"JOIN {_table(CollectiveTables.MODELS)} m ON m.model_key = s.model_key WHERE s.finished_at IS NULL ORDER BY s.pass_id", connection);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        open.Add((reader.GetInt64(0), reader.GetString(1)));
      }
    }
    foreach (var (passId, model) in open) {
      var pass = await _readPassAsync(passId, cancellationToken).ConfigureAwait(false);
      _ = await _cycleAsync(pass, model, _perspectivesOf(model), cancellationToken).ConfigureAwait(false);
    }
    return open.Count;
  }

  /// <summary>
  /// One cycle of a pass: at most <see cref="CollectiveDefaults.MaxBatchesPerCycle"/> pages, each settled and committed;
  /// the pass's last page records its applies stamped and closes it, and reports what remains unsettled.
  /// </summary>
  private async Task<SettlePass> _cycleAsync(SettlePass pass, string model, List<string> perspectives, CancellationToken cancellationToken) {
    var request = new CollectiveRedecisionRequest(
      model, await _legacyAppliesAsync(model, pass.Applies, cancellationToken).ConfigureAwait(false), Legacy: true);
    for (var page = 0; page < _defaults.MaxBatchesPerCycle && !pass.Finished; page++) {
      var rows = await _pageAsync(perspectives, pass.Cursor, cancellationToken).ConfigureAwait(false);
      await _settlePageAsync(rows, perspectives, request, cancellationToken).ConfigureAwait(false);
      pass = await _commitPageAsync(pass, rows, cancellationToken).ConfigureAwait(false);
    }
    if (pass.Finished) {
      var unsettled = await _unsettledAsync(cancellationToken).ConfigureAwait(false);
      _metrics?.UpdateCollectiveLegacyUnsettled(unsettled);
      LogSettled(_logger, model, pass.Applies.Count, pass.SettledRows, unsettled);
    }
    return pass;
  }

  private List<string> _perspectivesOf(string model) {
    var qualified = "global::" + model.Replace('+', '.');
    var perspectives = _services.GetRequiredService<IPerspectiveRunnerRegistry>().GetRegisteredPerspectives()
      .Where(p => string.Equals(p.ModelType, qualified, StringComparison.Ordinal))
      .Select(static p => p.ClrTypeName)
      .Order(StringComparer.Ordinal)
      .ToList();
    return perspectives.Count > 0
      ? perspectives
      : throw new InvalidOperationException($"No perspective of this host keeps {model} records, so there is nothing to settle.");
  }

  /// <summary>
  /// Gives the model's legacy applies that predate the recorded model key and tenant the two, from the entry key (whose model
  /// part is the model's CLR name) and the collective's scope, read from the hot store or, for a collective whose stream was
  /// archived, through the archive (D12), so the decisions read them as they read a stamped apply's.
  /// </summary>
  private async Task _recordModelAndTenantAsync(string model, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"UPDATE {_table(CollectiveTables.APPLY_PROGRESS)} p SET model_key = {_table(CollectiveTables.MODEL_KEY_FUNCTION)}(@model_name), "
      + $"tenant = COALESCE(p.tenant, (SELECT e.scope->>'t' FROM {_table("wh_event_store")} e WHERE e.event_id = p.event_id), "
      + $"(SELECT a.scope->>'t' FROM {_table("wh_event_archive")} a WHERE a.event_id = p.event_id)) "
      + "WHERE NOT p.stamped AND p.model_key IS NULL AND right(p.entry_key, length(@model_name) + 1) = ':' || @model_name", connection);
    command.Parameters.Add(new NpgsqlParameter(MODEL_NAME_PARAMETER, NpgsqlDbType.Text) { Value = model });
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The model's completed legacy applies whose payload is not recorded lost: those <paramref name="captured"/> names, or
  /// every one.
  /// </summary>
  private async Task<Dictionary<long, CollectiveRedecisionTarget>> _legacyAppliesAsync(
      string model, IReadOnlyList<long>? captured, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT p.apply_id, p.event_id, p.entry_key FROM {_table(CollectiveTables.APPLY_PROGRESS)} p "
      + $"JOIN {_table(CollectiveTables.MODELS)} m ON m.model_key = p.model_key WHERE m.model_name = @model_name "
      + "AND NOT p.stamped AND p.completed AND NOT p.abandoned AND p.payload_lost_at IS NULL "
      + "AND (@captured_ids::bigint[] IS NULL OR p.apply_id = ANY(@captured_ids::bigint[])) ORDER BY p.apply_id", connection);
    command.Parameters.Add(new NpgsqlParameter(MODEL_NAME_PARAMETER, NpgsqlDbType.Text) { Value = model });
    command.Parameters.Add(new NpgsqlParameter("captured_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = captured is null ? DBNull.Value : captured.ToArray(),
    });
    var applies = new Dictionary<long, CollectiveRedecisionTarget>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      // An apply recorded before options is payload version 0, whose behavior with a soft-deleted record was Apply.
      applies[reader.GetInt64(0)] = new CollectiveRedecisionTarget(reader.GetGuid(1), reader.GetString(2), CollectiveCoverageBits.LEGACY);
    }
    return applies;
  }

  /// <summary>The dry run: each record decided again in memory, the records whose stored value differs counted.</summary>
  private async Task<CollectiveLegacySettleResult> _dryRunAsync(
      string model, List<string> perspectives, Dictionary<long, CollectiveRedecisionTarget> applies, CancellationToken cancellationToken) {
    var request = new CollectiveRedecisionRequest(model, applies, Legacy: true);
    long differing = 0;
    Guid? cursor = null;
    while (true) {
      var rows = await _pageAsync(perspectives, cursor, cancellationToken).ConfigureAwait(false);
      await using (var scope = _services.CreateAsyncScope()) {
        var registry = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>();
        foreach (var row in rows) {
          foreach (var perspective in perspectives) {
            using (CollectiveRedecisionScope.Begin(request)) {
              var decided = await registry.GetRunner(perspective, scope.ServiceProvider)!
                .DecideCollectivesAgainAsync(row, perspective, cancellationToken).ConfigureAwait(false);
              differing += decided?.RowDiffers == true ? 1 : 0;
            }
          }
        }
      }
      if (rows.Count < _defaults.RecaptureBatchSize) {
        break;
      }
      cursor = rows[^1];
    }
    LogCounted(_logger, model, applies.Count, differing);
    return new CollectiveLegacySettleResult(applies.Count, differing, SettledRows: 0);
  }

  /// <summary>
  /// Settles one page: each record rewound from its stream's start with the legacy applies decided again, then its stamps
  /// filed under the placeholder life moved to the life the rewind recorded.
  /// </summary>
  private async Task _settlePageAsync(
      List<Guid> rows, List<string> perspectives, CollectiveRedecisionRequest request, CancellationToken cancellationToken) {
    await using (var scope = _services.CreateAsyncScope()) {
      var registry = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>();
      foreach (var row in rows) {
        foreach (var perspective in perspectives) {
          if (await _firstEventAsync(row, cancellationToken).ConfigureAwait(false) is not Guid first) {
            continue;
          }
          using (CollectiveRedecisionScope.Begin(request)) {
            _ = await registry.GetRunner(perspective, scope.ServiceProvider)!
              .RewindAndRunAsync(row, perspective, first, cancellationToken).ConfigureAwait(false);
          }
        }
      }
    }
    await _moveToRealLivesAsync(request.Model, perspectives, rows, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The stream's first event, the trigger a rewind from its start takes, or null for a stream with none.</summary>
  private async Task<Guid?> _firstEventAsync(Guid stream, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT event_id FROM {_table("wh_event_store")} WHERE stream_id = @stream_id ORDER BY version LIMIT 1", connection);
    command.Parameters.Add(new NpgsqlParameter("stream_id", NpgsqlDbType.Uuid) { Value = stream });
    return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
  }

  /// <summary>
  /// Moves the page's stamps filed under the placeholder life (the life a record written before life ids carries) to the real
  /// life the settling rewind recorded in the record's metadata (#3028), in one statement per table, the hot stamps and those
  /// kept beside the archive (D4) alike: a stamp the rewind already wrote under the real life, in either table, wins, and
  /// its placeholder copy goes. The tables are the perspectives' rows of
  /// <c>wh_perspective_registry</c>; a perspective it does not list keeps its placeholder stamps, which a replay folds all the same.
  /// </summary>
  private async Task _moveToRealLivesAsync(string model, List<string> perspectives, List<Guid> rows, CancellationToken cancellationToken) {
    if (rows.Count == 0) {
      return;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var tables = new List<string>();
    await using (var read = new WhizbangNpgsqlCommand(
        $"SELECT DISTINCT table_name FROM {_table("wh_perspective_registry")} WHERE perspective_names && @p", connection)) {
      read.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = perspectives.ToArray() });
      await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        tables.Add(reader.GetString(0));
      }
    }
    var hot = _table(CollectiveTables.STAMPS);
    var archived = _table(CollectiveTables.STAMPS_ARCHIVE);
    var models = _table(CollectiveTables.MODELS);
    foreach (var table in tables) {
      // #3028 D4: the hot stamps first, then those kept beside the archive, each against both tables, so a record keeps one
      // stamp of an apply wherever it is kept (a replay reads both, so two would fold twice).
      foreach (var stamps in new[] { hot, archived }) {
        await using var command = new WhizbangNpgsqlCommand(
          $"WITH lives AS (SELECT t.id AS row_id, (t.metadata->>'LifeId')::uuid AS life_id FROM {PgIdentifier.Qualify(_database.Schema, table)} t "
          + "WHERE t.id = ANY(@row_ids) AND NULLIF(t.metadata->>'LifeId', '') IS NOT NULL "
          + "AND COALESCE((to_jsonb(t)->>'deleted_id')::uuid, @placeholder) = @placeholder), "
          + $"m AS (SELECT model_key FROM {models} WHERE model_name = @model_name), "
          + $"moved AS (UPDATE {stamps} s SET life_id = l.life_id FROM lives l, m WHERE s.model_key = m.model_key AND s.row_id = l.row_id "
          + $"AND s.life_id = @placeholder AND NOT {_realLifeStamp(hot, archived)} RETURNING 1) "
          + $"DELETE FROM {stamps} s USING lives l, m WHERE s.model_key = m.model_key AND s.row_id = l.row_id AND s.life_id = @placeholder "
          + $"AND {_realLifeStamp(hot, archived)}", connection);
        command.Parameters.Add(new NpgsqlParameter("row_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rows.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("placeholder", NpgsqlDbType.Uuid) { Value = Guid.Empty });
        command.Parameters.Add(new NpgsqlParameter(MODEL_NAME_PARAMETER, NpgsqlDbType.Text) { Value = model });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      }
    }
  }

  // Whether the record already has a stamp of the apply under its real life, hot or kept beside the archive.
  private static string _realLifeStamp(string hot, string archived) =>
    $"(EXISTS (SELECT 1 FROM {hot} t WHERE t.model_key = s.model_key AND t.row_id = s.row_id AND t.apply_id = s.apply_id "
    + "AND t.life_id = l.life_id) "
    + $"OR EXISTS (SELECT 1 FROM {archived} t WHERE t.model_key = s.model_key AND t.row_id = s.row_id AND t.apply_id = s.apply_id "
    + "AND t.life_id = l.life_id))";

  /// <summary>The next page of the model's records after <paramref name="after"/>, in id order.</summary>
  private async Task<List<Guid>> _pageAsync(IReadOnlyList<string> perspectives, Guid? after, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT DISTINCT stream_id FROM {_table("wh_perspective_cursors")} WHERE perspective_name = ANY(@p) "
      + "AND (@after_row::uuid IS NULL OR stream_id > @after_row::uuid) ORDER BY stream_id LIMIT @n", connection);
    command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = perspectives.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("after_row", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Integer) { Value = _defaults.RecaptureBatchSize });
    var rows = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      rows.Add(reader.GetGuid(0));
    }
    return rows;
  }

  /// <summary>A settling pass as stored.</summary>
  private sealed record SettlePass(long PassId, IReadOnlyList<long> Applies, Guid? Cursor, long SettledRows, bool Finished);

  /// <summary>The model's open pass, or a new one capturing the model's completed legacy applies now.</summary>
  private async Task<SettlePass> _openPassAsync(string model, CancellationToken cancellationToken) {
    var progress = _table(CollectiveTables.APPLY_PROGRESS);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"WITH m AS (SELECT {_table(CollectiveTables.MODEL_KEY_FUNCTION)}(@model_name) AS model_key), "
      + $"open AS (SELECT s.pass_id FROM {_table(CollectiveTables.LEGACY_SETTLES)} s, m WHERE s.model_key = m.model_key AND s.finished_at IS NULL), "
      + $"made AS (INSERT INTO {_table(CollectiveTables.LEGACY_SETTLES)} (model_key, applies) SELECT m.model_key, "
      + $"ARRAY(SELECT p.apply_id FROM {progress} p WHERE p.model_key = m.model_key AND NOT p.stamped AND p.completed AND NOT p.abandoned "
      + "AND p.payload_lost_at IS NULL ORDER BY p.apply_id) FROM m WHERE NOT EXISTS (SELECT 1 FROM open) RETURNING pass_id) "
      + "SELECT COALESCE((SELECT pass_id FROM made), (SELECT pass_id FROM open))", connection);
    command.Parameters.Add(new NpgsqlParameter(MODEL_NAME_PARAMETER, NpgsqlDbType.Text) { Value = model });
    var passId = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    return await _readPassAsync(passId, cancellationToken).ConfigureAwait(false);
  }

  private async Task<SettlePass> _readPassAsync(long passId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT applies, cursor_row_id, settled_rows, finished_at IS NOT NULL FROM {_table(CollectiveTables.LEGACY_SETTLES)} WHERE pass_id = @pass_id",
      connection);
    command.Parameters.Add(new NpgsqlParameter(PASS_ID_PARAMETER, NpgsqlDbType.Bigint) { Value = passId });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new SettlePass(
      passId, reader.GetFieldValue<long[]>(0),
      reader.GetValue(1) as Guid?,
      reader.GetInt64(2),
      reader.GetBoolean(3));
  }

  /// <summary>
  /// Moves the pass past a settled page, compare-and-set on the cursor it started after; the last page also records the
  /// pass's applies stamped, so every replay from then on folds them through their stamps, and closes the pass.
  /// </summary>
  private async Task<SettlePass> _commitPageAsync(SettlePass pass, List<Guid> rows, CancellationToken cancellationToken) {
    var last = rows.Count < _defaults.RecaptureBatchSize;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new WhizbangNpgsqlCommand(
        $"WITH moved AS (UPDATE {_table(CollectiveTables.LEGACY_SETTLES)} SET cursor_row_id = COALESCE(@to_row::uuid, cursor_row_id), "
        + "settled_rows = settled_rows + @settled, finished_at = CASE WHEN @last THEN NOW() END "
        + "WHERE pass_id = @pass_id AND finished_at IS NULL AND cursor_row_id IS NOT DISTINCT FROM @from_row::uuid RETURNING applies) "
        + $"UPDATE {_table(CollectiveTables.APPLY_PROGRESS)} p SET stamped = TRUE, stamped_through_id = p.through_id "
        + "FROM moved WHERE @last AND p.apply_id = ANY(moved.applies)", connection);
      command.Parameters.Add(new NpgsqlParameter(PASS_ID_PARAMETER, NpgsqlDbType.Bigint) { Value = pass.PassId });
      command.Parameters.Add(new NpgsqlParameter("from_row", NpgsqlDbType.Uuid) { Value = (object?)pass.Cursor ?? DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter("to_row", NpgsqlDbType.Uuid) { Value = rows.Count > 0 ? rows[^1] : DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter("settled", NpgsqlDbType.Bigint) { Value = (long)rows.Count });
      command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.Boolean) { Value = last });
      await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    if (rows.Count > 0) {
      _metrics?.CollectiveLegacySettledRows.Add(rows.Count);
    }
    return await _readPassAsync(pass.PassId, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Completed collective applies recorded before stamping and not settled yet, across every model.</summary>
  private async Task<long> _unsettledAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT count(*) FROM {_table(CollectiveTables.APPLY_PROGRESS)} WHERE NOT stamped AND completed AND NOT abandoned "
      + "AND payload_lost_at IS NULL", connection);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private string _table(string name) => PgIdentifier.Qualify(_database.Schema, name);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Collective legacy settling of {ModelName}, dry run: {Applies} applies recorded before stamping; {Differing} records hold a value the settled result differs from (#3028 D5)")]
  static partial void LogCounted(ILogger logger, string modelName, int applies, long differing);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Collective legacy settling of {ModelName}: {Applies} applies settled over {Rows} records; {Unsettled} applies recorded before stamping remain unsettled across every model (#3028 D5)")]
  static partial void LogSettled(ILogger logger, string modelName, int applies, long rows, long unsettled);
}
