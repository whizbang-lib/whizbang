// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Transports.HotChocolate;
using Whizbang.Transports.HotChocolate.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// What the generators emit around a perspective row's soft-delete key (#3319): the GraphQL lens types bind no key in any
/// lens scope (every <see cref="GraphQLLensScopes"/> value, All included), and the framework's JSON context, which honors
/// <c>[JsonIgnore]</c>, writes no key for a row a message carries.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <code-under-test>src/Whizbang.Transports.HotChocolate.Generators/GraphQLLensTypeGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
[Category("SourceGenerators")]
public class PerspectiveRowStorageKeyGenerationTests {
  private const string KEY_MEMBER = "StorageOnlyLifeKey";

  /// <summary>Every lens scope, the presets and All included.</summary>
  public static IEnumerable<GraphQLLensScopes> EveryScope() => Enum.GetValues<GraphQLLensScopes>();

  [Test]
  [RequiresAssemblyFiles]
  [MethodDataSource(nameof(EveryScope))]
  public async Task TheGeneratedLensTypes_BindNoStorageKey_InAnyScopeAsync(GraphQLLensScopes scope) {
    var source = $$"""
      using System;
      using Whizbang.Core.Lenses;
      using Whizbang.Transports.HotChocolate;

      namespace TestApp;

      public record OrderReadModel(Guid Id, string Status);

      [GraphQLLens(QueryName = "orders", EnableFiltering = true, EnableSorting = true,
        Scope = (GraphQLLensScopes){{((int)scope).ToString(CultureInfo.InvariantCulture)}})]
      public interface IOrderLens : ILensQuery<OrderReadModel> { }
      """;

    var result = GeneratorTestHelper.RunGenerator<GraphQLLensTypeGenerator>(source);
    var code = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangLensQueries.g.cs")!;

    await Assert.That(code).Contains("descriptor.BindFieldsExplicitly();")
      .Because("the lens types bind only the row parts their scope names");
    await Assert.That(code).Contains("descriptor.Name(\"OrdersRowFilterInput\");");
    await Assert.That(code).Contains("descriptor.Name(\"OrdersRowSortInput\");");
    await Assert.That(code).Contains("descriptor.Field(row => row.Version);").Because("the system fields are bound when the scope asks");
    await Assert.That(code).DoesNotContain(KEY_MEMBER).Because($"the storage key is bound in no scope, {scope} included");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TheFrameworkJsonContext_WritesNoStorageKey_ForARowAMessageCarriesAsync() {
    const string source = """
      using Whizbang.Core;
      using Whizbang.Core.Lenses;

      namespace MyApp.Events;

      public record NoteModel {
        public string Text { get; init; } = "";
      }

      // The generator resolves a member's type by name, so a constructed PerspectiveRow<T> is not registered; a named row
      // type is, with every member it inherits from the row, which is what this checks.
      public sealed class NoteRow : PerspectiveRow<NoteModel>;

      public record RowCarried : IEvent {
        public NoteRow Row { get; init; } = new();
      }
      """;

    var result = GeneratorTestHelper.RunGenerator<MessageJsonContextGenerator>(source);
    var generated = string.Join("\n", result.GeneratedTrees.Select(t => t.ToString()));

    await Assert.That(generated).Contains("\"DeletedId\"").Because("the row's public members are written, so the row was walked");
    await Assert.That(generated).DoesNotContain(KEY_MEMBER).Because("[JsonIgnore] keeps the storage key out of the generated JsonTypeInfo");
  }
}
