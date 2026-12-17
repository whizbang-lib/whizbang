// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Transports.HotChocolate.Generators;

/// <summary>
/// The polymorphic members of a lens's model and the subtype fields Whizbang's SQL engine offers on them (#3166). An
/// abstract member stored with its type discriminator (<c>[JsonDerivedType]</c> on its type) gains, in its filter and
/// sort inputs, one field per subtype, <c>as{Subtype}</c>, holding that subtype's own members: "the member is this
/// subtype, and its members match". The engine reads them through the stored discriminator. The fields are declared
/// with a typed expression (<c>x =&gt; x as TSubtype</c>), so HotChocolate binds nothing by reflection, and only when the
/// schema's engine is Whizbang's SQL engine: on Entity Framework Core the inputs stay what HotChocolate offers.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/GraphQLLensPolymorphicGeneratorTests.cs</tests>
internal static class GraphQLLensPolymorphicDiscovery {
  private const string JSON_DERIVED_TYPE = "System.Text.Json.Serialization.JsonDerivedTypeAttribute";
  private const int MAX_DEPTH = 8;

  /// <summary>
  /// The polymorphic types reachable from a model's members, one line each: the base type, then its subtypes, fully
  /// qualified and separated by '|'. A string, so the lens description stays equatable for incremental generation.
  /// </summary>
  public static string Describe(ITypeSymbol model) {
    var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
    _walk(model, found, new HashSet<string>(StringComparer.Ordinal), 0);
    return string.Join("\n", found.Values);
  }

