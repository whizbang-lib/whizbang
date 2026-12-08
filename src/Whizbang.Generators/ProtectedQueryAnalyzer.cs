// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Refuses, at build time, a lens query the database cannot answer over a protected perspective model member (#2918). A
/// member stored as ciphertext is sealed in the row, so the database cannot filter, sort, group or join on it; filtering on
/// it would find nothing and sorting would order ciphertext. An indexed member answers equality (<c>==</c>, <c>!=</c>) and
/// <c>Contains</c> over a list of values through its keyed hash, and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// The service default for a member that names no storage is runtime configuration whose shipped value is ciphertext, so
/// this analyzer treats such a member as ciphertext: a query over it needs <c>Storage = ProtectedStorage.Plaintext</c> (or
/// <c>Indexed = true</c> for equality). The runtime guard in the lens query pipeline applies the resolved storage and
/// refuses what this analyzer cannot see.
/// </para>
/// <para>
/// Projecting a member (<c>Select</c>) is allowed: it reads the value, which the lens opens. Filtering, sorting or grouping
/// the projected value afterwards is refused like the member itself.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz152</docs>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedQueryAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class ProtectedQueryAnalyzer : DiagnosticAnalyzer {
  private const string CATEGORY = "Whizbang.DataProtection";
  private const string QUERYABLE = "global::System.Linq.Queryable";
  private const string PERSPECTIVE_ROW = "global::Whizbang.Core.Lenses.PerspectiveRow<TModel>";

  /// <summary>
  /// WHIZ152: Error. A lens query filters, sorts, groups or joins on a protected perspective model member stored as
  /// ciphertext, or asks an indexed one anything but equality.
  /// </summary>
  /// <docs>operations/diagnostics/whiz152</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ProtectedQueryAnalyzerTests.cs:EveryOperatorTheDatabaseCannotAnswer_ReportsWHIZ152Async</tests>
  public static readonly DiagnosticDescriptor UnanswerableQuery = new(
    id: "WHIZ152",
    title: "Query over a protected member the database cannot answer",
    messageFormat: "'{0}.{1}' is a protected member stored sealed, so the database cannot answer '{2}' over it: {3}",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "A sealed value cannot be filtered, sorted, grouped or joined on by the database; the query would find "
      + "nothing or order ciphertext. Store the member with Storage = ProtectedStorage.Plaintext to query it, or mark it "
      + "Indexed = true for equality lookups.");

  /// <inheritdoc />
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnanswerableQuery];

  private static readonly HashSet<string> _predicateOperators = new(System.StringComparer.Ordinal) {
    "Where", "Any", "All", "Count", "LongCount", "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last",
    "LastOrDefault", "SkipWhile", "TakeWhile",
  };

  private static readonly HashSet<string> _elementOperators = new(System.StringComparer.Ordinal) {
    "Distinct", "Contains", "Min", "Max", "Order", "OrderDescending",
  };

  /// <inheritdoc />
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterSyntaxNodeAction(_analyzeMemberAccess, SyntaxKind.SimpleMemberAccessExpression);
    context.RegisterSyntaxNodeAction(_analyzeInvocation, SyntaxKind.InvocationExpression);
  }

  // row.Data.Member inside a query operator's lambda.
  private static void _analyzeMemberAccess(SyntaxNodeAnalysisContext context) {
    var node = (MemberAccessExpressionSyntax)context.Node;
    if (_sealedMember(context.SemanticModel, node, context.CancellationToken) is not { } sealedMember) {
      return;
    }
    if (node.FirstAncestorOrSelf<LambdaExpressionSyntax>() is not { } lambda
        || _queryOperator(context.SemanticModel, lambda, context.CancellationToken) is not { } op
        || op is "Select" or "SelectMany") {
      return;
    }
    if (_predicateOperators.Contains(op)) {
      if (sealedMember.Indexed && _isEqualityOperand(node)) {
        return;
      }
      context.ReportDiagnostic(Diagnostic.Create(UnanswerableQuery, node.GetLocation(), sealedMember.Model, sealedMember.Name, op,
        sealedMember.Indexed ? "an indexed member answers equality and Contains only" : "filtering finds nothing"));
      return;
    }
    context.ReportDiagnostic(Diagnostic.Create(UnanswerableQuery, node.GetLocation(), sealedMember.Model, sealedMember.Name, op,
      "the database would order, group or join ciphertext"));
  }

  // source.Select(r => r.Data.Member).Op(...): the projected sealed value compared by a later operator.
  private static void _analyzeInvocation(SyntaxNodeAnalysisContext context) {
    var node = (InvocationExpressionSyntax)context.Node;
    if (node.Expression is not MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax source }
        || context.SemanticModel.GetSymbolInfo(node, context.CancellationToken).Symbol is not IMethodSymbol method
        || !_isQueryable(method)
        || method.Name is "Select" or "SelectMany"
        || !(_elementOperators.Contains(method.Name) || node.ArgumentList.Arguments.Any(static a => a.Expression is LambdaExpressionSyntax))) {
      return;
    }
    // The source is a Queryable Select: its result is the IQueryable the operator takes.
    if (context.SemanticModel.GetSymbolInfo(source, context.CancellationToken).Symbol is not IMethodSymbol { Name: "Select" }
        || source.ArgumentList.Arguments.LastOrDefault()?.Expression is not LambdaExpressionSyntax projection
        || _unwrap(projection.Body as ExpressionSyntax) is not MemberAccessExpressionSyntax projected
        || _sealedMember(context.SemanticModel, projected, context.CancellationToken) is not { } sealedMember) {
      return;
    }
    context.ReportDiagnostic(Diagnostic.Create(UnanswerableQuery, node.GetLocation(), sealedMember.Model, sealedMember.Name,
      method.Name, "the projected value is still sealed in the database"));
  }

  private sealed record SealedMember(string Model, string Name, bool Indexed);

  // The protected member a row.Data.Member access reads, unless it is stored plaintext.
  private static SealedMember? _sealedMember(SemanticModel model, MemberAccessExpressionSyntax node, System.Threading.CancellationToken cancellationToken) {
    if (node.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: "Data" } data
        || model.GetSymbolInfo(data, cancellationToken).Symbol is not IPropertySymbol { ContainingType: { } row }
        || !TypeNameUtilities.IsFullyQualifiedNamed(row.OriginalDefinition, PERSPECTIVE_ROW)
        || row.TypeArguments.FirstOrDefault() is not INamedTypeSymbol document
        || model.GetSymbolInfo(node, cancellationToken).Symbol is not IPropertySymbol member
        || ProtectedDataResolver.AttributeOf(document, member, ProtectedDataResolver.PROTECTED_ATTRIBUTE) is not { } attribute
        || ProtectedDataResolver.StorageOf(attribute) == PLAINTEXT) {
      return null;
    }
    return new SealedMember(TypeNameUtilities.SimpleName(document), member.Name, ProtectedDataResolver.IndexedOf(attribute));
  }

  private const int PLAINTEXT = 1;

  // The query operator a lambda is an argument of, or null when it is not a Queryable operator's.
  private static string? _queryOperator(SemanticModel model, LambdaExpressionSyntax lambda, System.Threading.CancellationToken cancellationToken) =>
    lambda.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax invocation }
      && model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol method
      && _isQueryable(method)
      ? method.Name
      : null;

  private static bool _isQueryable(IMethodSymbol method) =>
    TypeNameUtilities.IsFullyQualifiedNamed(method.ContainingType, QUERYABLE);

  // member == x, x != member, or values.Contains(member): what a hashed lookup answers; or ProtectedIndex.Stored(member), the
  // stored hash itself, which the query guard reads too.
  private static bool _isEqualityOperand(ExpressionSyntax member) {
    var current = (SyntaxNode)member;
    while (current.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax
        || current.Parent.IsKind(SyntaxKind.SuppressNullableWarningExpression)) {
      current = current.Parent;
    }
    return current.Parent switch {
      BinaryExpressionSyntax binary => binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression),
      ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Contains" or "Stored" } } } => true,
      _ => false,
    };
  }

  private static ExpressionSyntax? _unwrap(ExpressionSyntax? expression) {
    while (expression is ParenthesizedExpressionSyntax parenthesized) {
      expression = parenthesized.Expression;
    }
    return expression;
  }
}
