// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Whizbang.Data.Dapper.Custom;

namespace Whizbang.Data.Dapper.Postgres;

// upstream-workaround: DapperLib/DapperAOT#251
/// <summary>
/// The base store's statements run as <see cref="PostgresStatement"/>s, on the framework's command (#3019, #3150).
/// </summary>
/// <docs>data/drivers</docs>
public partial class DapperPostgresEventStore {
  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStoreTests.cs</tests>
  protected override DbStatement CreateStatement(IDbConnection connection, string sql, IDbTransaction? transaction = null) =>
    PostgresStatement.On(connection, sql, transaction);
}
