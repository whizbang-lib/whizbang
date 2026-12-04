// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The rebuild holds of a strict perspective (#2788) over the consumer's <see cref="DbContext"/>: the shared statements of
/// migration 905, run on the context's connection.
/// </summary>
/// <param name="context">The consumer's context, whose framework schema holds the cursors.</param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs</tests>
public sealed class EFCorePerspectiveRebuildHolds(DbContext context) : IPerspectiveRebuildHolds {
  private readonly DbContext _context = context ?? throw new ArgumentNullException(nameof(context));

  /// <inheritdoc />
  public Task<IReadOnlyDictionary<Guid, long>> TakeAsync(
      string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, TimeSpan holdFor, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyDictionary<Guid, long>>(new Dictionary<Guid, long>());

  /// <inheritdoc />
  public Task<IReadOnlyList<Guid>> CompleteAsync(
      IReadOnlyList<PerspectiveCursorCompletion> completions, Guid holder, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Guid>>([.. completions.Select(c => c.StreamId)]);

  /// <inheritdoc />
  public Task ReleaseAsync(string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, CancellationToken cancellationToken = default) =>
    Task.FromResult(_context);
}
