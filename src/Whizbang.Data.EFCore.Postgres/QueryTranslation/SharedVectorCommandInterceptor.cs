// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// The statement-level half of shared vector fields (#2629, #2631), which the turnkey registration adds with the other
/// physical-field interceptors:
/// <list type="bullet">
/// <item>A query that reads a table whose field was turned off, while some rows still hold a reference, reads the table's
/// view instead, which reads the vector from either place; the framework chooses this from the state it last read
/// (<see cref="SharedVectorFields"/>), so no caller can read the bare column while the conversion is open.</item>
/// <item>A search driven by a vector table (tagged by <see cref="SharedVectorSearch"/>) widens its index scan for the
/// statement alone: pgvector 0.8 and later scan the index iteratively until the limit is filled; an earlier pgvector
/// gets a bounded candidate count of 1000 from an HNSW index and 64 lists from an IVFFlat one.</item>
/// </list>
/// </summary>
/// <docs>fundamentals/lenses/vector-search#shared-vector-fields</docs>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorSearchTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTurnOffTests.cs</tests>
public sealed class SharedVectorCommandInterceptor : DbCommandInterceptor {
  /// <summary>
  /// The statement put before a tagged search: it sets the scan's widening for the implicit transaction the batch runs
  /// in, and returns no rows.
  /// </summary>
  public const string WIDEN =
    "DO $wb$BEGIN IF (SELECT string_to_array(split_part(e.extversion, '-', 1), '.')::int[] >= '{0,8}' "
    + "FROM pg_extension e WHERE e.extname = 'vector') THEN "
    + "PERFORM set_config('hnsw.iterative_scan', 'strict_order', true); "
    + "PERFORM set_config('ivfflat.iterative_scan', 'relaxed_order', true); "
    + "ELSE PERFORM set_config('hnsw.ef_search', '1000', true); PERFORM set_config('ivfflat.probes', '64', true); "
    + "END IF; END$wb$;\n";

  /// <inheritdoc />
  public override InterceptionResult<DbDataReader> ReaderExecuting(
      DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) {
    Rewrite(command);
    return result;
  }

  /// <inheritdoc />
  public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
      DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
      CancellationToken cancellationToken = default) {
    Rewrite(command);
    return ValueTask.FromResult(result);
  }

  /// <inheritdoc />
  public override InterceptionResult<object> ScalarExecuting(
      DbCommand command, CommandEventData eventData, InterceptionResult<object> result) {
    Rewrite(command);
    return result;
  }

  /// <inheritdoc />
  public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
      DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
      CancellationToken cancellationToken = default) {
    Rewrite(command);
    return ValueTask.FromResult(result);
  }

  /// <summary>Rewrites <paramref name="command"/> as the type describes.</summary>
  /// <param name="command">The command about to run.</param>
  public static void Rewrite(DbCommand command) {
    ArgumentNullException.ThrowIfNull(command);
    var text = command.CommandText;
    if (SharedVectorFields.AnyView && command.Connection is { } connection && _isQuery(text)) {
      var database = connection.Database;
      text = TableReference().Replace(text, match => {
        var schema = match.Groups["schema"].Success ? _unquote(match.Groups["schema"].Value) : null;
        var table = _unquote(match.Groups["table"].Value);
        return SharedVectorFields.ViewOf(SharedVectorFields.Store(database, schema), table) is { } view
          ? match.Groups["keyword"].Value + match.Groups["space"].Value + match.Groups["prefix"].Value + "\"" + view + "\""
            + match.Groups["after"].Value
          : match.Value;
      });
    }
    if (text.Contains(SharedVectorSearch.TAG, StringComparison.Ordinal)) {
      text = WIDEN + text;
    }
    if (!ReferenceEquals(text, command.CommandText)) {
      command.CommandText = text;
    }
  }

  /// <summary>Whether the statement is a query: its first word, past comments, is SELECT.</summary>
  private static bool _isQuery(string text) {
    var span = text.AsSpan();
    while (true) {
      span = span.TrimStart();
      if (!span.StartsWith("--", StringComparison.Ordinal)) {
        break;
      }
      var end = span.IndexOf('\n');
      span = end < 0 ? [] : span[(end + 1)..];
    }
    return span.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
  }

  private static string _unquote(string identifier) =>
    identifier.Length >= 2 && identifier[0] == '"' ? identifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : identifier;

  // The non-backtracking engine, with no match timeout. A timeout measures the wall clock rather than the work, so a
  // query thread a loaded machine descheduled for a second threw RegexMatchTimeoutException out of a valid query
  // (#1942 found the same in the generators). Without one, the backtracking engine is quadratic on a statement full of
  // quotes; the non-backtracking engine is linear in the statement whatever it holds. That engine has no lookaround, so
  // the character that ends a reference is captured as "after" and written back by the replacement. It is built here,
  // once, rather than declared for the regex source generator: the generator cannot emit the non-backtracking engine
  // and would build the same object at run time behind a diagnostic (SYSLIB1044). Building it needs no dynamic code, so
  // it is safe under native AOT.
  private static readonly Regex _tableReference = new(
    """(?<keyword>\b(?:FROM|JOIN))(?<space>\s+)(?<prefix>(?<schema>"(?:[^"]|"")+"|[A-Za-z_][A-Za-z0-9_$]*)\.)?(?<table>"(?:[^"]|"")+"|[A-Za-z_][A-Za-z0-9_$]*)(?<after>[\s),;]|$)""",
    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
    Regex.InfiniteMatchTimeout);

  /// <summary>The scan of a statement's table references.</summary>
  internal static Regex TableReference() => _tableReference;
}
