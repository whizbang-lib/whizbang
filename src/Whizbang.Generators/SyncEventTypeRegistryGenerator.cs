// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Incremental source generator that discovers [AwaitPerspectiveSync] attributes
/// and generates the TrackedEventTypeRegistry for perspective sync tracking.
/// </summary>
/// <remarks>
/// <para>
/// This generator scans all receptor classes for [AwaitPerspectiveSync] attributes,
/// extracts the EventTypes and PerspectiveType, and builds a registry mapping
/// event types to perspective names.
/// </para>
/// <para>
/// The generated registry enables cross-scope perspective synchronization by
/// letting the SyncTrackingEventStoreDecorator know which event types to track.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspective-sync#type-registry</docs>
/// <tests>tests/Whizbang.Generators.Tests/SyncEventTypeRegistryGeneratorTests.cs</tests>
[Generator]
public class SyncEventTypeRegistryGenerator : IIncrementalGenerator {
  private const string AWAIT_SYNC_ATTRIBUTE = "Whizbang.Core.Perspectives.Sync.AwaitPerspectiveSyncAttribute";
  private const string REGION_NAMESPACE = "NAMESPACE";
  private const string DEFAULT_NAMESPACE = "Whizbang.Core";
  private const string PERSPECTIVE_BASE_PREFIX = "Whizbang.Core.Perspectives.IPerspectiveBase<TModel, TEvent";
  private const string GLOBAL_PERSPECTIVE_PREFIX = "Whizbang.Core.Perspectives.IGlobalPerspectiveFor<TModel, TPartitionKey, TEvent";

