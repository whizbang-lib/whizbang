// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Data.Common;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres;

// upstream-workaround: DapperLib/DapperAOT#251
/// <summary>
/// The driver's statements run without Dapper: a <see cref="DbStatement"/> on the framework's command (#3136, #3150).
/// </summary>
/// <remarks>
/// Dapper.AOT generates every other call in the driver, but not one that is cancellable while its SQL is chosen at run
/// time, so a call that carries both runs as a statement instead: the stores' statements, whose SQL each store
/// supplies, and the rename tool's updates. The command is the framework's
/// (<see cref="WhizbangCommand.CreateWhizbangCommand(DbConnection)"/>), attributed and healed (#3019).
/// </remarks>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresStatementTests.cs</tests>
internal static class PostgresStatement {
  /// <summary>A statement on <paramref name="connection"/>, in <paramref name="transaction"/> when one is given.</summary>
  /// <param name="connection">An open connection the driver opened (a <see cref="DbConnection"/>).</param>
  /// <param name="sql">The statement.</param>
  /// <param name="transaction">The transaction it runs in, if any.</param>
  /// <returns>The statement, with nothing bound.</returns>
  internal static DbStatement On(IDbConnection connection, string sql, IDbTransaction? transaction = null) =>
    DbStatement.On(((DbConnection)connection).CreateWhizbangCommand(), sql, transaction);
}
