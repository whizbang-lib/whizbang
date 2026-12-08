// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Applies the resolved PostgreSQL search path to a connection string so the notification
/// layer's raw components (signal transport, durable-signal tail, schedule claimer, poll
/// sources, …) resolve unqualified Whizbang tables/functions in the SERVICE schema rather
/// than <c>public</c>. See
/// <see cref="Whizbang.Core.Notifications.NotificationConnectionStringResolver.Resolution.SearchPath"/>
/// for where the value comes from.
/// </summary>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
public static class PgSearchPath {
  /// <summary>
  /// Whether <paramref name="searchPath"/> must be sent as a connection startup parameter: only for a named schema.
  /// <c>public</c> (bare or quoted) is the server's default and needs none, and a transaction-mode pooler that neither
  /// ignores nor tracks <c>search_path</c> (Azure Database for PostgreSQL's built-in PgBouncer) refuses the parameter with
  /// FATAL 08P01 "unsupported startup parameter: search_path" (#2947).
  /// </summary>
  /// <param name="searchPath">The resolved search path, or null.</param>
  /// <returns>True for a search path that names a schema other than <c>public</c>.</returns>
  /// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSearchPathCoverageTests.cs:NeedsStartupParameter_IsTrueOnlyForANamedSchemaAsync</tests>
  public static bool NeedsStartupParameter(string? searchPath) =>
    !string.IsNullOrWhiteSpace(searchPath)
    && !string.Equals(searchPath.Replace("\"", string.Empty, StringComparison.Ordinal).Trim(), PUBLIC_SCHEMA, StringComparison.Ordinal);

  private const string PUBLIC_SCHEMA = "public";

  /// <summary>
  /// Returns <paramref name="connectionString"/> with <c>Search Path=<paramref name="searchPath"/></c>
  /// applied. No-ops when <paramref name="searchPath"/> is null/blank or <c>public</c> (see
  /// <see cref="NeedsStartupParameter"/>), or when the connection string already carries an explicit
  /// <c>Search Path</c> (operator config wins).
  /// </summary>
  public static string Apply(string connectionString, string? searchPath) {
    ArgumentNullException.ThrowIfNull(connectionString);
    if (!NeedsStartupParameter(searchPath)) {
      return connectionString;
    }
    var builder = new NpgsqlConnectionStringBuilder(connectionString);
    if (!string.IsNullOrWhiteSpace(builder.SearchPath)) {
      return connectionString;
    }
    builder.SearchPath = searchPath;
    return builder.ConnectionString;
  }

  /// <summary>
  /// Returns the resolution with <see cref="Apply"/> already run on its connection string —
  /// the one-call form every raw notification component uses right after
  /// <see cref="Whizbang.Core.Notifications.NotificationConnectionStringResolver.Resolve(Whizbang.Core.Notifications.WhizbangNotificationOptions, Microsoft.Extensions.Configuration.IConfiguration, Whizbang.Core.Notifications.INotificationConnectionStringFallback?)"/>.
  /// </summary>
  public static Whizbang.Core.Notifications.NotificationConnectionStringResolver.Resolution WithAppliedSearchPath(
      this Whizbang.Core.Notifications.NotificationConnectionStringResolver.Resolution resolution) {
    ArgumentNullException.ThrowIfNull(resolution);
    return resolution.ConnectionString is null
      ? resolution
      : resolution with { ConnectionString = Apply(resolution.ConnectionString, resolution.SearchPath) };
  }
}
