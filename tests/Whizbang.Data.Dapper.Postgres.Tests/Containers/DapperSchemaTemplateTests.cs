// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.Containers;

/// <summary>
/// The migrated schema every <see cref="PostgresTestBase"/> test starts from is built once, as a template database, and
/// each test gets a copy of it (#2725).
/// </summary>
/// <remarks>
/// Each test here that builds works on a template of its own, named under <see cref="TEST_PREFIX"/>, so it neither waits
/// for nor disturbs the template the rest of the run copies.
/// </remarks>
[Category("Integration")]
public class DapperSchemaTemplateTests {
  /// <summary>The prefix this class's own templates are named under, apart from the run's.</summary>
  private const string TEST_PREFIX = "dptmplt";

  /// <summary>A schema small enough to build in milliseconds, for the tests of the build's mechanics.</summary>
  private static readonly SchemaStep[] _tinySchema = [
    new("tiny-schema", "CREATE TABLE public.tiny (id int PRIMARY KEY); INSERT INTO public.tiny VALUES (1);", SchemaStepKind.Script),
  ];

  /// <summary>
  /// The tiny schema plus the two tables a copy renews its per-database values in, for the tests that copy through
  /// <see cref="DapperSchemaTemplate.CreateCopyAsync"/>.
  /// </summary>
  private static readonly SchemaStep[] _copyableSchema = [
    .. _tinySchema,
    new("copyable-schema",
      "CREATE TABLE public.wh_service_config (service_id uuid, created_at timestamptz); "
      + "CREATE TABLE public.wh_settings (setting_key text, setting_value text);", SchemaStepKind.Script),
  ];

  private static Task _copyableMigrateAsync(string connectionString, CancellationToken cancellationToken) =>
    DapperSchemaTemplate.ApplyStepsAsync(connectionString, _copyableSchema, cancellationToken);

  private static string _newTemplateName() =>
    string.Create(CultureInfo.InvariantCulture, $"{TEST_PREFIX}_{Guid.NewGuid():N}");

  private static Task _tinyMigrateAsync(string connectionString, CancellationToken cancellationToken) =>
    DapperSchemaTemplate.ApplyStepsAsync(connectionString, _tinySchema, cancellationToken);

  private static async Task<T?> _scalarAsync<T>(string sql, string? databaseName, CancellationToken cancellationToken,
      string? database = null) {
    var builder = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) { Pooling = false };
    if (database is not null) {
      builder.Database = database;
    }
    await using var connection = new NpgsqlConnection(builder.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(sql, connection);
    if (databaseName is not null) {
      _ = command.Parameters.AddWithValue("name", databaseName);
    }
    var value = await command.ExecuteScalarAsync(cancellationToken);
    return value is null or DBNull ? default : (T)value;
  }

  private static Task<uint?> _oidAsync(string name, CancellationToken cancellationToken) =>
    _scalarAsync<uint?>("SELECT oid FROM pg_database WHERE datname = @name", name, cancellationToken);

  private static async Task _dropTemplateAsync(string name) {
    await using var admin = new NpgsqlConnection(SharedPostgresContainer.ConnectionString);
    await admin.OpenAsync();
    await using var unmark = new NpgsqlCommand(
      $"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_database WHERE datname = '{name}') THEN "
      + $"ALTER DATABASE {name} WITH IS_TEMPLATE false; END IF; END $$", admin);
    await unmark.ExecuteNonQueryAsync();
    await PerTestDatabaseFactory.DropAsync(name);
  }

  /// <summary>Copies the template and reads one value out of the copy.</summary>
  private static async Task<T?> _readFromACopyAsync<T>(string template, string sql, CancellationToken cancellationToken) {
    var copy = await PerTestDatabaseFactory.CreateFromTemplateAsync("dptmpltcopy", template, cancellationToken);
    try {
      return await _scalarAsync<T>(sql, null, cancellationToken, database: copy.Name);
    } finally {
      await PerTestDatabaseFactory.DropAsync(copy.Name, cancellationToken: CancellationToken.None);
    }
  }

