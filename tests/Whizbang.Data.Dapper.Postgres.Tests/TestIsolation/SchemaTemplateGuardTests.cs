// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.Dapper.Postgres.Tests.TestIsolation;

/// <summary>
/// Every <see cref="PostgresTestBase"/> test copies the run's migrated schema template rather than migrating an empty
/// database of its own (#2725).
/// </summary>
/// <remarks>
/// <para>
/// The base class used to create an empty database for every test and apply the infrastructure schema and every
/// migration file to it, one transaction per file: about two seconds per test, and growing with every migration. It
/// now copies <c>DapperSchemaTemplate</c>, built once per process. These rules keep it that way.
/// </para>
/// <para>
/// A fixture outside the base class that creates an empty database and runs the schema initializer on it migrates from
/// scratch too, in its setup hook, on the connection string its test uses: Npgsql's default connect timeout and the
/// initializer's own command timeouts, a minute of work or more on a busy container (#3174). It says why, on a list that
/// only shrinks; a fixture that only needs the migrated schema derives from <see cref="PostgresTestBase"/>.
/// </para>
/// <para>
/// What a scan of the source cannot see, <c>BaseClassDatabaseOriginTests</c> reads off a live test database: it carries
/// the marker only a copy of the current template has.
/// </para>
/// </remarks>
[Category("Integration")]
public partial class SchemaTemplateGuardTests {
  /// <summary>
  /// Fixtures that create an empty database and run the schema initializer on it, on purpose: the initializer's pass on
  /// an empty or older database is what they test, and a copy of the template would assert the template instead.
  /// Relative to the project, in ordinal order; the list only shrinks.
  /// </summary>
  private static readonly string[] _migrateFromScratchOnPurpose = [
    // The ordering of an application's own SQL objects around the pass.
    "ApplicationSchemaObjectsTests.cs",
    // Maintenance steps on a schema the host names; the template is built for the default schema only.
    "DapperMaintenanceStepNamedSchemaTests.cs",
    // The managed-object reconcile the pass runs at its end.
    "DapperManagedObjectsTests.cs",
    // The shared migrator election in front of the pass.
    "DapperMigratorElectionTests.cs",
    // The perspective registry reconcile the pass runs at startup.
    "DapperPerspectiveRegistryReconcileTests.cs",
    // Perspective table naming and renames the pass applies.
    "DapperPerspectiveTableRenameTests.cs",
    // The retired-table bootstrap the pass runs before the migrations.
    "DapperRetiredReceptorTableTests.cs",
    // The pass against running workers.
    "DapperSchemaAgainstRunningWorkersTests.cs",
    // What the initializer counts as current, and the start it runs on a current schema.
    "DapperSchemaCurrencyTests.cs",
    // A rollback run before the pass, under the schema lock.
    "DapperSchemaRollbackTests.cs",
    // Registration and the startup that runs the pass.
    "DapperSchemaStartupTests.cs",
    // The Assess verdict, read off the ledger the pass writes.
    "DapperStartupAssessorTests.cs",
    // The reversal the pass records in its ledger for each library migration.
    "DapperStreamOrderSwitchTests.cs",
    // The pass itself in a schema named by a reserved word or with special characters; the template is built for the
    // default schema only.
    "DapperUnusualSchemaNameTests.cs",
    // The work coordinator on a schema the host names; the template is built for the default schema only.
    "DapperWorkCoordinatorNamedSchemaTests.cs",
    // A shipped migration renumbered, applied by the pass under its old and new names.
    "MigrationFileRenameTests.cs",
    // Migration 063's data effects, applied by the pass to seeded rows.
    "NormalizeClrTypeNamesMigrationTests.cs",
    // The ledger's normalized migration hashes.
    "NormalizedMigrationHashTests.cs",
    // The initializer's branches.
    "PostgresSchemaInitializerBranchTests.cs",
    // The initializer's branches the other suites miss.
    "PostgresSchemaInitializerCoverageTests.cs",
    // The initializer with perspective schema SQL.
    "PostgresSchemaInitializerTests.cs",
    // How the pass classifies a changed perspective table.
    "PostgresSchemaInitializerTypeCompareTests.cs",
    // Migration data repair applied by the pass to rows older builds wrote.
    "RemoveRewindLifecycleEventsMigrationTests.cs",
  ];

