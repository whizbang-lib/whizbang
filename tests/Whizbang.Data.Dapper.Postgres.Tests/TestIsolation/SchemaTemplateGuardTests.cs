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
/// What a scan of the source cannot see, <c>BaseClassDatabaseOriginTests</c> reads off a live test database: it carries
/// the marker only a copy of the current template has.
/// </para>
/// </remarks>
[Category("Integration")]
public partial class SchemaTemplateGuardTests {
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
