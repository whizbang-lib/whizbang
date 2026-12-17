// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Transports.HotChocolate.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// A GraphQL lens whose implementation customizes its query keeps running through it (#3166): the generator tells a
/// pass-through implementation from a custom one, and a custom one's field is the Entity Framework Core field on every
/// engine, with WHIZ066 saying so.
/// </summary>
/// <docs>operations/diagnostics/whiz066</docs>
public class GraphQLLensCustomQueryGeneratorTests {
  private const string PREAMBLE = """
    using System;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Whizbang.Core;
    using Whizbang.Core.Lenses;
    using Whizbang.Core.Perspectives;
    using Whizbang.Transports.HotChocolate;

    namespace TestApp;

    [SuppressIndexAdvisory("generator fixture")]
    public class CatalogItem {
      [StreamId]
      public Guid Id { get; init; }
      public int Count { get; init; }
    }

    [GraphQLLens(QueryName = "items")]
    public interface IItemLens : ILensQuery<CatalogItem>;

    public abstract class Over<TModel>(ILensQuery<TModel> inner) : ILensQuery<TModel> where TModel : class {
      public IScopedLensAccess<TModel> Scope(QueryScope scope) => inner.Scope(scope);
      public IScopedLensAccess<TModel> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);
      public IScopedLensAccess<TModel> DefaultScope => inner.DefaultScope;
      public virtual IQueryable<PerspectiveRow<TModel>> Query => inner.Query;
      public Task<TModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
    }
    """;

  private const string SQL_CONDITION =
    "if (global::Whizbang.Transports.HotChocolate.Querying.WhizbangLensQueryEngine.IsSql(descriptor.Extend().Context)"
    + " && global::Whizbang.Transports.HotChocolate.Querying.WhizbangLensQueryEngine.RunsOnSql<global::TestApp.CatalogItem>(descriptor.Extend().Context.Services, typeof(global::TestApp.IItemLens), ";

  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  private static (string Code, IReadOnlyList<Diagnostic> Diagnostics) _generate(string implementation) {
    var result = GeneratorTestHelper.RunGenerator<GraphQLLensTypeGenerator>(PREAMBLE + Environment.NewLine + implementation);
    var code = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangLensQueries.g.cs") ?? "";
    return (code, result.Diagnostics);
  }

