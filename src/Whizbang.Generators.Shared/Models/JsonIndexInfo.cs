// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// The store type a JSON-only field's extraction is cast to before it can be indexed.
/// </summary>
/// <remarks>
/// <para>
/// Two constraints decide this list and both are measured rather than assumed. An index has to be
/// built from an immutable expression, and the cast out of text is immutable for these types and
/// stable for a timestamp or a date, which PostgreSQL refuses to index at all. And the expression has
/// to be the one the query produces, character for character in effect, because an index on a
/// different expression is simply a different index and the planner will not use it.
/// </para>
/// <para>
/// That second constraint is why these mirror Entity Framework's casts rather than being chosen for
/// tidiness. An <c>int</c> is extracted as <c>integer</c> and not as <c>bigint</c>, even though
/// either would hold the value, because an index on the wrong one of those two goes unused.
/// </para>
/// <para>
/// Named after PostgreSQL's own type names rather than the CLR ones they come from, because the
/// mapping is not one to one: a byte and a short both reach <c>int2</c>, and an enumeration reaches
/// whichever integer its underlying type does.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields</docs>
/// <tests>tests/Whizbang.Generators.Tests/JsonIndexGenerationTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/PerspectiveIndexSetupTests.cs</tests>
[SuppressMessage("Naming", "CA1720:Identifier contains type name",
  Justification = "These are PostgreSQL's own type names, which is the point: the member has to "
    + "say which store type the index is built over, and int2, int4 and int8 are how PostgreSQL "
    + "spells those. A CLR-flavoured name would be actively misleading, since the mapping is not "
    + "one to one.")]
public enum JsonIndexCast {
  /// <summary>
  /// No cast. The extraction is already text, and the query compares it without one, so the index
  /// must not add one either.
  /// </summary>
  None = 0,

  /// <summary>A <c>smallint</c>, for a short or a byte.</summary>
  Int2 = 1,

  /// <summary>An <c>integer</c>, for an int and for an enumeration over one.</summary>
  Int4 = 2,

  /// <summary>A <c>bigint</c>, for a long and for an enumeration over an unsigned number.</summary>
  Int8 = 3,

  /// <summary>A <c>numeric</c>, for a decimal.</summary>
  Numeric = 4,

  /// <summary>A <c>real</c>, for a single-precision float.</summary>
  Float4 = 5,

  /// <summary>A <c>double precision</c>, for a double.</summary>
  Float8 = 6,

  /// <summary>A <c>boolean</c>.</summary>
  Bool = 7,

  /// <summary>A <c>uuid</c>, for an identifier.</summary>
  Uuid = 8,

  /// <summary>
  /// A <c>uuid</c> read out of either stored form of a strong id (<c>[WhizbangId]</c>): the UUID string, or the
  /// object <c>{"Value": "&lt;uuid&gt;"}</c> an earlier release wrote.
  /// </summary>
  /// <remarks>
  /// A query reads a strong id this way, so a rewrite of the stored form that has not finished, or a row an earlier
  /// release writes during a rolling deploy, is still found (#2518). The index is built over the same expression, or it
  /// is a different index and the planner never uses it (#2560).
  /// </remarks>
  StrongId = 9,

  /// <summary>A <c>character(1)</c>, for a char.</summary>
  /// <remarks>
  /// A char is stored as the one-character string it is. Entity Framework compares one through this cast, and the
  /// collective predicate compiler reads one through it and casts each bound value to match, so one index answers both
  /// (#2986). An index over the bare text extraction would answer only the collective filter.
  /// </remarks>
  Character = 10,
}

