// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Schema;
using Whizbang.Data.Schema;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>How a <see cref="SchemaStep"/> is applied.</summary>
internal enum SchemaStepKind {
  /// <summary>Sent whole, as one command.</summary>
  Script,

  /// <summary>Applied as the runner applies a migration file: in a transaction of its own, segmented.</summary>
  Migration,
}

/// <summary>One thing the template's build applies, in order.</summary>
/// <param name="Name">The step's name: a migration's file name, or what a script is.</param>
/// <param name="Sql">The text applied, after every substitution.</param>
/// <param name="Kind">How it is applied.</param>
internal sealed record SchemaStep(string Name, string Sql, SchemaStepKind Kind);

/// <summary>What <see cref="DapperSchemaTemplate.EnsureTemplateAsync"/> found under the template's name.</summary>
internal enum TemplateOutcome {
  /// <summary>Nothing was there; the template was built.</summary>
  Built,

  /// <summary>A template was there and is used as it is.</summary>
  Reused,

  /// <summary>A database that was not a finished template was there; it was replaced.</summary>
  Rebuilt,
}

/// <summary>
/// The migrated schema every <see cref="PostgresTestBase"/> test starts from, built once as a PostgreSQL template
/// database and copied per test with <c>CREATE DATABASE ... TEMPLATE</c> (#2725), as <c>EFCoreSchemaTemplate</c> does for
/// the EF Core project (#2167).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a template.</b> Every base-class test used to create an empty database and apply the infrastructure schema and
/// every migration file to it, one transaction per file: about two seconds per test, and growing with every migration.
/// A copy of an already migrated database is a file-level clone with the template's rows, indexes and statistics, so
/// each test still owns a database it may change, without repeating the work.
/// </para>
/// <para>
/// <b>What is applied, and how.</b> Exactly what the harness applied before, in the same way: the schema builder's
/// infrastructure schema, the retired-table bootstrap both drivers run before the migrations (#2345), then every file
/// under <c>src/Whizbang.Data.Postgres/Migrations</c> in ordinal order, after the substitutions the runtime provider
/// makes, each in a transaction of its own and segmented by <see cref="MigrationBatchRegions"/>. A harness that applies
/// migrations differently from the runner can reject what production accepts (a migration taking an explicit
/// <c>LOCK TABLE</c> fails outside a transaction block with 25P01) and accept what production rejects.
/// </para>
/// <para>
/// <b>When it is rebuilt.</b> The name carries a hash, <see cref="Fingerprint"/>, of every step's name, kind and text,
/// so the name changes whenever what a build would apply changes, and worktrees with different migrations sharing one
/// container keep separate templates. Unlike the EF Core template, nothing is applied that the hash does not see, so a
/// finished template under the name is current: there is no probe. A database under the name that is not a template
/// (a build that stopped between its rename and being marked) is dropped and built again.
/// </para>
/// <para>
/// <b>Concurrency.</b> Tests in one process share one build through <see cref="TemplateGate"/>. Processes sharing the
/// container serialize on a session advisory lock keyed by the template's name, on a connection without pooling, so
/// closing it releases the lock however the build ended. The schema is applied in a scratch database and renamed to the
/// template's name only when complete, so the name never holds a half-built template. The finished template refuses
/// connections (<c>ALLOW_CONNECTIONS false</c>), because one open connection makes every copy fail with 55006, and copies
/// go through <see cref="PerTestDatabaseFactory"/>, which retries that contention.
/// </para>
/// <para>
/// <b>Leftovers.</b> A failed build drops its scratch database. Every use stamps the template's database comment with
/// the database clock, and the run's other templates unused for a day are dropped.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Containers/DapperSchemaTemplateTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/TestIsolation/SchemaTemplateGuardTests.cs</tests>
internal static partial class DapperSchemaTemplate {
  /// <summary>The run's templates are named under this prefix.</summary>
  internal const string TEMPLATE_PREFIX = "dptmpl";

  /// <summary>How much of the fingerprint the name carries: 128 bits, inside the 63-byte identifier limit.</summary>
  internal const int NAME_HASH_LENGTH = 32;

  /// <summary>The name of the step that applies the schema builder's infrastructure schema.</summary>
  internal const string INFRASTRUCTURE_STEP = "infrastructure-schema";

