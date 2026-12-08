// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Notifications;

namespace Whizbang.Core.Tests.Notifications;

/// <summary>
/// Tests the resolution precedence for the notification layer's connection strings: for the LISTEN/NOTIFY (signal)
/// connection, <c>DirectConnectionString</c> → <c>{key}-signal</c> → <c>{key}-direct</c> → <c>{key}</c> → null; for the
/// coordination stores (the overloads without a role, #2910), <c>DirectConnectionString</c> → <c>{key}</c> → null, since
/// they run through a transaction-mode pooler.
/// </summary>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
public class NotificationConnectionStringResolverTests {

  private static IConfiguration _config(Dictionary<string, string?> values) {
    return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
  }

  [Test]
  public async Task Resolve_ExplicitDirectConnectionString_TakesPrecedenceOverConfigKeysAsync() {
    var opts = new WhizbangNotificationOptions {
      DirectConnectionString = "Host=explicit;Port=5432;Database=test",
      ConnectionStringKey = "should-be-ignored"
    };
    var config = _config(new() {
      ["ConnectionStrings:should-be-ignored-direct"] = "Host=ignored1",
      ["ConnectionStrings:should-be-ignored"] = "Host=ignored2"
    });

    var result = NotificationConnectionStringResolver.Resolve(opts, config);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=explicit;Port=5432;Database=test");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.ExplicitOption);
  }

