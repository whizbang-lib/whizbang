// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// One way of rewriting a bloated framework table to give back the space it holds but cannot use.
/// The <c>Rewrite</c> startup step (for a blocking rewrite) or the maintenance cycle's <see cref="OnlineTableRewriteStep"/>
/// (for an online one) offers each table the bloat detector recorded to the rewriter whose <see cref="Strategy"/> is
/// selected, and ends the table's request once the rewriter returns a ratio; one that throws or returns null keeps it,
/// and so does a blocking one that an older open transaction kept from removing dead rows (<see cref="RewriteWithResultAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// The framework registers <see cref="VacuumFullTableRewriter"/>, the blocking <c>VACUUM FULL</c> that
/// takes an ACCESS EXCLUSIVE lock for the table's duration. Online strategies plug in here as further
/// implementations, each under its own strategy name.
/// </para>
/// <para>
/// A rewriter that reports <see cref="CanRun"/> false is not called, and the step reports
/// <see cref="CannotRunReason"/> as why it skipped.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/migrations#table-rewrites-run-post-ready-under-the-maintainer-duty</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/VacuumFullTableRewriterTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/TableRewriteStartupStepTests.cs</tests>
public interface ITableRewriter {
  /// <summary>The strategy name this rewriter is selected by, for example <see cref="TableRewriteStrategies.VACUUM_FULL"/>.</summary>
  string Strategy { get; }

  /// <summary>Whether this rewriter may run on this host now.</summary>
  bool CanRun { get; }

  /// <summary>Why the rewriter cannot run, reported when <see cref="CanRun"/> is false.</summary>
  string CannotRunReason { get; }

  /// <summary>
  /// Rewrites <paramref name="tableName"/> and returns its bloat ratio measured afterwards, or null when
  /// the table was not rewritten (for example, the connection's role does not own it).
  /// </summary>
  /// <param name="coordinator">The work coordinator of the scope the step runs in.</param>
  /// <param name="tableName">A framework table offered by <see cref="IWorkCoordinator.GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The re-measured bloat ratio, or null when nothing was rewritten.</returns>
  Task<double?> RewriteAsync(IWorkCoordinator coordinator, string tableName, CancellationToken cancellationToken);

  /// <summary>
  /// Rewrites <paramref name="tableName"/> as <see cref="RewriteAsync"/> does, and says as well how many dead rows the
  /// rewrite could not remove yet. The boot-time <c>Rewrite</c> step calls this: a rewrite an older transaction held back
  /// keeps the table's request (#3368).
  /// </summary>
  /// <remarks>
  /// Default: <see cref="RewriteAsync"/>, reporting no such rows. That is right for a rewriter that copies only the rows a
  /// snapshot sees, as pg_squeeze and pg_repack do; one that copies the heap as it is, as <c>VACUUM FULL</c> does,
  /// overrides it.
  /// </remarks>
  /// <param name="coordinator">The work coordinator of the scope the step runs in.</param>
  /// <param name="tableName">A framework table offered by <see cref="IWorkCoordinator.GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The re-measured ratio, null when nothing was rewritten, and the dead rows left in the table.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#rewrite-held-by-an-older-transaction</docs>
  async Task<TableRewriteResult> RewriteWithResultAsync(IWorkCoordinator coordinator, string tableName, CancellationToken cancellationToken) =>
    new(await RewriteAsync(coordinator, tableName, cancellationToken).ConfigureAwait(false), 0);
}