  [GeneratedRegex(@"\bPerTestDatabaseFactory\.CreateAsync\(")]
  private static partial Regex _createsAFreshDatabase();

  [GeneratedRegex(@"\bnew PostgresSchemaInitializer\(")]
  private static partial Regex _runsTheInitializer();

  [GeneratedRegex(@"\bDapperSchemaTemplate\.CreateDatabaseAsync\(")]
  private static partial Regex _copiesTheTemplate();

  /// <summary>The ways the base class applied the schema itself: the schema builder, the migrations folder, the segmenter.</summary>
  [GeneratedRegex(@"\bBuildInfrastructureSchema\(|""Migrations""|\bMigrationBatchRegions\.Segment\(|\bRetiredReceptorTable\.")]
  private static partial Regex _migrates();

  [GeneratedRegex(@"CREATE DATABASE|\bPerTestDatabaseFactory\.CreateAsync\(")]
  private static partial Regex _createsAnEmptyDatabase();

  [Test]
  public async Task TheBaseClass_CopiesTheTemplateAndNeverMigratesForItselfAsync() {
    var baseClass = ProjectSources.All().Single(source => source.Path == "PostgresTestBase.cs").Text;

    await Assert.That(_copiesTheTemplate().IsMatch(baseClass)).IsTrue()
      .Because("every base-class test starts from a copy of the migrated template");
    await Assert.That(_migrates().IsMatch(baseClass)).IsFalse()
      .Because("a copy of the template is already migrated; migrating per test is the cost #2725 removed");
    await Assert.That(_createsAnEmptyDatabase().IsMatch(baseClass)).IsFalse()
      .Because("an empty database would have to be migrated, test by test");
  }

  private static List<string> _migratingFromScratch() => [.. ProjectSources.All()
    .Where(source => _createsAFreshDatabase().IsMatch(source.Text) && _runsTheInitializer().IsMatch(source.Text))
    .Select(source => source.Path)];

  /// <summary>
  /// #3174: a fixture that only needs the migrated schema copies the template through <see cref="PostgresTestBase"/>,
  /// whose setup runs under the setup guard, instead of migrating an empty database in its setup hook.
  /// </summary>
  [Test]
  public async Task NoFixture_MigratesAFreshDatabaseWithoutAReasonAsync() {
    var found = _migratingFromScratch();

    await Assert.That(found).Contains("PostgresSchemaInitializerTests.cs")
      .Because("the scan must find a fixture that migrates from scratch on purpose, or an empty answer proves nothing");

    var offenders = found.Except(_migrateFromScratchOnPurpose, StringComparer.Ordinal).ToList();
    await Assert.That(offenders).IsEmpty()
      .Because("these migrate an empty database in their setup on the test's own timeouts; derive from PostgresTestBase, "
        + $"which copies the migrated template under the setup guard: {string.Join(", ", offenders)}");
  }

  [Test]
  public async Task TheListOfFixturesMigratingFromScratch_OnlyShrinksAsync() {
    var found = _migratingFromScratch();

    var moved = _migrateFromScratchOnPurpose.Except(found, StringComparer.Ordinal).ToList();
    await Assert.That(moved).IsEmpty()
      .Because($"these no longer migrate from scratch, so take them off the list: {string.Join(", ", moved)}");
  }
}

/// <summary>
/// A base-class test's database is a copy of the run's current template: it carries the marker the template was built
/// with, which no database migrated on its own has (#2725).
/// </summary>
[Category("Integration")]
public class BaseClassDatabaseOriginTests : PostgresTestBase {
  [Test]
  public async Task ABaseClassTestsDatabase_IsACopyOfTheCurrentTemplateAsync() {
    await using var connection = new Npgsql.NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var marker = new Npgsql.NpgsqlCommand("SELECT obj_description('public'::regnamespace, 'pg_namespace')", connection);

    await Assert.That((string?)await marker.ExecuteScalarAsync())
      .IsEqualTo(DapperSchemaTemplate.MarkerFor(DapperSchemaTemplate.Fingerprint))
      .Because("the database has to come from the template built for this run's schema, not a migration of its own");
  }
}
