// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Data.EFCore.Postgres.Generators;

/// <summary>
/// Reports WHIZ813 for a perspective model member that is a nested object or collection renamed with
/// <c>[JsonPropertyName]</c>, which Entity Framework ignores on a complex property (#3139).
/// </summary>
/// <remarks>
/// The build-time half of the document-key check. A model stored as one value (polymorphic, or a shape the mapped path
/// cannot construct) is read through the serializer by Entity Framework too, so it has one set of names and is not
/// reported. The startup check (<c>DocumentKeyAgreement</c>) covers what no build step sees: a fluent rename.
/// </remarks>
/// <docs>operations/diagnostics/whiz813</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveModelRenamedComplexMemberAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PerspectiveModelRenamedComplexMemberAnalyzer : DiagnosticAnalyzer {
  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
      [DiagnosticDescriptors.PerspectiveModelRenamedComplexMember];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(static start => {
      // A model is walked once, however many perspectives use it: the diagnostic belongs to the member.
      var walked = new ConcurrentDictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);
      start.RegisterSymbolAction(symbol => _analyzeType(symbol, walked), SymbolKind.NamedType);
    });
  }

  private static void _analyzeType(SymbolAnalysisContext context, ConcurrentDictionary<INamedTypeSymbol, bool> walked) {
    var type = (INamedTypeSymbol)context.Symbol;
    foreach (var iface in type.AllInterfaces) {
      if (!_isPerspectiveInterface(iface) || iface.TypeArguments[0] is not INamedTypeSymbol model
          || !walked.TryAdd(model, true) || MappedPathDiscovery.MustStoreOpaquely(model)) {
        continue;
      }
      foreach (var member in RenamedComplexMemberDiscovery.From(model)) {
        context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.PerspectiveModelRenamedComplexMember,
          LocationUtilities.FirstOrNone(member.Property),
          member.Path,
          TypeNameUtilities.SimpleName(model),
          member.JsonName,
          member.Property.Name));
      }
    }
  }

  private static bool _isPerspectiveInterface(INamedTypeSymbol iface) {
    var name = TypeNameUtilities.SimpleName(iface);
    return iface.TypeArguments.Length >= 2
      && (name.StartsWith("IPerspectiveFor", StringComparison.Ordinal)
        || name.StartsWith("IPerspectiveWithActionsFor", StringComparison.Ordinal)
        || name.StartsWith("IPerspectiveBase", StringComparison.Ordinal));
  }
}
