// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The table operations a blue-green perspective rebuild needs from its driver: a shadow table shaped like
/// the live one, rows removed from it, and the swap that makes it the live table.
/// </summary>
/// <remarks>
/// <para>
/// The rebuild replays into the shadow table while readers keep reading the live one, which stays complete
/// and unchanged by the rebuild. Writers keep writing the live table too; the rebuild catches the shadow up
/// with the streams they changed, and the last of that happens inside <see cref="SwapAsync"/> while the live
/// table is closed to writers but still open to readers. The swap itself is one transaction, so a reader sees
/// the old table or the new one and never a table in between.
/// </para>
/// <para>
/// A driver that registers no swapper rebuilds blue-green in place, as every driver did before, and logs
/// that it did.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/rebuild#blue-green</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/BlueGreenRebuildIntegrationTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/PostgresPerspectiveTableSwapperTests.cs</tests>
public interface IPerspectiveTableSwapper {
  /// <summary>The live table of the perspective's model, or null when it has none registered.</summary>
  /// <remarks>
  /// Keyed by the <strong>model</strong>, not the perspective: the schema pass writes the registry under the
  /// model's type name, so a perspective name never matches a row. Accepts either rendering of that name, the
  /// CLR form with '+' before a nested type or the generated fully-qualified form, dotted and optionally
  /// 'global::'-prefixed.
  /// </remarks>
  /// <param name="modelTypeName">The model's type name, in either rendering.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  Task<string?> FindTableAsync(string modelTypeName, CancellationToken cancellationToken);

  /// <summary>
  /// Creates an empty table shaped like <paramref name="liveTable"/>, with its columns, defaults, constraints and
  /// indexes, replacing one a failed rebuild left behind. Returns its name.
  /// </summary>
  Task<string> CreateShadowAsync(string liveTable, CancellationToken cancellationToken);

