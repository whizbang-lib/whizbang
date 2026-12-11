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

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Roslyn analyzer for keyed perspectives (#3013), the rules the runner generator cannot see from declarations alone:
/// an <c>Apply</c> or a many-row change's setters never assign the row's <c>[StreamId]</c> or <c>[RowKey]</c> properties
/// (WHIZ199); a many-row route's event is neither <c>[Superseding]</c> nor ephemeral unless the perspective says so
/// dangerously (WHIZ203); and a many-row predicate that skips the leading key part with no <c>[Indexed]</c> field is
/// pointed out (WHIZ204).
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#build-checks</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/KeyedPerspectiveAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class KeyedPerspectiveAnalyzer : DiagnosticAnalyzer {
  private const string CATEGORY = "Whizbang.KeyedPerspectives";
  private const string APPLY = "Apply";
  private const string ROUTE_ONE = "Whizbang.Core.Perspectives.IRouteOne<TModel, TEvent>";
  private const string ROUTE_MANY = "Whizbang.Core.Perspectives.IRouteMany<TModel, TEvent>";
  private const string ROW_KEY_ATTRIBUTE = "Whizbang.Core.Perspectives.RowKeyAttribute";
  private const string STREAM_ID_ATTRIBUTE = "Whizbang.Core.StreamIdAttribute";
  private const string INDEXED_ATTRIBUTE = "Whizbang.Core.Perspectives.IndexedAttribute";
  private const string ROWS_CHANGE = "Whizbang.Core.Perspectives.RowsChange";
  private const string DANGEROUSLY_ALLOW = "DangerouslyAllowManyRowRoutesOfReapedEventsAttribute";

  /// <summary>
  /// WHIZ199: Error. A keyed perspective's <c>Apply</c>, or a many-row change's setters, assign a <c>[StreamId]</c> or
  /// <c>[RowKey]</c> property of the row. The framework writes a row's key fields from its stream and its route, so the
  /// assignment is either overwritten (one row) or moves rows between keys (many rows).
  /// </summary>
  /// <docs>operations/diagnostics/whiz199</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/KeyedPerspectiveAnalyzerTests.cs:AnApplyThatAssignsAKeyProperty_ReportsWHIZ199Async</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/KeyedPerspectiveAnalyzerTests.cs:AChangeThatSetsAKeyProperty_ReportsWHIZ199Async</tests>
  public static readonly DiagnosticDescriptor KeyPropertyAssigned = new(
    id: "WHIZ199",
    title: "Keyed perspective assigns a key property",
    messageFormat: "Keyed perspective '{0}' assigns '{1}', a key property of '{2}', in {3}. The framework writes a row's "
      + "[StreamId] and [RowKey] properties from its stream and its route: remove the assignment.",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "A keyed row is identified by its stream and its row-key parts, which are its primary key. After a one-row "
      + "Apply the framework writes them back, so an assignment there is silently undone; a many-row setter that changed one "
      + "would move rows between keys or collide with another row. Pick a different row with RowKey, or remove and add rows.");

  /// <summary>
  /// WHIZ203: Error. A keyed perspective routes a <c>[Superseding]</c> or ephemeral event to many rows
  /// (<c>IRouteMany</c>) without <c>[DangerouslyAllowManyRowRoutesOfReapedEvents]</c>. Maintenance deletes an older such
  /// event, and a many-row change is not the whole state of anything, so a replay without it derives different rows.
  /// </summary>
  /// <docs>operations/diagnostics/whiz203</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/KeyedPerspectiveAnalyzerTests.cs:AManyRowRouteOfAReapedEvent_ReportsWHIZ203_UnlessDangerouslyAllowedAsync</tests>
  public static readonly DiagnosticDescriptor ManyRowRouteOfReapedEvent = new(
    id: "WHIZ203",
    title: "Keyed perspective routes a superseding or ephemeral event to many rows",
    messageFormat: "Keyed perspective '{0}' routes '{1}', which is {2}, to many rows. Maintenance deletes older events of "
      + "this type, and a rebuild without them derives different rows: route it to one row, make it an ordinary event, or "
      + "mark the perspective [DangerouslyAllowManyRowRoutesOfReapedEvents] to accept that.",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "A superseding event keeps only the newest of its key, and an ephemeral event's body is reaped once "
      + "consumed. Either is safe for a one-row route whose event carries the row's whole state, never for a many-row change, "
      + "which changes whichever rows match when it runs. Without the override the reapers keep every event a keyed "
      + "perspective routes to many rows.");

  /// <summary>
  /// WHIZ204: Info. A many-row change's predicate does not filter the model's leading <c>[RowKey]</c> part and no field it
  /// filters is <c>[Indexed]</c>, so the change reads every row of the stream. The scan stays within one stream.
  /// </summary>
  /// <docs>operations/diagnostics/whiz204</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/KeyedPerspectiveAnalyzerTests.cs:AManyRowPredicateThatSkipsTheLeadingKeyPart_ReportsWHIZ204Async</tests>
  public static readonly DiagnosticDescriptor ManyRowPredicateScansTheStream = new(
    id: "WHIZ204",
    title: "Many-row change reads every row of its stream",
    messageFormat: "The change of '{0}' in '{1}' does not filter '{2}', the leading row-key part, and none of the fields "
      + "it filters is [Indexed], so it reads every row of the stream. Filter the leading part, or mark a filtered field [Indexed].",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Info,
    isEnabledByDefault: true,
    description: "A keyed table's primary key is the stream then the row-key parts in order, so a predicate on the leading "
      + "part is answered by the key. Any other predicate is limited to the stream and checks each of its rows, which is "
      + "fine for a small stream and slow for one with tens of thousands of rows.");

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [KeyPropertyAssigned, ManyRowRouteOfReapedEvent, ManyRowPredicateScansTheStream];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterSymbolAction(_analyzeRoutes, SymbolKind.NamedType);
    context.RegisterSyntaxNodeAction(_analyzeMethod, SyntaxKind.MethodDeclaration);
  }

  private static void _analyzeRoutes(SymbolAnalysisContext context) {
    var perspective = (INamedTypeSymbol)context.Symbol;
    var allowed = perspective.GetAttributes().Any(static a => a.AttributeClass is { } c && TypeNameUtilities.SimpleName(c) == DANGEROUSLY_ALLOW);
    if (allowed) {
      return;
    }
    foreach (var route in perspective.Interfaces.Where(static i => TypeNameUtilities.IsNamed(i.OriginalDefinition, ROUTE_MANY))) {
      if (route.TypeArguments[1] is not INamedTypeSymbol eventType) {
        continue;
      }
      var kinds = new List<string>();
      if (SupersedingResolver.Declaration(eventType).IsDeclared) {
        kinds.Add("[Superseding]");
      }
      if (EphemeralResolver.IsEphemeral(eventType)) {
        kinds.Add("ephemeral");
      }
      if (kinds.Count > 0) {
        context.ReportDiagnostic(Diagnostic.Create(ManyRowRouteOfReapedEvent, LocationUtilities.FirstOrNone(perspective),
          TypeNameUtilities.SimpleName(perspective), TypeNameUtilities.SimpleName(eventType), string.Join(" and ", kinds)));
      }
    }
  }

  private static void _analyzeMethod(SyntaxNodeAnalysisContext context) {
    var method = (MethodDeclarationSyntax)context.Node;
    var name = method.Identifier.ValueText;
    if ((name != APPLY && name != "Change") || method.Parent is not ClassDeclarationSyntax
        || context.SemanticModel.GetDeclaredSymbol(method, context.CancellationToken) is not { Parameters.Length: >= 1 } symbol
        || symbol.ContainingType is not { } perspective
        || _routedModel(perspective, symbol, name) is not { } model) {
      return;
    }
    var keys = _keyProperties(model);
    if (keys.Count == 0) {
      return;
    }
    var perspectiveName = TypeNameUtilities.SimpleName(perspective);
    var where = name == APPLY ? $"Apply({TypeNameUtilities.SimpleName(symbol.Parameters[^1].Type)})" : $"Change({TypeNameUtilities.SimpleName(symbol.Parameters[0].Type)})";
    var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
    if (body is null) {
      return;
    }
    foreach (var node in body.DescendantNodes()) {
      var assigned = node switch {
        AssignmentExpressionSyntax assignment => context.SemanticModel.GetSymbolInfo(assignment.Left, context.CancellationToken).Symbol as IPropertySymbol,
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SetProperty" } } invocation =>
          _setPropertyTarget(context.SemanticModel, invocation, context),
        _ => null,
      };
      if (assigned is not null && keys.Any(k => k.Name == assigned.Name && _declares(model, assigned))) {
        context.ReportDiagnostic(Diagnostic.Create(KeyPropertyAssigned, node.GetLocation(),
          perspectiveName, assigned.Name, TypeNameUtilities.SimpleName(model), where));
      }
    }
    if (name == "Change") {
      _analyzePredicates(context, body, model, perspectiveName, symbol);
    }
  }

  // A many-row predicate (the where of RowsChange.Update or RowsChange.Delete) that never reads the leading key part.
  private static void _analyzePredicates(
      SyntaxNodeAnalysisContext context, SyntaxNode body, ITypeSymbol model, string perspectiveName, IMethodSymbol change) {
    var leading = _properties(model)
      .Select(static p => (Property: p, Order: _rowKeyOrder(p)))
      .Where(static p => p.Order == 1)
      .Select(static p => p.Property)
      .FirstOrDefault();
    if (leading is null) {
      return;
    }
    foreach (var invocation in body.DescendantNodes().OfType<InvocationExpressionSyntax>()) {
      if (invocation.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Update" or "Delete" }
          || context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol factory
          || !TypeNameUtilities.IsNamed(factory.ContainingType, ROWS_CHANGE)
          || _whereArgument(invocation) is not LambdaExpressionSyntax lambda) {
        continue;
      }
      var read = lambda.Body.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
        .Select(access => context.SemanticModel.GetSymbolInfo(access, context.CancellationToken).Symbol)
        .OfType<IPropertySymbol>()
        .Where(p => _declares(model, p))
        .ToList();
      if (read.Any(p => p.Name == leading.Name) || read.Any(static p => p.GetAttributes().Any(static a => TypeNameUtilities.IsNamed(a.AttributeClass, INDEXED_ATTRIBUTE)))) {
        continue;
      }
      context.ReportDiagnostic(Diagnostic.Create(ManyRowPredicateScansTheStream, lambda.GetLocation(),
        TypeNameUtilities.SimpleName(change.Parameters[0].Type), perspectiveName, leading.Name));
    }
  }

  private static ExpressionSyntax _whereArgument(InvocationExpressionSyntax invocation) {
    var arguments = invocation.ArgumentList.Arguments;
    // A call that binds to RowsChange.Update or Delete always passes where: by name, or as its first positional argument.
    return (arguments.FirstOrDefault(static a => a.NameColon?.Name.Identifier.ValueText == "where")
      ?? arguments.First(static a => a.NameColon is null)).Expression;
  }

  // The property a SetProperty(r => r.X, ...) sets.
  private static IPropertySymbol? _setPropertyTarget(SemanticModel model, InvocationExpressionSyntax invocation, SyntaxNodeAnalysisContext context) =>
    invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression is LambdaExpressionSyntax { Body: ExpressionSyntax selector }
      ? model.GetSymbolInfo(selector, context.CancellationToken).Symbol as IPropertySymbol
      : null;

  // The model a method is the Apply (one row) or the Change (many rows) of: the TModel of the matching route.
  private static ITypeSymbol? _routedModel(INamedTypeSymbol perspective, IMethodSymbol method, string name) {
    var eventType = name == APPLY ? method.Parameters[^1].Type : method.Parameters[0].Type;
    var routeName = name == APPLY ? ROUTE_ONE : ROUTE_MANY;
    return perspective.AllInterfaces
      .FirstOrDefault(i => TypeNameUtilities.IsNamed(i.OriginalDefinition, routeName)
        && SymbolEqualityComparer.Default.Equals(i.TypeArguments[1], eventType))
      ?.TypeArguments[0];
  }

  private static List<IPropertySymbol> _keyProperties(ITypeSymbol model) =>
    [.. _properties(model).Where(static p => p.GetAttributes().Any(static a =>
      TypeNameUtilities.IsNamed(a.AttributeClass, ROW_KEY_ATTRIBUTE) || TypeNameUtilities.IsNamed(a.AttributeClass, STREAM_ID_ATTRIBUTE)))];

  private static int? _rowKeyOrder(IPropertySymbol property) =>
    property.GetAttributes().FirstOrDefault(static a => TypeNameUtilities.IsNamed(a.AttributeClass, ROW_KEY_ATTRIBUTE))
      ?.NamedArguments.FirstOrDefault(static a => a.Key == "Order").Value.Value as int?;

  // Whether the property belongs to the model or one of its base types.
  private static bool _declares(ITypeSymbol model, IPropertySymbol property) {
    for (var type = model; type is not null; type = type.BaseType) {
      if (SymbolEqualityComparer.Default.Equals(type, property.ContainingType)) {
        return true;
      }
    }
    return false;
  }

  private static IEnumerable<IPropertySymbol> _properties(ITypeSymbol model) {
    for (var type = model; type is not null; type = type.BaseType) {
      foreach (var property in type.GetMembers().OfType<IPropertySymbol>()) {
        yield return property;
      }
    }
  }
}
