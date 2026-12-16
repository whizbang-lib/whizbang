// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Reports a second <c>[SoftDeleteMarker]</c> on one model, at the member that declares it (WHIZ049, #3063).
/// </summary>
/// <docs>operations/diagnostics/whiz049</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/SoftDeleteMarkerAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class SoftDeleteMarkerAnalyzer : DiagnosticAnalyzer {
  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [DiagnosticDescriptors.DuplicateSoftDeleteMarker];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterSymbolAction(_analyze, SymbolKind.NamedType);
  }

  private static void _analyze(SymbolAnalysisContext context) {
    // Registered for SymbolKind.NamedType only. The members are read as the generator that resolves the marker reads them:
    // the model's own in declaration order, then each base type's, so the first one is the marker it maps and every later
    // one is ignored. A later one the model declares is reported where it is declared; an inherited one is reported at
    // the model's own first marker, since that is what hides it. A model that declares no marker is its base's concern.
    var type = (INamedTypeSymbol)context.Symbol;
    var marked = new List<ISymbol>();
    for (var current = type; current is not null; current = current.BaseType) {
      marked.AddRange(current.GetMembers().Where(static m => m is IPropertySymbol or IFieldSymbol).Where(_isMarker));
    }
    if (marked.Count < 2 || !SymbolEqualityComparer.Default.Equals(marked[0].ContainingType, type)) {
      return;
    }
    foreach (var extra in marked.Skip(1)) {
      var declaredHere = SymbolEqualityComparer.Default.Equals(extra.ContainingType, type);
      context.ReportDiagnostic(Diagnostic.Create(
        DiagnosticDescriptors.DuplicateSoftDeleteMarker,
        declaredHere ? extra.Locations[0] : marked[0].Locations[0],
        TypeNameUtilities.Display(type),
        marked[0].Name,
        extra.Name));
    }
  }

  private static bool _isMarker(ISymbol member) => member.GetAttributes().Any(static a =>
    TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "SoftDeleteMarkerAttribute" or "SoftDeleteMarker");
}
