// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The one place the framework's raw database commands are created, so each is attributed to the mechanism that ran
/// it: the command text leads with <c>/* whizbang:&lt;mechanism&gt; */</c>, and the statement is counted, timed and
/// its rows recorded on <see cref="DbStatementMetrics"/>. Each is a <see cref="WhizbangNpgsqlCommand"/>, so a statement
/// that meets a pooled session another client left read-only is healed too (#3019).
/// </summary>
/// <remarks>
/// <para>
/// The mechanism is <see cref="DbMechanismScope.Current"/> when the command text is set. With no scope open the text is
/// left as written and the statement is recorded as <see cref="DbMechanism.Untagged"/>, so an attribution gap shows.
/// </para>
/// <para>
/// A comment, rather than a session setting or <c>application_name</c>: it costs no extra statement, it travels with
/// the statement through a transaction-mode pooler, <c>pg_stat_statements</c> ignores it when it computes a query id
/// (so it adds no statistics entries), and with a closed set of mechanisms the driver prepares at most one text per
/// statement per mechanism. <c>application_name</c> also has a job already: the liveness connection's name is what
/// joins an instance to its session, which is why that connection never uses this factory.
/// </para>
/// </remarks>
/// <docs>operations/observability/database-attribution</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Observability/WhizbangCommandAttributionTests.cs</tests>
public static class WhizbangCommand {
  /// <summary>Creates an attributed command on <paramref name="connection"/>.</summary>
  /// <param name="connection">The connection the command runs on.</param>
  /// <returns>The command, which a caller reads through as its own type so a reader reaches the heal.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs:AFactoryCommand_ReadThroughItsOwnType_IsHealedAsync</tests>
  public static WhizbangNpgsqlCommand CreateWhizbangCommand(this NpgsqlConnection connection) {
    ArgumentNullException.ThrowIfNull(connection);
    return new WhizbangNpgsqlCommand(connection, attributed: true, dataSource: null);
  }

  /// <summary>Creates an attributed command on a connection held as its base type, always an Npgsql one.</summary>
  /// <param name="connection">The connection the command runs on.</param>
  /// <returns>The command.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadOnlySession/ReadOnlySessionEntityFrameworkTests.cs:ACommandCreatedOnTheContextsConnection_IsHealedAsync</tests>
  public static DbCommand CreateWhizbangCommand(this DbConnection connection) => NpgsqlOf(connection).CreateWhizbangCommand();


  /// <summary>
  /// Creates an attributed command that opens a connection from <paramref name="dataSource"/> as it first runs and closes
  /// it when the command is disposed: the framework's counterpart of Npgsql's <c>NpgsqlDataSource.CreateCommand</c>.
  /// </summary>
  /// <param name="dataSource">The data source the command's connection comes from.</param>
  /// <param name="commandText">The statement text.</param>
  /// <returns>The command, which owns its connection.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs:ADataSourceCommand_WritesOnAPoisonedSessionAsync</tests>
  public static WhizbangNpgsqlCommand CreateWhizbangCommand(this NpgsqlDataSource dataSource, string? commandText = null) {
    ArgumentNullException.ThrowIfNull(dataSource);
    return new WhizbangNpgsqlCommand(null, attributed: true, dataSource) { CommandText = commandText };
  }

  /// <summary>
  /// Creates an attributed command on <paramref name="connection"/> with the coordinator's command budget
  /// (<see cref="CoordinatorCommandTimeout"/>).
  /// </summary>
  /// <param name="connection">The connection the command runs on.</param>
  /// <returns>The command.</returns>
  public static WhizbangNpgsqlCommand CreateCoordinatorCommand(this NpgsqlConnection connection) =>
    CoordinatorCommandTimeout.Apply(connection.CreateWhizbangCommand());

  /// <summary>The Npgsql connection a framework connection held as its base type is, or wraps.</summary>
  /// <param name="connection">The connection, always an Npgsql one or the framework's wrapper of one.</param>
  /// <returns>The Npgsql connection.</returns>
  internal static NpgsqlConnection NpgsqlOf(DbConnection connection) =>
    connection is AttributedDbConnection attributed ? attributed.Inner : (NpgsqlConnection)connection;

  /// <summary>
  /// Prepends <paramref name="mechanism"/>'s comment to <paramref name="sql"/>, unless the text already leads with a
  /// framework comment.
  /// </summary>
  /// <param name="sql">The statement text.</param>
  /// <param name="mechanism">The mechanism to attribute it to.</param>
  /// <returns>The attributed text.</returns>
  internal static string Annotate(string sql, DbMechanism mechanism) =>
    sql.StartsWith(COMMENT_LEAD, StringComparison.Ordinal) ? sql : mechanism.SqlComment + sql;

  /// <summary>How every framework comment begins.</summary>
  internal const string COMMENT_LEAD = "/* whizbang:";
}
