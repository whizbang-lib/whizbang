// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Whizbang.RepoAnalyzers;

/// <summary>
/// WHIZ613: the answer of <c>PeriodicTimer.WaitForNextTickAsync</c> is ignored.
/// </summary>
/// <remarks>
/// <para>
/// The answer is false once the timer is disposed, and a disposed timer answers every later wait with false at once. A
/// loop that drops the answer, as in <c>while (true) { _ = await timer.WaitForNextTickAsync(token); ... }</c>, then runs its
/// body again and again without a tick and never ends, and the host's stop waits on it forever (#2883, found in #2855).
/// The answer is what ends the loop: <c>while (await timer.WaitForNextTickAsync(token)) { ... }</c>.
/// </para>
/// <para>
/// The answer counts as ignored when the wait, awaited or not and through <c>ConfigureAwait</c>, <c>AsTask</c>,
/// <c>GetAwaiter</c> or <c>GetResult</c>, is a statement of its own or is assigned to the discard. An answer kept in a
/// local, returned, passed on or tested is not reported. Only <c>System.Threading.PeriodicTimer</c> is matched: another
/// type's method of the same name says nothing about a disposed timer. There is no suppression.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz613</docs>
/// <tests>tests/Whizbang.RepoAnalyzers.Tests/IgnoredTimerTickAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IgnoredTimerTickAnalyzer : DiagnosticAnalyzer {
  private const string WAIT_FOR_NEXT_TICK = "WaitForNextTickAsync";

  /// <summary>WHIZ613: Error. The answer of PeriodicTimer.WaitForNextTickAsync is ignored.</summary>
  /// <docs>operations/diagnostics/whiz613</docs>
  /// <tests>tests/Whizbang.RepoAnalyzers.Tests/IgnoredTimerTickAnalyzerTests.cs:ALoopThatDiscardsTheTick_ReportsTheWaitAsync</tests>
  private static readonly DiagnosticDescriptor _rule = new(
    id: "WHIZ613",
    title: "The answer of PeriodicTimer.WaitForNextTickAsync is ignored, so a disposed timer never ends the loop",
    messageFormat: "The answer of PeriodicTimer.WaitForNextTickAsync is dropped. It is false once the timer is disposed, and a disposed timer answers every wait with false at once, so a loop that ignores it never ends. End the loop on the answer, as in while (await timer.WaitForNextTickAsync(token)).",
    category: "Reliability",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "Repository guard against timer loops that never end once their timer is disposed (#2883).");

  private static readonly ImmutableHashSet<string> _adapterNames =
    ["ConfigureAwait", "AsTask", "GetAwaiter", "GetResult"];

  /// <inheritdoc />
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [_rule];

  /// <inheritdoc />
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(start => {
      // Null when the compilation lacks the type; then no invocation's type equals it and nothing is reported.
      var periodicTimer = start.Compilation.GetTypeByMetadataName("System.Threading.PeriodicTimer");
      start.RegisterOperationAction(operation => _analyzeWait(operation, periodicTimer), OperationKind.Invocation);
    });
  }

  private static void _analyzeWait(OperationAnalysisContext context, INamedTypeSymbol? periodicTimer) {
    var wait = (IInvocationOperation)context.Operation;
    if (wait.TargetMethod.Name != WAIT_FOR_NEXT_TICK
        || !SymbolEqualityComparer.Default.Equals(wait.TargetMethod.ContainingType, periodicTimer)
        || !_isIgnored(_answer(wait))) {
      return;
    }
    context.ReportDiagnostic(Diagnostic.Create(_rule, wait.Syntax.GetLocation()));
  }

  /// <summary>The outermost operation that still carries the wait's answer: past awaits and task adapters.</summary>
  private static IOperation _answer(IOperation wait) {
    var answer = wait;
    while (_isAdapter(answer.Parent)) {
      answer = answer.Parent!;
    }
    return answer;
  }

  // An invocation's arguments are wrapped in argument operations, so an invocation parent is always a call on the answer.
  private static bool _isAdapter(IOperation? parent) =>
    parent is IAwaitOperation || (parent is IInvocationOperation call && _adapterNames.Contains(call.TargetMethod.Name));

  private static bool _isIgnored(IOperation answer) => answer.Parent switch {
    IExpressionStatementOperation => true,
    ISimpleAssignmentOperation { Target: IDiscardOperation } => true,
    _ => false,
  };
}
