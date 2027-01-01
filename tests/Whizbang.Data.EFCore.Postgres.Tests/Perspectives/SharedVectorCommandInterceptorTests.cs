// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Npgsql;
using Pgvector;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2629, #2631: the statement-level half of shared vector fields, on statement text alone: which references a query
/// reads through a view while a field turned off converts, and which statements get the search's widened scan; and the
/// ordering rewrite left alone wherever no shared vector search stands.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/SharedVectorCommandInterceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/SharedVectorOrderingRewriter.cs</code-under-test>
[Category("Shard3")]
[NotInParallel(SharedVectorStates.KEY)]   // the shared vector field states are process-wide
public class SharedVectorCommandInterceptorTests {
  private const string DATABASE = "sv_interceptor_db";
  private static readonly int[] _numbers = [1, 2];
  private static readonly float[] _one = [1f];
  private static readonly byte[] _hash = [1, 2];

  [After(Test)]
  public void Clear() {
    SharedVectorFields.Replace(SharedVectorFields.Store(DATABASE, "public"), []);
    SharedVectorFields.Replace(SharedVectorFields.Store(DATABASE, "a\"b"), []);
  }

  private static void _off(string? schema, string table) =>
    SharedVectorFields.Replace(SharedVectorFields.Store(DATABASE, schema), [
      new SharedVectorFieldState(table, "embedding", SharedVectorFieldState.CONVERTING_OUT, table + "__read", 5)]);

  private static NpgsqlCommand _command(string text) =>
    new(text, new NpgsqlConnection($"Host=localhost;Database={DATABASE}"));

  [Test]
  public async Task AQuery_ReadsEachReferenceToATableConvertingOut_ThroughItsView_AndNothingElseAsync() {
    _off(null, "wh_per_t");
    _off("a\"b", "wh_per_q");
    await using var command = _command(
      "-- a tag\n-- another\nSELECT w.id FROM public.wh_per_t AS w JOIN \"a\"\"b\".\"wh_per_q\" AS x ON x.id = w.id "
      + "JOIN wh_per_other o ON o.id = w.id WHERE EXTRACT(EPOCH FROM w.created_at) > 0 AND w.id IN (SELECT id FROM wh_per_t)");

    SharedVectorCommandInterceptor.Rewrite(command);

    await Assert.That(command.CommandText).IsEqualTo(
      "-- a tag\n-- another\nSELECT w.id FROM public.\"wh_per_t__read\" AS w JOIN \"a\"\"b\".\"wh_per_q__read\" AS x ON x.id = w.id "
      + "JOIN wh_per_other o ON o.id = w.id WHERE EXTRACT(EPOCH FROM w.created_at) > 0 AND w.id IN (SELECT id FROM \"wh_per_t__read\")");
  }

  /// <summary>
  /// The scan of a statement's table references runs on every query the interceptor sees, so its cost is bounded by
  /// the engine, never by a clock. A match timeout measures the wall clock rather than the work: a query thread a
  /// loaded machine descheduled for a second threw <see cref="System.Text.RegularExpressions.RegexMatchTimeoutException"/>
  /// out of a valid query (it failed this class's rewrite test on a loaded build server). Without one, a backtracking
  /// engine is quadratic on a statement full of quotes. The non-backtracking engine is linear in the statement whatever
  /// it holds, so it needs no deadline.
  /// </summary>
  [Test]
  public async Task TheTableReferenceScan_IsLinearByItsEngine_AndHasNoWallClockDeadlineAsync() {
    var scan = SharedVectorCommandInterceptor.TableReference();

    await Assert.That(scan.Options.HasFlag(System.Text.RegularExpressions.RegexOptions.NonBacktracking)).IsTrue()
      .Because("the engine, not a deadline, bounds the work on any statement");
    await Assert.That(scan.MatchTimeout).IsEqualTo(System.Text.RegularExpressions.Regex.InfiniteMatchTimeout)
      .Because("a deadline on the clock fails a valid query whenever the machine is loaded, whatever the statement");
  }

  /// <summary>
  /// A statement dense with quotes, the shape a backtracking scan is slowest on, is still read reference by reference:
  /// a quoted name with doubled quotes, a keyword followed by a run of quotes that closes no name, and a reference closed by a
  /// parenthesis, a comma, a semicolon and the end of the text.
  /// </summary>
  [Test]
  public async Task AQuoteHeavyStatement_IsRewrittenReferenceByReferenceAsync() {
    _off(null, "wh_per_t");
    _off("a\"b", "wh_per_q");
    var quotes = new string('"', 4_001);
    await using var command = _command(
      $"SELECT 'FROM {quotes}x' FROM \"a\"\"b\".wh_per_q, (SELECT 1 FROM wh_per_t) s JOIN wh_per_t ON true; SELECT 1 FROM wh_per_t");

    SharedVectorCommandInterceptor.Rewrite(command);

    await Assert.That(command.CommandText).IsEqualTo(
      $"SELECT 'FROM {quotes}x' FROM \"a\"\"b\".\"wh_per_q__read\", (SELECT 1 FROM \"wh_per_t__read\") s JOIN \"wh_per_t__read\" ON true; "
      + "SELECT 1 FROM \"wh_per_t__read\"");
  }