  private static void _walk(ITypeSymbol type, SortedDictionary<string, string> found, HashSet<string> seen, int depth) {
    if (depth > MAX_DEPTH || type is not INamedTypeSymbol named || !seen.Add(TypeNameUtilities.FullyQualified(named))) {
      return;
    }
    var subtypes = named.GetAttributes()
      .Where(a => TypeNameUtilities.IsNamed(a.AttributeClass, JSON_DERIVED_TYPE))
      .Select(a => a.ConstructorArguments.FirstOrDefault().Value as INamedTypeSymbol)
      .Where(t => t is not null)
      .Select(t => t!)
      .ToList();
    if (subtypes.Count > 0) {
      found[TypeNameUtilities.FullyQualified(named)] = string.Join("|",
        new[] { TypeNameUtilities.FullyQualified(named) }.Concat(subtypes.Select(TypeNameUtilities.FullyQualified)));
      foreach (var subtype in subtypes) {
        _walk(subtype, found, seen, depth + 1);
      }
    }
    foreach (var property in named.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public)) {
      foreach (var reached in _reached(property.Type)) {
        _walk(reached, found, seen, depth + 1);
      }
    }
  }

  // The type a member holds: itself, the type a Nullable wraps, or the element of a collection (an array, or the last
  // type argument of a generic collection, so a dictionary yields its value).
  private static IEnumerable<ITypeSymbol> _reached(ITypeSymbol type) {
    if (type is IArrayTypeSymbol array) {
      return [array.ElementType];
    }
    if (type is not INamedTypeSymbol named || named.SpecialType != SpecialType.None
        || (!named.IsGenericType && TypeNameUtilities.Display(TypeNameUtilities.NamespaceOf(named)).StartsWith("System", StringComparison.Ordinal))) {
      return [];
    }
    return named.IsGenericType ? [named.TypeArguments[^1]] : [named];
  }

  /// <summary>
  /// The registrations of the subtype fields for every lens's polymorphic types, each base type once: a filter and a sort
  /// convention extension that bind the base type to its generated input types when the schema's engine is Whizbang's
  /// SQL engine.
  /// </summary>
  /// <param name="descriptions">Each lens's <see cref="Describe"/>.</param>
  /// <param name="engineTypeName">The engine helper's fully qualified name.</param>
  /// <returns>The code, or a comment when no lens has a polymorphic member.</returns>
  public static string Registrations(IEnumerable<string> descriptions, string engineTypeName) {
    var bases = _bases(descriptions);
    if (bases.Count == 0) {
      return "    // No lens model has a polymorphic member.";
    }
    var sb = new StringBuilder();
    sb.AppendLine("    // The subtype members of polymorphic members, offered on Whizbang's SQL engine only (#3166).");
    foreach (var (kind, convention, extension) in new[] {
        ("Filter", "global::HotChocolate.Data.Filters.IFilterConvention", "global::HotChocolate.Data.Filters.FilterConventionExtension"),
        ("Sort", "global::HotChocolate.Data.Sorting.ISortConvention", "global::HotChocolate.Data.Sorting.SortConventionExtension") }) {
      sb.AppendLine($"    builder.AddConvention<{convention}>(services => new {extension}(descriptor => {{");
      sb.AppendLine($"      if ({engineTypeName}.Of(services) != global::Whizbang.Core.Querying.QueryEngine.WhizbangSql) {{");
      sb.AppendLine("        return;");
      sb.AppendLine("      }");
      foreach (var types in bases) {
        sb.AppendLine($"      descriptor.BindRuntimeType<{types[0]}, WhizbangSqlPolymorphicInputs.{_className(kind, types[0])}>();");
      }
      sb.AppendLine("    }));");
    }
    return sb.ToString().TrimEnd();
  }

  /// <summary>
  /// The generated input types of every polymorphic base type: a filter and a sort input of the base type, each with the
  /// base type's own fields and one <c>as{Subtype}</c> field per subtype.
  /// </summary>
  /// <param name="descriptions">Each lens's <see cref="Describe"/>.</param>
  /// <returns>The type declarations, or an empty string.</returns>
  public static string Types(IEnumerable<string> descriptions) {
    var bases = _bases(descriptions);
    if (bases.Count == 0) {
      return "";
    }
    // Nested in one container, named so every GraphQL name derived from them is the one HotChocolate gives today.
    var sb = new StringBuilder();
    sb.AppendLine("/// <summary>The filter and sort inputs of polymorphic members on Whizbang's SQL engine (#3166).</summary>");
    sb.AppendLine("internal static class WhizbangSqlPolymorphicInputs {");
    foreach (var types in bases) {
      foreach (var (kind, baseType, descriptor) in new[] {
          ("Filter", "global::HotChocolate.Data.Filters.FilterInputType", "global::HotChocolate.Data.Filters.IFilterInputTypeDescriptor"),
          ("Sort", "global::HotChocolate.Data.Sorting.SortInputType", "global::HotChocolate.Data.Sorting.ISortInputTypeDescriptor") }) {
        sb.AppendLine($"  /// <summary>The {kind.ToLowerInvariant()} input of <see cref=\"{types[0]}\"/>: its members, and each subtype's.</summary>");
        sb.AppendLine($"  internal sealed class {_className(kind, types[0])} : {baseType}<{types[0]}> {{");
        sb.AppendLine($"    protected override void Configure({descriptor}<{types[0]}> descriptor) {{");
        foreach (var subtype in types.Skip(1)) {
          sb.AppendLine($"      descriptor.Field(value => value as {subtype}).Name(\"{_fieldName(subtype)}\");");
        }
        sb.AppendLine("    }");
        sb.AppendLine("  }");
      }
    }
    sb.AppendLine("}");
    return sb.ToString();
  }

  private static List<string[]> _bases(IEnumerable<string> descriptions) =>
    [.. descriptions
      .SelectMany(d => d.Split(['\n'], StringSplitOptions.RemoveEmptyEntries))
      .Distinct(StringComparer.Ordinal)
      .OrderBy(line => line, StringComparer.Ordinal)
      .Select(line => line.Split('|'))];

  // The class's name decides the name HotChocolate gives a list of it: List + the class's name for a filter input
  // subclass. FilterInputTypeOfBaselineShapeFilterInput keeps a list's name what HotChocolate gives a list of its own
  // FilterInputType<BaselineShape> (ListFilterInputTypeOfBaselineShapeFilterInput); the input itself is named from its
  // runtime type either way. A sort input has no list form, so its class is named as the input.
  private static string _className(string kind, string type) {
    var simple = type.Substring(type.LastIndexOf('.') + 1);
    return kind == "Filter" ? "FilterInputTypeOf" + simple + "FilterInput" : simple + "SortInput";
  }

  // asBaselineCircle for global::Ns.BaselineCircle.
  private static string _fieldName(string subtype) {
    var simple = subtype.Substring(subtype.LastIndexOf('.') + 1);
    return "as" + simple;
  }
}
