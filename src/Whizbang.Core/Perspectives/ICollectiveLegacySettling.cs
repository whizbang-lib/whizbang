// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>What the legacy settling pass found or did (#3028 D5).</summary>
/// <param name="Applies">The applies recorded before stamping it settles (or, in a dry run, would settle).</param>
/// <param name="Differing">In a dry run, the records whose stored value differs from the settled one; zero otherwise.</param>
/// <param name="SettledRows">The records the pass replayed and wrote with their legacy applies stamped; zero in a dry run.</param>
/// <docs>fundamentals/messaging/collective-events#settling-legacy-applies</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveLegacySettlingTests.cs</tests>
public sealed record CollectiveLegacySettleResult(long Applies, long Differing, long SettledRows);

/// <summary>
/// Settles a model's collective applies recorded before stamping, once (#3028 D5): each is decided on every record at its
/// commit-order cut, in memory, and recorded as stamps, so no replay evaluates its predicate again. A dry run counts the
/// records whose stored value differs from the settled one and writes nothing; run it first. The pass is batched, bounded
/// per cycle and resumable from its stored cursor.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#settling-legacy-applies</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveLegacySettlingTests.cs</tests>
public interface ICollectiveLegacySettling {
  /// <summary>Settles, or with <paramref name="dryRun"/> counts, the legacy applies of <paramref name="modelType"/>.</summary>
  /// <param name="modelType">The perspective model.</param>
  /// <param name="dryRun">Count only; write nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the pass found or did.</returns>
  Task<CollectiveLegacySettleResult> SettleAsync(Type modelType, bool dryRun, CancellationToken cancellationToken = default);
}
