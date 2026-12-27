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
/// (<c>ReaperFreeContainers.StartAsync</c>), and followed through this project's own
/// code from there: calls, constructors, property and field reads (a lazy field's initializer), method groups, lambdas
/// and local functions, overrides, and implementations of this project's interfaces. The shared starts mean any one of
/// the tests may be the one that waits, so every test that can reach a start is reported, not only the first. Hooks,
/// test class constructors and data sources are not followed: TUnit runs them outside the test's timeout, and every hook
/// already outlasts its starts (<c>tests/DefaultHookTimeout.cs</c>). A helper in another assembly is followed only when
/// it carries the attribute itself. Tests inherited from another assembly (<c>[InheritsTests]</c> on a contract test
/// class) have no body to follow here, so a class whose override of one of their base's methods reaches a start is reported
/// itself, and the timeout goes on the class.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.TestAnalyzers.Tests/ContainerStartTimeoutAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ContainerStartTimeoutAnalyzer : DiagnosticAnalyzer {
  private const string WAITS_ATTRIBUTE = "Whizbang.Testing.Containers.WaitsOnContainerStartAttribute";
  private const string CONTAINER_TIMEOUT_ATTRIBUTE = "Whizbang.Testing.Containers.ContainerStartTimeoutAttribute";
  private const string TEST_ATTRIBUTE = "TUnit.Core.TestAttribute";
  private const string HOOK_ATTRIBUTE = "TUnit.Core.BeforeAttribute";
  private const string INHERITS_ATTRIBUTE = "TUnit.Core.InheritsTestsAttribute";
  private const string TIMEOUT_ATTRIBUTE = "TUnit.Core.TimeoutAttribute";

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
    context.RegisterCompilationStartAction(_onCompilationStart);
  }

  private static void _onCompilationStart(CompilationStartAnalysisContext context) {
    var compilation = context.Compilation;
    if (compilation.GetTypeByMetadataName(WAITS_ATTRIBUTE) is not { } waits
        || compilation.GetTypeByMetadataName(TEST_ATTRIBUTE) is not { } test) {
      return;
    }
    // The other TUnit attributes ship in the assembly TestAttribute does, and the container timeout beside the marker.
    var calls = new CallGraph(
      waits, test, compilation.GetTypeByMetadataName(HOOK_ATTRIBUTE)!, compilation.GetTypeByMetadataName(INHERITS_ATTRIBUTE)!, compilation.GetTypeByMetadataName(TIMEOUT_ATTRIBUTE)!,
      compilation.GetTypeByMetadataName(CONTAINER_TIMEOUT_ATTRIBUTE)!);
    context.RegisterOperationAction(calls.AddReference,
      OperationKind.Invocation, OperationKind.ObjectCreation, OperationKind.MethodReference,
      OperationKind.PropertyReference, OperationKind.FieldReference);
    context.RegisterSymbolAction(calls.AddMethod, SymbolKind.Method);
    context.RegisterSymbolAction(calls.AddClass, SymbolKind.NamedType);
    context.RegisterCompilationEndAction(calls.Report);
  }

  /// <summary>What this project's code reaches, kept from the reached member back to those that reach it.</summary>
  private sealed class CallGraph(
      INamedTypeSymbol waits, INamedTypeSymbol test, INamedTypeSymbol hook, INamedTypeSymbol inherits, INamedTypeSymbol timeout,
      INamedTypeSymbol containerTimeout) {
    private readonly ConcurrentDictionary<ISymbol, ConcurrentBag<ISymbol>> _reachedFrom = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ISymbol, bool> _starts = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentBag<IMethodSymbol> _tests = [];
    private readonly ConcurrentBag<INamedTypeSymbol> _inheriting = [];

    /// <summary>
    /// Records what one operation reaches. The containing symbol of an operation inside a lambda or a local function is
    /// the member that holds it, and of one in an initializer the field or property it initializes.
    /// </summary>
    public void AddReference(OperationAnalysisContext context) {
      switch (context.Operation) {
        case IInvocationOperation invocation:
          _add(invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod, context.ContainingSymbol);
          break;
        case IObjectCreationOperation creation:
          _add(creation.Constructor, context.ContainingSymbol);
          break;
        case IPropertyReferenceOperation property:
          _add(property.Property, context.ContainingSymbol);
          _add(property.Property.GetMethod, context.ContainingSymbol);
          _add(property.Property.SetMethod, context.ContainingSymbol);
          break;
        case var reference:
          _add(((IMemberReferenceOperation)reference).Member, context.ContainingSymbol);
          break;
      }
    }

    /// <summary>Records a test, and that calling what a method overrides or implements may call the method.</summary>
    public void AddMethod(SymbolAnalysisContext context) {
      var method = (IMethodSymbol)context.Symbol;
      if (method.GetAttributes().Any(attribute => _is(attribute.AttributeClass, test))) {
        _tests.Add(method);
      }
      _add(method, method.OverriddenMethod);
      // Only this project's interfaces: every start behind IAsyncDisposable or IHostedService would otherwise be reached
      // by every test that disposes or hosts anything.
      foreach (var member in method.ContainingType.AllInterfaces
          .Where(implemented => _isIn(implemented, context.Compilation))
          .SelectMany(implemented => implemented.GetMembers())
          .Where(member => SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member), method))) {
        _add(method, member);
      }
    }

    /// <summary>Records a class that runs the tests of its base.</summary>
    public void AddClass(SymbolAnalysisContext context) {
      var type = (INamedTypeSymbol)context.Symbol;
      if (type.GetAttributes().Any(attribute => _is(attribute.AttributeClass, inherits))) {
        _inheriting.Add(type);
      }
    }

    /// <summary>Follows every marked start back to the tests that can reach it and reports those a shorter timeout bounds.</summary>
    public void Report(CompilationAnalysisContext context) {
      var startOf = new Dictionary<ISymbol, ISymbol>(SymbolEqualityComparer.Default);
      var pending = new Queue<ISymbol>();
      foreach (var start in _starts.Keys.OrderBy(start => start.ToDisplayString(), StringComparer.Ordinal)) {
        startOf[start] = start;
        pending.Enqueue(start);
      }
      while (pending.Count > 0) {
        var reached = pending.Dequeue();
        if (!_reachedFrom.TryGetValue(reached, out var users)) {
          continue;
        }
        foreach (var user in users.Where(user => !startOf.ContainsKey(user)).Distinct(SymbolEqualityComparer.Default).ToArray()) {
          startOf[user] = startOf[reached];
          pending.Enqueue(user);
        }
      }
      foreach (var waiting in _tests.Where(method => startOf.ContainsKey(method)
          && !_outlastsAStart(method.GetAttributes().Concat(_classAttributes(method.ContainingType))))) {
        _report(context, waiting, startOf[waiting]);
      }
      foreach (var type in _inheriting.Where(type => !_outlastsAStart(_classAttributes(type)))) {
        var waiting = _withBaseTypes(type).Where(declaring => _isIn(declaring, context.Compilation))
          .SelectMany(declaring => declaring.GetMembers())
          .FirstOrDefault(member => startOf.ContainsKey(member) && _overridesAnotherAssembly(member, context.Compilation));
        if (waiting is not null) {
          _report(context, type, startOf[waiting]);
        }
      }
    }

    private static void _report(CompilationAnalysisContext context, ISymbol waiting, ISymbol start) =>
      context.ReportDiagnostic(Diagnostic.Create(
        MayTimeOutBeforeTheStart, waiting.Locations[0], waiting.Name,
        start.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));

    /// <summary>Whether a member's outermost overridden method is declared outside this project, where its callers cannot be read.</summary>
    private static bool _overridesAnotherAssembly(ISymbol member, Compilation project) {
      var declared = member as IMethodSymbol;
      while (declared?.OverriddenMethod is { } overridden) {
        declared = overridden;
      }
      return declared is not null && !_isIn(declared, project);
    }

    /// <summary>Whether a symbol is declared in the project being analyzed.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "WHIZ607:A type name is read outside the shared naming code", Justification = "A test-code analyzer, which does not reference the generator naming helpers; the assembly is only compared, never named (#2267)")]
    private static bool _isIn(ISymbol symbol, Compilation project) =>
      SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, project.Assembly);

    private void _add(ISymbol? reached, ISymbol? user) {
      if (reached is null || user is null) {
        return;
      }
      var definition = reached.OriginalDefinition;
      var attributes = definition.GetAttributes();
      // A setup hook has run before any test body that calls it again, so what it starts has started.
      if (attributes.Any(attribute => _is(attribute.AttributeClass, hook))) {
        return;
      }
      if (attributes.Any(attribute => _is(attribute.AttributeClass, waits))) {
        _ = _starts.TryAdd(definition, true);
      }
      _reachedFrom.GetOrAdd(definition, static _ => []).Add(user.OriginalDefinition);
    }

    /// <summary>The attributes of a class, its base classes and its assembly, closest first.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "WHIZ607:A type name is read outside the shared naming code", Justification = "A test-code analyzer, which does not reference the generator naming helpers; only the assembly's attributes are read (#2267)")]
    private static IEnumerable<AttributeData> _classAttributes(INamedTypeSymbol type) =>
      _withBaseTypes(type).SelectMany(declaring => declaring.GetAttributes()).Concat(type.ContainingAssembly.GetAttributes());

    /// <summary>Whether the closest timeout among <paramref name="attributes"/>, as TUnit resolves it, is a container start's.</summary>
    private bool _outlastsAStart(IEnumerable<AttributeData> attributes) {
      var closest = attributes.FirstOrDefault(attribute => _is(attribute.AttributeClass, timeout) || _is(attribute.AttributeClass, containerTimeout));
      return _is(closest?.AttributeClass, containerTimeout);
    }

    private static IEnumerable<INamedTypeSymbol> _withBaseTypes(INamedTypeSymbol type) {
      for (var current = type; current is not null; current = current.BaseType) {
        yield return current;
      }
    }

    private static bool _is(INamedTypeSymbol? attribute, INamedTypeSymbol expected) =>
      SymbolEqualityComparer.Default.Equals(attribute, expected);
  }
}
