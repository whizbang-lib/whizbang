// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>How far a perspective table's key migration to <c>(id, deleted_id)</c> has come (#3063).</summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
public enum PerspectiveLifeKeyStage : short {
  /// <summary>Nothing done yet.</summary>
  Pending = 0,

  /// <summary><c>deleted_id</c> and <c>deleted_at</c> are on the table, with their checks not yet validated.</summary>
  ColumnsAdded = 1,

  /// <summary>The unique index on <c>(id, deleted_id)</c> is built and valid.</summary>
  IndexBuilt = 2,

  /// <summary>The checks are validated against every row.</summary>
  Validated = 3,

  /// <summary>The primary key is <c>(id, deleted_id)</c>: a stream can hold a live record and deleted ones.</summary>
  Swapped = 4,
}

/// <summary>
/// The stepped key migration of a perspective table (#3063): the names it uses. See
/// <see cref="PerspectiveLifeKeyMigrationStep"/>.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
public static class PerspectiveLifeKeyMigration {
  private const int IDENTIFIER_LIMIT = 63;

  /// <summary>The unique index on <c>(id, deleted_id)</c> the step builds and the primary key is swapped onto.</summary>
  /// <param name="table">The perspective table, unqualified.</param>
  /// <returns>The index name, within PostgreSQL's identifier limit.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:AnInterruptedIndexBuild_IsDroppedAndBuiltAgainAsync</tests>
  public static string IndexName(string table) => WithinLimit(table + "_lives_key");

  /// <summary>
  /// The two checks that keep <c>deleted_id</c> and <c>deleted_at</c> in agreement, by the names the schema generators
  /// give them: the live record has no <c>deleted_at</c>, and a deleted record always has one.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:AnEarlierReleasesTable_IsSteppedToTheLivesKey_WhileThatReleaseKeepsWritingAsync</tests>
  /// <remarks>A check's name is unique per table, so every perspective table names its two the same way.</remarks>
  public static IReadOnlyList<(string Name, string Check)> Checks { get; } = [
    ("wh_live_has_no_deleted_at", $"deleted_id <> {PerspectiveLifeKeys.LiveKeyLiteral} OR deleted_at IS NULL"),
    ("wh_deleted_has_deleted_at", $"deleted_id = {PerspectiveLifeKeys.LiveKeyLiteral} OR deleted_at IS NOT NULL"),
  ];

  /// <summary>
  /// The generators' identifier scheme, repeated because a runtime assembly cannot use a generator's: the name as it is
  /// when it fits, otherwise its first 54 characters and a 32-bit FNV-1a digest of the whole.
  /// </summary>
  internal static string WithinLimit(string name) {
    if (name.Length <= IDENTIFIER_LIMIT) {
      return name;
    }
    var hash = 2166136261u;
    foreach (var c in name) {
      hash = (hash ^ c) * 16777619u;
    }
    var suffix = "_" + hash.ToString("x8", CultureInfo.InvariantCulture);
    return name[..(IDENTIFIER_LIMIT - suffix.Length)] + suffix;
  }
}

