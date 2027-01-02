// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Data;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Schema;
using Whizbang.Data.Schema;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// <docs>operations/infrastructure/migrations</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:Constructor_WithConnectionStringOnly_InitializesSuccessfullyAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:Constructor_WithPerspectiveSql_InitializesSuccessfullyAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_NoPerspectiveSql_ExecutesInfrastructureOnlyAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_WithPerspectiveSql_ExecutesBothSchemasAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_PerspectiveSqlNull_SkipsPerspectiveSqlAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_PerspectiveSqlEmpty_SkipsPerspectiveSqlAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchema_NoPerspectiveSql_ExecutesInfrastructureOnlyAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchema_WithPerspectiveSql_ExecutesBothSchemasAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:Constructor_WithPerspectiveEntries_InitializesSuccessfullyAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_WithPerspectiveEntries_CreatesTablesAndRecordsHashAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_WithUnchangedPerspective_SkipsExecutionAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_WithChangedPerspective_UpdatesHashAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_WithMultiplePerspectives_TracksIndependentlyAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_WithOneChangedPerspective_OnlyUpdatesChangedAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:InitializeSchemaAsync_WithEmptyEntries_ExecutesInfrastructureOnlyAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTests.cs:Constructor_WithNullPerspectiveEntries_ThrowsAsync</tests>
/// Handles automatic initialization of the Whizbang PostgreSQL schema.
/// Uses hash-based change detection to skip unchanged migrations and perspectives.
/// </summary>
public sealed class PostgresSchemaInitializer {
  private const string SKIPPED_HASH_UNCHANGED_STATUS = "Skipped (hash unchanged)";
  private const string FIRST_APPLY_STATUS = "First apply";

  private readonly string _connectionString;
  private readonly string? _perspectiveSchemaSql;
  private readonly KeyValuePair<string, string>[]? _perspectiveEntries;
  /// <summary>
  /// How many times one batched region may be sent before it is treated as not converging.
  /// </summary>
  /// <remarks>
  /// At any sensible batch size this is far past a real backfill, so reaching it means the region's
  /// statement is not excluding what it already handled rather than that the table is large. Settable
  /// so a test can prove the guard fires without sending ten thousand statements; nothing outside a
  /// test changes it.
  /// </remarks>
  internal static int MaxBatchPasses { get; set; } = 10_000;

  // The migrations, rendered for public until initialization learns the target schema; a provider the caller passed
  // is kept as given.
  private IMigrationProvider _migrationProvider;
  private readonly bool _rendersForTargetSchema;
  private readonly string? _applicationVersion;
  private readonly IApplicationSchemaObjects? _applicationObjects;

  public PostgresSchemaInitializer(string connectionString, string? perspectiveSchemaSql = null)
    : this(connectionString, perspectiveSchemaSql, new PostgresMigrationProvider()) {
    _rendersForTargetSchema = true;
  }

  public PostgresSchemaInitializer(string connectionString, string? perspectiveSchemaSql, IMigrationProvider migrationProvider) {
    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    _connectionString = connectionString;
    _perspectiveSchemaSql = perspectiveSchemaSql;
    ArgumentNullException.ThrowIfNull(migrationProvider);
    _migrationProvider = migrationProvider;
  }

  /// <summary>
  /// Creates an initializer with per-perspective hash tracking.
  /// Each perspective entry is individually tracked via content hash so unchanged perspectives are skipped.
  /// </summary>
  /// <param name="connectionString">PostgreSQL connection string.</param>
  /// <param name="perspectiveEntries">Per-perspective SQL entries from PerspectiveSchemas.Entries.</param>
  /// <param name="migrationProvider">Migration provider for infrastructure SQL scripts.</param>
  /// <param name="applicationVersion">Optional application version string (e.g., assembly name + version).</param>
  public PostgresSchemaInitializer(
      string connectionString,
      KeyValuePair<string, string>[] perspectiveEntries,
      IMigrationProvider? migrationProvider = null,
      string? applicationVersion = null,
      IApplicationSchemaObjects? applicationObjects = null)
    : this(connectionString, perspectiveSchemaSql: null, migrationProvider ?? new PostgresMigrationProvider()) {
    ArgumentNullException.ThrowIfNull(perspectiveEntries);
    _rendersForTargetSchema = migrationProvider is null;
    _perspectiveEntries = perspectiveEntries;
    _applicationVersion = applicationVersion;
    _applicationObjects = applicationObjects;
  }

  /// <summary>
  /// What the perspectives declare (<c>PerspectiveSchemas.ManagedObjects</c>); when set, every initialization ends with
  /// the managed-object reconcile, which records the perspective tables' objects and retires the Whizbang-built ones
  /// no longer declared (#1252). Null leaves every object in place.
  /// </summary>
  public ManagedSchemaObjectSet? ManagedObjects { get; init; }

  /// <summary>
  /// The perspective registry payloads to reconcile into <c>wh_perspective_registry</c> after the perspective tables
  /// are built, as the EF Core driver does: the registry is what row retention enrolls from, and what the row-eviction
  /// cleanup reads a model's perspectives from (#1548). The driver passes what the host's assemblies registered
  /// (<see cref="Whizbang.Core.Perspectives.PerspectiveRegistryPayloads"/>); null or empty reconciles nothing.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveRegistryReconcileTests.cs</tests>
  public IReadOnlyList<Whizbang.Core.Perspectives.PerspectiveRegistryPayload>? PerspectiveRegistry { get; init; }

  /// <summary>The reconcile's settings; the defaults when not set. The driver reads them from <c>Whizbang:Schema:Reconcile</c>.</summary>
  public ManagedSchemaSettings ManagedObjectSettings { get; init; } = ManagedSchemaSettings.Read(null);

  /// <summary>Where the managed-object reconcile reports what it dropped and kept.</summary>
  public ILogger? Logger { get; init; }

  /// <summary>
  /// The host's compiled perspective runner registry (#3021), whose entries and runtime collective routing
  /// associations reconcile into <c>wh_message_associations</c> at startup.
  /// </summary>
  /// <docs>fundamentals/perspectives/registry</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveAssociationTests.cs</tests>
  public IPerspectiveRunnerRegistry? PerspectiveRunnerRegistry { get; init; }

  /// <summary>
  /// This instance. When set, initialization registers it in <c>wh_service_instances</c> before it releases the
  /// schema lock, so the instances that start after it see it as running, and the managed-object reconcile records
  /// what it declares under its id, so their fleet gate reads it as reported (#1253).
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSchemaStartupTests.cs:HostStart_RegistersThisInstanceAsync</tests>
  public IServiceInstanceProvider? Instance { get; init; }

  /// <summary>
  /// What this instance's registration records for the one liveness rule (#2126): its connection mode and its liveness
  /// window, so the rule judges the row by them from the moment it exists. The default records neither.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSchemaStartupTests.cs:HostStart_RegistersThisInstance_WithItsConnectionModeAndLivenessWindowAsync</tests>
  public InstanceRegistrationLiveness RegistrationLiveness { get; init; }

  /// <summary>
  /// The application version the migration ledger records beside the library version (#2027), as recorded on the
  /// instance rows; null falls back to the constructor's application version, else <c>unknown</c>.
  /// </summary>
  public string? LedgerApplicationVersion { get; init; }

  /// <summary>
  /// The perspective tables whose stored keys are brought to their declared spelling once the tables exist (#1874):
  /// what each table's model declares, read from the serializer's metadata. Null or empty checks nothing.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperDeclaredNameSpellingTests.cs</tests>
  public IReadOnlyList<Whizbang.Data.Postgres.Perspectives.DeclaredKeyTable>? DeclaredKeyTables { get; init; }

  /// <summary>Told when another session holds the schema lock, before this initialization waits for it.</summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSchemaStartupTests.cs:HostStart_WaitsForTheSchemaLock_WhileAnotherSessionHoldsItAsync</tests>
  public IReadOnlyList<ISchemaInitializationObserver> Observers { get; init; } = [];

  /// <summary>
  /// Whether this start leaves the application's schema as it is (#2553): its verdict stood it down, or its override
  /// serves it as it is. The pass then applies the W! migrations alone: no application object, perspective table,
  /// perspective registry, declared-key pass, managed-object reconcile or storage settings. Set by the driver's runner
  /// from the one verdict (<see cref="Whizbang.Core.Startup.StartupAssessment.HoldsApplication"/>).
  /// </summary>
  internal bool ApplicationHeld { get; set; }

  /// <summary>
  /// The migrator duty this instance holds while its pass runs (#2561), set by the runner once the shared election made
  /// this instance the migrator. The pass marks its connection's backend as the duty's, so the assignment stays live
  /// while one long migration statement runs past its lease; null marks nothing.
  /// </summary>
  internal IDutyGrant? MigratorGrant { get; set; }

  /// <summary>
  /// The host's services, set by the runner (#2596): the Converge stage's heavy work reads the fleet-wide cap, the stage
  /// reporter and the clock from them. Null (a direct call with no host) runs the work as before the cap existed.
  /// </summary>
  internal IServiceProvider? Services { get; set; }

  /// <summary>
  /// Optional command timeout override in seconds for schema initialization statements (#3199). When null, resolves
  /// from <see cref="SchemaCommandTimeout.Resolve"/> on the connection string (600 seconds by default).
  /// </summary>
  internal int? CommandTimeoutSeconds { get; init; }

  private int _schemaCommandTimeoutSeconds => CommandTimeoutSeconds ?? SchemaCommandTimeout.Resolve(_connectionString);

  /// <summary>
  /// What the shared migrator election needs from this driver (#2561): the schema this initialization installs into
  /// (created when the connection string names one that does not exist), and the bootstrap closure: the core tables,
  /// then the marked regions of the library's migrations rendered for that schema, in order.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The schema, and the closure.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperMigratorElectionTests.cs:TwoInstancesStarting_OneMigrates_TheOtherWaitsForIt_ThenServesAsync</tests>
  internal async Task<(string Schema, IReadOnlyList<(string Name, string Sql)> Scripts)> ElectionClosureAsync(
      CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    var schema = await _targetSchemaAsync(connection, cancellationToken);
    if (_rendersForTargetSchema) {
      _migrationProvider = new PostgresMigrationProvider(
        typeof(PostgresMigrationProvider).Assembly, await DapperCoordinatorSchema.AsIdentifierAsync(connection, schema, cancellationToken));
    }
    // Unqualified, as this driver's pass applies them: the bootstrap runs them under a search path set to the schema.
    List<(string Name, string Sql)> scripts = [
      ("core-infrastructure-tables", PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(
        new SchemaConfiguration(InfrastructurePrefix: "wh_", PerspectivePrefix: "wh_per_"))),
      .. MigrationBootstrapClosure.RegionsOf(_migrationProvider),
    ];
    return (schema, scripts);
  }

  /// <summary>
  /// The start of an instance whose migrator finished the schema while it waited (#2561): no schema lock and no pass,
  /// only what follows the schema work on every start (the managed-object reconcile and the storage settings). This
  /// instance registered when it voted.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes once the schema converged.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperMigratorElectionTests.cs:TwoInstancesStarting_OneMigrates_TheOtherWaitsForIt_ThenServesAsync</tests>
  internal async Task ConvergeMigratedAsync(CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await _convergeAsync(connection, await _targetSchemaAsync(connection, cancellationToken), cancellationToken);
  }

  /// <summary>
  /// Awaited just before the managed-object reconcile, on every start that converges: the runner that drives this
  /// initializer reports the Converge stage here, as the EF Core driver reports it before its reconcile (#2563). Null
  /// reports nothing, as a direct call with no host does.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartupParity/StartupParityTests.cs:EachDriver_EntersConverge_BeforeItsReconcileAsync</tests>
  internal Func<CancellationToken, Task>? Converging { get; set; }

