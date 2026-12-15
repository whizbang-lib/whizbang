// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Generates a static registry for zero-reflection perspective runner lookup.
/// Replaces runtime reflection in PerspectiveWorker with compile-time code generation.
/// Discovers perspectives implementing IPerspectiveFor and generates GetRunner() and AddPerspectiveRunners() methods.
/// </summary>
[Generator]
public class PerspectiveRunnerRegistryGenerator : IIncrementalGenerator {
  private const string PERSPECTIVE_BASE_INTERFACE_NAME = "Whizbang.Core.Perspectives.IPerspectiveBase";
  private const string GLOBAL_PERSPECTIVE_FOR_INTERFACE_NAME = "Whizbang.Core.Perspectives.IGlobalPerspectiveFor";
  private const string XML_DOC_SUMMARY_OPEN_INDENTED = "  /// <summary>";
  private const string XML_DOC_SUMMARY_CLOSE_INDENTED = "  /// </summary>";

  /// <summary>
  /// Syntax predicate: admits a class with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <summary>
  /// Syntax predicate: admits a method declaration with at least one attribute.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsAttributedMethodCandidate(SyntaxNode node) =>
      node is MethodDeclarationSyntax { AttributeLists.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Reuse the same discovery logic as PerspectiveRunnerGenerator
    var perspectiveCandidates = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractPerspectiveInfo(ctx, ct)
    ).Where(static info => info is not null);

