// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Transports.HotChocolate.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The subtype fields of a lens model's polymorphic members (#3166): one <c>as{Subtype}</c> field per subtype in the
/// abstract type's filter and sort inputs, declared with a typed expression and only on Whizbang's SQL engine.
/// </summary>
/// <docs>apis/graphql/query-engines#polymorphic-members</docs>
public class GraphQLLensPolymorphicGeneratorTests {
  private const string PREAMBLE = """
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;
    using Whizbang.Core;
    using Whizbang.Core.Lenses;
    using Whizbang.Core.Perspectives;
    using Whizbang.Transports.HotChocolate;

    namespace TestApp;

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
    [JsonDerivedType(typeof(Circle), "circle")]
    [JsonDerivedType(typeof(Square), "square")]
    public abstract record Shape { public string Label { get; init; } = ""; }
    public sealed record Circle : Shape { public double Radius { get; init; } public Tag? Tag { get; init; } }
    public sealed record Square : Shape { public double Side { get; init; } }

    [JsonDerivedType(typeof(RedTag), "red")]
    public abstract record Tag;
    public sealed record RedTag : Tag;

    public sealed record Holder { public Shape[] Shapes { get; init; } = []; }
    """;

  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  private static string _generate(string model) {
    var result = GeneratorTestHelper.RunGenerator<GraphQLLensTypeGenerator>(PREAMBLE + Environment.NewLine + model + """

      [GraphQLLens(QueryName = "items")]
      public interface IItemLens : ILensQuery<Item>;
      """);
    return GeneratorTestHelper.GetGeneratedSource(result, "WhizbangLensQueries.g.cs") ?? "";
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task EveryReachablePolymorphicType_GetsItsSubtypeFields_OnTheSqlEngineOnlyAsync() {
    var code = _generate("""
      [SuppressIndexAdvisory("generator fixture")]
      public class Item {
        [StreamId] public Guid Id { get; init; }
        public Shape? Shape { get; init; }
        public List<Shape> Shapes { get; init; } = [];
        public Dictionary<string, Holder> Holders { get; init; } = [];
      }
      """);

    await Assert.That(code).Contains("if (global::Whizbang.Transports.HotChocolate.Querying.WhizbangLensQueryEngine.Of(services) != global::Whizbang.Core.Querying.QueryEngine.WhizbangSql) {");
    await Assert.That(code).Contains("descriptor.BindRuntimeType<global::TestApp.Shape, WhizbangSqlPolymorphicInputs.FilterInputTypeOfShapeFilterInput>();");
    await Assert.That(code).Contains("descriptor.BindRuntimeType<global::TestApp.Shape, WhizbangSqlPolymorphicInputs.ShapeSortInput>();");
    await Assert.That(code).Contains("internal sealed class FilterInputTypeOfShapeFilterInput : global::HotChocolate.Data.Filters.FilterInputType<global::TestApp.Shape> {");
    await Assert.That(code).Contains("internal sealed class ShapeSortInput : global::HotChocolate.Data.Sorting.SortInputType<global::TestApp.Shape> {");
    await Assert.That(code).Contains("descriptor.Field(value => value as global::TestApp.Circle).Name(\"asCircle\");");
    await Assert.That(code).Contains("descriptor.Field(value => value as global::TestApp.Square).Name(\"asSquare\");");
    // Reached through a subtype's own member.
    await Assert.That(code).Contains("descriptor.Field(value => value as global::TestApp.RedTag).Name(\"asRedTag\");");
    // Each base type once, however often it is reached.
    await Assert.That(code.Split("class FilterInputTypeOfShapeFilterInput ").Length - 1).IsEqualTo(1);
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AModelWithoutPolymorphicMembers_RegistersNothingAsync() {
    var code = _generate("""
      [SuppressIndexAdvisory("generator fixture")]
      public class Item {
        [StreamId] public Guid Id { get; init; }
        public string Name { get; init; } = "";
        public int? Count { get; init; }
        public DateTime When { get; init; }
      }
      """);

    await Assert.That(code).Contains("// No lens model has a polymorphic member.");
    await Assert.That(code).DoesNotContain("AddConvention");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresAssemblyFiles]
  public async Task AVectorMember_IsOrderableByDistance_OnTheSqlEngineFieldOnlyAsync() {
    var code = _generate("""
      [SuppressIndexAdvisory("generator fixture")]
      public class Item {
        [StreamId] public Guid Id { get; init; }
        [VectorField(3)] public float[]? Embedding { get; init; }
        [VectorField(3)] public float[]? Summary { get; init; }
        [VectorField(3)] public static float[]? Shared { get; set; }
      }
      """);

    var sqlField = code[..code.IndexOf("} else {", StringComparison.Ordinal)];
    var efField = code[code.IndexOf("} else {", StringComparison.Ordinal)..];
    await Assert.That(sqlField).Contains(".Argument(global::Whizbang.Transports.HotChocolate.Querying.WhizbangVectorDistance.ARGUMENT, argument => argument");
    await Assert.That(sqlField).Contains("d.Name(\"ItemsVectorDistanceInput\"); d.Field(\"embedding\").Type<global::Whizbang.Transports.HotChocolate.Querying.VectorDistanceInputType>(); d.Field(\"summary\")");
    // Outside sorting: declared before it, so it runs once sorting has set the order.
    await Assert.That(sqlField.IndexOf(".Use(global::Whizbang.Transports.HotChocolate.Querying.WhizbangVectorDistance.Middleware)", StringComparison.Ordinal))
      .IsLessThan(sqlField.IndexOf(".UseSorting<", StringComparison.Ordinal));
    await Assert.That(efField).DoesNotContain("WhizbangVectorDistance");
    // A static member is not stored on the row, so the rows cannot be ordered by it.
    await Assert.That(sqlField).DoesNotContain("d.Field(\"shared\")");
  }
}
