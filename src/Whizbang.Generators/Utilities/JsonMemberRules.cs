// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Utilities;

/// <summary>
/// How a member appears in a message's JSON. The generated JSON context and the message contract shape both read these
/// rules, so what a contract lock records can't drift from what is written.
/// </summary>
/// <tests>tests/Whizbang.Core.Tests/Serialization/GeneratedContextJsonPropertyNameTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
internal static class JsonMemberRules {
  private const string JSON_IGNORE_ATTRIBUTE = "System.Text.Json.Serialization.JsonIgnoreAttribute";
  private const string JSON_PROPERTY_NAME_ATTRIBUTE = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
  private const string JSON_REQUIRED_ATTRIBUTE = "System.Text.Json.Serialization.JsonRequiredAttribute";

  /// <summary>The condition of a member JSON never sees.</summary>
  public const string IGNORE_ALWAYS = "Always";

  /// <summary>
  /// Whether generated code can call an init accessor <paramref name="owner"/> declares through
  /// <c>[UnsafeAccessor]</c>: the accessor is looked up on the exact type the declaration names, which a generic type
  /// or a type nested in one cannot be named as without its type parameters, and a struct would need a by-ref target.
  /// </summary>
  public static bool InitAccessorIsReachable(INamedTypeSymbol owner) {
    for (var type = owner; type is not null; type = type.ContainingType) {
      if (type.IsGenericType || type.TypeKind != TypeKind.Class) {
        return false;
      }
    }
    return true;
  }

  /// <summary>
  /// Whether generated code can set <paramref name="property"/> on an object that exists already, which reading it under a
  /// former name takes (#3375): the constructor parameter or initializer it is set through is bound to its own name.
  /// </summary>
  public static bool CanBeSetAfterConstruction(IPropertySymbol property) =>
    property.SetMethod is { } setter && property.ContainingType.TypeKind == TypeKind.Class
    && (!setter.IsInitOnly || InitAccessorIsReachable(property.ContainingType));

  /// <summary>
  /// The condition of the property's <c>[JsonIgnore]</c> as a <c>JsonIgnoreCondition</c> member name:
  /// <c>Always</c> for the attribute without a condition, <see langword="null"/> when the property has
  /// no <c>[JsonIgnore]</c>. An <c>Always</c> property is excluded from the generated JsonTypeInfo; a
  /// conditional one stays in it and is skipped only when writing, as System.Text.Json does.
  /// </summary>
  public static string? IgnoreCondition(IPropertySymbol property) {
    var attribute = property.GetAttributes().FirstOrDefault(static a => $"{a.AttributeClass}" == JSON_IGNORE_ATTRIBUTE);
    if (attribute is null) {
      return null;
    }
    var condition = attribute.NamedArguments.FirstOrDefault(static n => n.Key == "Condition").Value;
    // The enum's underlying value, named through the enum's own members rather than a copy of them.
    return condition.Type?.GetMembers().OfType<IFieldSymbol>()
        .FirstOrDefault(f => Equals(f.ConstantValue, condition.Value))?.Name
      ?? IGNORE_ALWAYS;
  }

  /// <summary>
  /// The name from the property's own <c>[JsonPropertyName]</c>, or <see langword="null"/> when it has
  /// none. Read from the property symbol itself, as System.Text.Json reads it: an override without
  /// the attribute does not inherit its base property's name.
  /// </summary>
  /// <remarks>
  /// The attribute class is compared through its display string, which renders an unbound (null)
  /// class as empty rather than needing a null check of its own.
  /// </remarks>
  public static string? PropertyName(IPropertySymbol property) =>
      property.GetAttributes()
          .FirstOrDefault(static a => $"{a.AttributeClass}" == JSON_PROPERTY_NAME_ATTRIBUTE)
          ?.ConstructorArguments.FirstOrDefault().Value as string;

  /// <summary>
  /// Whether a document missing the property is refused rather than read as the property's default: a
  /// <see langword="required"/> member or one carrying <c>[JsonRequired]</c>, as System.Text.Json's own generator
  /// marks them, unless the property's type admits null (#1874).
  /// </summary>
  /// <remarks>
  /// The framework's options omit a null when writing (<c>JsonIgnoreCondition.WhenWritingNull</c>), so a member
  /// that may hold null may legitimately be absent from a document the framework wrote; refusing its absence would
  /// refuse a value read back from its own write. A value type that is not <see cref="Nullable{T}"/> and a reference
  /// annotated as non-nullable are always written.
  /// </remarks>
  public static bool IsRequired(IPropertySymbol property) =>
    (property.IsRequired || property.GetAttributes().Any(static a => $"{a.AttributeClass}" == JSON_REQUIRED_ATTRIBUTE))
    && !AdmitsNull(property.Type);

  /// <summary>Whether a value of the type may be null: a nullable value type, or a reference not marked otherwise.</summary>
  public static bool AdmitsNull(ITypeSymbol type) =>
    type.IsValueType
      ? type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
      : type.NullableAnnotation != NullableAnnotation.NotAnnotated;
}
