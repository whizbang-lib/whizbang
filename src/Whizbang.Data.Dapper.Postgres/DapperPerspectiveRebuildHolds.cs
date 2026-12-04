// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// The rebuild holds of a strict perspective (#2788) over a connection string: the shared statements of migration 906,
/// each on a connection of its own, in the schema the connection resolves first.
/// </summary>
/// <param name="connectionString">The framework database.</param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStrictRebuildHoldTests.cs</tests>
public sealed class DapperPerspectiveRebuildHolds(string connectionString) : IPerspectiveRebuildHolds {
  private readonly string _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));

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

  private async Task<T> _onConnectionAsync<T>(Func<PerspectiveRebuildHoldSql.HoldTarget, Task<T>> statement, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    var prefix = PgIdentifier.Quote(await DapperCoordinatorSchema.CurrentAsync(connection, cancellationToken).ConfigureAwait(false)) + ".";
    return await statement(new PerspectiveRebuildHoldSql.HoldTarget(connection, null, prefix)).ConfigureAwait(false);
  }
}
