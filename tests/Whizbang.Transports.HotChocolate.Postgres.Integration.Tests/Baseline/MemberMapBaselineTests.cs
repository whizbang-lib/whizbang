// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate.Data.Filters;
using HotChocolate.Types;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// The generated member map against the schema HotChocolate builds from the same models (#3166): every filter field a
/// lens offers on a model's members resolves to a registered member of the same shape. The map is what the SQL provider
/// translates from, so a field the schema offers and the map lacks would be a filter the provider cannot translate.
/// </summary>
/// <remarks>
/// Derived by walking the built schema, not by listing fields by hand, so a member kind added to a model is checked
/// without anyone remembering to add it here.
/// </remarks>
/// <code-under-test>src/Whizbang.Generators/PerspectiveQueryMemberGenerator.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<SqlEngineBaselineHost>(Shared = SharedType.PerTestSession)]
public sealed class MemberMapBaselineTests(SqlEngineBaselineHost host) {
  /// <summary>The model of every baseline lens.</summary>
  public static IEnumerable<Func<Type>> Models() => new[] {
    typeof(ScalarItem), typeof(ShapeItem), typeof(DictionaryItem), typeof(PolymorphicItem), typeof(VectorItem),
    typeof(PhysicalExtractedItem), typeof(PhysicalSplitItem), typeof(ProtectedItem), typeof(OrderReadModel),
    typeof(ProductReadModel), typeof(ProductDto), typeof(InventoryLevelDto),
  }.Select(t => (Func<Type>)(() => t));

  [Test]
  [MethodDataSource(nameof(Models))]
  public async Task EveryFilterFieldOnAModel_ResolvesToARegisteredMemberOfTheSameShapeAsync(Type model) {
    // HotChocolate names a model's filter input after the model.
    var filterType = (IFilterInputType)host.Executor.Schema.Types[model.Name + "FilterInput"];
    var mismatches = new List<string>();

    var checkedFields = _walk(model, filterType, [], mismatches);

    await Assert.That(PerspectiveQueryMemberRegistry.MembersOf(model)).IsNotNull();
    await Assert.That(checkedFields).IsGreaterThan(0);
    await Assert.That(mismatches).IsEmpty().Because(string.Join("; ", mismatches));
  }

  // Returns how many member fields it checked.
  private static int _walk(Type model, IFilterInputType type, List<string> path, List<string> mismatches) {
    var checkedFields = 0;
    foreach (var field in type.Fields.OfType<IFilterField>()) {
      if (field is IFilterOperationField || field.Member is null) {
        continue;
      }
      path.Add(field.Member.Name);
      checkedFields++;
      var member = PerspectiveQueryMemberRegistry.Resolve(model, path);
      var named = field.Type.NamedType();
      var shape = _shapeOf(named);
      if (member is null) {
        mismatches.Add($"{string.Join('.', path)}: offered by the schema, not in the member map");
      } else if (!_sameShape(shape, member.Shape)) {
        mismatches.Add($"{string.Join('.', path)}: the schema offers a {shape}, the map holds {member.Shape}");
      } else if (shape == "object") {
        checkedFields += _walk(model, (IFilterInputType)named, path, mismatches);
      } else if (shape == "list" && member.Shape == PerspectiveQueryMemberShape.List
          && ((IFilterInputType)named).Fields["some"].Type.NamedType() is IFilterInputType { Fields: var some } element
          && some.OfType<IFilterField>().Any(f => f is not IFilterOperationField && f.Member is not null)) {
        // A list of objects continues into its element's members; a dictionary's key/value pairs are the schema's own.
        checkedFields += _walk(model, element, path, mismatches);
      }
      path.RemoveAt(path.Count - 1);
    }
    return checkedFields;
  }

  // What the schema offers at a field: a list, an object with member fields of its own, or a value with operations.
  private static string _shapeOf(ITypeDefinition named) {
    if (named is IListFilterInputType) {
      return "list";
    }
    return named is IFilterInputType { Fields: var fields } && fields.OfType<IFilterField>().Any(f => f is not IFilterOperationField && f.Member is not null)
      ? "object"
      : "scalar";
  }

  private static bool _sameShape(string schemaShape, PerspectiveQueryMemberShape mapShape) => schemaShape switch {
    "list" => mapShape is PerspectiveQueryMemberShape.List or PerspectiveQueryMemberShape.Dictionary,
    "object" => mapShape == PerspectiveQueryMemberShape.Composite,
    _ => mapShape == PerspectiveQueryMemberShape.Scalar,
  };
}
