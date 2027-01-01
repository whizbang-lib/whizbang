// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// One key a perspective document holds under the serializer's name that the model reads under another: the object
/// that holds it, the key the atomic upsert wrote before the model was aligned and the key the model reads.
/// </summary>
/// <param name="Column">The jsonb column the document lives in.</param>
/// <param name="Parent">
/// The keys from the column's root to the object holding the key, by the model's names, with
/// <see cref="TemporalPath.COLLECTION"/> for every element of a collection.
/// </param>
/// <param name="OldKey">The serializer's key.</param>
/// <param name="NewKey">The model's key.</param>
/// <docs>fundamentals/perspectives/document-keys</docs>
public readonly record struct DocumentKeyMove(string Column, ImmutableArray<string> Parent, string OldKey, string NewKey) {
  /// <summary>The move as text, for the journal name and a log line: <c>column:parent.path:Old-&gt;New</c>.</summary>
  public override string ToString() =>
    Parent.IsEmpty ? $"{Column}:{OldKey}->{NewKey}" : $"{Column}:{string.Join(".", Parent)}:{OldKey}->{NewKey}";

  /// <inheritdoc/>
  public bool Equals(DocumentKeyMove other) =>
    string.Equals(Column, other.Column, StringComparison.Ordinal)
    && Parent.AsSpan().SequenceEqual(other.Parent.AsSpan(), StringComparer.Ordinal)
    && string.Equals(OldKey, other.OldKey, StringComparison.Ordinal)
    && string.Equals(NewKey, other.NewKey, StringComparison.Ordinal);

  /// <inheritdoc/>
  public override int GetHashCode() {
    var hash = new HashCode();
    hash.Add(Column, StringComparer.Ordinal);
    foreach (var segment in Parent.AsSpan()) {
      hash.Add(segment, StringComparer.Ordinal);
    }
    hash.Add(OldKey, StringComparer.Ordinal);
    hash.Add(NewKey, StringComparer.Ordinal);
    return hash.ToHashCode();
  }
}

/// <summary>One table's document-key rewrite: its journal name, its table and the statement that converts one batch.</summary>
/// <param name="Name">The journal name, <c>document-key:&lt;table&gt;:&lt;shape&gt;</c>.</param>
/// <param name="Table">The table.</param>
/// <param name="Sql">The <c>DO</c> block that converts one batch.</param>
/// <docs>fundamentals/perspectives/document-keys</docs>
public sealed record DocumentKeyRewriteTable(string Name, string Table, string Sql);

/// <summary>
/// The stored-form rewrite that moves a perspective document member from the key the atomic upsert's serializer wrote it
/// under to the key Entity Framework's model reads it under, for a model aligned with
/// <see cref="DocumentKeyAlignment.AlignWithModel"/>, the default (#3139).
/// </summary>
/// <remarks>
/// <para>
/// Before a model is aligned, the atomic upsert wrote a renamed member under the serializer's key
/// (<c>[JsonPropertyName]</c>, or the C# name when the model renames it fluently), and Entity Framework reads, queries
/// and writes the model's key. Once aligned, both write the model's key; a document written before keeps the
/// serializer's, and Entity Framework reads that member as missing. This moves those keys once per table. A model that
/// opts out with <see cref="DocumentKeyAlignment.Refuse"/> is refused rather than aligned, so none of these move for it.
/// </para>
/// <para>
/// It also moves the keys Entity Framework itself wrote under the C# name, on a tracked save of an earlier release, for a
/// nested object or collection renamed only by <c>[JsonPropertyName]</c>: the options extension's convention now gives
/// such a member the attribute's name, so the model reads it there whatever the alignment (a member the context names
/// with <c>HasJsonPropertyName</c> is not one; Entity Framework always wrote that name).
/// </para>
/// <para>
/// The keys come from the model, never from a list: every mismatch <see cref="DocumentKeyAgreement.MismatchesOf"/>
/// reports against the persistence profile, at any depth and inside collections. Parents come before their children, and
/// a child's path names its parent by the model's key, so one update moves both.
/// </para>
/// <para>
/// Each statement converts one batch in primary-key order on <see cref="BatchedRewriteRunner"/>, the same runner and
/// journal as <see cref="StrongIdScalarRewrite"/>: each batch its own transaction under the rewrite's own lock, the key
/// it reached recorded in <c>resume_key</c>, settled by the first complete pass that moves nothing. A row holding both
/// keys keeps both, so no value is overwritten.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyRewriteIntegrationTests.cs</tests>
public static class DocumentKeyRewrite {
  /// <summary>The journal name's prefix and the journal row's kind.</summary>
  public const string KIND = "document-key";

