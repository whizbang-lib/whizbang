// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Reports WHIZ903 (#2640) for <c>[AwaitPerspectiveSync]</c> on a receptor of a command. No perspective applies a command:
/// the dispatcher's local path never waits before its receptor, and the inbox path holds it until the perspective catches
/// up. The diagnostic names the read that does what the attribute was meant to without waiting: the stream model of the
/// perspective's model.
/// </summary>
/// <docs>operations/diagnostics/whiz903</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveSyncOnCommandReceptorAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PerspectiveSyncOnCommandReceptorAnalyzer : DiagnosticAnalyzer {
  private const string AWAIT_SYNC_ATTRIBUTE = "Whizbang.Core.Perspectives.Sync.AwaitPerspectiveSyncAttribute";

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [DiagnosticDescriptors.PerspectiveSyncOnCommandReceptor];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterSymbolAction(_analyze, SymbolKind.NamedType);
  }

  private static void _analyze(SymbolAnalysisContext context) {
    var receptor = (INamedTypeSymbol)context.Symbol;
    var syncs = receptor.GetAttributes().Where(static a => TypeNameUtilities.IsNamed(a.AttributeClass, AWAIT_SYNC_ATTRIBUTE)).ToList();
    if (syncs.Count == 0) {
      return;
    }
    var command = StreamModelShapes.ReceivedMessages(receptor).FirstOrDefault(static m => !StreamModelShapes.IsEvent(m));
    if (command is null) {
      return;
    }
    foreach (var sync in syncs) {
      var model = sync.ConstructorArguments.Select(static a => a.Value).OfType<INamedTypeSymbol>()
        .SelectMany(StreamModelShapes.MaintainedModels).Select(static m => m.Model).FirstOrDefault();
      context.ReportDiagnostic(Diagnostic.Create(
        DiagnosticDescriptors.PerspectiveSyncOnCommandReceptor,
        sync.ApplicationSyntaxReference!.GetSyntax(context.CancellationToken).GetLocation(),
        TypeNameUtilities.SimpleName(receptor),
        TypeNameUtilities.SimpleName(command),
        model is null ? "IStreamModel<TModel>" : $"IStreamModel<{TypeNameUtilities.SimpleName(model)}>"));
    }
  }
}
