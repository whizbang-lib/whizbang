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

  [Test]
  public async Task AWrite_ACommentAlone_AndACommandWithoutAConnection_AreLeftAsTheyAreAsync() {
    _off(null, "wh_per_t");
    await using var update = _command("UPDATE wh_per_t SET version = 2 FROM wh_per_t AS o WHERE o.id = wh_per_t.id");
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

    await Assert.That(SharedVectorOrderingRewriter.Rewrite(notGeneric)).IsEqualTo(notGeneric);
    await Assert.That(SharedVectorOrderingRewriter.Rewrite(otherGeneric)).IsEqualTo(otherGeneric);
    await Assert.That(SharedVectorOrderingRewriter.Rewrite(cast)).IsEqualTo(cast);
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
