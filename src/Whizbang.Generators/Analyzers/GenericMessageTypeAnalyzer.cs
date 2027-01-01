// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Reports a generic message type at its declaration (WHIZ015).
/// </summary>
/// <docs>operations/diagnostics/whiz015</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/GenericMessageTypeAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class GenericMessageTypeAnalyzer : DiagnosticAnalyzer {
  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [DiagnosticDescriptors.GenericMessageType];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterSymbolAction(_analyze, SymbolKind.NamedType);
  }

  private const string I_MESSAGE = "Whizbang.Core.IMessage";

  private static void _analyze(SymbolAnalysisContext context) {
    // Registered for SymbolKind.NamedType only.
    var type = (INamedTypeSymbol)context.Symbol;

    // Only a concrete generic class or struct is an open type the generators would have emitted literally. An
    // abstract type is never sent: an interface is not a message type the generators name, and for an abstract
    // generic base the messages that close it are what they name (#2894). Roslyn reports an interface as abstract,
    // and a generic delegate cannot implement IMessage, so no type-kind check is needed.
    if (!type.IsGenericType || type.IsAbstract) {
      return;
    }
    if (!type.AllInterfaces.Any(static i => TypeNameUtilities.Display(i) == I_MESSAGE)) {
      return;
    }

    // Symbol actions run on the compilation's own source types, so the type is declared in source.
    context.ReportDiagnostic(Diagnostic.Create(
      DiagnosticDescriptors.GenericMessageType,
      type.Locations[0],
      TypeNameUtilities.Display(type)));
  }
}