  private static IEnumerable<Diagnostic> _whiz066(IReadOnlyList<Diagnostic> diagnostics) => diagnostics.Where(d => d.Id == "WHIZ066");

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task APassThroughImplementation_RunsOnTheSqlEngine_NamedAsVerifiedAsync() {
    var (code, diagnostics) = _generate("""
      public sealed class ItemLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens;
      """);

    await Assert.That(code).Contains(SQL_CONDITION + "[typeof(global::TestApp.ItemLens)])) {");
    await Assert.That(_whiz066(diagnostics)).IsEmpty();
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task EveryPassThroughForm_IsRecognizedAsync() {
    // A field, a property, a getter with a body, and an expression-bodied getter, each reading the model's lens query.
    var (code, diagnostics) = _generate("""
      public sealed class FieldLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens {
        private readonly ILensQuery<CatalogItem> _inner = inner;
        public override IQueryable<PerspectiveRow<CatalogItem>> Query => _inner.Query;
      }
      public sealed class PropertyLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens {
        private ILensQuery<CatalogItem> Inner { get; } = inner;
        public override IQueryable<PerspectiveRow<CatalogItem>> Query { get { return Inner.Query; } }
      }
      public sealed class GetterLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens {
        public override IQueryable<PerspectiveRow<CatalogItem>> Query { get => inner.Query; }
      }
      """);

    await Assert.That(code).Contains(SQL_CONDITION + "[typeof(global::TestApp.FieldLens), typeof(global::TestApp.GetterLens), typeof(global::TestApp.PropertyLens)])) {");
    await Assert.That(_whiz066(diagnostics)).IsEmpty();
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task ACustomQuery_KeepsTheEFCoreField_OnEveryEngine_AndWarnsAsync() {
    var (code, diagnostics) = _generate("""
      public sealed class ItemLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens {
        public override IQueryable<PerspectiveRow<CatalogItem>> Query => base.Query.Where(row => row.Data.Count > 1);
      }
      """);

    await Assert.That(code).DoesNotContain("WhizbangLensQueryEngine.IsSql");
    await Assert.That(code).DoesNotContain("PerspectiveSqlLensQuery<global::TestApp.CatalogItem>");
    await Assert.That(code).Contains(".Resolve(context => context.Service<global::TestApp.IItemLens>().Query);");
    var warning = _whiz066(diagnostics).Single();
    await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
    await Assert.That(warning.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("'items'").And.Contains("TestApp.ItemLens")
      .And.Contains("DefaultFilter");
    await Assert.That(warning.Descriptor.HelpLinkUri).IsEqualTo("https://whizbang-lib.github.io/docs/operations/diagnostics/whiz066");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AnyQueryThatIsNotTheModelsLensQuery_IsCustomAsync() {
    // An auto-property, a member of another type, a call, a member read off something other than a lens query: each could
    // return rows the model's lens query would not.
    string[] customs = [
      "public IQueryable<PerspectiveRow<CatalogItem>> Query { get; } = Enumerable.Empty<PerspectiveRow<CatalogItem>>().AsQueryable();",
      "private readonly Holder _holder = new(); public IQueryable<PerspectiveRow<CatalogItem>> Query => _holder.Query;",
      "public IQueryable<PerspectiveRow<CatalogItem>> Query => Make();",
      "public IQueryable<PerspectiveRow<CatalogItem>> Query { get { var q = Make(); return q; } }",
      "public IQueryable<PerspectiveRow<CatalogItem>> Query => this.Make();",
      "public IQueryable<PerspectiveRow<CatalogItem>> Query => Unknown.Query;",
      // A nested type's static member, not a lens query the class holds.
      "private static class Nested { public static IQueryable<PerspectiveRow<CatalogItem>> Query => Enumerable.Empty<PerspectiveRow<CatalogItem>>().AsQueryable(); } public IQueryable<PerspectiveRow<CatalogItem>> Query => Nested.Query;",
    ];

    foreach (var query in customs) {
      var (code, diagnostics) = _generate($$"""
        public sealed class Holder { public IQueryable<PerspectiveRow<CatalogItem>> Query => Enumerable.Empty<PerspectiveRow<CatalogItem>>().AsQueryable(); }
        public sealed class ItemLens(ILensQuery<CatalogItem> inner) : IItemLens {
          private static IQueryable<PerspectiveRow<CatalogItem>> Make() => Enumerable.Empty<PerspectiveRow<CatalogItem>>().AsQueryable();
          {{query}}
          public IScopedLensAccess<CatalogItem> Scope(QueryScope scope) => inner.Scope(scope);
          public IScopedLensAccess<CatalogItem> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);
          public IScopedLensAccess<CatalogItem> DefaultScope => inner.DefaultScope;
          public Task<CatalogItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
        }
        """);

      await Assert.That(_whiz066(diagnostics).Count()).IsEqualTo(1).Because(query);
      await Assert.That(code).DoesNotContain("WhizbangLensQueryEngine.IsSql").Because(query);
    }
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task OneCustomImplementationAmongPassThroughs_MakesTheLensCustomAsync() {
    var (code, diagnostics) = _generate("""
      public sealed class PlainLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens;
      public sealed class FilteredLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens {
        public override IQueryable<PerspectiveRow<CatalogItem>> Query => base.Query.Where(row => row.Data.Count > 1);
      }
      """);

    await Assert.That(_whiz066(diagnostics).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("TestApp.FilteredLens");
    await Assert.That(code).DoesNotContain("WhizbangLensQueryEngine.IsSql");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task NoImplementationInTheCompilation_IsCheckedWhenTheSchemaIsBuiltAsync() {
    // An implementation in another assembly cannot be read here; the schema build checks the registered one instead.
    var (code, diagnostics) = _generate("");

    await Assert.That(code).Contains(SQL_CONDITION + "[])) {");
    await Assert.That(_whiz066(diagnostics)).IsEmpty();
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AnAbstractImplementation_IsNotRegistered_AndIsLeftOutAsync() {
    var (code, _) = _generate("""
      public abstract class BaseLens(ILensQuery<CatalogItem> inner) : Over<CatalogItem>(inner), IItemLens {
        public override IQueryable<PerspectiveRow<CatalogItem>> Query => base.Query.Where(row => row.Data.Count > 1);
      }
      """);

    await Assert.That(code).Contains(SQL_CONDITION + "[])) {");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AQueryNotDeclaredAsAProperty_IsCustomAsync() {
    // A positional record's Query is declared by its parameter: no getter to read, so it could return anything.
    var (code, diagnostics) = _generate("""
      public sealed record ItemLens(ILensQuery<CatalogItem> Inner, IQueryable<PerspectiveRow<CatalogItem>> Query) : IItemLens {
        public IScopedLensAccess<CatalogItem> Scope(QueryScope scope) => Inner.Scope(scope);
        public IScopedLensAccess<CatalogItem> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => Inner.ScopeOverride(scope, overrideValues);
        public IScopedLensAccess<CatalogItem> DefaultScope => Inner.DefaultScope;
        public Task<CatalogItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Inner.GetByIdAsync(id, cancellationToken);
      }
      """);

    await Assert.That(_whiz066(diagnostics).Count()).IsEqualTo(1);
    await Assert.That(code).DoesNotContain("WhizbangLensQueryEngine.IsSql");
  }
}
