// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// The central service's destroy (#2852): removes the keys a selector matches and appends the erasure to the feed, naming
/// the destroy's audit record in it, all in one transaction, so the audit and the feed cannot disagree about what a destroy
/// removed.
/// </summary>
/// <docs>fundamentals/security/central-service#destroy-audit</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralDirectoryTests.cs</tests>
internal interface ICentralKeyDestroyer {
  /// <summary>Destroys what <paramref name="selector"/> matches, recording audit record <paramref name="auditId"/> with the erasure.</summary>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyAsync(SubjectKeySelector selector, long auditId, CancellationToken cancellationToken);
}

/// <summary>The destroy over the key database, which drops the destroyed keys from this instance's cache at once.</summary>
internal sealed class PostgresCentralKeyDestroyer(PostgresSubjectKeyStore store, ISubjectKeyCache cache) : ICentralKeyDestroyer {
  /// <summary>What the feed names a central destroy's audit record as: <c>central-audit:{id}</c>.</summary>
  internal static string RequestedBy(long auditId) => $"central-audit:{auditId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyAsync(SubjectKeySelector selector, long auditId, CancellationToken cancellationToken) {
    var removed = await store.DestroyManyAsync(selector, RequestedBy(auditId), cancellationToken).ConfigureAwait(false);
    cache.Revoke(removed);
    return removed;
  }
}
