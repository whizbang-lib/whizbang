// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// WHIZ403 (#3143): a constructor that asks for <c>ILensQuery&lt;T&gt;</c> for a model no perspective produces. The EF Core
/// generator registers <c>ILensQuery&lt;T&gt;</c> only for the models of its DbContexts' perspectives, so such a request
/// compiled cleanly and failed at startup, when the container could not build the class that asked.
/// </summary>
/// <docs>operations/diagnostics/whiz403</docs>
[Category("Diagnostics")]
public class LensQueryWithoutPerspectiveTests {

  private const string PRELUDE = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Lenses;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace Shop;

    public record ProductCreatedEvent : IEvent {
      [StreamId] public Guid ProductId { get; init; }
      public string Name { get; init; } = "";
    }

    public record ProductDto {
      [StreamId] public Guid ProductId { get; init; }
      public string Name { get; init; } = "";
    }

    public class ProductCatalogPerspective : IPerspectiveFor<ProductDto, ProductCreatedEvent> {
      public ProductDto Apply(ProductDto currentData, ProductCreatedEvent @event) => new() { ProductId = @event.ProductId, Name = @event.Name };
    }

    // The read model a lens reads; whether a perspective produces it is what each test decides.
    public record OrderReadModel {
      [StreamId] public Guid OrderId { get; init; }
      public string Status { get; init; } = "";
    }

    [WhizbangDbContext(Schema = "bff")]
    public class ShopDbContext : DbContext {
      public ShopDbContext(DbContextOptions<ShopDbContext> options) : base(options) { }
    }
    """;

  /// <summary>
  /// The sample's shape: a lens class whose primary constructor takes <c>ILensQuery&lt;OrderReadModel&gt;</c>, in a project
  /// whose only perspective produces another model. Reported on the parameter, naming the class and the model.
  /// </summary>
  [Test]
  public async Task PrimaryConstructor_LensQueryForAModelNoPerspectiveProduces_ReportsWHIZ403Async() {
    var source = PRELUDE + """