  /// <summary>The name of the step that creates the retired receptor table the early migrations still index.</summary>
  internal const string RETIRED_TABLE_STEP = "retired-receptor-table";

  /// <summary>Bumped when how a template is built changes in a way its steps do not show.</summary>
  private const string FORMAT_VERSION = "1";

  /// <summary>The scratch database a template is built in before it takes its name.</summary>
  private const string BUILD_PREFIX = "dptmplbuild";

  /// <summary>Precedes the fingerprint in the comment on a template's <c>public</c> schema, which every copy carries.</summary>
  private const string MARKER_PREFIX = "whizbang-dapper-template:";

  /// <summary>How the last use is written into the template's database comment.</summary>
  private const string STAMP_FORMAT = "yyyyMMddHHmmss";

  /// <summary>How many times a batched region may report rows before the migration fails by name.</summary>
  private const int MAX_BATCH_PASSES = 10_000;

  /// <summary>How long another template of the run prefix may go unused before the sweep drops it.</summary>
  internal static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

  /// <summary>
  /// The columns a migration seeds with a value of the database's own that leaves the database, renewed in every
  /// copy by <see cref="ReidentifyStatements"/>.
  /// </summary>
  /// <remarks>
  /// Found by machine, not by reading the migrations: two databases migrated from scratch are compared column by column,
  /// date and time columns left out, and what differs has to be exactly this list and <see cref="LocalRowKeys"/>.
  /// <c>wh_service_config.service_id</c> rides on outgoing envelopes as the source service; <c>wh_settings</c> holds one
  /// random row, <c>archive_database_id</c>, the database's archive identity (#2367).
  /// </remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Containers/DapperSchemaTemplateTests.cs:TwoMigrationsFromScratch_DifferOnlyInWhatACopyRenewsAsync</tests>
  internal static readonly (string Table, string Column)[] RenewedPerCopy = [
    ("wh_service_config", "service_id"),
    ("wh_settings", "setting_value"),
  ];

  /// <summary>
  /// Random primary keys a migration gives its seed rows, which mean nothing outside the database and so are left as
  /// the template has them.
  /// </summary>
  internal static readonly (string Table, string Column)[] LocalRowKeys = [];

  /// <summary>What a copy runs to give the columns in <see cref="RenewedPerCopy"/> values of its own.</summary>
  internal static readonly string[] ReidentifyStatements = [
    "UPDATE public.wh_service_config SET service_id = gen_random_uuid(), created_at = now()",
    "UPDATE public.wh_settings SET setting_value = gen_random_uuid()::text WHERE setting_key = 'archive_database_id'",
  ];

  private static readonly Lazy<IReadOnlyList<SchemaStep>> _steps = new(ReadSteps);

  private static readonly Lazy<string> _fingerprint = new(() => ComputeFingerprint(Steps));

  private static readonly TemplateGate _gate = new(_ensureRunTemplateAsync);

  [GeneratedRegex("^[a-z0-9_]{1,63}$")]
  private static partial Regex _plainIdentifier();

  /// <summary>What the template's build applies, in order; read once per process.</summary>
  internal static IReadOnlyList<SchemaStep> Steps => _steps.Value;

  /// <summary>The hash of <see cref="Steps"/>.</summary>
  internal static string Fingerprint => _fingerprint.Value;

  /// <summary>The name of the template this run's tests copy.</summary>
  internal static string TemplateName => $"{TEMPLATE_PREFIX}_{Fingerprint[..NAME_HASH_LENGTH]}";

  /// <summary>The framework's migrations, found from the test assembly's location.</summary>
  /// <returns>The directory's full path.</returns>
  internal static string MigrationsDirectory() =>
    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Whizbang.Data.Postgres", "Migrations"));

