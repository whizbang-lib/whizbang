// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The statement that writes a record together with its absence (#3028 addendum A.7): the record write, then, only when it
/// landed, the departure (<c>_wh_collective_depart</c>: Option C's commit-order mark and the collectives that had not
/// passed the record) or the return (<c>_wh_collective_return</c>: the return point, and the record's cursor flagged for
/// its catch-up). One statement, so the record and its absence never disagree; the functions run after the write has its
/// row lock, so a batch the write waited on is already counted.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs:H41_SoftDeletedRow_Defer_UndeletedLater_CaughtUpAfterTheUndeleteEventAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveAbsenceWriteTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the row write the store rendered and identifiers quoted by PgIdentifier are formatted in; every value is a bound parameter.")]
public static class CollectiveAbsenceSql {
  private const string MODEL = "wa_model";

  /// <summary>Whether <paramref name="command"/> records an absence (<see cref="Bind"/> bound one), read with a scalar read.</summary>
  /// <param name="command">The store's command.</param>
  /// <returns>True when it does.</returns>
  public static bool IsBound(DbCommand command) {
    ArgumentNullException.ThrowIfNull(command);
    return command.Parameters.Contains(MODEL);
  }

  /// <summary>
  /// Wraps <paramref name="rowWrite"/>, a single <c>INSERT</c> or <c>UPDATE</c> of the record with no <c>RETURNING</c>, so
  /// it records the absence too. The statement returns how many records the write affected, read with a scalar read.
  /// </summary>
  /// <param name="rowWrite">The record write.</param>
  /// <param name="schema">The schema of the absence functions, or null for unqualified names.</param>
  /// <returns>The statement.</returns>
  public static string Wrap(string rowWrite, string? schema) {
    ArgumentException.ThrowIfNullOrWhiteSpace(rowWrite);
    return $"WITH wa_w AS ({rowWrite} RETURNING id), {Ctes("wa_w", schema)} SELECT (SELECT count(*) FROM wa_w)::int{TAIL}";
  }

  /// <summary>
  /// The departure and return of the record <paramref name="source"/> returns (its <c>id</c>), as two common table
  /// expressions the statement's final <c>SELECT</c> reads through <see cref="TAIL"/>, so they run whenever it does.
  /// </summary>
  /// <param name="source">The common table expression of the record write.</param>
  /// <param name="schema">The schema of the absence functions, or null for unqualified names.</param>
  /// <returns>The two expressions, comma separated.</returns>
  internal static string Ctes(string source, string? schema) {
    var depart = PgIdentifier.Qualify(schema, "_wh_collective_depart");
    var ret = PgIdentifier.Qualify(schema, "_wh_collective_return");
    return $"wa_d AS (SELECT {depart}(@{MODEL}, w.id, @wa_life, @wa_kind::smallint, @wa_tenant, @wa_left, @wa_left_cs, @wa_types, "
      + $"@wa_deferred::uuid[]) AS x FROM {source} w WHERE @wa_departs), "
      + $"wa_r AS (SELECT {ret}(@{MODEL}, w.id, @wa_return, @wa_perspective) AS x FROM {source} w WHERE @wa_return::uuid IS NOT NULL OR @wa_recreates)";
  }

  /// <summary>The <c>FROM</c> of the final <c>SELECT</c> that makes <see cref="Ctes"/> run.</summary>
  internal const string TAIL = " FROM (SELECT count(*) FROM wa_d) wa_dc, (SELECT count(*) FROM wa_r) wa_rc";

  /// <summary>Binds <paramref name="change"/>'s parameters to the store's command; nothing for no change.</summary>
  /// <param name="command">The command running <see cref="Wrap"/>'s statement.</param>
  /// <param name="change">The absence, or null for a write that records none.</param>
  public static void Bind(DbCommand command, CollectiveRowAbsenceChange? change) {
    ArgumentNullException.ThrowIfNull(command);
    if (change is null) {
      return;
    }
    var departure = change.Departure;
    command.Parameters.Add(new NpgsqlParameter(MODEL, NpgsqlDbType.Text) { Value = change.ModelName });
    command.Parameters.Add(new NpgsqlParameter("wa_types", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = change.CollectiveTypes.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("wa_perspective", NpgsqlDbType.Text) { Value = change.PerspectiveName });
    command.Parameters.Add(new NpgsqlParameter("wa_departs", NpgsqlDbType.Boolean) { Value = departure is not null });
    command.Parameters.Add(new NpgsqlParameter("wa_life", NpgsqlDbType.Uuid) { Value = departure?.LifeId ?? Guid.Empty });
    command.Parameters.Add(new NpgsqlParameter("wa_kind", NpgsqlDbType.Smallint) { Value = (short)(departure?.Kind ?? 0) });
    command.Parameters.Add(new NpgsqlParameter("wa_tenant", NpgsqlDbType.Text) { Value = (object?)departure?.Tenant ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("wa_left", NpgsqlDbType.Uuid) { Value = (object?)departure?.LeftEventId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("wa_left_cs", NpgsqlDbType.Bigint) { Value = (object?)departure?.LeftCommitSequence ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("wa_return", NpgsqlDbType.Uuid) { Value = (object?)change.ReturnEventId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("wa_deferred", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = change.Deferred.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("wa_recreates", NpgsqlDbType.Boolean) { Value = change.Recreates });
  }
}
