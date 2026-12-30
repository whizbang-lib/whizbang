// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Partitioning;

/// <summary>
/// Issue #1752: <c>wh_partition_partman</c>, one table's pg_partman pass. It re-bounds a converted table's oldest
/// partition from MINVALUE to the smallest key in three committed steps (pg_partman cannot read MINVALUE), registers
/// the table with <c>create_parent</c> once from the first interval no partition covers, keeps premake, clock-made
/// partitions and retention off in <c>part_config</c>, and calls <c>run_maintenance</c> for the table.
/// </summary>
/// <remarks>
/// <para>
/// The test server has no pg_partman, so these tests install a stand-in schema whose <c>create_parent</c> and
/// <c>run_maintenance</c> have pg_partman 5.5's exact signatures and record each call, and pass it as
/// <c>p_partman_schema</c>. That proves what the pass asks of pg_partman; what pg_partman then does with it was
/// verified by hand against a pg_partman 5.5 server (the CI image has no pg_partman).
/// </para>
/// <para>Every moment is passed explicitly, so no test reads a clock.</para>
/// </remarks>
/// <docs>operations/infrastructure/partitioned-ledgers#pg-partman</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/246_PartitionManagementByPgPartman.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class PgPartmanPartitionSqlTests : EFCoreTestBase {
  private const string PARTMAN = "fake_partman";
  private const string TABLE = "wh_partition_probe";
  private const string UUID_TABLE = "wh_partition_uuid_probe";
  private const string NOW = "2026-10-21 12:00:00+00";
  private const string DAY = "1 day";
  private const string REBOUNDING = "rebounding";
  private const string MAINTAINED = "maintained";
  private const string SPLIT = "split";

  // pg_partman 5.5's signatures, recorded rather than acted on.
  private const string FAKE_PARTMAN = $"""
    CREATE SCHEMA {PARTMAN};
    CREATE TABLE {PARTMAN}.part_config (
      parent_table TEXT PRIMARY KEY, control TEXT NOT NULL, partition_interval TEXT NOT NULL, premake INT NOT NULL,
      start_partition TEXT, default_table BOOLEAN, automatic_maintenance TEXT, jobmon BOOLEAN,
      time_encoder TEXT, time_decoder TEXT, retention TEXT, infinite_time_partitions BOOLEAN NOT NULL DEFAULT false);
    CREATE TABLE {PARTMAN}.calls (n SERIAL, fn TEXT NOT NULL, parent_table TEXT, jobmon BOOLEAN);
    CREATE FUNCTION {PARTMAN}.create_parent(
      p_parent_table text, p_control text, p_interval text, p_type text DEFAULT 'range', p_epoch text DEFAULT 'none',
      p_premake integer DEFAULT 4, p_start_partition text DEFAULT NULL, p_default_table boolean DEFAULT true,
      p_automatic_maintenance text DEFAULT 'on', p_constraint_cols text[] DEFAULT NULL, p_template_table text DEFAULT NULL,
      p_jobmon boolean DEFAULT true, p_date_trunc_interval text DEFAULT NULL, p_control_not_null boolean DEFAULT true,
      p_time_encoder text DEFAULT NULL, p_time_decoder text DEFAULT NULL, p_offset_id bigint DEFAULT 0)
    RETURNS boolean AS $$
      INSERT INTO {PARTMAN}.calls (fn, parent_table, jobmon) VALUES ('create_parent', p_parent_table, p_jobmon);
      INSERT INTO {PARTMAN}.part_config (parent_table, control, partition_interval, premake, start_partition,
        default_table, automatic_maintenance, jobmon, time_encoder, time_decoder)
      VALUES (p_parent_table, p_control, p_interval, p_premake, p_start_partition, p_default_table,
        p_automatic_maintenance, p_jobmon, p_time_encoder, p_time_decoder);
      SELECT true;
    $$ LANGUAGE sql;
    CREATE FUNCTION {PARTMAN}.run_maintenance(
      p_parent_table text DEFAULT NULL, p_analyze boolean DEFAULT false, p_jobmon boolean DEFAULT true)
    RETURNS void AS $$
      INSERT INTO {PARTMAN}.calls (fn, parent_table, jobmon) VALUES ('run_maintenance', p_parent_table, p_jobmon);
    $$ LANGUAGE sql;
    """;

  // Same pg_partman 5.5 signatures, plus real child partition creation on create_parent so tests
  // reproduce PostgreSQL's default-partition constraint check when attaching partitions.
  private const string ATTACHING_PARTMAN = $$"""
    CREATE SCHEMA {{PARTMAN}};
    CREATE TABLE {{PARTMAN}}.part_config (
      parent_table TEXT PRIMARY KEY, control TEXT NOT NULL, partition_interval TEXT NOT NULL, premake INT NOT NULL,
      start_partition TEXT, default_table BOOLEAN, automatic_maintenance TEXT, jobmon BOOLEAN,
      time_encoder TEXT, time_decoder TEXT, retention TEXT, infinite_time_partitions BOOLEAN NOT NULL DEFAULT false);
    CREATE TABLE {{PARTMAN}}.calls (n SERIAL, fn TEXT NOT NULL, parent_table TEXT, jobmon BOOLEAN);
    CREATE TABLE {{PARTMAN}}.default_held_at_create (held BOOLEAN NOT NULL);
    CREATE FUNCTION {{PARTMAN}}.create_parent(
      p_parent_table text, p_control text, p_interval text, p_type text DEFAULT 'range', p_epoch text DEFAULT 'none',
      p_premake integer DEFAULT 4, p_start_partition text DEFAULT NULL, p_default_table boolean DEFAULT true,
      p_automatic_maintenance text DEFAULT 'on', p_constraint_cols text[] DEFAULT NULL, p_template_table text DEFAULT NULL,
      p_jobmon boolean DEFAULT true, p_date_trunc_interval text DEFAULT NULL, p_control_not_null boolean DEFAULT true,
      p_time_encoder text DEFAULT NULL, p_time_decoder text DEFAULT NULL, p_offset_id bigint DEFAULT 0)
    RETURNS boolean AS $fn$
    DECLARE
      v_start TIMESTAMPTZ := COALESCE(p_start_partition::timestamptz, date_trunc('day', now()));
      v_step INTERVAL := p_interval::interval;
      v_lo TIMESTAMPTZ;
      v_hi TIMESTAMPTZ;
      v_key_type REGTYPE;
      v_child TEXT;
    BEGIN
      -- Whether this session already holds the default partition as pg_partman starts: what a split left locked.
      INSERT INTO {{PARTMAN}}.default_held_at_create (held)
      SELECT EXISTS (SELECT 1 FROM pg_locks l
                     WHERE l.relation = to_regclass(p_parent_table || '_default') AND l.pid = pg_backend_pid()
                       AND l.mode = 'AccessExclusiveLock' AND l.granted);
      INSERT INTO {{PARTMAN}}.calls (fn, parent_table, jobmon) VALUES ('create_parent', p_parent_table, p_jobmon);
      INSERT INTO {{PARTMAN}}.part_config (parent_table, control, partition_interval, premake, start_partition,
        default_table, automatic_maintenance, jobmon, time_encoder, time_decoder)
      VALUES (p_parent_table, p_control, p_interval, p_premake, p_start_partition, p_default_table,
        p_automatic_maintenance, p_jobmon, p_time_encoder, p_time_decoder);

      SELECT a.atttypid::regtype INTO v_key_type
      FROM pg_attribute a
      WHERE a.attrelid = p_parent_table::regclass AND a.attname = p_control;

      FOR i IN 0..p_premake LOOP
        v_lo := v_start + i * v_step;
        v_hi := v_start + (i + 1) * v_step;
        v_child := split_part(p_parent_table, '.', 2) || '_pm_' || to_char(v_lo AT TIME ZONE 'UTC', 'YYYYMMDD');
        EXECUTE format('CREATE TABLE %I PARTITION OF %s FOR VALUES FROM (%L) TO (%L)',
          v_child, p_parent_table, _wh_partition_bound(v_lo, v_key_type), _wh_partition_bound(v_hi, v_key_type));
      END LOOP;
      RETURN true;
    END;
    $fn$ LANGUAGE plpgsql;
    CREATE FUNCTION {{PARTMAN}}.run_maintenance(
      p_parent_table text DEFAULT NULL, p_analyze boolean DEFAULT false, p_jobmon boolean DEFAULT true)
    RETURNS void AS $fn$
      INSERT INTO {{PARTMAN}}.calls (fn, parent_table, jobmon) VALUES ('run_maintenance', p_parent_table, p_jobmon);
    $fn$ LANGUAGE sql;
    """;

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await connection.ExecuteAsync("SET statement_timeout = '30s'");
    return connection;
  }

  private static async Task<List<(string Action, string Name)>> _passAsync(
      NpgsqlConnection connection, string table = TABLE, int ahead = 3, string? partman = PARTMAN, string now = NOW,
      string interval = DAY) {
    var results = new List<(string Action, string Name)>();
    await using var command = connection.CreateCommand();
    command.CommandText =
      "SELECT action, partition_name FROM wh_partition_partman(@table, @interval::interval, @ahead, @partman, @now::timestamptz)";
    command.Parameters.AddWithValue(nameof(table), table);
    command.Parameters.AddWithValue(nameof(interval), interval);
    command.Parameters.AddWithValue(nameof(ahead), ahead);
    command.Parameters.Add(new NpgsqlParameter(nameof(partman), NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)partman ?? DBNull.Value });
    command.Parameters.AddWithValue(nameof(now), now);
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      results.Add((reader.GetString(0), reader.GetString(1)));
    }
    return results;
  }

  private static List<string> _actions(List<(string Action, string Name)> results) => [.. results.Select(r => r.Action)];

  // #3220: the passes a maintenance cycle runs: again while a pass split an interval out of the default partition (each
  // pass its own statement, so each split commits on its own). Every pass's results, in order.
  private static async Task<List<List<(string Action, string Name)>>> _passesAsync(NpgsqlConnection connection, string table) {
    var passes = new List<List<(string Action, string Name)>>();
    do {
      passes.Add(await _passAsync(connection, table));
    } while (passes.Count < 10 && passes[^1].Exists(r => r.Action == SPLIT));
    return passes;
  }

  // A plain table the conversion turns into a partitioned one whose oldest partition is bounded below by MINVALUE.
  private static async Task _convertedProbeAsync(NpgsqlConnection connection) {
    await connection.ExecuteAsync($"CREATE TABLE {TABLE} (id BIGSERIAL PRIMARY KEY, at TIMESTAMPTZ NOT NULL, note TEXT)");
    await connection.ExecuteAsync($"INSERT INTO {TABLE} (at, note) VALUES ('2026-10-01 08:00+00', 'old'), ('2026-10-21 09:00+00', 'today')");
    await connection.ExecuteScalarAsync<string>($"SELECT wh_partition_convert('{TABLE}', 'at', '{DAY}', '{NOW}'::timestamptz)");
  }

  private static Task<string?> _boundOfAsync(NpgsqlConnection connection, string partition) =>
    connection.ExecuteScalarAsync<string?>(
      "SELECT pg_get_expr(c.relpartbound, c.oid) FROM pg_class c WHERE c.relname = @partition", new { partition });

  private static Task<long> _callsAsync(NpgsqlConnection connection, string fn) =>
    connection.ExecuteScalarAsync<long>($"SELECT count(*) FROM {PARTMAN}.calls WHERE fn = @fn", new { fn });

  [Test]
  public async Task AConvertedTablesOldestPartition_IsReboundedFromTheSmallestKey_InThreeStepsAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(FAKE_PARTMAN);
    await _convertedProbeAsync(connection);
    var legacy = TABLE + "_legacy";
    await Assert.That(await _boundOfAsync(connection, legacy)).IsEqualTo("FOR VALUES FROM (MINVALUE) TO ('2026-10-22 00:00:00+00')");

    var first = await _passAsync(connection);
    var second = await _passAsync(connection);
    var checkAfterTwo = await connection.ExecuteScalarAsync<bool>(
      $"SELECT convalidated FROM pg_constraint WHERE conrelid = '{legacy}'::regclass AND conname = 'wh_partition_lower_bound'");
    var third = await _passAsync(connection);

    await Assert.That(_actions(first)).IsEquivalentTo([REBOUNDING]).Because("step one adds the check, unvalidated, and nothing else");
    await Assert.That(_actions(second)).IsEquivalentTo([REBOUNDING]).Because("step two validates it");
    await Assert.That(checkAfterTwo).IsTrue();
    await Assert.That(_actions(third)).IsEquivalentTo(["rebounded", "registered", MAINTAINED])
      .Because("only a table pg_partman can read is given to it");
    await Assert.That(await _boundOfAsync(connection, legacy)).IsEqualTo("FOR VALUES FROM ('-infinity') TO ('2026-10-22 00:00:00+00')");
    await Assert.That(await connection.ExecuteScalarAsync<long>(
      $"SELECT count(*) FROM pg_constraint WHERE conrelid = '{legacy}'::regclass AND conname = 'wh_partition_lower_bound'"))
      .IsEqualTo(0L).Because("the check only carried the new bound past the attach");
    await Assert.That(await connection.ExecuteScalarAsync<string>($"SELECT string_agg(note, ',' ORDER BY at) FROM {legacy}"))
      .IsEqualTo("old,today").Because("the partition holds exactly the rows it held");
  }

  [Test]
  public async Task AUuidKeyedTablesOldestPartition_IsReboundedFromTheEmptyUuidAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(FAKE_PARTMAN);
    await connection.ExecuteAsync($"CREATE TABLE {UUID_TABLE} (id UUID NOT NULL PRIMARY KEY, note TEXT)");
    await connection.ExecuteAsync($"INSERT INTO {UUID_TABLE} (id, note) VALUES (@id, 'today')",
      new { id = Guid.CreateVersion7(DateTimeOffset.Parse("2026-10-21 09:00+00", CultureInfo.InvariantCulture)) });
    await connection.ExecuteScalarAsync<string>($"SELECT wh_partition_convert('{UUID_TABLE}', 'id', '{DAY}', '{NOW}'::timestamptz)");

    for (var step = 0; step < 3; step++) {
      await _passAsync(connection, UUID_TABLE);
    }

    await Assert.That(await _boundOfAsync(connection, UUID_TABLE + "_legacy"))
      .IsEqualTo("FOR VALUES FROM ('00000000-0000-0000-0000-000000000000') TO ('01a160e8-5000-0000-0000-000000000000')");
    await Assert.That(await connection.ExecuteScalarAsync<long>($"SELECT count(*) FROM {UUID_TABLE}_legacy")).IsEqualTo(1L);
  }

  [Test]
  public async Task TheRebound_WhileTheTableIsInUse_IsDeferred_AndChangesNothingAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(FAKE_PARTMAN);
    await _convertedProbeAsync(connection);
    await using var reader = await _openAsync();
    await using var transaction = await reader.BeginTransactionAsync();
    await using (var hold = new NpgsqlCommand($"SELECT count(*) FROM {TABLE}_legacy", reader, transaction)) {
      await hold.ExecuteScalarAsync();
    }

    var results = await _passAsync(connection);

    await Assert.That(_actions(results)).IsEquivalentTo(["deferred"]);
    await Assert.That(await connection.ExecuteScalarAsync<long>(
      $"SELECT count(*) FROM pg_constraint WHERE conrelid = '{TABLE}_legacy'::regclass AND conname = 'wh_partition_lower_bound'"))
      .IsEqualTo(0L);
    await Assert.That(await _callsAsync(connection, "create_parent")).IsEqualTo(0L);
  }

  [Test]
  public async Task TheFirstPass_RegistersTheTableOnce_FromTheFirstUncoveredInterval_AndMaintainsItAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(FAKE_PARTMAN);
    await connection.ExecuteAsync(
      $"CREATE TABLE {TABLE} (id BIGSERIAL, at TIMESTAMPTZ NOT NULL, PRIMARY KEY (id, at)) PARTITION BY RANGE (at)");
    // The built-in manager kept it before: 10-21 to 10-24 exist.
    await connection.ExecuteAsync($"SELECT * FROM wh_partition_maintain('{TABLE}', '{DAY}', 3, NULL, '{NOW}'::timestamptz)");

    var first = await _passAsync(connection);
    var second = await _passAsync(connection);

    await Assert.That(_actions(first)).IsEquivalentTo(["registered", MAINTAINED]);
    await Assert.That(_actions(second)).IsEquivalentTo([MAINTAINED]).Because("a registered table is not registered again");
    await Assert.That(await _callsAsync(connection, "create_parent")).IsEqualTo(1L);
    await Assert.That(await _callsAsync(connection, "run_maintenance")).IsEqualTo(2L);
    var (parent, control, interval, premake, start) = await connection.QuerySingleAsync<(string Parent, string Control, string Interval, int Premake, string Start)>(
      $"SELECT parent_table, control, partition_interval, premake, start_partition FROM {PARTMAN}.part_config");
    var (defaultTable, automatic, jobmon, encoder, retention, infinite) = await connection.QuerySingleAsync<(bool DefaultTable, string Automatic, bool Jobmon, string? Encoder, string? Retention, bool Infinite)>(
      $"SELECT default_table, automatic_maintenance, jobmon, time_encoder, retention, infinite_time_partitions FROM {PARTMAN}.part_config");
    await Assert.That(parent).IsEqualTo("public." + TABLE);
    await Assert.That(control).IsEqualTo("at");
    await Assert.That(interval).IsEqualTo(DAY);
    await Assert.That(premake).IsEqualTo(3).Because("pg_partman creates as far ahead as the built-in manager would");
    await Assert.That(start).IsEqualTo("2026-10-25 00:00:00+00")
      .Because("pg_partman starts at the first day no partition covers, so it never overlaps one the built-in manager made");
    await Assert.That(defaultTable).IsFalse().Because("the manager keeps the default partition itself");
    await Assert.That(automatic).IsEqualTo("off").Because("this pass is the maintenance, on the maintainer duty's holder");
    await Assert.That(jobmon).IsFalse();
    await Assert.That(encoder).IsNull();
    await Assert.That(retention).IsNull().Because("the built-in manager drops, carrying unconsumed signals first");
    await Assert.That(infinite).IsTrue().Because("partitions are made from the clock, not from the newest row");
    await Assert.That(await connection.ExecuteScalarAsync<long>(
      $"SELECT count(*) FROM {PARTMAN}.calls WHERE fn = 'run_maintenance' AND parent_table = 'public.{TABLE}' AND NOT jobmon"))
      .IsEqualTo(2L).Because("run_maintenance is called for this table alone");
  }

  [Test]
  public async Task AUuidKey_IsRegisteredWithTheVersion7EncoderAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(FAKE_PARTMAN);
    await connection.ExecuteAsync($"CREATE TABLE {UUID_TABLE} (id UUID NOT NULL PRIMARY KEY) PARTITION BY RANGE (id)");

    await _passAsync(connection, UUID_TABLE);

    var (encoder, decoder, start) = await connection.QuerySingleAsync<(string? Encoder, string? Decoder, string Start)>(
      $"SELECT time_encoder, time_decoder, start_partition FROM {PARTMAN}.part_config");
    await Assert.That(encoder).IsEqualTo(PARTMAN + ".uuid7_time_encoder");
    await Assert.That(decoder).IsEqualTo(PARTMAN + ".uuid7_time_decoder");
    await Assert.That(start).IsEqualTo("2026-10-21 00:00:00+00").Because("with no partition yet, it starts at the current day");
  }

  [Test]
  public async Task RetentionSetOnTheTable_IsTurnedBackOff_SoTheBuiltInDropCarriesSignalsFirstAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(FAKE_PARTMAN);
    await connection.ExecuteAsync(
      $"CREATE TABLE {TABLE} (id BIGSERIAL, at TIMESTAMPTZ NOT NULL, PRIMARY KEY (id, at)) PARTITION BY RANGE (at)");
    await _passAsync(connection);
    await connection.ExecuteAsync($"UPDATE {PARTMAN}.part_config SET retention = '1 day', premake = 9, infinite_time_partitions = false");

    var results = await _passAsync(connection, ahead: 5);
    var again = await _passAsync(connection, ahead: 5);

    await Assert.That(_actions(results)).IsEquivalentTo(["configured", MAINTAINED]);
    await Assert.That(_actions(again)).IsEquivalentTo([MAINTAINED]).Because("settings already as needed are not reported");
    var (retention, premake, infinite) = await connection.QuerySingleAsync<(string? Retention, int Premake, bool Infinite)>(
      $"SELECT retention, premake, infinite_time_partitions FROM {PARTMAN}.part_config");
    await Assert.That(retention).IsNull();
    await Assert.That(premake).IsEqualTo(5).Because("premake follows the create-ahead option");
    await Assert.That(infinite).IsTrue();
  }

  [Test]
  public async Task WithoutPgPartman_ThePassRaisesNamingTheSettingAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(
      $"CREATE TABLE {TABLE} (id BIGSERIAL, at TIMESTAMPTZ NOT NULL, PRIMARY KEY (id, at)) PARTITION BY RANGE (at)");

    var error = await Assert.That(async () => await _passAsync(connection, partman: null)).Throws<PostgresException>();

    await Assert.That(error!.SqlState).IsEqualTo(PostgresErrorCodes.UndefinedObject);
    await Assert.That(error.MessageText).Contains("Whizbang:Workers:Maintenance:Partitioning:Strategy");
  }

  [Test]
  public async Task APlainTable_IsSkippedAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(FAKE_PARTMAN);
    await connection.ExecuteAsync($"CREATE TABLE {TABLE} (id BIGSERIAL PRIMARY KEY, at TIMESTAMPTZ NOT NULL)");

    var results = await _passAsync(connection);

    await Assert.That(results).IsEquivalentTo([("skipped", TABLE)]);
    await Assert.That(await _callsAsync(connection, "create_parent")).IsEqualTo(0L);
  }

  [Test]
  public async Task ANegativeAhead_IsRejectedAsync() {
    await using var connection = await _openAsync();

    var error = await Assert.That(async () => await _passAsync(connection, ahead: -1)).Throws<PostgresException>();

    await Assert.That(error!.SqlState).IsEqualTo(PostgresErrorCodes.InvalidParameterValue);
  }

  [Test]
  public async Task AFreshTableWithDefaultHoldingTodaysRows_SucceedsOnFirstPass_AndMovesRowsIntoRangePartitionAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(ATTACHING_PARTMAN);
    var eventId = Guid.CreateVersion7(DateTimeOffset.Parse("2026-10-21 09:00+00", CultureInfo.InvariantCulture));
    await connection.ExecuteAsync(
      """
      INSERT INTO wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
      VALUES (@eventId, @recordedAt::timestamptz, @routeId, 'Test.Event', '{}'::jsonb)
      """,
      new { eventId, recordedAt = "2026-10-21 09:00:00+00", routeId = Guid.NewGuid() });

    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_default"))
      .IsEqualTo(1L).Because("before maintenance runs, today's row lands in the default partition");

    var results = (await _passesAsync(connection, "wh_event_metadata_staging")).SelectMany(p => p).ToList();

    await Assert.That(_actions(results)).Contains("registered").And.Contains(MAINTAINED);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_default"))
      .IsEqualTo(0L).Because("today's row moved out of _default into today's range partition");
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_p20261021"))
      .IsEqualTo(1L);
    await Assert.That(await connection.ExecuteScalarAsync<string>($"SELECT start_partition FROM {PARTMAN}.part_config"))
      .IsEqualTo("2026-10-22 00:00:00+00")
      .Because("create_parent starts at the first uncovered interval after today's split partition");
  }

  [Test]
  public async Task AFreshUuidTableWithDefaultHoldingTodaysRows_SucceedsOnFirstPass_AndMovesRowsIntoRangePartitionAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(ATTACHING_PARTMAN);
    var eventId = Guid.CreateVersion7(DateTimeOffset.Parse("2026-10-21 09:00+00", CultureInfo.InvariantCulture));
    await connection.ExecuteAsync("INSERT INTO wh_receptor_handled (event_id) VALUES (@eventId)", new { eventId });

    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_receptor_handled_default"))
      .IsEqualTo(1L);

    var results = (await _passesAsync(connection, "wh_receptor_handled")).SelectMany(p => p).ToList();

    await Assert.That(_actions(results)).Contains("registered").And.Contains(MAINTAINED);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_receptor_handled_default"))
      .IsEqualTo(0L);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_receptor_handled_p20261021"))
      .IsEqualTo(1L);
    await Assert.That(await connection.ExecuteScalarAsync<string>($"SELECT start_partition FROM {PARTMAN}.part_config"))
      .IsEqualTo("2026-10-22 00:00:00+00");
  }

  [Test]
  public async Task AFreshTableWithDefaultHoldingRows_WhileDefaultIsInUse_IsDeferred_WithoutCallingCreateParentAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(ATTACHING_PARTMAN);
    await connection.ExecuteAsync(
      """
      INSERT INTO wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
      VALUES (@eventId, @recordedAt::timestamptz, @routeId, 'Test.Event', '{}'::jsonb)
      """,
      new { eventId = Guid.CreateVersion7(), recordedAt = "2026-10-21 09:00:00+00", routeId = Guid.NewGuid() });

    await using var reader = await _openAsync();
    await using var transaction = await reader.BeginTransactionAsync();
    await using (var hold = new NpgsqlCommand("SELECT count(*) FROM wh_event_metadata_staging_default", reader, transaction)) {
      await hold.ExecuteScalarAsync();
    }

    var results = await _passAsync(connection, "wh_event_metadata_staging");

    await Assert.That(_actions(results)).IsEquivalentTo(["deferred"]);
    await Assert.That(await _callsAsync(connection, "create_parent")).IsEqualTo(0L);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging"))
      .IsEqualTo(1L).Because("deferring never loses any row");
  }

  [Test]
  public async Task AFreshTableWithDefaultHoldingAheadRows_SucceedsOnFirstPass_AndMovesAllConflictingRowsAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(ATTACHING_PARTMAN);
    await connection.ExecuteAsync(
      """
      INSERT INTO wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata) VALUES
      (@e1, '2026-10-21 09:00:00+00'::timestamptz, @r, 'Test.Event', '{}'::jsonb),
      (@e2, '2026-10-23 09:00:00+00'::timestamptz, @r, 'Test.Event', '{}'::jsonb)
      """,
      new { e1 = Guid.CreateVersion7(), e2 = Guid.CreateVersion7(), r = Guid.NewGuid() });

    var results = (await _passesAsync(connection, "wh_event_metadata_staging")).SelectMany(p => p).ToList();

    await Assert.That(_actions(results)).Contains("registered").And.Contains(MAINTAINED);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_default"))
      .IsEqualTo(0L);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_p20261021"))
      .IsEqualTo(1L);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_p20261023"))
      .IsEqualTo(1L);
    await Assert.That(await connection.ExecuteScalarAsync<string>($"SELECT start_partition FROM {PARTMAN}.part_config"))
      .IsEqualTo("2026-10-24 00:00:00+00");
  }

  [Test]
  public async Task AFreshTableWithEmptyOrHistoricalOnlyDefault_DoesNotSplitBeforeCreateParentAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(ATTACHING_PARTMAN);
    await connection.ExecuteAsync(
      """
      INSERT INTO wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
      VALUES (@eventId, '2026-10-10 09:00:00+00'::timestamptz, @routeId, 'Test.Event', '{}'::jsonb)
      """,
      new { eventId = Guid.CreateVersion7(), routeId = Guid.NewGuid() });

    var results = await _passAsync(connection, "wh_event_metadata_staging");

    await Assert.That(_actions(results)).IsEquivalentTo(["registered", MAINTAINED]);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_default"))
      .IsEqualTo(1L).Because("rows older than today stay in _default without blocking create_parent");
    await Assert.That(await connection.ExecuteScalarAsync<string>($"SELECT start_partition FROM {PARTMAN}.part_config"))
      .IsEqualTo("2026-10-21 00:00:00+00");
  }

  /// <summary>
  /// #3220: on an existing database, the split held ACCESS EXCLUSIVE on _default through every interval's move and
  /// ATTACH, create_parent and run_maintenance, all one statement, blocking inserts for all of it. Each split is now a
  /// pass of its own, which commits; pg_partman runs only in a pass that split nothing, with _default not held.
  /// </summary>
  [Test]
  public async Task ASplit_CommitsOnItsOwn_AndCreateParentRunsInALaterPass_WithTheDefaultUnlockedAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(ATTACHING_PARTMAN);
    await connection.ExecuteAsync(
      """
      INSERT INTO wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata) VALUES
      (@e1, '2026-10-21 09:00:00+00'::timestamptz, @r, 'Test.Event', '{}'::jsonb),
      (@e2, '2026-10-22 09:00:00+00'::timestamptz, @r, 'Test.Event', '{}'::jsonb)
      """,
      new { e1 = Guid.CreateVersion7(), e2 = Guid.CreateVersion7(), r = Guid.NewGuid() });

    var first = await _passAsync(connection, "wh_event_metadata_staging");

    await Assert.That(first).IsEquivalentTo([(SPLIT, "wh_event_metadata_staging_p20261021")])
      .Because("a pass splits one interval and returns, so its statement commits and releases _default");
    await Assert.That(await _callsAsync(connection, "create_parent")).IsEqualTo(0L)
      .Because("pg_partman never runs in the statement that holds _default for a split");

    var rest = await _passesAsync(connection, "wh_event_metadata_staging");

    await Assert.That(rest.ConvertAll(p => string.Join(",", _actions(p)))).IsEquivalentTo([SPLIT, "registered," + MAINTAINED])
      .Because("the second interval in a pass of its own, then pg_partman");
    await Assert.That(await connection.ExecuteScalarAsync<bool>($"SELECT bool_or(held) FROM {PARTMAN}.default_held_at_create"))
      .IsFalse().Because("create_parent starts with _default not held by the pass");
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_default")).IsEqualTo(0L);
    await Assert.That(await connection.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_event_metadata_staging_p20261021") + await connection.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_event_metadata_staging_p20261022")).IsEqualTo(2L).Because("no row is lost or left behind");
    await Assert.That(await connection.ExecuteScalarAsync<long>(
        "SELECT count(*) FROM pg_constraint WHERE conname LIKE 'wh_event_metadata_staging_p2026102%_bounds'"))
      .IsEqualTo(0L).Because("the bounds constraint that spares ATTACH a scan is dropped once the partition constraint says the same");
    await Assert.That(await connection.ExecuteScalarAsync<string>($"SELECT start_partition FROM {PARTMAN}.part_config"))
      .IsEqualTo("2026-10-23 00:00:00+00");
  }

  /// <summary>
  /// #3220: the interval steps were epoch seconds, which would misalign a calendar month. A month never reaches them:
  /// the pass refuses an interval with a month part before anything moves (partition intervals are whole hours).
  /// </summary>
  [Test]
  public async Task AMonthInterval_IsRefusedBeforeAnyRowMovesAsync() {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync(ATTACHING_PARTMAN);
    await connection.ExecuteAsync(
      """
      INSERT INTO wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
      VALUES (@e, '2026-10-31 09:00:00+00'::timestamptz, @r, 'Test.Event', '{}'::jsonb)
      """,
      new { e = Guid.CreateVersion7(), r = Guid.NewGuid() });

    PostgresException? refused = null;
    try {
      await _passAsync(connection, "wh_event_metadata_staging", interval: "1 month");
    } catch (PostgresException ex) {
      refused = ex;
    }

    await Assert.That(refused?.SqlState).IsEqualTo(PostgresErrorCodes.InvalidParameterValue)
      .Because("a partition interval is a whole number of hours with no month part");
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_metadata_staging_default"))
      .IsEqualTo(1L).Because("nothing moved");
    await Assert.That(await _callsAsync(connection, "create_parent")).IsEqualTo(0L);
  }
}
