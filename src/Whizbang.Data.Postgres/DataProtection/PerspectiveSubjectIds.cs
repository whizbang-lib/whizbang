// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The one way a protected read model's table becomes its own erasure locator (#2980): a <c>subject_ids uuid[]</c> column,
/// its GIN index and the trigger that fills it on every write. The startup step applies it to each live table, and the
/// blue-green rebuild applies it to each shadow table as it creates it, so a table swapped in records its subjects from its
/// first row.
/// </summary>
/// <remarks>
/// The trigger's arguments say where each subject id is stored: <c>j:</c> and its name in the document, or <c>c:</c> and
/// its column when it is a physical field kept out of the document.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only identifiers are formatted in: the schema prefix, quoted; table names from the generated registry checked as bare identifiers; an index name built from a hash; and the trigger's arguments, quoted as literals. Every value is a bound parameter.")]
internal static class PerspectiveSubjectIds {
  /// <summary>
  /// The trigger arguments of the model a table stores, or <see langword="null"/> when its model has no protected members
  /// or names no data subject: the tables that record their subjects.
  /// </summary>
  internal static IReadOnlyList<string>? ArgumentsForTable(string table) {
    var model = Whizbang.Core.Perspectives.PerspectiveDocumentModels.GetRegistered()
      .FirstOrDefault(m => string.Equals(m.Table, table, StringComparison.Ordinal))?.Model;
    return model is null ? null : ArgumentsFor(model);
  }

  /// <summary>The trigger arguments of <paramref name="model"/>, or <see langword="null"/> when it records no subjects.</summary>
  internal static IReadOnlyList<string>? ArgumentsFor(Type model) {
    if (!ProtectedTypes.IsDocument(model)) {
      return null;
    }
    var sources = ProtectedTypes.SubjectSourcesOf(model);
    return sources.Count == 0 ? null : [.. sources.Select(static s => s.Column is { } column ? "c:" + column : "j:" + s.JsonName)];
  }

  /// <summary>The name of the index a table's <c>subject_ids</c> column is indexed by, from the live table's name.</summary>
  internal static string IndexName(string liveTable) =>
    "wh_sid_" + ((ulong)FnvHash64.Compute(liveTable)).ToString("x16", System.Globalization.CultureInfo.InvariantCulture);

  /// <summary>
  /// Whether <paramref name="table"/> already has the column, the index named for <paramref name="liveTable"/> and the
  /// trigger with these arguments: read from the catalog, taking no lock.
  /// </summary>
  internal static async Task<bool> IsCurrentAsync(
      NpgsqlConnection connection, string prefix, string table, string liveTable, IReadOnlyList<string> arguments, CancellationToken cancellationToken) {
    var qualified = prefix + PgIdentifier.RequireBare(table, nameof(table));
    await using var check = new WhizbangNpgsqlCommand($"""
      SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = '{qualified}'::regclass AND attname = 'subject_ids' AND NOT attisdropped)
        AND EXISTS (SELECT 1 FROM pg_class i JOIN pg_index x ON x.indexrelid = i.oid WHERE x.indrelid = '{qualified}'::regclass AND i.relname = $1)
        AND EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = '{qualified}'::regclass AND tgname = 'wh_subject_ids'
          AND pg_get_triggerdef(oid) LIKE '%' || $2 || '%')
      """, connection);
    check.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = IndexName(liveTable) });
    check.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = $"wh_perspective_row_subject_ids({_literals(arguments)})" });
    return (bool)(await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>
  /// Gives <paramref name="table"/> the column, the index (named for <paramref name="liveTable"/>, so a shadow takes the
  /// live table's name for it, or keeps the one it copied) and the trigger, in <paramref name="transaction"/>. Opens with
  /// ALTER TABLE, whose exclusive lock makes a second instance doing the same wait. Every statement is idempotent.
  /// </summary>
  internal static async Task ApplyAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, string prefix, string table, string liveTable,
      IReadOnlyList<string> arguments, CancellationToken cancellationToken) {
    var qualified = prefix + PgIdentifier.RequireBare(table, nameof(table));
    // A shadow copied the live table's index (LIKE ... INCLUDING ALL); a second one on the same column is not built.
    await using var command = new WhizbangNpgsqlCommand($"""
      ALTER TABLE {qualified} ADD COLUMN IF NOT EXISTS subject_ids UUID[];
      DO $$ BEGIN
        IF NOT EXISTS (SELECT 1 FROM pg_index x JOIN pg_attribute a ON a.attrelid = x.indrelid AND a.attnum = ANY(x.indkey)
                       WHERE x.indrelid = '{qualified}'::regclass AND a.attname = 'subject_ids') THEN
          CREATE INDEX IF NOT EXISTS {IndexName(liveTable)} ON {qualified} USING GIN (subject_ids) WHERE subject_ids IS NOT NULL;
        END IF;
      END $$;
      CREATE OR REPLACE TRIGGER wh_subject_ids BEFORE INSERT OR UPDATE OF data ON {qualified}
        FOR EACH ROW EXECUTE FUNCTION {prefix}wh_perspective_row_subject_ids({_literals(arguments)});
      """, connection, transaction);
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static string _literals(IReadOnlyList<string> arguments) =>
    string.Join(", ", arguments.Select(static a => "'" + a.Replace("'", "''", StringComparison.Ordinal) + "'"));
}
