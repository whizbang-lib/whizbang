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

  private static string _itemLens(string query) => $$"""
    public sealed class ItemLens(ILensQuery<CatalogItem> inner) : IItemLens {
      {{query}}
      public IScopedLensAccess<CatalogItem> Scope(QueryScope scope) => inner.Scope(scope);
      public IScopedLensAccess<CatalogItem> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);
      public IScopedLensAccess<CatalogItem> DefaultScope => inner.DefaultScope;
      public Task<CatalogItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
    }
    """;

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AGetterDeclaredAfterAnotherAccessor_IsStillReadAsync() {
    var (code, diagnostics) = _generate(_itemLens("public IQueryable<PerspectiveRow<CatalogItem>> Query { set { } get => inner.Query; }"));

    await Assert.That(code).Contains(SQL_CONDITION + "[typeof(global::TestApp.ItemLens)])) {");
    await Assert.That(_whiz066(diagnostics)).IsEmpty();
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AQueryPropertyWithNoGetterYet_IsCustom_AndTheGeneratorKeepsRunningAsync() {
    // The generator runs on code as it is typed: a property with no accessors, or with no getter, returns nothing the
    // generator can recognize as the model's lens query.
    string[] unfinished = [
      "public IQueryable<PerspectiveRow<CatalogItem>> Query { }",
      "public IQueryable<PerspectiveRow<CatalogItem>> Query { set { } }",
    ];

    foreach (var query in unfinished) {
      var (code, diagnostics) = _generate(_itemLens(query));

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

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AQueryInheritedFromAnotherAssembly_IsCustom_SinceItsGetterCannotBeReadAsync() {
    // The base class is compiled on its own and referenced as metadata, as a library a consumer depends on would be.
    var library = GeneratorTestHelper.CreateCompilationWithFullReferences("LensLibrary", """
      using System;
      using System.Linq;
      using System.Threading;
      using System.Threading.Tasks;
      using Whizbang.Core.Lenses;

      namespace Library;

      public abstract class LibraryLens<TModel>(ILensQuery<TModel> inner) : ILensQuery<TModel> where TModel : class {
        public IScopedLensAccess<TModel> Scope(QueryScope scope) => inner.Scope(scope);
        public IScopedLensAccess<TModel> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);
        public IScopedLensAccess<TModel> DefaultScope => inner.DefaultScope;
        public IQueryable<PerspectiveRow<TModel>> Query => inner.Query;
        public Task<TModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
      }
      """);
    await using var image = new MemoryStream();
    var emitted = library.Emit(image);
    await Assert.That(emitted.Success).IsTrue().Because(string.Join("; ", emitted.Diagnostics));
    var consumer = GeneratorTestHelper.CreateCompilationWithFullReferences("TestAssembly", PREAMBLE + Environment.NewLine + """
      public sealed class ItemLens(ILensQuery<CatalogItem> inner) : Library.LibraryLens<CatalogItem>(inner), IItemLens;
      """).AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
    await Assert.That(consumer.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty()
      .Because("the consumer must compile against the library, or the generator sees no implementation at all");

    var result = GeneratorTestHelper.RunGenerator<GraphQLLensTypeGenerator>(consumer, []);

    await Assert.That(_whiz066(result.Diagnostics).Count()).IsEqualTo(1);
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task ALensOverTwoModels_HasNoModelLensQuery_AndIsReadAsCustomAsync() {
    // The discovery reads every [GraphQLLens] interface a class implements; one without a single-model lens query has
    // no Query to read, so it is taken as custom (and the generator offers no field for it).
    var (_, diagnostics) = _generate("""
      [GraphQLLens(QueryName = "pairs")]
      public interface IPairLens : ILensQuery<CatalogItem, CatalogItem>;
      public sealed class PairLens(ILensQuery<CatalogItem, CatalogItem> inner) : IPairLens {
        public IScopedMultiLensAccess<CatalogItem, CatalogItem> Scope(QueryScope scope) => inner.Scope(scope);
        public IScopedMultiLensAccess<CatalogItem, CatalogItem> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);
        public IScopedMultiLensAccess<CatalogItem, CatalogItem> DefaultScope => inner.DefaultScope;
        [Obsolete("Use scope API")] public IQueryable<PerspectiveRow<T>> Query<T>() where T : class => inner.Query<T>();
        public Task<T?> GetByIdAsync<T>(Guid id, CancellationToken cancellationToken = default) where T : class => inner.GetByIdAsync<T>(id, cancellationToken);
      }
      """);

    await Assert.That(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error && d.Id.StartsWith("WHIZ", StringComparison.Ordinal))).IsEmpty();
  }

  [Test]
  public async Task TheParser_NeverBuildsAPropertyWithNeitherABodyNorAccessorsAsync() {
    // The invariant the lens implementation discovery's getter lookup is excluded from coverage on: a property's
    // accessor list is null only when it has an expression body.
    var parsed = await Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("class C { public int Query } class D { public int Query { } }").GetRootAsync();

    await Assert.That(parsed.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax>()).IsNotEmpty();
    await Assert.That(parsed.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax>()
      .All(p => p.AccessorList is not null || p.ExpressionBody is not null)).IsTrue()
      .Because("a declaration with neither is read as a field, so the generator never meets one");
  }
}
