// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Whizbang.Generators.CodeFixes;

/// <summary>
/// Roslyn code fix for the one WHIZ194 reason with a single mechanical fix: a <c>RowKey</c> tuple whose elements are not
/// named after the model's <c>[RowKey]</c> parts. "Name the RowKey tuple after the key parts" names each element of the
/// perspective's tuple-returning <c>RowKey</c> methods after the part in its position. The other WHIZ194 reasons (a
/// missing method, a wrong type, a model shape) need a decision, so none of them is offered a fix.
/// </summary>
/// <remarks>
/// Only the names change, never the order: a tuple whose types are out of order is reported with another reason, and
/// renaming its elements would hide the swap the names exist to show.
/// </remarks>
/// <docs>operations/diagnostics/whiz194</docs>
/// <tests>tests/Whizbang.Generators.Tests/CodeFixes/KeyedPerspectiveCodeFixProviderTests.cs</tests>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(KeyedRowKeyTupleNamesCodeFixProvider)), Shared]
public class KeyedRowKeyTupleNamesCodeFixProvider : CodeFixProvider {
  /// <summary>The words of WHIZ194's message that mark the tuple-naming reason.</summary>
  public const string REASON = "name its elements after the row-key parts";

  private const string ROW_KEY_ATTRIBUTE = "Whizbang.Core.Perspectives.RowKeyAttribute";
  private const string ROUTE_ONE = "Whizbang.Core.Perspectives.IRouteOne`2";

  /// <inheritdoc/>
  public override ImmutableArray<string> FixableDiagnosticIds => ["WHIZ194"];

  /// <inheritdoc/>
  public override FixAllProvider? GetFixAllProvider() => null;

  /// <inheritdoc/>
  public override async Task RegisterCodeFixesAsync(CodeFixContext context) {
    foreach (var diagnostic in context.Diagnostics.Where(static d => d.GetMessage(CultureInfo.InvariantCulture).Contains(REASON))) {
      context.RegisterCodeFix(
        CodeAction.Create(
          title: "Name the RowKey tuple after the key parts",
          createChangedDocument: ct => _nameAsync(context.Document, diagnostic, ct),
          equivalenceKey: nameof(KeyedRowKeyTupleNamesCodeFixProvider)),
        diagnostic);
    }
    await Task.CompletedTask.ConfigureAwait(false);
  }

  private static async Task<Document> _nameAsync(Document document, Diagnostic diagnostic, CancellationToken cancellationToken) {
    var root = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
    var model = (await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;
    if (root.FindNode(diagnostic.Location.SourceSpan).AncestorsAndSelf().OfType<ClassDeclarationSyntax>().FirstOrDefault() is not { } declaration
        || model.GetDeclaredSymbol(declaration, cancellationToken) is not { } perspective
        || _partNames(perspective, model.Compilation) is not { Count: > 1 } names) {
      return document;
    }
    var tuples = declaration.Members.OfType<MethodDeclarationSyntax>()
      .Where(m => m.Identifier.ValueText == "RowKey" && m.ReturnType is TupleTypeSyntax { Elements.Count: var count } && count == names.Count)
      .Select(static m => (TupleTypeSyntax)m.ReturnType)
      .ToList();
    return document.WithSyntaxRoot(root.ReplaceNodes(tuples, (original, _) => original.WithElements(
      SyntaxFactory.SeparatedList(original.Elements.Select((e, i) =>
        e.WithIdentifier(SyntaxFactory.Identifier(names[i])).WithTriviaFrom(e)), original.Elements.GetSeparators()))));
  }

  // The [RowKey] property names of the model the perspective routes one row of, in [RowKey] order. The framework's types
  // are resolved from the compilation and compared as symbols.
  private static List<string>? _partNames(INamedTypeSymbol perspective, Compilation compilation) {
    var routeOne = compilation.GetTypeByMetadataName(ROUTE_ONE);
    var rowKeyAttribute = compilation.GetTypeByMetadataName(ROW_KEY_ATTRIBUTE);
    var routed = perspective.AllInterfaces.FirstOrDefault(i =>
      SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, routeOne))?.TypeArguments[0];
    if (routed is null) {
      return null;
    }
    var parts = new List<(int Order, string Name)>();
    for (var type = routed; type is not null; type = type.BaseType) {
      foreach (var property in type.GetMembers().OfType<IPropertySymbol>()) {
        if (property.GetAttributes().FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, rowKeyAttribute)) is { } rowKey) {
          parts.Add((rowKey.NamedArguments.FirstOrDefault(static a => a.Key == "Order").Value.Value as int? ?? 0, property.Name));
        }
      }
    }
    return [.. parts.OrderBy(static p => p.Order).Select(static p => p.Name)];
  }
}
