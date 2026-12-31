// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// What one table rewrite did (<see cref="IWorkCoordinator.RewriteTableWithResultAsync"/>): the bloat ratio measured
/// afterwards, and how many dead rows it had to copy because they could not be removed yet (#3368).
/// </summary>
/// <remarks>
/// A blocking <c>VACUUM FULL</c> keeps every dead row that a transaction still open on the server might see, so while an
/// older transaction runs, as in a rolling deploy, a bloated table can come out as large as it went in. The count tells
/// that rewrite, which is worth repeating, from one that removed everything it could and still measures no better.
/// </remarks>
/// <param name="BloatRatio">The re-measured bloat ratio, or null when nothing was rewritten.</param>
/// <param name="UnremovableDeadRows">
/// The dead rows the rewrite reported it could not remove yet; 0 when there were none or the rewrite does not report it.
/// </param>
/// <docs>operations/infrastructure/storage-maintenance#rewrite-held-by-an-older-transaction</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteRegrowthFloorSqlTests.cs:ABlockingRewrite_HeldByAnOlderTransaction_KeepsItsRequest_AndTheNextBootFinishesItAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Startup/TableRewriteStartupStepTests.cs</tests>
public readonly record struct TableRewriteResult(double? BloatRatio, long UnremovableDeadRows);
