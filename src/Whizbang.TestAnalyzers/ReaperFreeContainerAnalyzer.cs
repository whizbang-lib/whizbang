// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Whizbang.TestAnalyzers;

/// <summary>
/// WHIZ615: reports test code that builds a Testcontainers resource (a container, a network, any builder Testcontainers
/// defines) itself instead of starting it through <c>Whizbang.Testing.Containers.ReaperFreeContainers</c>.
/// </summary>
/// <remarks>
/// <para>
/// A resource built with Testcontainers' defaults wants the resource reaper, which Testcontainers starts once per
/// process under a name fixed for the process. A reaper whose start failed on a loaded Docker host stays created under
/// that name, and every later container of the process that wanted it failed at once on the name, so one slow start
/// failed a whole suite (#3274, #3275). The helper starts every resource with no reaper, removes one whose start failed,
/// and returns it only once a readiness check of the fixture's own has answered.
/// </para>
/// <para>
/// The rule is the <c>Build()</c> call on a type that implements Testcontainers' <c>IAbstractBuilder</c>, which every
/// Testcontainers builder does, module builders included; a builder handed to the helper unbuilt is not reported. The
/// interface binds by symbol, so a look-alike builder outside Testcontainers counts for nothing, and a project that does
/// not reference Testcontainers is not analyzed. Code from source generators is not analyzed.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.TestAnalyzers.Tests/ReaperFreeContainerAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReaperFreeContainerAnalyzer : DiagnosticAnalyzer {
  private const string BUILDER_INTERFACE = "DotNet.Testcontainers.Builders.IAbstractBuilder`3";
  private const string BUILD = "Build";

  /// <summary>
  /// WHIZ615: Error. A Testcontainers resource is built directly, so it wants the resource reaper and is not removed
  /// when its start fails.
  /// </summary>
  /// <docs>operations/diagnostics/whiz615</docs>
  /// <tests>tests/Whizbang.TestAnalyzers.Tests/ReaperFreeContainerAnalyzerTests.cs:AContainerBuilderBuiltDirectly_ReportsWhiz615Async</tests>
  public static readonly DiagnosticDescriptor BuiltOutsideTheHelper = new(
    id: "WHIZ615",
    title: "A Testcontainers resource is built outside ReaperFreeContainers",
    messageFormat: "'{0}.Build()' builds a Testcontainers resource with Testcontainers' defaults; hand the builder to "
      + "Whizbang.Testing.Containers.ReaperFreeContainers instead, which starts it with no resource reaper, removes it "
      + "when its start fails, and returns it once its readiness check answers",
    category: "Whizbang.Testing",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "Testcontainers starts one resource reaper per test process under a name fixed for the process. A "
      + "reaper whose start fails on a loaded Docker host stays created under that name, and every later container of "
      + "the process that wants one fails at once on the name conflict. Test fixtures therefore start every container "
      + "and network through ReaperFreeContainers: no reaper, explicit disposal, forced removal of a resource whose "
      + "start failed, and readiness by a real round trip.",
    helpLinkUri: "https://github.com/whizbang-lib/whizbang/blob/develop/ai-docs/test-containers.md");

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [BuiltOutsideTheHelper];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(_onCompilationStart);
  }

  private static void _onCompilationStart(CompilationStartAnalysisContext context) {
    var builder = context.Compilation.GetTypeByMetadataName(BUILDER_INTERFACE);
    if (builder is null) {
      return;
    }
    context.RegisterOperationAction(operation => _analyzeInvocation(operation, builder), OperationKind.Invocation);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "WHIZ607:A type name is read outside the shared naming code", Justification = "A test-code analyzer, which does not reference the generator naming helpers; the builder is named only in the diagnostic message it reports (#2267)")]
  private static void _analyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol builder) {
    var invocation = (IInvocationOperation)context.Operation;
    var method = invocation.TargetMethod;
    if (method.Name != BUILD || !_isBuilder(method.ContainingType, builder)) {
      return;
    }
    context.ReportDiagnostic(Diagnostic.Create(
      BuiltOutsideTheHelper, invocation.Syntax.GetLocation(), method.ContainingType.Name));
  }

  private static bool _isBuilder(INamedTypeSymbol type, INamedTypeSymbol builder) =>
    SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, builder)
    || type.AllInterfaces.Any(implemented => SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, builder));
}
