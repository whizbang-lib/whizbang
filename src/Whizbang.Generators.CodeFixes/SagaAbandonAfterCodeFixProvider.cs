// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Composition;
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
/// Roslyn code fix for WHIZ038 (a saga that declares no abandon timeframe): "Declare how long a run may take" inserts
/// <c>AbandonAfter = "d.hh:mm:ss"</c> into the saga's <c>[Saga]</c> attribute.
/// </summary>
/// <remarks>
/// <para>
/// The placeholder is the format itself, which is not a duration, so the build stays red, with WHIZ038's "not a
/// duration" message, until the developer writes the real timeframe. Nothing compiles on a value nobody chose.
/// </para>
/// <para>
/// Offered only for an attribute with no <c>AbandonAfter</c> yet; one whose value is wrong is fixed by hand. Packaged
/// beside the other code fixes in the generators package, which every saga consumer has, so the fix sits apart from the
/// sagas generator, as an analyzer assembly that depends on the workspace layer must.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz038</docs>
/// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaGeneratorAbandonAfterTests.cs:CodeFix_InsertsThePlaceholder_AndTheBuildStaysRedUntilItIsSetAsync</tests>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SagaAbandonAfterCodeFixProvider)), Shared]
public class SagaAbandonAfterCodeFixProvider : CodeFixProvider {
  private const string WHIZ038 = "WHIZ038";
  private const string ABANDON_AFTER = "AbandonAfter";

  /// <summary>The value the fix inserts: the format a timeframe is written in, which is not itself a duration.</summary>
  public const string PLACEHOLDER = "d.hh:mm:ss";

  /// <inheritdoc/>
  public override ImmutableArray<string> FixableDiagnosticIds => [WHIZ038];

  /// <inheritdoc/>
  public override FixAllProvider? GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

  /// <inheritdoc/>
  public override async Task RegisterCodeFixesAsync(CodeFixContext context) {
    // A C# document always has a syntax root, and this provider is registered for C# only.
    var root = (await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false))!;
    foreach (var diagnostic in context.Diagnostics) {
      var attribute = root.FindNode(diagnostic.Location.SourceSpan).AncestorsAndSelf().OfType<AttributeSyntax>().FirstOrDefault();
      if (attribute is null || _declares(attribute)) {
        continue;
      }
      context.RegisterCodeFix(
        CodeAction.Create(
          title: "Declare how long a run may take",
          createChangedDocument: ct => _insertPlaceholderAsync(context.Document, attribute, ct),
          equivalenceKey: nameof(SagaAbandonAfterCodeFixProvider)),
        diagnostic);
    }
  }

  /// <summary>Whether the attribute already names <c>AbandonAfter</c>.</summary>
  private static bool _declares(AttributeSyntax attribute) =>
    attribute.ArgumentList?.Arguments.Any(a => a.NameEquals?.Name.Identifier.ValueText == ABANDON_AFTER) == true;

  private static async Task<Document> _insertPlaceholderAsync(Document document, AttributeSyntax attribute, CancellationToken cancellationToken) {
    var root = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
    var argument = SyntaxFactory.AttributeArgument(
      SyntaxFactory.NameEquals(ABANDON_AFTER),
      nameColon: null,
      SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(PLACEHOLDER)));
    var arguments = attribute.ArgumentList ?? SyntaxFactory.AttributeArgumentList();
    var fixedAttribute = attribute.WithArgumentList(arguments.AddArguments(argument)).NormalizeWhitespace();
    return document.WithSyntaxRoot(root.ReplaceNode(attribute, fixedAttribute));
  }
}
