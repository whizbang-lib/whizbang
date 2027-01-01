// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Utilities;

/// <summary>
/// Resolves a type's subject-scoped data protection declaration (<c>[DataSubjectId]</c>, <c>[Protected]</c>, #2850) at
/// compile time: the single source of truth shared by the JSON context generator (which attaches the converters and
/// registers the type) and <see cref="ProtectedDataAnalyzer"/> (which reports WHIZ144 to WHIZ149), so the two
/// never disagree. An attribute is read from the property or from the primary-constructor parameter of the same name, so a
/// protected member is never missed because the attribute landed on the parameter.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#declaring-protected-data</docs>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedDataGeneratorTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs</tests>
internal static class ProtectedDataResolver {
  public const string PROTECTED_ATTRIBUTE = "global::Whizbang.Core.Attributes.ProtectedAttribute";
  public const string SUBJECT_ID_ATTRIBUTE = "global::Whizbang.Core.Attributes.DataSubjectIdAttribute";
  private const string WHIZBANG_ID_INTERFACE = "global::Whizbang.Core.IWhizbangId";
  private const string JSON_PROPERTY_NAME_ATTRIBUTE = "global::System.Text.Json.Serialization.JsonPropertyNameAttribute";

  /// <summary>The attributes that make a member an identifier or a key, which a protected value may never be (WHIZ145).</summary>
  public static readonly string[] IdentifierAttributes = [
    "global::Whizbang.Core.StreamIdAttribute",
    "global::Whizbang.Core.Attributes.SupersedingKeyAttribute",
  ];

  /// <summary>One attributed member: the property, and the attribute as written on it or on its constructor parameter.</summary>
  public readonly record struct Attributed(IPropertySymbol Property, AttributeData Attribute);

  /// <summary>
  /// The properties of <paramref name="type"/> and its base types carrying <paramref name="attributeName"/>, nearest first,
  /// one per name. With <paramref name="declaredOnly"/>, only the type's own.
  /// </summary>
  public static List<Attributed> Members(INamedTypeSymbol type, string attributeName, bool declaredOnly = false) {
    var found = new List<Attributed>();
    for (var level = type; level is not null; level = declaredOnly ? null : level.BaseType) {
      var properties = level.GetMembers().OfType<IPropertySymbol>().ToList();
      foreach (var property in properties) {
        if (found.Exists(known => known.Property.Name == property.Name)) {
          continue;
        }
        if (AttributeOf(level, property, attributeName) is { } attribute) {
          found.Add(new Attributed(property, attribute));
        }
      }
    }
    return found;
  }