/// <summary>
/// A JSON-only field declared to carry its own index, and what the index is built over.
/// </summary>
/// <remarks>
/// This record uses value equality, which the incremental generator's caching depends on.
/// </remarks>
/// <param name="PropertyName">The property's name on the model.</param>
/// <param name="JsonKey">The key the value is stored under in the document.</param>
/// <param name="Cast">The store type the extraction is cast to, or none for text.</param>
/// <param name="Ordered">Whether the field needs equality, ranges, ordering and null tests answered.</param>
/// <param name="Substring">Whether the field needs substring matching answered.</param>
/// <param name="CaseInsensitive">
/// Whether the comparison folds case, which decides the expression the index is built over rather
/// than which index is built. Both capabilities can be built over either expression.
/// </param>
/// <param name="Superseded">
/// The cast an earlier release built this field's index over, or none. An index whose expression
/// changed under the same name is never rebuilt, so a field whose cast changed takes a new name and
/// the index over the old cast is dropped.
/// </param>
/// <docs>fundamentals/perspectives/physical-fields</docs>
/// <tests>tests/Whizbang.Generators.Tests/JsonIndexGenerationTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/PerspectiveIndexSetupTests.cs</tests>
public sealed record JsonIndexInfo(
    string PropertyName,
    string JsonKey,
    JsonIndexCast Cast,
    bool Ordered,
    bool Substring,
    bool CaseInsensitive,
    JsonIndexCast Superseded = JsonIndexCast.None,
    bool Search = false
);

/// <summary>
/// Renders the SQL an index over a JSON-only field is built from.
/// </summary>
/// <remarks>
/// Kept next to the cast list rather than inside the generator so the expression a test asserts is
/// the expression the generator emits, and so the one place that has to agree with the query
/// translation is a single function.
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields</docs>
/// <tests>tests/Whizbang.Generators.Tests/JsonIndexGenerationTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/JsonIndexSqlScriptTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/PerspectiveIndexSetupTests.cs</tests>
public static class JsonIndexSql {
  /// <summary>The SQL name of a cast target, or null when no cast is applied.</summary>
  public static string? StoreType(JsonIndexCast cast) => cast switch {
    JsonIndexCast.None => null,
    JsonIndexCast.Int2 => "smallint",
    JsonIndexCast.Int4 => "integer",
    JsonIndexCast.Int8 => "bigint",
    JsonIndexCast.Numeric => "numeric",
    JsonIndexCast.Float4 => "real",
    JsonIndexCast.Float8 => "double precision",
    JsonIndexCast.Bool => "boolean",
    JsonIndexCast.Uuid or JsonIndexCast.StrongId => "uuid",
    JsonIndexCast.Character => "character(1)",
    _ => null,
  };

  /// <summary>
  /// The index element for a field, for example <c>((data -&gt;&gt; 'Rank')::integer)</c>.
  /// </summary>
  /// <param name="column">The document column, ordinarily <c>data</c>.</param>
  /// <param name="jsonKey">The key the field is stored under.</param>
  /// <param name="cast">The store type to cast the extraction to.</param>
  /// <returns>One index element, parenthesized.</returns>
  /// <remarks>
  /// <para>
  /// <strong>The caller adds the column-list parentheses:</strong> write
  /// <c>CREATE INDEX … ON tbl (&lt;element&gt;)</c>, which yields
  /// <c>ON tbl (((data -&gt;&gt; 'Rank')::integer))</c>. The doubling is not decoration. PostgreSQL's
  /// grammar admits an expression element only as a parenthesized expression, so a cast applied
  /// outside those parentheses is a syntax error rather than an index.
  /// </para>
  /// <para>
  /// No collation is applied to the text form. A range over text is answered only by an index in the
  /// same collation as the comparison, and the query carries no collation clause, so adding one here
  /// would build an index the planner cannot use for exactly the queries it exists to serve.
  /// </para>
  /// </remarks>
  /// <param name="caseInsensitive">
  /// Whether to build over the folded value. The fold wraps the extraction rather than the cast,
  /// because it is only ever applied to text and text takes no cast. An index folded this way is the
  /// only one a predicate over <c>lower(…)</c> can use, and it is no use at all to a comparison that
  /// respects case, which is why the two are separate declarations rather than one index serving
  /// both.
  /// </param>
  public static string Expression(
      string column, string jsonKey, JsonIndexCast cast, bool caseInsensitive = false) {
    var extraction = $"({column} ->> '{jsonKey}')";

    if (caseInsensitive) {
      return $"(lower{extraction})";
    }

    if (cast == JsonIndexCast.StrongId) {
      return $"({StrongIdRead(extraction)}::uuid)";
    }

    var storeType = StoreType(cast);

    return storeType is null ? extraction : $"({extraction}::{storeType})";
  }

