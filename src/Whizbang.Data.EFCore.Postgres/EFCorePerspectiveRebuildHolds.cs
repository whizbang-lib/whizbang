// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The rebuild holds of a strict perspective (#2788) over the consumer's <see cref="DbContext"/>: the shared statements of
/// migration 906, run on the context's connection and in its transaction when it has one.
/// </summary>
/// <param name="context">The consumer's context, whose framework schema holds the cursors.</param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs</tests>
public sealed class EFCorePerspectiveRebuildHolds(DbContext context) : IPerspectiveRebuildHolds {
  private readonly DbContext _context = context ?? throw new ArgumentNullException(nameof(context));

  /// <inheritdoc />
  public Task<IReadOnlyDictionary<Guid, long>> TakeAsync(
      string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, TimeSpan holdFor, CancellationToken cancellationToken = default) =>
    _onConnectionAsync(target =>
      PerspectiveRebuildHoldSql.TakeAsync(target, perspectiveName, streamIds, holder, holdFor, cancellationToken),
      cancellationToken);

  /// <inheritdoc />
  public Task<IReadOnlyList<Guid>> CompleteAsync(
      IReadOnlyList<PerspectiveCursorCompletion> completions, Guid holder, CancellationToken cancellationToken = default) =>
    _onConnectionAsync(target =>
      PerspectiveRebuildHoldSql.CompleteAsync(target, completions, holder, cancellationToken),
      cancellationToken);

  /// <inheritdoc />
  public Task ReleaseAsync(string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, CancellationToken cancellationToken = default) =>
    _onConnectionAsync(async target => {
      await PerspectiveRebuildHoldSql.ReleaseAsync(target, perspectiveName, streamIds, holder, cancellationToken)
        .ConfigureAwait(false);
      return true;
    }, cancellationToken);

  private async Task<T> _onConnectionAsync<T>(
      Func<PerspectiveRebuildHoldSql.HoldTarget, Task<T>> statement, CancellationToken cancellationToken) {
    var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
    await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    try {
      var transaction = (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction();
      return await statement(new PerspectiveRebuildHoldSql.HoldTarget(connection, transaction, EFCorePerspectiveWriteFence.PrefixOf(_context)))
        .ConfigureAwait(false);
    } finally {
      await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
    }
  }
}
