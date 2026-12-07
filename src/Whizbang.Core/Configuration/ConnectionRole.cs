// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Configuration;

/// <summary>
/// What a framework database connection is for. Every role resolves its connection string through
/// <see cref="WhizbangConnectionStrings.Resolve"/>, in the same order; the role decides only which of the
/// optional steps apply (<see cref="ConnectionRoles"/>).
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-roles</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangConnectionStringsTests.cs</tests>
public enum ConnectionRole {
  /// <summary>The pooled hot path: the DbContext's own data source.</summary>
  Pooled = 0,

  /// <summary>
  /// The reserved signal connection: the LISTEN connection, its self-test and the signal NOTIFY sends. Needs a session.
  /// </summary>
  Signal = 1,

  /// <summary>
  /// The coordination stores (role election, schedules, partition assignment, operating state and the like) and the
  /// commit-order stamper's held connection. Needs a session: they hold session advisory locks.
  /// </summary>
  Coordination = 2,

  /// <summary>The database wake probe: a short query that says whether the database answers.</summary>
  Probe = 3,

  /// <summary>Table maintenance (vacuum, repack, reindex, statistics). Needs a session.</summary>
  Maintenance = 4,

  /// <summary>Schema initialization and other schema changes. Needs a session.</summary>
  Init = 5,

  /// <summary>The pinned worker pool's held connections. Needs a session.</summary>
  Pinned = 6,

  /// <summary>Read-only queries that may go to a replica.</summary>
  ReadOnly = 7,
}
