// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Configuration;

namespace Whizbang.Core.Notifications;

/// <summary>
/// Resolves the connection string the LISTEN/NOTIFY worker should use, given
/// <see cref="WhizbangNotificationOptions"/> and <see cref="IConfiguration"/>.
/// Pure function — no side effects, no DI access. Tested directly.
/// </summary>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
public static class NotificationConnectionStringResolver {
  /// <summary>
  /// Outcome of a resolution attempt.
  /// </summary>
  /// <param name="ConnectionString">The connection string to use, or <c>null</c> if none could be resolved.</param>
  /// <param name="Source">Where the resolved string came from — for diagnostics + logging.</param>
  /// <param name="SearchPath">
  /// PostgreSQL search path (the service's Whizbang schema) the connection should use, or
  /// <c>null</c> for the server default. <see cref="WhizbangNotificationOptions.SearchPath"/>
  /// wins over <see cref="INotificationConnectionStringFallback.GetSearchPath"/>; an explicit
  /// <c>Search Path</c> already inside the connection string wins over both (applied by the
  /// Postgres-side helper, not here — this layer is provider-agnostic).
  /// </param>
  public sealed record Resolution(string? ConnectionString, ResolutionSource Source, string? SearchPath = null) {
    /// <summary>
    /// The <c>ConnectionStrings</c> entry that supplied the string (<c>db-signal</c>, <c>db-direct</c>, <c>db</c>), which
    /// also keys its <c>Whizbang:Postgres:&lt;name&gt;</c> settings; null for an explicit string, the fallback or nothing.
    /// </summary>
    public string? ConnectionName { get; init; }
  }

  /// <summary>Provenance of a resolved connection string.</summary>
  public enum ResolutionSource {
    /// <summary>Could not resolve any connection string.</summary>
    None,
    /// <summary>Used <see cref="WhizbangNotificationOptions.DirectConnectionString"/> directly.</summary>
    ExplicitOption,
    /// <summary>Used <c>ConnectionStrings:{Key}-direct</c> from <see cref="IConfiguration"/>.</summary>
    DirectKey,
    /// <summary>Used <c>ConnectionStrings:{Key}</c> (pooled) — fallback when no <c>-direct</c> variant exists.</summary>
    PooledKeyFallback,
    /// <summary>
    /// Used <see cref="INotificationConnectionStringFallback.GetConnectionString"/> — typically
    /// the EF Core DbContext's connection string surfaced by <c>.WithDriver.Postgres&lt;TDbContext&gt;()</c>.
    /// </summary>
    DbContextFallback,
    /// <summary>Used the role's own suffix, <c>ConnectionStrings:{Key}-signal</c> for the signal connection (#2917).</summary>
    RoleSuffix,
  }

  /// <summary>
  /// Resolves the <see cref="ConnectionRole.Coordination"/> role's connection string (#2910):
  /// <list type="number">
  ///   <item><description><see cref="WhizbangNotificationOptions.DirectConnectionString"/> if non-empty</description></item>
  ///   <item><description><c>ConnectionStrings:{ConnectionStringKey}</c> (pooled) from <paramref name="config"/></description></item>
  ///   <item><description>Otherwise <c>null</c></description></item>
  /// </list>
  /// The coordination stores keep no session, so they never read <c>{ConnectionStringKey}-direct</c>; the signal
  /// connection resolves with <see cref="ConnectionRole.Signal"/>, which does.
  /// </summary>
  public static Resolution Resolve(WhizbangNotificationOptions options, IConfiguration config)
    => Resolve(options, config, fallback: null);

  /// <summary>
  /// Same precedence as <see cref="Resolve(WhizbangNotificationOptions, IConfiguration)"/>, but
  /// after all explicit-config sources have come up empty, consults
  /// <paramref name="fallback"/> (if provided) for a last-resort connection string. The fallback
  /// is never consulted when an explicit value resolves — explicit notification config always wins.
  /// </summary>
  public static Resolution Resolve(
      WhizbangNotificationOptions options,
      IConfiguration config,
      INotificationConnectionStringFallback? fallback) =>
    Resolve(options, config, fallback, ConnectionRole.Coordination);

  /// <summary>
  /// Resolves the connection string for one notification-layer <paramref name="role"/> through the shared resolver
  /// (<see cref="WhizbangConnectionStrings.Resolve"/>, #2917): <see cref="WhizbangNotificationOptions.DirectConnectionString"/>,
  /// the role's own suffix (<c>{ConnectionStringKey}-signal</c> for <see cref="ConnectionRole.Signal"/>),
  /// <c>{ConnectionStringKey}-direct</c> for a role that reads it, <c>{ConnectionStringKey}</c>, then
  /// <paramref name="fallback"/>. The overloads without a role resolve the <see cref="ConnectionRole.Coordination"/>
  /// role, which reads the pooled <c>{ConnectionStringKey}</c> and not <c>-direct</c> (#2910).
  /// </summary>
  /// <param name="options">The notification options.</param>
  /// <param name="config">The host configuration.</param>
  /// <param name="fallback">The last-resort source, typically the DbContext's connection string.</param>
  /// <param name="role">The connection's role.</param>
  /// <param name="logger">Where a session role behind a transaction pooler is reported, once.</param>
  /// <returns>The resolved string, its provenance and its search path.</returns>
  /// <docs>operations/configuration/configuration-reference#connection-roles</docs>
  /// <tests>tests/Whizbang.Core.Tests/Notifications/NotificationConnectionStringResolverTests.cs</tests>
  public static Resolution Resolve(
      WhizbangNotificationOptions options,
      IConfiguration config,
      INotificationConnectionStringFallback? fallback,
      ConnectionRole role,
      ILogger? logger = null) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(config);

    // Search path is orthogonal to WHERE the connection string came from: a config-supplied
    // string still needs the service schema, so the fallback is consulted for it regardless
    // of which source wins below. Explicit options always beat the fallback.
    var searchPath = !string.IsNullOrWhiteSpace(options.SearchPath)
      ? options.SearchPath
      : fallback?.GetSearchPath();

    var resolved = WhizbangConnectionStrings.Resolve(config,
      new ConnectionStringRequest(role, string.IsNullOrWhiteSpace(options.ConnectionStringKey) ? null : options.ConnectionStringKey) {
        ExplicitConnectionString = options.DirectConnectionString?.Reveal(),
        Fallback = fallback is null ? null : fallback.GetConnectionString,
      },
      logger);
    return new Resolution(resolved.ConnectionString, SourceOf(resolved.Source), searchPath) { ConnectionName = resolved.Name };
  }

  // Indexed by ConnectionStringSource. No notification option names an entry, so ExplicitName never arrives; it would
  // be an explicit option if it did.
  private static readonly ResolutionSource[] _sources = [
    ResolutionSource.None,
    ResolutionSource.ExplicitOption,
    ResolutionSource.ExplicitOption,
    ResolutionSource.RoleSuffix,
    ResolutionSource.DirectKey,
    ResolutionSource.PooledKeyFallback,
    ResolutionSource.DbContextFallback,
  ];

  /// <summary>Where the shared resolver's answer came from, as the notification resolution names it.</summary>
  /// <param name="source">The shared resolver's source.</param>
  /// <returns>The notification resolution's source.</returns>
  /// <tests>tests/Whizbang.Core.Tests/Notifications/NotificationConnectionStringResolverTests.cs:SourceOf_NamesEverySourceOfTheSharedResolverAsync</tests>
  internal static ResolutionSource SourceOf(ConnectionStringSource source) => _sources[(int)source];
}
