// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.Dapper.Postgres.Tests.TestIsolation;

/// <summary>
/// A fixture creates its scratch database through <c>PerTestDatabaseFactory</c> rather than issuing its own
/// <c>CREATE DATABASE</c> (#2725), as in the EF Core project (#1940, #1941).
/// </summary>
/// <remarks>
/// With every test of the project running in parallel, dozens of databases are created and dropped against one container
/// at once. The factory retries the contention that produces (55006, a template being read by another creator) and runs
/// its statements under the setup timeouts; a fixture's own statement fails its test before an assertion has run.
/// </remarks>
[Category("Integration")]
public partial class ScratchDatabaseLifecycleGuardTests {
  /// <summary>Fixtures that issue their own <c>CREATE DATABASE</c> on purpose, relative to the project, in ordinal order.</summary>
  private static readonly string[] _createTheirOwnOnPurpose = [
    // Creates the database named by the container's per-test connection string, the API under test; the factory names its own.
    "Containers/SharedPostgresContainerIntegrationTests.cs",
  ];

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
}
