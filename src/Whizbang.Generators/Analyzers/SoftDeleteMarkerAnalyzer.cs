// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
    // Registered for SymbolKind.NamedType only. The members are read in declaration order, as the generator that
    // resolves the marker reads them, so the first one is the marker it maps and every later one is reported.
    var type = (INamedTypeSymbol)context.Symbol;
    var marked = type.GetMembers()
      .Where(static m => m is IPropertySymbol or IFieldSymbol)
      .Where(static m => m.GetAttributes().Any(static a =>
        TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "SoftDeleteMarkerAttribute" or "SoftDeleteMarker"))
      .ToList();
    foreach (var extra in marked.Skip(1)) {
      context.ReportDiagnostic(Diagnostic.Create(
        DiagnosticDescriptors.DuplicateSoftDeleteMarker,
        extra.Locations[0],
        TypeNameUtilities.Display(type),
        marked[0].Name,
        extra.Name));
    }
  }
}
