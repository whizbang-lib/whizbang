// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

#pragma warning disable CA1707 // Test method names use underscores by convention

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2347: a connection that goes through a transaction-mode pooler says so with
/// <c>Whizbang:Postgres:&lt;connection&gt;:TransactionPooler</c>, and the driver then stops resetting the session
/// (<c>DISCARD ALL</c>) each time a connection returns to its pool: the pooler hands out a different server session
/// per transaction, so the reset only costs a statement. Off by default: against a direct server the reset is what
/// keeps one borrower's session state from leaking to the next.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresTransactionPooler.cs</code-under-test>
/// <docs>operations/configuration/configuration-reference#transaction-mode-poolers</docs>
[Category("Shard3")]
public class PostgresTransactionPoolerTests {
  private static IConfiguration _config(params (string Key, string Value)[] values) =>
    new ConfigurationBuilder()
      .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
      .Build();

  [Test]
  [Arguments("db")]
  [Arguments("reporting")]
  public async Task AConnectionMarkedAsBehindAPooler_StopsTheResetOnCloseAsync(string connection) {
    var config = _config(($"Whizbang:Postgres:{connection}:TransactionPooler", "true"));
    var builder = new NpgsqlConnectionStringBuilder("Host=pooler;Database=app");

    PostgresTransactionPooler.Apply(config, connection, builder);

    await Assert.That(PostgresTransactionPooler.IsConfigured(config, connection)).IsTrue();
    await Assert.That(builder.NoResetOnClose).IsTrue();
    await Assert.That(builder.MaxAutoPrepare).IsEqualTo(0).Because("auto-prepare stays off behind a pooler");
  }

  /// <summary>
  /// A client connection to a transaction-mode pooler holds no server backend between transactions, but opening one costs
  /// the pooler a login (an auth lookup on some managed poolers): one marked as behind a pooler stays open for
  /// <c>Whizbang:ConnectionLanes:PooledIdleLifetimeSeconds</c> (default 1800, not Npgsql's 300) and keeps
  /// <c>PooledMinPoolSize</c> warm (default 1), never more than the pool's maximum.
  /// </summary>
  [Test]
  public async Task AMarkedConnection_StaysOpenLongAndWarm_ByDefaultAsync() {
    var config = _config(("Whizbang:Postgres:db:TransactionPooler", "true"));
    var builder = new NpgsqlConnectionStringBuilder("Host=pooler;Database=app");

    PostgresTransactionPooler.Apply(config, "db", builder);

    await Assert.That(builder.ConnectionIdleLifetime).IsEqualTo(1800);
    await Assert.That(builder.MinPoolSize).IsEqualTo(1);
    await Assert.That(builder.ConnectionLifetime).IsEqualTo(0).Because("no lifetime churn unless the operator sets one");
  }

  [Test]
  public async Task AMarkedConnection_TakesItsLifetimeAndWarmthFromConfiguration_CappedAtTheMaximumAsync() {
    var config = _config(("Whizbang:Postgres:db:TransactionPooler", "true"),
      ("Whizbang:ConnectionLanes:PooledIdleLifetimeSeconds", "3600"), ("Whizbang:ConnectionLanes:PooledMinPoolSize", "4"));
    var builder = new NpgsqlConnectionStringBuilder("Host=pooler;Database=app;Maximum Pool Size=2");

    PostgresTransactionPooler.Apply(config, "db", builder);

    await Assert.That(builder.ConnectionIdleLifetime).IsEqualTo(3600);
    await Assert.That(builder.MinPoolSize).IsEqualTo(2).Because("a pool never keeps more warm than it may hold");
  }

  /// <summary>Values the connection string sets itself win over the defaults.</summary>
  [Test]
  public async Task AMarkedConnection_KeepsTheLifetimeAndWarmthItsStringSetsAsync() {
    var config = _config(("Whizbang:Postgres:db:TransactionPooler", "true"));
    var builder = new NpgsqlConnectionStringBuilder("Host=pooler;Database=app;Connection Idle Lifetime=120;Minimum Pool Size=0;Connection Lifetime=600");

    PostgresTransactionPooler.Apply(config, "db", builder);

    await Assert.That(builder.ConnectionIdleLifetime).IsEqualTo(120);
    await Assert.That(builder.MinPoolSize).IsEqualTo(0);
    await Assert.That(builder.ConnectionLifetime).IsEqualTo(600);
  }

  /// <summary>Unreadable values keep the defaults.</summary>
  [Test]
  public async Task UnreadableSettings_KeepTheDefaultsAsync() {
    var config = _config(("Whizbang:Postgres:db:TransactionPooler", "true"),
      ("Whizbang:ConnectionLanes:PooledIdleLifetimeSeconds", "long"), ("Whizbang:ConnectionLanes:PooledMinPoolSize", "some"));
    var builder = new NpgsqlConnectionStringBuilder("Host=pooler;Database=app");

    PostgresTransactionPooler.Apply(config, "db", builder);

    await Assert.That(builder.ConnectionIdleLifetime).IsEqualTo(1800);
    await Assert.That(builder.MinPoolSize).IsEqualTo(1);
  }

  /// <summary>The default: unset, false, unreadable, another connection's key or no configuration resets as Npgsql does.</summary>
  [Test]
  [Arguments(null)]
  [Arguments("false")]
  [Arguments("sometimes")]
  public async Task WithoutTheKey_TheSessionIsResetAsBeforeAsync(string? value) {
    var config = value is null
      ? _config(("Whizbang:Postgres:other:TransactionPooler", "true"))
      : _config(("Whizbang:Postgres:db:TransactionPooler", value));
    var builder = new NpgsqlConnectionStringBuilder("Host=db;Database=app");

    PostgresTransactionPooler.Apply(config, "db", builder);
    PostgresTransactionPooler.Apply(null, "db", builder);

    await Assert.That(PostgresTransactionPooler.IsConfigured(config, "db")).IsFalse();
    await Assert.That(PostgresTransactionPooler.IsConfigured(null, "db")).IsFalse();
    await Assert.That(builder.NoResetOnClose).IsFalse();
    await Assert.That(builder.ConnectionIdleLifetime).IsEqualTo(300).Because("a direct connection is a server backend: it idles out as before");
    await Assert.That(builder.MinPoolSize).IsEqualTo(0);
  }

  [Test]
  public async Task Apply_RefusesNoBuilderAsync() =>
    await Assert.That(() => PostgresTransactionPooler.Apply(null, "db", null!)).Throws<ArgumentNullException>();
}