    // Collective events have no IPerspectiveFor — only a [CollectiveApplyFor] sink handler — so they're
    // absent from the perspective-derived event-type set. But they ARE persisted events the
    // PerspectiveWorker's __collective__ sink loads + polymorphically deserializes from the event store, so
    // they must appear in GetEventTypes(). Discover them from the [CollectiveApplyFor] handlers in THIS
    // compilation (the event type is the handler's first parameter, resolving to the — public — contracts
    // type even when it lives in a referenced assembly). Matches CollectiveApplyDiscoveryGenerator's
    // discovery, so the emitted typeof() references the same accessible types.
    var collectiveEventCandidates = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsAttributedMethodCandidate(node),
        transform: static (ctx, ct) => _extractCollectiveEventType(ctx, ct)
    ).Where(static t => t is not null);

    // Combine with compilation to get assembly name
    var compilationAndPerspectives = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName)
        .Combine(perspectiveCandidates.Collect())
        .Combine(collectiveEventCandidates.Collect());

    context.RegisterSourceOutput(
        compilationAndPerspectives,
        static (ctx, data) => {
          var compilationAssemblyName = data.Left.Left;
          var perspectives = data.Left.Right;
          var collectiveEventTypes = data.Right;
          _generatePerspectiveRunnerRegistry(ctx, compilationAssemblyName, perspectives!, collectiveEventTypes!);
        }
    );
  }

  /// <summary>
  /// For a collective-event handler the framework binds (<see cref="CollectiveApplyShape"/>), returns the fully-qualified type name of its first
  /// parameter (the collective event it applies). Returns null otherwise. The event type resolves through
  /// the semantic model, so it's correct even when the event lives in a referenced contracts assembly.
  /// </summary>
  private static string? _extractCollectiveEventType(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {
    var methodDecl = (MethodDeclarationSyntax)context.Node;
    // The bind guard shares the "not a [CollectiveApplyFor] method" exit: a method Roslyn cannot bind
    // exposes no attributes and no parameters, so it fails the same test without being dereferenced.
    // The same test CollectiveApplyDiscoveryGenerator applies (#1378): a method it rejects is never invoked, so
    // its first parameter is not an event the sink loads.
    if (context.SemanticModel.GetDeclaredSymbol(methodDecl, cancellationToken) is not IMethodSymbol methodSymbol
        || CollectiveApplyShape.BoundModel(methodSymbol) is null) {
      return null;
    }
    return TypeNameUtilities.FullyQualified(methodSymbol.Parameters[0].Type);
  }

  /// <summary>
  /// Extracts perspective information from a class declaration.
  /// Returns null if the class doesn't implement IPerspectiveFor&lt;TModel, TEvent&gt; or IGlobalPerspectiveFor&lt;TModel, TPartitionKey, TEvent&gt;.
  /// </summary>
  // S3776: Complexity from sequential interface discovery checks — generator needs to inspect multiple perspective interface variants
#pragma warning disable S3776
  private static PerspectiveRegistryInfo? _extractPerspectiveInfo(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {
#pragma warning restore S3776

    var classDeclaration = (ClassDeclarationSyntax)context.Node;
    var semanticModel = context.SemanticModel;

    var classSymbol = RoslynGuards.GetClassSymbolOrThrow(classDeclaration, semanticModel, cancellationToken);

    // Skip abstract classes
    if (classSymbol.IsAbstract) {
      return null;
    }

    // Look for IPerspectiveBase<TModel, TEvent1..50> interfaces (single-stream)
    // IPerspectiveBase is the unified marker extended by both IPerspectiveFor and IPerspectiveWithActionsFor
    var singleStreamInterfaces = classSymbol.AllInterfaces
        .Where(i => {
          var originalDef = TypeNameUtilities.Display(i.OriginalDefinition);
          // Match IPerspectiveBase<TModel, TEvent1, ...> with any number of event types (1-50)
          return originalDef.StartsWith(PERSPECTIVE_BASE_INTERFACE_NAME + "<TModel, TEvent", StringComparison.Ordinal)
                 && i.TypeArguments.Length >= 2;
        })
        .ToList();

    // Look for IGlobalPerspectiveFor<TModel, TPartitionKey, TEvent1..50> interfaces (multi-stream)
    var globalInterfaces = classSymbol.AllInterfaces
        .Where(i => {
          var originalDef = TypeNameUtilities.Display(i.OriginalDefinition);
          // Match IGlobalPerspectiveFor<TModel, TPartitionKey, TEvent1, ...> with any number of event types (1-50)
          return originalDef.StartsWith(GLOBAL_PERSPECTIVE_FOR_INTERFACE_NAME + "<TModel, TPartitionKey, TEvent", StringComparison.Ordinal)
                 && i.TypeArguments.Length >= 3;
        })
        .ToList();

    if (singleStreamInterfaces.Count == 0 && globalInterfaces.Count == 0) {
      return null;
    }

    // Extract model type (first type argument in both IPerspectiveFor and IGlobalPerspectiveFor)
    // At this point, at least one of singleStreamInterfaces or globalInterfaces has count > 0
    // (we returned null above if both were empty), so modelType is always assigned.
    var modelType = singleStreamInterfaces.Count > 0
        ? singleStreamInterfaces[0].TypeArguments[0]
        : globalInterfaces[0].TypeArguments[0];

    if (!_modelHasStreamIdAttribute(modelType)) {
      // Cannot generate runner without StreamId - skip silently
      return null;
    }

    var className = TypeNameUtilities.FullyQualified(classSymbol);
    var simpleName = TypeNameUtilities.GetSimpleName(classSymbol);
    var clrTypeName = TypeNameUtilities.BuildClrTypeName(classSymbol);

    // Extract event types in TWO formats:
    // 1. Runtime format ("FullName, AssemblyName") for PerspectiveRegistrationInfo.EventTypes string matching
    // 2. Code-gen format ("global::FullName") for typeof() in generated code
    // The runtime format matches TypeNameFormatter.Format() -- critical for _isEventWithoutPerspectives.
    var (eventTypes, eventTypesCodeGen) = _extractEventTypes(singleStreamInterfaces, globalInterfaces);

    ITypeSymbol[] appliedEvents = [
      .. singleStreamInterfaces.SelectMany(i => i.TypeArguments.Skip(1))
        .Concat(globalInterfaces.SelectMany(i => i.TypeArguments.Skip(2)))
        .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)
    ];

    return new PerspectiveRegistryInfo(
        ClassName: className,
        SimpleName: simpleName,
        ClrTypeName: clrTypeName,
        RunnerName: $"{simpleName.Replace(".", "")}Runner",
        ModelType: TypeNameUtilities.FullyQualified(modelType),
        EventTypes: [.. eventTypes.Distinct()],
        EventTypesCodeGen: [.. eventTypesCodeGen.Distinct()],
        AllowsMixed: _allowsMixedEphemeralAndSourced(classSymbol),
        AllowsMixedStreams: MixedStreamOptIn.AllowsStreams(classSymbol),
        MixedStreamPairs: _mixedStreamPairs(singleStreamInterfaces, globalInterfaces),
        UnconditionalPurges: _unconditionalPurges(classSymbol, singleStreamInterfaces, globalInterfaces),
        // #3013: a keyed perspective's rows are keyed by the stream and a row key, so it has no fold on read of one row.
        IsSingleStream: globalInterfaces.Count == 0 && KeyedModelDiscovery.KeyedModelsOf(classSymbol).Count == 0,
        KeepsNoRewindFloor: EphemeralConsumption.KeepsNoRewindFloor(classSymbol, appliedEvents)
    );
  }

  /// <summary>
  /// The events whose implementing Apply can only purge the row, in the stored names the runtime compares (#2314), by
  /// the runner's own terminal-purge rule (<see cref="PerspectiveRunnerGenerator.CanOnlyPurge"/>), or null when none can.
  /// Each event's Apply is the first interface member named Apply that takes it as its second parameter, as the runner
  /// dispatches it; an event no such member takes (an interface that applies it by another name) is never listed.
  /// </summary>
  private static EquatableArray<string>? _unconditionalPurges(
      INamedTypeSymbol classSymbol, List<INamedTypeSymbol> singleStreamInterfaces, List<INamedTypeSymbol> globalInterfaces) {
    var declared = classSymbol.AllInterfaces.SelectMany(static i => i.GetMembers("Apply").OfType<IMethodSymbol>()).ToList();
    string[] purges = [.. singleStreamInterfaces.SelectMany(i => i.TypeArguments.Skip(1))
      .Concat(globalInterfaces.SelectMany(i => i.TypeArguments.Skip(2)))
      .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)
      .Where(e => declared.FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.Parameters.Skip(1).Select(static p => p.Type).FirstOrDefault(), e)) is { } member
        && PerspectiveRunnerGenerator.CanOnlyPurge(classSymbol.FindImplementationForInterfaceMember(member) as IMethodSymbol))
      .Select(TypeNameUtilities.FormatTypeNameForRuntime)];
    return purges.Length == 0 ? null : purges;
  }

  /// <summary>
  /// Every (ephemeral, Sourced) pair the perspective applies, as the stored names the runtime compares (#2255), or null
  /// when it applies one kind only. Carried for every perspective that applies both, opted in or not: one without
  /// <c>Streams = MixedStreams.Allow</c> keeps its pairs refused for every read model.
  /// </summary>
  private static EquatableArray<string>? _mixedStreamPairs(
      List<INamedTypeSymbol> singleStreamInterfaces, List<INamedTypeSymbol> globalInterfaces) {
    var events = singleStreamInterfaces.SelectMany(i => i.TypeArguments.Skip(1))
      .Concat(globalInterfaces.SelectMany(i => i.TypeArguments.Skip(2)))
      .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default);
    string[] pairs = [.. MixedStreamOptIn.Pairs(events)
      .Select(p => $"new global::Whizbang.Core.Perspectives.MixedStreamPair(\"{TypeNameUtilities.FormatTypeNameForRuntime(p.Ephemeral)}\", \"{TypeNameUtilities.FormatTypeNameForRuntime(p.Durable)}\")")
      .Distinct()];
    return pairs.Length == 0 ? null : pairs;
  }

  /// <summary>
  /// True when the perspective carries <c>[DangerouslyAllowMixedEphemeralAndSourcedEvents]</c> (#2250), matched by the
  /// attribute's simple name as the ephemeral analyzer matches it, so the registry and WHIZ130 agree on which read models
  /// opted in. The registry is generated only for a compilation that binds the attribute.
  /// </summary>
  private static bool _allowsMixedEphemeralAndSourced(INamedTypeSymbol perspective) =>
    perspective.GetAttributes().Any(a => string.Equals(
      TypeNameUtilities.SimpleNameOrNull(a.AttributeClass), "DangerouslyAllowMixedEphemeralAndSourcedEventsAttribute", StringComparison.Ordinal));

  /// <summary>
  /// Checks if the model type has a property with the [StreamId] attribute.
  /// </summary>
  private static bool _modelHasStreamIdAttribute(ITypeSymbol modelType) {
    return modelType.GetMembers()
        .OfType<IPropertySymbol>()
        .Any(property => property.GetAttributes()
            .Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, "Whizbang.Core.StreamIdAttribute")));
  }

  /// <summary>
  /// Extracts event types from perspective interfaces in both runtime and code-gen formats.
  /// </summary>
  private static (List<string> EventTypes, List<string> EventTypesCodeGen) _extractEventTypes(
      List<INamedTypeSymbol> singleStreamInterfaces,
      List<INamedTypeSymbol> globalInterfaces) {
    var eventTypes = new List<string>();
    var eventTypesCodeGen = new List<string>();

    if (singleStreamInterfaces.Count > 0) {
      // IPerspectiveFor<TModel, TEvent1, TEvent2, ...> - events start at index 1
      // S3267: Inner loop with index arithmetic — LINQ SelectMany would be less clear
#pragma warning disable S3267
      foreach (var iface in singleStreamInterfaces) {
        for (var i = 1; i < iface.TypeArguments.Length; i++) {
          eventTypes.Add(TypeNameUtilities.FormatTypeNameForRuntime(iface.TypeArguments[i]));
          eventTypesCodeGen.Add(TypeNameUtilities.FullyQualified(iface.TypeArguments[i]));
        }
      }
#pragma warning restore S3267
    } else {
      // globalInterfaces.Count is guaranteed > 0 here (we returned null above if both were empty)
      // IGlobalPerspectiveFor<TModel, TPartitionKey, TEvent1, ...> - events start at index 2
      // S3267: Inner loop with index arithmetic — LINQ SelectMany would be less clear
#pragma warning disable S3267
      foreach (var iface in globalInterfaces) {
        for (var i = 2; i < iface.TypeArguments.Length; i++) {
          eventTypes.Add(TypeNameUtilities.FormatTypeNameForRuntime(iface.TypeArguments[i]));
          eventTypesCodeGen.Add(TypeNameUtilities.FullyQualified(iface.TypeArguments[i]));
        }
      }
#pragma warning restore S3267
    }

    return (eventTypes, eventTypesCodeGen);
  }

  /// <summary>
  /// Generates the static registry class with GetRunner() and AddPerspectiveRunners() methods.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerRegistryGeneratorTests.cs:Generator_WithDuplicateNames_EmitsCollisionErrorAsync</tests>
  private static void _generatePerspectiveRunnerRegistry(
      SourceProductionContext context,
      string? compilationAssemblyName,
      ImmutableArray<PerspectiveRegistryInfo> perspectives,
      ImmutableArray<string?> collectiveEventTypes) {

    if (perspectives.IsEmpty) {
      return;
    }

    // Check for name collisions before generating
    if (_reportNameCollisions(context, perspectives)) {
      return;
    }

    var assemblyName = compilationAssemblyName ?? "Whizbang.Core";
    var namespaceName = $"{assemblyName}.Generated";

    var source = new StringBuilder();

    _appendFileHeader(source, namespaceName);
    _appendRegistryClass(source, perspectives, collectiveEventTypes, assemblyName);
    _appendExtensionsClass(source, perspectives);
    _appendModuleInitializerClass(source, perspectives.Length, assemblyName);

    context.AddSource("PerspectiveRunnerRegistry.g.cs", source.ToString());

    // Report diagnostic
    context.ReportDiagnostic(Diagnostic.Create(
        DiagnosticDescriptors.PerspectiveRunnerRegistryGenerated,
        Location.None,
        perspectives.Length
    ));
  }

  /// <summary>
  /// Reports name collision diagnostics. Returns true if collisions found (should skip generation).
  /// </summary>
  private static bool _reportNameCollisions(SourceProductionContext context, ImmutableArray<PerspectiveRegistryInfo> perspectives) {
    var nameGroups = perspectives.GroupBy(p => p.SimpleName).Where(g => g.Count() > 1).ToList();
    if (nameGroups.Count == 0) {
      return false;
    }

    foreach (var group in nameGroups) {
      var classNames = string.Join(", ", group.Select(p => p.ClassName));
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.PerspectiveNameCollision,
          Location.None,
          group.Key,
          classNames
      ));
    }
    return true;
  }

  /// <summary>
  /// Appends file header with usings and namespace.
  /// </summary>
  private static void _appendFileHeader(StringBuilder source, string namespaceName) {
    source.AppendLine("// <auto-generated/>");
    source.AppendLine($"// Generated by {nameof(PerspectiveRunnerRegistryGenerator)} at {Whizbang.Generators.Shared.Utilities.TemplateUtilities.DeterministicBuildStamp}");
    source.AppendLine("// DO NOT EDIT - Changes will be overwritten");
    source.AppendLine("#nullable enable");
    source.AppendLine();
    source.AppendLine("using System;");
    source.AppendLine("using System.Collections.Generic;");
    source.AppendLine("using System.Runtime.CompilerServices;");
    source.AppendLine("using Microsoft.Extensions.DependencyInjection;");
    source.AppendLine("using Whizbang.Core.Messaging;");
    source.AppendLine("using Whizbang.Core.Perspectives;");
    source.AppendLine();
    source.AppendLine($"namespace {namespaceName};");
    source.AppendLine();
  }

  /// <summary>
  /// Appends the PerspectiveRunnerRegistry class with GetRunner, GetRegisteredPerspectives, and GetEventTypes.
  /// </summary>
  private static void _appendRegistryClass(StringBuilder source, ImmutableArray<PerspectiveRegistryInfo> perspectives, ImmutableArray<string?> collectiveEventTypes, string assemblyName) {
    source.AppendLine("/// <summary>");
    source.AppendLine($"/// Auto-generated registry for {perspectives.Length} perspective runner(s).");
    source.AppendLine("/// Provides zero-reflection lookup for PerspectiveWorker (AOT-compatible).");
    source.AppendLine("/// Implements IPerspectiveRunnerRegistry for dependency injection.");
    source.AppendLine("/// </summary>");
    source.AppendLine("public sealed class PerspectiveRunnerRegistry : IPerspectiveRunnerRegistry {");
    source.AppendLine();

    // GetRunner() method
    source.AppendLine(XML_DOC_SUMMARY_OPEN_INDENTED);
    source.AppendLine("  /// Gets a perspective runner by perspective type name (zero reflection).");
    source.AppendLine("  /// Returns null if no runner found for the given perspective name.");
    source.AppendLine(XML_DOC_SUMMARY_CLOSE_INDENTED);
    source.AppendLine("  /// <param name=\"perspectiveName\">CLR format type name (e.g., \"MyApp.Perspectives.OrderPerspective\" or \"MyApp.Parent+Nested\")</param>");
    source.AppendLine("  /// <param name=\"serviceProvider\">Service provider to resolve runner dependencies</param>");
    source.AppendLine("  /// <returns>IPerspectiveRunner instance or null if not found</returns>");
    source.AppendLine("  public IPerspectiveRunner? GetRunner(");
    source.AppendLine("      string perspectiveName,");
    source.AppendLine("      IServiceProvider serviceProvider) {");
    source.AppendLine();
    source.AppendLine("    return perspectiveName switch {");
    foreach (var perspective in perspectives.OrderBy(p => p.ClrTypeName, StringComparer.Ordinal)) {
      source.AppendLine($"      \"{perspective.ClrTypeName}\" => serviceProvider.GetRequiredService<{perspective.RunnerName}>(),");
    }
    source.AppendLine("      _ => null");
    source.AppendLine("    };");
    source.AppendLine("  }");
    source.AppendLine();

    // GetRegisteredPerspectives()
    source.AppendLine("  private static readonly PerspectiveRegistrationInfo[] _registeredPerspectives = [");
    foreach (var perspective in perspectives.OrderBy(p => p.ClrTypeName, StringComparer.Ordinal)) {
      var eventTypesArray = string.Join(", ", perspective.EventTypes.Select(e => $"\"{e}\""));
      source.AppendLine("    new PerspectiveRegistrationInfo(");
      source.AppendLine($"      \"{perspective.ClrTypeName}\",");
      source.AppendLine($"      \"{perspective.ClassName}\",");
      source.AppendLine($"      \"{perspective.ModelType}\",");
      source.AppendLine($"      [{eventTypesArray}]");
      source.AppendLine(_initializer(perspective, assemblyName));
    }
    source.AppendLine("  ];");
    source.AppendLine();
    source.AppendLine(XML_DOC_SUMMARY_OPEN_INDENTED);
    source.AppendLine("  /// Gets information about all registered perspectives (zero reflection).");
    source.AppendLine("  /// Useful for diagnostic messages when runner lookup fails.");
    source.AppendLine(XML_DOC_SUMMARY_CLOSE_INDENTED);
    source.AppendLine("  public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => _registeredPerspectives;");
    source.AppendLine();

    // GetEventTypes() — perspective event types PLUS collective events (which have no IPerspectiveFor but
    // are polymorphically deserialized by the __collective__ sink). Without the collective union, the sink
    // can't deserialize the event, its envelope set is empty, and the apply silently never runs.
    var allEventTypes = perspectives
        .SelectMany(p => p.EventTypesCodeGen)
        .Concat(collectiveEventTypes.Where(t => t is not null).Select(t => t!))
        .Distinct()
        .OrderBy(e => e, StringComparer.Ordinal)
        .ToList();

    source.AppendLine("  // All unique event types for IEventTypeProvider (lifecycle receptor polymorphic deserialization + collective sink)");
    source.AppendLine("  private static readonly Type[] _allEventTypes = [");
    foreach (var eventType in allEventTypes) {
      source.AppendLine($"    typeof({eventType}),");
    }
    source.AppendLine("  ];");
    source.AppendLine();
    source.AppendLine(XML_DOC_SUMMARY_OPEN_INDENTED);
    source.AppendLine("  /// Gets all unique event types across all perspectives.");
    source.AppendLine("  /// Used by PerspectiveWorker for lifecycle receptor invocation (AOT-compatible polymorphic deserialization).");
    source.AppendLine(XML_DOC_SUMMARY_CLOSE_INDENTED);
    source.AppendLine("  public IReadOnlyList<Type> GetEventTypes() => _allEventTypes;");
    source.AppendLine();

    // LifecycleStagesWithReceptors — empty by default (no lifecycle receptors in perspective runner registry).
    // The set would be populated by ReceptorDiscoveryGenerator if lifecycle receptors are registered.
    // For now, an empty set means PerspectiveWorker can skip all lifecycle invocations.
    source.AppendLine(XML_DOC_SUMMARY_OPEN_INDENTED);
    source.AppendLine("  /// Gets lifecycle stages with registered receptors. Empty means no lifecycle receptors.");
    source.AppendLine(XML_DOC_SUMMARY_CLOSE_INDENTED);
    source.AppendLine("  public IReadOnlySet<global::Whizbang.Core.Messaging.LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<global::Whizbang.Core.Messaging.LifecycleStage>();");
    source.AppendLine("}");
    source.AppendLine();
  }

  /// <summary>
  /// The close of one registration with its object initializer: the mixing opt-in (#2250), the stream allowance and the
  /// mixed pairs it applies (#2255), and the event types whose Apply can only purge (#2314), each only when set.
  /// </summary>
  private static string _initializer(PerspectiveRegistryInfo perspective, string assemblyName) {
    var members = new List<string>(6) {
      $"ServiceName = \"{assemblyName}\"",
    };
    if (perspective.AllowsMixed) {
      members.Add("AllowsMixedEphemeralAndSourced = true");
    }
    if (perspective.AllowsMixedStreams) {
      members.Add("MixedStreams = global::Whizbang.Core.Attributes.MixedStreams.Allow");
    }
    if (perspective.MixedStreamPairs is { } pairs) {
      members.Add($"MixedStreamPairs = [{string.Join(", ", pairs)}]");
    }
    if (perspective.UnconditionalPurges is { } purges) {
      members.Add($"UnconditionalPurgeEventTypes = [{string.Join(", ", purges.Select(static p => $"\"{p}\""))}]");
    }
    if (perspective.KeepsNoRewindFloor) {
      members.Add("KeepsNoRewindFloor = true");
    }
    return $"    ) {{ {string.Join(", ", members)} }},";
  }

  /// <summary>
  /// Appends the PerspectiveRunnerRegistryExtensions class with AddPerspectiveRunners.
  /// </summary>
  private static void _appendExtensionsClass(StringBuilder source, ImmutableArray<PerspectiveRegistryInfo> perspectives) {
    source.AppendLine("/// <summary>");
    source.AppendLine("/// Extension methods for registering perspective runners.");
    source.AppendLine("/// </summary>");
    source.AppendLine("public static class PerspectiveRunnerRegistryExtensions {");
    source.AppendLine(XML_DOC_SUMMARY_OPEN_INDENTED);
    source.AppendLine($"  /// Registers all {perspectives.Length} perspective runner(s) as scoped services.");
    source.AppendLine("  /// Also contributes PerspectiveRunnerRegistry to the IPerspectiveRunnerRegistry and IEventTypeProvider the host serves.");
    source.AppendLine("  /// Call this method in your service registration (e.g., Startup.cs or Program.cs).");
    source.AppendLine(XML_DOC_SUMMARY_CLOSE_INDENTED);
    source.AppendLine("  public static IServiceCollection AddPerspectiveRunners(");
    source.AppendLine("      this IServiceCollection services) {");
    source.AppendLine();
    source.AppendLine("    // The registry itself, resolved by its contribution (implements both IPerspectiveRunnerRegistry and IEventTypeProvider)");
    source.AppendLine("    services.AddSingleton<PerspectiveRunnerRegistry>();");
    // #2146, #2191: a contribution to the served registry and provider, never either service itself. Every perspective
    // assembly generates this registration, and a plain AddSingleton let the last assembly displace the others' event
    // types and runners. The one call contributes both.
    source.AppendLine("    // Contributes this assembly's runners and event types to the one IPerspectiveRunnerRegistry and");
    source.AppendLine("    // IEventTypeProvider the host serves (#2146, #2191)");
    source.AppendLine("    global::Whizbang.Core.Perspectives.PerspectiveRunnerRegistryServiceCollectionExtensions.AddPerspectiveRunnerRegistryContribution<PerspectiveRunnerRegistry>(services);");
    source.AppendLine();

    foreach (var perspective in perspectives.OrderBy(p => p.SimpleName, StringComparer.Ordinal)) {
      source.AppendLine($"    services.AddScoped<{perspective.ClassName}>();");
      source.AppendLine($"    services.AddScoped<{perspective.RunnerName}>();");
    }
    foreach (var modelType in perspectives.Select(static p => p.ModelType).Distinct(StringComparer.Ordinal).OrderBy(static m => m, StringComparer.Ordinal)) {
      source.AppendLine($"    global::Whizbang.Core.Perspectives.PerspectiveStoreServiceCollectionExtensions.TryAddPerspectiveStore<{modelType}>(services);");
    }
    _appendStreamModelRegistrations(source, perspectives);

    source.AppendLine();
    source.AppendLine("    // TURNKEY: Register shutdown service BEFORE workers (LIFO: stops AFTER workers)");
    source.AppendLine("    // Ensures graceful deregistration runs after all workers finish in-flight work. Hosted to start when the");
    source.AppendLine("    // schema-ready gate opens (#1991): an instance stopped before then is not deregistered, so a stop during");
    source.AppendLine("    // Preflight or Migrate runs nothing against instance tables that may not exist yet.");
    source.AppendLine("    global::Whizbang.Core.Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorkerAtSchemaReady<global::Whizbang.Core.Workers.WhizbangShutdownService>(services);");
    source.AppendLine();
    source.AppendLine("    // TURNKEY: Automatically register PerspectiveWorker as hosted service");
    source.AppendLine("    // This ensures perspectives are processed without requiring manual registration");
    // Singleton + hosted forward so the SAME instance is resolvable by type — the read-model
    // barrier waits on its StartupScanComplete.
    source.AppendLine("    global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<global::Whizbang.Core.Workers.PerspectiveWorker>(services);");
    // #2246: the set-based write's flush policy, registered with the worker it serves.
    source.AppendLine("    global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<global::Whizbang.Core.Perspectives.IApplyBatchStrategy, global::Whizbang.Core.Perspectives.FlushEveryBatchStrategy>(services);");
    // Hosted the way the core pipeline hosts it (#1636), so the two registrations deduplicate and the worker starts at
    // Accept commands, never with the host.
    source.AppendLine("    global::Whizbang.Core.Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorker(services, global::Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Whizbang.Core.Workers.PerspectiveWorker>(sp));");
    source.AppendLine();
    source.AppendLine("    return services;");
    source.AppendLine("  }");
    source.AppendLine("}");
    source.AppendLine();
  }

  /// <summary>
  /// The fold on read of each perspective keyed by a single stream (#2640): IStreamModel of its model, over its runner, so
  /// a receptor injects it with nothing to wire. A model a global perspective maintains is keyed by its partition, not a
  /// stream, and a model two perspectives maintain has two folds, neither of them the model's; neither gets one, and a
  /// request for one is WHIZ901. TryAdd, because every perspective assembly a host loads generates this registration.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveStreamModelRegistrationTests.cs</tests>
  private static void _appendStreamModelRegistrations(StringBuilder source, ImmutableArray<PerspectiveRegistryInfo> perspectives) {
    var foldable = perspectives
      .GroupBy(p => p.ModelType, StringComparer.Ordinal)
      .Where(g => g.Count() == 1 && g.First().IsSingleStream)
      .Select(g => g.First())
      .OrderBy(p => p.SimpleName, StringComparer.Ordinal)
      .ToList();
    if (foldable.Count == 0) {
      return;
    }
    source.AppendLine();
    source.AppendLine("    // The fold on read of each perspective keyed by a single stream (#2640)");
    foreach (var perspective in foldable) {
      source.AppendLine(
        "    global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions"
        + $".TryAddScoped<global::Whizbang.Core.Perspectives.IStreamModel<{perspective.ModelType}>>(services, "
        + $"sp => new global::Whizbang.Core.Perspectives.StreamModel<{perspective.ModelType}>("
        + $"global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<{perspective.RunnerName}>(sp), sp));");
    }
  }

  /// <summary>
  /// Appends the PerspectiveRunnerInitializer module initializer class.
  /// </summary>
  private static void _appendModuleInitializerClass(StringBuilder source, int perspectiveCount, string assemblyName) {
    source.AppendLine("/// <summary>");
    source.AppendLine($"/// Auto-generated module initializer for registering {perspectiveCount} perspective runner(s).");
    source.AppendLine("/// Runs at module load time and registers with PerspectiveRunnerCallbackRegistry (AOT-compatible).");
    source.AppendLine("/// For test assemblies where ModuleInitializers may not run reliably, call Initialize() explicitly.");
    source.AppendLine("/// </summary>");
    source.AppendLine("public static class PerspectiveRunnerInitializer {");
    source.AppendLine(XML_DOC_SUMMARY_OPEN_INDENTED);
    source.AppendLine("  /// Module initializer that registers the perspective runner registration callback.");
    source.AppendLine("  /// This runs automatically when the assembly is loaded (no reflection required).");
    source.AppendLine("  /// For test assemblies, you can call this method explicitly in test setup.");
    source.AppendLine(XML_DOC_SUMMARY_CLOSE_INDENTED);
    source.AppendLine("  [ModuleInitializer]");
    source.AppendLine("  public static void Initialize() {");
    source.AppendLine("    // Register callback with the library's registry");
    source.AppendLine("    // When .WithDriver.Postgres (or similar) is called, this callback will be invoked");
    source.AppendLine("    // Wrap in lambda because AddPerspectiveRunners returns IServiceCollection (fluent API)");
    // #2243: named by this assembly, so a host runs only its own service's runner registrations
    source.AppendLine($"    PerspectiveRunnerCallbackRegistry.RegisterCallback({ServiceAssemblyFactsGenerator.Literal(assemblyName)}, services => {{");
    source.AppendLine("      _ = PerspectiveRunnerRegistryExtensions.AddPerspectiveRunners(services);");
    source.AppendLine("    });");
    source.AppendLine("  }");
    source.AppendLine("}");
  }

}

