// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Transports.HotChocolate.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated lens field on both query engines (#3166), the query type its registration adds (#3178), and a lens's
/// default filter (#3180).
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
public class GraphQLLensDefaultFilterGeneratorTests {
  private const string PREAMBLE = """
    using System;
    using Whizbang.Core;
    using Whizbang.Core.Lenses;
    using Whizbang.Core.Perspectives;
    using Whizbang.Transports.HotChocolate;

    namespace TestApp;

    [SuppressIndexAdvisory("generator fixture")]
    public class CatalogItem {
      [StreamId]
      public Guid Id { get; init; }
      public DateTime? DeletedAt { get; init; }
    }
    """;

  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  private static (string Code, IReadOnlyList<Diagnostic> Diagnostics) _generate(string lens) {
    var result = GeneratorTestHelper.RunGenerator<GraphQLLensTypeGenerator>(PREAMBLE + Environment.NewLine + lens);
    var code = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangLensQueries.g.cs") ?? "";
    return (code, result.Diagnostics);
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task ALensField_IsGeneratedForBothEngines_ChosenWhenTheSchemaIsBuiltAsync() {
    var (code, _) = _generate("""
      [GraphQLLens(QueryName = "items")]
      public interface IItemLens : ILensQuery<CatalogItem>;
      """);

    await Assert.That(code).Contains("if (global::Whizbang.Transports.HotChocolate.Querying.WhizbangLensQueryEngine.IsSql(descriptor.Extend().Context) && ");
    await Assert.That(code).Contains(
      ".Resolve(context => new global::Whizbang.Transports.HotChocolate.Querying.PerspectiveSqlLensQuery<global::TestApp.CatalogItem>("
      + "context.Service<global::Whizbang.Core.Querying.IPerspectiveQuerySource<global::TestApp.CatalogItem>>()));");
    await Assert.That(code).Contains("resolvePagingProvider: global::Whizbang.Transports.HotChocolate.Querying.WhizbangSqlCursorPagingProvider.Resolve, ");
    await Assert.That(code).Contains(".Resolve(context => context.Service<global::TestApp.IItemLens>().Query);")
      .Because("the Entity Framework Core field is the one generated before the engine existed");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AnUnpagedLensField_OnTheSqlEngine_ReadsEveryRowAtItsLastStepAsync() {
    var (code, _) = _generate("""
      [GraphQLLens(QueryName = "items", EnablePaging = false)]
      public interface IItemLens : ILensQuery<CatalogItem>;
      """);

    await Assert.That(code).Contains(".Use(global::Whizbang.Transports.HotChocolate.Querying.WhizbangSqlLensFieldMiddleware.ReadAll)");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task TheRegistration_AddsTheQueryTypeItsFieldsExtend_UnlessTheHostDeclaresOneAsync() {
    var (code, _) = _generate("""
      [GraphQLLens(QueryName = "items")]
      public interface IItemLens : ILensQuery<CatalogItem>;
      """);

    await Assert.That(code).Contains("schema.TryAddRootType(");
    await Assert.That(code).Contains("global::HotChocolate.Language.OperationType.Query));");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task ADefaultFilter_IsMergedIntoTheFilterArgument_OnBothEnginesAsync() {
    var (code, diagnostics) = _generate("""
      [GraphQLLens(QueryName = "items", DefaultFilter = "{ data: { deletedAt: { eq: null } } }")]
      public interface IItemLens : ILensQuery<CatalogItem>;
      """);

    const string MIDDLEWARE = ".Use(global::Whizbang.Transports.HotChocolate.Querying.WhizbangLensDefaultFilter.Create(@\"{ data: { deletedAt: { eq: null } } }\"))";
    await Assert.That(code.Split(MIDDLEWARE).Length - 1).IsEqualTo(2);
    await Assert.That(diagnostics.Where(d => d.Id == "WHIZ065")).IsEmpty();
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task ADefaultFilterWithQuotes_IsEscapedInTheGeneratedLiteralAsync() {
    var (code, _) = _generate("""
      [GraphQLLens(QueryName = "items", DefaultFilter = "{ data: { name: { eq: \"x\" } } }")]
      public interface IItemLens : ILensQuery<CatalogItem>;
      """);

    await Assert.That(code).Contains("Create(@\"{ data: { name: { eq: \"\"x\"\" } } }\")");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task ADefaultFilterWithFilteringOff_IsWHIZ065_AndTheLensIsNotGeneratedAsync() {
    var (code, diagnostics) = _generate("""
      [GraphQLLens(QueryName = "items", EnableFiltering = false, DefaultFilter = "{ data: { deletedAt: { eq: null } } }")]
      public interface IItemLens : ILensQuery<CatalogItem>;
      """);

    var whiz065 = diagnostics.Single(d => d.Id == "WHIZ065");
    await Assert.That(whiz065.Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(whiz065.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("'items'");
    await Assert.That(code).DoesNotContain("descriptor.Field(\"items\")");
  }
}