  /// <summary>The rows one batch reads.</summary>
  public const int BATCH_SIZE = 1000;

  private const string END_IF = "  END IF;\n";
  private const string RETURN = "    RETURN;\n";

  /// <summary>The rewrites for every perspective table whose aligned model moves a key, in table order.</summary>
  /// <param name="model">The context's model.</param>
  /// <param name="schema">The schema the tables live in.</param>
  /// <param name="batchSize">The rows one batch reads.</param>
  /// <returns>
  /// One entry per table with a key to move: the serializer's keys of an aligned model's mismatches, and the C# names a
  /// tracked save of an earlier release wrote for a nested member renamed by <c>[JsonPropertyName]</c>, which the options
  /// extension's convention now gives the attribute's name.
  /// </returns>
  public static ImmutableArray<DocumentKeyRewriteTable> ForModel(IModel model, string schema, int batchSize = BATCH_SIZE) {
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(schema);

    // A model that opts out is refused, never aligned, so only the attribute renames move for it.
    var aligned = DocumentKeyAlignmentModelExtensions.AlignmentOf(model) == DocumentKeyAlignment.AlignWithModel;
    var mismatches = aligned ? DocumentKeyAgreement.MismatchesOf(model, PerspectiveDocumentSerialization.Options) : [];
    var byRow = mismatches
      .Select(static m => (m.RowType, Depth: m.ModelParentPath.Length, m.Column, m.MemberPath,
        Move: new DocumentKeyMove(m.Column, m.ModelParentPath, m.SerializerKey, m.ModelKey)))
      .Concat(DocumentKeyAgreement.AttributeRenamesOf(model)
        .Select(static r => (r.RowType, Depth: r.ModelParentPath.Length, r.Column, r.MemberPath,
          Move: new DocumentKeyMove(r.Column, r.ModelParentPath, r.OldKey, r.NewKey))))
      .GroupBy(static m => m.RowType)
      .ToDictionary(static g => g.Key, static g => g.ToList());

    var tables = ImmutableArray.CreateBuilder<DocumentKeyRewriteTable>();
    foreach (var entityType in model.GetEntityTypes()) {
      if (!byRow.TryGetValue(entityType.ClrType, out var found) || PerspectiveRowTables.TableOf(entityType) is not { } table) {
        continue;
      }
      // Parents first, so a child's path, which names its parent by the model's key, finds the parent already moved.
      ImmutableArray<DocumentKeyMove> moves = [.. found
        .OrderBy(static m => m.Depth)
        .ThenBy(static m => m.Column, StringComparer.Ordinal)
        .ThenBy(static m => m.MemberPath, StringComparer.Ordinal)
        .Select(static m => m.Move)];
      var key = entityType.FindPrimaryKey()!.Properties[0];
      tables.Add(new DocumentKeyRewriteTable(
        JournalName(table, moves), table, StatementFor(schema, table, moves, key.GetColumnName(), key.GetColumnType(), batchSize)));
    }

    tables.Sort(static (a, b) => string.CompareOrdinal(a.Table, b.Table));
    return tables.ToImmutable();
  }

  /// <summary>The key moves of one row type's mismatches, parents first.</summary>
  /// <param name="mismatches">The row's mismatches.</param>
  /// <returns>The moves, shallowest first, then by column and member path.</returns>
  public static ImmutableArray<DocumentKeyMove> MovesOf(IEnumerable<DocumentKeyMismatch> mismatches) {
    ArgumentNullException.ThrowIfNull(mismatches);

    return [.. mismatches
      .OrderBy(static m => m.ModelParentPath.Length)
      .ThenBy(static m => m.Column, StringComparer.Ordinal)
      .ThenBy(static m => m.MemberPath, StringComparer.Ordinal)
      .Select(static m => new DocumentKeyMove(m.Column, m.ModelParentPath, m.SerializerKey, m.ModelKey))];
  }

