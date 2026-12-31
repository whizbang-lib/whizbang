// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>Reads a message's <see cref="MessageContractShape"/> from its symbol, following every type it contains.</summary>
/// <remarks>
/// It reads the members the generated JSON context writes, under the names it writes them, through the same rules
/// (<see cref="JsonMemberRules"/>). A computed member is left out: no reader can set it, so changing one breaks nobody.
/// </remarks>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
public static class MessageContractShapeReader {
  private const string JSON_CONVERTER_ATTRIBUTE = "global::System.Text.Json.Serialization.JsonConverterAttribute";
  private const string ENUMERABLE = "global::System.Collections.Generic.IEnumerable<T>";
  private const string DICTIONARY = "global::System.Collections.Generic.IDictionary<TKey, TValue>";
  private const string READ_ONLY_DICTIONARY = "global::System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>";

  // Names without global::, with nullability inside type arguments, which readers do see.
#pragma warning disable RS0030 // the shared formats all carry global::, which a committed file shouldn't
  private static readonly SymbolDisplayFormat _nameFormat = SymbolDisplayFormat.FullyQualifiedFormat
    .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted)
    .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes
      | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
#pragma warning restore RS0030

  private static readonly Dictionary<string, string> _simpleTypes = new(System.StringComparer.Ordinal) {
    ["global::System.Guid"] = "guid",
    ["global::System.DateTimeOffset"] = "datetimeoffset",
    ["global::System.DateOnly"] = "date",
    ["global::System.TimeOnly"] = "time",
    ["global::System.TimeSpan"] = "timespan",
    ["global::System.Uri"] = "uri",
    ["global::System.Text.Json.JsonElement"] = "json",
    // Any message at all: each has a lock of its own, and is stored by its full name.
    [StandardInterfaceNames.I_MESSAGE] = "any message",
    [StandardInterfaceNames.I_EVENT] = "any event",
    [StandardInterfaceNames.I_COMMAND] = "any command",
  };

  private static readonly HashSet<string> _sets = new(System.StringComparer.Ordinal) {
    "HashSet", "SortedSet", "ISet", "IReadOnlySet", "ImmutableHashSet", "ImmutableSortedSet", "IImmutableSet", "FrozenSet",
  };

  /// <summary>The shape of <paramref name="message"/>.</summary>
  /// <param name="message">The message's type.</param>
  /// <param name="kind"><c>event</c>, <c>command</c> or <c>message</c>.</param>
  /// <param name="compilation">The compilation the message is declared in, which initializers are evaluated in.</param>
  public static MessageContractShape Read(INamedTypeSymbol message, string kind, Compilation compilation) =>
    Read(message, kind, compilation, static property => JsonMemberRules.PropertyName(property) ?? property.Name);

  /// <summary>The shape <paramref name="message"/> had in one version.</summary>
  /// <param name="message">The message's type.</param>
  /// <param name="kind"><c>event</c>, <c>command</c> or <c>message</c>.</param>
  /// <param name="compilation">The compilation the message is declared in, which initializers are evaluated in.</param>
  /// <param name="nameOf">The name each of the message's own members had, or null for one that wasn't there.</param>
  internal static MessageContractShape Read(
      INamedTypeSymbol message, string kind, Compilation compilation, System.Func<IPropertySymbol, string?> nameOf) {
    var context = new ReadContext(compilation, new(System.StringComparer.Ordinal), []);
    var fields = _fieldsOf(message, context, nameOf);
    return new MessageContractShape(kind, fields, [.. context.Types.OrderBy(static t => t.Name, System.StringComparer.Ordinal)]);
  }

  /// <summary>One reading: the compilation, the names of the types met so far, and the types described.</summary>
  private sealed record ReadContext(Compilation Compilation, HashSet<string> Named, List<ContractType> Types);

  /// <summary>The members of <paramref name="type"/> a reader depends on: the ones JSON carries and something can set.</summary>
  internal static IEnumerable<IPropertySymbol> MembersOf(INamedTypeSymbol type) =>
    type.GetAllProperties().Where(p => !p.IsIndexer && JsonMemberRules.IgnoreCondition(p) != JsonMemberRules.IGNORE_ALWAYS
      && (p.SetMethod is not null || _parameterOf(type, p) is not null));

  /// <summary>
  /// Whether a document without the member can still be read into the type: null is a value it may have, it has a default of
  /// its own, or its type does.
  /// </summary>
  internal static bool CanBeMissing(INamedTypeSymbol owner, IPropertySymbol property) =>
    !JsonMemberRules.IsRequired(property)
    && (property.Type.IsValueType || JsonMemberRules.AdmitsNull(property.Type)
      || _parameterOf(owner, property) is { HasExplicitDefaultValue: true }
      || property.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is PropertyDeclarationSyntax { Initializer: not null }));

  private static EquatableArray<ContractField> _fieldsOf(INamedTypeSymbol type, ReadContext context) =>
    _fieldsOf(type, context, static property => JsonMemberRules.PropertyName(property) ?? property.Name);

  private static EquatableArray<ContractField> _fieldsOf(INamedTypeSymbol type, ReadContext context, System.Func<IPropertySymbol, string?> nameOf) =>
    [.. MembersOf(type)
      .Select(p => (Member: p, Name: nameOf(p)))
      .Where(static named => named.Name is not null)
      .Select(named => _fieldOf(type, named.Member, named.Name!, context))
      .OrderBy(static f => f.Name, System.StringComparer.Ordinal)];

  private static ContractField _fieldOf(INamedTypeSymbol owner, IPropertySymbol property, string name, ReadContext context) =>
    new(
      Name: name,
      Type: _converterOf(property) is { } converter ? $"converter<{converter}>" : _typeOf(property.Type, context),
      Required: JsonMemberRules.IsRequired(property),
      Nullable: JsonMemberRules.AdmitsNull(property.Type),
      Default: _defaultOf(owner, property, context.Compilation),
      StreamId: ProtectedDataResolver.AttributeOf(owner, property, StandardInterfaceNames.STREAM_ID_ATTRIBUTE) is not null,
      Protected: _protectionOf(owner, property),
      Ignored: JsonMemberRules.IgnoreCondition(property));

  private static string? _protectionOf(INamedTypeSymbol owner, IPropertySymbol property) {
    if (ProtectedDataResolver.AttributeOf(owner, property, ProtectedDataResolver.PROTECTED_ATTRIBUTE) is not { } attribute) {
      return null;
    }
    var dataClass = ProtectedDataResolver.DataClassOf(attribute);
    return ProtectedDataResolver.PurposeOf(attribute) is { } purpose ? $"{dataClass}/{purpose}" : dataClass;
  }

  /// <summary>What a value of <paramref name="type"/> looks like in JSON, leaving out whether the value itself may be null.</summary>
  private static string _typeOf(ITypeSymbol type, ReadContext context) => type switch {
    IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte } => "bytes",
    IArrayTypeSymbol array => $"list<{_itemOf(array.ElementType, context)}>",
    INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable => _typeOf(nullable.TypeArguments[0], context),
    INamedTypeSymbol named => _simpleTypeOf(named) ?? _collectionOf(named, context) ?? _frameworkTypeOf(named) ?? _describe(named, context),
    _ => _nameOf(type),
  };

  private static string? _simpleTypeOf(INamedTypeSymbol type) {
    if (_isStrongId(type)) {
      return "id";
    }
    if (type.SpecialType == SpecialType.System_DateTime) {
      return "datetime";
    }
    if (type.SpecialType != SpecialType.None && !type.IsGenericType) {
      return _nameOf(type);
    }
    return _simpleTypes.TryGetValue(TypeNameUtilities.FullyQualified(type), out var simple) ? simple : null;
  }

  private static string? _collectionOf(INamedTypeSymbol type, ReadContext context) {
    if (_converterOf(type) is not null) {
      return null;
    }
    if ((_implemented(type, DICTIONARY) ?? _implemented(type, READ_ONLY_DICTIONARY)) is { } map) {
      return $"map<{_itemOf(map.TypeArguments[0], context)}, {_itemOf(map.TypeArguments[1], context)}>";
    }
    if (_implemented(type, ENUMERABLE) is not { } items) {
      return null;
    }
    var collection = _sets.Contains(TypeNameUtilities.SimpleName(type)) ? "set" : "list";
    return $"{collection}<{_itemOf(items.TypeArguments[0], context)}>";
  }

  /// <summary>
  /// The name of a type the framework declares, or null for any other. It is named and not opened, because its members
  /// differ between framework versions.
  /// </summary>
  private static string? _frameworkTypeOf(INamedTypeSymbol type) =>
    TypeNameUtilities.NamespaceName(TypeNameUtilities.NamespaceOf(type)).Split('.')[0] == "System" ? _nameOf(type) : null;

  private static string _nameOf(ITypeSymbol type) =>
    TypeNameUtilities.Display(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), _nameFormat);

  /// <summary>An element of a collection, where null shows in the type itself because it has no field to carry the mark.</summary>
  private static string _itemOf(ITypeSymbol type, ReadContext context) =>
    _typeOf(type, context) + (JsonMemberRules.AdmitsNull(type) ? "?" : "");

  /// <summary>The generic interface <paramref name="type"/> is or implements, or null.</summary>
  private static INamedTypeSymbol? _implemented(INamedTypeSymbol type, string definition) =>
    type.AllInterfaces.Prepend(type).FirstOrDefault(i => TypeNameUtilities.IsFullyQualifiedNamed(i.OriginalDefinition, definition));

  private static bool _isStrongId(INamedTypeSymbol type) =>
    type.GetAttributes().Any(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.WHIZBANG_ID_ATTRIBUTE))
    || type.AllInterfaces.Any(static i => TypeNameUtilities.IsFullyQualifiedNamed(i, StandardInterfaceNames.I_WHIZBANG_ID));

  /// <summary>Describes <paramref name="type"/> the first time it is met, and names it every time.</summary>
  private static string _describe(INamedTypeSymbol type, ReadContext context) {
    var name = _nameOf(type);
    // Named before its members are read, so a type that contains itself is read once.
    if (context.Named.Add(name)) {
      context.Types.Add(_described(new ContractType(name, "object", [], [], _converterOf(type)), type, context));
    }
    return "{" + name + "}";
  }

  private static ContractType _described(ContractType named, INamedTypeSymbol type, ReadContext context) {
    if (type.TypeKind == TypeKind.Enum) {
      return named with { Kind = "enum", Members = _membersOf(type) };
    }
    return named.Converter is null
      ? named with { Fields = _fieldsOf(type, context), Variants = _variantsOf(type, context) }
      : named with { Kind = "converter" };
  }

  /// <summary>The types that stand in for <paramref name="type"/>, by the value each is written with, or null when none do.</summary>
  private static EquatableArray<ContractVariant>? _variantsOf(INamedTypeSymbol type, ReadContext context) {
    var derived = PolymorphicBases.DerivedFrom(type, context.Compilation).ToDictionary(TypeNameUtilities.FullyQualified, System.StringComparer.Ordinal);
    return derived.Count == 0
      ? null
      : [.. PolymorphicDiscriminators.Assign(derived.Keys)
        .Select(assigned => new ContractVariant(assigned.Value, _describe(derived[assigned.Key], context)))
        .OrderBy(static variant => variant.Value, System.StringComparer.Ordinal)];
  }

  private static EquatableArray<string> _membersOf(INamedTypeSymbol type) =>
    [.. type.GetMembers().OfType<IFieldSymbol>()
      .Where(static f => f.HasConstantValue)
      .Select(static f => string.Format(CultureInfo.InvariantCulture, "{0}={1}", f.Name, f.ConstantValue))
      .OrderBy(static m => m, System.StringComparer.Ordinal)];

  /// <summary>The converter <c>[JsonConverter]</c> names on a member or a type, or null.</summary>
  private static string? _converterOf(ISymbol symbol) =>
    symbol.GetAttributes()
      .FirstOrDefault(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, JSON_CONVERTER_ATTRIBUTE))
      ?.ConstructorArguments.FirstOrDefault().Value is INamedTypeSymbol { } converter
        ? _converterName(converter)
        : null;

  // The open name: a converter's own type argument repeats the type it is on, whose name isn't part of the shape.
  private static string _converterName(INamedTypeSymbol converter) =>
    TypeNameUtilities.Display(converter.IsGenericType ? converter.ConstructUnboundGenericType() : converter, _nameFormat);

  private static IParameterSymbol? _parameterOf(INamedTypeSymbol owner, IPropertySymbol property) =>
    owner.InstanceConstructors
      .Where(static c => c.DeclaredAccessibility == Accessibility.Public)
      .SelectMany(static c => c.Parameters)
      .FirstOrDefault(p => string.Equals(p.Name, property.Name, System.StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// The value a member holds when a document leaves it out: its initializer, or its constructor parameter's default. Null
  /// when that is the type's own default, however it was written.
  /// </summary>
  /// <remarks>
  /// An initializer in another assembly can't be read from its metadata, so none is recorded there, even when an editor
  /// hands over that assembly's source: the shape must not depend on who is building.
  /// </remarks>
  private static string? _defaultOf(INamedTypeSymbol owner, IPropertySymbol property, Compilation compilation) {
    var initializer = property.DeclaringSyntaxReferences
      .Where(r => compilation.ContainsSyntaxTree(r.SyntaxTree))
      .Select(static r => (r.GetSyntax() as PropertyDeclarationSyntax)?.Initializer?.Value)
      .FirstOrDefault(static v => v is not null);
    if (initializer is not null) {
      return _written(initializer, property.Type, compilation.GetSemanticModel(initializer.SyntaxTree));
    }
    return _parameterOf(owner, property) is { HasExplicitDefaultValue: true } parameter
      ? _literal(parameter.ExplicitDefaultValue, property.Type)
      : null;
  }

  /// <summary>An initializer by its value when it is a constant, and otherwise as written, without spacing or comments.</summary>
  private static string? _written(ExpressionSyntax value, ITypeSymbol type, SemanticModel model) {
    while (value is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } forgiven) {
      value = forgiven.Operand;
    }
    if (value.IsKind(SyntaxKind.DefaultLiteralExpression) || value.IsKind(SyntaxKind.DefaultExpression)) {
      return null;
    }
    if (model.GetConstantValue(value) is { HasValue: true } constant) {
      return _literal(constant.Value, type);
    }
    return model.GetSymbolInfo(value).Symbol is IFieldSymbol { Name: "Empty", ContainingType.SpecialType: SpecialType.System_String }
      ? _literal(string.Empty, type)
      : string.Join(" ", value.DescendantTokens().Select(static token => token.Text));
  }

  /// <summary>A constant as text, or null when it is the default of <paramref name="type"/>.</summary>
  private static string? _literal(object? value, ITypeSymbol type) {
    // Null is the only default of a type that admits it: a nullable number that starts at zero says something.
    var text = value switch {
      null => null,
      string s => SymbolDisplay.FormatLiteral(s, quote: true),
      char c => SymbolDisplay.FormatLiteral(c, quote: true),
      bool b => b ? "true" : "false",
      // One text for 1m and 1.00m.
      decimal d => d.ToString("G29", CultureInfo.InvariantCulture),
      System.IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
      _ => value.ToString(),
    };
    return text is "0" or "false" or "'\\0'" && !JsonMemberRules.AdmitsNull(type) ? null : text;
  }
}
