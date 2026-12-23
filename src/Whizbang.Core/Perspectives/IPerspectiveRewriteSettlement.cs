// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Something that waits for every row of a perspective's table to be rewritten (#3186): a protected member whose stored
/// form changed is queried as ciphertext until a rebuild rewrote each of its rows in the new form. The rebuilder asks
/// every registered settlement before a rebuild of every stream replays anything, and calls back each one that answered
/// once that rebuild has rewritten every row.
/// </summary>
/// <remarks>
/// A blue-green rebuild rewrites every row when it swaps: the shadow holds only the rows it replayed. A rebuild in place
/// does only when it refused no stream, since a refused (state-based) stream's row is left as it was. A rebuild of named
/// streams, or one that fails, settles nothing. A settlement that throws is logged and never fails the rebuild.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBlueGreenTests.Settlement.cs</tests>
public interface IPerspectiveRewriteSettlement {
  /// <summary>
  /// Called before a rebuild of every stream of <paramref name="perspectiveName"/> replays anything, with what waits on it
  /// as it stands now.
  /// </summary>
  /// <param name="perspectiveName">The perspective being rebuilt.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What to run once the rebuild has rewritten every row, or <see langword="null"/> when nothing waits on it.</returns>
  ValueTask<Func<CancellationToken, ValueTask>?> BeginAsync(string perspectiveName, CancellationToken cancellationToken);
}