  /// <summary>
  /// Reads what the build applies: the infrastructure schema, the retired-table bootstrap, then every migration file in
  /// ordinal order after the runtime provider's substitutions.
  /// </summary>
  /// <returns>The steps, in the order they are applied.</returns>
  internal static IReadOnlyList<SchemaStep> ReadSteps() {
    var steps = new List<SchemaStep> {
      new(INFRASTRUCTURE_STEP,
        PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(new SchemaConfiguration(InfrastructurePrefix: "wh_", PerspectivePrefix: "wh_per_")),
        SchemaStepKind.Script),
    };

    var directory = MigrationsDirectory();
    // In run order: by the number each file name starts with, then by name, as the runner orders them.
    var files = Directory.GetFiles(directory, "*.sql")
      .Select(Path.GetFileName)
      .Cast<string>()
      .Order(MigrationFileOrder.Instance)
      .ToArray();

    // The schema no longer declares wh_receptor_processing, yet migration 031 indexes it, so it exists until its drop
    // migration runs, as on a database the runner migrates from empty (#2345). There is no ledger, so no hash can match.
    if (RetiredReceptorTable.FindDropMigration(files) is { } retiredTableDrop) {
      steps.Add(new SchemaStep(RETIRED_TABLE_STEP,
        RetiredReceptorTable.BootstrapSql("public", retiredTableDrop, dropMigrationHash: ""), SchemaStepKind.Script));
    }

    foreach (var file in files) {
      // The substitution the runtime provider makes: "public" for __SCHEMA__ and the migration constants for their tokens.
      var sql = MigrationConstants.Apply(File.ReadAllText(Path.Combine(directory, file)).Replace("__SCHEMA__", "public", StringComparison.Ordinal));
      steps.Add(new SchemaStep(file, sql, SchemaStepKind.Migration));
    }
    return steps;
  }

  /// <summary>Hashes every step's name, kind and text, in order.</summary>
  /// <param name="steps">What a build applies.</param>
  /// <returns>A lower-case hex SHA-256.</returns>
  internal static string ComputeFingerprint(IEnumerable<SchemaStep> steps) {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    void add(string part) {
      hash.AppendData(Encoding.UTF8.GetBytes(part));
      hash.AppendData([0]);
    }

    add(FORMAT_VERSION);
    foreach (var step in steps) {
      add(step.Name);
      add(step.Kind.ToString());
      add(step.Sql);
    }
    return Convert.ToHexStringLower(hash.GetHashAndReset());
  }

  /// <summary>The comment a template built for <paramref name="fingerprint"/> leaves on its <c>public</c> schema.</summary>
  /// <param name="fingerprint">The fingerprint the template was built for.</param>
  /// <returns>The marker text.</returns>
  internal static string MarkerFor(string fingerprint) => MARKER_PREFIX + fingerprint;

  /// <summary>Reads a stamp <see cref="_stampAsync"/> wrote: the database clock's UTC time as yyyyMMddHHmmss.</summary>
  /// <param name="comment">A template's database comment.</param>
  /// <param name="stamp">The moment, when the comment is a stamp.</param>
  /// <returns><see langword="true"/> when the comment is a stamp.</returns>
  internal static bool TryReadStamp(string? comment, out DateTimeOffset stamp) {
    var read = DateTime.TryParseExact(comment, STAMP_FORMAT, CultureInfo.InvariantCulture,
      DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when);
    stamp = read ? new DateTimeOffset(when, TimeSpan.Zero) : default;
    return read;
  }

  /// <summary>Ensures this run's template exists, once per process.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The template's name.</returns>
  internal static Task<string> EnsureAsync(CancellationToken cancellationToken) => _gate.GetAsync(cancellationToken);

  /// <summary>Creates a database for one test as a copy of this run's template.</summary>
  /// <param name="namePrefix">A short prefix naming the fixture.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The database and its connection string.</returns>
  internal static async Task<PerTestDatabase> CreateDatabaseAsync(string namePrefix, CancellationToken cancellationToken = default) {
    var template = await EnsureAsync(cancellationToken);
    return await CreateCopyAsync(template, namePrefix, cancellationToken);
  }

