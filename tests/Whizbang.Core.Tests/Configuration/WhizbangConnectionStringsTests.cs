// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;

#pragma warning disable CA1707 // Test method names use underscores by convention

namespace Whizbang.Core.Tests.Configuration;

/// <summary>
/// One resolver for every framework connection (#2917): each role resolves in the same order (explicit option, the
/// role's own suffix, <c>-direct</c> for a role that bypasses a transaction pooler, the key, the DbContext fallback),
/// and a role never reads another role's suffix.
/// </summary>
public class WhizbangConnectionStringsTests {
  // Every suffix any role reads, plus -direct and the key itself: each step below proves the role skips the rest.
  private static readonly string[] _everyKey = ["db", "db-direct", "db-signal", "db-maintenance", "db-init", "db-readonly", "named"];

  private static IConfiguration _config(IEnumerable<string> names, params (string Key, string Value)[] extra) =>
    new ConfigurationBuilder()
      .AddInMemoryCollection(names.Select(n => new KeyValuePair<string, string?>($"ConnectionStrings:{n}", "Host=" + n))
        .Concat(extra.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value))))
      .Build();

  private static ConnectionStringRequest _request(ConnectionRole role, bool explicitName, bool explicitString, bool fallback) =>
    new(role, "db") {
      ExplicitName = explicitName ? "named" : null,
      ExplicitConnectionString = explicitString ? "Host=inline" : null,
      Fallback = fallback ? () => "Host=dbcontext" : null,
    };

  [Test]
  [Arguments(ConnectionRole.Pooled, null, false, false)]
  [Arguments(ConnectionRole.Signal, "-signal", true, true)]
  [Arguments(ConnectionRole.Coordination, null, false, false)]
  [Arguments(ConnectionRole.Probe, null, false, false)]
  [Arguments(ConnectionRole.Stamper, null, true, false)]
  [Arguments(ConnectionRole.Maintenance, "-maintenance", true, true)]
  [Arguments(ConnectionRole.Init, "-init", false, true)]
  [Arguments(ConnectionRole.Pinned, null, true, true)]
  [Arguments(ConnectionRole.ReadOnly, "-readonly", false, false)]
  public async Task EachRole_HasItsSuffixDirectStepAndSessionNeedAsync(
      ConnectionRole role, string? suffix, bool readsDirect, bool needsSession) {
    await Assert.That(ConnectionRoles.SuffixOf(role)).IsEqualTo(suffix);
    await Assert.That(ConnectionRoles.ReadsDirectKey(role)).IsEqualTo(readsDirect);
    await Assert.That(ConnectionRoles.NeedsSession(role)).IsEqualTo(needsSession);
  }

  [Test]
  public async Task AnUnknownRole_HasNoSuffixNoDirectStepAndNoSessionAsync() {
    const ConnectionRole unknown = (ConnectionRole)99;
    await Assert.That(ConnectionRoles.SuffixOf(unknown)).IsNull();
    await Assert.That(ConnectionRoles.ReadsDirectKey(unknown)).IsFalse();
    await Assert.That(ConnectionRoles.NeedsSession(unknown)).IsFalse();
  }

  /// <summary>
  /// Every role at every step: with everything configured the explicit name wins; removing one step at a time walks
  /// the order down to the fallback and then to nothing.
  /// </summary>
  [Test]
  [Arguments(ConnectionRole.Pooled)]
  [Arguments(ConnectionRole.Signal)]
  [Arguments(ConnectionRole.Coordination)]
  [Arguments(ConnectionRole.Probe)]
  [Arguments(ConnectionRole.Maintenance)]
  [Arguments(ConnectionRole.Init)]
  [Arguments(ConnectionRole.Pinned)]
  [Arguments(ConnectionRole.ReadOnly)]
  [Arguments(ConnectionRole.Stamper)]
  public async Task EachRole_ResolvesAtEachStepOfTheOrderAsync(ConnectionRole role) {
    var configured = _everyKey.ToList();

    var step = WhizbangConnectionStrings.Resolve(_config(configured), _request(role, true, true, true));
    await Assert.That(step.Source).IsEqualTo(ConnectionStringSource.ExplicitName);
    await Assert.That(step.ConnectionString).IsEqualTo("Host=named");
    await Assert.That(step.Name).IsEqualTo("named");
    await Assert.That(step.IsRoleSpecific).IsTrue();

    step = WhizbangConnectionStrings.Resolve(_config(configured), _request(role, false, true, true));
    await Assert.That(step.Source).IsEqualTo(ConnectionStringSource.ExplicitOption);
    await Assert.That(step.ConnectionString).IsEqualTo("Host=inline");
    await Assert.That(step.Name).IsNull();
    await Assert.That(step.IsRoleSpecific).IsTrue();

    if (ConnectionRoles.SuffixOf(role) is { } suffix) {
      step = WhizbangConnectionStrings.Resolve(_config(configured), _request(role, false, false, true));
      await Assert.That(step.Source).IsEqualTo(ConnectionStringSource.RoleSuffix);
      await Assert.That(step.ConnectionString).IsEqualTo("Host=db" + suffix);
      await Assert.That(step.Name).IsEqualTo("db" + suffix);
      await Assert.That(step.IsRoleSpecific).IsTrue();
      configured.Remove("db" + suffix);
    }

    if (ConnectionRoles.ReadsDirectKey(role)) {
      step = WhizbangConnectionStrings.Resolve(_config(configured), _request(role, false, false, true));
      await Assert.That(step.Source).IsEqualTo(ConnectionStringSource.DirectKey);
      await Assert.That(step.ConnectionString).IsEqualTo("Host=db-direct");
      await Assert.That(step.Name).IsEqualTo("db-direct");
      await Assert.That(step.IsRoleSpecific).IsFalse();
      configured.Remove("db-direct");
    }

    step = WhizbangConnectionStrings.Resolve(_config(configured), _request(role, false, false, true));
    await Assert.That(step.Source).IsEqualTo(ConnectionStringSource.Key);
    await Assert.That(step.ConnectionString).IsEqualTo("Host=db");
    await Assert.That(step.Name).IsEqualTo("db");
    await Assert.That(step.Key).IsEqualTo("db");
    await Assert.That(step.IsRoleSpecific).IsFalse();
    configured.Remove("db");

    // Only the other roles' suffixes (and, for a role that does not read it, -direct) are left: none of them is read.
    step = WhizbangConnectionStrings.Resolve(_config(configured), _request(role, false, false, true));
    await Assert.That(step.Source).IsEqualTo(ConnectionStringSource.DbContextFallback);
    await Assert.That(step.ConnectionString).IsEqualTo("Host=dbcontext");
    await Assert.That(step.Name).IsNull();

    step = WhizbangConnectionStrings.Resolve(_config(configured), _request(role, false, false, false));
    await Assert.That(step.Source).IsEqualTo(ConnectionStringSource.None);
    await Assert.That(step.ConnectionString).IsNull();
    await Assert.That(step.Name).IsNull();
    await Assert.That(step.Key).IsEqualTo("db");
  }

  /// <summary>An explicit name that names nothing configured falls through to the inline string, then the order.</summary>
  [Test]
  public async Task AnExplicitNameThatNamesNothing_FallsThroughAsync() {
    var config = _config(["db"]);
    var request = new ConnectionStringRequest(ConnectionRole.Pinned, "db") { ExplicitName = "missing" };

    var resolved = WhizbangConnectionStrings.Resolve(config, request);
    await Assert.That(resolved.Source).IsEqualTo(ConnectionStringSource.Key);

    resolved = WhizbangConnectionStrings.Resolve(config, request with { ExplicitConnectionString = "Host=inline" });
    await Assert.That(resolved.Source).IsEqualTo(ConnectionStringSource.ExplicitOption);
  }

  /// <summary>A key present with a blank value holds no connection string (#1660), at every step.</summary>
  [Test]
  [Arguments("")]
  [Arguments("   ")]
  public async Task BlankValues_AreSkippedAtEveryStepAsync(string blank) {
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:named"] = blank,
      ["ConnectionStrings:db-signal"] = blank,
      ["ConnectionStrings:db-direct"] = blank,
      ["ConnectionStrings:db"] = blank,
    }).Build();
    var request = new ConnectionStringRequest(ConnectionRole.Signal, "db") {
      ExplicitName = "named",
      ExplicitConnectionString = blank,
      Fallback = () => blank,
    };

    var resolved = WhizbangConnectionStrings.Resolve(config, request);

    await Assert.That(resolved.Source).IsEqualTo(ConnectionStringSource.None);
    await Assert.That(resolved.ConnectionString).IsNull();
  }

  [Test]
  public async Task NoKeyAndNoConfiguration_ReachOnlyTheExplicitOptionsAndTheFallbackAsync() {
    var noKey = WhizbangConnectionStrings.Resolve(_config(_everyKey),
      new ConnectionStringRequest(ConnectionRole.Signal, null) { Fallback = () => "Host=dbcontext" });
    await Assert.That(noKey.Source).IsEqualTo(ConnectionStringSource.DbContextFallback);
    await Assert.That(noKey.Key).IsNull();

    var noConfig = WhizbangConnectionStrings.Resolve(null,
      new ConnectionStringRequest(ConnectionRole.Signal, "db") { ExplicitName = "named" });
    await Assert.That(noConfig.Source).IsEqualTo(ConnectionStringSource.None);
    await Assert.That(noConfig.Key).IsEqualTo("db");
  }

  [Test]
  public async Task TheLegacyKey_IsReadWhileNothingIsConfiguredUnderTheKeyAsync() {
    var request = new ConnectionStringRequest(ConnectionRole.Stamper, "db") { LegacyKey = "orders-db" };

    var legacyOnly = WhizbangConnectionStrings.Resolve(_config(["orders-db", "orders-db-direct"]), request);
    await Assert.That(legacyOnly.Source).IsEqualTo(ConnectionStringSource.DirectKey);
    await Assert.That(legacyOnly.Name).IsEqualTo("orders-db-direct");
    await Assert.That(legacyOnly.Key).IsEqualTo("orders-db");

    var both = WhizbangConnectionStrings.Resolve(_config(["db", "orders-db-direct"]), request);
    await Assert.That(both.Name).IsEqualTo("db");
    await Assert.That(both.Key).IsEqualTo("db");
  }

  /// <summary>A key configured only under a role's new suffix still counts as the database being configured.</summary>
  [Test]
  [Arguments("db-signal")]
  [Arguments("db-maintenance")]
  [Arguments("db-readonly")]
  public async Task ARoleSuffix_CountsAsTheKeyBeingConfiguredAsync(string configured) {
    var request = new ConnectionStringRequest(ConnectionRole.Pooled, "db") { LegacyKey = "orders-db" };

    var resolved = WhizbangConnectionStrings.Resolve(_config([configured, "orders-db"]), request);

    await Assert.That(resolved.Key).IsEqualTo("db");
  }

  [Test]
  public async Task ArgumentsAreCheckedAsync() {
    await Assert.That(() => WhizbangConnectionStrings.Resolve(null, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangConnectionStrings.IsMarkedTransactionPooler(null, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  [Arguments("true", true)]
  [Arguments("True", true)]
  [Arguments("false", false)]
  [Arguments("yes", false)]
  [Arguments(null, false)]
  public async Task TheTransactionPoolerMarker_IsReadPerConnectionAsync(string? value, bool expected) {
    var config = _config([], ("Whizbang:Postgres:db:TransactionPooler", value!));

    await Assert.That(WhizbangConnectionStrings.IsMarkedTransactionPooler(config, "db")).IsEqualTo(expected);
    await Assert.That(WhizbangConnectionStrings.IsMarkedTransactionPooler(config, "db-direct")).IsFalse();
    await Assert.That(WhizbangConnectionStrings.IsMarkedTransactionPooler(null, "db")).IsFalse();
  }

  /// <summary>
  /// A session role that lands on a string marked as behind a transaction pooler warns once per configuration and
  /// role, however many times it resolves; the warning names the role, the entry and what to configure.
  /// </summary>
  [Test]
  [Arguments(ConnectionRole.Signal)]
  [Arguments(ConnectionRole.Maintenance)]
  [Arguments(ConnectionRole.Init)]
  [Arguments(ConnectionRole.Pinned)]
  public async Task ASessionRoleBehindAPooler_WarnsOnceAsync(ConnectionRole role) {
    var logged = new List<(LogLevel Level, string Message)>();
    var logger = new ListLogger(logged);
    var config = _config(["db"], ("Whizbang:Postgres:db:TransactionPooler", "true"));
    var request = new ConnectionStringRequest(role, "db");

    WhizbangConnectionStrings.Resolve(config, request, logger);
    WhizbangConnectionStrings.Resolve(config, request, logger);

    await Assert.That(logged).Count().IsEqualTo(1);
    await Assert.That(logged[0].Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(logged[0].Message).Contains(role.ToString())
      .And.Contains("ConnectionStrings:db")
      .And.Contains("Whizbang:Postgres:db:TransactionPooler");

    // Another host's configuration is its own startup: it warns again.
    var otherHost = _config(["db"], ("Whizbang:Postgres:db:TransactionPooler", "true"));
    WhizbangConnectionStrings.Resolve(otherHost, request, logger);
    await Assert.That(logged).Count().IsEqualTo(2);
  }

  /// <summary>An explicitly named entry with no database key behind it is still checked, and the warning names it.</summary>
  [Test]
  public async Task AnExplicitlyNamedPoolerEntry_WithNoKey_WarnsWithItsNameAsync() {
    var logged = new List<(LogLevel Level, string Message)>();
    var config = _config(["named"], ("Whizbang:Postgres:named:TransactionPooler", "true"));

    WhizbangConnectionStrings.Resolve(config,
      new ConnectionStringRequest(ConnectionRole.Pinned, null) { ExplicitName = "named" }, new ListLogger(logged));

    await Assert.That(logged).Count().IsEqualTo(1);
    await Assert.That(logged[0].Message).Contains("ConnectionStrings:named-direct");
  }

  [Test]
  [Arguments(ConnectionRole.Pooled)]
  [Arguments(ConnectionRole.Coordination)]
  [Arguments(ConnectionRole.Probe)]
  [Arguments(ConnectionRole.ReadOnly)]
  [Arguments(ConnectionRole.Stamper)]
  public async Task ARoleThatNeedsNoSession_DoesNotWarnBehindAPoolerAsync(ConnectionRole role) {
    var logged = new List<(LogLevel Level, string Message)>();
    var config = _config(["db"], ("Whizbang:Postgres:db:TransactionPooler", "true"));

    WhizbangConnectionStrings.Resolve(config, new ConnectionStringRequest(role, "db"), new ListLogger(logged));

    await Assert.That(logged).IsEmpty();
  }

  /// <summary>
  /// No warning without a marked entry: an unmarked string, a direct string, an inline string, the fallback, or no
  /// logger to say it to.
  /// </summary>
  [Test]
  public async Task ASessionRoleNotOnAMarkedEntry_DoesNotWarnAsync() {
    var logged = new List<(LogLevel Level, string Message)>();
    var logger = new ListLogger(logged);
    var marked = ("Whizbang:Postgres:db:TransactionPooler", "true");

    WhizbangConnectionStrings.Resolve(_config(["db"]), new ConnectionStringRequest(ConnectionRole.Signal, "db"), logger);
    WhizbangConnectionStrings.Resolve(_config(["db", "db-direct"], marked), new ConnectionStringRequest(ConnectionRole.Signal, "db"), logger);
    WhizbangConnectionStrings.Resolve(_config(["db"], marked),
      new ConnectionStringRequest(ConnectionRole.Signal, "db") { ExplicitConnectionString = "Host=inline" }, logger);
    WhizbangConnectionStrings.Resolve(_config([], marked),
      new ConnectionStringRequest(ConnectionRole.Signal, "db") { Fallback = () => "Host=dbcontext" }, logger);
    WhizbangConnectionStrings.Resolve(_config(["db"], marked), new ConnectionStringRequest(ConnectionRole.Signal, "db"), logger: null);

    await Assert.That(logged).IsEmpty();
  }

  private sealed class ListLogger(List<(LogLevel Level, string Message)> sink) : ILogger {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      sink.Add((logLevel, formatter(state, exception)));
  }
}