  [Test]
  public async Task TheSteps_AreTheSchemaThenTheBootstrapThenEveryMigrationInOrderAsync() {
    var steps = DapperSchemaTemplate.Steps;
    var files = Directory.GetFiles(DapperSchemaTemplate.MigrationsDirectory(), "*.sql")
      .Select(Path.GetFileName).Cast<string>().Order(MigrationFileOrder.Instance).ToList();

    await Assert.That(files.Count).IsGreaterThan(100).Because("the scan must find the migrations, or an empty list proves nothing");
    await Assert.That(steps[0].Name).IsEqualTo(DapperSchemaTemplate.INFRASTRUCTURE_STEP);
    await Assert.That(steps[0].Kind).IsEqualTo(SchemaStepKind.Script);
    await Assert.That(steps[1].Name).IsEqualTo(DapperSchemaTemplate.RETIRED_TABLE_STEP)
      .Because("the bootstrap both drivers run before the migrations comes before them here too (#2345)");
    await Assert.That(steps[1].Kind).IsEqualTo(SchemaStepKind.Script);
    await Assert.That(steps.Skip(2).Select(step => step.Name)).IsEquivalentTo(files, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every migration file is applied, in ordinal order, as the runner orders them");
    await Assert.That(steps.Skip(2).All(step => step.Kind == SchemaStepKind.Migration)).IsTrue();

    var last = files[^1];
    var raw = await File.ReadAllTextAsync(Path.Combine(DapperSchemaTemplate.MigrationsDirectory(), last));
    await Assert.That(steps[^1].Sql).IsEqualTo(MigrationConstants.Apply(raw.Replace("__SCHEMA__", "public", StringComparison.Ordinal)))
      .Because("a migration is applied, and hashed, after the substitution the runtime provider makes");
  }

  [Test]
  public async Task TheFingerprint_CoversEveryStepItsOrderAndKindAsync() {
    var steps = DapperSchemaTemplate.Steps.ToList();
    var fingerprint = DapperSchemaTemplate.ComputeFingerprint(steps);

    await Assert.That(DapperSchemaTemplate.ComputeFingerprint(steps)).IsEqualTo(fingerprint);
    await Assert.That(DapperSchemaTemplate.Fingerprint).IsEqualTo(fingerprint);
    await Assert.That(fingerprint).Matches("^[0-9a-f]{64}$");
    await Assert.That(DapperSchemaTemplate.TemplateName)
      .IsEqualTo($"{DapperSchemaTemplate.TEMPLATE_PREFIX}_{fingerprint[..DapperSchemaTemplate.NAME_HASH_LENGTH]}");

    var editedText = steps.ToList();
    editedText[^1] = editedText[^1] with { Sql = editedText[^1].Sql + "\n-- edited" };
    var reordered = steps.ToList();
    (reordered[^1], reordered[^2]) = (reordered[^2], reordered[^1]);
    var rekinded = steps.ToList();
    rekinded[0] = rekinded[0] with { Kind = SchemaStepKind.Migration };
    var shifted = steps.ToList();
    // The same characters split differently between a name and its text.
    shifted[0] = shifted[0] with { Name = shifted[0].Name + "x", Sql = shifted[0].Sql[1..] };

    await Assert.That(DapperSchemaTemplate.ComputeFingerprint(editedText)).IsNotEqualTo(fingerprint);
    await Assert.That(DapperSchemaTemplate.ComputeFingerprint(reordered)).IsNotEqualTo(fingerprint);
    await Assert.That(DapperSchemaTemplate.ComputeFingerprint(rekinded)).IsNotEqualTo(fingerprint);
    await Assert.That(DapperSchemaTemplate.ComputeFingerprint(shifted)).IsNotEqualTo(fingerprint);
  }

  [Test]
  [Timeout(240_000)]
  public async Task AMissingTemplate_IsBuiltMarkedStampedAndClosedToConnectionsAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var name = _newTemplateName();
    try {
      var outcome = await DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-built", _tinyMigrateAsync, cancellationToken);

      await Assert.That(outcome).IsEqualTo(TemplateOutcome.Built);
      await Assert.That(await _scalarAsync<bool>("SELECT datistemplate FROM pg_database WHERE datname = @name", name, cancellationToken))
        .IsTrue();
      await Assert.That(await _scalarAsync<bool>("SELECT datallowconn FROM pg_database WHERE datname = @name", name, cancellationToken))
        .IsFalse().Because("one open connection to the template fails every copy with 55006");
      var stamp = await _scalarAsync<string>("SELECT shobj_description(oid, 'pg_database') FROM pg_database WHERE datname = @name",
        name, cancellationToken);
      await Assert.That(DapperSchemaTemplate.TryReadStamp(stamp, out _)).IsTrue()
        .Because("the sweep measures a template's age by its stamp");
      await Assert.That(await _readFromACopyAsync<string>(name, "SELECT obj_description('public'::regnamespace, 'pg_namespace')",
        cancellationToken)).IsEqualTo(DapperSchemaTemplate.MarkerFor("fp-built"));
      await Assert.That(await _readFromACopyAsync<int>(name, "SELECT id FROM public.tiny", cancellationToken)).IsEqualTo(1);
    } finally {
      await _dropTemplateAsync(name);
    }
  }