  /// <summary>Creates a database for one test as a copy of <paramref name="template"/> on the shared container.</summary>
  /// <param name="template">The template's name, from <see cref="EnsureTemplateAsync"/>.</param>
  /// <param name="namePrefix">A short prefix naming the fixture.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The database and its connection string.</returns>
  internal static async Task<PerTestDatabase> CreateCopyAsync(string template, string namePrefix, CancellationToken cancellationToken) {
    PerTestDatabase database;
    // The template's lock, shared: copies run side by side, while a rebuild, which holds it exclusively from its check
    // to its rename, waits for the copies under way and holds back new ones until the name is a template again.
    await using (var lease = new NpgsqlConnection(_unpooledSetup(SharedPostgresContainer.ConnectionString))) {
      await lease.OpenAsync(cancellationToken);
      await _executeAsync(lease, "SELECT pg_advisory_lock_shared(@key)", cancellationToken, ("key", LockKey(template)));
      database = await PerTestDatabaseFactory.CreateFromTemplateAsync(namePrefix, template, cancellationToken);
    }
    // The copy is a database of its own, so it gets its own values where a migration seeded one per database.
    await using var connection = new NpgsqlConnection(_unpooledSetup(database.ConnectionString));
    await connection.OpenAsync(cancellationToken);
    foreach (var statement in ReidentifyStatements) {
      await _executeAsync(connection, statement, cancellationToken);
    }
    return database;
  }

  private static async Task<string> _ensureRunTemplateAsync(CancellationToken cancellationToken) {
    var name = TemplateName;
    await EnsureTemplateAsync(name, Fingerprint, (connectionString, ct) => ApplyStepsAsync(connectionString, Steps, ct),
      cancellationToken);
    await SweepStaleTemplatesAsync(TEMPLATE_PREFIX, name, StaleAfter, cancellationToken);
    return name;
  }