  /// <summary>
  /// The text of a strong id in either stored form, before its cast to uuid:
  /// <c>(CASE WHEN x LIKE '{%' THEN jsonb_extract_path_text(x::jsonb, 'Value') ELSE x END)</c>.
  /// </summary>
  /// <param name="extraction">The parenthesized text extraction, for example <c>(data -&gt;&gt; 'OrderId')</c>.</param>
  /// <returns>The parenthesized expression.</returns>
  /// <remarks>
  /// <para>
  /// The expression Entity Framework's strong-id rewrite produces for a read of the id
  /// (<c>StrongIdToleranceRewriter</c>), and the one the collective predicate compiler writes, term for term: the
  /// planner matches an index by its expression tree, so the casts, the function and the pattern have to be these.
  /// <c>StrongIdJsonIndexUsageTests</c> plans every query shape against the index built from it, on both paths.
  /// </para>
  /// <para>
  /// Every part is immutable (<c>LIKE</c>, the casts to <c>jsonb</c> and <c>uuid</c>, <c>jsonb_extract_path_text</c>),
  /// which is what lets PostgreSQL build an index over it at all.
  /// </para>
  /// </remarks>
  public static string StrongIdRead(string extraction) =>
    $"(CASE WHEN {extraction} LIKE '{{%' THEN jsonb_extract_path_text({extraction}::jsonb, 'Value') ELSE {extraction} END)";

  /// <summary>
  /// Whether an index answers a collective filter on its field: an ordered index over the plain extraction cast to the
  /// field's store type, which is the expression the collective predicate compiler compares for an equality, a
  /// <c>Contains</c>, an ordering and a null test alike (#2823).
  /// </summary>
  /// <param name="index">The field's index declaration.</param>
  /// <returns><c>true</c> when a collective filter on the field can use the index.</returns>
  /// <remarks>
  /// A case-insensitive index is over the folded extraction and a substring or search index answers a different
  /// operator, so neither counts. The collective index analyzer (WHIZ309) asks this, and
  /// <c>CollectiveJsonIndexUsageTests</c> fails when an index it counts is over an expression the compiler does not
  /// compare, and plans every member type's filters against the index.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/CollectiveJsonIndexUsageTests.cs</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/CollectivePredicateIndexAnalyzerTests.cs</tests>
  public static bool AnswersCollectiveFilter(JsonIndexInfo index) => index.Ordered && !index.CaseInsensitive;

