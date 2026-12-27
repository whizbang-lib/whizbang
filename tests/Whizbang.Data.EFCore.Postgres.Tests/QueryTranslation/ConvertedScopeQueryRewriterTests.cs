// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

// The query shapes under test are written the way a consumer writes them: each is a LINQ shape the rewrite sees, not
// code that runs in memory.
#pragma warning disable CA1310, RCS1077, RCS1246, S2971

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>The model of the converted scope rewriter fixture.</summary>
[SuppressIndexAdvisory("rewriter fixture: expression trees only, no rows")]
public class ScopeRewriterModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>A model only the other-row context maps, so the rewriter's row is not among its entity types.</summary>
[SuppressIndexAdvisory("rewriter fixture: expression trees only, no rows")]
public class ScopeRewriterOtherModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>Has a one-argument <c>Contains</c> but is not a collection of strings, so it cannot be bound as an array.</summary>
public sealed class ScopeRewriterBag {
  /// <summary>The prefix the bag's values share.</summary>
  public string Prefix { get; init; } = string.Empty;

  /// <summary>Whether the bag holds the value.</summary>
  /// <param name="value">The value.</param>
  /// <returns>Whether the value starts with the prefix; the bag is only ever read as a query value.</returns>
  public bool Contains(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);
}

/// <summary>
/// The shapes <c>ConvertedScopeQueryRewriter</c> declines (dotnet/efcore#40026, #3297), built as expression trees and
/// rewritten directly: no model, a model that does not map the row, a model without the scope's table functions, and
/// predicates the index-answerable markers cannot express, which read the collection's rows instead.
/// </summary>
/// <remarks>
/// The rows each shape selects are compared against a database in <c>ConvertedScopeQueryParityTests</c>; these pin which
/// tree the rewrite produces for the guards no query against that fixture reaches.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ConvertedScopeQueryRewriter.cs</code-under-test>
[Category("Shard1")]
public class ConvertedScopeQueryRewriterTests {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=scope-rewriter;Username=u;Password=p";

  /// <summary>What the context maps.</summary>
  public enum Shape {
    /// <summary>The row with a converted scope, and the scope's table functions.</summary>
    Full,

    /// <summary>The row with a converted scope and no table functions, as a context built without the infrastructure.</summary>
    NoFunctions,

    /// <summary>The table functions and a different row: the fixture's row is not mapped.</summary>
    OtherRow,
  }

  private sealed class RewriterContext(DbContextOptions<RewriterContext> options, Shape shape) : DbContext(options) {
    public Shape Shape { get; } = shape;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      if (Shape != Shape.NoFunctions) {
        PerspectiveScopeTables.Map(modelBuilder);
      }

      if (Shape == Shape.OtherRow) {
        modelBuilder.Entity<PerspectiveRow<ScopeRewriterOtherModel>>(_mapRow);
      } else {
        modelBuilder.Entity<PerspectiveRow<ScopeRewriterModel>>(_mapRow);
      }
    }