  /// <summary>The journal name of a table's rewrite: the table and a hash of its moves, so a new move rescans.</summary>
  /// <param name="table">The table.</param>
  /// <param name="moves">Its moves.</param>
  /// <returns>The name.</returns>
  public static string JournalName(string table, ImmutableArray<DocumentKeyMove> moves) {
    var shape = string.Join("|", moves.Select(static m => m.ToString()));
    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(shape)))[..12];
    return $"{KIND}:{table}:{hash}";
  }

  /// <summary>
  /// Why the rewrite must wait, as a batched rewrite's hold asks it: an instance of another release is live and may still
  /// write the serializer's keys behind a settled table. Null when the process cannot say which instance and release it
  /// is, so nothing is held for want of an answer.
  /// </summary>
  /// <param name="services">The process's services.</param>
  /// <param name="schema">The schema the instance registry lives in.</param>
  /// <returns>The hold, or null.</returns>
  public static Func<NpgsqlConnection, CancellationToken, Task<string?>>? FleetHold(IServiceProvider? services, string schema) {
    if (services?.GetService<ILibraryVersionProvider>() is not { } version
        || services.GetService<IServiceInstanceProvider>() is not { } instance) {
      return null;
    }
    return async (connection, cancellationToken) => {
      var others = await FleetVersions.OtherLiveVersionsAsync(
        connection, schema, instance.InstanceId, version.LibraryVersion, cancellationToken).ConfigureAwait(false);
      return others.Count == 0 ? null : "instances of another release are live: " + string.Join(", ", others);
    };
  }

  /// <summary>
  /// The statement that converts one batch of one table, from the primary key the journal says the last batch reached,
  /// and records where it stopped. Run in a transaction of its own by <see cref="BatchedRewriteRunner"/>.
  /// </summary>
  /// <param name="schema">The schema the table lives in.</param>
  /// <param name="table">The table.</param>
  /// <param name="moves">Its key moves, parents first.</param>
  /// <param name="keyColumn">The table's primary key column, the order the batches walk.</param>
  /// <param name="keyType">That column's store type.</param>
  /// <param name="batchSize">The rows one batch reads.</param>
  /// <returns>A <c>DO</c> block.</returns>
  public static string StatementFor(
      string schema, string table, ImmutableArray<DocumentKeyMove> moves, string keyColumn, string keyType,
      int batchSize = BATCH_SIZE) {
    ArgumentNullException.ThrowIfNull(schema);
    ArgumentNullException.ThrowIfNull(table);
    ArgumentNullException.ThrowIfNull(keyColumn);
    ArgumentNullException.ThrowIfNull(keyType);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

    var quotedSchema = SqlText.Identifier(schema);
    var qualifiedTable = $"{quotedSchema}.{SqlText.Identifier(table)}";
    var journal = $"{quotedSchema}.{StoredFormMigrationSql.JOURNAL}";
    var tableLiteral = SqlText.Literal(table);
    var name = SqlText.Literal(JournalName(table, moves));
    var key = SqlText.Identifier(keyColumn);
    var row = $"WHERE name = {name}";

    // Each column once, its moves applied parents first (the innermost call is the first move): one update per row.
    var rewrites = moves.GroupBy(r => r.Column).Select(column => {
      var quoted = SqlText.Identifier(column.Key);
      var rewritten = column.Aggregate(quoted, (inner, move) =>
        $"{quotedSchema}.wh_rename_json_key_at({inner}, ARRAY[{string.Join(",", move.Parent.Select(SqlText.Literal))}]::text[], "
        + $"{SqlText.Literal(move.OldKey)}, {SqlText.Literal(move.NewKey)})");
      return (Column: quoted, Rewritten: rewritten);
    }).ToList();

    var sb = new StringBuilder();
    sb.Append("DO $wb$\n");
    sb.Append("DECLARE\n");
    sb.Append("  v_settled timestamptz;\n");
    sb.Append("  v_resume text;\n");
    sb.Append("  v_pass bigint;\n");
    sb.Append("  v_count bigint;\n");
    sb.Append(CultureInfo.InvariantCulture, $"  v_last {keyType};\n");
    sb.Append(CultureInfo.InvariantCulture, $"  v_next {keyType};\n");
    sb.Append("BEGIN\n");
    sb.Append(CultureInfo.InvariantCulture, $"  IF to_regclass({SqlText.Literal(journal)}) IS NULL THEN\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"    RAISE NOTICE USING MESSAGE = format('%s: document keys: no journal yet, nothing to move', {tableLiteral});\n");
    sb.Append(RETURN);
    sb.Append(END_IF);
    sb.Append(CultureInfo.InvariantCulture,
      $"  INSERT INTO {journal} (name, table_name, kind) VALUES ({name}, {tableLiteral}, {SqlText.Literal(KIND)}) ON CONFLICT (name) DO NOTHING;\n");
    // Locked, so a second session converting this table waits here and then reads the key the first recorded.
    sb.Append(CultureInfo.InvariantCulture,
      $"  SELECT settled_at, resume_key, pass_rows_converted INTO v_settled, v_resume, v_pass FROM {journal} {row} FOR UPDATE;\n");
    sb.Append("  IF v_settled IS NOT NULL THEN\n");
    sb.Append(RETURN);
    sb.Append(END_IF);
    sb.Append(CultureInfo.InvariantCulture, $"  IF to_regclass({SqlText.Literal(qualifiedTable)}) IS NULL THEN\n");
    // A table this release has not created yet holds no row under the serializer's key.
    sb.Append(CultureInfo.InvariantCulture,
      $"    UPDATE {journal} SET first_applied_at = coalesce(first_applied_at, now()), last_applied_at = now(), settled_at = now(), resume_key = NULL {row};\n");
    sb.Append(RETURN);
    sb.Append(END_IF);
    sb.Append(CultureInfo.InvariantCulture, $"  v_last := v_resume::{keyType};\n");
    sb.Append(CultureInfo.InvariantCulture,
      // The batch's last key: ORDER BY rather than max(), which has no uuid overload before PostgreSQL 18.
      $"  SELECT b.{key} INTO v_next FROM (SELECT {key} FROM {qualifiedTable} WHERE v_last IS NULL OR {key} > v_last ORDER BY {key} LIMIT {batchSize}) b ORDER BY b.{key} DESC LIMIT 1;\n");
    sb.Append("  IF v_next IS NULL THEN\n");
    sb.Append("    IF v_pass = 0 THEN\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"      UPDATE {journal} SET first_applied_at = coalesce(first_applied_at, now()), last_applied_at = now(), settled_at = now(), resume_key = NULL {row};\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"      RAISE NOTICE USING MESSAGE = format('%s: document keys: a complete pass moved nothing; settled', {tableLiteral});\n");
    sb.Append("    ELSE\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"      UPDATE {journal} SET last_applied_at = now(), resume_key = NULL, pass_rows_converted = 0 {row};\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"      RAISE NOTICE USING MESSAGE = format('%s: document keys: a pass moved %s row(s); another checks for rows written meanwhile', {tableLiteral}, v_pass);\n");
    sb.Append("    END IF;\n");
    sb.Append(RETURN);
    sb.Append(END_IF);
    sb.Append(CultureInfo.InvariantCulture,
      $"  UPDATE {qualifiedTable} SET {string.Join(", ", rewrites.Select(r => $"{r.Column} = {r.Rewritten}"))}\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"    WHERE (v_last IS NULL OR {key} > v_last) AND {key} <= v_next\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"      AND ({string.Join(" OR ", rewrites.Select(r => $"{r.Column} IS DISTINCT FROM {r.Rewritten}"))});\n");
    sb.Append("  GET DIAGNOSTICS v_count = ROW_COUNT;\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"  UPDATE {journal} SET first_applied_at = coalesce(first_applied_at, now()), last_applied_at = now(), resume_key = v_next::text,\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"    pass_rows_converted = pass_rows_converted + v_count, rows_converted = rows_converted + v_count {row};\n");
    sb.Append("  IF v_count > 0 THEN\n");
    sb.Append(CultureInfo.InvariantCulture,
      $"    {IndexStatistics.MarkRewrittenSql(SqlText.Literal(schema), tableLiteral)}\n");
    sb.Append(StoredFormApplier.RecordSql(journal, "name", name, "    "));
    sb.Append(END_IF);
    sb.Append("END\n");
    sb.Append("$wb$;");
    return sb.ToString();
  }
}