  [Test]
  [Timeout(240_000)]
  public async Task AnExistingTemplate_IsReusedNotRebuiltAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var name = _newTemplateName();
    try {
      await DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-reuse", _tinyMigrateAsync, cancellationToken);
      var oid = await _oidAsync(name, cancellationToken);
      var migrated = false;

      var outcome = await DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-reuse",
        (_, _) => { migrated = true; return Task.CompletedTask; }, cancellationToken);

      await Assert.That(outcome).IsEqualTo(TemplateOutcome.Reused);
      await Assert.That(migrated).IsFalse().Because("the name carries the hash of everything a build applies");
      await Assert.That(await _oidAsync(name, cancellationToken)).IsEqualTo(oid);
    } finally {
      await _dropTemplateAsync(name);
    }
  }

  [Test]
  [Timeout(240_000)]
  public async Task ADatabaseUnderTheNameThatIsNotATemplate_IsReplacedAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var name = _newTemplateName();
    try {
      // What a build that stopped between its rename and marking the database a template leaves behind.
      var leftover = await PerTestDatabaseFactory.CreateAsync("dptmpltleft", cancellationToken: cancellationToken);
      await _scalarAsync<object>($"ALTER DATABASE {leftover.Name} RENAME TO {name}", null, cancellationToken);

      var outcome = await DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-leftover", _tinyMigrateAsync, cancellationToken);

      await Assert.That(outcome).IsEqualTo(TemplateOutcome.Rebuilt);
      await Assert.That(await _readFromACopyAsync<int>(name, "SELECT id FROM public.tiny", cancellationToken)).IsEqualTo(1);
    } finally {
      await _dropTemplateAsync(name);
    }
  }

  /// <summary>
  /// Two processes reaching for a template that does not exist yet: one builds it, the other waits for it and uses it.
  /// </summary>
  /// <remarks>
  /// The two calls go straight to the cross-process step, past the in-process gate, which is what two test processes
  /// sharing one container do. Without the advisory lock both would build, and the second rename would fail on the
  /// name the first took (42P04).
  /// </remarks>
  [Test]
  [Timeout(240_000)]
  public async Task CallersRacingForAMissingTemplate_BuildItOnceAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var name = _newTemplateName();
    try {
      var outcomes = await Task.WhenAll(
        DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-race", _tinyMigrateAsync, cancellationToken),
        DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-race", _tinyMigrateAsync, cancellationToken));

      await Assert.That(outcomes.Order()).IsEquivalentTo([TemplateOutcome.Built, TemplateOutcome.Reused]);
    } finally {
      await _dropTemplateAsync(name);
    }
  }

  [Test]
  [Timeout(240_000)]
  public async Task AFailedBuild_LeavesNeitherTheTemplateNorItsBuildDatabaseAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var name = _newTemplateName();
    string? buildDatabase = null;
    try {
      Task failingMigration(string connectionString, CancellationToken ct) {
        buildDatabase = new NpgsqlConnectionStringBuilder(connectionString).Database;
        throw new InvalidOperationException("migration failed");
      }

      await Assert.That(async () => await DapperSchemaTemplate.EnsureTemplateAsync(
          name, "fp-failed", failingMigration, cancellationToken))
        .Throws<InvalidOperationException>();

      await Assert.That(buildDatabase).IsNotNull();
      await Assert.That(await _oidAsync(buildDatabase!, cancellationToken)).IsNull()
        .Because("a half-migrated build database is dropped, not left for the hourly sweep");
      await Assert.That(await _oidAsync(name, cancellationToken)).IsNull()
        .Because("only a finished build is renamed to the template's name");

      var outcome = await DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-failed", _tinyMigrateAsync, cancellationToken);
      await Assert.That(outcome).IsEqualTo(TemplateOutcome.Built)
        .Because("a failure is not remembered: the next caller builds");
    } finally {
      await _dropTemplateAsync(name);
    }
  }

  [Test]
  [Timeout(120_000)]
  public async Task TheSweep_DropsOnlyTemplatesUnderThePrefixUnusedForTooLongAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var prefix = string.Create(CultureInfo.InvariantCulture, $"dptmpls{Guid.NewGuid():N}")[..20];
    var old = $"{prefix}_old";
    var recent = $"{prefix}_recent";
    var kept = $"{prefix}_kept";
    var unreadable = $"{prefix}_unreadable";
    var notATemplate = $"{prefix}_plain";
    var all = new[] { old, recent, kept, unreadable, notATemplate };
    try {
      foreach (var name in all) {
        var scratch = await PerTestDatabaseFactory.CreateAsync("dptmplsweep", cancellationToken: cancellationToken);
        await _scalarAsync<object>($"ALTER DATABASE {scratch.Name} RENAME TO {name}", null, cancellationToken);
      }
      async Task stampAsync(string name, string comment, bool template) {
        await _scalarAsync<object>($"COMMENT ON DATABASE {name} IS '{comment}'", null, cancellationToken);
        await _scalarAsync<object>($"ALTER DATABASE {name} WITH IS_TEMPLATE {(template ? "true" : "false")}", null,
          cancellationToken);
      }
      // Ages by the database's clock, which is the one the sweep measures against.
      var now = await _scalarAsync<DateTime>("SELECT now()", null, cancellationToken);
      static string stamp(DateTime when) => when.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
      await stampAsync(old, stamp(now.AddDays(-2)), template: true);
      await stampAsync(recent, stamp(now.AddHours(-1)), template: true);
      await stampAsync(kept, stamp(now.AddDays(-30)), template: true);
      await stampAsync(unreadable, "not a stamp", template: true);
      await stampAsync(notATemplate, stamp(now.AddDays(-30)), template: false);

      var swept = await DapperSchemaTemplate.SweepStaleTemplatesAsync(prefix, keep: kept, TimeSpan.FromDays(1), cancellationToken);

      await Assert.That(swept).IsEqualTo(1);
      await Assert.That(await _oidAsync(old, cancellationToken)).IsNull();
      await Assert.That((await _oidAsync(recent, cancellationToken)).HasValue).IsTrue()
        .Because("another worktree or process used it within the window");
      await Assert.That((await _oidAsync(kept, cancellationToken)).HasValue).IsTrue()
        .Because("the caller's own template is never swept, whatever its stamp");
      await Assert.That((await _oidAsync(unreadable, cancellationToken)).HasValue).IsTrue()
        .Because("a template whose age cannot be read was not stamped by this code, and is left alone");
      await Assert.That((await _oidAsync(notATemplate, cancellationToken)).HasValue).IsTrue()
        .Because("only templates are swept here; scratch databases have a sweep of their own");
    } finally {
      foreach (var name in all) {
        await _dropTemplateAsync(name);
      }
    }
  }

  /// <summary>
  /// Every test's copy has the per-database values of its own that a database migrated for that test alone had.
  /// </summary>
  [Test]
  [Timeout(240_000)]
  public async Task TwoCopies_EachHaveTheirOwnPerDatabaseValuesAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var first = await DapperSchemaTemplate.CreateDatabaseAsync("dptmpltid", cancellationToken);
    var second = await DapperSchemaTemplate.CreateDatabaseAsync("dptmpltid", cancellationToken);
    try {
      foreach (var (table, column) in DapperSchemaTemplate.RenewedPerCopy) {
        var read = $"SELECT coalesce(string_agg({column}::text, ',' ORDER BY {column}::text), '') FROM public.{table}";
        var firstValue = await _scalarAsync<string>(read, null, cancellationToken, database: first.Name);
        var secondValue = await _scalarAsync<string>(read, null, cancellationToken, database: second.Name);

        await Assert.That(firstValue).IsNotNull().And.IsNotEmpty();
        await Assert.That(firstValue).IsNotEqualTo(secondValue)
          .Because($"{table}.{column} is a per-database value, renewed in every copy");
      }
    } finally {
      await PerTestDatabaseFactory.DropAsync(first.Name, cancellationToken: CancellationToken.None);
      await PerTestDatabaseFactory.DropAsync(second.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// What two migrations from scratch leave differently, beyond when they ran, is exactly what a copy gives a new
  /// value: anything else a migration seeds per database would be shared by every copy.
  /// </summary>
  /// <remarks>
  /// Derived by machine rather than listed by reading the migrations: two empty databases are migrated the way the
  /// template is, and every table's rows are compared with their date and time columns left out. A new migration that
  /// seeds a random or per-database value fails here until <see cref="DapperSchemaTemplate.ReidentifyStatements"/>
  /// renews it.
  /// </remarks>
  [Test]
  [Timeout(300_000)]
  public async Task TwoMigrationsFromScratch_DifferOnlyInWhatACopyRenewsAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var first = await PerTestDatabaseFactory.CreateAsync("dptmpltscr", cancellationToken: cancellationToken);
    var second = await PerTestDatabaseFactory.CreateAsync("dptmpltscr", cancellationToken: cancellationToken);
    try {
      var firstColumns = await _migratedColumnsAsync(first, cancellationToken);
      var secondColumns = await _migratedColumnsAsync(second, cancellationToken);

      await Assert.That(firstColumns.Count).IsGreaterThan(100).Because("the scan must read the migrated tables");
      var differing = firstColumns.Keys.Union(secondColumns.Keys)
        .Where(column => firstColumns.GetValueOrDefault(column) != secondColumns.GetValueOrDefault(column))
        .Order()
        .ToList();
      var accountedFor = DapperSchemaTemplate.RenewedPerCopy.Concat(DapperSchemaTemplate.LocalRowKeys).Order().ToList();

      await Assert.That(differing).IsEquivalentTo(accountedFor)
        .Because("a value a migration seeds per database is renewed in every copy or is a key local to it, and the "
          + "lists name only what differs: " + string.Join(", ", differing.Select(c => $"{c.Table}.{c.Column}")));
    } finally {
      await PerTestDatabaseFactory.DropAsync(first.Name, cancellationToken: CancellationToken.None);
      await PerTestDatabaseFactory.DropAsync(second.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// A copy started while another process rebuilds the template waits for the rebuild, rather than finding the name
  /// gone. A rebuild holds the template's lock and drops the old template before it renames the new one in; a copy
  /// that took no lock read the name in that window and failed with 3D000 (a full suite lost 55 tests to it).
  /// </summary>
  [Test]
  [Timeout(240_000)]
  public async Task ACopy_StartedWhileTheTemplateIsRebuilt_WaitsForTheRebuildAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var name = _newTemplateName();
    var aside = name + "_aside";
    var key = DapperSchemaTemplate.LockKey(name);
    Task<PerTestDatabase>? copying = null;
    try {
      await DapperSchemaTemplate.EnsureTemplateAsync(name, "fp-wait", _copyableMigrateAsync, cancellationToken);
      await using var rebuild = new NpgsqlConnection(
        new NpgsqlConnectionStringBuilder(PerTestDatabaseFactory.ForSetup(SharedPostgresContainer.ConnectionString)) {
          Pooling = false,
        }.ConnectionString);
      await rebuild.OpenAsync(cancellationToken);
      // Hold the lock as a rebuild does, and take the name away as its drop does.
      await _runAsync(rebuild, "SELECT pg_advisory_lock(@key)", key, cancellationToken);
      await _runAsync(rebuild, $"ALTER DATABASE {name} WITH IS_TEMPLATE false", null, cancellationToken);
      await _runAsync(rebuild, $"ALTER DATABASE {name} RENAME TO {aside}", null, cancellationToken);

      copying = DapperSchemaTemplate.CreateCopyAsync(name, "dptmpltwait", cancellationToken);
      // The copy either ends (it did not wait) or queues behind the rebuild's lock: each is its own signal.
      while (!copying.IsCompleted && !await _someoneWaitsOnAsync(rebuild, key, cancellationToken)) {
        cancellationToken.ThrowIfCancellationRequested();
      }
      await Assert.That(copying.IsCompleted).IsFalse()
        .Because("a copy that does not wait for a rebuild in progress finds the template's name missing (3D000)");

      // The rebuild finishes: the name is back, a template again, and the lock goes.
      await _runAsync(rebuild, $"ALTER DATABASE {aside} RENAME TO {name}", null, cancellationToken);
      await _runAsync(rebuild, $"ALTER DATABASE {name} WITH IS_TEMPLATE true ALLOW_CONNECTIONS false", null, cancellationToken);
      await _runAsync(rebuild, "SELECT pg_advisory_unlock(@key)", key, cancellationToken);

      var copy = await copying;
      await Assert.That(await _scalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)",
          copy.Name, cancellationToken))
        .IsTrue()
        .Because("once the rebuild is done, the waiting copy is made from the rebuilt template");
    } finally {
      if (copying is not null) {
        try {
          var copy = await copying;
          await PerTestDatabaseFactory.DropAsync(copy.Name, cancellationToken: CancellationToken.None);
        } catch (Npgsql.PostgresException) {
          // The copy that did not wait failed; the assertion above already said so.
        }
      }
      await _dropTemplateAsync(aside);
      await _dropTemplateAsync(name);
    }
  }

  private static async Task _runAsync(NpgsqlConnection connection, string sql, long? key, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(sql, connection);
    if (key is not null) {
      _ = command.Parameters.AddWithValue(nameof(key), key.Value);
    }
    await command.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <summary>Whether another session waits on the advisory lock <paramref name="key"/> (a bigint key's two halves).</summary>
  private static async Task<bool> _someoneWaitsOnAsync(NpgsqlConnection connection, long key, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand("""
      SELECT EXISTS (
        SELECT 1 FROM pg_locks
        WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1
          AND classid::bigint = ((@key >> 32) & 4294967295) AND objid::bigint = (@key & 4294967295))
      """, connection);
    _ = command.Parameters.AddWithValue(nameof(key), key);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  /// <summary>
  /// Migrates <paramref name="database"/> as the template is and reads each column's values, sorted, date and time
  /// columns left out.
  /// </summary>
  private static async Task<Dictionary<(string Table, string Column), string>> _migratedColumnsAsync(
      PerTestDatabase database, CancellationToken cancellationToken) {
    var connectionString = new NpgsqlConnectionStringBuilder(PerTestDatabaseFactory.ForSetup(database.ConnectionString)) {
      Pooling = false,
    }.ConnectionString;
    await DapperSchemaTemplate.ApplyStepsAsync(connectionString, DapperSchemaTemplate.Steps, cancellationToken);

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    var columns = new List<(string Table, string Column)>();
    await using (var list = new NpgsqlCommand("""
        SELECT c.table_name, c.column_name
        FROM information_schema.columns c
        JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name
        WHERE c.table_schema = 'public' AND t.table_type = 'BASE TABLE'
          AND c.data_type NOT IN ('timestamp with time zone', 'timestamp without time zone', 'date',
                                  'time with time zone', 'time without time zone')
        """, connection)) {
      await using var reader = await list.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        columns.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    var values = new Dictionary<(string Table, string Column), string>();
    foreach (var (table, column) in columns) {
      await using var read = new NpgsqlCommand(
        $"SELECT coalesce(string_agg(v, E'\\n' ORDER BY v), '') FROM (SELECT \"{column}\"::text AS v FROM public.\"{table}\") s",
        connection);
      values[(table, column)] = (string)(await read.ExecuteScalarAsync(cancellationToken))!;
    }
    return values;
  }

  /// <summary>
  /// A migration is applied in a transaction of its own, so one that takes an explicit table lock runs as it does under
  /// the runner (outside a transaction block it fails with 25P01), and a batched region is sent until it reports no
  /// rows left.
  /// </summary>
  [Test]
  [Timeout(120_000)]
  public async Task AMigration_RunsInATransactionOfItsOwn_AndABatchedRegionUntilItReportsNoRowsAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("dptmpltapply", cancellationToken: cancellationToken);
    try {
      var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ConnectionString;
      SchemaStep[] steps = [
        new("setup", """
          CREATE TABLE public.batch_src (id int PRIMARY KEY, done boolean NOT NULL DEFAULT false);
          INSERT INTO public.batch_src (id) SELECT g FROM generate_series(1, 7) g;
          CREATE FUNCTION public.drain(p_limit int) RETURNS bigint LANGUAGE plpgsql AS $fn$
          DECLARE v_rows bigint;
          BEGIN
            UPDATE public.batch_src SET done = true WHERE id IN (SELECT id FROM public.batch_src WHERE NOT done LIMIT p_limit);
            GET DIAGNOSTICS v_rows = ROW_COUNT;
            RETURN v_rows;
          END $fn$;
          CREATE TABLE public.passes (n int);
          """, SchemaStepKind.Script),
        new("001_locks.sql", "LOCK TABLE public.batch_src IN ACCESS EXCLUSIVE MODE;", SchemaStepKind.Migration),
        new("002_batched.sql", $"""
          {MigrationBatchRegions.BEGIN} size=2
          WITH d AS (SELECT public.drain({MigrationBatchRegions.SIZE_TOKEN}) AS n) INSERT INTO public.passes SELECT n FROM d RETURNING n;
          {MigrationBatchRegions.END}
          {MigrationBatchRegions.BEGIN}
          SELECT NULL::bigint;
          {MigrationBatchRegions.END}
          """, SchemaStepKind.Migration),
      ];

      await DapperSchemaTemplate.ApplyStepsAsync(connectionString, steps, cancellationToken);

      await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM public.batch_src WHERE NOT done", null, cancellationToken,
        database: database.Name)).IsEqualTo(0L);
      await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM public.passes", null, cancellationToken,
        database: database.Name)).IsEqualTo(5L).Because("seven rows two at a time take four passes, and a fifth reports none left");
    } finally {
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// A region that never reports zero stops by name instead of spinning, and the file's transaction is rolled back.
  /// </summary>
  [Test]
  [Timeout(120_000)]
  public async Task ABatchedRegionThatNeverFinishes_FailsByNameAndRollsBackItsFileAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("dptmpltapply", cancellationToken: cancellationToken);
    try {
      var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ConnectionString;
      SchemaStep[] steps = [
        new("003_runaway.sql", $"""
          CREATE TABLE public.left_behind (id int);
          {MigrationBatchRegions.BEGIN}
          SELECT 1::bigint WHERE {MigrationBatchRegions.SIZE_TOKEN} > 0;
          {MigrationBatchRegions.END}
          """, SchemaStepKind.Migration),
      ];

      var failure = await Assert.That(async () => await DapperSchemaTemplate.ApplyStepsAsync(connectionString, steps, cancellationToken,
          maxBatchPasses: 3))
        .Throws<InvalidOperationException>();

      await Assert.That(failure!.Message).Contains("003_runaway.sql");
      await Assert.That(await _scalarAsync<string>("SELECT to_regclass('public.left_behind')::text", null, cancellationToken,
        database: database.Name)).IsNull().Because("the failed file's transaction is rolled back");
    } finally {
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  [Test]
  public async Task AStamp_IsReadAsUtc_AndWhatItDidNotWriteIsRejectedAsync() {
    var when = new DateTimeOffset(2026, 11, 8, 12, 34, 56, TimeSpan.Zero);

    await Assert.That(DapperSchemaTemplate.TryReadStamp("20261108123456", out var read)).IsTrue();
    await Assert.That(read).IsEqualTo(when);
    await Assert.That(DapperSchemaTemplate.TryReadStamp(null, out _)).IsFalse();
    await Assert.That(DapperSchemaTemplate.TryReadStamp("last used yesterday", out _)).IsFalse();
  }

  [Test]
  public async Task ATemplateName_ThatIsNotAPlainIdentifier_IsRefusedAsync() {
    await Assert.That(async () => await DapperSchemaTemplate.EnsureTemplateAsync(
        "dptmplt; DROP DATABASE postgres", "fp", _tinyMigrateAsync, CancellationToken.None))
      .Throws<ArgumentException>()
      .Because("the name is spliced into DDL, which takes no parameters");
  }

  [Test]
  [Timeout(240_000)]
  public async Task TheRunsTemplate_IsTheOneEveryBaseClassTestCopiesAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);

    var name = await DapperSchemaTemplate.EnsureAsync(cancellationToken);

    await Assert.That(name).IsEqualTo(DapperSchemaTemplate.TemplateName);
    await Assert.That(await _scalarAsync<bool>("SELECT datistemplate FROM pg_database WHERE datname = @name", name, cancellationToken))
      .IsTrue();
  }

  /// <summary>A failure does not latch the gate; a success does.</summary>
  [Test]
  public async Task TheProcessGate_RetriesAfterAFailureAndRemembersASuccessAsync() {
    var calls = 0;
    var gate = new TemplateGate(_ => {
      calls++;
      return calls == 1
        ? Task.FromException<string>(new InvalidOperationException("first build failed"))
        : Task.FromResult("dptmpl_ready");
    });

    await Assert.That(async () => await gate.GetAsync(CancellationToken.None)).Throws<InvalidOperationException>();
    await Assert.That(await gate.GetAsync(CancellationToken.None)).IsEqualTo("dptmpl_ready");
    await Assert.That(await gate.GetAsync(CancellationToken.None)).IsEqualTo("dptmpl_ready");
    await Assert.That(calls).IsEqualTo(2);
  }

  [Test]
  public async Task TheProcessGate_BuildsOnceForCallersArrivingTogetherAsync() {
    var calls = 0;
    var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gate = new TemplateGate(_ => {
      Interlocked.Increment(ref calls);
      return release.Task;
    });

    var first = gate.GetAsync(CancellationToken.None);
    var second = gate.GetAsync(CancellationToken.None);
    release.SetResult("dptmpl_ready");

    await Assert.That(await Task.WhenAll(first, second)).IsEquivalentTo(["dptmpl_ready", "dptmpl_ready"]);
    await Assert.That(calls).IsEqualTo(1);
  }
}
