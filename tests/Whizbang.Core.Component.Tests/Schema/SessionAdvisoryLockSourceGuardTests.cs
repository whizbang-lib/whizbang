// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.SourceGuards;

namespace Whizbang.Core.Tests.Schema;

/// <summary>
/// Gravity for the pooled coordination lane (#2910): the coordination stores and the wake probes run through a
/// transaction-mode pooler, which hands each transaction a different server session, so a session-level advisory lock
/// taken there would be held by a session the caller no longer has. Only two places take one, both on a connection that
/// is never pooled: the signal lane's instance-alive lock (migration 055, claimed by the LISTEN connection) and the
/// managed-schema reconciler's lock. Any other session-level <c>pg_advisory_lock</c> or <c>pg_try_advisory_lock</c> in
/// the framework's C# or SQL fails here; a transaction-scoped <c>_xact</c> lock is always allowed.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
[Category("Schema")]
public partial class SessionAdvisoryLockSourceGuardTests {
  // The two session-level locks, each on a connection no pooler serves. The list only shrinks.
  private static readonly string[] _allowed = [
    "src/Whizbang.Data.Postgres/Migrations/055_InstanceAliveAdvisoryLock.sql",
    "src/Whizbang.Data.Postgres/Schema/ManagedSchemaReconciler.cs",
  ];

  // The function that takes the instance-alive lock, called only on the signal lane's LISTEN connection.
  private const string ALIVE_LOCK_CALLER = "src/Whizbang.Data.Postgres/Notifications/PgSharedNotifyConnection.cs";

  // A session-level advisory lock taken: pg_advisory_lock, pg_try_advisory_lock and their _shared forms, never _xact.
  [GeneratedRegex(@"\bpg_(?:try_)?advisory_lock(?:_shared)?\s*\(")]
  private static partial Regex _sessionLock();

  [GeneratedRegex(@"\bclaim_instance_alive_lock\s*\(")]
  private static partial Regex _aliveLockCall();

  [Test]
  public async Task OnlyTheTwoUnpooledSites_TakeASessionLevelAdvisoryLockAsync() {
    var found = _sites(_sessionLock()).ToList();

    await Assert.That(found.Select(f => f.Path).Distinct().Order(StringComparer.Ordinal).ToList())
      .IsEquivalentTo(_allowed.Order(StringComparer.Ordinal).ToList())
      .Because("a session-level advisory lock outlives the transaction a pooler lends a session for; take "
        + $"pg_advisory_xact_lock or pg_try_advisory_xact_lock instead. Found: {string.Join(", ", found.Select(f => $"{f.Path}:{f.Line}"))}");
  }

  [Test]
  public async Task TheInstanceAliveLock_IsClaimedOnlyByTheSignalLanesListenConnectionAsync() {
    var callers = _sites(_aliveLockCall()).Select(f => f.Path).Where(p => !p.EndsWith(".sql", StringComparison.Ordinal)).Distinct().ToList();

    await Assert.That(callers).IsEquivalentTo([ALIVE_LOCK_CALLER])
      .Because("the alive lock is a session lock: only the LISTEN connection, which no pooler serves, may hold it");
  }

  [Test]
  public async Task ThePattern_FindsASessionLock_AndNeverATransactionScopedOneAsync() {
    await Assert.That(_sessionLock().IsMatch("SELECT pg_advisory_lock(42)")).IsTrue();
    await Assert.That(_sessionLock().IsMatch("SELECT pg_try_advisory_lock_shared (42)")).IsTrue();
    await Assert.That(_sessionLock().IsMatch("SELECT pg_advisory_xact_lock(42)")).IsFalse();
    await Assert.That(_sessionLock().IsMatch("SELECT pg_try_advisory_xact_lock(42)")).IsFalse();
    await Assert.That(_sessionLock().IsMatch("SELECT pg_advisory_unlock(42)")).IsFalse();
  }

  // Every match in the framework's C# and SQL, outside comment lines (a doc comment may name a lock it does not take).
  private static IEnumerable<(string Path, int Line)> _sites(Regex pattern) {
    foreach (var file in SourceTree.Repository.Read("src", "*.cs").Concat(SourceTree.Repository.Read("src", "*.sql"))) {
      var lines = file.Lines();
      for (var i = 0; i < lines.Count; i++) {
        var trimmed = lines[i].TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("--", StringComparison.Ordinal)) {
          continue;
        }
        if (pattern.IsMatch(lines[i])) {
          yield return (file.Path, i + 1);
        }
      }
    }
  }
}