  /// <summary>
  /// The index statements a declared field needs, one per kind, idempotent so the schema pass can run
  /// on every start.
  /// </summary>
  /// <param name="index">The field's declaration.</param>
  /// <param name="qualifiedTable">The table, schema-qualified.</param>
  /// <param name="indexPrefix">A prefix making the index names unique to the table.</param>
  /// <returns>One statement per declared kind.</returns>
  /// <remarks>
  /// A trigram index is a wholly different thing from a btree and not a variant of one: a different
  /// access method, a different operator class, and it answers substring matching rather than
  /// ordering. Hence one statement each rather than one statement with options.
  /// </remarks>
  public static IEnumerable<string> CreateStatements(
      JsonIndexInfo index, string qualifiedTable, string indexPrefix) {
    if (index is null) {
      yield break;
    }

    var element = Expression("data", index.JsonKey, index.Cast, index.CaseInsensitive);
    var suffix = index.JsonKey.ToLowerInvariant();

    // The folded index is a different index over a different expression, so it needs a name of its
    // own: a field compared both ways carries one of each, and one name would have the second
    // CREATE INDEX IF NOT EXISTS quietly do nothing.
    var fold = index.CaseInsensitive ? "_ci" : string.Empty;

    // Every name is kept within PostgreSQL's identifier limit. Truncated, the exact and the folded
    // names of a long property became one identifier and the second index was never created.
    if (OrderedIndex(index, qualifiedTable, indexPrefix) is { } ordered) {
      if (index.Superseded != JsonIndexCast.None) {
        // An index whose expression changed under the same name is never rebuilt: IF NOT EXISTS
        // matches by name alone. So the index over the old cast is dropped by its old name, cheaply
        // once it is gone, and the new one carries its store type in its name. The old name is
        // dropped as it was written: PostgreSQL truncates it the same way it did when creating it.
        yield return $"DROP INDEX IF EXISTS {_schemaOf(qualifiedTable)}idx_{indexPrefix}_{suffix}{fold}_json;";
      }

      yield return ordered.Statement;
    }

    if (index.Search) {
      // Over the framework's fold of the raw value, which is exactly what the query side produces for a
      // Contains on this field: wh_fold(value) LIKE wh_fold_pattern(term). Named apart from the plain
      // trigram index because it is a different expression, and a field may carry both.
      yield return $"CREATE INDEX IF NOT EXISTS {PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{suffix}_fold_trgm")} "
          + $"ON {qualifiedTable} USING gin ({_schemaOf(qualifiedTable)}wh_fold(data ->> '{index.JsonKey}') gin_trgm_ops);";
    }

    if (index.Substring) {
      // Needs the trigram extension. The extension statement is not emitted here, per index, but
      // once per script by AppendScript, inside a block the schema pass can skip as a whole when
      // the server refuses the extension.
      yield return $"CREATE INDEX IF NOT EXISTS {PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{suffix}{fold}_trgm")} "
          + $"ON {qualifiedTable} USING gin ({element} gin_trgm_ops);";
    }
  }

  /// <summary>
  /// The btree index a declaration's ordered kind builds, the one whose expression casts the extraction to the
  /// field's type: its name and its statement, or null when the declaration asks for no ordering.
  /// </summary>
  /// <param name="index">The field's declaration.</param>
  /// <param name="qualifiedTable">The table, schema-qualified.</param>
  /// <param name="indexPrefix">The prefix index names carry.</param>
  /// <returns>The name within the identifier limit, and the <c>CREATE INDEX IF NOT EXISTS</c> statement.</returns>
  /// <remarks>
  /// A stored-form type change hands this index to the migration, which drops it when it still casts to the old type
  /// and builds it again from this statement (issue #1007).
  /// </remarks>
  public static (string Name, string Statement)? OrderedIndex(JsonIndexInfo index, string qualifiedTable, string indexPrefix) {
    if (!index.Ordered) {
      return null;
    }

    var suffix = index.JsonKey.ToLowerInvariant();
    var fold = index.CaseInsensitive ? "_ci" : string.Empty;
    var store = index.Superseded == JsonIndexCast.None ? string.Empty : $"_{StoreType(index.Cast)}";
    var name = PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{suffix}{fold}{store}_json");
    var element = Expression("data", index.JsonKey, index.Cast, index.CaseInsensitive);
    return (name, $"CREATE INDEX IF NOT EXISTS {name} ON {qualifiedTable} ({element});");
  }

  /// <summary>The function that drops a promoted field's document index, defined by migration 179.</summary>
  public const string DROP_DOCUMENT_INDEX_FUNCTION = "wh_drop_document_index";

  /// <summary>
  /// Every name <see cref="CreateStatements"/> has given a declaration's indexes, including the name an
  /// index over a superseded cast was built under.
  /// </summary>
  /// <param name="index">The field's declaration.</param>
  /// <param name="indexPrefix">The prefix index names carry.</param>
  /// <returns>Each name once, as it was written in the statement that created it.</returns>
  /// <remarks>
  /// This is how the schema recognizes an index it built: by the name it derives for it, which nobody
  /// else derives. A promoted field's document indexes are dropped by these names and no others (issue
  /// #1009).
  /// </remarks>
  public static IEnumerable<string> IndexNames(JsonIndexInfo index, string indexPrefix) {
    if (index is null) {
      yield break;
    }

    var suffix = index.JsonKey.ToLowerInvariant();
    var fold = index.CaseInsensitive ? "_ci" : string.Empty;
    if (index.Ordered) {
      var name = $"idx_{indexPrefix}_{suffix}{fold}_json";
      yield return PostgresIdentifiers.WithinLimit(name);
      if (index.Superseded != JsonIndexCast.None) {
        // The old name as it was written, which PostgreSQL truncated if it was long; the drop compares
        // the truncated form.
        yield return name;
        yield return PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{suffix}{fold}_{StoreType(index.Cast)}_json");
      }
    }
    if (index.Search) {
      yield return PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{suffix}_fold_trgm");
    }
    if (index.Substring) {
      yield return PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{suffix}{fold}_trgm");
    }
  }

  /// <summary>
  /// The statements that drop the indexes the schema built over a promoted field's extraction.
  /// </summary>
  /// <param name="index">The declaration the field carried, or carries, as a document field.</param>
  /// <param name="qualifiedTable">The table, schema-qualified.</param>
  /// <param name="indexPrefix">The prefix index names carry.</param>
  /// <returns>One call per name, each dropping that index only when it is over the document.</returns>
  /// <remarks>
  /// A column index can take the same name as a document index (a field <c>Name</c> in column
  /// <c>name</c>), so a name alone is not enough: the function drops only an index whose definition
  /// extracts the field from the document. These run before the column's indexes are created, so a
  /// shared name is free by then.
  /// </remarks>
  public static IEnumerable<string> DropDocumentIndexStatements(
      JsonIndexInfo index, string qualifiedTable, string indexPrefix) {
    if (index is null) {
      yield break;
    }

    var names = new HashSet<string>(StringComparer.Ordinal);
    foreach (var name in IndexNames(index, indexPrefix)) {
      if (names.Add(name)) {
        yield return $"SELECT {_schemaOf(qualifiedTable)}{DROP_DOCUMENT_INDEX_FUNCTION}("
          + $"'{qualifiedTable}', '{name}', '{index.JsonKey}');";
      }
    }
  }

  /// <summary>
  /// The column indexes that answer what a promoted field's document indexes answered: one of the same
  /// kind for each, over the column rather than the extraction.
  /// </summary>
  /// <param name="index">The field's declaration.</param>
  /// <param name="column">The field's column.</param>
  /// <param name="qualifiedTable">The table, schema-qualified.</param>
  /// <param name="indexPrefix">The prefix index names carry.</param>
  /// <returns>One statement per declared kind, the trigram ones naming <c>gin_trgm_ops</c>.</returns>
  /// <remarks>
  /// The expression mirrors what a query on the field becomes once the redirect has pointed it at the
  /// column: the column itself, its <c>lower</c> for a comparison that folds case, and its
  /// <c>wh_fold</c> for a search.
  /// </remarks>
  public static IEnumerable<string> ColumnCreateStatements(
      JsonIndexInfo index, string column, string qualifiedTable, string indexPrefix) {
    if (index is null) {
      yield break;
    }

    var fold = index.CaseInsensitive ? "_ci" : string.Empty;
    // Quoted in the expression and bare in the derived name, which carries a prefix and so is never a reserved word.
    var quoted = PostgresIdentifiers.QuoteFolded(column);
    var element = index.CaseInsensitive ? $"(lower({quoted}))" : quoted;
    if (index.Ordered) {
      yield return $"CREATE INDEX IF NOT EXISTS {PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{column}{fold}")} "
        + $"ON {qualifiedTable} ({element});";
    }
    if (index.Search) {
      yield return ColumnSearchStatement(column, qualifiedTable, indexPrefix);
    }
    if (index.Substring) {
      yield return $"CREATE INDEX IF NOT EXISTS {PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{column}{fold}_trgm")} "
        + $"ON {qualifiedTable} USING gin ({element} gin_trgm_ops);";
    }
  }

  /// <summary>The trigram index over the fold of a promoted Search field's column.</summary>
  /// <param name="column">The field's column.</param>
  /// <param name="qualifiedTable">The table, schema-qualified.</param>
  /// <param name="indexPrefix">The prefix index names carry.</param>
  /// <returns>One statement.</returns>
  public static string ColumnSearchStatement(string column, string qualifiedTable, string indexPrefix) =>
    $"CREATE INDEX IF NOT EXISTS {PostgresIdentifiers.WithinLimit($"idx_{indexPrefix}_{column}_fold_trgm")} "
      + $"ON {qualifiedTable} USING gin ({_schemaOf(qualifiedTable)}wh_fold({PostgresIdentifiers.QuoteFolded(column)}) gin_trgm_ops);";

  /// <summary>The extension a trigram index needs.</summary>
  public const string TRIGRAM_EXTENSION = "pg_trgm";

  /// <summary>
  /// Opens a block of statements that need an extension the server may refuse. The extension name
  /// follows on the same line. Mirrored by the runtime's optional-extension block reader, which
  /// creates the extension once, and on refusal skips the block with one warning.
  /// </summary>
  public const string OPTIONAL_EXTENSION_BEGIN = "-- @whizbang:optional-extension ";

  /// <summary>Closes a block opened by <see cref="OPTIONAL_EXTENSION_BEGIN"/>.</summary>
  public const string OPTIONAL_EXTENSION_END = "-- @whizbang:optional-extension-end";

  /// <summary>
  /// Appends the statements for every index of one table: the plain ones first, then the trigram
  /// ones inside one optional-extension block that creates the extension once.
  /// </summary>
  /// <param name="script">The script being built.</param>
  /// <param name="indexes">The table's declared indexes.</param>
  /// <param name="qualifiedTable">The table, schema-qualified.</param>
  /// <param name="indexPrefix">The prefix index names carry.</param>
  /// <param name="plain">
  /// How each statement outside the block is written, or null to write it as it is. The schema
  /// generator passes <see cref="PerspectiveIndexSql.Ensure"/>, so a declared index is compared with
  /// the table's existing ones before it is created. The trigram statements are never passed through
  /// it: the block's reader names the indexes it skips by reading their create statements.
  /// </param>
  /// <remarks>
  /// One <c>CREATE EXTENSION</c> per script rather than one per index, because the schema pass
  /// treats a refused extension as "this index family is unavailable": it skips the whole block
  /// with one warning naming the extension and the indexes, and the pass completes. A managed
  /// server that does not allow-list the extension, a role without the privilege, or a build
  /// without the extension installed all land there, and a substring query then scans, which is
  /// what it does wherever the index is absent.
  /// </remarks>
  public static void AppendScript(
      StringBuilder script, IEnumerable<JsonIndexInfo> indexes, string qualifiedTable, string indexPrefix,
      Func<string, string>? plain = null) {
    if (script is null) {
      throw new ArgumentNullException(nameof(script));
    }
    if (indexes is null) {
      throw new ArgumentNullException(nameof(indexes));
    }

    var trigram = new List<string>();
    foreach (var index in indexes) {
      foreach (var statement in CreateStatements(index, qualifiedTable, indexPrefix)) {
        if (statement.IndexOf("gin_trgm_ops", StringComparison.Ordinal) >= 0) {
          trigram.Add(statement);
        } else {
          script.AppendLine(plain is null ? statement : plain(statement));
        }
      }
    }

    if (trigram.Count == 0) {
      return;
    }

    script.AppendLine(OPTIONAL_EXTENSION_BEGIN + TRIGRAM_EXTENSION);
    script.AppendLine($"CREATE EXTENSION IF NOT EXISTS {TRIGRAM_EXTENSION};");
    foreach (var statement in trigram) {
      script.AppendLine(statement);
    }
    script.AppendLine(OPTIONAL_EXTENSION_END);
  }

  /// <summary>The script <see cref="AppendScript"/> builds, as a string.</summary>
  /// <param name="indexes">The table's declared indexes.</param>
  /// <param name="qualifiedTable">The table, schema-qualified.</param>
  /// <param name="indexPrefix">The prefix index names carry.</param>
  /// <returns>The statements, one per line, with the trigram ones in their block.</returns>
  public static string Script(IEnumerable<JsonIndexInfo> indexes, string qualifiedTable, string indexPrefix) {
    var script = new StringBuilder();
    AppendScript(script, indexes, qualifiedTable, indexPrefix);
    return script.ToString();
  }

  /// <summary>
  /// The schema part of a qualified table, dot included, or nothing for an unqualified one.
  /// </summary>
  /// <remarks>
  /// An index is created in its table's schema without being told, but dropping one by name has to
  /// say which schema, or the drop looks in the search path and finds nothing.
  /// </remarks>
  private static string _schemaOf(string qualifiedTable) {
    var dot = qualifiedTable.IndexOf('.');
    return dot > 0 ? qualifiedTable[..(dot + 1)] : string.Empty;
  }
}