  [Test]
  public async Task AWrite_ACommentAlone_AndACommandWithoutAConnection_AreLeftAsTheyAreAsync() {
    _off(null, "wh_per_t");
    await using var update = _command("UPDATE wh_per_t__store SET version = 2 FROM wh_per_t AS o WHERE o.id = wh_per_t.id");
    await using var comment = _command("-- nothing after it");
    await using var unattached = new NpgsqlCommand("SELECT * FROM wh_per_t");

    SharedVectorCommandInterceptor.Rewrite(update);
    SharedVectorCommandInterceptor.Rewrite(comment);
    SharedVectorCommandInterceptor.Rewrite(unattached);

    await Assert.That(update.CommandText).DoesNotContain("__read").Because("a write goes to the table itself");
    await Assert.That(comment.CommandText).IsEqualTo("-- nothing after it");
    await Assert.That(unattached.CommandText).IsEqualTo("SELECT * FROM wh_per_t");
    await Assert.That(() => SharedVectorCommandInterceptor.Rewrite(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ATaggedSearch_IsWidened_ThroughEveryExecutionTheInterceptorSees_AndAnUntaggedOneIsNotAsync() {
    var interceptor = new SharedVectorCommandInterceptor();
    var tagged = $"-- {SharedVectorSearch.TAG}\nSELECT 1";
    await using var reader = _command(tagged);
    await using var readerAsync = _command(tagged);
    await using var scalar = _command(tagged);
    await using var scalarAsync = _command(tagged);
    await using var plain = _command("SELECT 1");

#pragma warning disable S6966 // the synchronous executions are the ones under test
    interceptor.ReaderExecuting(reader, null!, default);
    await interceptor.ReaderExecutingAsync(readerAsync, null!, default);
    interceptor.ScalarExecuting(scalar, null!, default);
    await interceptor.ScalarExecutingAsync(scalarAsync, null!, default);
    interceptor.ReaderExecuting(plain, null!, default);
#pragma warning restore S6966

    foreach (var command in new[] { reader, readerAsync, scalar, scalarAsync }) {
      await Assert.That(command.CommandText).IsEqualTo(SharedVectorCommandInterceptor.WIDEN + tagged);
    }
    await Assert.That(plain.CommandText).IsEqualTo("SELECT 1");
  }

  [Test]
  public async Task TheOrderingRewrite_LeavesAConversionThatIsNotASharedVectorSearch_AsItIsAsync() {
    var numbers = _numbers.AsQueryable();
    var projected = numbers.Select(n => n);
    var notGeneric = Expression.Convert(projected.Expression, typeof(IOrderedQueryable<int>));
    var otherGeneric = Expression.Convert(
      new[] { new List<int>() }.AsQueryable().Select(l => l).Expression, typeof(IOrderedQueryable<List<int>>));
    var cast = Expression.Convert(Expression.Constant(1), typeof(long));
    var enumerable = Expression.Convert(
      ((Expression<Func<IEnumerable<int>>>)(() => _numbers.Select(n => n))).Body, typeof(IEnumerable<int>));

    await Assert.That(SharedVectorOrderingRewriter.Rewrite(notGeneric)).IsEqualTo(notGeneric);
    await Assert.That(SharedVectorOrderingRewriter.Rewrite(otherGeneric)).IsEqualTo(otherGeneric);
    await Assert.That(SharedVectorOrderingRewriter.Rewrite(cast)).IsEqualTo(cast);
    await Assert.That(SharedVectorOrderingRewriter.Rewrite(enumerable)).IsEqualTo(enumerable)
      .Because("a Select that is not a query's is no search");
  }

  [Test]
  public async Task AThenBy_IsMovedUnderTheSearchsProjection_KeepingAnyLambdaOfItsOwnAsync() {
    var matches = new List<SharedVectorMatch<string>> { new() { Row = "b" }, new() { Row = "a" } }.AsQueryable();
    var rows = matches.OrderBy(m => m.Row.Length).Select(m => m.Row);
    var ordered = (IOrderedQueryable<string>)rows.Provider.CreateQuery<string>(
      Expression.Convert(rows.Expression, typeof(IOrderedQueryable<string>)));
    var query = ordered.ThenBy(r => _numbers.Count(n => n > r.Length)).ThenBy(r => r);

    var rewritten = SharedVectorOrderingRewriter.Rewrite(query.Expression);
    var result = rows.Provider.CreateQuery<string>(rewritten).ToList();

    await Assert.That(rewritten).IsAssignableTo<MethodCallExpression>();
    await Assert.That(((MethodCallExpression)rewritten).Method.Name).IsEqualTo(nameof(Queryable.Select))
      .Because("both ThenBy calls now order the matches, under the projection back to the rows");
    await Assert.That(result).IsEquivalentTo(["a", "b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AVectorTableRow_StartsWithNoHash_AndHoldsWhatItIsGivenAsync() {
    var row = new SharedVectorRow();
    var empty = row.VectorHash;
    row.VectorHash = _hash;
    row.Vector = new Vector(_one);

    await Assert.That(empty).IsEmpty();
    await Assert.That(row.VectorHash).IsEquivalentTo(_hash);
    await Assert.That(row.Vector.ToArray()).IsEquivalentTo(_one);
  }
}
