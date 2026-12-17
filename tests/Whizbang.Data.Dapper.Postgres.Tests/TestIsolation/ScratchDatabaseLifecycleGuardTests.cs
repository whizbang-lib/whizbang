// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.Dapper.Postgres.Tests.TestIsolation;

/// <summary>
/// A fixture creates and drops its scratch database through <c>PerTestDatabaseFactory</c> rather than issuing its own
/// <c>CREATE DATABASE</c> (#2725) or <c>DROP DATABASE</c> (#3174), as in the EF Core project (#1940, #1941).
/// </summary>
/// <remarks>
/// <para>
/// With every test of the project running in parallel, dozens of databases are created and dropped against one container
/// at once. The factory retries the contention that produces (55006, a template being read by another creator) and runs
/// its statements under the setup timeouts; a fixture's own statement fails its test before an assertion has run.
/// </para>
/// <para>
/// A drop waits on the whole server: since PostgreSQL 15 it waits for every backend to accept a barrier, and it forces a
/// checkpoint, so on a busy container it takes as long as the slowest session in any database. On the build server that
/// saw #3174, three of one fixture's own drops sat waiting on another session's backend at once. A fixture's own drop
/// runs on Npgsql's default timeouts and fails the test that just passed; <c>PerTestDatabaseFactory.DropAsync</c> waits
/// out the load under the setup guard, retries the contention and never fails a test for tidying up.
/// </para>
/// </remarks>
[Category("Integration")]
public partial class ScratchDatabaseLifecycleGuardTests {
  /// <summary>Fixtures that issue their own <c>CREATE DATABASE</c> on purpose, relative to the project, in ordinal order.</summary>
  private static readonly string[] _createTheirOwnOnPurpose = [
    // Creates the database named by the container's per-test connection string, the API under test; the factory names its own.
    "Containers/SharedPostgresContainerIntegrationTests.cs",
  ];

  /// <summary>Fixtures and helpers that issue their own <c>DROP DATABASE</c> on purpose, relative to the project, in ordinal order.</summary>
  private static readonly string[] _dropTheirOwnOnPurpose = [
    // Drops the database it created by the container's per-test connection string, the API under test; the factory never named it.
    "Containers/SharedPostgresContainerIntegrationTests.cs",
    // The template helper drops a scratch build it abandoned, on its own unpooled setup connection under the setup guard.
    "DapperSchemaTemplate.cs",
  ];

  /// <summary>A <c>DROP DATABASE</c> the fixture runs itself: an interpolated statement naming the database.</summary>
  [GeneratedRegex(@"\$""DROP DATABASE ")]
  private static partial Regex _dropsADatabase();

  /// <summary>A <c>CREATE DATABASE</c> the fixture runs itself: an interpolated statement naming the database.</summary>
  [GeneratedRegex(@"\$""CREATE DATABASE ")]
  private static partial Regex _createsADatabase();

  private static List<string> _fixturesThatCreateTheirOwnDatabase() => [.. ProjectSources.All()
    .Where(source => _createsADatabase().IsMatch(source.Text))
    .Select(source => source.Path)];

  [Test]
  public async Task EveryFixtureCreatesItsScratchDatabaseThroughTheFactoryAsync() {
    var found = _fixturesThatCreateTheirOwnDatabase();

    await Assert.That(found).Contains("Containers/SharedPostgresContainerIntegrationTests.cs")
      .Because("the scan must find the statement the container fixture issues on purpose, or an empty answer proves nothing");

    var offenders = found.Except(_createTheirOwnOnPurpose, StringComparer.Ordinal).ToList();
    await Assert.That(offenders).IsEmpty()
      .Because("these issue their own CREATE DATABASE, which fails outright on the contention a parallel run produces; "
        + $"create the database with PerTestDatabaseFactory: {string.Join(", ", offenders)}");
  }

  [Test]
  public async Task TheListOfFixturesCreatingTheirOwn_OnlyShrinksAsync() {
    var found = _fixturesThatCreateTheirOwnDatabase();

    var moved = _createTheirOwnOnPurpose.Except(found, StringComparer.Ordinal).ToList();
    await Assert.That(moved).IsEmpty()
      .Because($"these no longer issue their own CREATE DATABASE, so take them off the list: {string.Join(", ", moved)}");
  }

  private static List<string> _fixturesThatDropTheirOwnDatabase() => [.. ProjectSources.All()
    .Where(source => _dropsADatabase().IsMatch(source.Text))
    .Select(source => source.Path)];

  /// <summary>
  /// #3174: a fixture drops its database with <c>PerTestDatabaseFactory.DropAsync</c>, which waits out a busy server and
  /// never fails a test for tidying up.
  /// </summary>
  [Test]
  public async Task EveryFixtureDropsItsScratchDatabaseThroughTheFactoryAsync() {
    var found = _fixturesThatDropTheirOwnDatabase();

    await Assert.That(found).Contains("DapperSchemaTemplate.cs")
      .Because("the scan must find the drop the template helper issues on purpose, or an empty answer proves nothing");

    var offenders = found.Except(_dropTheirOwnOnPurpose, StringComparer.Ordinal).ToList();
    await Assert.That(offenders).IsEmpty()
      .Because("these issue their own DROP DATABASE on Npgsql's default timeouts, which a busy shared container outlasts, "
        + $"failing a test that passed; drop the database with PerTestDatabaseFactory.DropAsync: {string.Join(", ", offenders)}");
  }

  [Test]
  public async Task TheListOfFixturesDroppingTheirOwn_OnlyShrinksAsync() {
    var found = _fixturesThatDropTheirOwnDatabase();

    var moved = _dropTheirOwnOnPurpose.Except(found, StringComparer.Ordinal).ToList();
    await Assert.That(moved).IsEmpty()
      .Because($"these no longer issue their own DROP DATABASE, so take them off the list: {string.Join(", ", moved)}");
  }
}
