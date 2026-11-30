// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Issue #2671: the DbSet properties the generator adds to a context are unique for every set of models the
/// context holds. A model keeps the name it always had when no other model claims it; models whose names
/// collide are named by their nesting path, then by their namespace too, and as a last resort by a number.
/// </summary>
/// <docs>fundamentals/perspectives/table-naming#dbset-names</docs>
[Category("SourceGenerators")]
public partial class DbSetNamingTests {
  private static string _context(string models) => $$"""
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    {{models}}

    namespace TestApp {
      [WhizbangDbContext]
      public partial class AppDbContext : DbContext {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }
      }
    }
    """;

  private static string _perspective(string model, string name) => $$"""
      public class {{name}} : IPerspectiveFor<{{model}}, Noted> {
        public {{model}} Apply({{model}} currentData, Noted @event) => currentData;
      }
    """;

  [GeneratedRegex(@"public DbSet<PerspectiveRow<(.+?)>> (\w+) =>")]
  private static partial Regex _dbSetPattern();

  /// <summary>The DbSet name of each model, keyed by the model's fully qualified name.</summary>
  private static async Task<(Dictionary<string, string> Names, IReadOnlyList<Diagnostic> Errors)> _dbSetsAsync(string source) {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var partialClass = result.GeneratedSources.First(s => s.HintName.Contains("AppDbContext.Generated")).SourceText.ToString();
    var names = _dbSetPattern().Matches(partialClass).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

    // The generated partial compiled with the consumer's code: a duplicate member is CS0102.
    var parseOptions = (CSharpParseOptions)result.Compilation.SyntaxTrees[0].Options;
    var compiled = result.Compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(partialClass, parseOptions));
    var errors = compiled.GetDiagnostics().Where(d => d.Id == "CS0102").ToList();
    return (names, errors);
  }

  [Test]
  public async Task TwoModelsNestedInOneType_GetDistinctNamesAsync() {
    var source = _context("""
      namespace TestApp {
        public record Noted : IEvent;
        public static class Split {
          public record First(Guid Id);
          public record Second(Guid Id);
        }
      """ + _perspective("Split.First", "FirstPerspective") + _perspective("Split.Second", "SecondPerspective") + "}");

    var (names, errors) = await _dbSetsAsync(source);

    await Assert.That(errors).IsEmpty();
    await Assert.That(names["global::TestApp.Split.First"]).IsEqualTo("Split_Firsts");
    await Assert.That(names["global::TestApp.Split.Second"]).IsEqualTo("Split_Seconds");
  }

  [Test]
  public async Task TwoTopLevelModelsOfOneNameInTwoNamespaces_GetDistinctNamesAsync() {
    var source = _context("""
      namespace TestApp {
        public record Noted : IEvent;
      }
      namespace TestApp.Sales {
        using TestApp;
        [PerspectiveTable("wh_per_sales_order")]
        public record Order(Guid Id);
      """ + _perspective("Order", "OrderPerspective") + """
      }
      namespace TestApp.Billing {
        using TestApp;
        [PerspectiveTable("wh_per_billing_order")]
        public record Order(Guid Id);
      """ + _perspective("Order", "OrderPerspective") + "}");

    var (names, errors) = await _dbSetsAsync(source);

    await Assert.That(errors).IsEmpty();
    await Assert.That(names["global::TestApp.Sales.Order"]).IsEqualTo("TestApp_Sales_Orders");
    await Assert.That(names["global::TestApp.Billing.Order"]).IsEqualTo("TestApp_Billing_Orders");
  }

  [Test]
  public async Task ANestedModelNamedLikeATopLevelOne_GetsADistinctNameAsync() {
    var source = _context("""
      namespace TestApp {
        public record Noted : IEvent;
        public static class Order {
          [PerspectiveTable("wh_per_order_nested")]
          public record Model(Guid Id);
        }
        public record OrderModel(Guid Id);
      """ + _perspective("Order.Model", "NestedPerspective") + _perspective("OrderModel", "TopPerspective") + "}");

    var (names, errors) = await _dbSetsAsync(source);

    await Assert.That(errors).IsEmpty();
    await Assert.That(names["global::TestApp.Order.Model"]).IsEqualTo("Order_Models");
    await Assert.That(names["global::TestApp.OrderModel"]).IsEqualTo("TestApp_OrderModels");
  }

  [Test]
  public async Task AModelNoOtherClaimsTheNameOf_KeepsItsNameAsync() {
    var source = _context("""
      namespace TestApp {
        public record Noted : IEvent;
        public static class Split {
          public record First(Guid Id);
          public record Second(Guid Id);
        }
        public static class Single {
          public record Model(Guid Id);
        }
        public record Invoice(Guid Id);
      """ + _perspective("Split.First", "FirstPerspective") + _perspective("Split.Second", "SecondPerspective")
        + _perspective("Single.Model", "SinglePerspective") + _perspective("Invoice", "InvoicePerspective") + "}");

    var (names, _) = await _dbSetsAsync(source);

    await Assert.That(names["global::TestApp.Single.Model"]).IsEqualTo("SingleModels");
    await Assert.That(names["global::TestApp.Invoice"]).IsEqualTo("Invoices");
  }

  [Test]
  public async Task ModelsNoNameTellsApart_AreNumberedInTheOrderOfTheirTypesAsync() {
    var source = _context("""
      namespace TestApp {
        public record Noted : IEvent;
        public record Alpha;
        public record Beta;
        public static class Box<T> {
          public record Model(Guid Id);
        }
      """ + _perspective("Box<Alpha>.Model", "AlphaPerspective") + _perspective("Box<Beta>.Model", "BetaPerspective") + "}");

    var (names, errors) = await _dbSetsAsync(source);

    await Assert.That(errors).IsEmpty();
    await Assert.That(names["global::TestApp.Box<global::TestApp.Alpha>.Model"]).IsEqualTo("TestApp_Box_Models");
    await Assert.That(names["global::TestApp.Box<global::TestApp.Beta>.Model"]).IsEqualTo("TestApp_Box_Models2");
  }
}