  /// <summary>Applies <paramref name="steps"/> to the database <paramref name="connectionString"/> reaches, in order.</summary>
  /// <param name="connectionString">The database to build.</param>
  /// <param name="steps">What to apply.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <param name="maxBatchPasses">How many times a batched region may report rows before its file fails by name.</param>
  /// <returns>A task that completes when every step is applied.</returns>
  internal static async Task ApplyStepsAsync(string connectionString, IReadOnlyList<SchemaStep> steps,
      CancellationToken cancellationToken, int maxBatchPasses = MAX_BATCH_PASSES) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    foreach (var step in steps) {
      if (step.Kind == SchemaStepKind.Script) {
        await _executeAsync(connection, step.Sql, cancellationToken);
      } else {
        await _applyMigrationAsync(connection, step, maxBatchPasses, cancellationToken);
      }
    }
  }

  /// <summary>Applies one migration file as the runner does: one transaction, segmented by its batched regions.</summary>
  private static async Task _applyMigrationAsync(NpgsqlConnection connection, SchemaStep step, int maxBatchPasses,
      CancellationToken cancellationToken) {
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    await using var command = new NpgsqlCommand { Connection = connection, Transaction = transaction };
    try {
      // A migration that marks a batched region is sent as several commands, the marked one repeatedly until it
      // reports no rows left; sent whole, the unsubstituted size token would reach the server.
      foreach (var segment in MigrationBatchRegions.Segment(step.Sql)) {
        command.CommandText = segment.Sql;
        if (segment.Kind == MigrationSegmentKind.Plain) {
          await command.ExecuteNonQueryAsync(cancellationToken);
          continue;
        }

        var passes = 0;
        while (true) {
          var reported = await command.ExecuteScalarAsync(cancellationToken);
          if ((reported is null or DBNull ? 0L : Convert.ToInt64(reported, CultureInfo.InvariantCulture)) <= 0) {
            break;
          }
          if (++passes >= maxBatchPasses) {
            throw new InvalidOperationException(
              $"{step.Name}: a batched region reported rows {passes} times without finishing. "
              + "Its statement has to exclude the rows it already handled.");
          }
        }
      }

      await transaction.CommitAsync(cancellationToken);
    } catch (Exception ex) {
      await transaction.RollbackAsync(CancellationToken.None);
      Console.WriteLine($"MIGRATION ERROR in {step.Name}: {ex}");
      throw;
    }
  }

  /// <summary>
  /// Ensures a template named <paramref name="templateName"/> exists, building or rebuilding it under the
  /// cross-process lock.
  /// </summary>
  /// <param name="templateName">The template's name: a plain lower-case identifier.</param>
  /// <param name="fingerprint">What the template is built for, left on it as its marker.</param>
  /// <param name="migrate">Builds the scratch database the template is made from, given its connection string.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was found under the name.</returns>
  internal static async Task<TemplateOutcome> EnsureTemplateAsync(
      string templateName,
      string fingerprint,
      Func<string, CancellationToken, Task> migrate,
      CancellationToken cancellationToken) {
    if (!_plainIdentifier().IsMatch(templateName)) {
      // The name goes into DDL, which takes no parameters.
      throw new ArgumentException($"'{templateName}' is not a plain lower-case identifier.", nameof(templateName));
    }

    // No pooling: the session advisory lock goes with the connection when it closes, however this method ends.
    await using var admin = new NpgsqlConnection(_unpooledSetup(SharedPostgresContainer.ConnectionString));
    await admin.OpenAsync(cancellationToken);
    await _executeAsync(admin, "SELECT pg_advisory_lock(@key)", cancellationToken, ("key", LockKey(templateName)));

    var isTemplate = await _isTemplateAsync(admin, templateName, cancellationToken);
    if (isTemplate == true) {
      await _stampAsync(admin, templateName, cancellationToken);
      return TemplateOutcome.Reused;
    }

    var outcome = TemplateOutcome.Built;
    if (isTemplate is not null) {
      await _dropAsync(admin, templateName, cancellationToken);
      outcome = TemplateOutcome.Rebuilt;
    }
    await _buildAsync(admin, templateName, fingerprint, migrate, cancellationToken);
    return outcome;
  }

  /// <summary>
  /// Drops the templates under <paramref name="prefix"/>, other than <paramref name="keep"/>, last used longer ago
  /// than <paramref name="staleAfter"/>.
  /// </summary>
  /// <param name="prefix">The prefix the templates are named under.</param>
  /// <param name="keep">The caller's own template, never dropped.</param>
  /// <param name="staleAfter">How long unused before a template is dropped, by the database's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many were dropped.</returns>
  /// <remarks>
  /// A template whose comment is not a stamp was not stamped by this code and is left alone. Every user stamps its
  /// template before using it, so a template another process or worktree is using is never a day old.
  /// </remarks>
  internal static async Task<int> SweepStaleTemplatesAsync(
      string prefix, string keep, TimeSpan staleAfter, CancellationToken cancellationToken) {
    await using var admin = new NpgsqlConnection(_unpooledSetup(SharedPostgresContainer.ConnectionString));
    await admin.OpenAsync(cancellationToken);

    var stale = new List<string>();
    await using (var query = new NpgsqlCommand("""
        SELECT datname, shobj_description(oid, 'pg_database'), now()
        FROM pg_database
        WHERE datistemplate AND starts_with(datname, @templatePrefix) AND datname <> @kept
        """, admin)) {
      _ = query.Parameters.AddWithValue("templatePrefix", prefix + "_");
      _ = query.Parameters.AddWithValue("kept", keep);
      await using var reader = await query.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        var comment = reader.IsDBNull(1) ? null : reader.GetString(1);
        // The database's clock, which wrote the stamp, so the age never depends on the host's.
        var now = reader.GetFieldValue<DateTimeOffset>(2);
        if (TryReadStamp(comment, out var lastUsed) && lastUsed < now - staleAfter) {
          stale.Add(reader.GetString(0));
        }
      }
    }

    foreach (var name in stale) {
      await _dropAsync(admin, name, cancellationToken);
    }
    return stale.Count;
  }

  /// <summary>The setup policy's string (long guards on statements and opens) without pooling.</summary>
  /// <remarks>A pooled session left in the build or the template would block the rename and every copy (55006).</remarks>
  private static string _unpooledSetup(string connectionString) =>
    new NpgsqlConnectionStringBuilder(PerTestDatabaseFactory.ForSetup(connectionString)) {
      Pooling = false,
      IncludeErrorDetail = true,
    }.ConnectionString;

  /// <summary>A process-stable key per template name, so a build blocks only the callers of the same template.</summary>
  internal static long LockKey(string templateName) =>
    BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes("whizbang-dapper-template/" + templateName)));

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken,
      params (string Name, object Value)[] parameters) {
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      _ = command.Parameters.AddWithValue(name, value);
    }
    await command.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task<bool?> _isTemplateAsync(NpgsqlConnection admin, string databaseName, CancellationToken cancellationToken) {
    await using var query = new NpgsqlCommand("SELECT datistemplate FROM pg_database WHERE datname = @name", admin);
    _ = query.Parameters.AddWithValue("name", databaseName);
    return await query.ExecuteScalarAsync(cancellationToken) as bool?;
  }

  /// <summary>Stamps the template's last use with the database's clock, which the sweep measures its age against.</summary>
  private static Task _stampAsync(NpgsqlConnection admin, string name, CancellationToken cancellationToken) =>
    _executeAsync(admin,
      "DO $$ BEGIN EXECUTE format('COMMENT ON DATABASE %I IS %L', '" + name + "', "
      + "to_char(now() AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISS')); END $$", cancellationToken);

  /// <summary>Drops a template, or whatever holds its name, retrying the contention a copy in progress causes.</summary>
  private static Task _dropAsync(NpgsqlConnection admin, string name, CancellationToken cancellationToken) =>
    PerTestDatabaseFactory.RunWithRetryAsync(
      async () => {
        // A template cannot be dropped; IF EXISTS on both, since another process's sweep may get there first.
        await _executeAsync(admin,
          $"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_database WHERE datname = '{name}') THEN "
          + $"ALTER DATABASE {name} WITH IS_TEMPLATE false; END IF; END $$", cancellationToken);
        await _executeAsync(admin, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)", cancellationToken);
      },
      static _ => false,
      TimeProvider.System, // review-checks:allow backoff between retries of server contention (55006); no assertion waits on it
      cancellationToken);

  private static async Task _buildAsync(
      NpgsqlConnection admin,
      string name,
      string fingerprint,
      Func<string, CancellationToken, Task> migrate,
      CancellationToken cancellationToken) {
    var build = await PerTestDatabaseFactory.CreateAsync(BUILD_PREFIX, cancellationToken: cancellationToken);
    var holder = build.Name;
    try {
      var connectionString = _unpooledSetup(build.ConnectionString);
      await migrate(connectionString, cancellationToken);
      await using (var connection = new NpgsqlConnection(connectionString)) {
        await connection.OpenAsync(cancellationToken);
        await _executeAsync(connection,
          $"COMMENT ON SCHEMA public IS '{MarkerFor(fingerprint).Replace("'", "''", StringComparison.Ordinal)}'",
          cancellationToken);
      }

      // A backend ends a moment after its client closes, and a rename refuses a database anyone is in (55006).
      await PerTestDatabaseFactory.RunWithRetryAsync(
        async () => {
          await _executeAsync(admin,
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @build AND pid <> pg_backend_pid()",
            cancellationToken, ("build", build.Name));
          await _executeAsync(admin, $"ALTER DATABASE {build.Name} RENAME TO {name}", cancellationToken);
        },
        static _ => false,
        TimeProvider.System, // review-checks:allow backoff between retries of server contention (55006); no assertion waits on it
        cancellationToken);
      holder = name;

      // Stamped before it is marked a template, so the sweep never sees a template without a stamp.
      await _stampAsync(admin, name, cancellationToken);
      await _executeAsync(admin, $"ALTER DATABASE {name} WITH IS_TEMPLATE true ALLOW_CONNECTIONS false", cancellationToken);
    } catch {
      // Whatever holds the work drops with the failure, so the next caller builds afresh; the failure is rethrown.
      await PerTestDatabaseFactory.DropAsync(holder, cancellationToken: CancellationToken.None);
      throw;
    }
  }
}

/// <summary>
/// One template build per process, shared by every test that arrives while it runs; a failure is not remembered.
/// </summary>
/// <param name="ensure">Builds or finds the template and returns its name.</param>
/// <remarks>
/// A gate that latched a failed attempt would hand every later test the same exception, or a name for a template
/// that was never built; so only a success is kept, and the next caller after a failure tries again.
/// </remarks>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Containers/DapperSchemaTemplateTests.cs</tests>
internal sealed class TemplateGate(Func<CancellationToken, Task<string>> ensure) {
  private readonly Lock _gate = new();
  private Task<string>? _attempt;

  /// <summary>The template's name, built on the first call that succeeds.</summary>
  /// <param name="cancellationToken">Bounds this caller's wait, and the attempt when this caller starts it.</param>
  /// <returns>The template's name.</returns>
  public Task<string> GetAsync(CancellationToken cancellationToken) {
    Task<string> attempt;
    lock (_gate) {
      if (_attempt is not { IsFaulted: false, IsCanceled: false }) {
        _attempt = ensure(cancellationToken);
      }
      attempt = _attempt;
    }
    return attempt.WaitAsync(cancellationToken);
  }
}
