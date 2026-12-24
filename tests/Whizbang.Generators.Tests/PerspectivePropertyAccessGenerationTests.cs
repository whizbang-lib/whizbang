// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated EF Core configuration has EF Core use a property, never its backing field, for each member whose backing
/// field the query precompiler cannot reach: every member of the generic row, and every collection in the document that
/// has a setter (#3176). Per member, never model-wide.
/// </summary>
/// <remarks>
/// <para>
/// dotnet/efcore#40022: for a member of a generic entity type reached through its backing field, the precompiler names an
/// unsafe accessor after the generic type, with a backtick in the name, and the generated code does not compile.
/// dotnet/efcore#40023: for a <c>List&lt;T&gt;</c> reached through its backing field, it declares a by-value field
/// accessor, which throws <c>BadImageFormatException</c> on the first read. Through a property, neither accessor exists.
/// </para>
/// <para>
/// Model-wide property access would also reach every <c>init</c> member of a model, which the precompiled code cannot
/// assign (CS8852), so the mode is set member by member.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCorePerspectiveConfigurationGenerator.cs</code-under-test>
/// <docs>operations/deployment/native-aot</docs>
public class PerspectivePropertyAccessGenerationTests {
  private const string PROPERTY = ".UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property)";

  private const string MAPPED = """
    using System;
    using System.Collections.Generic;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record OrderPlaced : IEvent;

    public class LineItem {
      public string Sku { get; set; } = "";
      public List<string> Notes { get; set; } = [];
      public List<string> Frozen { get; init; } = [];
    }

    public class Address {
      public string City { get; set; } = "";
      public List<string> Lines { get; set; } = [];
    }

    public class OrderModel {
      private readonly List<string> _watched = [];

      [StreamId]
      public Guid Id { get; init; }
      public List<string> Tags { get; set; } = [];
      public List<string> Labels { get; private set; } = [];
      public List<string> Fixed { get; init; } = [];
      public List<string> Watched => _watched;
      public string[] Codes { get; set; } = [];
      public Dictionary<string, string> Attributes { get; set; } = new();
      public Address Ship { get; init; } = new();
      public List<LineItem> Items { get; set; } = [];
    }

    public class OrderPerspective : IPerspectiveFor<OrderModel, OrderPlaced> {
      public OrderModel Apply(OrderModel currentData, OrderPlaced @event) => currentData;
    }

    [WhizbangDbContext]
    public class OrderDbContext : DbContext {
      public OrderDbContext(DbContextOptions<OrderDbContext> options) : base(options) { }
    }
    """;

  private const string POLYMORPHIC = """
    using System;
    using System.Collections.Generic;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record ShapeDrawn : IEvent;

    public abstract class Shape { public string Name { get; set; } = ""; }
    public sealed class Circle : Shape { public double Radius { get; set; } }

    public class DrawingModel {
      [StreamId]
      public Guid Id { get; init; }
      public Shape? Main { get; set; }
      public List<Shape> Items { get; set; } = [];
    }

    public class DrawingPerspective : IPerspectiveFor<DrawingModel, ShapeDrawn> {
      public DrawingModel Apply(DrawingModel currentData, ShapeDrawn @event) => currentData;
    }

    [WhizbangDbContext]
    public class DrawingDbContext : DbContext {
      public DrawingDbContext(DbContextOptions<DrawingDbContext> options) : base(options) { }
    }
    """;

  private static async Task<string> _generateAsync(string source) {
    var result = await GeneratorTestHelpers.RunEFCoreGeneratorWithEFCoreReferencesAsync(source);
    return string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));
  }

  [Test]
  public async Task TheRowsScalarMembers_UseTheirPropertiesAsync() {
    var output = await _generateAsync(MAPPED);

    await Assert.That(output).Contains($"entity.Property(e => e.Id).HasColumnName(\"id\"){PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).Contains($"entity.Property(e => e.CreatedAt).HasColumnName(\"created_at\").IsRequired(){PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).Contains($"entity.Property(e => e.UpdatedAt).HasColumnName(\"updated_at\").IsRequired(){PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).Contains($"entity.Property(e => e.Version).HasColumnName(\"version\").IsRequired(){PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).Contains($"entity.Property(e => e.DeletedAt).HasColumnName(\"deleted_at\"){PROPERTY};", StringComparison.Ordinal)
      .Because("the deletion time is a member of the generic row as well");
  }

  [Test]
  public async Task TheRowsDocuments_UseTheirPropertiesAsync() {
    var output = await _generateAsync(MAPPED);

    await Assert.That(output).Contains($"d{PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).Contains($"m{PROPERTY};", StringComparison.Ordinal);
  }

  /// <summary>
  /// upstream-workaround: dotnet/efcore#40026. The scope is mapped by the library for the EF Core line the consumer
  /// builds against (#3297): one converted value where a native read cannot meet a complex collection, the complex
  /// property elsewhere. Its property access is set there (PerspectiveScopeMappingTests).
  /// </summary>
  [Test]
  public async Task TheRowsScope_IsMappedByTheLibraryForTheEfCoreLineAsync() {
    var output = await _generateAsync(MAPPED);

    await Assert.That(output).Contains(
      "global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveScopeMapping.Map(entity);", StringComparison.Ordinal);
    await Assert.That(output).DoesNotContain("entity.ComplexProperty(e => e.Scope", StringComparison.Ordinal)
      .Because("a complex scope holds a complex collection, which a native AOT read cannot materialize");
  }

  [Test]
  public async Task EachCollectionWithASetter_UsesItsProperty_AtAnyDepth_AndNoOtherMemberDoesAsync() {
    var output = await _generateAsync(MAPPED);

    await Assert.That(output).Contains(
      "global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectivePropertyAccess.UseProperties(d, \"Tags\", \"Labels\", \"Ship.Lines\", \"Items\", \"Items.Notes\");",
      StringComparison.Ordinal)
      .Because("a setter of any visibility will do; an init or get-only collection, an array and a dictionary are left alone");
  }

  [Test]
  public async Task NothingIsSetModelWideAsync() {
    var output = await _generateAsync(MAPPED);

    await Assert.That(output).DoesNotContain("modelBuilder.UsePropertyAccessMode", StringComparison.Ordinal)
      .Because("model-wide property access reaches every init member of a model, which precompiled code cannot assign");
    await Assert.That(output).DoesNotContain("UseDefaultPropertyAccessMode", StringComparison.Ordinal);
  }

  [Test]
  public async Task APolymorphicRow_UsesItsProperties_ForEveryRowMemberAsync() {
    var output = await _generateAsync(POLYMORPHIC);

    await Assert.That(output).Contains($"entity.Property(e => e.Id).HasColumnName(\"id\"){PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).Contains(
      $".ConverterFor<global::TestApp.DrawingModel>()){PROPERTY};", StringComparison.Ordinal)
      .Because("the opaque document is a member of the generic row");
    await Assert.That(output).Contains(
      $".ConverterFor<global::Whizbang.Core.Lenses.PerspectiveMetadata>()){PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).Contains(
      $".ConverterFor<global::Whizbang.Core.Lenses.PerspectiveScope>()){PROPERTY};", StringComparison.Ordinal);
    await Assert.That(output).DoesNotContain("PerspectivePropertyAccess.UseProperties(d,", StringComparison.Ordinal)
      .Because("Entity Framework never looks inside an opaque document, so it has no member to reach");
  }
}