/// <summary>
/// The maintenance step that migrates perspective tables an earlier release created to the <c>(id, deleted_id)</c> key
/// (#3063), one bounded step per table per cycle: add the columns and their checks (NOT VALID, so nothing is scanned),
/// build the unique index concurrently (dropping an invalid one an interrupted build left), validate the checks, then,
/// once no instance of an earlier release is live, swap the primary key onto the index in one short transaction. Each
/// step reads the catalog first, so it is idempotent and resumes where an interrupted one stopped; the stage reached is
/// recorded in <c>wh_perspective_life_keys</c> for an operator.
/// </summary>
/// <remarks>
/// Writes go on throughout. An earlier release names <c>ON CONFLICT (id)</c>, which the primary key on <c>id</c> serves
/// until the swap; this release names <c>(id, deleted_id)</c> as soon as the unique index is valid, which serves it
/// before and after. The swap waits for the lives gate, so no earlier release is live when <c>id</c> stops being unique.
/// </remarks>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
public sealed partial class PerspectiveLifeKeyMigrationStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each table's progress.</param>
  public PerspectiveLifeKeyMigrationStep(ILogger<PerspectiveLifeKeyMigrationStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static PerspectiveLifeKeyMigrationStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PerspectiveLifeKeyMigrationStep(
      services.GetService<ILogger<PerspectiveLifeKeyMigrationStep>>() ?? NullLogger<PerspectiveLifeKeyMigrationStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "perspective-life-keys";

  /// <inheritdoc />
  /// <remarks>Steps every registered perspective table not yet swapped, once each.</remarks>
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    foreach (var table in await _tablesAsync(context.Services, context.CancellationToken).ConfigureAwait(false)) {
      var stage = await StepTableAsync(context.Services, table, context.CancellationToken).ConfigureAwait(false);
      LogStage(_logger, table, stage);
    }
  }

  /// <summary>
  /// Runs the next bounded step of <paramref name="table"/>'s key migration and says where it stands.
  /// </summary>
  /// <param name="services">The services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="table">The perspective table, unqualified.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The stage the table has reached.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:AnEarlierReleasesTable_IsSteppedToTheLivesKey_WhileThatReleaseKeepsWritingAsync</tests>
  public static async Task<PerspectiveLifeKeyStage> StepTableAsync(IServiceProvider services, string table, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    var qualified = prefix + SqlText.Identifier(table);
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    var schema = database.Schema ?? await _currentSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
    if (!await _existsAsync(connection, qualified, cancellationToken).ConfigureAwait(false)) {
      return PerspectiveLifeKeyStage.Pending;
    }
    var shape = await PerspectiveLifeKeys.ReadShapeAsync(connection, null, qualified, cancellationToken).ConfigureAwait(false);
    var stage = shape switch {
      PerspectiveLifeKeyShape.NoLives => await _addColumnsAsync(connection, qualified, cancellationToken).ConfigureAwait(false),
      PerspectiveLifeKeyShape.SingleKey => await _buildIndexAsync(connection, schema, qualified, table, cancellationToken).ConfigureAwait(false),
      PerspectiveLifeKeyShape.LivesIndexed => await _validateOrSwapAsync(connection, prefix, qualified, table, cancellationToken).ConfigureAwait(false),
      _ => PerspectiveLifeKeyStage.Swapped,
    };
    PerspectiveLifeKeys.Forget(connection, qualified);
    await _recordAsync(connection, prefix, table, stage, cancellationToken).ConfigureAwait(false);
    return stage;
  }

  private static async Task<string> _currentSchemaAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand("SELECT current_schema()", connection);
    return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private static async Task<bool> _existsAsync(NpgsqlConnection connection, string qualified, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT EXISTS (SELECT 1 FROM pg_class WHERE oid = to_regclass($1) AND relkind IN ('r', 'p'))", connection);
    command.Parameters.AddWithValue(qualified);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private static async Task<PerspectiveLifeKeyStage> _addColumnsAsync(
      NpgsqlConnection connection, string qualified, CancellationToken cancellationToken) {
    // A constant default: adding the key column rewrites nothing, and every existing record is live. The guard runs in the
    // same transaction, under the lock already held, because pg_squeeze indexes such a default as empty (#3442).
    await _executeAsync(connection,
      $"ALTER TABLE {qualified} ADD COLUMN IF NOT EXISTS deleted_id UUID NOT NULL DEFAULT {PerspectiveLifeKeys.LiveKeyLiteral}, "
      + $"ADD COLUMN IF NOT EXISTS deleted_at TIMESTAMPTZ; {UnwrittenDefaultIndexes.GuardSql(qualified)}", cancellationToken).ConfigureAwait(false);
    await _ensureChecksAsync(connection, qualified, cancellationToken).ConfigureAwait(false);
    return PerspectiveLifeKeyStage.ColumnsAdded;
  }

  // The checks, NOT VALID so no existing row is scanned and no long lock is held; a schema pass that added the columns
  // without them (the Dapper schema) has them added here.
  private static async Task _ensureChecksAsync(
      NpgsqlConnection connection, string qualified, CancellationToken cancellationToken) {
    foreach (var (name, check) in PerspectiveLifeKeyMigration.Checks) {
      if (!await _hasConstraintAsync(connection, qualified, name, cancellationToken).ConfigureAwait(false)) {
        await _executeAsync(connection,
          $"ALTER TABLE {qualified} ADD CONSTRAINT {SqlText.Identifier(name)} CHECK ({check}) NOT VALID", cancellationToken).ConfigureAwait(false);
      }
    }
  }

  // The framework's concurrent index build: an invalid index an interrupted build left is dropped and built again, and a
  // build in progress elsewhere is stepped aside from. Until it is valid the table stays at its columns.
  private static async Task<PerspectiveLifeKeyStage> _buildIndexAsync(
      NpgsqlConnection connection, string schema, string qualified, string table, CancellationToken cancellationToken) {
    await _ensureChecksAsync(connection, qualified, cancellationToken).ConfigureAwait(false);
    var outcome = await ConcurrentIndexBuild.EnsureAsync(
      connection, schema,
      new ConcurrentIndexDefinition(table, PerspectiveLifeKeyMigration.IndexName(table), "(id, deleted_id)", null,
        "#3063: a stream's records by their life, which the primary key is swapped onto.", Unique: true),
      commandTimeoutSeconds: 0, cancellationToken: cancellationToken).ConfigureAwait(false);
    return outcome is ConcurrentIndexOutcome.Built or ConcurrentIndexOutcome.AlreadyValid
      ? PerspectiveLifeKeyStage.IndexBuilt
      : PerspectiveLifeKeyStage.ColumnsAdded;
  }

  private static async Task<PerspectiveLifeKeyStage> _validateOrSwapAsync(
      NpgsqlConnection connection, string prefix, string qualified, string table, CancellationToken cancellationToken) {
    var unvalidated = new List<string>();
    await using (var checks = new WhizbangNpgsqlCommand(
        "SELECT conname FROM pg_constraint WHERE conrelid = to_regclass($1) AND contype = 'c' AND NOT convalidated "
        + "AND pg_get_constraintdef(oid) LIKE '%deleted_id%'", connection)) {
      checks.Parameters.AddWithValue(qualified);
      await using var reader = await checks.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        unvalidated.Add(reader.GetString(0));
      }
    }
    if (unvalidated.Count > 0) {
      // A validation scans the table under a lock that lets writes go on.
      foreach (var name in unvalidated) {
        await _executeAsync(connection, $"ALTER TABLE {qualified} VALIDATE CONSTRAINT {SqlText.Identifier(name)}", cancellationToken)
          .ConfigureAwait(false);
      }
      return PerspectiveLifeKeyStage.Validated;
    }
    if (!await PerspectiveLifeKeys.GateOpenAsync(connection, null, prefix + "wh_settings", cancellationToken).ConfigureAwait(false)) {
      return PerspectiveLifeKeyStage.Validated;
    }
    await _swapAsync(connection, qualified, table, cancellationToken).ConfigureAwait(false);
    return PerspectiveLifeKeyStage.Swapped;
  }

  // The primary key moves onto the unique index in one short transaction: no instant without a unique key, and the lock
  // is waited for only briefly, so a long reader makes the step try again next cycle instead of queueing every write.
  private static async Task _swapAsync(NpgsqlConnection connection, string qualified, string table, CancellationToken cancellationToken) {
    string? primaryKey;
    await using (var name = new WhizbangNpgsqlCommand(
        "SELECT conname FROM pg_constraint WHERE conrelid = to_regclass($1) AND contype = 'p'", connection)) {
      name.Parameters.AddWithValue(qualified);
      primaryKey = await name.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
    var index = PerspectiveLifeKeyMigration.IndexName(table);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using (var swap = new WhizbangNpgsqlCommand(
        "SET LOCAL lock_timeout = '5s'; "
        + $"ALTER TABLE {qualified} "
        + (primaryKey is null ? "" : $"DROP CONSTRAINT {SqlText.Identifier(primaryKey)}, ")
        + $"ADD CONSTRAINT {SqlText.Identifier(primaryKey ?? table + "_pkey")} PRIMARY KEY USING INDEX {SqlText.Identifier(index)}",
        connection, transaction)) {
      await swap.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
  }

  private static async Task<bool> _hasConstraintAsync(
      NpgsqlConnection connection, string qualified, string name, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = to_regclass($1) AND conname = $2)", connection);
    command.Parameters.AddWithValue(qualified);
    command.Parameters.AddWithValue(name);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private static async Task _recordAsync(
      NpgsqlConnection connection, string prefix, string table, PerspectiveLifeKeyStage stage, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"""
      INSERT INTO {prefix}wh_perspective_life_keys AS k (table_name, stage, attempts, last_attempt_at,
        columns_added_at, index_built_at, validated_at, swapped_at)
      VALUES ($1, $2, 1, NOW(),
        CASE WHEN $2 >= 1 THEN NOW() END, CASE WHEN $2 >= 2 THEN NOW() END,
        CASE WHEN $2 >= 3 THEN NOW() END, CASE WHEN $2 >= 4 THEN NOW() END)
      ON CONFLICT (table_name) DO UPDATE SET
        stage = GREATEST(k.stage, EXCLUDED.stage),
        attempts = k.attempts + 1,
        last_attempt_at = NOW(),
        last_error = NULL,
        columns_added_at = COALESCE(k.columns_added_at, EXCLUDED.columns_added_at),
        index_built_at = COALESCE(k.index_built_at, EXCLUDED.index_built_at),
        validated_at = COALESCE(k.validated_at, EXCLUDED.validated_at),
        swapped_at = COALESCE(k.swapped_at, EXCLUDED.swapped_at)
      """, connection);
    command.Parameters.AddWithValue(table);
    command.Parameters.AddWithValue((short)stage);
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static async Task<List<string>> _tablesAsync(IServiceProvider services, CancellationToken cancellationToken) {
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT r.table_name FROM {prefix}wh_perspective_registry r "
      + $"WHERE NOT EXISTS (SELECT 1 FROM {prefix}wh_perspective_life_keys k WHERE k.stage >= 4 "
      + "AND k.table_name IN (r.table_name, r.table_name || '__store')) ORDER BY r.table_name", connection);
    var tables = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      tables.Add(PerspectiveStoreNames.Of(reader.GetString(0)));
    }
    return tables;
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Perspective table {Table} key migration to (id, deleted_id): {Stage}")]
  static partial void LogStage(ILogger logger, string table, PerspectiveLifeKeyStage stage);
}

/// <summary>
/// The maintenance step that opens the perspective lives gate (#3063): it latches <c>wh_settings</c>
/// <c>perspective_lives</c> once at least one instance is live and every live instance's heartbeat says it keeps
/// perspective lives. Until then a write that moves a record between lives is held, because an earlier release would
/// update a deleted record as if it were live; and no table's primary key is swapped.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:BeforeTheGateOpens_ADelete_IsHeld_AndLandsOnceItOpensAsync</tests>
public sealed partial class PerspectiveLivesGateStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs the cycle that opens the gate.</param>
  public PerspectiveLivesGateStep(ILogger<PerspectiveLivesGateStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static PerspectiveLivesGateStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PerspectiveLivesGateStep(
      services.GetService<ILogger<PerspectiveLivesGateStep>>() ?? NullLogger<PerspectiveLivesGateStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "perspective-lives-gate";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await OpenAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Asks the gate to open and says what it answered.</summary>
  /// <param name="services">The services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the gate answered: opened, open, or closed with how many live instances keep lives.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:BeforeTheGateOpens_ADelete_IsHeld_AndLandsOnceItOpensAsync</tests>
  public async Task<string> OpenAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {prefix}wh_open_perspective_lives_gate()", connection);
    var status = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    if (status == "opened") {
      LogOpened(_logger);
    } else {
      LogStatus(_logger, status);
    }
    return status;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Every live instance keeps perspective lives: soft deletes move records between lives, and perspective tables' keys are swapped to (id, deleted_id) (#3063). This is one-way")]
  static partial void LogOpened(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Perspective lives gate: {Status}")]
  static partial void LogStatus(ILogger logger, string status);
}

/// <summary>
/// The one-time backfill of a model's pre-upgrade deletion marker (#3063): for each table whose model declares
/// <c>[SoftDeleteMarker]</c> and has not been backfilled, every live record whose marker says deleted is moved aside as a
/// deleted record, keyed by the last event it applied and dated at that event's business time, and the table is recorded
/// as backfilled in the same transaction.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
public static class PerspectiveSoftDeleteBackfill {
  /// <summary>Backfills every declared marker not yet backfilled.</summary>
  /// <param name="services">The services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The number of records moved aside.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
  public static async Task<long> RunAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var markers = PerspectiveSoftDeleteMarkers.All;
    if (markers.Count == 0) {
      return 0;
    }
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    long moved = 0;
    foreach (var marker in markers) {
      foreach (var table in await _tablesOfAsync(connection, prefix, marker.PerspectiveName, cancellationToken).ConfigureAwait(false)) {
        moved += await _backfillAsync(connection, prefix, table, marker, cancellationToken).ConfigureAwait(false);
      }
    }
    return moved;
  }

  private static async Task<List<string>> _tablesOfAsync(
      NpgsqlConnection connection, string prefix, string perspectiveName, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT table_name FROM {prefix}wh_perspective_registry WHERE $1 = ANY(perspective_names)", connection);
    command.Parameters.AddWithValue(perspectiveName);
    var tables = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      tables.Add(PerspectiveStoreNames.Of(reader.GetString(0)));
    }
    return tables;
  }

  // The marker says deleted when a flag is true or a timestamp is set. A record with no recorded last event cannot be
  // keyed by it and stays live. One statement moves the records and records the table, so it runs once.
  private static async Task<long> _backfillAsync(
      NpgsqlConnection connection, string prefix, string table, PerspectiveSoftDeleteMarker marker, CancellationToken cancellationToken) {
    var qualified = prefix + SqlText.Identifier(table);
    if (await PerspectiveLifeKeys.ReadShapeAsync(connection, null, qualified, cancellationToken).ConfigureAwait(false)
        == PerspectiveLifeKeyShape.NoLives) {
      return 0;
    }
    var deleted = marker.IsBool
      ? "(t.data->>$2)::boolean IS TRUE"
      : "jsonb_typeof(t.data->$2) IS NOT NULL AND jsonb_typeof(t.data->$2) <> 'null'";
    await using var command = new WhizbangNpgsqlCommand($"""
      WITH pending AS (
        SELECT 1 WHERE NOT EXISTS (SELECT 1 FROM {prefix}wh_soft_delete_backfills b WHERE b.table_name = $1)
      ), moved AS (
        UPDATE {qualified} t
        SET deleted_id = (t.metadata->>'EventId')::uuid, deleted_at = t.updated_at
        WHERE EXISTS (SELECT 1 FROM pending)
          AND t.deleted_id = {PerspectiveLifeKeys.LiveKeyLiteral}
          AND {deleted}
          AND length(t.metadata->>'EventId') = 36 AND (t.metadata->>'EventId') ~* '^[0-9a-f-]+$'
          AND (t.metadata->>'EventId')::uuid <> {PerspectiveLifeKeys.LiveKeyLiteral}
        RETURNING 1
      ), recorded AS (
        INSERT INTO {prefix}wh_soft_delete_backfills (table_name, marker, records)
        SELECT $1, $2, (SELECT count(*) FROM moved) FROM pending
        ON CONFLICT (table_name) DO NOTHING
      )
      SELECT count(*) FROM moved
      """, connection);
    command.Parameters.AddWithValue(table);
    command.Parameters.AddWithValue(marker.JsonName);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }
}

/// <summary>
/// The maintenance step that runs the one-time <c>[SoftDeleteMarker]</c> backfill (#3063) each cycle: once the lives gate
/// is open, every declared marker not yet backfilled is backfilled; a backfilled table costs one probe.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
public sealed class PerspectiveSoftDeleteBackfillStep : IMaintenanceStep {
  /// <inheritdoc />
  public string Name => "perspective-soft-delete-backfill";

  /// <inheritdoc />
  /// <remarks>Held until the lives gate is open: an earlier release would update a moved record as if it were live.</remarks>
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    if (PerspectiveSoftDeleteMarkers.All.Count == 0) {
      return;
    }
    var database = PostgresArchiveConnection.For(context.Services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using (var connection = await database.Open(context.CancellationToken).ConfigureAwait(false)) {
      if (!await PerspectiveLifeKeys.GateOpenAsync(connection, null, prefix + "wh_settings", context.CancellationToken).ConfigureAwait(false)) {
        return;
      }
    }
    await PerspectiveSoftDeleteBackfill.RunAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }
}
