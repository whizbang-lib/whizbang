// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Configuration;

/// <summary>Which step of the resolution order supplied a connection string.</summary>
/// <docs>operations/configuration/configuration-reference#connection-roles</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangConnectionStringsTests.cs</tests>
public enum ConnectionStringSource {
  /// <summary>No step supplied a connection string.</summary>
  None = 0,

  /// <summary>The role's explicit option named a <c>ConnectionStrings</c> entry, and that entry was used.</summary>
  ExplicitName = 1,

  /// <summary>The role's explicit option carried the connection string itself.</summary>
  ExplicitOption = 2,

  /// <summary>The role's own suffix: <c>ConnectionStrings:&lt;key&gt;-signal</c>, <c>-maintenance</c>, <c>-init</c> or <c>-readonly</c>.</summary>
  RoleSuffix = 3,

  /// <summary><c>ConnectionStrings:&lt;key&gt;-direct</c>, the string that bypasses a transaction pooler.</summary>
  DirectKey = 4,

  /// <summary><c>ConnectionStrings:&lt;key&gt;</c>, the database's own (often pooled) string.</summary>
  Key = 5,

  /// <summary>The last resort, typically the DbContext's own connection string.</summary>
  DbContextFallback = 6,
}

/// <summary>What one connection request asks the resolver for.</summary>
/// <param name="Role">The connection's role, which decides the optional steps.</param>
/// <param name="Key">The database's connection string name (<c>db</c> by default), or <see langword="null"/> when none is known.</param>
/// <docs>operations/configuration/configuration-reference#connection-roles</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangConnectionStringsTests.cs</tests>
public sealed record ConnectionStringRequest(ConnectionRole Role, string? Key) {
  /// <summary>The name an earlier release derived for the database, read only while nothing is configured under <see cref="Key"/>.</summary>
  public string? LegacyKey { get; init; }

  /// <summary>
  /// A <c>ConnectionStrings</c> entry the role was told to use by name, such as
  /// <c>Whizbang:Workers:PinnedPool:ConnectionStringName</c>. Wins over every other step.
  /// </summary>
  public string? ExplicitName { get; init; }

  /// <summary>A connection string the role was given directly. Wins over every step but <see cref="ExplicitName"/>.</summary>
  public string? ExplicitConnectionString { get; init; }

  /// <summary>The last resort, typically the DbContext's own connection string; called only when every other step is empty.</summary>
  public Func<string?>? Fallback { get; init; }
}

/// <summary>The connection string a role resolved to, and where it came from.</summary>
/// <param name="ConnectionString">The connection string, or <see langword="null"/> when nothing resolved.</param>
/// <param name="Source">The step that supplied it.</param>
/// <param name="Name">
/// The <c>ConnectionStrings</c> entry that supplied it (<c>db-direct</c>, <c>db-init</c>), which also keys the entry's
/// <c>Whizbang:Postgres:&lt;name&gt;</c> settings; <see langword="null"/> for an inline string, the fallback or nothing.
/// </param>
/// <param name="Key">The database's connection string name after the legacy-name fallback, or <see langword="null"/> when none was given.</param>
/// <docs>operations/configuration/configuration-reference#connection-roles</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangConnectionStringsTests.cs</tests>
public sealed record ConnectionStringResolution(string? ConnectionString, ConnectionStringSource Source, string? Name, string? Key) {
  /// <summary>
  /// True when the string is the role's own: an explicit option or the role's suffix. A role that gets a separate
  /// connection only when one is configured for it (schema initialization) reads this.
  /// </summary>
  public bool IsRoleSpecific => Source is ConnectionStringSource.ExplicitName
    or ConnectionStringSource.ExplicitOption
    or ConnectionStringSource.RoleSuffix;
}
