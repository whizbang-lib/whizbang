// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Whizbang.RepoAnalyzers;

/// <summary>WHIZ617: a stored or received type name becomes a type only through the shared resolver.</summary>
/// <remarks>
/// The JSON registry's lookups are reported, called or passed as a delegate, outside a type marked
/// <c>[TypeNameAuthority]</c>. When each caller looked names up its own way, a rename was understood by some of them.
/// </remarks>
/// <tests>tests/Whizbang.RepoAnalyzers.Tests/StoredTypeResolutionAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StoredTypeResolutionAnalyzer : DiagnosticAnalyzer {
  private const string REGISTRY = "Whizbang.Core.Serialization.JsonContextRegistry";
  private const string AUTHORITY_ATTRIBUTE = "TypeNameAuthorityAttribute";

  private static readonly ImmutableHashSet<string> _lookups =
    ImmutableHashSet.Create("GetTypeInfoByName", "TryGetTypeByName", "TryGetTypeByFullName", "TryGetNameByDiscriminator");

  /// <summary>WHIZ617: Error: a stored type name is resolved outside the shared resolver.</summary>
  /// <docs>operations/diagnostics/whiz617</docs>
  /// <tests>tests/Whizbang.RepoAnalyzers.Tests/StoredTypeResolutionAnalyzerTests.cs:ALookupOutsideTheResolver_IsReportedAsync</tests>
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
    context.RegisterCompilationStartAction(start => {
      if (start.Compilation.GetTypeByMetadataName(REGISTRY) is not { } registry) {
        return;
      }
      start.RegisterOperationAction(c => _report(c, ((IInvocationOperation)c.Operation).TargetMethod, registry), OperationKind.Invocation);
      start.RegisterOperationAction(c => _report(c, ((IMethodReferenceOperation)c.Operation).Method, registry), OperationKind.MethodReference);
    });
  }

  private static void _report(OperationAnalysisContext context, IMethodSymbol method, INamedTypeSymbol registry) {
    if (_lookups.Contains(method.Name)
        && SymbolEqualityComparer.Default.Equals(method.ContainingType, registry)
        && !_insideAuthority(context.ContainingSymbol.ContainingType)) {
      context.ReportDiagnostic(Diagnostic.Create(_rule, context.Operation.Syntax.GetLocation(), method.Name));
    }
  }

  private static bool _insideAuthority(INamedTypeSymbol? type) {
    for (; type is not null; type = type.ContainingType) {
      foreach (var attribute in type.GetAttributes()) {
        if (attribute.AttributeClass?.Name == AUTHORITY_ATTRIBUTE) {
          return true;
        }
      }
    }
    return false;
  }
}
