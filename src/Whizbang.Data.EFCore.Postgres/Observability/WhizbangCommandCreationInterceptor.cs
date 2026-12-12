// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Observability;

/// <summary>
/// Creates every command Entity Framework Core runs as a <see cref="WhizbangNpgsqlCommand"/>, so a statement EF Core sends
/// on a pooled session another client left read-only is healed as the framework's own statements are (#3019): its
/// queries, its <c>SaveChanges</c> and its raw SQL alike.
/// </summary>
/// <remarks>
/// <para>
/// Registered by <c>UseWhizbangFunctions()</c>, which every framework context calls, so no context can run without it.
/// </para>
/// <para>
/// A statement outside a transaction (raw SQL, a bulk update) runs again within one retry, in one transaction the heal
/// sets read-write. A <c>SaveChanges</c> runs in a transaction, which cannot run its statement again: the session is
/// healed while the failed transaction still holds it and the save fails once with SQLSTATE 25006, which the retrying
/// execution strategy the framework configures retries
/// (<see cref="ReadOnlySessionHeal.READ_ONLY_SQL_STATE"/>), on a healed session.
/// </para>
/// <para>
/// The command does not attribute or record its statements: <see cref="WhizbangCommandAttributionInterceptor"/> does that
/// for EF Core's commands, and only those run inside a framework mechanism. A command another interceptor already
/// created is left as it is.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadOnlySession/ReadOnlySessionEntityFrameworkTests.cs</tests>
public sealed class WhizbangCommandCreationInterceptor : DbCommandInterceptor {
  /// <summary>The one instance every context shares, so registering it creates no new internal service provider.</summary>
  public static WhizbangCommandCreationInterceptor Instance { get; } = new();

  private WhizbangCommandCreationInterceptor() { }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadOnlySession/ReadOnlySessionEntityFrameworkTests.cs:RawSqlOutsideATransaction_IsHealedWithinOneRetryAsync</tests>
  public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result) {
    ArgumentNullException.ThrowIfNull(eventData);
    return result.HasResult || eventData.Connection is not NpgsqlConnection connection
      ? result
      : InterceptionResult<DbCommand>.SuppressWithResult(WhizbangNpgsqlCommand.Unattributed(connection));
  }
}
