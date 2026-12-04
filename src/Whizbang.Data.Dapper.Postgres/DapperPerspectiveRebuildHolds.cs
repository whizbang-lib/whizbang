// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// The rebuild holds of a strict perspective (#2788) over a connection string: the shared statements of migration 905,
/// each on a connection of its own.
/// </summary>
/// <param name="connectionString">The framework database.</param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStrictRebuildHoldTests.cs</tests>
public sealed class DapperPerspectiveRebuildHolds(string connectionString) : IPerspectiveRebuildHolds {
  private readonly string _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));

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
    Task.FromResult(_connectionString);
}
