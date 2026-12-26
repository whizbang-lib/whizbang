// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Whizbang.TestAnalyzers;

/// <summary>
/// WHIZ616: reports a test that waits on a container start in its own body without
/// <c>[ContainerStartTimeout]</c>, so its timeout may pass before the start can fail naming what it waited for.
/// </summary>
/// <remarks>
/// <para>
/// A container start is bounded by its own deadline (fifteen minutes); a test with no timeout of its own is bounded by
/// five. The first test to wait on a shared start (Azurite, Lowkey Vault) could therefore time out during a slow image
/// pull while the start carried on (#3309). <c>[ContainerStartTimeout(work)]</c> is the start's deadline plus the test's
/// own work, and must be the closest <c>[Timeout]</c> to the test: on the method, its class or the assembly.
/// </para>
/// <para>
/// What waits on a start is marked where it is written, with <c>[WaitsOnContainerStart]</c>
/// (<c>ReaperFreeContainers.StartAsync</c>, <c>SharedTestResource.GetAsync</c>), and followed through this project's own
/// code from there: calls, constructors, property and field reads (a lazy field's initializer), method groups, lambdas
/// and local functions, overrides, and implementations of this project's interfaces. The shared starts mean any one of
/// the tests may be the one that waits, so every test that can reach a start is reported, not only the first. Hooks,
/// test class constructors and data sources are not followed: TUnit runs them outside the test's timeout, and every hook
/// already outlasts its starts (<c>tests/DefaultHookTimeout.cs</c>). A helper in another assembly is followed only when
/// it carries the attribute itself.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.TestAnalyzers.Tests/ContainerStartTimeoutAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ContainerStartTimeoutAnalyzer : DiagnosticAnalyzer {

  /// <summary>WHIZ616: Error. A test that can wait on a container start may time out before the start does.</summary>
  /// <docs>operations/diagnostics/whiz616</docs>
  /// <tests>tests/Whizbang.TestAnalyzers.Tests/ContainerStartTimeoutAnalyzerTests.cs:ATestThatWaitsOnAStart_WithNoTimeoutOfItsOwn_ReportsWhiz616Async</tests>
  public static readonly DiagnosticDescriptor MayTimeOutBeforeTheStart = new(
    id: "WHIZ616",
    title: "A test that waits on a container start has no ContainerStartTimeout",
    messageFormat: "'{0}' waits on a container start ('{1}'), which may take longer than the test's timeout; give it "
      + "[ContainerStartTimeout(<its own work, in milliseconds>)], the start's deadline plus that work, so a start that "
      + "hangs fails naming what it waited for",
    category: "Whizbang.Testing",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "A container start has its own deadline and fails naming the image pull, create, start or readiness "
      + "check it was in. A test that waits on one under the default five-minute test timeout is reported only as "
      + "'timed out', while a shared start carries on for the tests after it. Any test that can reach a shared start "
      + "may be the one that waits for it.",
    helpLinkUri: "https://github.com/whizbang-lib/whizbang/blob/develop/ai-docs/test-containers.md",
    customTags: WellKnownDiagnosticTags.CompilationEnd);

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [MayTimeOutBeforeTheStart];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
  }
}
