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
/// Runs on every instance after <c>Migrate</c>, blocking. A table that already has the column, its index and the trigger
/// as declared is only read from the catalog, so a normal start takes no lock. Otherwise the changes run in one transaction
/// that the column's change opens with the table's exclusive lock, so instances starting together take turns, and as the
/// schema role when one is configured, since it owns the tables. Every statement is idempotent. The
/// trigger is <c>wh_perspective_row_subject_ids</c> (migration 1176), given the model's subject id member names.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only identifiers are formatted in: the schema prefix, quoted, table names from the generated registry checked as bare identifiers, an index name built from a hash, and the trigger's arguments, quoted as literals. Every value is a bound parameter.")]
public sealed class PerspectiveSubjectIdsStartupStep : IStartupStep {
  private readonly Func<Target> _target;
  private Target? _resolved;

  /// <summary>Creates the step over a database it reaches with one connection for both the schema change and the fill.</summary>
  /// <param name="openConnection">Opens a connection to the service's database.</param>
  /// <param name="schema">The schema, unquoted; null resolves names through the connection's search path.</param>
  public PerspectiveSubjectIdsStartupStep(Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection, string? schema) {
    ArgumentNullException.ThrowIfNull(openConnection);
    _target = () => new Target(openConnection, openConnection, schema);
  }

  // The drivers resolve their connections only when the step runs: listing the startup steps reaches no database.
  internal PerspectiveSubjectIdsStartupStep(Func<Target> target) => _target = target;

  /// <summary>Where the step works: the connection that changes the tables (the schema role, when one is configured), the
  /// one that fills the rows, and the schema.</summary>
  internal sealed record Target(
    Func<CancellationToken, ValueTask<NpgsqlConnection>> OpenForSchema, Func<CancellationToken, ValueTask<NpgsqlConnection>> Open,
    string? Schema) {
    public string Prefix { get; } = Schema is null ? string.Empty : SqlText.Identifier(Schema) + ".";
  }

  /// <summary>Where the step works, resolved once, when it first runs.</summary>
  internal Target Here => _resolved ??= _target();

  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "PerspectiveSubjectIds";


  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() {
    Name = STEP_NAME,
    // After the migrations, which create the trigger's function.
    DependsOn = [FrameworkStartupSteps.MIGRATE],
    Blocking = true,
  };

  /// <summary>How many rows one backfill statement fills.</summary>
  public const int BACKFILL_BATCH = 1000;

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    var tables = 0;
    foreach (var (table, arguments) in Tables()) {
      await _ensureAsync(table, arguments, cancellationToken).ConfigureAwait(false);
      await _backfillAsync(table, cancellationToken).ConfigureAwait(false);
      tables++;
    }
    return new StartupStepReport(StartupStepOutcome.Completed,
      $"{tables.ToString(System.Globalization.CultureInfo.InvariantCulture)} read model table(s) record their subjects");
  }

  /// <summary>Each table whose model has protected members and names a data subject, with its trigger's arguments.</summary>
  internal static IReadOnlyList<(string Table, IReadOnlyList<string> Arguments)> Tables() =>
    [.. Whizbang.Core.Perspectives.PerspectiveDocumentModels.GetRegistered()
      .Select(static m => (m.Table, Arguments: PerspectiveSubjectIds.ArgumentsFor(m.Model)))
      .Where(static t => t.Arguments is not null)
      .Select(static t => (t.Table, t.Arguments!))
      .OrderBy(static t => t.Table, StringComparer.Ordinal)];

  // A table that is already current is only read from the catalog, so a normal start takes no lock.
  private async Task _ensureAsync(string table, IReadOnlyList<string> arguments, CancellationToken cancellationToken) {
    await using var connection = await Here.OpenForSchema(cancellationToken).ConfigureAwait(false);
    if (await PerspectiveSubjectIds.IsCurrentAsync(connection, Here.Prefix, table, table, arguments, cancellationToken).ConfigureAwait(false)) {
      return;
    }
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await PerspectiveSubjectIds.ApplyAsync(connection, transaction, Here.Prefix, table, table, arguments, cancellationToken).ConfigureAwait(false);
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
  }

  // Rows written before the trigger, in id order and batches: rewriting a row's document fires the trigger, the one place
  // that knows where each subject id is stored. A row that names no subject stays NULL and is passed by.
  private async Task _backfillAsync(string table, CancellationToken cancellationToken) {
    var qualified = Here.Prefix + PgIdentifier.RequireBare(table, nameof(table));
    await using var connection = await Here.Open(cancellationToken).ConfigureAwait(false);
    var after = Guid.Empty;
    while (true) {
      await using var command = new WhizbangNpgsqlCommand($"""
        WITH batch AS (
          SELECT id FROM {qualified} WHERE subject_ids IS NULL AND id > $1 ORDER BY id LIMIT $2),
        filled AS (
          UPDATE {qualified} t SET data = t.data FROM batch WHERE t.id = batch.id RETURNING t.id)
        SELECT id FROM batch ORDER BY id DESC LIMIT 1
        """, connection);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = after });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = BACKFILL_BATCH });
      if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid last) {
        return;
      }
      after = last;
    }
  }
}
