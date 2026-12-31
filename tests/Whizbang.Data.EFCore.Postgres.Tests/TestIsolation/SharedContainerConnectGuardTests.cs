// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.StartupParity;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// How busy the shared test server is decides how long a test's setup takes, not whether it succeeds (#3463).
/// </summary>
/// <remarks>
/// <para>
/// Npgsql bounds a whole open (socket, startup, authentication and the type load) by its connect timeout, 15 seconds
/// by default. Beside other shards' load the shared server took longer than that to answer a fresh database's first
/// open, and fixtures failed in their <c>[Before(Test)]</c> with "The operation has timed out" before any of their
/// code ran. <see cref="PerTestDatabaseFactory.ForSetup"/> guarded the few fixtures that used it; every other
/// fixture builds its connection string from <see cref="SharedPostgresContainer.ConnectionString"/>, so the guard
/// lives there, and a fixture gets it without having to remember it.
/// </para>
/// <para>
/// The command timeout is left alone: a query a test makes of the code under test keeps Npgsql's default.
/// </para>
/// </remarks>
[Category("Integration")]
[Category("Shard1")]
public class SharedContainerConnectGuardTests {
  [Test]
  public async Task TheSharedConnectionString_OpensUnderTheSetupHangGuard_NotNpgsqlsDefaultAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var shared = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString);

    await Assert.That(shared.Timeout).IsEqualTo(PerTestDatabaseFactory.SETUP_STATEMENT_GUARD_SECONDS)
      .Because("opening a connection is setup, and a loaded server answered a fresh database's first open in more than Npgsql's 15 seconds");
  }

  [Test]
  public async Task TheSharedConnectionString_KeepsTheDefaultCommandTimeout_ForTheCodeUnderTestAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var shared = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString);

    await Assert.That(shared.CommandTimeout).IsEqualTo(new NpgsqlConnectionStringBuilder().CommandTimeout)
      .Because("only the open is setup; how long a query of the code under test may run stays Npgsql's default");
  }

  /// <summary>
  /// The cold-boot journeys run the real, full migration on a database nobody has migrated, the same work as a
  /// startup parity scenario; under load it took more than the two minutes they were given, so they take the same
  /// hang guard.
  /// </summary>
  [Test]
  public async Task EveryColdBootJourney_IsBoundedByTheFullSchemaStartHangGuardAsync() {
    var bounds = typeof(ColdBootJourneyE2ETests)
      .GetMethods(BindingFlags.Public | BindingFlags.Instance)
      .Where(m => m.GetCustomAttribute<TestAttribute>() is not null)
      .Select(m => (m.Name, Timeout: m.GetCustomAttribute<TimeoutAttribute>()?.Timeout))
      .ToList();

    await Assert.That(bounds).IsNotEmpty();
    await Assert.That(bounds.Where(b => b.Timeout != TimeSpan.FromMilliseconds(StartupParityHangGuard.MILLISECONDS)).Select(b => b.Name))
      .IsEmpty()
      .Because("a full schema start's duration is the shared server's load; its limit is a hang guard, never the judge");
  }
}