  /// <summary>
  /// Awaited as this instance's pass begins, with how many steps it owes: the runner that drives this initializer enters
  /// the Migrate stage here, as the EF Core driver does as its pass begins (#2579). Null reports nothing, as a direct
  /// call with no host does.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartupParity/StartupParityTests.cs:AFreshStart_EntersMigrate_AndLogsEveryStep_OnEitherDriverAsync</tests>
  internal Func<int, CancellationToken, Task>? Applying { get; set; }

  /// <summary>
  /// Initializes the Whizbang schema by generating SQL from C# schema definitions.
  /// Optionally executes perspective schema SQL if provided.
  /// Uses hash-based change detection to skip unchanged migrations.
  /// This method is idempotent - it can be called multiple times safely.
  /// </summary>
  public async Task InitializeSchemaAsync(CancellationToken cancellationToken = default) {
    using var schemaTimeoutScope = SchemaCommandTimeout.ScopeTo(_schemaCommandTimeoutSeconds);
    // Generate schema SQL from C# schema definitions
    var schemaConfig = new SchemaConfiguration(
      InfrastructurePrefix: "wh_",
      PerspectivePrefix: "wh_per_"
    );
    var schemaSql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(schemaConfig);

    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    var schema = await _targetSchemaAsync(connection, cancellationToken);
    if (_rendersForTargetSchema) {
      _migrationProvider = new PostgresMigrationProvider(
        typeof(PostgresMigrationProvider).Assembly, await DapperCoordinatorSchema.AsIdentifierAsync(connection, schema, cancellationToken));
    }
    // #2561: the migrator marks this connection's backend as its duty's, committed before any migration transaction, so
    // the assignment stays live while one long statement runs here past its lease. Nothing for any other instance.
    await using var migratorBackend = await Whizbang.Data.Postgres.Notifications.PgRoleElector.MarkDutyBackendAsync(
      connection, MigratorGrant, cancellationToken);

    // Everything up to the managed-object reconcile runs under the schema initialization lock, the key the EF Core
    // driver's DDL transaction takes, so instances starting together migrate one after the other.
    bool passApplied;
    await using (await SchemaInitializationLock.AcquireAsync(_connectionString, schema, Observers, cancellationToken)) {
      passApplied = await _migrateAsync(connection, schemaSql, schema, cancellationToken);
    }

    await _convergeAsync(connection, schema, cancellationToken, passApplied);
  }

  /// <summary>
  /// The start on a schema the <c>Assess</c> verdict found current (#1992): no schema lock and no pass. This instance
  /// joins the registry, and what follows every start follows: the perspective registry is checked against this build
  /// and reconciled only when it differs (its payload is not part of any hash, #2561), then the managed-object reconcile
  /// and the storage settings.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes once the instance is registered and the schema converged.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartupParity/StartupParityTests.cs:ARestartOnACurrentSchema_TakesNoSchemaLock_AndSkipsElectAndMigrateAsync</tests>
  public async Task ConvergeCurrentAsync(CancellationToken cancellationToken = default) {
    using var schemaTimeoutScope = SchemaCommandTimeout.ScopeTo(_schemaCommandTimeoutSeconds);
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    var schema = await _targetSchemaAsync(connection, cancellationToken);
    if (Instance is { } instance) {
      await SchemaBootstrapPhase.RegisterInstanceAsync(
        () => new NpgsqlConnection(_connectionString), schema, instance, liveness: RegistrationLiveness,
        cancellationToken: cancellationToken);
    }
    await _convergeAsync(connection, schema, cancellationToken);
  }

  /// <summary>
  /// The start the incompatibility override allowed (#2022): this build serves a schema it did not create, so nothing is
  /// changed. No schema lock, no pass, no perspective registry reconcile and no converge: the instance joins the registry
  /// and its row records the override, with the reason the verdict would have stood it down.
  /// </summary>
  /// <param name="overriddenReason">The overridden verdict's reason.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes once the instance is registered and the override recorded.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartupParity/StartupParityTests.cs:TheIncompatibilityOverride_StartsWhatTheGateRefuses_LogsIt_RecordsIt_AndAppliesNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStartupAssessorTests.cs:ServingAsItIs_RegistersTheInstance_WithItsConnectionModeAndLivenessWindow_AndTheOverrideAsync</tests>
  public async Task ServeAsItIsAsync(string overriddenReason, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(overriddenReason);
    if (Instance is not { } instance) {
      return;   // no identity: there is no row to record the override on
    }
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    var schema = await _targetSchemaAsync(connection, cancellationToken);
    await SchemaBootstrapPhase.RegisterInstanceAsync(
      () => new NpgsqlConnection(_connectionString), schema, instance, liveness: RegistrationLiveness,
      cancellationToken: cancellationToken);
    await SchemaBootstrapPhase.RecordIncompatibilityOverrideAsync(
      () => new NpgsqlConnection(_connectionString), schema, instance.InstanceId, overriddenReason, cancellationToken);
  }

  /// <summary>
  /// Records on this instance's row that its application schema is served as it is by its own override (#2553), with
  /// the reason the verdict would otherwise have stood it down; the W! migrations ran before it. Nothing without an
  /// instance identity, which has no row.
  /// </summary>
  /// <param name="overriddenReason">The overridden verdict's reason.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes once the override is recorded.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartupParity/StartupParityTests.cs:TheApplicationsOwnOverride_ServesItAsItIs_WhileTheWMigrationsStillRun_AndRecordsItAsync</tests>
  internal async Task RecordIncompatibilityOverrideAsync(string overriddenReason, CancellationToken cancellationToken) {
    if (Instance is not { } instance) {
      return;
    }
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await SchemaBootstrapPhase.RecordIncompatibilityOverrideAsync(
      () => new NpgsqlConnection(_connectionString), await _targetSchemaAsync(connection, cancellationToken), instance.InstanceId,
      overriddenReason, cancellationToken);
  }

  /// <summary>
  /// Rolls the schema back to this binary's version (#2122): the rollback <c>Assess</c> decided on, run before the schema
  /// pass, under the schema lock, in one transaction, from the reverse scripts the newer version stored in the ledger
  /// (<see cref="SchemaRollback"/>). The runner calls it on the instance doing the schema work (#2561); it decides again
  /// under the lock, so an instance that could not be staged and waited for the lock finds nothing left to reverse.
  /// </summary>
  /// <param name="plan">The rollback Assess decided on.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many changes were reversed.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSchemaRollbackTests.cs:AnOwedRollback_RunsTheStoredReverseScripts_ThenThePassMigratesAsync</tests>
  public async Task<int> RollBackSchemaAsync(RollbackPlan plan, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(plan);
    using var schemaTimeoutScope = SchemaCommandTimeout.ScopeTo(_schemaCommandTimeoutSeconds);
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    var schema = await _targetSchemaAsync(connection, cancellationToken);
    // No instance id: this instance registers only in the pass that follows, so no row of its own can be online yet.
    return await SchemaRollback.ApplyAsync(
      new SchemaRollbackRequest(
        () => new NpgsqlConnection(_connectionString), schema, SchemaInitializationLockKey.Compute(schema),
        new Whizbang.Core.Versioning.VersionSighting(_migrationProvider.Version, _recordedApplicationVersion), plan,
        _schemaCommandTimeoutSeconds, DefinedContent(schema)),
      TimeProvider.System, Logger, cancellationToken);
  }

  /// <summary>
  /// Whether the schema needs nothing from this binary (#1992), read without a lock: every migration this binary
  /// carries recorded at its hash and at this binary's version (the infrastructure schema this driver builds is tied to
  /// the version, and recorded nowhere else), every perspective table and application object at its hash, every
  /// declared-key table settled, and every object the perspectives declare present. A schema that cannot be read this
  /// way (legacy perspective SQL with no entries to hash) is not current.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns><see langword="true"/> when nothing is owed.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStartupAssessorTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSchemaCurrencyTests.cs:WithNoPerspectivesAtAll_AnInitializedSchemaIsCurrentAsync</tests>
  public async Task<bool> IsCurrentAsync(CancellationToken cancellationToken = default) {
    using var schemaTimeoutScope = SchemaCommandTimeout.ScopeTo(_schemaCommandTimeoutSeconds);
    if (_perspectiveEntries is null && !string.IsNullOrWhiteSpace(_perspectiveSchemaSql)) {
      return false;
    }
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    var schema = DapperCoordinatorSchema.FromConnectionString(_connectionString)
      ?? await DapperCoordinatorSchema.CurrentAsync(connection, cancellationToken);
    var provider = _rendersForTargetSchema
      ? new PostgresMigrationProvider(typeof(PostgresMigrationProvider).Assembly, schema)
      : _migrationProvider;
    var recorded = await _readLedgerAsync(connection, _schemaCommandTimeoutSeconds, cancellationToken);

    var associations = DapperPerspectiveAssociations.BuildBatches(PerspectiveRunnerRegistry, Services, Instance)
      .Select(b => (b.LedgerKey, b.ContentHash, (string?)null));
    var owed = provider.GetMigrations()
      .Where(m => !m.Name.StartsWith("000", StringComparison.Ordinal))
      .Select(m => (m.Name, Hash: MigrationSqlNormalizer.ContentHash(m.Sql), Version: (string?)provider.Version))
      .Concat((_perspectiveEntries ?? []).Select(e => ($"perspective:{e.Key}", _sha256(e.Value), (string?)null)))
      .Concat(associations)
      .Concat(_applicationObjectHashes());
    foreach (var (name, hash, version) in owed) {
      if (!recorded.TryGetValue(name, out var row) || row.Hash != hash || (version is not null && row.Version != version)) {
        return false;
      }
    }

    if (DeclaredKeyTables is { } declaredKeyTables
        && !await StoredFormSettlement.IsSettledAsync(
          connection, schema, [], declaredKeyTables.Select(t => (t.JournalName, t.Table)), [], cancellationToken)) {
      return false;
    }
    return ManagedObjects is not { } declared
      || (await ManagedSchemaReconciler.TablesMissingDeclaredObjectsAsync(connection, schema, declared, cancellationToken)).Count == 0;
  }

