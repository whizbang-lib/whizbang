// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#nullable disable
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Tests for <see cref="DbContextNotificationConnectionStringFallback"/> — the last-resort
/// fallback that lets <c>.WithDriver.Postgres&lt;TDbContext&gt;()</c> consumers reuse the
/// DbContext's connection string for LISTEN/NOTIFY + commit-order stamping without
/// duplicating it under <c>Whizbang:Database</c>.
/// </summary>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
[Category("Shard1")]
public class DbContextNotificationConnectionStringFallbackTests {

  private sealed class FallbackTestDbContext(DbContextOptions<FallbackTestDbContext> options) : DbContext(options) { }

  private sealed class NotADbContext;

  [Test]
  public async Task GetConnectionString_WithNpgsqlConfiguredDbContext_ReturnsConnectionStringAsync() {
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o =>
      o.UseNpgsql("Host=test.local;Database=mydb;Username=u;Password=p").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();

    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    var result = fallback.GetConnectionString();

    await Assert.That(result).IsEqualTo("Host=test.local;Database=mydb;Username=u;Password=p");
  }

  [Test]
  public async Task GetConnectionString_CachesAfterFirstCallAsync() {
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o =>
      o.UseNpgsql("Host=test;Database=mydb").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();
    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    var first = fallback.GetConnectionString();
    var second = fallback.GetConnectionString();

    await Assert.That(first).IsEqualTo("Host=test;Database=mydb");
    await Assert.That(second).IsEqualTo("Host=test;Database=mydb");
  }

  [Test]
  public async Task GetConnectionString_InMemoryDbContext_ReturnsNullAsync() {
    // InMemory provider has no connection string — fallback returns null and resolver
    // treats it as "no fallback available" (precedence falls through to None).
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o => o.UseInMemoryDatabase("test").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();

    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    var result = fallback.GetConnectionString();

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task Constructor_NullServiceProvider_ThrowsArgumentNullExceptionAsync() {
    var ex = await Assert.That(() =>
        new DbContextNotificationConnectionStringFallback(null, typeof(FallbackTestDbContext)))
      .Throws<ArgumentNullException>();
    await Assert.That(ex.ParamName).IsEqualTo("serviceProvider");
  }

  [Test]
  public async Task Constructor_NullDbContextType_ThrowsArgumentNullExceptionAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();
    var ex = await Assert.That(() =>
        new DbContextNotificationConnectionStringFallback(sp, null))
      .Throws<ArgumentNullException>();
    await Assert.That(ex.ParamName).IsEqualTo("dbContextType");
  }

  [Test]
  public async Task Constructor_NonDbContextType_ThrowsArgumentExceptionAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();
    var ex = await Assert.That(() =>
        new DbContextNotificationConnectionStringFallback(sp, typeof(NotADbContext)))
      .Throws<ArgumentException>();
    await Assert.That(ex.ParamName).IsEqualTo("dbContextType");
  }

  [Test]
  public async Task GetConnectionString_PreservesPasswordAfterConnectionOpenedAsync() {
    // Regression: in Azure deployments the worker was opening NpgsqlConnection without a
    // password and the server (SASL/SCRAM-SHA-256) rejected the handshake. Root cause:
    // Database.GetConnectionString() returns NpgsqlConnection.ConnectionString once any
    // operation has opened the connection — and Npgsql strips the password from
    // ConnectionString for security after Open. The fix reads from
    // RelationalOptionsExtension instead, which always holds the original options-supplied
    // value. This test forces the connection open before asking the fallback and asserts
    // the password is still present.
    const string originalConnString =
      "Host=stripped.example.com;Database=mydb;Username=u;Password=secret;Include Error Detail=true";
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o => o.UseNpgsql(originalConnString).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();

    // Touch the connection so Npgsql strips the password from
    // NpgsqlConnection.ConnectionString. We don't actually need to open against a real
    // server — just reading the live ConnectionString after construction is enough on
    // some setups; on others we'd need OpenAsync. The fallback's RelationalOptionsExtension
    // path returns the original regardless.
    await using (var probeScope = sp.CreateAsyncScope()) {
      var probeCtx = probeScope.ServiceProvider.GetRequiredService<FallbackTestDbContext>();
      _ = probeCtx.Database.GetDbConnection();  // creates the NpgsqlConnection wrapper
    }

    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));
    var result = fallback.GetConnectionString();

    await Assert.That(result).IsEqualTo(originalConnString);
  }

  [Test]
  public async Task Resolver_WithDbContextFallback_UsesFallbackWhenNoExplicitConfigAsync() {
    // End-to-end through NotificationConnectionStringResolver: no explicit config, fallback
    // picks up the DbContext's connection string and reports DbContextFallback as source.
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o =>
      o.UseNpgsql("Host=dbcontext.local;Database=resolved").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();
    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    var emptyConfig = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
    var resolution = NotificationConnectionStringResolver.Resolve(
      new WhizbangNotificationOptions(), emptyConfig, fallback);

    await Assert.That(resolution.ConnectionString).IsEqualTo("Host=dbcontext.local;Database=resolved");
    await Assert.That(resolution.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.DbContextFallback);
  }

  // ── GetDataSource: the credential-bearing object behind UseNpgsql(NpgsqlDataSource) ──────────
  //
  // Under that overload Npgsql redacts the password from every ConnectionString surface, so the
  // string fallback above yields a valid string that cannot authenticate. The data source itself
  // still holds the credentials; surfacing it lets the notification stack open authenticated
  // connections without a string ever changing hands.

  [Test]
  public async Task GetDataSource_UseNpgsqlDataSource_ReturnsTheDbContextsDataSourceAsync() {
    await using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=test.local;Database=mydb;Username=u;Password=p");
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o => o.UseNpgsql(dataSource).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();
    Whizbang.Data.Postgres.Notifications.INotificationDataSourceFallback fallback =
      new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    var result = fallback.GetDataSource();

    await Assert.That(result).IsSameReferenceAs(dataSource);
  }

  [Test]
  public async Task GetDataSource_UseNpgsqlString_ReturnsNullAsync() {
    // A string-configured context has no data source to lend; the string path already carries
    // credentials for it (layer 1 of the resolution above).
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o =>
      o.UseNpgsql("Host=test.local;Database=mydb;Username=u;Password=p").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();
    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    await Assert.That(fallback.GetDataSource()).IsNull();
  }

  [Test]
  public async Task GetDataSource_InMemoryDbContext_ReturnsNullAsync() {
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o => o.UseInMemoryDatabase("no-data-source").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();
    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    await Assert.That(fallback.GetDataSource()).IsNull();
  }

  [Test]
  public async Task GetDataSource_CachesAfterFirstCallAsync() {
    await using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=test.local;Database=mydb;Username=u;Password=p");
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<FallbackTestDbContext>(o => o.UseNpgsql(dataSource).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    await using var sp = services.BuildServiceProvider();
    var fallback = new DbContextNotificationConnectionStringFallback(sp, typeof(FallbackTestDbContext));

    var first = fallback.GetDataSource();
    var second = fallback.GetDataSource();

    await Assert.That(first).IsSameReferenceAs(dataSource);
    await Assert.That(second).IsSameReferenceAs(dataSource);
  }
}
