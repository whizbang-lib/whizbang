// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Makes each protected read model its own erasure locator (#2980): the table of every perspective model with protected
/// members and a data subject id gets a <c>subject_ids uuid[]</c> column, GIN-indexed like <c>wh_event_store.subject_ids</c>,
/// that a trigger fills from the model's subject id members on every insert and update, whatever writes the row. Rows
/// written before the column existed are filled once, in batches. The erasure cascade then finds a subject's rows by it,
/// whatever stream a row is keyed by.
/// </summary>
/// <remarks>
/// Runs on every instance after <c>Migrate</c>, blocking, under a transaction-level advisory lock so instances starting
/// together take turns; every statement is idempotent. The trigger is <c>wh_perspective_row_subject_ids</c> (migration
/// 1091), given the model's subject id member names.
/// </remarks>
/// <param name="openConnection">Opens a connection to the service's database.</param>
/// <param name="schema">The schema, unquoted; null resolves names through the connection's search path.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only identifiers are formatted in: the schema prefix, quoted, table names from the generated registry checked as bare identifiers, an index name built from a hash, and the trigger's arguments, quoted as literals. Every value is a bound parameter.")]
public sealed class PerspectiveSubjectIdsStartupStep(Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection, string? schema)
  : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "PerspectiveSubjectIds";

  private readonly Func<CancellationToken, ValueTask<NpgsqlConnection>> _open =
    openConnection ?? throw new ArgumentNullException(nameof(openConnection));
  private readonly string _prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, Blocking = true };

  /// <summary>How many rows one backfill statement fills.</summary>
  public const int BACKFILL_BATCH = 1000;

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    var tables = 0;
    foreach (var (table, names) in Tables()) {
      await _ensureAsync(table, names, cancellationToken).ConfigureAwait(false);
      await _backfillAsync(table, names, cancellationToken).ConfigureAwait(false);
      tables++;
    }
    return new StartupStepReport(StartupStepOutcome.Completed,
      $"{tables.ToString(System.Globalization.CultureInfo.InvariantCulture)} read model table(s) record their subjects");
  }

  /// <summary>
  /// Each table whose model has protected members and names a data subject, with the names its subject id members are
  /// stored under: the tables that get the column.
  /// </summary>
  internal static IReadOnlyList<(string Table, IReadOnlyList<string> Names)> Tables() =>
    [.. Whizbang.Core.Perspectives.PerspectiveDocumentModels.GetRegistered()
      .Where(static m => ProtectedTypes.IsDocument(m.Model) && ProtectedTypes.SubjectJsonNamesOf(m.Model).Count > 0)
      .Select(static m => (m.Table, ProtectedTypes.SubjectJsonNamesOf(m.Model)))
      .OrderBy(static t => t.Table, StringComparer.Ordinal)];

  // The column, its index and the trigger, under a transaction-level advisory lock: instances starting together take turns.
  private async Task _ensureAsync(string table, IReadOnlyList<string> names, CancellationToken cancellationToken) {
    var qualified = _prefix + PgIdentifier.RequireBare(table, nameof(table));
    var index = "wh_sid_" + ((ulong)FnvHash64.Compute(table)).ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    var arguments = string.Join(", ", names.Select(static n => "'" + n.Replace("'", "''", StringComparison.Ordinal) + "'"));
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using (var command = new NpgsqlCommand($"""
        SELECT pg_advisory_xact_lock({FnvHash64.Compute("whizbang:perspective-subject-ids")});
        ALTER TABLE {qualified} ADD COLUMN IF NOT EXISTS subject_ids UUID[];
        CREATE INDEX IF NOT EXISTS {index} ON {qualified} USING GIN (subject_ids) WHERE subject_ids IS NOT NULL;
        CREATE OR REPLACE TRIGGER wh_subject_ids BEFORE INSERT OR UPDATE OF data ON {qualified}
          FOR EACH ROW EXECUTE FUNCTION {_prefix}wh_perspective_row_subject_ids({arguments});
        """, connection, transaction)) {
      await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
  }

  // Rows written before the trigger, in id order and batches; a row that names no subject stays NULL and is passed by.
  private async Task _backfillAsync(string table, IReadOnlyList<string> names, CancellationToken cancellationToken) {
    var qualified = _prefix + PgIdentifier.RequireBare(table, nameof(table));
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    var after = Guid.Empty;
    while (true) {
      await using var command = new NpgsqlCommand($"""
        WITH batch AS (
          SELECT id FROM {qualified} WHERE subject_ids IS NULL AND id > $1 ORDER BY id LIMIT $2),
        filled AS (
          UPDATE {qualified} t SET subject_ids = {_prefix}_wh_row_subject_ids(t.data, $3)
          FROM batch WHERE t.id = batch.id RETURNING t.id)
        SELECT id FROM batch ORDER BY id DESC LIMIT 1
        """, connection);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = after });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = BACKFILL_BATCH });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = names.ToArray() });
      if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid last) {
        return;
      }
      after = last;
    }
  }
}
