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

/// <summary>
/// Reads the default of a member as text that says what it is, not how it was written, so tidying the code is no change to
/// the message.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
internal static class MemberDefaults {
  private static readonly HashSet<string> _zeros = new(System.StringComparer.Ordinal) { "System.Guid.Empty", "System.TimeSpan.Zero" };

  /// <summary>
  /// The value a member holds when a document leaves it out: its initializer, or its constructor parameter's default. Null
  /// when that is the type's own default, however it was written.
  /// </summary>
  /// <remarks>
  /// An initializer in another assembly can't be read from its metadata, so none is recorded there, even when an editor
  /// hands over that assembly's source: the shape must not depend on who is building.
  /// </remarks>
  public static string? Of(IPropertySymbol property, IParameterSymbol? parameter, Compilation compilation) {
    var initializer = property.DeclaringSyntaxReferences
      .Where(r => compilation.ContainsSyntaxTree(r.SyntaxTree))
      .Select(static r => (r.GetSyntax() as PropertyDeclarationSyntax)?.Initializer?.Value)
      .FirstOrDefault(static v => v is not null);
    if (initializer is not null) {
      return _written(initializer, property.Type, compilation.GetSemanticModel(initializer.SyntaxTree));
    }
    return parameter is { HasExplicitDefaultValue: true }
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
    if (_isEmptyCollection(value, model)) {
      return "[]";
    }
    return model.GetSymbolInfo(value).Symbol switch {
      IFieldSymbol { Name: "Empty", ContainingType.SpecialType: SpecialType.System_String } => _literal(string.Empty, type),
      // The default of its type, by its name.
      IFieldSymbol { IsStatic: true } field when !JsonMemberRules.AdmitsNull(type) && _zeros.Contains(TypeNameUtilities.Display(field)) => null,
      _ => string.Join(" ", value.DescendantTokens().Select(static token => token.Text)),
    };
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
      // Every other constant is a number: written the same in every culture.
      _ => System.Convert.ToString(value, CultureInfo.InvariantCulture),
    };
    return text is "0" or "false" or "'\\0'" && !JsonMemberRules.AdmitsNull(type) ? null : text;
  }

  /// <summary>Whether <paramref name="value"/> makes a collection with nothing in it, in any of the ways C# has to write one.</summary>
  private static bool _isEmptyCollection(ExpressionSyntax value, SemanticModel model) => value switch {
    CollectionExpressionSyntax collection => !collection.Elements.Any(),
    BaseObjectCreationExpressionSyntax { ArgumentList: null or { Arguments.Count: 0 }, Initializer: null or { Expressions.Count: 0 } } =>
      _isCollection(model.GetTypeInfo(value).Type),
    ArrayCreationExpressionSyntax { Initializer: { } items } => !items.Expressions.Any(),
    ArrayCreationExpressionSyntax array => array.Type.RankSpecifiers[0].Sizes.All(size => model.GetConstantValue(size) is { HasValue: true, Value: 0 }),
    // Array.Empty<T>(), Enumerable.Empty<T>() and ImmutableArray<T>.Empty.
    InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } or MemberAccessExpressionSyntax =>
      model.GetSymbolInfo(value).Symbol is { Name: "Empty", IsStatic: true } && _isCollection(model.GetTypeInfo(value).Type),
    _ => false,
  };

  private static bool _isCollection(ITypeSymbol? type) =>
    type is IArrayTypeSymbol
    || (type is INamedTypeSymbol { SpecialType: not SpecialType.System_String } named
      && named.AllInterfaces.Prepend(named).Any(static i => i.SpecialType == SpecialType.System_Collections_IEnumerable
        || i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T));
}
