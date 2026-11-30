// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2304: which queries the projected-document rewrite touches, and what the registered copy does. Only a query whose last
/// projection reads a registered Split model's document, followed by nothing but paging or an element operator without
/// a predicate, is rewritten; every other shape is left exactly as it was. Expression trees only: nothing here runs a
/// query.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/SplitDocumentProjectionRewriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/SplitDocumentRegistry.cs</code-under-test>
[Category("Shard2")]
public class SplitDocumentRegistryTests {
  /// <summary>A Split model registered here; no other test registers it.</summary>
  public sealed class ProjectionProbeModel {
    public string? Status { get; set; }
    public string? Note { get; set; }
  }

  /// <summary>A model with no registration, as an Extracted model has none.</summary>
  public sealed class UnregisteredProbeModel {
    public string? Status { get; set; }
  }

  /// <summary>Not a perspective row, though it has a document-like property.</summary>
  public sealed class NotARow {
    public ProjectionProbeModel Data { get; set; } = new();
  }

  /// <summary>The columns the probe's projection reads, as generated code reads them into an anonymous object.</summary>
  public sealed record ProbeColumns(string? Status);

  private static readonly Expression<Func<PerspectiveRow<ProjectionProbeModel>, ProbeColumns>> _columns =
    r => new ProbeColumns(EF.Property<string?>(r, "status"));

  private static readonly LambdaExpression _projection;

  static SplitDocumentRegistryTests() {
    SplitDocumentRegistry.Register(_columns, (data, columns) => {
      data.Status = columns.Status;
      return data;
    });
    SplitDocumentRegistry.TryGetProjection(typeof(ProjectionProbeModel), out _projection);
  }

  private static IQueryable<PerspectiveRow<ProjectionProbeModel>> _rows() =>
    Array.Empty<PerspectiveRow<ProjectionProbeModel>>().AsQueryable();

  private static Expression _element(string name, Expression source) =>
    Expression.Call(typeof(Queryable), name, [typeof(ProjectionProbeModel)], source);

  private static LambdaExpression? _selectorOf(Expression rewritten) {
    var node = rewritten;
    while (node is MethodCallExpression call && call.Method.Name != nameof(Queryable.Select)) {
      node = call.Arguments[0];
    }
    return ((node as MethodCallExpression)?.Arguments[1] as UnaryExpression)?.Operand as LambdaExpression;
  }

  [Test]
  public async Task Rewrite_TheDocumentProjection_FollowedByPagingAndAnElementOperator_IsTheRegisteredProjectionAsync() {
    foreach (var name in new[] { "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault" }) {
      var query = _element(name, _rows().Select(r => r.Data).Skip(1).Take(2).Expression);

      var rewritten = SplitDocumentProjectionRewriter.Rewrite(query);

      await Assert.That(_selectorOf(rewritten)).IsSameReferenceAs(_projection)
        .Because($"{name} after paging is applied in the database, before the copy runs");
    }
  }

  [Test]
  public async Task Rewrite_TheDocumentProjectionAsTheLastOperator_IsRewrittenAsync() {
    var rewritten = SplitDocumentProjectionRewriter.Rewrite(_rows().Select(r => r.Data).Expression);

    await Assert.That(_selectorOf(rewritten)).IsSameReferenceAs(_projection);
  }

  [Test]
  public async Task Rewrite_AnyOtherShape_IsLeftAsItWasAsync() {
    var rows = _rows();
    Expression[] untouched = [
      // An element operator with a predicate, and a filter, run over the copied model: not in the database.
      Expression.Call(typeof(Queryable), "First", [typeof(ProjectionProbeModel)],
        rows.Select(r => r.Data).Expression, Expression.Quote((Expression<Func<ProjectionProbeModel, bool>>)(m => m.Note == "x"))),
      rows.Select(r => r.Data).Where(m => m.Note == "x").Expression,
      // Paging over something that is not the document projection.
      rows.Where(r => r.Id != Guid.Empty).Skip(1).Expression,
      // A projection of something other than the document, or with an index.
      rows.Select(r => r.Data.Note).Expression,
      rows.Select((r, i) => r.Data).Expression,
      // The document of another row than the lambda's own, and a document-shaped property of another type.
      rows.Select(r => _rows().First().Data).Expression,
      new[] { new NotARow() }.AsQueryable().Select(n => n.Data).Expression,
      // A model with no registration, and a query that is not a call at all.
      Array.Empty<PerspectiveRow<UnregisteredProbeModel>>().AsQueryable().Select(r => r.Data).Expression,
      rows.Expression,
    ];

    foreach (var query in untouched) {
      await Assert.That(SplitDocumentProjectionRewriter.Rewrite(query)).IsSameReferenceAs(query);
    }
  }

  [Test]
  public async Task Rewrite_AnOperatorFromOutsideQueryable_IsLeftAsItWasAsync() {
    // Built as EF Core builds it: over an in-memory source the extension returns the source and records nothing.
    var query = Expression.Call(typeof(EntityFrameworkQueryableExtensions), nameof(EntityFrameworkQueryableExtensions.AsNoTracking),
      [typeof(ProjectionProbeModel)], _rows().Select(r => r.Data).Expression);

    await Assert.That(SplitDocumentProjectionRewriter.Rewrite(query)).IsSameReferenceAs(query);
  }

