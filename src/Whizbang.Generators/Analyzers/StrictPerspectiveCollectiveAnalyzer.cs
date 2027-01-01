// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Refuses a perspective that declares it never shows a stale order when a collective event is applied to its model
/// (#2788). A collective is written by predicate over many rows at once, outside any stream's cursor, so no row write of
/// it can carry the cursor fence that guarantee rests on. The collective handler may be declared anywhere in the
/// compilation, so the pair is matched by model once every type has been seen. A guarantee the service sets for every
/// perspective is known only at startup, where the host refuses the same pair.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Generators.Tests/StrictPerspectiveCollectiveAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StrictPerspectiveCollectiveAnalyzer : DiagnosticAnalyzer {
  private const string CATEGORY = "Whizbang.Perspectives";
  private const int NEVER_SHOWS_STALE_ORDER = 1;

  /// <summary>
  /// WHIZ301: Error - a perspective that never shows a stale order has a collective event applied to its model.
  /// </summary>
  /// <docs>operations/diagnostics/whiz301</docs>
  /// <tests>tests/Whizbang.Generators.Tests/StrictPerspectiveCollectiveAnalyzerTests.cs:AStrictPerspective_WhoseModelACollectiveIsAppliedTo_IsAnError_NamingThePerspectiveAndTheEventAsync</tests>
  public static readonly DiagnosticDescriptor StrictPerspectiveHasCollective = new(
      id: "WHIZ301",
      title: "A perspective that never shows a stale order has a collective event applied to its model",
      messageFormat: "'{0}' never shows a stale order (NeverShowsStaleOrder), and '{1}' applies the collective event {2} to its "
        + "model {3}. A collective is written by predicate over many rows, outside any stream's cursor, so it cannot keep that "
        + "guarantee. Remove [PerspectiveOrderGuarantee(PerspectiveOrderGuarantee.NeverShowsStaleOrder)] from '{0}', or apply "
        + "the change per stream with an ordinary event.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A perspective that declares NeverShowsStaleOrder has every row write checked against its stream's cursor, "
        + "so a write made after a rewind was asked for never lands. A collective event's handler rewrites many rows in one "
        + "statement chosen by a predicate, with no stream cursor to check, so the guarantee could not hold for those rows.",
      customTags: WellKnownDiagnosticTags.CompilationEnd);

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [StrictPerspectiveHasCollective];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(static start => {
      var strict = new ConcurrentBag<(INamedTypeSymbol Perspective, INamedTypeSymbol Model)>();
      var collectives = new ConcurrentBag<(IMethodSymbol Handler, ITypeSymbol Model)>();
      start.RegisterSymbolAction(c => _collectStrict((INamedTypeSymbol)c.Symbol, strict), SymbolKind.NamedType);
      start.RegisterSymbolAction(c => _collectCollective((IMethodSymbol)c.Symbol, collectives), SymbolKind.Method);
      start.RegisterCompilationEndAction(end => _report(end, strict, collectives));
    });
  }

  private static void _collectStrict(INamedTypeSymbol type, ConcurrentBag<(INamedTypeSymbol, INamedTypeSymbol)> strict) {
    if (PerspectiveRunnerGenerator.ResolveOrderGuarantee(type) != NEVER_SHOWS_STALE_ORDER) {
      return;
    }
    foreach (var model in PerspectiveModelArrayAnalyzer.ModelsProjectedBy(type)) {
      strict.Add((type, model));
    }
  }

  private static void _collectCollective(IMethodSymbol method, ConcurrentBag<(IMethodSymbol, ITypeSymbol)> collectives) {
    if (CollectiveApplyShape.Attribute(method) is not null && CollectiveApplyShape.BoundModel(method) is { } model) {
      collectives.Add((method, model));
    }
  }

  private static void _report(
      CompilationAnalysisContext context, ConcurrentBag<(INamedTypeSymbol Perspective, INamedTypeSymbol Model)> strict,
      ConcurrentBag<(IMethodSymbol Handler, ITypeSymbol Model)> collectives) {
    foreach (var (handler, model) in collectives) {
      foreach (var (perspective, _) in strict.Where(s => SymbolEqualityComparer.Default.Equals(s.Model, model))) {
        context.ReportDiagnostic(Diagnostic.Create(
          StrictPerspectiveHasCollective, handler.Locations[0],
          TypeNameUtilities.SimpleName(perspective), TypeNameUtilities.SimpleName(handler.ContainingType),
          TypeNameUtilities.SimpleName(handler.Parameters[0].Type), TypeNameUtilities.SimpleName(model)));
      }
    }
  }
}
