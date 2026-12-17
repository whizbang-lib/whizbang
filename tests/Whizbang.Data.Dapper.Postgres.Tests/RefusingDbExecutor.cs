// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Whizbang.Core.Data;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// An <see cref="IDbExecutor"/> that fails every call. The PostgreSQL stores' contract suites run with it (#3136): the
/// executor maps generic results and anonymous arguments by reflection at run time, which native AOT cannot run, so a
/// store statement that still reached it would pass on the JIT and fail in a native AOT service. With it, such a
/// statement fails its contract test instead.
/// </summary>
internal sealed class RefusingDbExecutor : IDbExecutor {
  /// <summary>The message every call fails with.</summary>
  internal const string MESSAGE =
    "A PostgreSQL store reached IDbExecutor, whose reflection-mapped calls native AOT cannot run (#3136).";

  public Task<IReadOnlyList<T>> QueryAsync<T>(IDbConnection connection, string sql, object? param = null, IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
    throw new InvalidOperationException(MESSAGE);

  public Task<T?> QuerySingleOrDefaultAsync<T>(IDbConnection connection, string sql, object? param = null, IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
    throw new InvalidOperationException(MESSAGE);

  public Task<int> ExecuteAsync(IDbConnection connection, string sql, object? param = null, IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
    throw new InvalidOperationException(MESSAGE);

  public Task<T?> ExecuteScalarAsync<T>(IDbConnection connection, string sql, object? param = null, IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
    throw new InvalidOperationException(MESSAGE);
}
