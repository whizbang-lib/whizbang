// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Whizbang.Core.Configuration;

/// <summary>What each <see cref="ConnectionRole"/> adds to the shared resolution order.</summary>
/// <docs>operations/configuration/configuration-reference#connection-roles</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangConnectionStringsTests.cs</tests>
public static class ConnectionRoles {
  /// <summary>The role's own <c>ConnectionStrings</c> suffix, or <see langword="null"/> when it has none.</summary>
  /// <param name="role">The role.</param>
  /// <returns>The suffix, such as <c>-init</c>.</returns>
  public static string? SuffixOf(ConnectionRole role) => role switch {
    ConnectionRole.Signal => SIGNAL_SUFFIX,
    ConnectionRole.Maintenance => MAINTENANCE_SUFFIX,
    ConnectionRole.Init => INIT_SUFFIX,
    ConnectionRole.ReadOnly => READ_ONLY_SUFFIX,
    _ => null,
  };

  /// <summary>True when the role reads <c>&lt;key&gt;-direct</c> before <c>&lt;key&gt;</c>.</summary>
  /// <param name="role">The role.</param>
  /// <returns>True for a role that must bypass a transaction pooler, or that stays direct for its latency.</returns>
  /// <remarks>
  /// Schema initialization needs a session but does not read <c>-direct</c>: it has always fallen back from
  /// <c>-init</c> to the application's own connection, and reading <c>-direct</c> would move deployments that
  /// configure one. It warns instead when that connection is marked as behind a transaction pooler. The coordination
  /// stores and the wake probes keep no session, so they take the pooled <c>&lt;key&gt;</c> (#2910); the stamper keeps
  /// no session either, but stays direct so no pooler queue delays the ordering of commits.
  /// </remarks>
  public static bool ReadsDirectKey(ConnectionRole role) => role is ConnectionRole.Signal
    or ConnectionRole.Maintenance
    or ConnectionRole.Pinned
    or ConnectionRole.Stamper;

  /// <summary>True when the role needs a server session that a transaction-mode pooler does not keep.</summary>
  /// <param name="role">The role.</param>
  /// <returns>True for LISTEN, held connections, session advisory locks and schema changes.</returns>
  public static bool NeedsSession(ConnectionRole role) => role is ConnectionRole.Signal
    or ConnectionRole.Maintenance
    or ConnectionRole.Init
    or ConnectionRole.Pinned;

#pragma warning disable CA1707 // project convention: public const strings use UPPER_CASE with underscores
  /// <summary>The suffix every role that bypasses a transaction pooler reads: <c>&lt;key&gt;-direct</c>.</summary>
  public const string DIRECT_SUFFIX = "-direct";

  /// <summary>The signal connection's own suffix: <c>&lt;key&gt;-signal</c>.</summary>
  public const string SIGNAL_SUFFIX = "-signal";

  /// <summary>Table maintenance's own suffix: <c>&lt;key&gt;-maintenance</c>.</summary>
  public const string MAINTENANCE_SUFFIX = "-maintenance";

  /// <summary>Schema initialization's own suffix: <c>&lt;key&gt;-init</c>.</summary>
  public const string INIT_SUFFIX = "-init";

  /// <summary>Read-only queries' own suffix: <c>&lt;key&gt;-readonly</c>.</summary>
  public const string READ_ONLY_SUFFIX = "-readonly";
#pragma warning restore CA1707

  /// <summary>Every suffix a role reads after the key: <c>-direct</c> and each role's own.</summary>
  public static IReadOnlyList<string> AllSuffixes { get; } =
    [DIRECT_SUFFIX, SIGNAL_SUFFIX, MAINTENANCE_SUFFIX, INIT_SUFFIX, READ_ONLY_SUFFIX];
}

/// <summary>
/// The one connection string resolver for every framework connection (#2917). Each role resolves in the same order:
/// its explicit option, its own suffix, <c>&lt;key&gt;-direct</c> for a role that must bypass a transaction pooler,
/// <c>&lt;key&gt;</c>, then the DbContext fallback.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-roles</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangConnectionStringsTests.cs</tests>
public static partial class WhizbangConnectionStrings {
  /// <summary>Resolves the connection string for one request.</summary>
  /// <param name="configuration">The host configuration, or <see langword="null"/>.</param>
  /// <param name="request">The role, the database key and the role's explicit options.</param>
  /// <param name="logger">Where a session role behind a transaction pooler is reported, once per configuration and role.</param>
  /// <returns>The resolved string and where it came from.</returns>
  public static ConnectionStringResolution Resolve(
      IConfiguration? configuration, ConnectionStringRequest request, ILogger? logger = null) {
    ArgumentNullException.ThrowIfNull(request);
    var key = request.Key is null
      ? null
      : Whizbang.Core.Naming.WhizbangNamingConvention.ResolveConnectionStringName(configuration, request.Key, request.LegacyKey);
    var resolution = _resolve(configuration, request, key);
    _warnIfSessionRoleBehindPooler(configuration, request.Role, resolution, logger);
    return resolution;
  }