/// <summary>
/// Registry information for a discovered perspective.
/// </summary>
/// <param name="ClassName">Fully qualified class name (with global:: prefix for code generation)</param>
/// <param name="SimpleName">Simple class name (e.g., "InventoryLevelsPerspective")</param>
/// <param name="ClrTypeName">CLR format type name for database storage (e.g., "Namespace.Parent+Child")</param>
/// <param name="RunnerName">Generated runner name (e.g., "InventoryLevelsPerspectiveRunner")</param>
/// <param name="ModelType">Fully qualified model type from IPerspectiveFor&lt;TModel, TEvent&gt;</param>
/// <param name="EventTypes">Runtime-format event types ("FullName, AssemblyName") for string matching in PerspectiveRegistrationInfo</param>
/// <param name="EventTypesCodeGen">Code-generation-format event types ("global::FullName") for typeof() in generated code</param>
/// <param name="AllowsMixed">Whether the perspective carries [DangerouslyAllowMixedEphemeralAndSourcedEvents] (#2250)</param>
/// <param name="AllowsMixedStreams">Whether that attribute sets Streams = MixedStreams.Allow (#2255)</param>
/// <param name="MixedStreamPairs">The generated MixedStreamPair constructions of the (ephemeral, Sourced) pairs it applies, or null (#2255)</param>
/// <param name="UnconditionalPurges">Runtime-format event types whose Apply can only purge the row, or null (#2314)</param>
/// <param name="IsSingleStream">Whether every interface the perspective implements keys its rows by one stream (#2640)</param>
internal sealed record PerspectiveRegistryInfo(
    string ClassName,
    string SimpleName,
    string ClrTypeName,
    string RunnerName,
    string ModelType,
    EquatableArray<string> EventTypes,
    EquatableArray<string> EventTypesCodeGen,
    bool AllowsMixed = false,
    bool AllowsMixedStreams = false,
    EquatableArray<string>? MixedStreamPairs = null,
    EquatableArray<string>? UnconditionalPurges = null,
    bool IsSingleStream = true,
    bool KeepsNoRewindFloor = false
);
