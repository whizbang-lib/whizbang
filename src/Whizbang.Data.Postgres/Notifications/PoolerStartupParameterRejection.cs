// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// A transaction-mode pooler's refusal of a connection startup parameter it neither ignores nor tracks: FATAL 08P01
/// "unsupported startup parameter: search_path" from Azure Database for PostgreSQL's built-in PgBouncer (#2947). The
/// bare refusal names no remedy, so <see cref="NotificationConnectionPlan.OpenAsync"/> rethrows it explained, with the
/// refusal as the cause: it still classifies as the database being unreachable, so the workers back off as before.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/PoolerStartupParameterRejectionTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/CoordinationThroughPoolerTests.cs:ANamedSchemaService_ThroughAPoolerThatRefusesSearchPath_FailsNamingTheRemedyAsync</tests>
internal static class PoolerStartupParameterRejection {
  private const string REFUSAL = "unsupported startup parameter";

  /// <summary>Whether <paramref name="exception"/> is a pooler refusing a startup parameter.</summary>
  /// <param name="exception">The server's error.</param>
  /// <returns>True for 08P01 "unsupported startup parameter".</returns>
  internal static bool Matches(PostgresException exception) =>
    exception.SqlState == PostgresErrorCodes.ProtocolViolation
    && exception.MessageText.Contains(REFUSAL, StringComparison.OrdinalIgnoreCase);

  /// <summary>The refusal, explained with the remedy, with the refusal as its cause.</summary>
  /// <param name="exception">The refusal.</param>
  /// <returns>The explained exception.</returns>
  internal static NpgsqlException Explain(PostgresException exception) => new(
    $"A connection pooler refused the connection: {exception.MessageText}. A transaction-mode pooler (such as Azure "
    + "Database for PostgreSQL's built-in PgBouncer) accepts only the startup parameters it ignores or tracks. A service "
    + "in the public schema sends no search_path. For a service in a named schema, add search_path to the pooler's "
    + "track_extra_parameters (PgBouncer 1.20 and later), or add it to ignore_startup_parameters and set the role's "
    + "default on the server with ALTER ROLE <role> SET search_path = <schema>, public. See "
    + "operations/configuration/configuration-reference#connection-lanes.",
    exception);
}