  /// <summary>
  /// What this build's schema pass records (#2553): every migration it carries, every perspective table, every
  /// application object and every declared-key check, by the gate's name for it, with the content hash recorded. The rollback gate judges a
  /// recorded change this build defines identically as current, whoever applied it.
  /// </summary>
  /// <param name="schema">The schema the ledger lives in: the migrations are rendered for it, as the pass renders them.</param>
  /// <returns>The definitions.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStartupAssessorTests.cs:ARestoredDatabase_WhoseChangesThisBuildDefinesIdentically_ServesWhateverVersionAppliedThemAsync</tests>
  internal IReadOnlyDictionary<string, string> DefinedContent(string schema) {
    var provider = _rendersForTargetSchema
      ? new PostgresMigrationProvider(typeof(PostgresMigrationProvider).Assembly, schema)
      : _migrationProvider;
    var defined = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var migration in provider.GetMigrations()) {
      defined[migration.Name] = MigrationSqlNormalizer.ContentHash(migration.Sql);
    }
    foreach (var (name, hash, _) in (_perspectiveEntries ?? []).Select(e => ($"perspective:{e.Key}", _sha256(e.Value), (string?)null))
        .Concat(DapperPerspectiveAssociations.BuildBatches(PerspectiveRunnerRegistry, Services, Instance)
          .Select(b => (b.LedgerKey, b.ContentHash, (string?)null)))
        .Concat(_applicationObjectHashes())) {
      defined[name] = hash;
    }
    // The declared-key checks, this driver's conversions: a journal row is judged by its hash, or by its name (#2553).
    foreach (var table in DeclaredKeyTables ?? []) {
      defined["stored-form:" + table.JournalName] = table.ContentHash;
    }
    return defined;
  }

  /// <summary>The migration ledger, as this driver names it: unqualified, on the session's search path.</summary>
  private const string LEDGER = "wh_schema_migrations";

  /// <summary>The application version the ledger and the stored-form journal record (#2027, #2131); never null.</summary>
  private string _recordedApplicationVersion =>
    LedgerApplicationVersion ?? _applicationVersion ?? Whizbang.Data.Postgres.SchemaLedgerVersion.UNKNOWN;

  private IEnumerable<(string Name, string Hash, string? Version)> _applicationObjectHashes() =>
    (_applicationObjects?.BeforePerspectives ?? []).Select(o => ($"app:before:{o.Name}", _sha256(o.Sql), (string?)null))
      .Concat((_applicationObjects?.AfterPerspectives ?? []).Select(o => ($"app:after:{o.Name}", _sha256(o.Sql), (string?)null)));

  private static async Task<Dictionary<string, (string Hash, string Version)>> _readLedgerAsync(
      NpgsqlConnection connection, int commandTimeoutSeconds, CancellationToken cancellationToken) {
    await using var command = connection.CreateWhizbangCommand();
    command.CommandText = """
      SELECT m.file_name, m.content_hash, v.library_version
      FROM wh_schema_migrations m JOIN wh_schema_versions v ON v.id = m.version_id
      """;
    command.CommandTimeout = commandTimeoutSeconds;
    var rows = new Dictionary<string, (string Hash, string Version)>(StringComparer.Ordinal);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      rows[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
    }
    return rows;
  }

  /// <summary>
  /// What follows the schema work on every start: the managed-object reconcile and each perspective table's storage
  /// settings. Neither takes the schema lock to wait.
  /// </summary>
  private async Task _convergeAsync(
      NpgsqlConnection connection, string schema, CancellationToken cancellationToken, bool passApplied = false) {
    // #2563: the Converge stage is entered on every start that converges, as on the EF Core driver, held or not.
    if (Converging is { } converging) {
      await converging(cancellationToken).ConfigureAwait(false);
    }
    if (ApplicationHeld) {
      return;   // #2553: the registry, managed objects and storage settings are the application's, left as they are
    }
    // #2596: every unit of heavy work runs through the session: shared work once per schema per build, and all of it
    // under one of the fleet's heavy-start permits, given back when this method returns.
    await using var work = StartupWorkSessions.Begin(
      () => new NpgsqlConnection(_connectionString), schema, Services, passApplied, Logger, Instance?.InstanceId);
    var registry = PerspectiveRegistry ?? [];
    // #2561: the perspective registry. No hash covers it, so a start that ran no pass (a schema Assess found current, a
    // waiter behind a migrator of another build, a restored database) checks what is stored against what this build
    // declares, and reconciles only when they differ, under the schema lock. Never fatal; a check that failed is not
    // recorded done, so the next start tries again.
    _ = await work.RunAsync(FrameworkStartupWork.PERSPECTIVE_REGISTRY, StartupWorkInputs.Of(registry), async ct =>
      await PerspectiveRegistryCurrency.ConvergeAsync(
        () => new NpgsqlConnection(_connectionString), schema, registry, _schemaCommandTimeoutSeconds,
        services: null, Logger, ct).ConfigureAwait(false) != PerspectiveRegistryConvergence.Failed, cancellationToken)
      .ConfigureAwait(false);
    // #2608: every start reports what this instance declares, which the drop gate needs from each live instance; the
    // managed-object reconcile itself runs once per schema per build, after the lock is released (it takes the same lock
    // itself, with a try). Never fatal, as on the EF Core driver: a reconcile that cannot finish, or finds the lock taken,
    // leaves every object where it is and is not recorded done, so the next start runs it.
    if (ManagedObjects is { } declared && ManagedObjectSettings.Mode != ReconcileMode.Off) {
      try {
        _ = await ManagedSchemaReconciler.ReportAsync(
          connection, schema, declared, ManagedObjectSettings, Instance?.InstanceId, Logger, cancellationToken).ConfigureAwait(false);
        _ = await work.RunAsync(FrameworkStartupWork.MANAGED_OBJECT_RECONCILE, StartupWorkInputs.Of(declared, ManagedObjectSettings), async ct =>
          !(await ManagedSchemaReconciler.RunAsync(
            connection, schema, declared, ManagedObjectSettings, Instance?.InstanceId, Logger, ct).ConfigureAwait(false)).Skipped,
          cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        if (Logger is { } logger) {
          _logReconcileFailed(logger, ex);
        }
      }
    }

    // Each perspective table's fillfactor and autovacuum settings follow its model (#1747), once per schema per build,
    // except on the tables listed in perspective_storage_manual_tables. Never fatal.
    var perspectiveSql = (_perspectiveEntries ?? []).Select(e => e.Value).ToList();
    _ = await work.RunAsync(FrameworkStartupWork.PERSPECTIVE_STORAGE_SETTINGS, StartupWorkInputs.Of(perspectiveSql), async ct =>
      (await PerspectiveStorageParameters.ReconcileAsync(connection, schema, perspectiveSql, Logger, ct).ConfigureAwait(false))
        .Completed, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The schema this initialization installs into, taken as the coordinator takes it (#1547): the first schema the
  /// connection string's Search Path names, created when it does not exist yet, so the session's unqualified DDL lands
  /// there; otherwise the session's <c>current_schema()</c>. The migrations are rendered for the same schema, so the
  /// functions read the tables they are installed beside.
  /// </summary>
  private async Task<string> _targetSchemaAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    if (DapperCoordinatorSchema.FromConnectionString(_connectionString) is { } named) {
      await using var create = connection.CreateWhizbangCommand();
#pragma warning disable S2077 // A schema name cannot be a bind parameter; PgIdentifier.Quote quotes it.
      create.CommandText = $"CREATE SCHEMA IF NOT EXISTS {PgIdentifier.Quote(named)}";
#pragma warning restore S2077
      create.CommandTimeout = _schemaCommandTimeoutSeconds;
      await create.ExecuteNonQueryAsync(cancellationToken);
    }
    return await DapperCoordinatorSchema.CurrentAsync(connection, cancellationToken);
  }

  /// <summary>The migration pass, under the schema lock: infrastructure, migrations, perspectives, then this instance.</summary>
  /// <returns>Whether any step of the pass applied work (#2596).</returns>
  private async Task<bool> _migrateAsync(
      NpgsqlConnection connection, string schemaSql, string schema, CancellationToken cancellationToken) {
    // Execute infrastructure schema (event store, inbox, outbox, etc.), catalog-checked (#1636): it re-asserts every
    // column and index at every start, and each would otherwise take its table's lock to find it already there.
    await using var command = connection.CreateWhizbangCommand();
    command.CommandText = CatalogCheckedDdl.Guard(schemaSql);
    command.CommandTimeout = _schemaCommandTimeoutSeconds;
    await command.ExecuteNonQueryAsync(cancellationToken);

    // 464: wh_receptor_processing is created only until its drop has recorded the hash it has now, so migration 031,
    // which indexes it, finds it whenever it runs, and no pass after the drop creates it again.
    if (RetiredReceptorTable.FindDropMigration(_migrationProvider.GetMigrations().Select(m => m.Name)) is { } drop) {
      await using var retired = connection.CreateWhizbangCommand();
      retired.CommandText = RetiredReceptorTable.BootstrapSql(
        "\"" + schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"", drop,
        MigrationSqlNormalizer.ContentHash(_migrationProvider.GetMigrations().Single(m => m.Name == drop).Sql));
      retired.CommandTimeout = _schemaCommandTimeoutSeconds;
      await retired.ExecuteNonQueryAsync(cancellationToken);
    }

    // #2579: the pass's steps (each migration file, then each perspective table) are counted and said through the one
    // reporter both drivers use, and the Migrate stage is entered with how many the pass owes.
    var pass = new MigrationPassProgress(Logger, TimeProvider.System);
    pass.Begin(_migrationProvider.GetMigrations().Count(m => !m.Name.StartsWith("000", StringComparison.Ordinal))
      + (ApplicationHeld ? 0 : _perspectiveEntries?.Length ?? 0));
    if (Applying is { } applying) {
      await applying(pass.Total, cancellationToken);
    }

    // Execute migration SQL files with hash-based change detection
    await _executeMigrationsWithHashDetectionAsync(connection, schema, pass, cancellationToken);

    // #2553: W! first. A held application schema is left as it is: none of what follows runs, and this instance joins
    // the registry, as on every start.
    if (!ApplicationHeld) {
      await _migrateApplicationAsync(connection, schema, pass, cancellationToken);
    }
    pass.Complete();

    // This instance joins the registry while the lock is still held: an instance that starts after it, and
    // reconciles, sees it running. The registration function exists now that the migrations have run.
    if (Instance is { } instance) {
      await SchemaBootstrapPhase.RegisterInstanceAsync(
        () => new NpgsqlConnection(_connectionString), schema, instance, liveness: RegistrationLiveness,
        cancellationToken: cancellationToken);
    }
    return pass.Applied > 0;
  }

  /// <summary>The application's share of the pass: its objects, its perspective tables, their registry and stored keys.</summary>
  private async Task _migrateApplicationAsync(
      NpgsqlConnection connection, string schema, MigrationPassProgress pass, CancellationToken cancellationToken) {
    // An application's own objects, before anything of its perspectives exists. This is the slot an
    // immutable function behind an expression index needs: the function has to be there before the
    // index that calls it is created, and the index is created by the perspective pass below.
    await _executeApplicationObjectsAsync(
      connection, _applicationObjects?.BeforePerspectives, "before", cancellationToken);

    // A model whose table name changed has its table renamed before the pass below creates the new name (#1719).
    var renames = await _followPerspectiveTableRenamesAsync(connection, schema, cancellationToken);

    // Execute perspective schema — per-perspective hash tracking if entries provided, else legacy single-string
    if (_perspectiveEntries is { Length: > 0 }) {
      await _executePerspectiveMigrationsAsync(connection, renames, pass, cancellationToken);
    } else if (!string.IsNullOrWhiteSpace(_perspectiveSchemaSql)) {
      await using var perspectiveCommand = connection.CreateWhizbangCommand();
      perspectiveCommand.CommandText = _perspectiveSchemaSql;
      perspectiveCommand.CommandTimeout = _schemaCommandTimeoutSeconds;
      await perspectiveCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    // The registry rows for those tables, once the tables exist (the EF Core driver's step 6).
    await _reconcilePerspectiveRegistryAsync(connection, schema, cancellationToken);

    // The message associations for those perspectives and collective/fan-out routes (#3021).
    await _reconcilePerspectiveAssociationsAsync(connection, schema, cancellationToken);

    // #2773: with no earlier release live, every read contract takes its final form now; otherwise the
    // read-contract-window maintenance step closes the window once the fleet reads contracts.
    await _closeReadContractWindowAsync(connection, schema, _schemaCommandTimeoutSeconds, cancellationToken);

    // Stored keys an earlier release wrote under a C# name that differs from the declared [JsonPropertyName] only in
    // case are moved to the declared name, and a required member still missing is reported (#1874). A row holding
    // both spellings with different values stops startup.
    if (DeclaredKeyTables is { } declaredKeyTables) {
      // #2131: the keys it moves are a conversion this version applied, and the journal records so.
      using var applier = StoredFormApplier.ScopeTo(new StoredFormApplier(_migrationProvider.Version, _recordedApplicationVersion));
      await Whizbang.Data.Postgres.Perspectives.DeclaredKeySpellingPass.ApplyAsync(
        () => new NpgsqlConnection(_connectionString), schema, declaredKeyTables,
        _schemaCommandTimeoutSeconds, Logger, cancellationToken);
    }

    // And the objects that refer to a perspective's table, which can only be created now that the
    // tables are there.
    await _executeApplicationObjectsAsync(
      connection, _applicationObjects?.AfterPerspectives, "after", cancellationToken);
  }

  /// <summary>
  /// Renames each perspective table whose model the registry maps to a different name, or that is still under the name
  /// a released build gave it (the payload's former name; that build never wrote the registry), before the
  /// perspective pass creates the new name as an empty table (#1719). A model with a table under both names keeps
  /// both, with a warning.
  /// </summary>
  /// <returns>The tables renamed, old name by new name.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs</tests>
  private async Task<Dictionary<string, string>> _followPerspectiveTableRenamesAsync(
      NpgsqlConnection connection, string schema, CancellationToken cancellationToken) {
    var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
    var logger = Logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    foreach (var payload in PerspectiveRegistry ?? []) {
      await using var follow = connection.CreateWhizbangCommand();
#pragma warning disable S2077 // The schema cannot be a bind parameter; PgIdentifier.Qualify quotes it. Every value is bound.
      follow.CommandText =
        $"SELECT o_action, o_clr_type_name, o_old_table_name, o_new_table_name FROM {PgIdentifier.Qualify(schema, "wh_follow_perspective_table_renames")}(@p_perspectives::jsonb, @p_service_name)";
#pragma warning restore S2077
      follow.Parameters.AddWithValue("p_perspectives", payload.Json);
      follow.Parameters.AddWithValue("p_service_name", payload.ServiceName);
      follow.CommandTimeout = _schemaCommandTimeoutSeconds;
      await using var reader = await follow.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        var (action, model, oldTable, newTable) = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
        if (action == "contract_opened") {
          _logContractOpened(logger, model, oldTable, newTable, null);
        } else if (action == "renamed") {
          renamed[newTable] = oldTable;
          _logTableRenamed(logger, model, oldTable, newTable, null);
        } else {
          _logBothTablesExist(logger, model, oldTable, newTable, null);
        }
      }
    }
    return renamed;
  }

  /// <summary>
  /// Closes the read contract window when no live instance can still write through a read contract (#2773).
  /// </summary>
  /// <summary>Whether the function <paramref name="signature"/> (qualified, with its argument types) exists.</summary>
  private static async Task<bool> _functionExistsAsync(
      NpgsqlConnection connection, string signature, int commandTimeoutSeconds, CancellationToken cancellationToken) {
    await using var exists = connection.CreateWhizbangCommand();
    exists.CommandText = "SELECT to_regprocedure(@p_function) IS NOT NULL";
    exists.Parameters.AddWithValue("p_function", signature);
    exists.CommandTimeout = commandTimeoutSeconds;
    return (bool)(await exists.ExecuteScalarAsync(cancellationToken))!;
  }

  private static async Task _closeReadContractWindowAsync(
      NpgsqlConnection connection, string schema, int commandTimeoutSeconds, CancellationToken cancellationToken) {
    var function = PgIdentifier.Qualify(schema, "wh_close_read_contract_window");
    // Only where migration 898 has run: an initializer given its own migration set (or none) has no window to close.
    if (!await _functionExistsAsync(connection, function + "()", commandTimeoutSeconds, cancellationToken)) {
      return;
    }
    await using var close = connection.CreateWhizbangCommand();
#pragma warning disable S2077 // The schema cannot be a bind parameter; PgIdentifier.Qualify quotes it.
    close.CommandText = $"SELECT {function}()";
#pragma warning restore S2077
    close.CommandTimeout = commandTimeoutSeconds;
    await close.ExecuteScalarAsync(cancellationToken);
  }


  /// <summary>
  /// Reconciles each registered payload into <c>wh_perspective_registry</c> through the shared
  /// <c>reconcile_perspective_registry</c> function, which inserts new models, follows renamed tables, and records the
  /// perspectives that fold each model.
  /// </summary>
  private async Task _reconcilePerspectiveRegistryAsync(
      NpgsqlConnection connection, string schema, CancellationToken cancellationToken) {
    foreach (var payload in PerspectiveRegistry ?? []) {
      await using var reconcile = connection.CreateWhizbangCommand();
#pragma warning disable S2077 // The schema cannot be a bind parameter; PgIdentifier.Qualify quotes it. Every value is bound.
      reconcile.CommandText =
        $"SELECT count(*) FROM {PgIdentifier.Qualify(schema, "reconcile_perspective_registry")}(@p_perspectives::jsonb, @p_service_name)";
#pragma warning restore S2077
      reconcile.Parameters.AddWithValue("p_perspectives", payload.Json);
      reconcile.Parameters.AddWithValue("p_service_name", payload.ServiceName);
      reconcile.CommandTimeout = _schemaCommandTimeoutSeconds;
      await reconcile.ExecuteScalarAsync(cancellationToken);
    }
  }

  /// <summary>
  /// Reconciles <c>wh_message_associations</c> for every perspective service group and collective/fan-out route (#3021),
  /// tracking a content hash in the migration ledger so unchanged associations skip reconciliation while added or
  /// removed Apply methods re-sync without table DDL changes.
  /// </summary>
  private async Task _reconcilePerspectiveAssociationsAsync(
      NpgsqlConnection connection, string schema, CancellationToken cancellationToken) {
    var batches = DapperPerspectiveAssociations.BuildBatches(PerspectiveRunnerRegistry, Services, Instance);
    if (batches.Count == 0) {
      return;
    }

    var timeoutSeconds = _schemaCommandTimeoutSeconds;
    var versionId = await _upsertVersionAsync(connection, cancellationToken);
    foreach (var batch in batches) {
      var existingHash = await _getExistingHashAsync(connection, batch.LedgerKey, timeoutSeconds, cancellationToken);
      if (existingHash == batch.ContentHash) {
        await _updateMigrationStatusAsync(connection, batch.LedgerKey, versionId, 3, SKIPPED_HASH_UNCHANGED_STATUS, timeoutSeconds, cancellationToken);
        continue;
      }

      await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
      Exception? failure = null;
      try {
        await using var cmd = connection.CreateWhizbangCommand();
        cmd.Transaction = transaction;
#pragma warning disable S2077 // schema cannot be a bind parameter; PgIdentifier.Qualify quotes it and every value is bound.
        cmd.CommandText =
          $"SELECT * FROM {PgIdentifier.Qualify(schema, "register_message_associations")}(@p_associations::jsonb, @p_service_name::varchar)";
#pragma warning restore S2077
        cmd.Parameters.AddWithValue("p_associations", batch.JsonPayload);
        cmd.Parameters.AddWithValue("p_service_name", batch.ServiceName);
        cmd.CommandTimeout = timeoutSeconds;
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        await _upsertMigrationAsync(connection,
          new MigrationRecord(batch.LedgerKey, batch.ContentHash, versionId, existingHash is null ? 1 : 2,
            existingHash is null ? FIRST_APPLY_STATUS : "Re-applied after change"),
          timeoutSeconds, cancellationToken, transaction);
        // #2122/#3021: an older release reverses newer associations by registering its own again.
        await MigrationReversal.RecordAsync(connection, LEDGER, batch.LedgerKey, MigrationReversal.RegisteredAgain, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
      } catch (Exception ex) {
        failure = ex;
        await transaction.RollbackAsync(cancellationToken);
        await _recordFailureAsync(connection, batch.LedgerKey, batch.ContentHash, versionId, ex, timeoutSeconds, cancellationToken);
      }

      if (failure is not null) {
        ExceptionDispatchInfo.Capture(failure).Throw();
      }
    }
  }

  /// <summary>
  /// Applies one slot of an application's own objects, skipping any whose SQL has not changed.
  /// </summary>
  /// <remarks>
  /// Recorded in the same ledger as everything else, under a name that says which slot it came from,
  /// so a reader of the ledger can see where in the sequence an object was applied rather than
  /// having to know. Skipping on an unchanged hash is what makes contributing an object cost nothing
  /// on later starts.
  /// </remarks>
  /// <param name="connection">An open connection.</param>
  /// <param name="objects">The slot's objects, or null when the application contributed none.</param>
  /// <param name="slot">Which slot, for the ledger entry.</param>
  /// <param name="cancellationToken">The token.</param>
  private async Task _executeApplicationObjectsAsync(
      NpgsqlConnection connection,
      IReadOnlyList<ApplicationSchemaObject>? objects,
      string slot,
      CancellationToken cancellationToken) {
    if (objects is not { Count: > 0 }) {
      return;
    }

    var timeoutSeconds = _schemaCommandTimeoutSeconds;
    var versionId = await _upsertVersionAsync(connection, cancellationToken);

    foreach (var owned in objects) {
      var name = $"app:{slot}:{owned.Name}";
      var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(owned.Sql)));
      var existingHash = await _getExistingHashAsync(connection, name, timeoutSeconds, cancellationToken);

      if (existingHash == hash) {
        await _updateMigrationStatusAsync(connection, name, versionId, 3, SKIPPED_HASH_UNCHANGED_STATUS, timeoutSeconds, cancellationToken);
        continue;
      }

      await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
      Exception? failure = null;
      try {
        await using var cmd = connection.CreateWhizbangCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = owned.Sql;
        cmd.CommandTimeout = timeoutSeconds;
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        await _upsertMigrationAsync(connection,
          new MigrationRecord(name, hash, versionId, existingHash is null ? 1 : 2,
            existingHash is null ? FIRST_APPLY_STATUS : "Re-applied after change"),
          timeoutSeconds, cancellationToken, transaction);
        await transaction.CommitAsync(cancellationToken);
      } catch (Exception ex) {
        // Captured rather than rethrown here, for the reason the two migration paths above give:
        // a rethrow from an async catch that also awaits leaves the brace's sequence point on
        // state-machine cleanup nothing reaches. The order is unchanged -- roll back, record the
        // failure on the connection the rollback did not touch, propagate.
        failure = ex;
        await transaction.RollbackAsync(cancellationToken);
        await _recordFailureAsync(connection, name, hash, versionId, ex, timeoutSeconds, cancellationToken);
      }

      if (failure is not null) {
        ExceptionDispatchInfo.Capture(failure).Throw();
      }
    }
  }

  /// <summary>
  /// Rolls back a blue-green swapped table by renaming the backup back to active.
  /// Only works for tables that were swapped via column-copy blue-green migration.
  /// </summary>
  /// <param name="migrationKey">The migration key (e.g., "perspective:OrderPerspective") to rollback.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True if rollback succeeded, false if no backup found.</returns>
  public async Task<bool> RollbackAsync(string migrationKey, CancellationToken cancellationToken = default) {
    var timeoutSeconds = _schemaCommandTimeoutSeconds;
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);

    // Find backup table by convention: <table>_bak_<date>
    // Query wh_schema_migrations for the migration key to determine the table name
    await using var cmd = connection.CreateWhizbangCommand();
    cmd.CommandText = @"
      SELECT table_name
      FROM information_schema.tables
      WHERE table_schema = current_schema()
      AND table_name LIKE '%\_bak\_%' ESCAPE '\'
      ORDER BY table_name DESC
      LIMIT 1";
    cmd.CommandTimeout = timeoutSeconds;

    if (await cmd.ExecuteScalarAsync(cancellationToken) is not string backupTableName) {
      return false;
    }

    // Extract the original table name from backup name (remove _bak_<date> suffix). The query selects
    // only names containing the literal marker (its underscores are escaped), so the marker is there.
    var originalTableName = backupTableName[..backupTableName.LastIndexOf("_bak_", StringComparison.Ordinal)];

    // Validate all identifiers before using in DDL
    if (!_isSafeIdentifier(originalTableName) || !_isSafeIdentifier(backupTableName)) {
      return false;
    }

    // Atomic swap: active → discarded, backup → active
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    try {
      var discardedName = $"{originalTableName}_discarded_{DateTime.UtcNow:yyyyMMddHHmmss}";

      await _executeSqlAsync(connection, transaction,
          $"ALTER TABLE IF EXISTS \"{originalTableName}\" RENAME TO \"{discardedName}\"", timeoutSeconds, cancellationToken);
      await _executeSqlAsync(connection, transaction,
          $"ALTER TABLE \"{backupTableName}\" RENAME TO \"{originalTableName}\"", timeoutSeconds, cancellationToken);

      // Restore previous hash in wh_schema_migrations
      await using var restoreCmd = connection.CreateWhizbangCommand();
      restoreCmd.Transaction = transaction;
      restoreCmd.CommandText = @"
        UPDATE wh_schema_migrations
        SET status = 2, status_description = 'Rolled back', updated_at = NOW()
        WHERE file_name = @name";
      restoreCmd.Parameters.AddWithValue("name", migrationKey);
      restoreCmd.CommandTimeout = timeoutSeconds;
      await restoreCmd.ExecuteNonQueryAsync(cancellationToken);

      await transaction.CommitAsync(cancellationToken);
      return true;
    } catch {
      await transaction.RollbackAsync(cancellationToken);
      throw;
    }
  }

  /// <summary>
  /// Synchronous version of InitializeSchemaAsync for use during application startup.
  /// Optionally executes perspective schema SQL if provided.
  /// </summary>
  public void InitializeSchema() {
    InitializeSchemaAsync(CancellationToken.None).GetAwaiter().GetResult();
  }

  /// <summary>
  /// Previews what migrations would be applied without executing them.
  /// Returns a plan showing each migration's action (Skip, Apply, Update, BlueGreen).
  /// </summary>
  public async Task<MigrationPlan> PreviewAsync(CancellationToken cancellationToken = default) {
    var steps = new List<MigrationStep>();

    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);

    var migrations = _migrationProvider.GetMigrations();
    var timeoutSeconds = _schemaCommandTimeoutSeconds;
    await _previewBootstrapAsync(connection, migrations, timeoutSeconds, cancellationToken);
    await _previewCoreMigrations(steps, connection, migrations, timeoutSeconds, cancellationToken);
    await _previewPerspectiveMigrationsAsync(steps, connection, cancellationToken);

    return new MigrationPlan(steps);
  }

  private static async Task _previewBootstrapAsync(
      NpgsqlConnection connection, IReadOnlyList<Core.Data.MigrationScript> migrations,
      int commandTimeoutSeconds, CancellationToken cancellationToken) {
    var bootstrap = migrations.FirstOrDefault(m => m.Name.StartsWith("000", StringComparison.Ordinal));
    if (bootstrap != null) {
      await using var bootstrapCmd = connection.CreateWhizbangCommand();
      bootstrapCmd.CommandText = bootstrap.Sql;
      bootstrapCmd.CommandTimeout = commandTimeoutSeconds;
      try {
        await bootstrapCmd.ExecuteNonQueryAsync(cancellationToken);
      } catch {
        // Bootstrap may fail if tables don't exist yet — that's expected for preview
      }
    }
  }

  private static async Task _previewCoreMigrations(
      List<MigrationStep> steps, NpgsqlConnection connection,
      IReadOnlyList<Core.Data.MigrationScript> migrations, int commandTimeoutSeconds, CancellationToken cancellationToken) {
    foreach (var migration in migrations.Where(m => !m.Name.StartsWith("000", StringComparison.Ordinal))) {
      var hash = MigrationSqlNormalizer.ContentHash(migration.Sql);
      var existingHash = await _getExistingHashAsync(connection, migration.Name, commandTimeoutSeconds, cancellationToken);

      // A row still on a hash an earlier release recorded for this file is a file that did not change: the start
      // rewrites it and skips (#2125).
      if (existingHash == hash || MigrationSqlNormalizer.IsLegacyContentHash(existingHash, migration.Sql)) {
        steps.Add(new MigrationStep(migration.Name, MigrationAction.Skip, existingHash, hash, null, null));
      } else if (existingHash != null) {
        steps.Add(new MigrationStep(migration.Name, MigrationAction.Update, existingHash, hash, null, null));
      } else {
        steps.Add(new MigrationStep(migration.Name, MigrationAction.Apply, null, hash, null, null));
      }
    }
  }

  private async Task _previewPerspectiveMigrationsAsync(
      List<MigrationStep> steps, NpgsqlConnection connection, CancellationToken cancellationToken) {
    if (_perspectiveEntries is not { Length: > 0 }) {
      return;
    }

    var timeoutSeconds = _schemaCommandTimeoutSeconds;
    foreach (var entry in _perspectiveEntries) {
      var perspectiveName = $"perspective:{entry.Key}";
      var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Value)));
      var existingHash = await _getExistingHashAsync(connection, perspectiveName, timeoutSeconds, cancellationToken);

      if (existingHash == hash) {
        steps.Add(new MigrationStep(perspectiveName, MigrationAction.Skip, existingHash, hash, null, null));
      } else if (existingHash != null) {
        await _previewChangedPerspectiveAsync(steps, connection, entry, perspectiveName, existingHash, hash, cancellationToken);
      } else {
        steps.Add(new MigrationStep(perspectiveName, MigrationAction.Apply, null, hash, null, null));
      }
    }
  }

  private async Task _previewChangedPerspectiveAsync(
      List<MigrationStep> steps, NpgsqlConnection connection,
      KeyValuePair<string, string> entry, string perspectiveName,
      string existingHash, string hash, CancellationToken cancellationToken) {
    var tableName = _extractTableName(entry.Value);
    if (tableName == null) {
      steps.Add(new MigrationStep(perspectiveName, MigrationAction.Update, existingHash, hash, null, null));
      return;
    }

    var timeoutSeconds = _schemaCommandTimeoutSeconds;
    var strategy = await _detectStrategyAsync(connection, tableName, entry.Value, timeoutSeconds, cancellationToken);
    var action = strategy switch {
      MigrationStrategy.ColumnCopy => MigrationAction.BlueGreenColumnCopy,
      MigrationStrategy.EventReplay => MigrationAction.BlueGreenEventReplay,
      _ => MigrationAction.Update
    };

    var oldCols = await _getTableColumnsAsync(connection, tableName, timeoutSeconds, cancellationToken);
    var newCols = _parseColumnsFromDdl(entry.Value);
    var added = newCols.Keys.Except(oldCols.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
    var removed = oldCols.Keys.Except(newCols.Keys, StringComparer.OrdinalIgnoreCase).ToArray();

    steps.Add(new MigrationStep(perspectiveName, action, existingHash, hash,
        added.Length > 0 ? added : null,
        removed.Length > 0 ? removed : null));
  }

  /// <summary>
  /// Cleans up backup tables created by blue-green migrations that are older than the specified threshold.
  /// </summary>
  /// <param name="olderThanDays">Only clean up backups older than this many days. Default: 30.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>List of backup table names that were dropped.</returns>
  public async Task<IReadOnlyList<string>> CleanupBackupsAsync(int olderThanDays = 30, CancellationToken cancellationToken = default) {
    var dropped = new List<string>();
    var timeoutSeconds = _schemaCommandTimeoutSeconds;

    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);

    // Find backup tables matching the *_bak_* pattern
    await using var cmd = connection.CreateWhizbangCommand();
    cmd.CommandText = @"
      SELECT table_name
      FROM information_schema.tables
      WHERE table_schema = current_schema()
      AND table_name LIKE '%\_bak\_%' ESCAPE '\'";
    cmd.CommandTimeout = timeoutSeconds;

    var backupTables = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      backupTables.Add(reader.GetString(0));
    }
    await reader.CloseAsync();

    var cutoff = DateTime.UtcNow.AddDays(-olderThanDays);

    foreach (var tableName in backupTables) {
      // Parse date from suffix: tablename_bak_yyyyMMddHHmmss
      var bakIdx = tableName.LastIndexOf("_bak_", StringComparison.Ordinal);
      if (bakIdx < 0) {
        continue;
      }

      var datePart = tableName[(bakIdx + 5)..];
      if (DateTime.TryParseExact(datePart, "yyyyMMddHHmmss",
          System.Globalization.CultureInfo.InvariantCulture,
          System.Globalization.DateTimeStyles.None, out var backupDate) && backupDate < cutoff) {
        // Validate table name contains only safe PostgreSQL identifier characters
        // to prevent SQL injection (even though the name comes from information_schema)
        if (!_isSafeIdentifier(tableName)) {
          continue;
        }

        await using var dropCmd = connection.CreateWhizbangCommand();
#pragma warning disable S2077 // Table name is validated against _isSafeIdentifier (alphanumeric/underscore only) and sourced from information_schema
        dropCmd.CommandText = $"DROP TABLE IF EXISTS \"{tableName}\"";
#pragma warning restore S2077
        dropCmd.CommandTimeout = timeoutSeconds;
        await dropCmd.ExecuteNonQueryAsync(cancellationToken);
        dropped.Add(tableName);
      }
    }

    return dropped;
  }

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Deciding what to run compares each migration's recorded hash against the file, then pulls in the redefinition closure of whatever drifted. Both passes walk the same ordered list, and the second depends on what the first found.")]
  private async Task _executeMigrationsWithHashDetectionAsync(
      NpgsqlConnection connection, string schema, MigrationPassProgress pass, CancellationToken cancellationToken) {
    var migrations = _migrationProvider.GetMigrations();
    if (migrations.Count == 0) {
      return;
    }

    var timeoutSeconds = _schemaCommandTimeoutSeconds;
    // Step 1: Execute bootstrap migration (000) unconditionally — creates tracking tables
    var bootstrap = migrations.FirstOrDefault(m => m.Name.StartsWith("000", StringComparison.Ordinal));
    if (bootstrap != null) {
      await using var bootstrapCmd = connection.CreateWhizbangCommand();
      bootstrapCmd.CommandText = CatalogCheckedDdl.Guard(bootstrap.Sql);
      bootstrapCmd.CommandTimeout = timeoutSeconds;
      await bootstrapCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    // Step 2: Upsert version row
    var versionId = await _upsertVersionAsync(connection, cancellationToken);

    var ordered = migrations.Where(m => !m.Name.StartsWith("000", StringComparison.Ordinal)).ToList();

    // Step 2b: rows an earlier release recorded over the raw text are moved onto normalized hashes before any hash is
    // read, so a file that did not change is not applied again.
    // The rows of a renumbered migration move onto its new name first (#3010), so the rewrite below reads them there.
    await MigrationFileRenames.ApplyAsync(connection, schema, Logger, cancellationToken);
    await _rewriteLegacyMigrationHashesAsync(connection, schema, ordered, versionId, cancellationToken);

    // Redefinition-closure pre-pass (mirrors the EF Core schema-init): whenever a migration
    // re-runs, every LATER migration defining any of the same SQL objects must re-run after it —
    // otherwise a partial replay leaves the database on an earlier definition with no error
    // anywhere. Compute the will-run set, then expand it to its fixed-point closure.
    var hashCache = new Dictionary<string, (string Hash, string? ExistingHash)>(StringComparer.Ordinal);
    var toRun = new List<string>();
    var orderedObjects = new List<(string Name, IReadOnlyCollection<string> Objects)>();
    foreach (var migration in ordered) {
      var preHash = MigrationSqlNormalizer.ContentHash(migration.Sql);
      var preExisting = await _getExistingHashAsync(connection, migration.Name, timeoutSeconds, cancellationToken);
      hashCache[migration.Name] = (preHash, preExisting);
      if (preExisting != preHash) {
        toRun.Add(migration.Name);
      }
      orderedObjects.Add((migration.Name, Whizbang.Data.Postgres.MigrationObjectExtractor.Extract(migration.Sql).Objects));
    }
    var closureNames = Whizbang.Data.Postgres.MigrationRedefinitionClosure.Expand(orderedObjects, toRun);

    // Step 3: Hash-check remaining migrations
    int executionOrder = 0;
    foreach (var migration in ordered) {
      executionOrder++;
      var (hash, existingHash) = hashCache[migration.Name];
      var inClosure = closureNames.Contains(migration.Name);

      if (existingHash == hash && !inClosure) {
        // Hash matches — skip execution, record as Skipped
        pass.Skip(migration.Name);
        await _updateMigrationStatusAsync(connection, migration.Name, versionId, 3, SKIPPED_HASH_UNCHANGED_STATUS, timeoutSeconds, cancellationToken);
        continue;
      }

      // A deadlock is the server choosing this file's transaction as its victim (#1636): the file runs again, in
      // place, after a short back-off, as on the EF Core driver. Any other failure, or a deadlock that keeps
      // happening, is recorded after the rollback and halts the migration.
      pass.Next();
      pass.Started(migration.Name);
      var started = pass.Timestamp();
      var deadlocks = 0;
      Exception? failure;
      while ((failure = await _applyMigrationFileAsync(
          connection, migration, hash, existingHash, versionId, executionOrder, cancellationToken)) is not null
          && deadlocks < MigrationDeadlockRetry.MAX_RETRIES && MigrationDeadlockRetry.AsDeadlock(failure) is { } deadlock) {
        deadlocks++;
        await _waitOutDeadlockAsync(migration.Name, deadlock, deadlocks, cancellationToken);
      }

      if (failure is not null) {
        pass.Failed(migration.Name, failure, retryDelay: null);
        // Recorded on the connection with no ambient transaction, so it survives the rollback.
        await _recordFailureAsync(connection, migration.Name, hash, versionId, failure, timeoutSeconds, cancellationToken);
        ExceptionDispatchInfo.Capture(failure).Throw();   // halt migration
      }
      pass.Succeeded(migration.Name, started);
      await _stepCommittedAsync(schema, migration.Name, cancellationToken);
    }
  }

  /// <summary>
  /// One migration file committed (#2561), said as the EF Core driver says each of its steps: it is startup progress,
  /// which keeps a migrator's duty alive through a long pass (#2165), and every observer is told.
  /// </summary>
  private async Task _stepCommittedAsync(string schema, string step, CancellationToken cancellationToken) {
    StartupProgress.Note();
    foreach (var observer in Observers) {
      await observer.OnSchemaStepCommittedAsync(schema, step, cancellationToken);
    }
  }

  /// <summary>Says a migration file lost a deadlock and will run again, at Warning, then waits out the back-off.</summary>
  private async Task _waitOutDeadlockAsync(string file, PostgresException deadlock, int deadlocks, CancellationToken cancellationToken) {
    var delay = MigrationDeadlockRetry.Delay(deadlocks, Random.Shared);
    if (Logger is { } logger) {
      _logMigrationDeadlocked(logger, file, deadlock.SqlState, deadlock.MessageText,
        delay.TotalSeconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "s", deadlocks,
        MigrationDeadlockRetry.MAX_RETRIES, null);
    }
    await Task.Delay(delay, cancellationToken);
  }

  /// <summary>
  /// Applies one migration file and its ledger row in a transaction of its own; on a failure, rolls it back and returns
  /// the failure without recording it, so the caller decides between a retry and a recorded failure.
  /// </summary>
  private async Task<Exception?> _applyMigrationFileAsync(
      NpgsqlConnection connection, Core.Data.MigrationScript migration, string hash, string? existingHash, int versionId,
      int executionOrder, CancellationToken cancellationToken) {
    var isUpdate = existingHash != null;
    var commandTimeoutSeconds = _schemaCommandTimeoutSeconds;
    // ONE TRANSACTION PER FILE, which is the contract the migrations are written against -- 123
    // says so in as many words, and explains that CREATE INDEX CONCURRENTLY is therefore
    // unavailable to them. The EF Core runner ran every file inside the one transaction its whole
    // pass shared, which met the contract but threw away every file that had succeeded when a later
    // one failed; since #1637 it runs each file in a transaction of its own as this runner does.
    // This runner once ran them outside any transaction, and the divergence stayed invisible until
    // a migration needed an explicit LOCK TABLE: PostgreSQL rejects one outside a transaction block
    // with 25P01, so a cutover that moves rows between tables and then drops the columns they came
    // from failed here while passing there. Nothing in these migrations is transaction-hostile (no
    // CONCURRENTLY, no VACUUM), so the wrap is safe for all of them.
    //
    // The ledger write joins the transaction too, so a migration and the record saying it applied
    // commit together or not at all. The FAILURE record is deliberately written outside it, after
    // the rollback, because a row recorded inside the doomed transaction would roll back with it
    // and leave the failure invisible.
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    Exception? failure = null;
    try {
      await using var cmd = connection.CreateWhizbangCommand();
      cmd.Transaction = transaction;
      cmd.CommandTimeout = commandTimeoutSeconds;

      // Sent in segments, the same way the EF Core runner sends them. A migration that marks a
      // batched region is several commands (the marked one repeatedly, until it reports no rows)
      // because one statement over a whole table cannot finish inside a single command once the
      // table is large. A driver that sent the file whole would push the unsubstituted size token
      // at the server; both drivers read the same migration files, so both have to read the marks.
      foreach (var segment in Whizbang.Data.Postgres.MigrationBatchRegions.Segment(migration.Sql)) {
        if (segment.Kind == Whizbang.Data.Postgres.MigrationSegmentKind.Plain) {
          // Catalog-checked (#1636), as on the EF Core driver: idempotent DDL with nothing to do takes no lock.
          cmd.CommandText = CatalogCheckedDdl.Guard(segment.Sql);
          await cmd.ExecuteNonQueryAsync(cancellationToken);
        } else {
          cmd.CommandText = segment.Sql;
          await _runBatchedRegionAsync(cmd, migration.Name, segment.BatchSize, Logger, cancellationToken);
        }
      }

      var status = isUpdate ? 2 : 1; // Updated vs Applied
      var desc = (existingHash == hash, isUpdate) switch {
        (true, _) => "Re-applied (redefinition closure)",
        (false, true) => $"Updated from hash {existingHash![..8]}...",
        _ => FIRST_APPLY_STATUS,
      };

      // Store previous SQL content for rollback support (functions can be re-applied)
      var previousContent = isUpdate ? migration.Sql : null;
      await _upsertMigrationAsync(connection,
          new MigrationRecord(migration.Name, hash, versionId, status, desc, previousContent, executionOrder),
          commandTimeoutSeconds, cancellationToken, transaction);
      // #2122: how the migration is reversed, as it declares, in the transaction that applied it. A provider that is not
      // the library's own has no reverse scripts to offer, and its migrations record nothing.
      await MigrationReversal.RecordAsync(connection, LEDGER, migration.Name,
        (_migrationProvider as PostgresMigrationProvider)?.ReversalOf(migration), cancellationToken);
      await transaction.CommitAsync(cancellationToken);
    } catch (Exception ex) {
      // Captured rather than rethrown here. A rethrow from an async catch that also awaits
      // makes the compiler hoist this handler out of the IL catch region and rewrite
      // `throw;` as a capture-and-throw; the brace's sequence point then lands on
      // state-machine cleanup nothing reaches. Throwing after the block keeps the same
      // order (roll back, then hand the failure back) with no unreachable line.
      failure = ex;
      await transaction.RollbackAsync(cancellationToken);
    }
    return failure;
  }

  /// <summary>
  /// Runs a batched region's command repeatedly until it reports no rows, failing once it has run more passes than
  /// <see cref="MaxBatchPasses"/> allows.
  /// </summary>
  private static async Task _runBatchedRegionAsync(
      NpgsqlCommand cmd, string migrationName, int batchSize, ILogger? logger, CancellationToken cancellationToken) {
    // #2128: the batch it is on, the rows moved and the time elapsed, at Information on a steady cadence, then its totals.
    var progress = new MigrationBatchProgress(migrationName, batchSize, TimeProvider.System, logger);
    var passes = 0;
    while (true) {
      var reported = await cmd.ExecuteScalarAsync(cancellationToken);
      var rows = reported is null or DBNull
        ? 0L
        : Convert.ToInt64(reported, System.Globalization.CultureInfo.InvariantCulture);
      if (rows <= 0) {
        break;
      }

      if (++passes > MaxBatchPasses) {
        throw new InvalidOperationException(
          $"Migration {migrationName} ran {passes} batches without finishing. A batched "
          + "region has to exclude the rows it already handled, or it reports the same rows "
          + "forever.");
      }
      progress.Batch(rows);
    }
    progress.Finish();
  }

  /// <summary>
  /// The pre-migration hash rewrite (#1648): every ledger row whose hash is the raw-text hash of its file as shipped,
  /// which is what earlier releases recorded, takes the file's normalized hash. Runs under the schema lock and before
  /// change detection reads a hash; a row matching neither form belongs to a file that really changed and is left for
  /// change detection to apply.
  /// </summary>
  /// <remarks>
  /// A distinct step so the startup phases can move it. Nothing to latch: once no row holds a legacy hash, the
  /// statement updates nothing.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/NormalizedMigrationHashTests.cs</tests>
  private Task<int> _rewriteLegacyMigrationHashesAsync(
      NpgsqlConnection connection, string schema, IEnumerable<Core.Data.MigrationScript> migrations, int versionId,
      CancellationToken cancellationToken) =>
    MigrationHashUpgrade.RewriteLegacyHashesAsync(
      connection, schema, migrations.Select(m => (m.Name, m.Sql)), versionId, Logger, cancellationToken);

  /// <summary>
  /// Executes perspective DDL with per-perspective hash tracking.
  /// Each perspective is individually hash-checked and wrapped in its own transaction.
  /// Hash matches → skip (status 3). Hash differs or missing → execute DDL → record hash (status 1 or 2).
  /// </summary>
  private async Task _executePerspectiveMigrationsAsync(
      NpgsqlConnection connection, IReadOnlyDictionary<string, string> renames, MigrationPassProgress pass,
      CancellationToken cancellationToken) {
    var versionId = await _upsertVersionAsync(connection, cancellationToken);
    var timeoutSeconds = _schemaCommandTimeoutSeconds;

    foreach (var entry in _perspectiveEntries!) {
      await _executeSinglePerspectiveMigrationAsync(connection, entry, versionId, renames, pass, timeoutSeconds, cancellationToken);
    }
  }

  /// <summary>
  /// The DDL as it read under the table's previous name: every use of the table's name, and of the part of it past
  /// <c>wh_per_</c> that some index names carry, written with the previous one (#1719).
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:AsNamed_RewritesTheNameAndThePartPastThePrefix_OnlyWhenBothCarryItAsync</tests>
  internal static string AsNamed(string ddl, string tableName, string previous) {
    const string PREFIX = "wh_per_";
    const string MARK = "\u0000";
    var marked = ddl.Replace(tableName, MARK, StringComparison.Ordinal);
    if (tableName.StartsWith(PREFIX, StringComparison.Ordinal) && previous.StartsWith(PREFIX, StringComparison.Ordinal)) {
      marked = marked.Replace(tableName[PREFIX.Length..], previous[PREFIX.Length..], StringComparison.Ordinal);
    }
    return marked.Replace(MARK, previous, StringComparison.Ordinal);
  }

  private static string _sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

  private static async Task _executeSinglePerspectiveMigrationAsync(
      NpgsqlConnection connection, KeyValuePair<string, string> entry,
      int versionId, IReadOnlyDictionary<string, string> renames, MigrationPassProgress pass,
      int commandTimeoutSeconds, CancellationToken cancellationToken) {
    var perspectiveName = $"perspective:{entry.Key}";
    var hash = _sha256(entry.Value);
    var existingHash = await _getExistingHashAsync(connection, perspectiveName, commandTimeoutSeconds, cancellationToken);

    if (existingHash == hash) {
      pass.Skip(perspectiveName);
      await _updateMigrationStatusAsync(connection, perspectiveName, versionId, 3, SKIPPED_HASH_UNCHANGED_STATUS, commandTimeoutSeconds, cancellationToken);
      return;
    }
    pass.Next();
    pass.Started(perspectiveName);
    var started = pass.Timestamp();

    var isUpdate = existingHash != null;
    var tableName = _extractTableName(entry.Value);
    var strategy = MigrationStrategy.DirectDdl;

    string? renamedFrom = null;

    if (isUpdate && tableName != null) {
      // A table renamed in place this start whose DDL differs only by its name is not changed DDL (#1719): the
      // statements are re-run as they are, with no strategy that copies or replays its rows.
      if (renames.TryGetValue(tableName, out var previous)
          && existingHash == _sha256(AsNamed(entry.Value, tableName, previous))) {
        renamedFrom = previous;
      } else {
        strategy = await _detectStrategyAsync(connection, tableName, entry.Value, commandTimeoutSeconds, cancellationToken);
      }
    }

    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    Exception? failure = null;
    try {
      // Event-replay and direct-DDL run the SAME statement; only the ledger entry differs (status 4
      // "migrating in background" versus a plain apply). Running them through one arm keeps the two
      // copies of the execute block from drifting apart, and drops an early return that left the
      // branch it closed with a line the async rewriter emits after the return and nothing reaches.
      if (strategy == MigrationStrategy.ColumnCopy) {
        await _migrateTableColumnCopyAsync(connection, transaction, entry.Value, tableName!, commandTimeoutSeconds, cancellationToken);
      } else {
        await using var cmd = connection.CreateWhizbangCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = entry.Value;
        cmd.CommandTimeout = commandTimeoutSeconds;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
      }

      var eventReplay = strategy == MigrationStrategy.EventReplay;
      var appliedStatus = isUpdate ? 2 : 1;
      var appliedDesc = (isUpdate, renamedFrom) switch {
        (_, not null) => $"Renamed from {renamedFrom}",
        (true, _) => $"Updated from hash {existingHash![..8]}... (strategy: {strategy})",
        _ => FIRST_APPLY_STATUS,
      };
      var status = eventReplay ? 4 : appliedStatus;
      var desc = eventReplay
        ? $"MigratingInBackground from hash {existingHash![..8]}... (destructive change detected, event replay required)"
        : appliedDesc;

      await _upsertMigrationAsync(connection,
        new MigrationRecord(perspectiveName, hash, versionId, status, desc),
        commandTimeoutSeconds, cancellationToken, transaction);
      // #2122: this driver knows a perspective by its key, not by its table, so it cannot generate the drop that would
      // reverse a table it created; every perspective change it applies is recorded as irreversible.
      await MigrationReversal.RecordAsync(connection, LEDGER, perspectiveName, MigrationReversal.Irreversible, cancellationToken);
      await transaction.CommitAsync(cancellationToken);
      pass.Succeeded(perspectiveName, started);
    } catch (Exception ex) {
      // Captured rather than rethrown here. A rethrow from an async catch that also awaits
      // makes the compiler hoist this handler out of the IL catch region and rewrite
      // `throw;` as a capture-and-throw; the brace's sequence point then lands on
      // state-machine cleanup nothing reaches. Throwing after the block keeps the same
      // order — roll back, record the failure, propagate — with no unreachable line.
      failure = ex;
      pass.Failed(perspectiveName, ex, retryDelay: null);
      await transaction.RollbackAsync(cancellationToken);
      await _recordFailureAsync(connection, perspectiveName, hash, versionId, ex, commandTimeoutSeconds, cancellationToken);
    }

    if (failure is not null) {
      ExceptionDispatchInfo.Capture(failure).Throw();
    }
  }

  private async Task<int> _upsertVersionAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var cmd = connection.CreateWhizbangCommand();
    cmd.CommandText = @"
      INSERT INTO wh_schema_versions (library_version, application_version, notes)
      VALUES (@version, @appVersion, @notes)
      ON CONFLICT (library_version, application_version) DO UPDATE SET notes = EXCLUDED.notes
      RETURNING id";
    cmd.Parameters.AddWithValue("version", _migrationProvider.Version);
    // #2027: the ledger records the application version; never NULL, which would add a row on every pass.
    cmd.Parameters.AddWithValue("appVersion", _recordedApplicationVersion);
    cmd.Parameters.AddWithValue("notes", (object?)_migrationProvider.ReleaseNotes ?? DBNull.Value);
    cmd.CommandTimeout = _schemaCommandTimeoutSeconds;

    var result = await cmd.ExecuteScalarAsync(cancellationToken);
    return (int)result!;
  }

  private static async Task<string?> _getExistingHashAsync(
      NpgsqlConnection connection, string fileName, int commandTimeoutSeconds, CancellationToken cancellationToken) {
    await using var cmd = connection.CreateWhizbangCommand();
    cmd.CommandText = "SELECT content_hash FROM wh_schema_migrations WHERE file_name = @name";
    cmd.Parameters.AddWithValue("name", fileName);
    cmd.CommandTimeout = commandTimeoutSeconds;

    var result = await cmd.ExecuteScalarAsync(cancellationToken);
    return result as string;
  }

  private static async Task _updateMigrationStatusAsync(
      NpgsqlConnection connection, string fileName, int versionId, int status, string desc,
      int commandTimeoutSeconds, CancellationToken cancellationToken) {
    await using var cmd = connection.CreateWhizbangCommand();
    cmd.CommandText = @"
      UPDATE wh_schema_migrations
      SET status = @status, status_description = @desc, version_id = @versionId, updated_at = NOW()
      WHERE file_name = @name";
    cmd.Parameters.AddWithValue("name", fileName);
    cmd.Parameters.AddWithValue(nameof(status), (short)status);
    cmd.Parameters.AddWithValue(nameof(desc), desc);
    cmd.Parameters.AddWithValue(nameof(versionId), versionId);
    cmd.CommandTimeout = commandTimeoutSeconds;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <summary>
  /// Groups the identity and outcome columns for a row in <c>wh_schema_migrations</c>
  /// that travel together through every upsert call site.
  /// </summary>
  private readonly record struct MigrationRecord(
    string FileName,
    string Hash,
    int VersionId,
    int Status,
    string Description,
    string? PreviousContent = null,
    int? ExecutionOrder = null);

  private static async Task _upsertMigrationAsync(
      NpgsqlConnection connection, MigrationRecord record, int commandTimeoutSeconds,
      CancellationToken cancellationToken, NpgsqlTransaction? transaction = null) {
    await using var cmd = connection.CreateWhizbangCommand();
    if (transaction != null) {
      cmd.Transaction = transaction;
    }
    cmd.CommandText = @"
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, status_description, previous_content, execution_order)
      VALUES (@name, @hash, @versionId, @status, @desc, @prevContent, @execOrder)
      ON CONFLICT (file_name) DO UPDATE SET
        content_hash = EXCLUDED.content_hash, version_id = EXCLUDED.version_id,
        status = EXCLUDED.status, status_description = EXCLUDED.status_description,
        previous_content = COALESCE(EXCLUDED.previous_content, wh_schema_migrations.previous_content),
        execution_order = COALESCE(EXCLUDED.execution_order, wh_schema_migrations.execution_order),
        updated_at = NOW()";
    cmd.Parameters.AddWithValue("name", record.FileName);
    cmd.Parameters.AddWithValue("hash", record.Hash);
    cmd.Parameters.AddWithValue("versionId", record.VersionId);
    cmd.Parameters.AddWithValue("status", (short)record.Status);
    cmd.Parameters.AddWithValue("desc", record.Description);
    cmd.Parameters.AddWithValue("prevContent", (object?)record.PreviousContent ?? DBNull.Value);
    cmd.Parameters.AddWithValue("execOrder", (object?)record.ExecutionOrder ?? DBNull.Value);
    cmd.CommandTimeout = commandTimeoutSeconds;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <summary>
  /// Records a failure on a connection with no transaction open, after the failed step rolled back. Status -1 and the
  /// error, but never the file's own hash: a row for a file that never applied gets
  /// <see cref="SchemaPassLedger.PENDING_HASH"/>, and an existing row keeps the hash it had, so the next start still
  /// reads the file as changed and runs it again. A row another session has since brought current is left alone.
  /// </summary>
  private static async Task _recordFailureAsync(
      NpgsqlConnection connection, string fileName, string hash, int versionId, Exception failure,
      int commandTimeoutSeconds, CancellationToken cancellationToken) {
    await using var cmd = connection.CreateWhizbangCommand();
    cmd.CommandText = @"
      INSERT INTO wh_schema_migrations AS m (file_name, content_hash, version_id, status, status_description)
      VALUES (@name, @pending, @versionId, -1, @desc)
      ON CONFLICT (file_name) DO UPDATE SET
        status = -1, status_description = EXCLUDED.status_description, updated_at = NOW()
      WHERE m.content_hash <> @hash";
    cmd.Parameters.AddWithValue("name", fileName);
    cmd.Parameters.AddWithValue("pending", SchemaPassLedger.PENDING_HASH);
    cmd.Parameters.AddWithValue(nameof(hash), hash);
    cmd.Parameters.AddWithValue(nameof(versionId), versionId);
    cmd.Parameters.AddWithValue("desc", $"Failed: {failure.Message}");
    cmd.CommandTimeout = commandTimeoutSeconds;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  // --- Blue-Green Migration Helpers ---

  /// <summary>
  /// Migration strategy for a table when its DDL hash changes.
  /// </summary>
  private enum MigrationStrategy { DirectDdl, ColumnCopy, EventReplay }

  /// <summary>
  /// Detects the appropriate migration strategy by comparing existing table columns
  /// against the new DDL definition.
  /// </summary>
  private static async Task<MigrationStrategy> _detectStrategyAsync(
      NpgsqlConnection connection, string tableName, string newDdl, int commandTimeoutSeconds, CancellationToken ct) {

    var oldColumns = await _getTableColumnsAsync(connection, tableName, commandTimeoutSeconds, ct);
    var newColumns = _parseColumnsFromDdl(newDdl);

    if (oldColumns.Count == 0) {
      return MigrationStrategy.DirectDdl; // new table
    }

    // Check for destructive changes
    foreach (var (name, type) in oldColumns) {
      if (newColumns.TryGetValue(name, out var newType)) {
        // Both sides are canonical (see _getTableColumnsAsync and _normalizeColumnType), so an alias such as
        // TIMESTAMPTZ or VARCHAR(n) matches the spelling the database reports and only a real change differs.
        if (!string.Equals(newType, type, StringComparison.Ordinal)) {
          return MigrationStrategy.EventReplay; // type changed
        }
      } else {
        return MigrationStrategy.EventReplay; // column removed
      }
    }

    // Only additive changes (new columns/indexes added)
    return newColumns.Count > oldColumns.Count
        ? MigrationStrategy.ColumnCopy
        : MigrationStrategy.DirectDdl; // identical structure, just re-execute
  }

  /// <summary>
  /// Column-copy blue-green swap: create new table, copy shared columns, rename swap.
  /// Suitable for infrastructure tables and perspective tables with only additive changes.
  /// </summary>
  private static async Task _migrateTableColumnCopyAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction,
      string ddlSql, string tableName, int commandTimeoutSeconds, CancellationToken ct) {

    var tempName = $"{tableName}_new";
    var backupName = $"{tableName}_bak_{DateTime.UtcNow:yyyyMMddHHmmss}";
    var (preTableSql, createTableSql, postTableSql) = _splitDdl(ddlSql);

    // 0. The statements written to run before the table's CREATE TABLE, against the table as the previous
    //    release left it: a promoted field is armed while its column is still missing, then the column is
    //    added, and the copy below carries it across (#1010).
    if (!string.IsNullOrWhiteSpace(preTableSql)) {
      await _executeSqlAsync(connection, transaction, preTableSql, commandTimeoutSeconds, ct);
    }

    // 1. Create new table with temp name
    var tempCreateSql = createTableSql.Replace(tableName, tempName);
    await _executeSqlAsync(connection, transaction, tempCreateSql, commandTimeoutSeconds, ct);

    // 2. Get shared columns, copy data
    var oldCols = await _getTableColumnsAsync(connection, tableName, commandTimeoutSeconds, ct);
    var newCols = await _getTableColumnsAsync(connection, tempName, commandTimeoutSeconds, ct);
    var shared = oldCols.Keys.Intersect(newCols.Keys).ToList();

    if (shared.Count > 0) {
      var colList = string.Join(", ", shared.Select(c => $"\"{c}\""));
      await _executeSqlAsync(connection, transaction,
          $"INSERT INTO \"{tempName}\" ({colList}) SELECT {colList} FROM \"{tableName}\"", commandTimeoutSeconds, ct);
    }

    // 3. Swap: old → backup, new → active
    await _executeSqlAsync(connection, transaction,
        $"ALTER TABLE \"{tableName}\" RENAME TO \"{backupName}\"", commandTimeoutSeconds, ct);
    await _executeSqlAsync(connection, transaction,
        $"ALTER TABLE \"{tempName}\" RENAME TO \"{tableName}\"", commandTimeoutSeconds, ct);

    // 4. Execute post-table DDL (indexes reference final table name)
    if (!string.IsNullOrWhiteSpace(postTableSql)) {
      await _executeSqlAsync(connection, transaction, postTableSql, commandTimeoutSeconds, ct);
    }
  }

  /// <summary>
  /// Reads a table's column names and types from pg_attribute, each type in the canonical spelling of
  /// <see cref="PostgresColumnType.Canonicalize"/> so it compares equal to the same type written in DDL (#1826).
  /// <c>format_type</c> keeps the length, precision and array-ness that information_schema's <c>data_type</c>
  /// drops. Returns an empty dictionary if the table does not exist.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTypeCompareTests.cs</tests>
  private static async Task<Dictionary<string, string>> _getTableColumnsAsync(
      NpgsqlConnection connection, string tableName, int commandTimeoutSeconds, CancellationToken ct) {

    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    await using var cmd = connection.CreateWhizbangCommand();
    cmd.CommandText = @"
      SELECT a.attname, format_type(a.atttypid, a.atttypmod)
      FROM pg_catalog.pg_attribute a
      JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
      JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
      WHERE n.nspname = current_schema() AND c.relname = @tableName
        AND a.attnum > 0 AND NOT a.attisdropped
      ORDER BY a.attnum";
    cmd.Parameters.AddWithValue(nameof(tableName), tableName);
    cmd.CommandTimeout = commandTimeoutSeconds;

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) {
      result[reader.GetString(0)] = PostgresColumnType.Canonicalize(reader.GetString(1));
    }

    return result;
  }

  /// <summary>
  /// Parses column definitions from a CREATE TABLE DDL statement.
  /// Extracts column_name and type from "column_name TYPE" patterns.
  /// </summary>
  private static Dictionary<string, string> _parseColumnsFromDdl(string ddlSql) {
    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // Extract the content between the first ( and the matching )
    var match = Regex.Match(ddlSql,
        @"CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?\S+\s*\((.*?)\)\s*;",
        RegexOptions.Singleline | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(5));

    if (!match.Success) {
      return result;
    }

    var body = match.Groups[1].Value;

    // Split by commas, but not inside parentheses (e.g., DEFAULT gen_random_uuid())
    var columns = _splitColumnDefinitions(body);

    foreach (var colDef in columns) {
      var trimmed = colDef.Trim();

      // Skip constraints (PRIMARY KEY, UNIQUE, CHECK, FOREIGN KEY, CONSTRAINT)
      if (trimmed.StartsWith("PRIMARY", StringComparison.OrdinalIgnoreCase) ||
          trimmed.StartsWith("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
          trimmed.StartsWith("CHECK", StringComparison.OrdinalIgnoreCase) ||
          trimmed.StartsWith("FOREIGN", StringComparison.OrdinalIgnoreCase) ||
          trimmed.StartsWith("CONSTRAINT", StringComparison.OrdinalIgnoreCase)) {
        continue;
      }

      // Parse "column_name TYPE [modifiers...]"
      var parts = trimmed.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
      if (parts.Length >= 2) {
        var colName = parts[0].Trim('"');
        // Extract just the type (first word after column name, handling compound types like "DOUBLE PRECISION")
        var typeStr = _normalizeColumnType(parts[1]);
        result[colName] = typeStr;
      }
    }

    return result;
  }

  /// <summary>
  /// Extracts the table name from a CREATE TABLE DDL statement.
  /// </summary>
  private static string? _extractTableName(string ddlSql) {
    var match = Regex.Match(ddlSql,
        @"CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(\S+)\s*\(",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    return match.Success ? match.Groups[1].Value : null;
  }

  /// <summary>
  /// Splits DDL into the statements before the CREATE TABLE (moves into the existing table), the CREATE TABLE
  /// statement, and post-table DDL (indexes, comments, fills).
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerSplitDdlTests.cs</tests>
  internal static (string PreTableSql, string CreateTableSql, string PostTableSql) _splitDdl(string ddlSql) {
    // Find the end of the CREATE TABLE statement (first ); after CREATE TABLE)
    var createTableMatch = Regex.Match(ddlSql,
        @"(CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?\S+\s*\(.*?\)\s*;)",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

    // DDL this cannot split comes back whole with nothing before or after it. The ColumnCopy strategy, the
    // only caller, is selected by _parseColumnsFromDdl with the same "CREATE TABLE … );" match, so through
    // it a DDL has always matched; the whole-DDL answer is asserted directly by its tests.
    return createTableMatch.Success
      ? (ddlSql[..createTableMatch.Index].Trim(), createTableMatch.Groups[1].Value,
        ddlSql[(createTableMatch.Index + createTableMatch.Length)..].Trim())
      : (string.Empty, ddlSql, string.Empty);
  }

  private static async Task _executeSqlAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, int commandTimeoutSeconds, CancellationToken ct) {
    await using var cmd = connection.CreateWhizbangCommand();
    cmd.Transaction = transaction;
    cmd.CommandText = sql;
    cmd.CommandTimeout = commandTimeoutSeconds;
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// Splits column definitions by commas, respecting parenthesized expressions.
  /// </summary>
  private static List<string> _splitColumnDefinitions(string body) {
    var result = new List<string>();
    var current = new StringBuilder();
    int depth = 0;

    foreach (var ch in body) {
      if (ch == '(') {
        depth++;
      } else if (ch == ')') {
        depth--;
      } else if (ch == ',' && depth == 0) {
        result.Add(current.ToString());
        current.Clear();
        continue;
      }
      current.Append(ch);
    }

    if (current.Length > 0) {
      result.Add(current.ToString());
    }

    return result;
  }

  /// <summary>
  /// The type of a DDL column definition (everything after the column name), cut at the earliest constraint
  /// keyword and put in the canonical spelling of <see cref="PostgresColumnType.Canonicalize"/>, so it compares
  /// equal to the type the database reports for the same column (#1826).
  /// </summary>
  /// <remarks>
  /// The cut is at the earliest keyword, not the first one listed: <c>UUID PRIMARY KEY DEFAULT ...</c> is
  /// <c>uuid</c>, where cutting at <c>DEFAULT</c> because it is checked before <c>PRIMARY</c> would leave
  /// <c>UUID PRIMARY KEY</c> and make the column look retyped.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTypeCompareTests.cs:AddedColumn_OnTableWithAliasedTypes_IsColumnCopyNotEventReplayAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresSchemaInitializerTypeCompareTests.cs:SameColumnsSpelledAsAliases_IsDirectDdlAsync</tests>
  private static string _normalizeColumnType(string typeStr) {
    var normalized = typeStr.Trim();
    var end = normalized.Length;

    foreach (var modifier in _columnConstraintKeywords) {
      var idx = normalized.IndexOf($" {modifier}", StringComparison.OrdinalIgnoreCase);
      if (idx > 0 && idx < end) {
        end = idx;
      }
    }

    return PostgresColumnType.Canonicalize(normalized[..end]);
  }

  private static readonly string[] _columnConstraintKeywords =
    ["NOT", "NULL", "DEFAULT", "PRIMARY", "UNIQUE", "CHECK", "REFERENCES", "GENERATED", "CONSTRAINT", "COLLATE"];

  /// <summary>
  /// Validates that a string is a safe PostgreSQL identifier (letters, digits, underscores only).
  /// DDL statements (DROP TABLE, ALTER TABLE, RENAME) cannot use parameterized queries for
  /// identifiers, so this validation prevents SQL injection when interpolating table names.
  /// </summary>
  private static bool _isSafeIdentifier(string identifier) {
    return !string.IsNullOrEmpty(identifier) && identifier.All(c => char.IsLetterOrDigit(c) || c == '_');
  }

  private static readonly Action<ILogger, string, string, string, Exception?> _logContractOpened = LoggerMessage.Define<string, string, string>(
    LogLevel.Information, new EventId(2773, "ReadContractOpened"),
    "Opened the read contract of {Model}: its rows moved from {OldTable} to its store {NewTable}, and the old name is now a view of them");

  private static readonly Action<ILogger, string, string, string, Exception?> _logTableRenamed = LoggerMessage.Define<string, string, string>(
    LogLevel.Information, new EventId(1719, "PerspectiveTableRenamed"),
    "Renamed the perspective table of {Model} from {OldTable} to {NewTable}, keeping its rows");

  private static readonly Action<ILogger, string, string, string, Exception?> _logBothTablesExist = LoggerMessage.Define<string, string, string>(
    LogLevel.Warning, new EventId(1720, "PerspectiveTableRenameBlocked"),
    "The perspective table of {Model} was not renamed from {OldTable} to {NewTable}: both tables exist. Nothing was dropped or merged; move the rows you need from the old table by hand, then drop it");

  private static readonly Action<ILogger, string, string, string, string, int, int, Exception?> _logMigrationDeadlocked =
    LoggerMessage.Define<string, string, string, string, int, int>(
      LogLevel.Warning, new EventId(1636, "MigrationDeadlocked"),
      "Migration {Migration} deadlocked : {SqlState} {Error}; retrying it in {Delay} (deadlock {Deadlock} of {MaxDeadlocks})");

  private static readonly Action<ILogger, Exception?> _logReconcileFailed = LoggerMessage.Define(
    LogLevel.Warning, new EventId(1252, "ManagedObjectReconcileFailed"),
    "The managed-object reconcile failed; it runs again at the next start");
}
