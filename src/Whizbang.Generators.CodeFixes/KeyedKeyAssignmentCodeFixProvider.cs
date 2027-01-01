// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Whizbang.Generators.CodeFixes;

/// <summary>
/// Roslyn code fix for WHIZ199 (a keyed perspective assigns a key property): "Remove the key assignment" drops the
/// assignment the framework would overwrite. In a <c>with</c> expression or an object initializer it removes the
/// member's entry; as a statement it removes the statement; in a many-row change it removes the <c>SetProperty</c> call
/// from the chain, keeping the setters before it.
/// </summary>
/// <remarks>
/// The framework writes a row's stream id and key parts from its stream and its route, so removing the assignment changes
/// nothing a one-row route stores, and keeps a many-row change from moving rows between keys.
/// </remarks>
/// <docs>operations/diagnostics/whiz199</docs>
/// <tests>tests/Whizbang.Generators.Tests/CodeFixes/KeyedPerspectiveCodeFixProviderTests.cs</tests>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(KeyedKeyAssignmentCodeFixProvider)), Shared]
public class KeyedKeyAssignmentCodeFixProvider : CodeFixProvider {
  /// <inheritdoc/>
  public override ImmutableArray<string> FixableDiagnosticIds => ["WHIZ199"];

  /// <inheritdoc/>
  public override FixAllProvider? GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

  /// <inheritdoc/>
  public override async Task RegisterCodeFixesAsync(CodeFixContext context) {
    // A C# document always has a syntax root, and this provider is registered for C# only.
    var root = (await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false))!;
    foreach (var diagnostic in context.Diagnostics) {
      if (_fixed(root, root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true)) is not { } fixedRoot) {
        continue;
      }
      context.RegisterCodeFix(
        CodeAction.Create(
          title: "Remove the key assignment",
          createChangedDocument: _ => Task.FromResult(context.Document.WithSyntaxRoot(fixedRoot)),
          equivalenceKey: nameof(KeyedKeyAssignmentCodeFixProvider)),
        diagnostic);
    }
  }

  // The root without the assignment, or null when the node is not one the fix knows how to remove.
  private static SyntaxNode? _fixed(SyntaxNode root, SyntaxNode node) {
    var reported = node.AncestorsAndSelf().FirstOrDefault(static n => n is AssignmentExpressionSyntax or InvocationExpressionSyntax);
    return reported switch {
      AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax initializer } assignment =>
        root.ReplaceNode(initializer, initializer.WithExpressions(initializer.Expressions.Remove(assignment))),
      AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax statement } =>
        root.RemoveNode(statement, SyntaxRemoveOptions.KeepNoTrivia),
      InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } invocation =>
        root.ReplaceNode(invocation, access.Expression.WithTriviaFrom(invocation)),
      _ => null,
    };
  }
}
