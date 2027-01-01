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
  /// The coordination stores (role election, schedules, partition assignment, operating state and the like). Each holds
  /// a connection for one statement or one transaction and keeps no session state (only transaction-scoped advisory
  /// locks and transaction-local settings), so it runs through a transaction-mode pooler: it resolves the pooled
  /// <c>&lt;key&gt;</c>, never <c>&lt;key&gt;-direct</c> (#2910).
  /// </summary>
  Coordination = 2,

  /// <summary>
  /// The database wake probe: a short query that says whether the database answers. Needs no session, so it resolves
  /// the pooled <c>&lt;key&gt;</c>, never <c>&lt;key&gt;-direct</c> (#2910).
  /// </summary>
  Probe = 3,

  /// <summary>Table maintenance (vacuum, repack, reindex, statistics). Needs a session.</summary>
  Maintenance = 4,

  /// <summary>Schema initialization and other schema changes. Needs a session.</summary>
  Init = 5,

  /// <summary>The pinned worker pool's held connections. Needs a session.</summary>
  Pinned = 6,

  /// <summary>Read-only queries that may go to a replica.</summary>
  ReadOnly = 7,

  /// <summary>
  /// The commit-order stamper's held connection, on the stamper role holder only. Each stamp is one transaction, so it
  /// needs no session, but it reads <c>&lt;key&gt;-direct</c> first: the stamp is on the ordering hot path, and a
  /// pooler's queue in front of it would delay every commit's visibility (#2910).
  /// </summary>
  Stamper = 8,
}
