// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Whizbang.RepoAnalyzers;

/// <summary>WHIZ617: a stored or received type name becomes a type only through the shared resolver.</summary>
/// <tests>tests/Whizbang.RepoAnalyzers.Tests/StoredTypeResolutionAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StoredTypeResolutionAnalyzer : DiagnosticAnalyzer {
  private static readonly DiagnosticDescriptor _rule = new(
    id: "WHIZ617",
    title: "A stored type name is resolved outside the shared resolver",
    messageFormat: "'{0}' turns a stored type name into a type outside the shared resolver; use StoredTypeResolver, which knows former names and message versions",
    category: "Naming",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "A name is resolved in one place, so a rename or a new version is understood everywhere or nowhere.");

  /// <inheritdoc />
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [_rule];

  /// <inheritdoc />
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
  }
}