  /// <summary>Deletes the rows with the given ids from <paramref name="table"/>.</summary>
  Task DeleteRowsAsync(string table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

  /// <summary>
  /// Closes the live table to writers, runs <paramref name="underWriteLock"/>, and makes the shadow table the live
  /// one in the same transaction, keeping or dropping the previous table as <paramref name="swap"/> says.
  /// </summary>
  /// <remarks>
  /// Readers are never blocked while <paramref name="underWriteLock"/> runs; the rename at the end waits for the
  /// readers in flight, for at most <see cref="PerspectiveTableSwap.LockTimeout"/>, and readers that arrive while it
  /// waits queue behind it. A writer blocked by the swap continues against the new table once it commits.
  /// </remarks>
  /// <returns>The name the previous table was kept under, or null when it was dropped.</returns>
  Task<string?> SwapAsync(PerspectiveTableSwap swap, Func<CancellationToken, Task> underWriteLock, CancellationToken cancellationToken);

  /// <summary>
  /// #3103: copies the rows with the given ids from <paramref name="fromTable"/> into <paramref name="toTable"/>, replacing
  /// any row <paramref name="toTable"/> holds for them: a blue-green rebuild keeps the live row of each stream it failed to
  /// replay, inside its swap, so the swap never drops it. The default refuses, so a rebuild on a swapper that cannot copy
  /// fails before its swap and leaves the live table as it was.
  /// </summary>
  /// <param name="fromTable">The table the rows are read from: the live table.</param>
  /// <param name="toTable">The table the rows are written to: the shadow table.</param>
  /// <param name="ids">The rows' ids.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveTableSwapperDefaultsTests.cs:CopyRows_OnASwapperThatCannotCopy_RefusesAndTouchesNoTableAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/PostgresPerspectiveTableSwapperTests.cs:CopyRows_PutsTheNamedStreamsLiveRowsIntoTheShadow_ReplacingWhatItHeldAsync</tests>
  Task CopyRowsAsync(string fromTable, string toTable, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
    throw new NotSupportedException(
      $"This table swapper cannot copy rows from {fromTable} to {toTable}, so a blue-green rebuild with streams it failed to " +
      "replay cannot keep their rows and is not swapped in.");

  /// <summary>Drops <paramref name="table"/> when it exists: a shadow table a failed rebuild leaves.</summary>
  Task DropAsync(string table, CancellationToken cancellationToken);

  /// <summary>
  /// The one perspective that writes <paramref name="table"/>, as the perspective registry records it, or null when the
  /// table is not a perspective table, or more than one perspective writes it, so no single rebuild can rebuild it.
  /// </summary>
  /// <remarks>Default: null, so no table is rewritten by a rebuild on a driver that cannot say.</remarks>
  /// <param name="table">The bare table name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>operations/infrastructure/storage-maintenance#blue-green-rewrite</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/PostgresPerspectiveTableSwapperTests.cs</tests>
  Task<string?> FindPerspectiveAsync(string table, CancellationToken cancellationToken) =>
    Task.FromResult<string?>(null);

  /// <summary>
  /// Drops the shadow table's secondary indexes before a staging load writes it, and returns the statements that build
  /// them again (#2248). An index a constraint or a uniqueness rule needs stays, so the load refuses the same rows the
  /// per-row write would.
  /// </summary>
  /// <remarks>Default: none deferred, so every index is kept up to date through the load.</remarks>
  /// <param name="shadowTable">The shadow table, as <see cref="CreateShadowAsync"/> named it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The statements that build the dropped indexes, in order.</returns>
  /// <docs>fundamentals/perspectives/rebuild#staging-load</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBlueGreenTests.Staging.cs</tests>
  Task<IReadOnlyList<string>> DeferIndexesAsync(string shadowTable, CancellationToken cancellationToken) =>
    Task.FromResult<IReadOnlyList<string>>([]);

  /// <summary>Builds the indexes <see cref="DeferIndexesAsync"/> dropped, once the staging load has written every row.</summary>
  /// <remarks>Default: nothing to build.</remarks>
  /// <param name="shadowTable">The shadow table.</param>
  /// <param name="definitions">The statements <see cref="DeferIndexesAsync"/> returned.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/rebuild#staging-load</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBlueGreenTests.Staging.cs</tests>
  Task BuildDeferredIndexesAsync(string shadowTable, IReadOnlyList<string> definitions, CancellationToken cancellationToken) =>
    Task.CompletedTask;

  /// <summary>
  /// #3358: gives every table a swap kept (<see cref="PerspectiveTableSwap.KeepPrevious"/>) its time limit: drops each one
  /// kept for longer than <paramref name="retention"/> and says what it keeps and until when. Only a table the swap itself
  /// made is ever dropped: one it recorded, or one from before it recorded any that carries the names only the swap gives.
  /// </summary>
  /// <remarks>Default: nothing kept, nothing dropped.</remarks>
  /// <param name="retention">How long a kept table stays, counted from its swap, or from the first call that finds it when no
  /// swap recorded it.</param>
  /// <param name="lockTimeout">How long each drop waits for its lock before it leaves the table to a later call.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Every table found, and what was done with it.</returns>
  /// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/KeptPerspectiveTableRetentionTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveTableSwapperDefaultsTests.cs:DropExpiredPreviousTables_OnASwapperThatKeepsNone_ReportsNoneAsync</tests>
  Task<IReadOnlyList<KeptPerspectiveTable>> DropExpiredPreviousTablesAsync(TimeSpan retention, TimeSpan lockTimeout, CancellationToken cancellationToken) =>
    Task.FromResult<IReadOnlyList<KeptPerspectiveTable>>([]);
}

/// <summary>What became of a table a blue-green swap kept (#3358).</summary>
/// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
public enum KeptPerspectiveTableOutcome {
  /// <summary>Kept: its retention has not passed.</summary>
  Kept = 0,

  /// <summary>Dropped: its retention had passed.</summary>
  Dropped = 1,

  /// <summary>Its retention has passed, and the drop did not get its lock in time. It is tried again on a later call.</summary>
  LockTimedOut = 2,

  /// <summary>Its retention has passed, and the database refused the drop. It is kept and tried again on a later call.</summary>
  DropFailed = 3,

  /// <summary>It has the name of a kept table, but nothing proves the swap made it, so it is never dropped.</summary>
  NotProven = 4,
}

/// <summary>A table a blue-green swap kept, or one with such a table's name (#3358).</summary>
/// <param name="Table">The table's name.</param>
/// <param name="Bytes">Its size with its indexes and TOAST, as the database last recorded it.</param>
/// <param name="KeptSince">When its swap kept it, or when it was first found when no swap recorded it.</param>
/// <param name="DropAfter">When it may be dropped; null for one that never is.</param>
/// <param name="Outcome">What was done with it.</param>
/// <param name="FirstSeen">Whether this call is the first to find it, with no swap having recorded it.</param>
/// <param name="Note">Why it is not proven, or why the drop failed; otherwise null.</param>
/// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
public sealed record KeptPerspectiveTable(
  string Table, long Bytes, DateTimeOffset KeptSince, DateTimeOffset? DropAfter, KeptPerspectiveTableOutcome Outcome, bool FirstSeen, string? Note);

/// <summary>One blue-green swap: which table becomes live, and what happens to the one it replaces.</summary>
/// <param name="LiveTable">The live table.</param>
/// <param name="ShadowTable">The rebuilt table that replaces it.</param>
/// <param name="KeepPrevious">Whether the replaced table is kept under another name rather than dropped.</param>
/// <param name="LockTimeout">How long the swap waits for its locks before it gives up.</param>
public sealed record PerspectiveTableSwap(string LiveTable, string ShadowTable, bool KeepPrevious, TimeSpan LockTimeout);

/// <summary>Options for <see cref="IPerspectiveRebuilder.RebuildBlueGreenAsync"/>.</summary>
/// <docs>fundamentals/perspectives/rebuild#blue-green</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBlueGreenTests.cs</tests>
public sealed class BlueGreenRebuildOptions {
  /// <summary>
  /// Whether the table the rebuild replaces is kept, renamed, rather than dropped. Default true: the previous
  /// table is the way back if the rebuilt one is wrong. A later rebuild replaces a kept table, and maintenance drops one
  /// older than <see cref="Workers.MaintenanceWorkerOptions.KeptPerspectiveTableRetention"/> (#3358).
  /// </summary>
  public bool KeepPreviousTable { get; set; } = true;

  /// <summary>
  /// How many times the rebuild catches the shadow table up with streams written during the rebuild before it
  /// swaps; the swap catches up the remainder with the live table closed to writers. Default 3.
  /// </summary>
  public int MaxCatchUpPasses { get; set; } = 3;

  /// <summary>How long the swap waits for its locks before the rebuild fails. Default 10 seconds.</summary>
  public TimeSpan SwapLockTimeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>
  /// Whether the first pass writes the empty shadow table through a staging load: its rows held and loaded in chunks the
  /// fastest way the driver has, with the secondary indexes built after the load (#2248). Default true, and chosen for
  /// every blue-green rebuild; a service can only switch it off. Without it each row is upserted on its own.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#staging-load</docs>
  public bool StagingLoad { get; set; } = true;

  /// <summary>How many rows a staging load holds before it writes them. Default 1,000.</summary>
  /// <docs>fundamentals/perspectives/rebuild#staging-load</docs>
  public int StagingChunkRows { get; set; } = 1_000;
}