  /// <summary>
  /// The attribute named <paramref name="attributeName"/> on <paramref name="property"/>, or on a constructor parameter of
  /// <paramref name="owner"/> with the property's name (a record's positional parameter), or <see langword="null"/>.
  /// </summary>
  public static AttributeData? AttributeOf(INamedTypeSymbol owner, IPropertySymbol property, string attributeName) =>
    property.GetAttributes().FirstOrDefault(a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, attributeName))
    ?? owner.InstanceConstructors
      .SelectMany(static c => c.Parameters)
      .Where(p => string.Equals(p.Name, property.Name, System.StringComparison.OrdinalIgnoreCase))
      .SelectMany(static p => p.GetAttributes())
      .FirstOrDefault(a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, attributeName));

  /// <summary>Whether <paramref name="type"/> is a type a subject id member may have: a Guid, a nullable Guid or a Whizbang id.</summary>
  public static bool IsSubjectIdType(ITypeSymbol type) {
    var underlying = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
      ? nullable.TypeArguments[0]
      : type;
    return TypeNameUtilities.IsFullyQualifiedNamed(underlying, "global::System.Guid")
      || underlying.AllInterfaces.Any(static i => TypeNameUtilities.IsFullyQualifiedNamed(i, WHIZBANG_ID_INTERFACE));
  }

  /// <summary>The data class a <c>[Protected]</c> attribute names.</summary>
  public static string DataClassOf(AttributeData attribute) =>
    attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? string.Empty : string.Empty;

  /// <summary>The purpose a <c>[Protected]</c> attribute names, or <see langword="null"/> for the class's default key.</summary>
  public static string? PurposeOf(AttributeData attribute) =>
    attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1].Value is string { Length: > 0 } purpose
      ? purpose
      : null;

  /// <summary>
  /// The projection storage a <c>[Protected]</c> attribute names with <c>Storage</c>, as the enum's value: 0
  /// (<c>ServiceDefault</c>) when it names none.
  /// </summary>
  public static int StorageOf(AttributeData attribute) =>
    attribute.NamedArguments.FirstOrDefault(static a => a.Key == "Storage").Value.Value is int storage ? storage : 0;

  /// <summary>Whether a <c>[Protected]</c> attribute asks for a hashed lookup (<c>Indexed = true</c>).</summary>
  public static bool IndexedOf(AttributeData attribute) =>
    attribute.NamedArguments.FirstOrDefault(static a => a.Key == "Indexed").Value.Value is true;

  /// <summary>The subject a <c>[Protected]</c> attribute names with <c>Subject</c>, or <see langword="null"/>.</summary>
  public static string? SubjectOf(AttributeData attribute) =>
    attribute.NamedArguments.FirstOrDefault(static a => a.Key == "Subject").Value.Value as string;

  /// <summary>
  /// The index, among <paramref name="subjects"/>, of the subject a protected member's values belong to: the one its
  /// <c>Subject</c> names, or the only one when it names none; -1 when that is ambiguous or names no subject (WHIZ146).
  /// </summary>
  public static int SubjectIndexOf(AttributeData attribute, List<Attributed> subjects) {
    if (SubjectOf(attribute) is { } named) {
      return subjects.FindIndex(s => s.Property.Name == named);
    }
    return subjects.Count == 1 ? 0 : -1;
  }

  /// <summary>
  /// What the generator emits for a message type: its subject id members and its protected members, or
  /// <see langword="null"/> when it has no protected member. An invalid declaration (the analyzer's errors) still resolves,
  /// with -1 for a member whose subject is unknown, so a suppressed error makes the write fail rather than go out in
  /// plaintext.
  /// </summary>
  public static ProtectedTypeInfo? Resolve(INamedTypeSymbol type, bool isDocument = false) {
    var protectedMembers = Members(type, PROTECTED_ATTRIBUTE);
    if (protectedMembers.Count == 0) {
      return null;
    }
    var subjects = Members(type, SUBJECT_ID_ATTRIBUTE).Where(s => IsSubjectIdType(s.Property.Type)).ToList();
    return new ProtectedTypeInfo(
      subjects.Select(static s => new ProtectedSubjectInfo(s.Property.Name, JsonNameOf(s.Property))).ToArray(),
      protectedMembers.Select(m => new ProtectedMemberInfo(
        m.Property.Name, DataClassOf(m.Attribute), PurposeOf(m.Attribute), SubjectIndexOf(m.Attribute, subjects),
        StorageOf(m.Attribute), IndexedOf(m.Attribute))).ToArray(),
      isDocument);
  }

  /// <summary>The name the framework's generated JSON contexts write a property under: its <c>[JsonPropertyName]</c> or its own.</summary>
  public static string JsonNameOf(IPropertySymbol property) =>
    property.GetAttributes()
      .FirstOrDefault(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, JSON_PROPERTY_NAME_ATTRIBUTE))
      ?.ConstructorArguments[0].Value as string ?? property.Name;
}

/// <summary>A message type's or perspective model's protection, as the generator emits it.</summary>
/// <param name="Subjects">The subject id members, in declaration order (nearest type first).</param>
/// <param name="Members">The protected members.</param>
/// <param name="IsDocument">Whether the type is a perspective model, stored as a document (#2918), rather than a message.</param>
internal sealed record ProtectedTypeInfo(
  EquatableArray<ProtectedSubjectInfo> Subjects, EquatableArray<ProtectedMemberInfo> Members, bool IsDocument);

/// <summary>One subject id member: its CLR name and the JSON name it is written under.</summary>
internal sealed record ProtectedSubjectInfo(string Name, string JsonName);

/// <summary>
/// One protected member: its CLR name, class, purpose, the index of its subject (-1 when unknown) and its declared
/// projection storage (the enum's value, 0 for the service default), and whether it asks for a hashed lookup.
/// </summary>
internal sealed record ProtectedMemberInfo(string Name, string DataClass, string? Purpose, int SubjectIndex, int Storage, bool Indexed);
