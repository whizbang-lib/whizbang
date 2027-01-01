// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Npgsql;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Npgsql connection under one the Dapper driver's factory opened: the factory hands out a connection whose commands
/// are the framework's (#3019), and a test that needs Npgsql's own surface (a notice, a transaction it holds) reaches
/// through it.
/// </summary>
internal static class FactoryConnections {
  /// <summary>The Npgsql connection <paramref name="connection"/> is, or wraps.</summary>
  /// <param name="connection">A connection from <see cref="PostgresConnectionFactory"/>.</param>
  /// <returns>The Npgsql connection.</returns>
  public static NpgsqlConnection AsNpgsql(this IDbConnection connection) =>
    connection as NpgsqlConnection ?? ((AttributedDbConnection)connection).Inner;
}
