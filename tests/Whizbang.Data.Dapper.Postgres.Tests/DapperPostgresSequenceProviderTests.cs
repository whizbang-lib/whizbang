// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Sequencing;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Contracts;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Integration tests for DapperPostgresSequenceProvider using PostgreSQL.
/// Inherits all contract tests from SequenceProviderContractTests.
/// Each test gets its own isolated PostgreSQL container for parallel execution.
/// </summary>
[InheritsTests]
public sealed class DapperPostgresSequenceProviderTests : SequenceProviderContractTests {
  private TestFixture _testBase = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    _testBase = new TestFixture();
    await _testBase.SetupAsync();
  }

  [After(Test)]
  public async Task CleanupAsync() {
    if (_testBase != null) {
      await _testBase.TeardownAsync();
    }
  }

  protected override ISequenceProvider CreateProvider() {
    // #3136: an executor that fails every call, so a statement that still reached it fails here, not in a native service.
    // #3175: the contract's concurrent calls outnumber the test's connections, so most of them wait for one, and Npgsql
    // bounds that wait, and each open, by its connect timeout: a test about ordering failed on how busy the server was.
    // Nothing here is about how long a connection takes, so there is no such bound; the test's timeout names a hang.
    return new DapperPostgresSequenceProvider(new PostgresConnectionFactory(
      new NpgsqlConnectionStringBuilder(_testBase.ConnectionString) { Timeout = 0 }.ConnectionString));
  }

  /// <summary>
  /// #3175: a hundred concurrent calls run on the connections budgeted for one test. They used to open a connection
  /// each, a hundred at once against a container every test process on the machine shares.
  /// </summary>
  [Test]
  public async Task AHundredConcurrentCalls_StayWithinTheTestsConnectionBudgetAsync(CancellationToken cancellationToken) {
    var provider = CreateProvider();

    var sequences = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => provider.GetNextAsync("budget", cancellationToken)));

    await using var admin = new NpgsqlConnection(SharedPostgresContainer.ConnectionString);
    await admin.OpenAsync(cancellationToken);
    await using var count = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = @database", admin);
    count.Parameters.AddWithValue("database", new NpgsqlConnectionStringBuilder(_testBase.ConnectionString).Database!);
    var connections = (long)(await count.ExecuteScalarAsync(cancellationToken))!;

    await Assert.That(sequences.Order()).IsEquivalentTo(Enumerable.Range(0, 100).Select(i => (long)i));
    await Assert.That(connections).IsGreaterThan(1L).Because("positive control: the calls ran on connections of their own, still pooled");
    await Assert.That(connections).IsLessThanOrEqualTo(PostgresContainerLimit.CONNECTIONS_PER_TEST)
      .Because("the project's parallel limit is sized to this many connections per running test");
  }

  private sealed class TestFixture : PostgresTestBase {
    /// <summary>The connection string of the test's own database.</summary>
    public new string ConnectionString => base.ConnectionString;
  }
}