  /// <summary>
  /// Syntax predicate: admits a class declaration with at least one attribute.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsAttributedClassCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { AttributeLists.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Discover classes with [AwaitPerspectiveSync] attribute
    var syncMappings = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsAttributedClassCandidate(node),
        transform: static (ctx, ct) => _extractSyncMappings(ctx, ct)
    ).Where(static mappings => mappings?.Length > 0);

    // Combine with compilation to get assembly name for namespace
    var compilationAndMappings = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName).Combine(syncMappings.Collect());

    context.RegisterSourceOutput(
        compilationAndMappings,
        static (ctx, data) => {
          var compilationAssemblyName = data.Left;
          var allMappings = data.Right;
          _generateSyncEventTypeRegistry(ctx, compilationAssemblyName, allMappings!);
        }
    );
  }

  /// <summary>
  /// Extracts event type to perspective mappings from [AwaitPerspectiveSync] attributes.
  /// Returns null if no [AwaitPerspectiveSync] attributes are found.
  /// </summary>
  private static EquatableArray<SyncTypeMapping>? _extractSyncMappings(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {

    var classDeclaration = (ClassDeclarationSyntax)context.Node;
    var semanticModel = context.SemanticModel;

    var classSymbol = RoslynGuards.GetClassSymbolOrThrow(classDeclaration, semanticModel, cancellationToken);

    var mappings = new List<SyncTypeMapping>();

    foreach (var attribute in classSymbol.GetAttributes()) {
      _extractMappingsFromAttribute(attribute, mappings);
    }

    return mappings.Count > 0 ? [.. mappings] : null;
  }

  /// <summary>
  /// Extracts sync type mappings from a single [AwaitPerspectiveSync] attribute.
  /// Skips attributes that are not [AwaitPerspectiveSync] or are malformed.
  /// </summary>
  private static void _extractMappingsFromAttribute(AttributeData attribute, List<SyncTypeMapping> mappings) {
    if (!TypeNameUtilities.IsNamed(attribute.AttributeClass, AWAIT_SYNC_ATTRIBUTE)) {
      return;
    }

    if (attribute.ConstructorArguments.Length == 0) {
      return;
    }

    if (attribute.ConstructorArguments[0].Value is not INamedTypeSymbol perspectiveTypeSymbol) {
      return;
    }

    var perspectiveType = TypeNameUtilities.BuildClrTypeName(perspectiveTypeSymbol);

    var eventTypesArg = attribute.NamedArguments.FirstOrDefault(na => na.Key == "EventTypes");
    var listed = eventTypesArg.Value.Kind == TypedConstantKind.Array && !eventTypesArg.Value.IsNull
      ? eventTypesArg.Value.Values
      : ImmutableArray<TypedConstant>.Empty;

    // #2640: no event types listed means the events the perspective applies. Registering none left nothing tracked, so
    // the wait found no pending event and returned at once, having waited for nothing.
    var eventTypes = listed.IsEmpty
      ? _appliedEventTypes(perspectiveTypeSymbol)
      : listed.Select(static c => c.Value).OfType<INamedTypeSymbol>();
    foreach (var eventTypeSymbol in eventTypes) {
      mappings.Add(new SyncTypeMapping(TypeNameUtilities.FullyQualified(eventTypeSymbol), perspectiveType));
    }
  }

  /// <summary>
  /// The event types <paramref name="perspective"/> applies through its perspective interfaces, the single-stream ones
  /// (IPerspectiveBase, events after the model) and the global ones (IGlobalPerspectiveFor, events after the model and
  /// the partition key); none for a type that is no perspective.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/SyncEventTypeRegistryGeneratorTests.cs:Generator_NoEventTypesListed_RegistersTheEventsThePerspectiveAppliesAsync</tests>
  private static IEnumerable<INamedTypeSymbol> _appliedEventTypes(INamedTypeSymbol perspective) =>
    perspective.AllInterfaces
      .SelectMany(static i => {
        var definition = TypeNameUtilities.Display(i.OriginalDefinition);
        if (definition.StartsWith(PERSPECTIVE_BASE_PREFIX, StringComparison.Ordinal)) {
          return i.TypeArguments.Skip(1);
        }
        return definition.StartsWith(GLOBAL_PERSPECTIVE_PREFIX, StringComparison.Ordinal) ? i.TypeArguments.Skip(2) : [];
      })
      .OfType<INamedTypeSymbol>()
      .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default);

  /// <summary>
  /// Generates the SyncEventTypeRegistry auto-registration code.
  /// </summary>
  private static void _generateSyncEventTypeRegistry(
      SourceProductionContext context,
      string? compilationAssemblyName,
      ImmutableArray<EquatableArray<SyncTypeMapping>> allMappings) {

    var assemblyName = compilationAssemblyName ?? DEFAULT_NAMESPACE;
    var namespaceName = $"{assemblyName}.Generated";

    // Flatten and group by event type
    var eventTypeToPerspectives = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

    foreach (var mappingArray in allMappings) {
      if (mappingArray is null) {
        continue;
      }

      foreach (var mapping in mappingArray) {
        if (!eventTypeToPerspectives.TryGetValue(mapping.EventType, out var perspectives)) {
          perspectives = new HashSet<string>(StringComparer.Ordinal);
          eventTypeToPerspectives[mapping.EventType] = perspectives;
        }
        perspectives.Add(mapping.PerspectiveType);
      }
    }

    // Load template
    var template = TemplateUtilities.GetEmbeddedTemplate(
        typeof(SyncEventTypeRegistryGenerator).Assembly,
        "SyncEventTypeRegistryTemplate.cs"
    );

    // Generate registration calls
    var registrationsCode = new StringBuilder();
    foreach (var kvp in eventTypeToPerspectives) {
      var eventType = kvp.Key;
      foreach (var perspectiveType in kvp.Value) {
        registrationsCode.AppendLine($"    global::Whizbang.Core.Perspectives.Sync.SyncEventTypeRegistrations.Register(typeof({eventType}), \"{perspectiveType}\");");
      }
    }

    // Replace template markers
    var result = template;
    result = TemplateUtilities.ReplaceHeaderRegion(typeof(SyncEventTypeRegistryGenerator).Assembly, result);
    result = TemplateUtilities.ReplaceRegion(result, REGION_NAMESPACE, $"namespace {namespaceName};");
    result = result.Replace("{{EVENT_TYPE_COUNT}}", eventTypeToPerspectives.Count.ToString(CultureInfo.InvariantCulture));
    result = result.Replace("{{PERSPECTIVE_COUNT}}", eventTypeToPerspectives.SelectMany(kv => kv.Value).Distinct().Count().ToString(CultureInfo.InvariantCulture));
    result = TemplateUtilities.ReplaceRegion(result, "EVENT_TYPE_REGISTRATIONS", registrationsCode.ToString());

    context.AddSource("SyncEventTypeRegistry.g.cs", result);
  }
}

/// <summary>
/// Value type containing a single event type to perspective mapping.
/// </summary>
/// <param name="EventType">Fully qualified event type name.</param>
/// <param name="PerspectiveType">Fully qualified perspective type name.</param>
internal sealed record SyncTypeMapping(
    string EventType,
    string PerspectiveType
);
