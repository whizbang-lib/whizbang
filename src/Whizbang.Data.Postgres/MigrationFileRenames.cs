// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The pre-migration step that carries a shipped migration's ledger row over to the file's new name when the file is
/// renumbered, so a database that applied it under the old name neither applies it again nor reads it as a change
/// another release made.
/// </summary>
/// <remarks>
/// <para>
/// The ledger (<c>wh_schema_migrations</c>) identifies a migration by its file name and decides whether to run it by
/// the content hash recorded under that name. A renamed file would have no row under its new name, so it would run
/// again, pull every later definition of its objects back in after it (the redefinition closure), and leave a row
/// under a name no build defines. This step renames the row in place before the ledger is read: the content hash, who
/// applied it (<c>applied_version_id</c>, which the ledger's trigger keeps on any write that leaves the hash alone),
/// its status and its reversal (<c>reversal</c>, <c>down_sql</c>) are the row's, unchanged. The renamed file's content
/// is byte for byte the old one's, so its hash matches and nothing runs.
/// </para>
/// <para>
/// A row is renamed only while no row holds the new name, so the step is idempotent and two instances starting
/// together rename once. Each driver runs it inside its migration lock and before it reads the ledger to decide what to
/// run, beside the legacy hash rewrite (<see cref="MigrationHashUpgrade"/>).
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/migrations#a-renumbered-migration</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MigrationFileRenameTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/MigrationFileRenameSqlTests.cs</tests>
public static class MigrationFileRenames {
  /// <summary>
  /// Every shipped migration file that was renamed, old name to new, as the EF Core pass records it (with ".sql"; the Dapper
  /// initializer's name without it is renamed too). 1176: two migrations shipped under one number; the second in run
  /// order took 1177, which keeps the order both ran in.
  /// </summary>
  public static IReadOnlyDictionary<string, string> Renamed { get; } = new Dictionary<string, string>(StringComparer.Ordinal) {
    ["1176_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql"] =
      "1177_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql",
  };

  /// <summary>
  /// Renames each ledger row recorded under an old name of <see cref="Renamed"/> to its new name, where no row holds
  /// the new name yet.
  /// </summary>
  /// <param name="connection">An open connection, inside the caller's migration lock (and its transaction, when it has one).</param>
  /// <param name="schema">The schema holding <c>wh_schema_migrations</c>; <c>public</c> or empty leaves the name unqualified.</param>
  /// <param name="logger">Optional; told how many rows were renamed when there were any.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many rows were renamed.</returns>
  public static Task<int> ApplyAsync(
      NpgsqlConnection connection, string schema, ILogger? logger = null, CancellationToken cancellationToken = default) =>
    ApplyAsync(connection, schema, Renamed, logger, cancellationToken);

  /// <summary>Renames each ledger row recorded under an old name of <paramref name="renamed"/>, as <see cref="ApplyAsync(NpgsqlConnection, string, ILogger?, CancellationToken)"/>.</summary>
  /// <param name="connection">An open connection, inside the caller's migration lock.</param>
  /// <param name="schema">The schema holding <c>wh_schema_migrations</c>.</param>
  /// <param name="renamed">Old name to new.</param>
  /// <param name="logger">Optional; told how many rows were renamed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many rows were renamed.</returns>
  public static async Task<int> ApplyAsync(
      NpgsqlConnection connection, string schema, IReadOnlyDictionary<string, string> renamed, ILogger? logger = null,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(renamed);
    if (renamed.Count == 0) {
      return 0;
    }
    var ledger = PgIdentifier.Qualify(schema, "wh_schema_migrations");
#pragma warning disable S2077 // The schema cannot be a bind parameter; PgIdentifier.Qualify quotes it. Every value is bound.
    await using var command = SchemaCommandTimeout.Apply(new WhizbangNpgsqlCommand(
      $"""
      UPDATE {ledger} AS m
      SET file_name = r.new_name
      FROM unnest($1::text[], $2::text[]) AS r(old_name, new_name)
      WHERE m.file_name = r.old_name
        AND NOT EXISTS (SELECT 1 FROM {ledger} n WHERE n.file_name = r.new_name)
      """, connection));
#pragma warning restore S2077
    // The EF Core pass records a file by its resource name (".sql"), the Dapper initializer by its name without the
    // extension: each pair is renamed in both forms.
    var pairs = renamed.SelectMany(r => new[] { (r.Key, r.Value), (_bare(r.Key), _bare(r.Value)) }).Distinct().ToList();
    command.Parameters.AddWithValue(pairs.Select(p => p.Item1).ToArray());
    command.Parameters.AddWithValue(pairs.Select(p => p.Item2).ToArray());
    var count = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    if (count > 0 && logger is not null) {
      MigrationFileRenamesLog.Renamed(logger, count, schema);
    }
    return count;
  }

  private static string _bare(string name) =>
    name.EndsWith(".sql", StringComparison.Ordinal) ? name[..^".sql".Length] : name;
}

/// <summary>Source-generated logging for the migration file rename.</summary>
internal static partial class MigrationFileRenamesLog {
  [LoggerMessage(
      EventId = 1649,
      Level = LogLevel.Information,
      Message = "Carried {Count} migration ledger row(s) in schema {Schema} over to their files' new names; the files did "
              + "not change, so none is applied again")]
  public static partial void Renamed(ILogger logger, int count, string schema);
}