  [Test]
  public async Task Register_BuildsTheProjection_TheDocumentWithTheColumnsReadBesideItAsync() {
    var projection = (Expression<Func<PerspectiveRow<ProjectionProbeModel>, ProjectionProbeModel>>)_projection;
    var call = (MethodCallExpression)projection.Body;

    await Assert.That(projection.Parameters.Single()).IsSameReferenceAs(_columns.Parameters[0])
      .Because("the projection is over the columns' own row, so the columns' body reads the projection's row");
    await Assert.That(call.Method.Name).IsEqualTo(nameof(SplitDocumentRegistry.WithColumns));
    await Assert.That(call.Method.GetGenericArguments()).IsEquivalentTo(new[] { typeof(ProjectionProbeModel), typeof(ProbeColumns) });
    var data = (MemberExpression)call.Arguments[0];
    await Assert.That(data.Member.Name).IsEqualTo("Data");
    await Assert.That(data.Expression).IsSameReferenceAs(_columns.Parameters[0]);
    await Assert.That(call.Arguments[1]).IsSameReferenceAs(_columns.Body)
      .Because("the columns are one object whose members EF Core reads as columns of their own, never an array (#2663)");
  }

  [Test]
  public async Task WithColumns_CopiesTheColumnsIntoARegisteredModel_AndLeavesAnyOtherAsItIsAsync() {
    var document = new ProjectionProbeModel { Note = "document" };
    var other = new UnregisteredProbeModel { Status = "kept" };

    var filled = SplitDocumentRegistry.WithColumns(document, new ProbeColumns("from-column"));

    await Assert.That(filled.Status).IsEqualTo("from-column");
    await Assert.That(filled.Note).IsEqualTo("document");
    await Assert.That(SplitDocumentRegistry.WithColumns(other, new ProbeColumns("ignored")).Status).IsEqualTo("kept");
    await Assert.That(SplitDocumentRegistry.WithColumns<ProjectionProbeModel, ProbeColumns>(null, new ProbeColumns("ignored"))).IsNull()
      .Because("a row whose document is null has nothing to copy into");
  }

  [Test]
  public async Task WithColumns_OfAnotherShapeThanTheRegisteredColumns_LeavesTheDocumentAsItIsAsync() {
    var document = new ProjectionProbeModel { Status = "document" };

    var result = SplitDocumentRegistry.WithColumns(document, "not the registered columns");

    await Assert.That(result).IsSameReferenceAs(document);
    await Assert.That(result.Status).IsEqualTo("document")
      .Because("the copy is typed by the columns it was registered with, so other columns are not copied");
  }

  [Test]
  public async Task Register_RequiresTheColumnsAndACopyAsync() {
    await Assert.That(() => SplitDocumentRegistry.Register<UnregisteredProbeModel, ProbeColumns>(null!, (d, _) => d))
      .Throws<ArgumentNullException>();
    await Assert.That(() => SplitDocumentRegistry.Register<UnregisteredProbeModel, ProbeColumns>(r => new ProbeColumns(null), null!))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Document_HoldsTheStoredDocument_UntilTheCopyReplacesItAsync() {
    var stored = new ProjectionProbeModel();
    var replacement = new ProjectionProbeModel();
    var document = new SplitDocumentRegistry.Document<ProjectionProbeModel>(stored);
    await Assert.That(document.Data).IsSameReferenceAs(stored);

    document.Data = replacement;

    await Assert.That(document.Data).IsSameReferenceAs(replacement);
  }
  private static readonly string[] _elementOperators =
    ["First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault"];

  [Test]
  public async Task Rewrite_PagingAndEveryElementOperatorWithoutAPredicate_PassThroughToTheProjectionAsync() {
    var projection = _rows().Select(r => r.Data).Expression;
    Expression[] passing = [
      Expression.Call(typeof(Queryable), nameof(Queryable.Skip), [typeof(ProjectionProbeModel)], projection, Expression.Constant(1)),
      Expression.Call(typeof(Queryable), nameof(Queryable.Take), [typeof(ProjectionProbeModel)], projection, Expression.Constant(2)),
      .. _elementOperators.Select(name => _element(name, projection)),
    ];

    foreach (var query in passing) {
      await Assert.That(_selectorOf(SplitDocumentProjectionRewriter.Rewrite(query))).IsSameReferenceAs(_projection)
        .Because($"{((MethodCallExpression)query).Method.Name} is applied in the database, before the copy runs");
    }
  }

  [Test]
  public async Task Rewrite_EveryElementOperatorWithAPredicate_OrAnyOtherOperator_IsLeftAsItWasAsync() {
    var projection = _rows().Select(r => r.Data).Expression;
    var predicate = Expression.Quote((Expression<Func<ProjectionProbeModel, bool>>)(m => m.Note == "x"));
    Expression[] stopping = [
      .. _elementOperators.Select(name =>
        Expression.Call(typeof(Queryable), name, [typeof(ProjectionProbeModel)], projection, predicate)),
      Expression.Call(typeof(Queryable), nameof(Queryable.Distinct), [typeof(ProjectionProbeModel)], projection),
      Expression.Call(typeof(Queryable), nameof(Queryable.Count), [typeof(ProjectionProbeModel)], projection),
    ];

    foreach (var query in stopping) {
      await Assert.That(SplitDocumentProjectionRewriter.Rewrite(query)).IsSameReferenceAs(query)
        .Because($"{((MethodCallExpression)query).Method.Name} here runs over the copied model, so the query keeps its shape");
    }
  }
}
