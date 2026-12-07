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
  public static string? SuffixOf(ConnectionRole role) => throw new NotImplementedException();

  /// <summary>True when the role reads <c>&lt;key&gt;-direct</c> before <c>&lt;key&gt;</c>.</summary>
  /// <param name="role">The role.</param>
  /// <returns>True for a role that must bypass a transaction pooler.</returns>
  public static bool ReadsDirectKey(ConnectionRole role) => throw new NotImplementedException();

  /// <summary>True when the role needs a server session that a transaction-mode pooler does not keep.</summary>
  /// <param name="role">The role.</param>
  /// <returns>True for LISTEN, held connections, advisory locks and schema changes.</returns>
  public static bool NeedsSession(ConnectionRole role) => throw new NotImplementedException();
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
      IConfiguration? configuration, ConnectionStringRequest request, ILogger? logger = null) =>
    throw new NotImplementedException();

  /// <summary>
  /// Whether <c>Whizbang:Postgres:&lt;connectionName&gt;:TransactionPooler</c> marks the connection as behind a
  /// transaction-mode pooler.
  /// </summary>
  /// <param name="configuration">The configuration, or <see langword="null"/>.</param>
  /// <param name="connectionName">The <c>ConnectionStrings</c> entry's name.</param>
  /// <returns>True only when the key is set to true.</returns>
  public static bool IsMarkedTransactionPooler(IConfiguration? configuration, string connectionName) =>
    throw new NotImplementedException();
}
