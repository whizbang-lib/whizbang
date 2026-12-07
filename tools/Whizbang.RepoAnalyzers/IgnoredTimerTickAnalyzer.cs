// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Whizbang.RepoAnalyzers;

/// <summary>WHIZ613 (stub: reports nothing yet).</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IgnoredTimerTickAnalyzer : DiagnosticAnalyzer {
  private static readonly DiagnosticDescriptor _rule = new(
    id: "WHIZ613",
    title: "The answer of PeriodicTimer.WaitForNextTickAsync is ignored, so a disposed timer never ends the loop",
    messageFormat: "The answer of PeriodicTimer.WaitForNextTickAsync is dropped",
    category: "Reliability",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true);

  /// <inheritdoc />
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [_rule];

  /// <inheritdoc />
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
  }
}