      public class OrderLens(ILensQuery<OrderReadModel> query) {
        public ILensQuery<OrderReadModel> Query => query;
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var whiz403 = result.Diagnostics.Where(d => d.Id == "WHIZ403").ToList();
    await Assert.That(whiz403).Count().IsEqualTo(1);
    await Assert.That(whiz403[0].Severity).IsEqualTo(DiagnosticSeverity.Error)
      .Because("a warning does not stop a project that does not treat warnings as errors from shipping the startup failure");
    await Assert.That(whiz403[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .Contains("Shop.OrderLens").And.Contains("Shop.OrderReadModel");
    await Assert.That(whiz403[0].Location.IsInSource).IsTrue()
      .Because("the diagnostic points at the parameter that asks for the lens query, not at nothing");
    var span = whiz403[0].Location.SourceSpan;
    await Assert.That(source.Substring(span.Start, span.Length)).IsEqualTo("ILensQuery<OrderReadModel> query");
  }

  /// <summary>An explicit constructor is the same request.</summary>
  [Test]
  public async Task ExplicitConstructor_LensQueryForAModelNoPerspectiveProduces_ReportsWHIZ403Async() {
    var source = PRELUDE + """

      public class OrderLens {
        public OrderLens(ILensQuery<OrderReadModel> query) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Count(d => d.Id == "WHIZ403")).IsEqualTo(1);
  }

  /// <summary>Adding the perspective is the fix: the same lens is then registered and nothing is reported.</summary>
  [Test]
  public async Task LensQueryForAModelAPerspectiveProduces_ReportsNothingAsync() {
    var source = PRELUDE + """

      public record OrderCreatedEvent : IEvent {
        [StreamId] public Guid OrderId { get; init; }
      }

      public class OrderPerspective : IPerspectiveFor<OrderReadModel, OrderCreatedEvent> {
        public OrderReadModel Apply(OrderReadModel currentData, OrderCreatedEvent @event) => new() { OrderId = @event.OrderId, Status = "Created" };
      }

      public class OrderLens(ILensQuery<OrderReadModel> query) {
        public ILensQuery<OrderReadModel> Query => query;
      }

      public class ProductLens(ILensQuery<ProductDto> query) {
        public ILensQuery<ProductDto> Query => query;
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ403")).IsEmpty();
  }

  /// <summary>
  /// A perspective whose keys match none of the project's DbContexts registers nothing either, so the request is still
  /// one nothing answers.
  /// </summary>
  [Test]
  public async Task LensQueryForAModelOnlyAnUnmatchedPerspectiveProduces_ReportsWHIZ403Async() {
    var source = PRELUDE + """

      public record OrderCreatedEvent : IEvent {
        [StreamId] public Guid OrderId { get; init; }
      }

      [WhizbangPerspective("reporting")]
      public class OrderPerspective : IPerspectiveFor<OrderReadModel, OrderCreatedEvent> {
        public OrderReadModel Apply(OrderReadModel currentData, OrderCreatedEvent @event) => new() { OrderId = @event.OrderId, Status = "Created" };
      }

      public class OrderLens(ILensQuery<OrderReadModel> query) {
        public ILensQuery<OrderReadModel> Query => query;
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Count(d => d.Id == "WHIZ403")).IsEqualTo(1);
  }

  /// <summary>
  /// A project with no DbContext registers no lens query at all, so its lens queries come from elsewhere (a referenced
  /// project's registration); this generator cannot say anything about them.
  /// </summary>
  [Test]
  public async Task ProjectWithNoDbContext_ReportsNothingAsync() {
    var source = """
      using System;
      using Whizbang.Core;
      using Whizbang.Core.Lenses;

      namespace Shop;

      public record OrderReadModel {
        [StreamId] public Guid OrderId { get; init; }
      }

      public class OrderLens(ILensQuery<OrderReadModel> query) {
        public ILensQuery<OrderReadModel> Query => query;
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ403")).IsEmpty();
  }

  /// <summary>
  /// What is not a request from the container is not reported: a lens query over a type parameter (the closing type
  /// decides), and an ordinary method's parameter (the caller supplies it).
  /// </summary>
  [Test]
  public async Task GenericModelOrMethodParameter_ReportsNothingAsync() {
    var source = PRELUDE + """

      public class GenericLens<TModel>(ILensQuery<TModel> query) where TModel : class {
        public ILensQuery<TModel> Query => query;
      }

      public static class OrderQueries {
        public static int Count(ILensQuery<OrderReadModel> query) => 0;
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ403")).IsEmpty();
  }

  /// <summary>
  /// Only Whizbang's lens query is checked: a model that does not compile is the compiler's to report, and a type of
  /// another namespace that happens to be named ILensQuery (an interface or a class) is not a lens query.
  /// </summary>
  [Test]
  public async Task UndefinedModelOrALookAlikeILensQuery_ReportsNothingAsync() {
    var source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace Shop {
        using Whizbang.Core.Lenses;

        public record OrderReadModel { public string Status { get; init; } = ""; }

        [WhizbangDbContext(Schema = "bff")]
        public class ShopDbContext : DbContext {
          public ShopDbContext(DbContextOptions<ShopDbContext> options) : base(options) { }
        }

        public class BrokenLens(ILensQuery<NoSuchModel> query) {
          public object Query => query;
        }
      }

      namespace Other {
        public interface ILensQuery<T> { }
        public class Holder(ILensQuery<Shop.OrderReadModel> query) { public object Query => query; }
      }

      namespace Other2 {
        public class ILensQuery<T> { }
        public class Holder(ILensQuery<Shop.OrderReadModel> query) { public object Query => query; }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ403")).IsEmpty();
  }

  /// <summary>
  /// A multi-model lens query over an unknown model is WHIZ401's; WHIZ403 is the single-model request and does not
  /// report it a second time.
  /// </summary>
  [Test]
  public async Task MultiModelLensQuery_IsLeftToWHIZ401Async() {
    var source = PRELUDE + """

      public class Dashboard(ILensQuery<ProductDto, OrderReadModel> query) {
        public ILensQuery<ProductDto, OrderReadModel> Query => query;
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ403")).IsEmpty();
    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ401")).IsNotEmpty();
  }
}
