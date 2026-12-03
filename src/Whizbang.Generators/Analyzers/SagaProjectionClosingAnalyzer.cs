// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Keeps a saga projection showing how each run ended (#2696, the closing-the-books design). A perspective whose model
/// derives <c>BaseSagaModel</c> must apply <c>SagaClosedEvent</c>, <c>SagaCanceledEvent</c> and
/// <c>SagaAbandonedEvent</c>: without them its row reads as running after the run was canceled, abandoned or closed, and
/// a rebuild after the run's progress is reclaimed (when the closing event is all that remains) reconstructs nothing.
/// Correctness never depends on the projection, because the claims are the authority, so this warns.
/// </summary>
/// <docs>fundamentals/sagas/closing-the-books#projections-apply-every-end</docs>
/// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaProjectionClosingAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class SagaProjectionClosingAnalyzer : DiagnosticAnalyzer {
  private const string BASE_SAGA_MODEL = "Whizbang.Sagas.Models.BaseSagaModel";

  /// <summary>Each end a saga projection applies: the event, the state it puts the run in, and the helper that applies it.</summary>
  private static readonly (string MetadataName, string State, string Helper)[] _ends = [
    ("Whizbang.Sagas.SagaClosedEvent", "closed", "TrackClosed"),
    ("Whizbang.Sagas.SagaCanceledEvent", "canceled", "TrackCanceled"),
    ("Whizbang.Sagas.SagaAbandonedEvent", "abandoned", "TrackAbandoned"),
  ];

  /// <summary>
  /// WHIZ047: Warning - a perspective over a saga run (a model deriving <c>BaseSagaModel</c>) has no <c>Apply</c> the
  /// runner calls for one of the run's ends: <c>SagaClosedEvent</c>, <c>SagaCanceledEvent</c> or
  /// <c>SagaAbandonedEvent</c>. Reported once per missing event, at the perspective.
  /// </summary>
  /// <docs>operations/diagnostics/whiz047</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaProjectionClosingAnalyzerTests.cs:SagaProjection_ApplyingNoneOfTheEnds_WarnsOncePerEventAtThePerspectiveAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaProjectionClosingAnalyzerTests.cs:SagaProjection_MissingOnlyTheAbandonment_WarnsAboutTheAbandonmentAloneAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaProjectionClosingAnalyzerTests.cs:SagaProjection_ApplyingEveryEnd_IsNotReportedAsync</tests>
  public static readonly DiagnosticDescriptor SagaProjectionMissesAnEnd = new(
      id: "WHIZ047",
      title: "Saga projection does not apply how a run ends",
      messageFormat: "Perspective '{0}' projects saga runs into '{1}' but has no Apply for '{2}', so a run that is {3} never shows it on '{1}'. List '{2}' under IPerspectiveFor<{1}, ...> and call SagaApplyHelper.{4} from its Apply.",
      category: "Whizbang.Sagas",
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A saga run ends by completion, cancel or abandonment, and then its books close. A projection over a BaseSagaModel that does not apply SagaCanceledEvent, SagaAbandonedEvent and SagaClosedEvent keeps showing a run as running after it ended, and once the run's progress is reclaimed the closing event is all a rebuild sees, so a projection that ignores it rebuilds nothing. Correctness never depends on the projection: the framework's claims decide and refuse. Apply each event through SagaApplyHelper.TrackCanceled, TrackAbandoned and TrackClosed.",
      helpLinkUri: "https://whizbang-lib.github.io/docs/operations/diagnostics/whiz047");

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SagaProjectionMissesAnEnd];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(static start => {
      // A compilation that does not reference the sagas package has no saga runs. An end the package does not declare
      // (one from before it existed) is not asked for: the application could not name it.
      if (start.Compilation.GetTypeByMetadataName(BASE_SAGA_MODEL) is not { } sagaModel) {
        return;
      }
      List<(INamedTypeSymbol Event, string State, string Helper)> ends = [.. _ends
        .Select(e => (Event: start.Compilation.GetTypeByMetadataName(e.MetadataName), e.State, e.Helper))
        .Where(static e => e.Event is not null)
        .Select(static e => (e.Event!, e.State, e.Helper))];
      start.RegisterSymbolAction(symbol => _analyzeType(symbol, sagaModel, ends), SymbolKind.NamedType);
    });
  }

  private static void _analyzeType(
      SymbolAnalysisContext context, INamedTypeSymbol sagaModel, List<(INamedTypeSymbol Event, string State, string Helper)> ends) {
    var perspective = (INamedTypeSymbol)context.Symbol;
    // An abstract perspective is never run; the concrete one that derives it inherits its interfaces and is reported.
    if (perspective.TypeKind != TypeKind.Class || perspective.IsAbstract || !PerspectiveDiscoveryHelper.IsPerspectiveClass(perspective)) {
      return;
    }

    var contract = PerspectiveContract.Of(perspective);
    var sagaRuns = new HashSet<ITypeSymbol>(
      contract.RoutedEvents.Select(static r => r.Model).Where(model => _derives(model, sagaModel)), SymbolEqualityComparer.Default);
    foreach (var model in sagaRuns) {
      // Applied means an Apply the runner calls handles it: an end listed only by a marker is not applied (WHIZ117).
      foreach (var (end, state, helper) in ends.Where(e => contract.DeclaredReturns(model, e.Event).Count == 0)) {
        context.ReportDiagnostic(Diagnostic.Create(
            SagaProjectionMissesAnEnd,
            perspective.Locations[0],
            TypeNameUtilities.SimpleName(perspective),
            TypeNameUtilities.MinimallyQualified(model),
            TypeNameUtilities.SimpleName(end),
            state,
            helper));
      }
    }
  }

  private static bool _derives(ITypeSymbol model, INamedTypeSymbol sagaModel) {
    for (var current = model.BaseType; current is not null; current = current.BaseType) {
      if (SymbolEqualityComparer.Default.Equals(current, sagaModel)) {
        return true;
      }
    }
    return false;
  }
}