  [Test]
  public async Task Resolve_TheSignalRole_WhenTheDirectKeyExists_PrefersDirectOverPooledAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "gatewayservice-db" };
    var config = _config(new() {
      ["ConnectionStrings:gatewayservice-db-direct"] = "Host=direct.pg",
      ["ConnectionStrings:gatewayservice-db"] = "Host=pgbouncer.local"
    });

    var result = NotificationConnectionStringResolver.Resolve(opts, config, fallback: null, ConnectionRole.Signal);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=direct.pg");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.DirectKey);
  }

  [Test]
  public async Task Resolve_OnlyPooledKeyExists_FallsBackToPooledAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "gatewayservice-db" };
    var config = _config(new() {
      ["ConnectionStrings:gatewayservice-db"] = "Host=pgbouncer.local"
    });

    var result = NotificationConnectionStringResolver.Resolve(opts, config);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=pgbouncer.local");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback);
  }

  [Test]
  public async Task Resolve_NoConfigOrExplicit_ReturnsNullAsync() {
    var opts = new WhizbangNotificationOptions();
    var config = _config([]);

    var result = NotificationConnectionStringResolver.Resolve(opts, config);

    await Assert.That(result.ConnectionString).IsNull();
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.None);
  }

  [Test]
  public async Task Resolve_KeySetButNoMatchingConfig_ReturnsNullAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "nonexistent" };
    var config = _config(new() {
      ["ConnectionStrings:other-service-db-direct"] = "Host=other"
    });

    var result = NotificationConnectionStringResolver.Resolve(opts, config);

    await Assert.That(result.ConnectionString).IsNull();
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.None);
  }

  [Test]
  public async Task Resolve_EmptyDirectKeyValue_FallsBackToPooledAsync() {
    // "set but empty" is treated as not set — fallback to pooled key.
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "gatewayservice-db" };
    var config = _config(new() {
      ["ConnectionStrings:gatewayservice-db-direct"] = "",
      ["ConnectionStrings:gatewayservice-db"] = "Host=pgbouncer.local"
    });

    var result = NotificationConnectionStringResolver.Resolve(opts, config);

    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback);
    await Assert.That(result.ConnectionString).IsEqualTo("Host=pgbouncer.local");
  }

  // ---------- DbContext fallback overload ----------
  // Last-resort fallback so .WithDriver.Postgres<TDbContext>() consumers don't need to
  // duplicate connection-string config under Whizbang:Database just to enable notifications.

  private sealed class FixedFallback(string? value) : INotificationConnectionStringFallback {
    public string? GetConnectionString() => value;
  }

  [Test]
  public async Task Resolve_NoExplicitConfig_WithFallback_UsesFallbackAsync() {
    var opts = new WhizbangNotificationOptions();
    var fallback = new FixedFallback("Host=dbcontext.local;Database=gateway");

    var result = NotificationConnectionStringResolver.Resolve(opts, _config([]), fallback);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=dbcontext.local;Database=gateway");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.DbContextFallback);
  }

  [Test]
  public async Task Resolve_NoExplicitConfig_FallbackReturnsNull_ReturnsNoneAsync() {
    var opts = new WhizbangNotificationOptions();
    var fallback = new FixedFallback(null);

    var result = NotificationConnectionStringResolver.Resolve(opts, _config([]), fallback);

    await Assert.That(result.ConnectionString).IsNull();
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.None);
  }

  [Test]
  public async Task Resolve_NoExplicitConfig_FallbackReturnsEmpty_ReturnsNoneAsync() {
    var opts = new WhizbangNotificationOptions();
    var fallback = new FixedFallback("   ");

    var result = NotificationConnectionStringResolver.Resolve(opts, _config([]), fallback);

    await Assert.That(result.ConnectionString).IsNull();
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.None);
  }

  [Test]
  public async Task Resolve_DirectConnectionString_FallbackIgnoredAsync() {
    // Explicit direct option still wins; fallback isn't consulted.
    var opts = new WhizbangNotificationOptions {
      DirectConnectionString = "Host=explicit"
    };
    var fallback = new FixedFallback("Host=should-not-be-used");

    var result = NotificationConnectionStringResolver.Resolve(opts, _config([]), fallback);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=explicit");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.ExplicitOption);
  }

  [Test]
  public async Task Resolve_TheSignalRolesDirectKeyResolves_FallbackIgnoredAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "gateway-db" };
    var config = _config(new() { ["ConnectionStrings:gateway-db-direct"] = "Host=direct.pg" });
    var fallback = new FixedFallback("Host=should-not-be-used");

    var result = NotificationConnectionStringResolver.Resolve(opts, config, fallback, ConnectionRole.Signal);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=direct.pg");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.DirectKey);
  }

  [Test]
  public async Task Resolve_PooledKeyResolves_FallbackIgnoredAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "gateway-db" };
    var config = _config(new() { ["ConnectionStrings:gateway-db"] = "Host=pooled" });
    var fallback = new FixedFallback("Host=should-not-be-used");

    var result = NotificationConnectionStringResolver.Resolve(opts, config, fallback);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=pooled");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback);
  }

  [Test]
  public async Task Resolve_KeySetButNoMatchingConfig_FallbackConsultedAsync() {
    // ConnectionStringKey set but neither -direct nor pooled is present → still try fallback.
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "missing" };
    var fallback = new FixedFallback("Host=dbcontext.local");

    var result = NotificationConnectionStringResolver.Resolve(opts, _config([]), fallback);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=dbcontext.local");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.DbContextFallback);
  }

  [Test]
  public async Task Resolve_OverloadWithNullFallback_BehavesLikeOriginalAsync() {
    // Passing null fallback must not change behavior — guarantees the new overload is a
    // strict superset of the existing 2-arg one (no behavioral coupling to fallback presence).
    var opts = new WhizbangNotificationOptions();

    var result = NotificationConnectionStringResolver.Resolve(opts, _config([]), fallback: null);

    await Assert.That(result.ConnectionString).IsNull();
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.None);
  }
  // #2917: the notification resolver is the shared resolver with a role. The coordination role (the overloads without
  // a role) reads the pooled <key> and never <key>-direct (#2910: the coordination stores hold no session, so they run
  // through a transaction-mode pooler); the signal role adds its own <key>-signal ahead of <key>-direct.

  [Test]
  public async Task Resolve_WithoutARole_IsTheCoordinationRole_ReadingThePooledKeyNotTheDirectOrSignalOneAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "db" };
    var config = _config(new() {
      ["ConnectionStrings:db-signal"] = "Host=signal",
      ["ConnectionStrings:db-direct"] = "Host=direct",
      ["ConnectionStrings:db"] = "Host=pooled",
    });

    var result = NotificationConnectionStringResolver.Resolve(opts, config, fallback: null);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=pooled");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback);
    await Assert.That(result.ConnectionName).IsEqualTo("db");
  }

  [Test]
  public async Task Resolve_TheSignalRole_ReadsItsOwnSuffixFirstAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "db" };
    var config = _config(new() {
      ["ConnectionStrings:db-signal"] = "Host=signal",
      ["ConnectionStrings:db-direct"] = "Host=direct",
    });

    var result = NotificationConnectionStringResolver.Resolve(opts, config, fallback: null, ConnectionRole.Signal);

    await Assert.That(result.ConnectionString).IsEqualTo("Host=signal");
    await Assert.That(result.Source).IsEqualTo(NotificationConnectionStringResolver.ResolutionSource.RoleSuffix);
    await Assert.That(result.ConnectionName).IsEqualTo("db-signal");
  }

  [Test]
  public async Task Resolve_NamesTheEntryOnlyWhenANamedEntrySuppliedTheStringAsync() {
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "db" };

    var pooled = NotificationConnectionStringResolver.Resolve(opts, _config(new() { ["ConnectionStrings:db"] = "Host=p" }));
    await Assert.That(pooled.ConnectionName).IsEqualTo("db");

    var explicitOption = NotificationConnectionStringResolver.Resolve(
      new WhizbangNotificationOptions { DirectConnectionString = "Host=x" }, _config([]));
    await Assert.That(explicitOption.ConnectionName).IsNull();

    var fallback = NotificationConnectionStringResolver.Resolve(opts, _config([]), new FixedFallback("Host=f"));
    await Assert.That(fallback.ConnectionName).IsNull();
  }

  [Test]
  public async Task Resolve_TheSignalRoleOnAPoolerEntry_WarnsOnceAsync() {
    var logged = new List<string>();
    var opts = new WhizbangNotificationOptions { ConnectionStringKey = "db" };
    var config = _config(new() {
      ["ConnectionStrings:db"] = "Host=pgbouncer",
      ["Whizbang:Postgres:db:TransactionPooler"] = "true",
    });

    NotificationConnectionStringResolver.Resolve(opts, config, fallback: null, ConnectionRole.Signal, new ListLogger(logged));
    NotificationConnectionStringResolver.Resolve(opts, config, fallback: null, ConnectionRole.Signal, new ListLogger(logged));

    await Assert.That(logged).Count().IsEqualTo(1);
    await Assert.That(logged[0]).Contains("Signal").And.Contains("ConnectionStrings:db-signal");
  }

  private sealed class ListLogger(List<string> sink) : ILogger {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      sink.Add(formatter(state, exception));
  }

  [Test]
  public async Task SourceOf_NamesEverySourceOfTheSharedResolverAsync() {
    var named = Enum.GetValues<ConnectionStringSource>().ToDictionary(source => source, NotificationConnectionStringResolver.SourceOf);

    await Assert.That(named).IsEquivalentTo(new Dictionary<ConnectionStringSource, NotificationConnectionStringResolver.ResolutionSource> {
      [ConnectionStringSource.None] = NotificationConnectionStringResolver.ResolutionSource.None,
      [ConnectionStringSource.ExplicitName] = NotificationConnectionStringResolver.ResolutionSource.ExplicitOption,
      [ConnectionStringSource.ExplicitOption] = NotificationConnectionStringResolver.ResolutionSource.ExplicitOption,
      [ConnectionStringSource.RoleSuffix] = NotificationConnectionStringResolver.ResolutionSource.RoleSuffix,
      [ConnectionStringSource.DirectKey] = NotificationConnectionStringResolver.ResolutionSource.DirectKey,
      [ConnectionStringSource.Key] = NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback,
      [ConnectionStringSource.DbContextFallback] = NotificationConnectionStringResolver.ResolutionSource.DbContextFallback,
    }).Because("a source the shared resolver adds must be named here, or the lookup reads past its end");
  }
}