  private static ConnectionStringResolution _resolve(IConfiguration? configuration, ConnectionStringRequest request, string? key) {
    if (request.ExplicitName is { } explicitName && _read(configuration, explicitName) is { } named) {
      return new ConnectionStringResolution(named, ConnectionStringSource.ExplicitName, explicitName, key);
    }

    if (!string.IsNullOrWhiteSpace(request.ExplicitConnectionString)) {
      return new ConnectionStringResolution(request.ExplicitConnectionString, ConnectionStringSource.ExplicitOption, null, key);
    }

    if (key is not null) {
      if (ConnectionRoles.SuffixOf(request.Role) is { } suffix && _read(configuration, key + suffix) is { } own) {
        return new ConnectionStringResolution(own, ConnectionStringSource.RoleSuffix, key + suffix, key);
      }

      var directName = key + ConnectionRoles.DIRECT_SUFFIX;
      if (ConnectionRoles.ReadsDirectKey(request.Role) && _read(configuration, directName) is { } direct) {
        return new ConnectionStringResolution(direct, ConnectionStringSource.DirectKey, directName, key);
      }

      if (_read(configuration, key) is { } keyed) {
        return new ConnectionStringResolution(keyed, ConnectionStringSource.Key, key, key);
      }
    }

    return request.Fallback?.Invoke() is { } fallback && !string.IsNullOrWhiteSpace(fallback)
      ? new ConnectionStringResolution(fallback, ConnectionStringSource.DbContextFallback, null, key)
      : new ConnectionStringResolution(null, ConnectionStringSource.None, null, key);
  }

  // A key present with a blank value (an appsettings placeholder, an environment variable set to nothing) holds no
  // connection string (#1660).
  private static string? _read(IConfiguration? configuration, string name) =>
    configuration?.GetConnectionString(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

  // Once per host configuration and role: every reconnect resolves again, and a warning per reconnect stops being read.
  private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IConfiguration,
    System.Collections.Concurrent.ConcurrentDictionary<ConnectionRole, byte>> _warned = [];

  private static void _warnIfSessionRoleBehindPooler(
      IConfiguration? configuration, ConnectionRole role, ConnectionStringResolution resolution, ILogger? logger) {
    // A named entry was read from configuration, so a resolution with a name always has one.
    if (logger is null || resolution.Name is not { } name
        || !ConnectionRoles.NeedsSession(role) || !IsMarkedTransactionPooler(configuration, name)
        || !_warned.GetOrCreateValue(configuration!).TryAdd(role, 0)) {
      return;
    }

    WhizbangConnectionStringsLog.SessionRoleBehindTransactionPooler(
      logger, role, name, resolution.Key ?? name, ConnectionRoles.SuffixOf(role) ?? ConnectionRoles.DIRECT_SUFFIX);
  }

  /// <summary>
  /// Whether <c>Whizbang:Postgres:&lt;connectionName&gt;:TransactionPooler</c> marks the connection as behind a
  /// transaction-mode pooler.
  /// </summary>
  /// <param name="configuration">The configuration, or <see langword="null"/>.</param>
  /// <param name="connectionName">The <c>ConnectionStrings</c> entry's name.</param>
  /// <returns>True only when the key is set to true.</returns>
  public static bool IsMarkedTransactionPooler(IConfiguration? configuration, string connectionName) {
    ArgumentNullException.ThrowIfNull(connectionName);
    return bool.TryParse(configuration?.GetSection(POSTGRES_SECTION).GetSection(connectionName)[TRANSACTION_POOLER_KEY], out var marked)
      && marked;
  }

  private const string POSTGRES_SECTION = "Whizbang:Postgres";
  private const string TRANSACTION_POOLER_KEY = "TransactionPooler";
}

/// <summary>Source-generated logging for connection string resolution.</summary>
internal static partial class WhizbangConnectionStringsLog {
  [LoggerMessage(
      Level = LogLevel.Warning,
      Message = "The {Role} connection resolves to ConnectionStrings:{Name}, which "
              + "Whizbang:Postgres:{Name}:TransactionPooler=true marks as behind a transaction-mode pooler. This role "
              + "needs a server session (LISTEN, a held connection, an advisory lock or a schema change), which such a "
              + "pooler does not keep. Point ConnectionStrings:{Key}{Suffix} or ConnectionStrings:{Key}-direct at the "
              + "server directly")]
  public static partial void SessionRoleBehindTransactionPooler(ILogger logger, ConnectionRole role, string name, string key, string suffix);
}
