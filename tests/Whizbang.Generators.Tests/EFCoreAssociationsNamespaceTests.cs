// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions.Extensions;
using Whizbang.Data.EFCore.Custom;
using Whizbang.Data.EFCore.Postgres.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// A <c>[WhizbangDbContext]</c> with perspectives compiles wherever it is declared (#3105).
/// </summary>
/// <remarks>
/// The schema extension is generated into <c>&lt;context namespace&gt;.Generated</c>, and the perspective associations
/// into <c>&lt;assembly name&gt;.Generated</c>. The extension called the associations' extension method unqualified,
/// which resolves only when the two namespaces are the same, so a context outside the assembly-name namespace failed to
/// compile with CS1061.
/// </remarks>
/// <tests>src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</tests>
[Category("SourceGenerators")]
public class EFCoreAssociationsNamespaceTests {
  private static string _consumer(string contextNamespace) => $$"""
    global using System;
    global using System.Collections.Generic;
    global using System.Linq;
    global using System.Threading;
    global using System.Threading.Tasks;

    namespace Consumer.App.Shop {
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      public record OrderPlaced : IEvent {
        [StreamId] public Guid OrderId { get; init; }
      }

      public record OrderView {
        [StreamId] public Guid OrderId { get; init; }
      }

      public class OrderPerspective : IPerspectiveFor<OrderView, OrderPlaced> {
        public OrderView Apply(OrderView currentData, OrderPlaced @event) => currentData with { OrderId = @event.OrderId };
      }
    }

    namespace {{contextNamespace}} {
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      [WhizbangDbContext]
      public partial class ShopDbContext : DbContext {
        public ShopDbContext(DbContextOptions<ShopDbContext> options) : base(options) { }
      }
    }
    """;

  [RequiresAssemblyFiles]
  private static (string GeneratedSource, IReadOnlyList<Diagnostic> Unresolved) _generate(
      string contextNamespace, string? assemblyName = "Consumer.App") {
    IIncrementalGenerator[] generators = [
      new EFCoreServiceRegistrationGenerator(), new EFCorePerspectiveConfigurationGenerator(),
      new EFCorePerspectiveAssociationGenerator(), new PerspectivePersistenceJsonContextGenerator(),
    ];
    var (result, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      generators, _consumer(contextNamespace), assemblyName, [
        SharedMetadataReferences.FromFile(typeof(DbContext).Assembly.Location),
        SharedMetadataReferences.FromFile(typeof(WhizbangDbContextAttribute).Assembly.Location),
      ]);

    var unresolved = output.GetDiagnostics()
      .Where(d => d.Severity == DiagnosticSeverity.Error
        && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
          .Contains("RegisterPerspectiveAssociationsAsync", StringComparison.Ordinal))
      .ToList();
    return (string.Concat(result.GeneratedTrees.Select(t => t.ToString())), unresolved);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ContextOutsideTheAssemblyNamespace_RegistersItsAssociations_AndCompilesAsync() {
    var (source, unresolved) = _generate("Consumer.App.Data");

    await Assert.That(source).Contains("RegisterPerspectiveAssociationsAsync(")
      .Because("the context has a perspective, so its schema extension registers the associations");
    await Assert.That(unresolved).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ContextInTheAssemblyNamespace_StillCompilesAsync() {
    var (_, unresolved) = _generate("Consumer.App");

    await Assert.That(unresolved).IsEmpty();
  }

  /// <summary>
  /// An unnamed assembly's associations fall back to <c>Whizbang.Core.Generated</c>, and the call follows them there
  /// rather than to the service name's own fallback.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task UnnamedAssembly_CallsTheAssociationsWhereTheyAreGeneratedAsync() {
    var (source, unresolved) = _generate("Consumer.App.Data", assemblyName: null);

    await Assert.That(source)
      .Contains("global::Whizbang.Core.Generated.EFCorePerspectiveAssociationExtensions.RegisterPerspectiveAssociationsAsync(");
    await Assert.That(unresolved).IsEmpty();
  }
}
