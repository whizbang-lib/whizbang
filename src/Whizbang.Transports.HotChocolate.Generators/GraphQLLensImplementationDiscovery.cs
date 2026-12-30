// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Transports.HotChocolate.Generators;

/// <summary>
/// One concrete class implementing a GraphQL lens interface, and whether its query is the model's lens query passed
/// through (#3166).
/// </summary>
/// <param name="LensInterfaceName">The lens interface, fully qualified.</param>
/// <param name="ImplementationName">The implementing class, fully qualified.</param>
/// <param name="CustomQuery">Whether its <c>Query</c> is anything other than the model's lens query read through.</param>
internal sealed record GraphQLLensImplementationInfo(string LensInterfaceName, string ImplementationName, bool CustomQuery);

/// <summary>
/// Finds the implementations of GraphQL lens interfaces and reads each one's <c>Query</c> (#3166). A lens field on
/// Whizbang's SQL engine reads the model's rows through its query source, not through the lens, so an implementation
/// whose query adds logic of its own would be bypassed; the generator keeps such a lens on its implementation instead.
/// </summary>
/// <remarks>
/// A query is a pass-through only when its getter is exactly <c>x.Query</c>, where <c>x</c> is a field, property or
/// primary constructor parameter of the declaring class typed <c>ILensQuery&lt;TModel&gt;</c>: the lens query Whizbang
/// registers for the model, the rows the SQL engine reads. Anything else (a call, a <c>Where</c>, an auto-property, a
/// member of another type, a query declared in a referenced assembly the generator cannot read) is custom, so a doubt
/// always keeps the consumer's logic running.
/// </remarks>
internal static class GraphQLLensImplementationDiscovery {
  private const string GRAPHQL_LENS_ATTRIBUTE_NAME = "Whizbang.Transports.HotChocolate.GraphQLLensAttribute";
  private const string LENS_QUERY_INTERFACE_NAME = "Whizbang.Core.Lenses.ILensQuery";
  private const string QUERY = "Query";

  /// <summary>Syntactic predicate: a class or record class with a base list.</summary>
  public static bool IsCandidate(SyntaxNode node) =>
    node is ClassDeclarationSyntax { BaseList: not null } or RecordDeclarationSyntax { BaseList: not null, ClassOrStructKeyword.Text: not "struct" };

  /// <summary>Semantic transform: the lens interfaces a concrete class implements, each with how its query reads.</summary>
  public static ImmutableArray<GraphQLLensImplementationInfo> Extract(GeneratorSyntaxContext context, CancellationToken ct) {
    if (context.SemanticModel.GetDeclaredSymbol(context.Node, ct) is not INamedTypeSymbol { IsAbstract: false, TypeKind: TypeKind.Class } type) {
      return [];
    }
    var found = ImmutableArray.CreateBuilder<GraphQLLensImplementationInfo>();
    foreach (var lens in type.AllInterfaces.Where(_isGraphQLLens)) {
      var query = _lensQueryOf(lens)?.GetMembers(QUERY).OfType<IPropertySymbol>().FirstOrDefault();
      var implementation = query is null ? null : type.FindImplementationForInterfaceMember(query) as IPropertySymbol;
      found.Add(new GraphQLLensImplementationInfo(
        TypeNameUtilities.FullyQualified(lens),
        TypeNameUtilities.FullyQualified(type),
        CustomQuery: !_isPassThrough(implementation)));
    }
    return found.ToImmutable();
  }

  private static bool _isGraphQLLens(INamedTypeSymbol type) =>
    type.GetAttributes().Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, GRAPHQL_LENS_ATTRIBUTE_NAME));

  private static INamedTypeSymbol? _lensQueryOf(INamedTypeSymbol lens) =>
    lens.AllInterfaces.FirstOrDefault(_isModelLensQuery);

  private static bool _isModelLensQuery(ITypeSymbol? type) =>
    type is INamedTypeSymbol { TypeArguments.Length: 1 } named
    && TypeNameUtilities.Display(named.OriginalDefinition).StartsWith(LENS_QUERY_INTERFACE_NAME + "<", StringComparison.Ordinal);

  // Whether the query's getter is exactly x.Query, x the model's lens query held by the declaring class.
  private static bool _isPassThrough(IPropertySymbol? query) {
    if (query?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not PropertyDeclarationSyntax declaration) {
      return false;
    }
    var read = _returned(declaration);
    return read is MemberAccessExpressionSyntax { Name.Identifier.Text: QUERY, Expression: IdentifierNameSyntax holder }
      && _holds(query.ContainingType, holder.Identifier.Text);
  }

  // The one expression a getter returns: an expression body, an expression-bodied get, or a get whose body is a return.
  private static ExpressionSyntax? _returned(PropertyDeclarationSyntax declaration) {
    if (declaration.ExpressionBody is { } body) {
      return body.Expression;
    }
    var getter = _getter(declaration);
    if (getter?.ExpressionBody is { } expression) {
      return expression.Expression;
    }
    return getter?.Body?.Statements is [ReturnStatementSyntax { Expression: { } returned }] ? returned : null;
  }

  // The property's get accessor, wherever it is declared among its accessors.
  //
  // Excluded from coverage for one outcome no compilation reaches: the accessor list is null only for a declaration with
  // neither an expression body nor accessors, and the parser reads such a declaration as a field, never a property
  // (GraphQLLensCustomQueryGeneratorTests pins that). _returned asks for the getter only after finding no expression
  // body, so the list it reads is never null; the check stays for a syntax tree built by hand. The lookup's own outcomes
  // (a getter declared first or after another accessor, and no getter at all) are asserted through the generator.
  [ExcludeFromCodeCoverage]
  private static AccessorDeclarationSyntax? _getter(PropertyDeclarationSyntax declaration) =>
    declaration.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.Text == "get");

  // Whether the type holds a lens query of the model under this name: a field, a property or a primary constructor
  // parameter.
  private static bool _holds(INamedTypeSymbol type, string name) =>
    type.GetMembers(name).Any(member => member switch {
      IFieldSymbol field => _isModelLensQuery(field.Type),
      IPropertySymbol property => _isModelLensQuery(property.Type),
      _ => false,
    })
    || type.InstanceConstructors.Any(c => c.Parameters.Any(p => p.Name == name && _isModelLensQuery(p.Type))
      && c.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax));
}