    private static void _mapRow<TModel>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PerspectiveRow<TModel>> entity)
        where TModel : class {
      entity.ToTable("wh_per_scope_rewriter");
      entity.HasKey(e => e.Id);
      entity.Ignore(e => e.DeletedId);
      entity.Ignore(e => e.DeletedAt);
      entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
      entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
      PerspectiveScopeMapping.Map(entity);
    }
  }

  private sealed class ModelPerShape : IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) => (context.GetType(), ((RewriterContext)context).Shape, designTime);
  }

  private static readonly DbContextOptions<RewriterContext> _options =
    new DbContextOptionsBuilder<RewriterContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .ReplaceService<IModelCacheKeyFactory, ModelPerShape>()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  private static readonly List<string> _values = ["a", "b"];
  private static readonly string[] _array = ["a", "b"];
  private static readonly ScopeRewriterBag _bag = new();

  private static Expression _rewrite(Shape shape, Expression expression) {
    using var context = new RewriterContext(_options, shape);
    return new ConvertedScopeQueryRewriter(context.Model).Visit(expression);
  }

  private static HashSet<MethodInfo> _calls(Expression expression) {
    var finder = new CallFinder();
    finder.Visit(expression);
    return finder.Methods;
  }

  private sealed class CallFinder : ExpressionVisitor {
    public HashSet<MethodInfo> Methods { get; } = [];

    protected override Expression VisitMethodCall(MethodCallExpression node) {
      Methods.Add(node.Method);
      return base.VisitMethodCall(node);
    }
  }

  private static readonly Expression<Func<PerspectiveRow<ScopeRewriterModel>, int>> _principalCount =
    r => r.Scope.AllowedPrincipals.Count;

  // ============================================================
  // Whether the row's scope is converted (_isConverted)
  // ============================================================

  [Test]
  public async Task WithoutAModel_TheScopeIsNotConverted_AndTheQueryIsUnchangedAsync() {
    var rewritten = new ConvertedScopeQueryRewriter(null).Visit(_principalCount);

    await Assert.That(rewritten).IsSameReferenceAs(_principalCount)
      .Because("with no model nothing says the scope is one converted value");
  }

  [Test]
  public async Task AModelThatDoesNotMapTheRow_LeavesTheQueryUnchangedAsync() {
    var rewritten = _rewrite(Shape.OtherRow, _principalCount);
    var reference = _rewrite(Shape.Full, _principalCount);

    await Assert.That(rewritten).IsSameReferenceAs(_principalCount)
      .Because("no entity type of the model is this row, so its scope is not known to be converted");
    await Assert.That(_calls(reference)).Contains(ConvertedScopeMembers.CountMethod)
      .Because("precondition: on a model that maps the row the same query is rewritten");
  }

  // ============================================================
  // The table functions (_rows)
  // ============================================================

  [Test]
  public async Task AModelWithoutTheTableFunctions_LeavesARowReadingQueryUnchangedAsync() {
    Expression<Func<PerspectiveRow<ScopeRewriterModel>, string>> principal = r => r.Scope.AllowedPrincipals.First();
    Expression<Func<PerspectiveRow<ScopeRewriterModel>, ScopeExtension>> extension = r => r.Scope.Extensions.First();

    await Assert.That(_rewrite(Shape.NoFunctions, principal)).IsSameReferenceAs(principal)
      .Because("the principals function is not mapped, so there is nothing to read the rows through");
    await Assert.That(_rewrite(Shape.NoFunctions, extension)).IsSameReferenceAs(extension)
      .Because("the extensions function is not mapped, so there is nothing to read the rows through");
    await Assert.That(_calls(_rewrite(Shape.Full, principal))).Contains(PerspectiveScopeTables.AllowedPrincipalsMethod)
      .Because("precondition: with the functions mapped the principals are read through theirs");
    await Assert.That(_calls(_rewrite(Shape.Full, extension))).Contains(PerspectiveScopeTables.ExtensionsMethod)
      .Because("precondition: with the functions mapped the extensions are read through theirs");
  }

  // ============================================================
  // Any over the principals (_anyPrincipal)
  // ============================================================

  [Test]
  public async Task AnyPrincipalInAnArray_IsTheIndexedMarkerAsync() {
    Expression<Func<PerspectiveRow<ScopeRewriterModel>, bool>> query = r => r.Scope.AllowedPrincipals.Any(p => _values.Contains(p));

    var calls = _calls(_rewrite(Shape.Full, query));

    await Assert.That(calls).Contains(ConvertedScopeMembers.AnyAllowedPrincipalMethod);
    await Assert.That(calls).DoesNotContain(PerspectiveScopeTables.AllowedPrincipalsMethod);
  }

  /// <summary>Contains with a comparer: three arguments, so no values to bind.</summary>
  [Test]
  public async Task AnyPrincipal_ContainsWithAComparer_ReadsThePrincipalRowsAsync() =>
    await _readsThePrincipalRowsAsync(r => r.Scope.AllowedPrincipals.Any(p => _values.Contains(p, StringComparer.Ordinal)));

  /// <summary>An instance Contains of two arguments: no values to bind.</summary>
  [Test]
  public async Task AnyPrincipal_InstanceContainsOfTwoArguments_ReadsThePrincipalRowsAsync() =>
    await _readsThePrincipalRowsAsync(r => r.Scope.AllowedPrincipals.Any(p => "abc".Contains(p, StringComparison.Ordinal)));

  /// <summary>
  /// An array's Contains, which C# 14 binds to <c>MemoryExtensions.Contains</c> over an implicit span: the array is what
  /// Npgsql binds, so it is the indexed marker as the explicit <c>Enumerable.Contains</c> is.
  /// </summary>
  [Test]
  public async Task AnyPrincipal_ArrayContainsAsASpan_IsTheIndexedMarkerAsync() {
    Expression<Func<PerspectiveRow<ScopeRewriterModel>, bool>> query = r => r.Scope.AllowedPrincipals.Any(p => _array.Contains(p));
    var contains = (MethodCallExpression)((LambdaExpression)((MethodCallExpression)query.Body).Arguments[1]).Body;

    var rewritten = _rewrite(Shape.Full, query);
    var calls = _calls(rewritten);

    await Assert.That(contains.Method.DeclaringType).IsEqualTo(typeof(MemoryExtensions))
      .Because("precondition: the compiler bound the array's Contains to the span overload");
    await Assert.That(calls).Contains(ConvertedScopeMembers.AnyAllowedPrincipalMethod);
    await Assert.That(calls).DoesNotContain(PerspectiveScopeTables.AllowedPrincipalsMethod);
    var marker = new MarkerArgumentFinder();
    marker.Visit(rewritten);
    await Assert.That(marker.Values!.Type).IsEqualTo(typeof(string[]))
      .Because("the marker is given the array itself, not the span over it");
  }

  private sealed class MarkerArgumentFinder : ExpressionVisitor {
    public Expression? Values { get; private set; }

    protected override Expression VisitMethodCall(MethodCallExpression node) {
      if (node.Method == ConvertedScopeMembers.AnyAllowedPrincipalMethod) {
        Values = node.Arguments[1];
      }

      return base.VisitMethodCall(node);
    }
  }

  /// <summary>The values contain something other than the element.</summary>
  [Test]
  public async Task AnyPrincipal_ContainsOfAnotherItem_ReadsThePrincipalRowsAsync() =>
    await _readsThePrincipalRowsAsync(r => r.Scope.AllowedPrincipals.Any(p => _values.Contains("a")));

  /// <summary>The values are built from the element, so they are not a value the query is given.</summary>
  [Test]
  public async Task AnyPrincipal_ValuesThatReadTheElement_ReadsThePrincipalRowsAsync() =>
    await _readsThePrincipalRowsAsync(r => r.Scope.AllowedPrincipals.Any(p => new List<string> { p }.Contains(p)));

  /// <summary>The values are not strings in an array or a list, so Npgsql could not bind them as one.</summary>
  [Test]
  public async Task AnyPrincipal_ValuesThatAreNotStrings_ReadsThePrincipalRowsAsync() =>
    await _readsThePrincipalRowsAsync(r => r.Scope.AllowedPrincipals.Any(p => _bag.Contains(p)));

  private static async Task _readsThePrincipalRowsAsync(Expression<Func<PerspectiveRow<ScopeRewriterModel>, bool>> query) {
    var calls = _calls(_rewrite(Shape.Full, query));

    await Assert.That(calls).DoesNotContain(ConvertedScopeMembers.AnyAllowedPrincipalMethod)
      .Because("the predicate is not values.Contains(p) over bindable values, so the indexed marker cannot express it");
    await Assert.That(calls).Contains(PerspectiveScopeTables.AllowedPrincipalsMethod)
      .Because("the predicate still translates, over the principals' rows");
  }

  // ============================================================
  // Any over the extensions (_anyExtension)
  // ============================================================

  [Test]
  public async Task AnyExtension_KeyAndValue_IsTheIndexedMarkerAsync() {
    Expression<Func<PerspectiveRow<ScopeRewriterModel>, bool>> query = r => r.Scope.Extensions.Any(e => e.Key == "k" && e.Value == "v");

    var calls = _calls(_rewrite(Shape.Full, query));

    await Assert.That(calls).Contains(ConvertedScopeMembers.HasExtensionMethod);
    await Assert.That(calls).DoesNotContain(PerspectiveScopeTables.ExtensionsMethod);
  }

  /// <summary>The key compared twice: one document cannot hold both.</summary>
  [Test]
  public async Task AnyExtension_TheKeyTwice_ReadsTheExtensionRowsAsync() =>
    await _readsTheExtensionRowsAsync(r => r.Scope.Extensions.Any(e => e.Key == "a" && e.Key == "b"));

  /// <summary>The value compared twice: one document cannot hold both.</summary>
  [Test]
  public async Task AnyExtension_TheValueTwice_ReadsTheExtensionRowsAsync() =>
    await _readsTheExtensionRowsAsync(r => r.Scope.Extensions.Any(e => e.Value == "a" && e.Value == "b"));

  private static async Task _readsTheExtensionRowsAsync(Expression<Func<PerspectiveRow<ScopeRewriterModel>, bool>> query) {
    var calls = _calls(_rewrite(Shape.Full, query));

    await Assert.That(calls).DoesNotContain(ConvertedScopeMembers.HasExtensionMethod);
    await Assert.That(calls).DoesNotContain(ConvertedScopeMembers.HasExtensionKeyMethod);
    await Assert.That(calls).DoesNotContain(ConvertedScopeMembers.HasExtensionValueMethod);
    await Assert.That(calls).Contains(PerspectiveScopeTables.ExtensionsMethod)
      .Because("the predicate still translates, over the extensions' rows");
  }

  // ============================================================
  // The interceptor
  // ============================================================

  [Test]
  public async Task TheInterceptor_WithoutAContext_LeavesTheQueryUnchangedAsync() {
    var interceptor = new ConvertedScopeQueryInterceptor();
    await using var context = new RewriterContext(_options, Shape.Full);

    var withoutContext = interceptor.QueryCompilationStarting(_principalCount, _eventData(null));
    var withContext = interceptor.QueryCompilationStarting(_principalCount, _eventData(context));

    await Assert.That(withoutContext).IsSameReferenceAs(_principalCount)
      .Because("with no context there is no model to say the scope is converted");
    await Assert.That(_calls(withContext)).Contains(ConvertedScopeMembers.CountMethod)
      .Because("precondition: with the context the same query is rewritten through its model");
  }

  private static QueryExpressionEventData _eventData(DbContext? context) =>
    new(
      eventDefinition: null!,
      messageGenerator: static (_, _) => string.Empty,
      context: context,
      queryExpression: _principalCount,
      expressionPrinter: new ExpressionPrinter());
}
