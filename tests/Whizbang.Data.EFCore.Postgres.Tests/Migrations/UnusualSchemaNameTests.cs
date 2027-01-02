// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// A service whose schema is named by a reserved word, or by a name with upper-case letters and special
/// characters, initializes its schema and runs the library's workers (#3535).
/// </summary>
/// <remarks>
/// A schema name cannot be a bound parameter, so every schema-qualified statement interpolates it. Written
/// bare, <c>order.wh_event_store</c> is a syntax error (42601) and <c>Fleet-Orders 2.wh_event_store</c> names
/// nothing; the integrity checkpoint, the integrity audit and the subscription expansion each failed on every
/// cycle in a service whose schema was named <c>order</c>. Every other context in this project uses a
/// lower-case, unreserved name, where a bare and a quoted name are the same schema, so only these two can
/// tell them apart.
/// </remarks>
/// <docs>operations/infrastructure/migrations#schema-names</docs>
[Category("Integration")]
[Category("Shard2")]
public class UnusualSchemaNameTests {
  private static readonly Guid _origin = Guid.Parse("01940000-0000-7000-8000-000000000001");
  private static readonly DateTimeOffset _at = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("unusualschema");
    _databaseName = database.Name;
    _connectionString = database.ConnectionString;
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is null) {
      return;
    }
    await PerTestDatabaseFactory.DropAsync(_databaseName);
  }

  /// <summary>The schema is created under its exact name, and a second start finds it there.</summary>
  [Test]
  [Timeout(300000)]
  public async Task SchemaInitialization_ReservedWordSchema_CreatesAndReRunsAsync(CancellationToken cancellationToken) {
    await using var context = _reservedWord();

    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    await Assert.That(await _frameworkTableSchemasAsync()).IsEquivalentTo([ReservedWordSchemaDbContext.SCHEMA]);
    await Assert.That(await _associationsAsync(ReservedWordSchemaDbContext.SCHEMA)).IsGreaterThan(0L)
      .Because("the perspective's message associations are registered through a statement that names the schema");
  }

  /// <summary>The same for a name that folds and breaks when written bare.</summary>
  [Test]
  [Timeout(300000)]
  public async Task SchemaInitialization_SpecialCharacterSchema_CreatesAndReRunsAsync(CancellationToken cancellationToken) {
    await using var context = _specialCharacter();

    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    await Assert.That(await _frameworkTableSchemasAsync()).IsEquivalentTo([SpecialCharacterSchemaDbContext.SCHEMA]);
    await Assert.That(await _associationsAsync(SpecialCharacterSchemaDbContext.SCHEMA)).IsGreaterThan(0L);
  }

  /// <summary>What the integrity checkpoint worker asks of the store each cycle.</summary>
  [Test]
  [Timeout(300000)]
  public async Task IntegrityCheckpointCycle_ReservedWordSchema_RunsAsync(CancellationToken cancellationToken) {
    await using var context = _reservedWord();
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    var log = new ProblemLog();
    await _checkpointCycleAsync(_reservedWordCoordinator(log), cancellationToken);

    await Assert.That(log.Problems).IsEmpty()
      .Because("a statement the store could not run is logged by the coordinator, and some are then answered as nothing");
  }

  /// <summary>The same in a schema with upper-case and special characters.</summary>
  [Test]
  [Timeout(300000)]
  public async Task IntegrityCheckpointCycle_SpecialCharacterSchema_RunsAsync(CancellationToken cancellationToken) {
    await using var context = _specialCharacter();
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    var log = new ProblemLog();
    await _checkpointCycleAsync(_specialCharacterCoordinator(log), cancellationToken);

    await Assert.That(log.Problems).IsEmpty()
      .Because("a statement the store could not run is logged by the coordinator, and some are then answered as nothing");
  }

  /// <summary>What the integrity audit worker asks of the store each cycle.</summary>
  [Test]
  [Timeout(300000)]
  public async Task IntegrityAuditCycle_ReservedWordSchema_RunsAsync(CancellationToken cancellationToken) {
    await using var context = _reservedWord();
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    var log = new ProblemLog();
    await _auditCycleAsync(_reservedWordCoordinator(log), cancellationToken);

    await Assert.That(log.Problems).IsEmpty()
      .Because("a statement the store could not run is logged by the coordinator, and some are then answered as nothing");
  }

  /// <summary>The same in a schema with upper-case and special characters.</summary>
  [Test]
  [Timeout(300000)]
  public async Task IntegrityAuditCycle_SpecialCharacterSchema_RunsAsync(CancellationToken cancellationToken) {
    await using var context = _specialCharacter();
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    var log = new ProblemLog();
    await _auditCycleAsync(_specialCharacterCoordinator(log), cancellationToken);

    await Assert.That(log.Problems).IsEmpty()
      .Because("a statement the store could not run is logged by the coordinator, and some are then answered as nothing");
  }

  /// <summary>What the subscription expansion worker asks of the store: register, read back, mark requested.</summary>
  [Test]
  [Timeout(300000)]
  public async Task SubscriptionExpansion_ReservedWordSchema_RegistersAndReadsBackAsync(CancellationToken cancellationToken) {
    await using var context = _reservedWord();
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    var log = new ProblemLog();
    await _subscriptionExpansionAsync(_reservedWordCoordinator(log), cancellationToken);

    await Assert.That(log.Problems).IsEmpty()
      .Because("a statement the store could not run is logged by the coordinator, and some are then answered as nothing");
  }

  /// <summary>The same in a schema with upper-case and special characters.</summary>
  [Test]
  [Timeout(300000)]
  public async Task SubscriptionExpansion_SpecialCharacterSchema_RegistersAndReadsBackAsync(CancellationToken cancellationToken) {
    await using var context = _specialCharacter();
    await context.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);

    var log = new ProblemLog();
    await _subscriptionExpansionAsync(_specialCharacterCoordinator(log), cancellationToken);

    await Assert.That(log.Problems).IsEmpty()
      .Because("a statement the store could not run is logged by the coordinator, and some are then answered as nothing");
  }

  private static async Task _checkpointCycleAsync(IWorkCoordinator coordinator, CancellationToken cancellationToken) {
    var window = await coordinator.AdvanceIntegrityCheckpointAsync(cancellationToken);
    await Assert.That(window).IsNotNull()
      .Because("the first advance of an initialized store opens a window; null here means the statement did not run");
    await Assert.That(await coordinator.GetOwnAuditedEventTypesAsync(cancellationToken)).IsEmpty();
    await Assert.That(await coordinator.CountReceivedFromOriginAsync(_origin, 0, long.MaxValue, cancellationToken)).IsEmpty();
    await Assert.That(await coordinator.IntegrityLoadGapTrackerStateAsync(cancellationToken)).IsNotNull();
    await Assert.That(await coordinator.IntegrityLoadPairHaltsAsync(cancellationToken)).IsNotNull();
    await Assert.That((await coordinator.GetIntegrityLedgerTallyAsync(_at, cancellationToken)).HasValue).IsTrue();
  }

  private static async Task _auditCycleAsync(IWorkCoordinator coordinator, CancellationToken cancellationToken) {
    await Assert.That(await coordinator.TryClaimIntegrityAuditCycleAsync(TimeSpan.FromMinutes(1), cancellationToken)).IsTrue();
    await Assert.That(await coordinator.GetIntegrityDomainClaimsAsync(cancellationToken)).IsEmpty();
    await Assert.That(await coordinator.GetIntegritySealAsync(_origin, cancellationToken)).IsEqualTo(0L);
    await Assert.That(await coordinator.GetIntegritySealGenerationAsync(_origin, cancellationToken)).IsNull();
    await Assert.That(await coordinator.GetIntegrityAnnouncedHeadAsync(_origin, cancellationToken)).IsNull();
    await Assert.That(await coordinator.GetIntegrityEpochGridAsync(cancellationToken)).IsNull()
      .Because("nothing is sealed yet; a failed read is also null, and is then in the log");
    await Assert.That(await coordinator.GetStreamDigestsAsync(_origin, null, cancellationToken)).IsEmpty();
    await Assert.That(await coordinator.GetTypeDigestsAsync(_origin, null, cancellationToken)).IsEmpty();
    await Assert.That(await coordinator.GetFirstHopOriginsAsync([_origin], cancellationToken)).IsEmpty();
    await Assert.That(await coordinator.IntegrityCountAnswerPendingAsync(_at, 10, cancellationToken)).IsEqualTo(0);
    await Assert.That(ReferenceEquals(await coordinator.GetCutsAwaitingSealAsync(10, cancellationToken), Whizbang.Core.Observability.CutsAwaitingSeal.NotReported)).IsFalse()
      .Because("a store that answered reports a reading of its own");
  }

  private static async Task _subscriptionExpansionAsync(IWorkCoordinator coordinator, CancellationToken cancellationToken) {
    const string BASELINE = "Fleet.Contracts.OrderPlaced";
    const string EXPANSION = "Fleet.Contracts.OrderShipped";

    await Assert.That(await coordinator.GetConsumedTypeRegistrationsAsync(cancellationToken)).IsEmpty();
    await coordinator.RegisterConsumedTypesAsync([BASELINE], asBaseline: true, cancellationToken);
    await coordinator.RegisterConsumedTypesAsync([EXPANSION], asBaseline: false, cancellationToken);

    var pending = (await coordinator.GetConsumedTypeRegistrationsAsync(cancellationToken))
      .Where(r => r.Status == ConsumedTypeBackfillStatus.Pending)
      .Select(r => r.EventType)
      .ToList();
    await Assert.That(pending).IsEquivalentTo([EXPANSION]);

    await coordinator.MarkConsumedTypeBackfillRequestedAsync(pending, cancellationToken);
    var stillPending = (await coordinator.GetConsumedTypeRegistrationsAsync(cancellationToken))
      .Count(r => r.Status == ConsumedTypeBackfillStatus.Pending);
    await Assert.That(stillPending).IsEqualTo(0);
  }

  private ReservedWordSchemaDbContext _reservedWord() =>
    new(new DbContextOptionsBuilder<ReservedWordSchemaDbContext>()
      .UseNpgsql(_connectionString)
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private SpecialCharacterSchemaDbContext _specialCharacter() =>
    new(new DbContextOptionsBuilder<SpecialCharacterSchemaDbContext>()
      .UseNpgsql(_connectionString)
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  // Not disposed here: the coordinator's context holds no connection once a call returns, and the database is dropped
  // with its pool cleared when the test ends.
  private EFCoreWorkCoordinator<ReservedWordCoordinatorContext> _reservedWordCoordinator(ProblemLog log) =>
    new(new ReservedWordCoordinatorContext(new DbContextOptionsBuilder<ReservedWordCoordinatorContext>()
      .UseNpgsql(_connectionString, npgsql => npgsql.UseWhizbangFunctions()).Options), JsonContextRegistry.CreateCombinedOptions(),
      new ProblemLog<EFCoreWorkCoordinator<ReservedWordCoordinatorContext>>(log));

  private EFCoreWorkCoordinator<SpecialCharacterCoordinatorContext> _specialCharacterCoordinator(ProblemLog log) =>
    new(new SpecialCharacterCoordinatorContext(new DbContextOptionsBuilder<SpecialCharacterCoordinatorContext>()
      .UseNpgsql(_connectionString, npgsql => npgsql.UseWhizbangFunctions()).Options), JsonContextRegistry.CreateCombinedOptions(),
      new ProblemLog<EFCoreWorkCoordinator<SpecialCharacterCoordinatorContext>>(log));

  /// <summary>Every record at Warning or above: what the coordinator says when a statement fails.</summary>
  private sealed class ProblemLog {
    private readonly List<string> _problems = [];

    public IReadOnlyList<string> Problems { get { lock (_problems) { return [.. _problems]; } } }

    public void Add(string problem) { lock (_problems) { _problems.Add(problem); } }
  }

  private sealed class ProblemLog<T>(ProblemLog problems) : ILogger<T> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (IsEnabled(logLevel)) {
        problems.Add($"{logLevel}: {formatter(state, exception)} {exception?.Message}");
      }
    }
  }

  /// <summary>How many message associations the schema holds.</summary>
  private async Task<long> _associationsAsync(string schema) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    // The test's own statement quotes the name by the server's rule, as the docs tell a reader to.
    await using var command = new NpgsqlCommand(
      $"SELECT count(*) FROM \"{schema}\".wh_message_associations WHERE association_type = 'perspective'", connection);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  /// <summary>The schemas that hold a framework table: exactly the context's own when every name was quoted.</summary>
  private async Task<List<string>> _frameworkTableSchemasAsync() {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      "SELECT DISTINCT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace "
      + "WHERE c.relkind IN ('r', 'p') AND c.relname LIKE 'wh\\_%' ORDER BY 1", connection);
    var schemas = new List<string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      schemas.Add(reader.GetString(0));
    }
    return schemas;
  }
}
