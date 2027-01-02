// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Sagas;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithReceptor_GeneratesDispatcherAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithVoidReceptor_GeneratesDispatcherAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithMultipleReceptors_GeneratesAllRoutesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithPerspectiveButNoReceptor_DoesNotWarnAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_GeneratesDispatcherRegistrationsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithClassNoBaseList_SkipsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_ReportsDiscoveredReceptorsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithAbstractReceptor_GeneratesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithMultipleReceptorInterfaces_GeneratesForFirstAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithTypeInGlobalNamespace_HandlesCorrectlyAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_GeneratesReceptorDiscoveryDiagnosticsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithVoidReceptor_ReportsVoidResponseAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithClassWithoutReceptorInterface_SkipsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithTupleResponseType_SimplifiesInDiagnosticAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithArrayResponseType_SimplifiesInDiagnosticAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithNestedTupleResponseType_SimplifiesInDiagnosticAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_ZeroReceptors_WithPerspective_GeneratesEmptyDispatcherAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_ZeroReceptors_WithPerspective_GeneratesAddReceptorsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_ZeroReceptors_WithPerspective_GeneratedCodeCompilesAsync</tests>
/// Incremental source generator that discovers IReceptor implementations
/// and generates dispatcher registration code.
/// Also checks for IPerspectiveFor implementations to avoid false WHIZ002 warnings.
/// </summary>
[Generator]
public class ReceptorDiscoveryGenerator : IIncrementalGenerator {

  // Template and placeholder constants
  private const string TEMPLATE_SNIPPET_FILE = "DispatcherSnippets.cs";
  private const string PLACEHOLDER_RECEPTOR_INTERFACE = "__RECEPTOR_INTERFACE__";
  private const string PLACEHOLDER_SYNC_RECEPTOR_INTERFACE = "__SYNC_RECEPTOR_INTERFACE__";
  private const string PLACEHOLDER_MESSAGE_TYPE = "__MESSAGE_TYPE__";
  private const string PLACEHOLDER_RESPONSE_TYPE = "__RESPONSE_TYPE__";
  private const string PLACEHOLDER_RECEPTOR_CLASS = "__RECEPTOR_CLASS__";
  private const string PLACEHOLDER_RESOLVE_RECEPTOR = "__RESOLVE_RECEPTOR__";
  private const string PLACEHOLDER_RECEPTOR_SERVICE = "__RECEPTOR_SERVICE__";
  private const string VOID_RECEPTOR_SERVICE = PLACEHOLDER_RECEPTOR_INTERFACE + "<" + PLACEHOLDER_MESSAGE_TYPE + ">";
  private const string RESPONSE_RECEPTOR_SERVICE = PLACEHOLDER_RECEPTOR_INTERFACE + "<" + PLACEHOLDER_MESSAGE_TYPE + ", " + PLACEHOLDER_RESPONSE_TYPE + ">";
  private const string INDENT_6 = "      ";
  private const string INDENT_6_CLOSE_BRACE = "      }";
  private const string BOOL_TRUE_LITERAL = "true";
  private const string BOOL_FALSE_LITERAL = "false";
  // The id a cascade's copy is written under: the one the dispatcher gave, or the one it creates, derived inside a
  // handling (#2543). Generated code never mints a message id of its own.
  private const string MESSAGE_ID_FROM_EVENT_ID = "        var messageId = CascadeMessageIdFor(message, sourceEnvelope, eventId);";

  private const string PLACEHOLDER_INDEX = "__INDEX__";
  private const string PLACEHOLDER_RECEPTOR_NAME = "__RECEPTOR_NAME__";
  private const string PLACEHOLDER_MESSAGE_NAME = "__MESSAGE_NAME__";
  private const string PLACEHOLDER_RESPONSE_NAME = "__RESPONSE_NAME__";
  private const string PLACEHOLDER_SYNC_ATTRIBUTES = "__SYNC_ATTRIBUTES__";
  private const string PLACEHOLDER_SYNC_AWAIT_CODE = "__SYNC_AWAIT_CODE__";
  private const string PLACEHOLDER_HANDLER_COUNT = "__HANDLER_COUNT__";
  private const string PLACEHOLDER_IS_EXPLICIT = "__IS_EXPLICIT__";
  private const string PLACEHOLDER_FIRE_DURING_REPLAY = "__FIRE_DURING_REPLAY__";
  private const string PLACEHOLDER_IS_IDEMPOTENT = "__IS_IDEMPOTENT__";
  private const string PLACEHOLDER_IS_ONCE_ACROSS_SERVICES = "__IS_ONCE_ACROSS_SERVICES__";
  private const string PLACEHOLDER_RUN_ON_REPAIR = "__RUN_ON_REPAIR__";
  private const string PLACEHOLDER_DEFAULT_ROUTING = "__DEFAULT_ROUTING__";
  private const string PLACEHOLDER_RECEPTOR_INVOCATIONS = "__RECEPTOR_INVOCATIONS__";
  private const string REGION_NAMESPACE = "NAMESPACE";
  private const string PLACEHOLDER_RECEPTOR_COUNT = "{{RECEPTOR_COUNT}}";
  private const string DEFAULT_NAMESPACE = "Whizbang.Core";

  /// <summary>
  /// Custom SymbolDisplayFormat that includes nullable reference type modifiers.
  /// This preserves the '?' on nullable tuple elements like (List&lt;IEvent&gt;, FailedEvent?).
  /// </summary>
  private static readonly SymbolDisplayFormat _fullyQualifiedFormatWithNullability =
      SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
          SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

  /// <summary>
  /// Syntax predicate: admits a class with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Pipeline 1: Discover IReceptor implementations
    var receptorCandidates = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractReceptorInfo(ctx, ct)
    ).Where(static info => info is not null);

    // Pipeline 2: Check for IPerspectiveFor implementations (for WHIZ002 diagnostic)
    var perspectiveCandidates = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _hasPerspectiveInterface(ctx, ct)
    ).Where(static hasPerspective => hasPerspective);

    // Combine both pipelines to determine if any message handlers exist
    var combined = receptorCandidates.Collect()
        .Combine(perspectiveCandidates.Collect());

    // Combine with compilation to get assembly name for namespace
    // Pipeline 3: Synthesize the recovery receptors the SAGA generator will emit into this
    // assembly. Source generators never observe each other's output, so the three nested receptor
    // classes a [Saga] type gains do not exist in the compilation this generator reads — without
    // synthesis they are neither registered nor routed, and the framework-owned completion path
    // never runs (a saga dispatches every item, every item finishes, and it silently never
    // completes). The [Saga] attribute alone determines the receptors, so they can be described
    // without the symbols; see SagaRecoveryReceptorShapes.
    var sagaReceptors = context.SyntaxProvider
        .ForAttributeWithMetadataName(
            SagaEventShapes.SAGA_ATTRIBUTE,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, ct) => _extractSagaRecoveryReceptors(ctx, ct))
        .Where(static arr => !arr.IsDefaultOrEmpty)
        .SelectMany(static (arr, _) => arr);

    var genericSagaReceptors = context.SyntaxProvider
        .ForAttributeWithMetadataName(
            SagaEventShapes.SAGA_ATTRIBUTE_GENERIC,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, ct) => _extractSagaRecoveryReceptors(ctx, ct))
        .Where(static arr => !arr.IsDefaultOrEmpty)
        .SelectMany(static (arr, _) => arr);

    var allSagaReceptors = sagaReceptors.Collect()
        .Combine(genericSagaReceptors.Collect())
        .Select(static (pair, _) => pair.Left.AddRange(pair.Right));

    var receptorsAndPerspectives = combined.Combine(allSagaReceptors);

    // The facts the output reads from the compilation, projected to values before they meet the receptors: the
    // assembly name and the concrete subtypes of each polymorphic message type. Combining the compilation itself
    // would regenerate every receptor source on every edit, since every edit is a new compilation; the facts change
    // only when a receptor or the types it handles do.
    var compilationFacts = receptorsAndPerspectives
        .Select(static (data, _) => _allReceptors(data.Left.Left, data.Right))
        .Combine(context.CompilationProvider)
        .Select(static (data, _) => ReceptorCompilationFacts.From(data.Right, data.Left));

    // Generate registration code with awareness of both receptors and perspectives
    context.RegisterSourceOutput(
        receptorsAndPerspectives.Combine(compilationFacts),
        static (ctx, data) => {
          var facts = data.Right;
          var perspectives = data.Left.Left.Right;
          _generateDispatcherRegistrations(ctx, facts, _allReceptors(data.Left.Left.Left, data.Left.Right), perspectives);
        }
    );
  }

  /// <summary>
  /// The discovered receptors and the synthesized saga receptors together. Everything downstream (DI registration,
  /// dispatcher routing, the receptor registry) is driven off this one array.
  /// </summary>
  private static ImmutableArray<ReceptorInfo> _allReceptors(
      ImmutableArray<ReceptorInfo?> discovered, ImmutableArray<ReceptorInfo> synthesized) =>
    discovered
        .Where(static r => r is not null)
        .Select(static r => r!)
        .ToImmutableArray()
        .AddRange(synthesized);

  /// <summary>
  /// Describes the recovery receptors the saga generator will emit into a <c>[Saga]</c>-marked
  /// partial class, as <see cref="ReceptorInfo"/> entries this generator can register and route.
  /// Returns empty when the saga generates no service (<c>GenerateService = false</c> suppresses the
  /// receptors too, since they take that service as their dependency), or when the saga type could
  /// not carry generated public nested types.
  /// </summary>
  /// <docs>fundamentals/sagas/completion-orchestration</docs>
  private static ImmutableArray<ReceptorInfo> _extractSagaRecoveryReceptors(
      GeneratorAttributeSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {

    if (context.TargetSymbol is not INamedTypeSymbol sagaType || sagaType.IsGenericType) {
      return [];
    }

    // The generated registrations reference these types from generated public code, so every link in
    // the containment chain must be public.
    if (!_isPubliclyReachable(sagaType)) {
      return [];
    }

    // ForAttributeWithMetadataName only yields a context that carries at least one matching attribute.
    if (_suppressesGeneratedService(context.Attributes[0])) {
      return [];
    }

    var sagaFullyQualifiedName = TypeNameHelper.GetFullyQualifiedName(sagaType);

    var builder = ImmutableArray.CreateBuilder<ReceptorInfo>();
    foreach (var shape in SagaRecoveryReceptorShapes.All) {
      cancellationToken.ThrowIfCancellationRequested();

      string messageType;
      bool isPolymorphicMessageType;
      if (shape.SagaEventClassName is not null) {
        messageType = $"{sagaFullyQualifiedName}.{shape.SagaEventClassName}";
        isPolymorphicMessageType = false;
      } else {
        // A framework event is a real referenced type, so its polymorphism is read from the symbol rather than
        // assumed. The per-saga events are emitted `sealed`, so they are never polymorphic.
        var frameworkSymbol = context.SemanticModel.Compilation.GetTypeByMetadataName(shape.FrameworkMessageType!);
        if (frameworkSymbol is null) {
          continue;
        }
        messageType = TypeNameHelper.GetFullyQualifiedName(frameworkSymbol);
        isPolymorphicMessageType = _isPolymorphicType(frameworkSymbol);
      }

      builder.Add(new ReceptorInfo(
          ClassName: $"{sagaFullyQualifiedName}.{shape.ClassName}",
          MessageType: messageType,
          ResponseType: null,
          LifecycleStages: [shape.LifecycleStage],
          IsSync: false,
          DefaultRouting: null,
          SyncAttributes: null,
          HasTraceAttribute: false,
          IsMessageAnEvent: !shape.IsCommand,
          IsPolymorphicMessageType: isPolymorphicMessageType,
          HasFireDuringReplayAttribute: false,
          IsIdempotent: false));
    }

    return builder.ToImmutable();
  }

  /// <summary>
  /// True when the type and every type containing it are public, so generated public code can reference
  /// nested types emitted into it.
  /// </summary>
  private static bool _isPubliclyReachable(INamedTypeSymbol type) {
    for (var scope = type; scope is not null; scope = scope.ContainingType) {
      if (scope.DeclaredAccessibility != Accessibility.Public) {
        return false;
      }
    }
    return true;
  }

  /// <summary>
  /// True when the saga attribute sets <c>GenerateService = false</c>.
  /// </summary>
  private static bool _suppressesGeneratedService(AttributeData attribute) {
    foreach (var namedArgument in attribute.NamedArguments) {
      if (namedArgument.Key == SagaRecoveryReceptorShapes.GENERATE_SERVICE_ARGUMENT &&
          namedArgument.Value.Value is bool generateService && !generateService) {
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Extracts receptor information from a class declaration.
  /// Returns null if the class doesn't implement IReceptor or ISyncReceptor.
  /// Supports async receptors: IReceptor&lt;TMessage, TResponse&gt; and IReceptor&lt;TMessage&gt; (void).
  /// Supports sync receptors: ISyncReceptor&lt;TMessage, TResponse&gt; and ISyncReceptor&lt;TMessage&gt; (void).
  /// Enhanced in Phase 2 to extract [FireAt] attributes for lifecycle stage discovery.
  /// Enhanced in Phase 3 to extract [AwaitPerspectiveSync] attributes for perspective sync.
  /// </summary>
  private static ReceptorInfo? _extractReceptorInfo(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {

    var classDeclaration = (ClassDeclarationSyntax)context.Node;
    var semanticModel = context.SemanticModel;

    // Defensive guard: throws if Roslyn returns null (indicates compiler bug)
    // See RoslynGuards.cs for rationale - no branch created, eliminates coverage gap
    var classSymbol = RoslynGuards.GetClassSymbolOrThrow(classDeclaration, semanticModel, cancellationToken);

    // Skip generic open types (e.g., MyReceptor<T> where T is unbound)
    // These are used for runtime registration in tests but can't be routed at compile-time
    if (classSymbol.IsGenericType && classSymbol.TypeParameters.Length > 0) {
      return null;
    }

    // Extract lifecycle stages from [FireAt] attributes
    var lifecycleStages = _extractLifecycleStages(classSymbol);

    // Extract default routing from [DefaultRouting] attribute
    var defaultRouting = _extractDefaultRouting(classSymbol);

    // Extract perspective sync attributes from [AwaitPerspectiveSync] attributes
    var syncAttributes = _extractSyncAttributes(classSymbol);

    // Check for [WhizbangTrace] attribute
    var hasTraceAttribute = _hasWhizbangTraceAttribute(classSymbol);

    // Check for [FireDuringReplay] or [ReceptorIdempotent(AlwaysFire=true)] — determines
    // whether the receptor fires for already-processed events during Replay/Rebuild.
    var hasFireDuringReplayAttribute = _hasFireDuringReplayAttribute(classSymbol);

    // Check for [ReceptorIdempotent] regardless of AlwaysFire — determines whether the
    // receptor is declared safe to re-invoke for the same event id. Consulted by the
    // ReceptorInvoker double-fire guardrail.
    var isIdempotent = _hasReceptorIdempotentAttribute(classSymbol);

    // Try each receptor interface in order: async with response, async void, sync with response, sync void
    var interfaceCandidates = new[] {
      (Definition: StandardInterfaceNames.I_RECEPTOR_WITH_RESPONSE_GENERIC_DEFINITION, ArgCount: 2, IsSync: false),
      (Definition: StandardInterfaceNames.I_RECEPTOR_GENERIC_DEFINITION, ArgCount: 1, IsSync: false),
      (Definition: StandardInterfaceNames.I_SYNC_RECEPTOR_WITH_RESPONSE_GENERIC_DEFINITION, ArgCount: 2, IsSync: true),
      (Definition: StandardInterfaceNames.I_SYNC_RECEPTOR_GENERIC_DEFINITION, ArgCount: 1, IsSync: true),
    };

    foreach (var (definition, argCount, isSync) in interfaceCandidates) {
      var found = TypeNameHelper.FindInterfaceByOriginalDefinition(classSymbol, definition);
      if (found?.TypeArguments.Length != argCount) {
        continue;
      }

      var messageTypeSymbol = found.TypeArguments[0];
      var notInjectable = _likelyNotInjectableParameter(classSymbol);
      var longRunning = _longRunningDeclaration(classSymbol);
      // 2-arg interfaces have a response type; 1-arg are void receptors
#pragma warning disable RS0030 // local format keeps UseSpecialTypes and EscapeKeywordIdentifiers, which the shared FullyQualifiedWithNullability lacks
      var responseType = argCount == 2
          ? TypeNameUtilities.Display(found.TypeArguments[1], _fullyQualifiedFormatWithNullability)
          : null;
#pragma warning restore RS0030

      return new ReceptorInfo(
          ClassName: TypeNameHelper.GetFullyQualifiedName(classSymbol),
          MessageType: TypeNameHelper.GetFullyQualifiedName(messageTypeSymbol),
          ResponseType: responseType,
          LifecycleStages: lifecycleStages,
          IsSync: isSync,
          DefaultRouting: defaultRouting,
          SyncAttributes: syncAttributes,
          HasTraceAttribute: hasTraceAttribute,
          IsMessageAnEvent: _implementsIEvent(messageTypeSymbol),
          IsPolymorphicMessageType: _isPolymorphicType(messageTypeSymbol),
          HasFireDuringReplayAttribute: hasFireDuringReplayAttribute,
          IsIdempotent: isIdempotent,
          SuppressesRegistration: _suppressesRegistration(classSymbol),
          LikelyNotInjectableParameter: notInjectable?.Description,
          IsOnceAcrossServices: _hasReceptorOnceAcrossServicesAttribute(classSymbol),
          Priority: _receptorPriority(classSymbol),
          NotInjectableLocation: notInjectable?.Location,
          RunsOnRepair: _hasRunOnRepairAttribute(classSymbol),
          LongRunningTicks: longRunning.Ticks,
          LongRunningProblem: longRunning.Problem,
          LongRunningLocation: longRunning.Location
      );
    }

    // No receptor interface found
    return null;
  }

  /// <summary>
  /// Checks if a type symbol implements the IEvent interface.
  /// Used to determine if perspective sync should be generated for a receptor's message type.
  /// </summary>
  /// <param name="typeSymbol">The type symbol to check.</param>
  /// <returns>True if the type implements IEvent, false otherwise.</returns>
  private static bool _implementsIEvent(ITypeSymbol typeSymbol) {
    return TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_EVENT);
  }

  /// <summary>
  /// Returns true if the type is polymorphic — an interface or a non-sealed class —
  /// meaning concrete derived/implementing types should be expanded at compile time.
  /// </summary>
  private static bool _isPolymorphicType(ITypeSymbol type) =>
      type.TypeKind == TypeKind.Interface ||
      (type.TypeKind == TypeKind.Class && !type.IsSealed);

  /// <summary>
  /// Extracts lifecycle stages from [FireAt] attributes on a receptor class.
  /// Returns an array of fully qualified lifecycle stage enum names (e.g., "Whizbang.Core.LifecycleStage.PostPerspectiveDetached").
  /// Returns empty array if no [FireAt] attributes found (receptor will default to ImmediateDetached).
  /// Supports multiple [FireAt] attributes on a single receptor.
  /// </summary>
  private static string[] _extractLifecycleStages(INamedTypeSymbol classSymbol) {
    const string FIRE_AT_ATTRIBUTE = "Whizbang.Core.Messaging.FireAtAttribute";

    var stages = new System.Collections.Generic.List<string>();

    foreach (var attribute in classSymbol.GetAttributes()) {
      if (!TypeNameUtilities.IsNamed(attribute.AttributeClass, FIRE_AT_ATTRIBUTE)) {
        continue;
      }

      var stage = _qualifiedEnumArgument(attribute);
      if (stage is not null) {
        stages.Add(stage);
      }
    }

    return [.. stages];
  }

  /// <summary>
  /// The fully qualified enumeration member an attribute's first constructor argument names, as generated
  /// routing writes it (e.g. <c>global::Whizbang.Core.Messaging.LifecycleStage.PostPerspectiveDetached</c>).
  /// Returns null when the argument is missing, is not an enumeration value, or names no member — callers
  /// silently skip those instead of emitting garbage into the generated routing. Shared by
  /// <c>[FireAt]</c> and <c>[DefaultRouting]</c>.
  /// </summary>
  private static string? _qualifiedEnumArgument(AttributeData attribute) =>
    AttributeUtilities.FirstArgumentEnumMember(attribute) is { } member
      ? $"{TypeNameUtilities.FullyQualified(member.ContainingType)}.{member.Name}"
      : null;

  /// <summary>
  /// Extracts [AwaitPerspectiveSync] attributes from a receptor class.
  /// Returns an array of SyncAttributeInfo containing the extracted data.
  /// Returns null if no [AwaitPerspectiveSync] attributes are found.
  /// </summary>
  private static SyncAttributeInfo[]? _extractSyncAttributes(INamedTypeSymbol classSymbol) {
    const string AWAIT_SYNC_ATTRIBUTE = "Whizbang.Core.Perspectives.Sync.AwaitPerspectiveSyncAttribute";

    var syncAttributes = new System.Collections.Generic.List<SyncAttributeInfo>();

    foreach (var attribute in classSymbol.GetAttributes()) {
      if (!TypeNameUtilities.IsNamed(attribute.AttributeClass, AWAIT_SYNC_ATTRIBUTE)) {
        continue;
      }

      var syncInfo = _parseSingleSyncAttribute(attribute);
      if (syncInfo is not null) {
        syncAttributes.Add(syncInfo);
      }
    }

    return syncAttributes.Count > 0 ? [.. syncAttributes] : null;
  }

  private static SyncAttributeInfo? _parseSingleSyncAttribute(AttributeData attribute) {
    if (attribute.ConstructorArguments.Length == 0) {
      return null;
    }

    // An unresolvable type is still an INamedTypeSymbol (Roslyn supplies an error symbol), so the kind
    // alone does not prove the name exists. Reject error types the way the [FireAt] stage and the
    // [DefaultRouting] mode parsers do: skipping the attribute keeps the receptor registered at its
    // defaults and leaves the author with exactly one error, the one in their own file, instead of a
    // second CS0246 inside a generated file they cannot open (issue 743).
    var perspectiveTypeArg = attribute.ConstructorArguments[0];
    if (perspectiveTypeArg.Value is not INamedTypeSymbol { TypeKind: not TypeKind.Error } perspectiveTypeSymbol) {
      return null;
    }

    var perspectiveType = TypeNameUtilities.FullyQualified(perspectiveTypeSymbol);

    // Extract EventTypes from named argument (Type[]?)
    string[]? eventTypes = null;
    var eventTypesArg = attribute.NamedArguments.FirstOrDefault(na => na.Key == "EventTypes");
    if (eventTypesArg.Value.Kind == TypedConstantKind.Array && !eventTypesArg.Value.IsNull) {
      var eventTypesList = new System.Collections.Generic.List<string>();
      foreach (var typeConstant in eventTypesArg.Value.Values) {
        if (typeConstant.Value is INamedTypeSymbol { TypeKind: not TypeKind.Error } eventTypeSymbol) {
          eventTypesList.Add(TypeNameUtilities.FullyQualified(eventTypeSymbol));   // an unresolvable entry is dropped, never emitted
        }
      }
      if (eventTypesList.Count > 0) {
        eventTypes = [.. eventTypesList];
      }
    }

    // Extract TimeoutMs (int, defaults to -1 which means use DefaultTimeoutMs)
    var timeoutMs = -1;
    var timeoutArg = attribute.NamedArguments.FirstOrDefault(na => na.Key == "TimeoutMs");
    if (timeoutArg.Value.Value is int timeoutValue) {
      timeoutMs = timeoutValue;
    }

    // Extract FireBehavior (enum, defaults to 0 = FireOnSuccess)
    var fireBehavior = 0;
    var fireBehaviorArg = attribute.NamedArguments.FirstOrDefault(na => na.Key == "FireBehavior");
    if (fireBehaviorArg.Value.Value is int fireBehaviorValue) {
      fireBehavior = fireBehaviorValue;
    }

    return new SyncAttributeInfo(
        PerspectiveType: perspectiveType,
        EventTypes: eventTypes,
        TimeoutMs: timeoutMs,
        FireBehavior: fireBehavior
    );
  }

  /// <summary>
  /// Generates C# code for sync attributes array.
  /// Returns "null" if no sync attributes, otherwise returns the array initializer.
  /// </summary>
  private static string _generateSyncAttributesCode(EquatableArray<SyncAttributeInfo>? syncAttributes) {
    if (syncAttributes is null || syncAttributes.Length == 0) {
      return "null";
    }

    var sb = new StringBuilder();
    sb.Append("new global::Whizbang.Core.Messaging.ReceptorSyncAttributeInfo[] { ");
    for (int i = 0; i < syncAttributes.Length; i++) {
      _appendSyncAttributeEntry(sb, syncAttributes[i]);
      if (i < syncAttributes.Length - 1) {
        sb.Append(", ");
      }
    }
    sb.Append(" }");
    return sb.ToString();
  }

  /// <summary>Emits one <c>ReceptorSyncAttributeInfo(...)</c> constructor call — flattens
  /// PerspectiveType, EventTypes (null or Type[] literal), TimeoutMs, and the FireBehavior
  /// enum member mapping.</summary>
  private static void _appendSyncAttributeEntry(StringBuilder sb, SyncAttributeInfo attr) {
    sb.Append("new global::Whizbang.Core.Messaging.ReceptorSyncAttributeInfo(");
    sb.Append($"PerspectiveType: typeof({attr.PerspectiveType}), ");
    sb.Append("EventTypes: ");
    sb.Append(_formatEventTypesLiteral(attr.EventTypes));
    sb.Append(", ");
    sb.Append($"TimeoutMs: {attr.TimeoutMs}, ");
    sb.Append($"FireBehavior: {_mapSyncFireBehavior(attr.FireBehavior)})");
  }

  /// <summary>Renders the EventTypes array literal or the string <c>null</c>.</summary>
  private static string _formatEventTypesLiteral(EquatableArray<string>? eventTypes) {
    if (eventTypes is not { Length: > 0 }) {
      return "null";
    }
    var elements = string.Join(", ", eventTypes.Select(t => $"typeof({t})"));
    return $"new global::System.Type[] {{ {elements} }}";
  }

  /// <summary>Maps the integer FireBehavior enum value onto its fully-qualified member name.
  /// Unknown values fall through to FireOnSuccess (the declared default).</summary>
  private static string _mapSyncFireBehavior(int fireBehavior) => fireBehavior switch {
    0 => "global::Whizbang.Core.Perspectives.Sync.SyncFireBehavior.FireOnSuccess",
    1 => "global::Whizbang.Core.Perspectives.Sync.SyncFireBehavior.FireAlways",
    2 => "global::Whizbang.Core.Perspectives.Sync.SyncFireBehavior.FireOnEachEvent",
    _ => "global::Whizbang.Core.Perspectives.Sync.SyncFireBehavior.FireOnSuccess"
  };

  /// <summary>
  /// Extracts the [DefaultRouting] attribute value from a receptor class.
  /// Returns the fully qualified DispatchModes enum value (e.g., "global::Whizbang.Core.Dispatch.DispatchModes.Local")
  /// or null if no [DefaultRouting] attribute is found.
  /// </summary>
  private static string? _extractDefaultRouting(INamedTypeSymbol classSymbol) {
    const string DEFAULT_ROUTING_ATTRIBUTE = "Whizbang.Core.Dispatch.DefaultRoutingAttribute";

    foreach (var attribute in classSymbol.GetAttributes()) {
      if (TypeNameUtilities.IsNamed(attribute.AttributeClass, DEFAULT_ROUTING_ATTRIBUTE)) {
        return _qualifiedEnumArgument(attribute);
      }
    }

    return null;
  }

  /// <summary>
  /// Checks if a class symbol has the [WhizbangTrace] attribute.
  /// Returns true if the attribute is present, false otherwise.
  /// Used to determine if tracing code should be generated for a receptor.
  /// </summary>
  private static bool _hasWhizbangTraceAttribute(INamedTypeSymbol classSymbol) {
    const string WHIZBANG_TRACE_ATTRIBUTE = "Whizbang.Core.Tracing.WhizbangTraceAttribute";

    foreach (var attribute in classSymbol.GetAttributes()) {
      if (TypeNameUtilities.IsNamed(attribute.AttributeClass, WHIZBANG_TRACE_ATTRIBUTE)) {
        return true;
      }
    }

    return false;
  }

  /// <summary>
  /// Returns true when the receptor is decorated with <c>[ReceptorIdempotent(AlwaysFire = true)]</c>
  /// or the legacy <c>[FireDuringReplay]</c> — both mean "fire for every replayed event,
  /// including already-processed ones". Used to stamp the AlwaysFireOnReplay flag on
  /// ReceptorInfo so the invoker can branch without runtime reflection.
  /// </summary>
  /// <summary>
  /// Returns true when the receptor declares that its owner constructs it by hand, via
  /// <c>[SuppressReceptorRegistration]</c>.
  /// </summary>
  /// <remarks>
  /// Only DI REGISTRATION is suppressed. The receptor is still discovered and still routed — the
  /// attribute says "I own this one's lifetime", not "ignore this type". The distinction matters
  /// because such a receptor's constructor takes arguments the container cannot supply (a callback,
  /// a value chosen at runtime, state owned by the caller), and registering it anyway leaves an
  /// un-constructible descriptor. Under container validation ONE of those aborts construction of
  /// the entire service provider, not merely that receptor.
  /// </remarks>
  /// <summary>
  /// Returns <c>"name|type"</c> for the first constructor parameter dependency injection is unlikely
  /// to supply, or <c>null</c> when the constructor looks resolvable.
  /// </summary>
  /// <remarks>
  /// This is a HEURISTIC and cannot be anything else. A generator has no view of what an application
  /// registers, so it cannot distinguish <c>Action&lt;T&gt;</c> from <c>ILogger&lt;T&gt;</c> by
  /// constructibility — only by shape. Delegates and bare primitives are the shapes essentially never
  /// registered in a container, and they are what a hand-constructed receptor takes. Everything else
  /// is left alone, because guessing more aggressively would warn on legitimate code and train people
  /// to ignore the warning.
  /// </remarks>
  private static (string Description, Location? Location)? _likelyNotInjectableParameter(INamedTypeSymbol classSymbol) {
    // Widest accessible constructor is the one the container would choose.
    IMethodSymbol? candidate = null;
    foreach (var ctor in classSymbol.InstanceConstructors) {
      if (ctor.DeclaredAccessibility == Accessibility.Private || ctor.IsStatic) {
        continue;
      }
      if (candidate is null || ctor.Parameters.Length > candidate.Parameters.Length) {
        candidate = ctor;
      }
    }

    if (candidate is null) {
      return null;
    }

    foreach (var parameter in candidate.Parameters) {
      // A parameter with a default value is not a hazard: the container can omit it.
      if (parameter.HasExplicitDefaultValue) {
        continue;
      }

      var type = parameter.Type;
      var isDelegate = type.TypeKind == TypeKind.Delegate;
      var isBarePrimitive = type.SpecialType is SpecialType.System_String
          or SpecialType.System_Boolean
          or SpecialType.System_Int32
          or SpecialType.System_Int64
          or SpecialType.System_Double
          or SpecialType.System_Decimal;

      if (isDelegate || isBarePrimitive) {
        return (parameter.Name + "|" + TypeNameUtilities.Display(type), parameter.Locations.FirstOrDefault());
      }
    }

    return null;
  }

  private static bool _suppressesRegistration(INamedTypeSymbol classSymbol) {
    const string SUPPRESS_REGISTRATION_ATTRIBUTE = "Whizbang.Core.SuppressReceptorRegistrationAttribute";

    foreach (var attribute in classSymbol.GetAttributes()) {
      if (TypeNameUtilities.IsNamed(attribute.AttributeClass, SUPPRESS_REGISTRATION_ATTRIBUTE)) {
        return true;
      }
    }

    return false;
  }

  private static bool _hasFireDuringReplayAttribute(INamedTypeSymbol classSymbol) {
    const string FIRE_DURING_REPLAY_ATTRIBUTE = "Whizbang.Core.Messaging.FireDuringReplayAttribute";
    const string RECEPTOR_IDEMPOTENT_ATTRIBUTE = "Whizbang.Core.Messaging.ReceptorIdempotentAttribute";

    foreach (var attribute in classSymbol.GetAttributes()) {
      if (TypeNameUtilities.IsNamed(attribute.AttributeClass, FIRE_DURING_REPLAY_ATTRIBUTE)) {
        return true;
      }
      if (TypeNameUtilities.IsNamed(attribute.AttributeClass, RECEPTOR_IDEMPOTENT_ATTRIBUTE)) {
        // Treat [ReceptorIdempotent] as replay-safe only when AlwaysFire = true. AlwaysFire is the
        // attribute's only settable member (pinned by a test), and a named argument naming anything
        // else does not bind and never reaches here, so every named argument is AlwaysFire; a value
        // of the wrong type is not true.
        foreach (var arg in attribute.NamedArguments) {
          if (arg.Value.Value is true) {
            return true;
          }
        }
      }
    }

    return false;
  }

  /// <summary>
  /// Returns true when the receptor is decorated with <c>[ReceptorOnceAcrossServices]</c>: it runs once
  /// for a message across every service, so a prior invocation recorded by any service stops it.
  /// </summary>
  /// <summary>
  /// The receptor's <c>[ReceptorPriority]</c> value, or the middle default when it declares none (#1412).
  /// </summary>
  private static int _receptorPriority(INamedTypeSymbol classSymbol) {
    const string RECEPTOR_PRIORITY_ATTRIBUTE = "Whizbang.Core.Messaging.ReceptorPriorityAttribute";
    var attribute = classSymbol.GetAttributes().FirstOrDefault(a => TypeNameUtilities.IsNamed(a.AttributeClass, RECEPTOR_PRIORITY_ATTRIBUTE));
    return attribute?.ConstructorArguments is [{ Value: int priority }] ? priority : ReceptorInfo.DEFAULT_PRIORITY;
  }

  /// <summary>
  /// Reads the receptor's <c>[LongRunning]</c> (#3427): the maximum of a valid inline declaration in ticks, or what is
  /// wrong with it and where it is written. A receptor that declares none gets neither.
  /// </summary>
  /// <docs>fundamentals/receptors/long-running-receptors</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorLongRunningTests.cs</tests>
  private static (long? Ticks, string? Problem, Location? Location) _longRunningDeclaration(INamedTypeSymbol classSymbol) {
    const string LONG_RUNNING_ATTRIBUTE = "Whizbang.Core.Messaging.LongRunningAttribute";
    const int EXECUTION_INLINE = 0;
    var attribute = classSymbol.GetAttributes().FirstOrDefault(a => TypeNameUtilities.IsNamed(a.AttributeClass, LONG_RUNNING_ATTRIBUTE));
    if (attribute is null) {
      return (null, null, null);
    }
    // A receptor is discovered from its declaration, so its attributes are written in source
    var location = attribute.ApplicationSyntaxReference!.GetSyntax().GetLocation();
    if (attribute.ConstructorArguments is not [{ Value: EXECUTION_INLINE }]) {
      return (null, "its execution mode is not one this version of the generator knows; use LongRunningExecution.Inline", location);
    }
    if (attribute.NamedArguments.FirstOrDefault(a => a.Key == "MaxDuration").Value.Value is not string maxDuration) {
      return (null, "LongRunningExecution.Inline requires MaxDuration, for example MaxDuration = \"02:00:00\"", location);
    }
    if (!TimeSpan.TryParse(maxDuration, CultureInfo.InvariantCulture, out var span) || span <= TimeSpan.Zero) {
      return (null, "MaxDuration '" + maxDuration + "' is not a positive TimeSpan (for example \"02:00:00\"); a maximum cannot be zero, negative or left out", location);
    }
    return (span.Ticks, null, null);
  }

  // #2273: [RunOnRepair] opts the receptor in to repaired events this service can prove it never handled.
  private static bool _hasRunOnRepairAttribute(INamedTypeSymbol classSymbol) {
    const string RUN_ON_REPAIR_ATTRIBUTE = "Whizbang.Core.Messaging.RunOnRepairAttribute";
    return classSymbol.GetAttributes().Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, RUN_ON_REPAIR_ATTRIBUTE));
  }

  private static bool _hasReceptorOnceAcrossServicesAttribute(INamedTypeSymbol classSymbol) {
    const string RECEPTOR_ONCE_ACROSS_SERVICES_ATTRIBUTE = "Whizbang.Core.Messaging.ReceptorOnceAcrossServicesAttribute";
    return classSymbol.GetAttributes().Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, RECEPTOR_ONCE_ACROSS_SERVICES_ATTRIBUTE));
  }

  /// <summary>
  /// Returns true when the receptor is decorated with <c>[ReceptorIdempotent]</c> —
  /// regardless of the <c>AlwaysFire</c> value. Used by the double-fire guardrail in
  /// <see cref="Whizbang.Core.Messaging.ReceptorInvoker"/> to let legitimately idempotent
  /// receptors re-fire even when a prior invocation is recorded on the envelope.
  /// </summary>
  private static bool _hasReceptorIdempotentAttribute(INamedTypeSymbol classSymbol) {
    const string RECEPTOR_IDEMPOTENT_ATTRIBUTE = "Whizbang.Core.Messaging.ReceptorIdempotentAttribute";

    foreach (var attribute in classSymbol.GetAttributes()) {
      if (TypeNameUtilities.IsNamed(attribute.AttributeClass, RECEPTOR_IDEMPOTENT_ATTRIBUTE)) {
        return true;
      }
    }

    return false;
  }

  /// <summary>
  /// The two spellings of the <c>Routed&lt;T&gt;</c> wrapper prefix, most-qualified first, so a name
  /// carrying the global:: alias is matched on that spelling rather than on the bare one.
  /// </summary>
  private static readonly string[] _routedPrefixes = [
    "global::Whizbang.Core.Dispatch.Routed<",
    "Whizbang.Core.Dispatch.Routed<"
  ];

  /// <summary>
  /// Unwraps Routed&lt;T&gt; wrapper type names from string representation.
  /// Handles patterns like "global::Whizbang.Core.Dispatch.Routed&lt;global::MyApp.MyEvent&gt;".
  /// Returns null for RoutedNone types, the inner type for Routed&lt;T&gt;, or the original for non-Routed types.
  /// </summary>
  /// <param name="typeName">The fully qualified type name to unwrap.</param>
  /// <returns>The unwrapped type name, or null for RoutedNone.</returns>
  private static string? _unwrapRoutedTypeString(string typeName) {
    // Check for RoutedNone - skip in cascade
    if (typeName.Contains("RoutedNone")) {
      return null;
    }

    // Check for Routed<T> pattern - extract inner type.
    // Callers pass fully-qualified names, so the global:: spelling is the one that arrives; the bare
    // spelling is kept for any caller that hands over a display name instead. Both strip the prefix
    // and the trailing '>', so they share one body rather than each having an arm of its own.
    foreach (var routedPrefix in _routedPrefixes) {
      if (typeName.StartsWith(routedPrefix, StringComparison.Ordinal)) {
        // Extract inner type: remove prefix and trailing >
        return typeName.Substring(routedPrefix.Length, typeName.Length - routedPrefix.Length - 1);
      }
    }

    // Not a Routed wrapper - return as-is
    return typeName;
  }

  /// <summary>
  /// Strips the trailing '?' nullable annotation from a type name.
  /// This is necessary because typeof() cannot be used with nullable reference types (CS8639).
  /// </summary>
  /// <param name="typeName">The type name that may have a trailing '?'.</param>
  /// <returns>The type name without the trailing '?'.</returns>
  private static string _stripNullableAnnotation(string typeName) {
    return typeName.EndsWith("?", StringComparison.Ordinal)
      ? typeName[..^1]
      : typeName;
  }

  /// <summary>
  /// Determines if a type name is a Whizbang interface type (IEvent, ICommand, IMessage).
  /// These interfaces require pattern matching (message is IEvent) instead of exact type matching
  /// (messageType == typeof(IEvent)) because concrete types implement these interfaces.
  /// </summary>
  /// <param name="typeName">The fully qualified type name.</param>
  /// <returns>True if the type is a Whizbang interface, false otherwise.</returns>
  private static bool _isWhizbangInterface(string typeName) {
    return typeName == "global::Whizbang.Core.IEvent" ||
           typeName == "global::Whizbang.Core.ICommand" ||
           typeName == "global::Whizbang.Core.IMessage" ||
           typeName == "global::Whizbang.Core.Messaging.IEvent" ||
           typeName == "global::Whizbang.Core.Messaging.ICommand" ||
           typeName == "global::Whizbang.Core.Messaging.IMessage";
  }

  /// <summary>
  /// Extracts the element type from a generic collection type string.
  /// Handles List&lt;T&gt;, IList&lt;T&gt;, IEnumerable&lt;T&gt;, ICollection&lt;T&gt;, IReadOnlyList&lt;T&gt;, etc.
  /// </summary>
  /// <param name="typeName">The type name that may be a generic collection.</param>
  /// <returns>The element type if it's a recognized collection, or null if not a collection.</returns>
  private static string? _extractCollectionElementType(string typeName) {
    // Collection type prefixes to check (fully qualified and simple names)
    string[] collectionPrefixes = [
      "global::System.Collections.Generic.List<",
      "global::System.Collections.Generic.IList<",
      "global::System.Collections.Generic.IEnumerable<",
      "global::System.Collections.Generic.ICollection<",
      "global::System.Collections.Generic.IReadOnlyList<",
      "global::System.Collections.Generic.IReadOnlyCollection<",
      "System.Collections.Generic.List<",
      "System.Collections.Generic.IList<",
      "System.Collections.Generic.IEnumerable<",
      "System.Collections.Generic.ICollection<",
      "System.Collections.Generic.IReadOnlyList<",
      "System.Collections.Generic.IReadOnlyCollection<",
      "List<",
      "IList<",
      "IEnumerable<",
      "ICollection<",
      "IReadOnlyList<",
      "IReadOnlyCollection<"
    ];

    var matchedPrefix = collectionPrefixes
        .FirstOrDefault(prefix => typeName.StartsWith(prefix, StringComparison.Ordinal) && typeName.EndsWith(">", StringComparison.Ordinal));

    // Extract inner type: remove prefix and trailing >
    return matchedPrefix is not null
        ? typeName.Substring(matchedPrefix.Length, typeName.Length - matchedPrefix.Length - 1)
        : null;
  }

  /// <summary>
  /// Extracts unique event types from receptor response types for outbox cascade generation.
  /// Handles simple event types, tuples (extracts all event elements), arrays (extracts element type),
  /// and generic collections like List&lt;T&gt; (extracts element type).
  /// Also unwraps Routed&lt;T&gt; wrappers to extract inner types.
  /// Returns fully qualified type names for AOT-compatible type-switch generation.
  /// </summary>
  /// <param name="receptors">The collection of discovered receptors.</param>
  /// <returns>Unique set of fully qualified event type names.</returns>
  /// <docs>fundamentals/dispatcher/message-cascade#auto-cascade-to-outbox</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithEventReturningReceptor_GeneratesCascadeToOutboxAsync</tests>
  private static HashSet<string> _extractUniqueEventTypes(ImmutableArray<ReceptorInfo> receptors) {
    var eventTypes = new HashSet<string>(StringComparer.Ordinal);

    // S3267: Loop has side effects (mutating eventTypes set via helper method) — LINQ not appropriate
#pragma warning disable S3267
    foreach (var receptor in receptors) {
      // Skip void receptors (no response type to cascade)
      if (receptor.IsVoid || string.IsNullOrEmpty(receptor.ResponseType)) {
        continue;
      }

      _extractEventTypesFromResponseType(receptor.ResponseType!, eventTypes);
    }
#pragma warning restore S3267

    return eventTypes;
  }

  /// <summary>
  /// Extracts event types from a single response type string and adds them to the set.
  /// Handles tuples, arrays, collections, and simple types.
  /// </summary>
  private static void _extractEventTypesFromResponseType(string responseType, HashSet<string> eventTypes) {
    // Handle tuple types: (Type1, Type2, ...) - extract all elements
    if (responseType.StartsWith("(", StringComparison.Ordinal) && responseType.EndsWith(")", StringComparison.Ordinal)) {
      _extractEventTypesFromTuple(responseType, eventTypes);
      return;
    }

    // Handle array types: Type[] - extract element type
    if (responseType.EndsWith("[]", StringComparison.Ordinal)) {
      var elementType = responseType[..^2];
      _addUnwrappedEventType(elementType, eventTypes);
      return;
    }

    // Check if it's a generic collection like List<T> (not in a tuple)
    var collectionElementType = _extractCollectionElementType(responseType);
    if (collectionElementType is not null) {
      _addUnwrappedEventType(collectionElementType, eventTypes);
      return;
    }

    // Simple type - unwrap Routed<T> if present
    _addUnwrappedEventType(responseType, eventTypes);
  }

  /// <summary>
  /// Extracts event types from all elements of a tuple response type.
  /// </summary>
  private static void _extractEventTypesFromTuple(string tupleType, HashSet<string> eventTypes) {
    var tupleElements = _extractTupleElements(tupleType);
    foreach (var element in tupleElements) {
      var unwrappedElement = _unwrapRoutedTypeString(element);
      if (unwrappedElement is null) {
        continue;  // Skip RoutedNone
      }

      _addElementTypeFromUnwrapped(unwrappedElement, eventTypes);
    }
  }

  /// <summary>
  /// Adds an event type from an unwrapped (non-Routed) type string, handling arrays and collections.
  /// </summary>
  private static void _addElementTypeFromUnwrapped(string unwrappedType, HashSet<string> eventTypes) {
    if (unwrappedType.EndsWith("[]", StringComparison.Ordinal)) {
      var elementType = unwrappedType[..^2];
      eventTypes.Add(_stripNullableAnnotation(elementType));
      return;
    }

    var collectionElementType = _extractCollectionElementType(unwrappedType);
    if (collectionElementType is not null) {
      eventTypes.Add(_stripNullableAnnotation(collectionElementType));
      return;
    }

    eventTypes.Add(_stripNullableAnnotation(unwrappedType));
  }

  /// <summary>
  /// Unwraps a Routed wrapper and adds the resulting type to the event types set.
  /// </summary>
  private static void _addUnwrappedEventType(string typeName, HashSet<string> eventTypes) {
    var unwrappedType = _unwrapRoutedTypeString(typeName);
    if (unwrappedType is not null) {
      eventTypes.Add(_stripNullableAnnotation(unwrappedType));
    }
  }

  /// <summary>
  /// Extracts individual type names from a tuple type string.
  /// Handles nested tuples by tracking parenthesis depth.
  /// </summary>
  /// <param name="tupleType">Tuple type string like "(Type1, Type2)" or "(Type1, (Type2, Type3))"</param>
  /// <returns>List of extracted type names.</returns>
  /// <docs>fundamentals/dispatcher/message-cascade#auto-cascade-to-outbox</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithTupleResponse_ExtractsEventsForCascadeAsync</tests>
  private static List<string> _extractTupleElements(string tupleType) {
    var elements = new List<string>();

    // Remove outer parentheses
    var inner = tupleType[1..^1];

    var current = new StringBuilder();
    var depth = 0;

    for (var i = 0; i < inner.Length; i++) {
      var c = inner[i];

      if (c == '(') {
        depth++;
        current.Append(c);
      } else if (c == ')') {
        depth--;
        current.Append(c);
      } else if (c == ',' && depth == 0) {
        _addTupleElement(elements, current.ToString().Trim());
        current.Clear();
      } else {
        current.Append(c);
      }
    }

    // Don't forget the last element
    _addTupleElement(elements, current.ToString().Trim());

    return elements;
  }

  /// <summary>
  /// Adds a parsed tuple element to the list. Recursively extracts nested tuples.
  /// </summary>
  private static void _addTupleElement(List<string> elements, string element) {
    // An empty element contributes nothing, which is what skipping both arms does. The parser only
    // hands over trimmed, non-empty segments today, so the emptiness test gates the dispatch rather
    // than standing on an exit of its own. The pattern also rejects null, as the old check did.
    if (element is { Length: > 0 }) {
      if (element.StartsWith("(", StringComparison.Ordinal)) {
        elements.AddRange(_extractTupleElements(element));
      } else {
        elements.Add(element);
      }
    }
  }

  /// <summary>
  /// Checks if a class implements IPerspectiveFor&lt;TModel, TEvent1, ...&gt;.
  /// Returns true if the class implements the perspective interface, false otherwise.
  /// Used for WHIZ002 diagnostic - only warn if BOTH IReceptor and IPerspectiveFor are absent.
  /// Supports both variadic interface pattern (IPerspectiveFor&lt;TModel, TEvent1, TEvent2&gt;)
  /// and multiple separate interfaces (IPerspectiveFor&lt;TModel, TEvent1&gt;, IPerspectiveFor&lt;TModel, TEvent2&gt;).
  /// </summary>
  private static bool _hasPerspectiveInterface(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {

    var classDeclaration = (ClassDeclarationSyntax)context.Node;
    var semanticModel = context.SemanticModel;

    // Defensive guard: throws if Roslyn returns null (indicates compiler bug)
    // See RoslynGuards.cs for rationale - no branch created, eliminates coverage gap
    var classSymbol = RoslynGuards.GetClassSymbolOrThrow(classDeclaration, semanticModel, cancellationToken);

    // Look for IPerspectiveFor / IPerspectiveWithActionsFor<TModel, TEvent, ...> interface (any variant with 2+ type args)
    // Use FullyQualifiedFormat to include global:: prefix which matches our constant
    var hasPerspective = classSymbol.AllInterfaces.Any(i => {
      var originalDef = TypeNameHelper.GetOriginalDefinitionName(i);
      // Check if it starts with our perspective interface name and has at least 2 type arguments (model + events)
      return (originalDef.StartsWith(StandardInterfaceNames.I_PERSPECTIVE_FOR + "<", StringComparison.Ordinal)
           || originalDef.StartsWith(StandardInterfaceNames.I_PERSPECTIVE_WITH_ACTIONS_FOR + "<", StringComparison.Ordinal))
          && i.TypeArguments.Length >= 2;
    });

    return hasPerspective;
  }

  /// <summary>
  /// Generates the dispatcher registration code for all discovered receptors.
  /// Only reports WHIZ002 warning if BOTH receptors and perspectives are absent.
  /// Uses assembly-specific namespace to avoid conflicts when multiple assemblies use Whizbang.
  /// </summary>
  private static void _generateDispatcherRegistrations(
      SourceProductionContext context,
      ReceptorCompilationFacts facts,
      ImmutableArray<ReceptorInfo> receptors,
      ImmutableArray<bool> hasPerspectives) {

    var assemblyName = facts.AssemblyName ?? "";

    // Only warn if BOTH IReceptor and IPerspectiveFor implementations are missing
    // Example: BFF with 5 IPerspectiveFor but no IReceptor should NOT warn
    if (receptors.IsEmpty && hasPerspectives.IsEmpty) {
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.NoReceptorsFound,
          Location.None
      ));

      // Only continue generation for test projects that need runtime receptor registration
      // Test projects use generic receptors like GenericLifecycleCompletionReceptor<TMessage>
      // which cannot be discovered at compile-time (source generators can't see type parameters)
      var isTestProject = assemblyName.Contains("Test", StringComparison.OrdinalIgnoreCase);

      if (!isTestProject) {
        return;  // Skip generation - not a test project and no receptors/perspectives
      }

      // Test project: continue generation to enable runtime receptor registration
    }

    // If we have perspectives but no receptors, generate empty dispatcher for outbox fallback routing
    // This enables BFF.API services to dispatch commands to remote services via outbox

    // Report each discovered receptor
    foreach (var receptor in receptors) {
      var responseTypeName = receptor.IsVoid ? "void" : TypeNameUtilities.GetSimpleName(receptor.ResponseType!);
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.ReceptorDiscovered,
          Location.None,
          TypeNameUtilities.GetSimpleName(receptor.ClassName),
          TypeNameUtilities.GetSimpleName(receptor.MessageType),
          responseTypeName
      ));
    }

    // Validate: RPC handlers (non-void receptors) must have exactly one handler per message type
    _reportMultipleRpcHandlerConflicts(context, receptors);

    var registrationSource = _generateRegistrationSource(facts, receptors);
    context.AddSource("DispatcherRegistrations.g.cs", registrationSource);

    var dispatcherSource = _generateDispatcherSource(facts, receptors);
    context.AddSource("Dispatcher.g.cs", dispatcherSource);

    var receptorRegistrySource = _generateReceptorRegistrySource(facts, receptors);
    context.AddSource("ReceptorRegistry.g.cs", receptorRegistrySource);

    var diagnosticsSource = _generateDiagnosticsSource(facts, receptors);
    context.AddSource("ReceptorDiscoveryDiagnostics.g.cs", diagnosticsSource);
  }

  /// <summary>
  /// Reports WHIZ080 errors for message types with multiple async RPC (non-void) handlers.
  /// Multiple handlers are allowed for void receptors (event-style dispatch) and sync receptors.
  /// </summary>
  private static void _reportMultipleRpcHandlerConflicts(
      SourceProductionContext context,
      ImmutableArray<ReceptorInfo> receptors) {
    var rpcReceptorsByMessage = receptors
        .Where(r => !r.IsVoid && !r.IsSync)  // Only async receptors with response are RPC
        .GroupBy(r => r.MessageType)
        .Where(g => g.Count() > 1)  // Only groups with multiple handlers
        .ToList();

    foreach (var conflictGroup in rpcReceptorsByMessage) {
      var messageType = conflictGroup.Key;
      var handlerNames = string.Join(", ", conflictGroup.Select(r => TypeNameUtilities.GetSimpleName(r.ClassName)));

      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.MultipleHandlersForRpcMessage,
          Location.None,
          TypeNameUtilities.GetSimpleName(messageType),
          handlerNames
      ));
    }

    _reportLikelyNotInjectableReceptors(context, receptors);
    _reportInvalidLongRunningDeclarations(context, receptors);
  }

  /// <summary>
  /// Reports WHIZ904 for each receptor whose <c>[LongRunning]</c> cannot be used (#3427). Such a receptor is still
  /// registered, without a declaration, so the rest of the build's errors are about what is written, not about a
  /// receptor that went missing.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorLongRunningTests.cs</tests>
  private static void _reportInvalidLongRunningDeclarations(
      SourceProductionContext context,
      ImmutableArray<ReceptorInfo> receptors) {
    foreach (var receptor in receptors) {
      if (receptor.LongRunningProblem is null) {
        continue;
      }
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.LongRunningDeclarationInvalid,
          receptor.LongRunningLocation,
          TypeNameUtilities.GetSimpleName(receptor.ClassName),
          receptor.LongRunningProblem
      ));
    }
  }

  /// <summary>
  /// Reports WHIZ014 for receptors that will be registered but take a constructor parameter DI is
  /// unlikely to supply.
  /// </summary>
  /// <remarks>
  /// Receptors that opt out via <c>[SuppressReceptorRegistration]</c> are skipped: they are not
  /// registered, so their constructor is nobody's problem, and warning about a shape the author has
  /// already declared deliberate would be noise. The warning exists to catch the case where the
  /// author has NOT declared it — where an un-constructible receptor is about to be registered and
  /// take the whole service provider down with it at startup.
  /// </remarks>
  private static void _reportLikelyNotInjectableReceptors(
      SourceProductionContext context,
      ImmutableArray<ReceptorInfo> receptors) {
    foreach (var receptor in receptors) {
      if (receptor.SuppressesRegistration || receptor.LikelyNotInjectableParameter is null) {
        continue;
      }

      var parts = receptor.LikelyNotInjectableParameter.Split('|');
      if (parts.Length != 2) {
        continue;
      }

      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.ReceptorLikelyNotInjectable,
          receptor.NotInjectableLocation,
          TypeNameUtilities.GetSimpleName(receptor.ClassName),
          parts[0],
          parts[1]
      ));
    }
  }

  /// <summary>
  /// Generates the C# source code for the registration extension method.
  /// Uses template-based generation for IDE support.
  /// Handles both IReceptor&lt;TMessage, TResponse&gt; and IReceptor&lt;TMessage&gt; (void) patterns.
  /// Uses assembly-specific namespace to avoid conflicts when multiple assemblies use Whizbang.
  /// </summary>
  private static string _generateRegistrationSource(ReceptorCompilationFacts facts, ImmutableArray<ReceptorInfo> receptors) {
    // Determine namespace from assembly name
    var assemblyName = facts.AssemblyName ?? DEFAULT_NAMESPACE;
    var namespaceName = $"{assemblyName}.Generated";

    // Load template from embedded resource
    var template = TemplateUtilities.GetEmbeddedTemplate(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        "DispatcherRegistrationsTemplate.cs"
    );

    // Load registration snippets for async receptors
    var registrationSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "RECEPTOR_REGISTRATION_SNIPPET"
    );

    var voidRegistrationSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "VOID_RECEPTOR_REGISTRATION_SNIPPET"
    );

    // Load registration snippets for sync receptors
    var syncRegistrationSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "SYNC_RECEPTOR_REGISTRATION_SNIPPET"
    );

    var voidSyncRegistrationSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "VOID_SYNC_RECEPTOR_REGISTRATION_SNIPPET"
    );

    // Generate registration calls using appropriate snippet.
    //
    // Receptors marked [SuppressReceptorRegistration] are skipped HERE: they remain discovered and
    // routed, because the attribute declares who owns construction, not that the type should be ignored.
    // Their routes resolve through SuppressedReceptorRoute, which skips when the owner registered none (#2309).
    // Their constructors take arguments DI cannot supply, so registering them would leave
    // un-constructible descriptors; under container validation a single one of those aborts the
    // entire service provider, taking down every service in the assembly.
    var registrations = new StringBuilder();
    foreach (var receptor in receptors.Where(r => !r.SuppressesRegistration)) {
      var generatedCode = _generateRegistrationCode(
          receptor, registrationSnippet, voidRegistrationSnippet,
          syncRegistrationSnippet, voidSyncRegistrationSnippet);

      registrations.AppendLine(TemplateUtilities.IndentCode(generatedCode, "            "));
    }

    // Replace template markers
    var result = template;
    result = TemplateUtilities.ReplaceHeaderRegion(typeof(ReceptorDiscoveryGenerator).Assembly, result);
    result = TemplateUtilities.ReplaceRegion(result, REGION_NAMESPACE, $"namespace {namespaceName} {{");
    result = result.Replace(PLACEHOLDER_RECEPTOR_COUNT, receptors.Length.ToString(CultureInfo.InvariantCulture));
    // #2243: the dispatcher registration is named by this assembly, so a host replays only its own service's
    result = result.Replace("{{ASSEMBLY_NAME_LITERAL}}", ServiceAssemblyFactsGenerator.Literal(assemblyName));
    result = TemplateUtilities.ReplaceRegion(result, "RECEPTOR_REGISTRATIONS", registrations.ToString());

    return result;
  }

  /// <summary>
  /// Generates the registration code for a single receptor using the appropriate snippet.
  /// Selects between async/sync and void/response variants.
  /// </summary>
  private static string _generateRegistrationCode(
      ReceptorInfo receptor,
      string registrationSnippet,
      string voidRegistrationSnippet,
      string syncRegistrationSnippet,
      string voidSyncRegistrationSnippet) {
    if (receptor.IsSync) {
      const string interfaceName = StandardInterfaceNames.I_SYNC_RECEPTOR;
      var snippet = receptor.IsVoid ? voidSyncRegistrationSnippet : syncRegistrationSnippet;
      var result = snippet
          .Replace(PLACEHOLDER_SYNC_RECEPTOR_INTERFACE, interfaceName)
          .Replace(PLACEHOLDER_MESSAGE_TYPE, receptor.MessageType)
          .Replace(PLACEHOLDER_RECEPTOR_CLASS, receptor.ClassName);
      return receptor.IsVoid ? result : result.Replace(PLACEHOLDER_RESPONSE_TYPE, receptor.ResponseType!);
    } else {
      const string interfaceName = StandardInterfaceNames.I_RECEPTOR;
      var snippet = receptor.IsVoid ? voidRegistrationSnippet : registrationSnippet;
      var result = snippet
          .Replace(PLACEHOLDER_RECEPTOR_INTERFACE, interfaceName)
          .Replace(PLACEHOLDER_MESSAGE_TYPE, receptor.MessageType)
          .Replace(PLACEHOLDER_RECEPTOR_CLASS, receptor.ClassName);
      return receptor.IsVoid ? result : result.Replace(PLACEHOLDER_RESPONSE_TYPE, receptor.ResponseType!);
    }
  }

  /// <summary>
  /// The groups restricted to the receptors a send invokes as the message's handler
  /// (<see cref="ReceptorInfo.FiresOnLocalDispatch"/>). Message types left with none are dropped.
  /// </summary>
  private static System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<ReceptorInfo>> _localDispatchHandlersOnly(
      System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<ReceptorInfo>> byMessage) {
    var result = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<ReceptorInfo>>(byMessage.Count, StringComparer.Ordinal);
    foreach (var pair in byMessage) {
      var handlers = pair.Value.Where(r => r.FiresOnLocalDispatch).ToList();
      if (handlers.Count > 0) {
        result[pair.Key] = handlers;
      }
    }
    return result;
  }

  /// <summary>
  /// Generates a complete Dispatcher implementation with zero-reflection routing.
  /// Uses the DispatcherTemplate.cs file for full analyzer support.
  /// Handles both IReceptor&lt;TMessage, TResponse&gt; and IReceptor&lt;TMessage&gt; (void) patterns.
  /// Uses assembly-specific namespace to avoid conflicts when multiple assemblies use Whizbang.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S125:Sections of code should not be commented out",
    Justification = "Explanatory prose comments (containing parentheses/method-like phrasing) are misidentified as commented-out code. The comments describe the surrounding generated code intent and are not executable C#.")]
  private static string _generateDispatcherSource(ReceptorCompilationFacts facts, ImmutableArray<ReceptorInfo> receptors) {
    // Determine namespace from assembly name
    var assemblyName = facts.AssemblyName ?? DEFAULT_NAMESPACE;
    var namespaceName = $"{assemblyName}.Generated";

    // Separate async and sync receptors, then further by void/non-void
    var asyncReceptors = receptors.Where(r => !r.IsSync).ToImmutableArray();
    var syncReceptors = receptors.Where(r => r.IsSync).ToImmutableArray();

    // Async receptors: separate void from regular
    var regularReceptors = asyncReceptors.Where(r => !r.IsVoid).ToImmutableArray();
    var voidReceptors = asyncReceptors.Where(r => r.IsVoid).ToImmutableArray();

    // Sync receptors: separate void from regular
    var regularSyncReceptors = syncReceptors.Where(r => !r.IsVoid).ToImmutableArray();
    var voidSyncReceptors = syncReceptors.Where(r => r.IsVoid).ToImmutableArray();

    // Group regular async receptors by message type to handle multi-destination routing
    // Each group is in priority order (#1412), declaration order on ties, so the first is the earliest
    var regularReceptorsByMessage = regularReceptors
        .GroupBy(r => r.MessageType)
        .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Priority).ToList());

    // Group void async receptors by message type
    var voidReceptorsByMessage = voidReceptors
        .GroupBy(r => r.MessageType)
        .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Priority).ToList());

    // Group regular sync receptors by message type
    var regularSyncReceptorsByMessage = regularSyncReceptors
        .GroupBy(r => r.MessageType)
        .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Priority).ToList());

    // Group void sync receptors by message type
    var voidSyncReceptorsByMessage = voidSyncReceptors
        .GroupBy(r => r.MessageType)
        .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Priority).ToList());

    // The send lookups (SendAsync, SendManyAsync, LocalInvokeAsync) resolve a message's HANDLER: a
    // receptor local dispatch fires (no [FireAt], or a LocalImmediate stage). A receptor declared only
    // at other stages is a lifecycle hook that fires there through ReceptorInvoker, never the handler;
    // emitting it made a send run the hook in place of routing the command to its owner.
    // The publish routing below still reads the unfiltered groups.
    var sendRegularReceptorsByMessage = _localDispatchHandlersOnly(regularReceptorsByMessage);
    var sendVoidReceptorsByMessage = _localDispatchHandlersOnly(voidReceptorsByMessage);
    var sendRegularSyncReceptorsByMessage = _localDispatchHandlersOnly(regularSyncReceptorsByMessage);
    var sendVoidSyncReceptorsByMessage = _localDispatchHandlersOnly(voidSyncReceptorsByMessage);

    // A receptor declared on an interface or base type handles every concrete message that implements
    // it. The send lookups match the runtime type exactly, so each such entry is widened to the concrete
    // types, and emitted after the exact entries so a concrete message's own receptor still wins.
    var concreteTypesByPolymorphicMessage = receptors
        .Where(r => r.IsPolymorphicMessageType)
        .Select(r => r.MessageType)
        .Distinct()
        .ToDictionary(t => t, t => facts.ConcreteSubtypesOf(t).ToList());
    IEnumerable<string> routingOrder(IEnumerable<string> messageTypes) =>
      messageTypes.OrderBy(t => concreteTypesByPolymorphicMessage.ContainsKey(t) ? 1 : 0);
    string widened(string generatedCode, string messageType) =>
      _widenToConcreteSubtypes(generatedCode, messageType, concreteTypesByPolymorphicMessage);

    // Read template from embedded resource
    var template = TemplateUtilities.GetEmbeddedTemplate(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        "DispatcherTemplate.cs"
    );

    // Load Send routing snippet from template
    var sendSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "SEND_ROUTING_SNIPPET"
    );

    // Generate Send routing code for regular receptors using snippet template
    var sendRouting = new StringBuilder();
    foreach (var messageType in routingOrder(sendRegularReceptorsByMessage.Keys)) {
      var receptorList = sendRegularReceptorsByMessage[messageType];
      var firstReceptor = receptorList[0];

      // Generate sync await code for this receptor's [AwaitPerspectiveSync] attributes
      // The dispatcher awaits [AwaitPerspectiveSync] before it runs a send or invoke handler, once, and
      // hands the receptor its sync context; waiting here as well waited twice (#1410 follow-up)
      const string syncAwaitCode = "// [AwaitPerspectiveSync] is awaited by the dispatcher before this invoker runs";

      // Replace placeholders with actual types
      var generatedCode = sendSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_RESPONSE_TYPE, firstReceptor.ResponseType!)
          .Replace(PLACEHOLDER_RECEPTOR_INTERFACE, StandardInterfaceNames.I_RECEPTOR)
          .Replace(PLACEHOLDER_RECEPTOR_CLASS, firstReceptor.ClassName)
          .Replace(PLACEHOLDER_SYNC_AWAIT_CODE, syncAwaitCode);

      sendRouting.AppendLine(TemplateUtilities.IndentCode(widened(generatedCode, messageType), INDENT_6));
    }

    // Load void Send routing snippet from template
    var voidSendSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "VOID_SEND_ROUTING_SNIPPET"
    );

    // Generate void Send routing code for void receptors using snippet template
    var voidSendRouting = new StringBuilder();
    foreach (var messageType in routingOrder(sendVoidReceptorsByMessage.Keys)) {
      var receptorList = sendVoidReceptorsByMessage[messageType];
      var firstReceptor = receptorList[0];

      // Generate sync await code for this receptor's [AwaitPerspectiveSync] attributes
      // The dispatcher awaits [AwaitPerspectiveSync] before it runs a send or invoke handler, once, and
      // hands the receptor its sync context; waiting here as well waited twice (#1410 follow-up)
      const string syncAwaitCode = "// [AwaitPerspectiveSync] is awaited by the dispatcher before this invoker runs";

      // Replace placeholders with actual types
      var generatedCode = voidSendSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_RECEPTOR_INTERFACE, StandardInterfaceNames.I_RECEPTOR)
          .Replace(PLACEHOLDER_RECEPTOR_CLASS, firstReceptor.ClassName)
          .Replace(PLACEHOLDER_SYNC_AWAIT_CODE, syncAwaitCode);

      voidSendRouting.AppendLine(TemplateUtilities.IndentCode(widened(generatedCode, messageType), INDENT_6));
    }

    // Load Publish routing snippet from template
    var publishSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "PUBLISH_ROUTING_SNIPPET"
    );

    // The publish and cascade paths run every receptor that fires when this service handles a message
    // in-process: void or result-returning, async or sync, including a receptor declared on an interface
    // the message implements. A receptor declared only at a pipeline stage fires there through the
    // receptor invoker instead. A message type with none gets no publisher, so "has a local handler" is
    // exactly "a publisher exists" (#1410 follow-up).
    var localRunReceptorsByMessage = _localRunReceptorsByMessage(facts, receptors);

    var publishRouting = new StringBuilder();
    foreach (var messageType in localRunReceptorsByMessage.Keys) {
      var invocations = _buildLocalRunInvocations(messageType, localRunReceptorsByMessage[messageType], withEnvelopeAndToken: false);

      // Replace placeholders with actual types and per-receptor invocations
      var generatedCode = publishSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_RECEPTOR_INTERFACE, StandardInterfaceNames.I_RECEPTOR)
          .Replace(PLACEHOLDER_RECEPTOR_INVOCATIONS, invocations);

      publishRouting.AppendLine(TemplateUtilities.IndentCode(generatedCode, INDENT_6));
    }

    // Load Untyped Publish routing snippet from template (for auto-cascade)
    var untypedPublishSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "UNTYPED_PUBLISH_ROUTING_SNIPPET"
    );

    // The untyped publisher behind every cascade: the same receptors, keyed the same way
    var untypedPublishRouting = new StringBuilder();
    foreach (var messageType in localRunReceptorsByMessage.Keys) {
      var invocations = _buildLocalRunInvocations(messageType, localRunReceptorsByMessage[messageType], withEnvelopeAndToken: true);

      // Replace placeholders with actual types and per-receptor invocations
      var generatedCode = untypedPublishSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_RECEPTOR_INTERFACE, StandardInterfaceNames.I_RECEPTOR)
          .Replace(PLACEHOLDER_RECEPTOR_INVOCATIONS, invocations);

      untypedPublishRouting.AppendLine(TemplateUtilities.IndentCode(generatedCode, INDENT_6));
    }

    // Load Sync Send routing snippet from template (for sync receptors)
    var syncSendSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "SYNC_SEND_ROUTING_SNIPPET"
    );

    // Generate Sync Send routing code for sync receptors using snippet template
    var syncSendRouting = new StringBuilder();
    foreach (var messageType in routingOrder(sendRegularSyncReceptorsByMessage.Keys)) {
      var receptorList = sendRegularSyncReceptorsByMessage[messageType];
      var firstReceptor = receptorList[0];

      // Replace placeholders with actual types
      var generatedCode = syncSendSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_RESPONSE_TYPE, firstReceptor.ResponseType!)
          .Replace(PLACEHOLDER_SYNC_RECEPTOR_INTERFACE, StandardInterfaceNames.I_SYNC_RECEPTOR)
          .Replace(PLACEHOLDER_RECEPTOR_CLASS, firstReceptor.ClassName);

      syncSendRouting.AppendLine(TemplateUtilities.IndentCode(widened(generatedCode, messageType), INDENT_6));
    }

    // Load Void Sync Send routing snippet from template (for void sync receptors)
    var voidSyncSendSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "VOID_SYNC_SEND_ROUTING_SNIPPET"
    );

    // Generate Void Sync Send routing code for void sync receptors using snippet template
    var voidSyncSendRouting = new StringBuilder();
    foreach (var messageType in routingOrder(sendVoidSyncReceptorsByMessage.Keys)) {
      var receptorList = sendVoidSyncReceptorsByMessage[messageType];
      var firstReceptor = receptorList[0];

      // Replace placeholders with actual types
      var generatedCode = voidSyncSendSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_SYNC_RECEPTOR_INTERFACE, StandardInterfaceNames.I_SYNC_RECEPTOR)
          .Replace(PLACEHOLDER_RECEPTOR_CLASS, firstReceptor.ClassName);

      voidSyncSendRouting.AppendLine(TemplateUtilities.IndentCode(widened(generatedCode, messageType), INDENT_6));
    }

    // Load Any Send routing snippets for cascade support
    var anySendNonVoidSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "ANY_SEND_ROUTING_NONVOID_SNIPPET"
    );

    // Generate Any Send routing code - prioritizes non-void async receptors (for cascading)
    // This enables void LocalInvokeAsync paths to find non-void receptors and cascade their results
    var anySendRouting = new StringBuilder();
    foreach (var messageType in routingOrder(sendRegularReceptorsByMessage.Keys)) {
      var receptorList = sendRegularReceptorsByMessage[messageType];
      var firstReceptor = receptorList[0];

      // Generate sync await code for this receptor's [AwaitPerspectiveSync] attributes
      // The dispatcher awaits [AwaitPerspectiveSync] before it runs a send or invoke handler, once, and
      // hands the receptor its sync context; waiting here as well waited twice (#1410 follow-up)
      const string syncAwaitCode = "// [AwaitPerspectiveSync] is awaited by the dispatcher before this invoker runs";

      // Replace placeholders with actual types
      var generatedCode = anySendNonVoidSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_RESPONSE_TYPE, firstReceptor.ResponseType!)
          .Replace(PLACEHOLDER_RECEPTOR_INTERFACE, StandardInterfaceNames.I_RECEPTOR)
          .Replace(PLACEHOLDER_RECEPTOR_CLASS, firstReceptor.ClassName)
          .Replace(PLACEHOLDER_SYNC_AWAIT_CODE, syncAwaitCode);

      anySendRouting.AppendLine(TemplateUtilities.IndentCode(widened(generatedCode, messageType), INDENT_6));
    }

    // Generate receptor default routing lookup (for [DefaultRouting] attribute support)
    // Group all receptors by message type and find ones with DefaultRouting
    var receptorDefaultRouting = new StringBuilder();
    var allReceptorsByMessage = receptors
        .GroupBy(r => r.MessageType)
        .ToDictionary(g => g.Key, g => g.ToList());

    foreach (var messageType in allReceptorsByMessage.Keys) {
      var receptorList = allReceptorsByMessage[messageType];
      // Find first receptor with DefaultRouting attribute (if multiple, first wins)
      var receptorWithRouting = receptorList.FirstOrDefault(r => r.HasDefaultRouting);
      if (receptorWithRouting is not null) {
        receptorDefaultRouting.AppendLine($"      if (messageType == typeof({messageType})) {{");
        receptorDefaultRouting.AppendLine($"        return {receptorWithRouting.DefaultRouting};");
        receptorDefaultRouting.AppendLine(INDENT_6_CLOSE_BRACE);
        receptorDefaultRouting.AppendLine();
      }
    }

    // The types receptors return, which a cascade may write to the outbox or the event store
    var eventTypes = _extractUniqueEventTypes(receptors);

    // Separate concrete types from interface types
    // Concrete types use exact typeof() matching; interface types use 'is' pattern matching
    var concreteTypes = eventTypes.Where(t => !_isWhizbangInterface(t)).ToList();
    var interfaceTypes = eventTypes.Where(t => _isWhizbangInterface(t)).ToList();

    // Generate outbox cascade type-switch (for auto-cascading events to outbox)
    var outboxCascade = _generateCascadeTypeSwitch(concreteTypes, interfaceTypes, eventStoreOnly: false);

    // Generate event store only cascade type-switch (for storing events without transport)
    var eventStoreOnlyCascade = _generateCascadeTypeSwitch(concreteTypes, interfaceTypes, eventStoreOnly: true);

    // Replace template markers using regex for robustness
    // This handles variations in whitespace and formatting
    var result = template;

    // Replace header with timestamp
    result = TemplateUtilities.ReplaceHeaderRegion(typeof(ReceptorDiscoveryGenerator).Assembly, result);

    // Replace namespace with assembly-specific namespace
    result = TemplateUtilities.ReplaceRegion(result, REGION_NAMESPACE, $"namespace {namespaceName};");

    // Replace {{VARIABLE}} markers with simple string replacement
    result = result.Replace(PLACEHOLDER_RECEPTOR_COUNT, receptors.Length.ToString(CultureInfo.InvariantCulture));

    // Replace #region markers using shared utilities (robust against whitespace)
    result = TemplateUtilities.ReplaceRegion(result, "SEND_ROUTING", sendRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "VOID_SEND_ROUTING", voidSendRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "PUBLISH_ROUTING", publishRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "UNTYPED_PUBLISH_ROUTING", untypedPublishRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "LOCAL_RUNNER_ROUTING", _buildLocalRunnerRouting(localRunReceptorsByMessage));
    // The interfaces and base types local receptors are declared for, so a message with no receptor of its
    // exact type finds them at runtime, whatever assembly it comes from (#1418)
    var polymorphicTypes = receptors
        .Where(r => r.IsPolymorphicMessageType && r.FiresOnLocalDispatch)
        .Select(r => r.MessageType)
        .Distinct()
        .OrderBy(t => t, System.StringComparer.Ordinal)
        .Select(t => $"typeof({t}),");
    result = TemplateUtilities.ReplaceRegion(result, "POLYMORPHIC_RECEPTOR_MESSAGE_TYPES", string.Join("\n    ", polymorphicTypes));
    result = TemplateUtilities.ReplaceRegion(result, "SYNC_SEND_ROUTING", syncSendRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "VOID_SYNC_SEND_ROUTING", voidSyncSendRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "ANY_SEND_ROUTING", anySendRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "RECEPTOR_DEFAULT_ROUTING", receptorDefaultRouting.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "OUTBOX_CASCADE", outboxCascade.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "EVENT_STORE_ONLY_CASCADE", eventStoreOnlyCascade.ToString());

    return result;
  }

  /// <summary>
  /// Generates IReceptorRegistry implementation that pre-categorizes ALL receptors by stage.
  /// - Receptors WITH [FireAt(X)] are registered at stage X only
  /// - Receptors WITHOUT [FireAt] are registered at LocalImmediateInline and PostInboxDetached (never at an outbox stage)
  /// This is the UNIFIED receptor invocation approach - no distinction between "lifecycle" and "business" receptors.
  /// </summary>
  private static string _generateReceptorRegistrySource(ReceptorCompilationFacts facts, ImmutableArray<ReceptorInfo> receptors) {
    // Determine namespace from assembly name
    var assemblyName = facts.AssemblyName ?? DEFAULT_NAMESPACE;
    var namespaceName = $"{assemblyName}.Generated";

    // Read template from embedded resource
    var template = TemplateUtilities.GetEmbeddedTemplate(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        "ReceptorRegistryTemplate.cs"
    );

    // Load all required snippets
    var snippets = _loadRegistrySnippets();

    // Build routing entries with polymorphic expansion
    var routingEntries = _buildRoutingEntries(facts, receptors);

    // Group by (routingMessageType, stage) and generate routing code
    var routingCode = _generateRoutingCode(routingEntries, snippets);

    // Replace template markers
    var result = template;
    result = TemplateUtilities.ReplaceHeaderRegion(typeof(ReceptorDiscoveryGenerator).Assembly, result);
    result = TemplateUtilities.ReplaceRegion(result, REGION_NAMESPACE, $"namespace {namespaceName};");
    result = result.Replace(PLACEHOLDER_RECEPTOR_COUNT, receptors.Length.ToString(CultureInfo.InvariantCulture));
    result = TemplateUtilities.ReplaceRegion(result, "RECEPTOR_ROUTING", routingCode);
    // Each routed receptor once, by the id its entries carry, for the startup collision report (#2197)
    var compiledReceptorIds = routingEntries
        .Select(e => e.Receptor.ClassName)
        .Distinct()
        .OrderBy(id => id, System.StringComparer.Ordinal)
        .Select(id => $"\"{id}\",");
    return TemplateUtilities.ReplaceRegion(result, "COMPILED_RECEPTOR_IDS", string.Join("\n    ", compiledReceptorIds));
  }

  /// <summary>
  /// Generates a cascade type-switch for outbox or event-store-only publishing.
  /// Concrete types use exact typeof() matching; interface types use 'is' pattern matching.
  /// </summary>
  /// <param name="concreteTypes">Non-interface event types for exact type matching.</param>
  /// <param name="interfaceTypes">Whizbang interface types (IEvent, etc.) for pattern matching.</param>
  /// <param name="eventStoreOnly">If true, generates eventStoreOnly: true parameter.</param>
  /// <returns>StringBuilder with the generated cascade code.</returns>
  private static StringBuilder _generateCascadeTypeSwitch(
      List<string> concreteTypes,
      List<string> interfaceTypes,
      bool eventStoreOnly) {
    var sb = new StringBuilder();
    var eventStoreOnlyParam = eventStoreOnly ? ", eventStoreOnly: true" : "";

    // Generate concrete type cascades (exact type matching)
    foreach (var eventType in concreteTypes) {
      sb.AppendLine($"      if (messageType == typeof({eventType})) {{");
      // CRITICAL: Use passed eventId for sync tracking consistency, or the dispatcher's id if not provided
      // This ensures the same ID is used for tracking (singleton tracker) AND storage
      sb.AppendLine(MESSAGE_ID_FROM_EVENT_ID);
      // Through object: a reply type that is sealed and not a message cannot be cast from IMessage (CS0030); such a
      // value never matches here, since only messages are cascaded
      sb.AppendLine($"        return PublishToOutboxAsync(({eventType})(object)message, messageType, messageId, sourceEnvelope{eventStoreOnlyParam});");
      sb.AppendLine(INDENT_6_CLOSE_BRACE);
      sb.AppendLine();
    }

    // Generate interface type cascades (pattern matching for any implementing type)
    // Uses PublishToOutboxDynamicAsync which serializes using the runtime type, not the interface type
    foreach (var eventType in interfaceTypes) {
      sb.AppendLine($"      if (message is {eventType}) {{");
      // CRITICAL: Use passed eventId for sync tracking consistency, or the dispatcher's id if not provided
      sb.AppendLine(MESSAGE_ID_FROM_EVENT_ID);
      sb.AppendLine($"        return PublishToOutboxDynamicAsync(message, messageType, messageId, sourceEnvelope{eventStoreOnlyParam});");
      sb.AppendLine(INDENT_6_CLOSE_BRACE);
      sb.AppendLine();
    }

    // Persistence-completeness fallback: any IEvent not matched by a concrete arm above still cascades via
    // runtime-typed dispatch, so it is NEVER silently dropped. This is required for composite fan-out — an inner
    // event whose type no receptor PRODUCES has no concrete arm (the arm set is built from receptor response
    // types), and without this it would fall through and vanish from the event store with no error. All events
    // are serializer-registered, so PublishToOutboxDynamicAsync resolves them by runtime type. Skipped when a
    // receptor already declares a bare IEvent/IMessage response, whose interface arm above already covers every
    // event (adding a second identical catch-all would be dead code).
    var hasEventCatchAllArm =
        interfaceTypes.Contains("global::Whizbang.Core.IEvent")
        || interfaceTypes.Contains("global::Whizbang.Core.Messaging.IEvent")
        || interfaceTypes.Contains("global::Whizbang.Core.IMessage")
        || interfaceTypes.Contains("global::Whizbang.Core.Messaging.IMessage");
    if (!hasEventCatchAllArm) {
      sb.AppendLine("      if (message is global::Whizbang.Core.IEvent) {");
      sb.AppendLine(MESSAGE_ID_FROM_EVENT_ID);
      sb.AppendLine($"        return PublishToOutboxDynamicAsync(message, messageType, messageId, sourceEnvelope{eventStoreOnlyParam});");
      sb.AppendLine(INDENT_6_CLOSE_BRACE);
      sb.AppendLine();
    }

    return sb;
  }

  /// <summary>
  /// Holds the four routing snippet variants used for receptor registry code generation, and the three ways a route
  /// resolves its receptor.
  /// </summary>
  private sealed record RegistrySnippets(
      string Response,
      string Void,
      string TracedResponse,
      string TracedVoid,
      string Resolve,
      string SuppressedResolve,
      string SuppressedTracedResolve);

  /// <summary>
  /// Loads all required snippet templates for receptor registry routing.
  /// </summary>
  private static RegistrySnippets _loadRegistrySnippets() {
    var asm = typeof(ReceptorDiscoveryGenerator).Assembly;
    return new RegistrySnippets(
        Response: TemplateUtilities.ExtractSnippet(asm, TEMPLATE_SNIPPET_FILE, "RECEPTOR_REGISTRY_ROUTING_SNIPPET"),
        Void: TemplateUtilities.ExtractSnippet(asm, TEMPLATE_SNIPPET_FILE, "RECEPTOR_REGISTRY_VOID_ROUTING_SNIPPET"),
        TracedResponse: TemplateUtilities.ExtractSnippet(asm, TEMPLATE_SNIPPET_FILE, "RECEPTOR_REGISTRY_TRACED_ROUTING_SNIPPET"),
        TracedVoid: TemplateUtilities.ExtractSnippet(asm, TEMPLATE_SNIPPET_FILE, "RECEPTOR_REGISTRY_TRACED_VOID_ROUTING_SNIPPET"),
        Resolve: TemplateUtilities.ExtractSnippet(asm, TEMPLATE_SNIPPET_FILE, "RECEPTOR_REGISTRY_RESOLVE_SNIPPET"),
        SuppressedResolve: TemplateUtilities.ExtractSnippet(asm, TEMPLATE_SNIPPET_FILE, "RECEPTOR_REGISTRY_SUPPRESSED_RESOLVE_SNIPPET"),
        SuppressedTracedResolve: TemplateUtilities.ExtractSnippet(asm, TEMPLATE_SNIPPET_FILE, "RECEPTOR_REGISTRY_SUPPRESSED_TRACED_RESOLVE_SNIPPET"));
  }

  /// <summary>
  /// Every receptor that runs when this service handles a message in-process, keyed by each concrete
  /// message type it handles: its own, plus every concrete subtype when it is declared on an interface
  /// or base type. Receptors declared only at a pipeline stage are left out; they fire at that stage.
  /// </summary>
  private static Dictionary<string, List<ReceptorInfo>> _localRunReceptorsByMessage(
      ReceptorCompilationFacts facts,
      ImmutableArray<ReceptorInfo> receptors) {
    var byMessage = new Dictionary<string, List<ReceptorInfo>>();
    void add(string messageType, ReceptorInfo receptor) {
      if (!byMessage.TryGetValue(messageType, out var list)) {
        list = [];
        byMessage[messageType] = list;
      }
      if (!list.Contains(receptor)) {
        list.Add(receptor);
      }
    }
    foreach (var receptor in receptors) {
      if (!receptor.FiresOnLocalDispatch) {
        continue;
      }
      add(receptor.MessageType, receptor);
      if (receptor.IsPolymorphicMessageType) {
        foreach (var concreteType in facts.ConcreteSubtypesOf(receptor.MessageType)) {
          add(concreteType, receptor);
        }
      }
    }
    // Every local receptor runs in priority order (#1412); OrderBy is stable, so ties keep declaration order
    foreach (var messageType in byMessage.Keys.ToList()) {
      byMessage[messageType] = [.. byMessage[messageType].OrderBy(r => r.Priority)];
    }
    return byMessage;
  }

  /// <summary>
  /// The runner behind a send or local invoke of a message with two or more local receptors (#1412): it runs
  /// every one, in priority order, and hands back the first result the caller asked for. Messages with one
  /// receptor get no runner and keep the single-receptor lookups.
  /// </summary>
  private static string _buildLocalRunnerRouting(Dictionary<string, List<ReceptorInfo>> localRunReceptorsByMessage) {
    var runnerSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "LOCAL_RUNNER_ROUTING_SNIPPET"
    );
    var routing = new StringBuilder();
    foreach (var messageType in localRunReceptorsByMessage.Keys) {
      var receptors = localRunReceptorsByMessage[messageType];
      if (receptors.Count < 2) {
        continue;
      }
      var invocations = new StringBuilder();
      foreach (var receptor in receptors) {
        _appendRunnerInvocation(invocations, messageType, receptor);
      }
      var generatedCode = runnerSnippet
          .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
          .Replace(PLACEHOLDER_RECEPTOR_INVOCATIONS, invocations.ToString().TrimEnd());
      routing.AppendLine(TemplateUtilities.IndentCode(generatedCode, INDENT_6));
    }
    return routing.ToString();
  }

  /// <summary>
  /// A receptor's body in a publisher or runner block, run inside the handling the dispatcher enters for it (#2633): its
  /// own when an outer handling is active. A result is declared before the handling and assigned inside it, so it
  /// cascades, or answers, after the body's handling ends, as the receptor invoker cascades one after its handling ends.
  /// </summary>
  private static void _appendBodyInLocalHandling(StringBuilder sb, ReceptorInfo receptor, string call) {
    if (!receptor.IsVoid) {
      sb.AppendLine($"              {receptor.ResponseType} result;");
    }
    // #1390: the body runs under the locks its admission acquired; a body that throws gives them back
    sb.AppendLine("              await using (var receptorLocks = EnterReceptorLocks(scope.ServiceProvider)) {");
    sb.AppendLine($"                using (EnterLocalReceptorHandling(\"{receptor.ClassName}\")) {{");
    sb.AppendLine(receptor.IsVoid ? $"                  {call};" : $"                  result = {call};");
    sb.AppendLine("                }");
    sb.AppendLine("                receptorLocks.Complete();");
    sb.AppendLine("              }");
  }

  /// <summary>
  /// One receptor's block in a runner: its perspective wait when it has one, then the invocation. The first
  /// result the caller asked for is kept as the answer; every other result cascades, as on a publish.
  /// </summary>
  private static void _appendRunnerInvocation(StringBuilder sb, string messageType, ReceptorInfo receptor) {
    var receptorInterface = receptor.IsSync ? StandardInterfaceNames.I_SYNC_RECEPTOR : StandardInterfaceNames.I_RECEPTOR;
    var typeArgs = receptor.IsVoid ? receptor.MessageType : $"{receptor.MessageType}, {receptor.ResponseType}";
    var call = receptor.IsSync ? "r.Handle(typedMsg)" : "await r.HandleAsync(typedMsg, cancellationToken)";
    // The receptor interceptors decide before each receptor runs (#1996); a denied one is skipped or throws
    sb.AppendLine($"          if (await AdmitReceptorAsync(typeof({receptor.ClassName}), typedMsg, scope.ServiceProvider, sourceEnvelope, cancellationToken)) {{");
    if (receptor.HasSyncAttributes) {
      sb.AppendLine($"            SetSyncContext(await AwaitPerspectiveSyncForReceptorAsync(typedMsg, typeof({messageType}), \"{receptor.ClassName}\", cancellationToken));");
    }
    sb.AppendLine($"            var r = scope.ServiceProvider.GetKeyedService<{receptorInterface}<{typeArgs}>>(\"{receptor.ClassName}\");");
    sb.AppendLine("            if (r is not null) {");
    _appendBodyInLocalHandling(sb, receptor, call);
    if (!receptor.IsVoid) {
      sb.AppendLine($"              if (!answered && TryTakeLocalAnswer<TAnswer, {receptor.ResponseType}>(result, out var taken)) {{");
      sb.AppendLine("                answer = taken;");
      sb.AppendLine("                answered = true;");
      sb.AppendLine("              } else {");
      sb.AppendLine($"                await CascadeLocalResultAsync(result, typedMsg, typeof({messageType}), sourceEnvelope, cancellationToken);");
      sb.AppendLine("              }");
    }
    sb.AppendLine("            }");
    sb.AppendLine("          }");
  }

  /// <summary>
  /// Emits one invocation per receptor for a publisher: resolves the receptor under the interface it is
  /// registered as (async or sync, with its declared response type), runs it, and hands a result to the
  /// dispatcher to cascade, as a local invoke does. <paramref name="withEnvelopeAndToken"/> is the
  /// untyped (cascade) publisher, which has a source envelope and a cancellation token in scope.
  /// </summary>
  private static string _buildLocalRunInvocations(string messageType, List<ReceptorInfo> receptors, bool withEnvelopeAndToken) {
    var sb = new StringBuilder();
    foreach (var receptor in receptors) {
      _appendLocalRunInvocation(sb, messageType, receptor, withEnvelopeAndToken);
    }
    return sb.ToString().TrimEnd();
  }

  /// <summary>One receptor's block in a publisher: its perspective wait when it has one, then the invocation.</summary>
  private static void _appendLocalRunInvocation(StringBuilder sb, string messageType, ReceptorInfo receptor, bool withEnvelopeAndToken) {
    var handleArgs = withEnvelopeAndToken ? "typedEvt, cancellationToken" : "typedEvt";
    var cascadeArgs = withEnvelopeAndToken ? "sourceEnvelope, cancellationToken" : "null, default";
    var receptorInterface = receptor.IsSync ? StandardInterfaceNames.I_SYNC_RECEPTOR : StandardInterfaceNames.I_RECEPTOR;
    var typeArgs = receptor.IsVoid ? receptor.MessageType : $"{receptor.MessageType}, {receptor.ResponseType}";
    var call = receptor.IsSync ? "r.Handle(typedEvt)" : $"await r.HandleAsync({handleArgs})";
    // The receptor interceptors decide before each receptor runs (#1996); a denied one is skipped or throws
    var admitArgs = withEnvelopeAndToken ? "sourceEnvelope, cancellationToken" : "null, default";
    sb.AppendLine($"          if (await AdmitReceptorAsync(typeof({receptor.ClassName}), typedEvt, scope.ServiceProvider, {admitArgs})) {{");
    if (receptor.IsMessageAnEvent && receptor.SyncAttributes is { Length: > 0 }) {
      // This receptor waits for its perspectives first; the outcome reaches it through its sync context
      var waitToken = withEnvelopeAndToken ? "cancellationToken" : "default";
      sb.AppendLine($"            SetSyncContext(await AwaitPerspectiveSyncForReceptorAsync(typedEvt, typeof({messageType}), \"{receptor.ClassName}\", {waitToken}));");
    }
    sb.AppendLine($"            var r = scope.ServiceProvider.GetKeyedService<{receptorInterface}<{typeArgs}>>(\"{receptor.ClassName}\");");
    sb.AppendLine("            if (r is not null) {");
    _appendBodyInLocalHandling(sb, receptor, call);
    if (!receptor.IsVoid) {
      sb.AppendLine($"              await CascadeLocalResultAsync(result, typedEvt, typeof({messageType}), {cascadeArgs});");
    }
    sb.AppendLine("            }");
    sb.AppendLine("          }");
  }

  /// <summary>
  /// Builds routing entries from all receptors, expanding polymorphic types to concrete subtypes.
  /// </summary>
  private static System.Collections.Generic.List<(string RoutingMessageType, ReceptorInfo Receptor, string Stage)> _buildRoutingEntries(
      ReceptorCompilationFacts facts,
      ImmutableArray<ReceptorInfo> receptors) {
    // Default stages: LocalImmediateInline + PostInboxDetached. The local caller waits for its handler and gets
    // its result or exception, which is Inline (#1392).
    // LocalImmediate fires for locally-dispatched messages (this service).
    // PostInbox fires for messages arriving from other services via transport.
    // Source-service filtering in ReceptorInvoker prevents double-fire:
    //   LocalImmediate: only if source = this service
    //   PostInbox: only if source = other service
    EquatableArray<string> defaultStages = [
      "global::Whizbang.Core.Messaging.LifecycleStage.LocalImmediateInline",
      "global::Whizbang.Core.Messaging.LifecycleStage.PostInboxDetached"
    ];

    var routingEntries = new System.Collections.Generic.List<(string RoutingMessageType, ReceptorInfo Receptor, string Stage)>();
    foreach (var receptor in receptors) {
      var stages = receptor.HasDefaultStage ? defaultStages : receptor.LifecycleStages;
      foreach (var stage in stages) {
        routingEntries.Add((receptor.MessageType, receptor, stage));
      }
    }

    // Expand polymorphic receptors: for each concrete subtype, add a routing entry
    foreach (var (_, receptor, stage) in routingEntries.ToList()) {
      if (receptor.IsPolymorphicMessageType) {
        var concreteTypes = facts.ConcreteSubtypesOf(receptor.MessageType);
        foreach (var concreteType in concreteTypes) {
          routingEntries.Add((concreteType, receptor, stage));
        }
      }
    }

    return routingEntries;
  }

  /// <summary>
  /// Generates routing code for all grouped (messageType, stage) combinations.
  /// </summary>
  private static string _generateRoutingCode(
      System.Collections.Generic.List<(string RoutingMessageType, ReceptorInfo Receptor, string Stage)> routingEntries,
      RegistrySnippets snippets) {
    var groupedRoutingPairs = routingEntries
        .GroupBy(e => (e.RoutingMessageType, e.Stage))
        .ToList();

    var routingCode = new StringBuilder();
    foreach (var group in groupedRoutingPairs) {
      var (messageType, stage) = group.Key;
      var receptorsInGroup = group.Select(g => g.Receptor).ToList();
      var handlerCount = receptorsInGroup.Count;

      routingCode.AppendLine($"    if (messageType == typeof({messageType}) && stage == {stage}) {{");
      routingCode.AppendLine("      compileTimeEntries = new global::Whizbang.Core.Messaging.ReceptorInfo[] {");

      for (int i = 0; i < receptorsInGroup.Count; i++) {
        var receptor = receptorsInGroup[i];
        var syncAttributesCode = _generateSyncAttributesCode(receptor.SyncAttributes);

        var receptorEntry = _generateReceptorInfoEntry(receptor, syncAttributesCode, handlerCount, snippets);

        if (i < receptorsInGroup.Count - 1) {
          receptorEntry = receptorEntry.TrimEnd() + ",";
        }

        routingCode.AppendLine(TemplateUtilities.IndentCode(receptorEntry, "        "));
      }

      routingCode.AppendLine("      };");
      routingCode.AppendLine("    }");
    }

    return routingCode.ToString();
  }

  /// <summary>
  /// Generates a single ReceptorInfo entry for the routing array.
  /// This is used when multiple receptors handle the same (messageType, stage) combination.
  /// </summary>
  private static string _generateReceptorInfoEntry(
      ReceptorInfo receptor,
      string syncAttributesCode,
      int handlerCount,
      RegistrySnippets snippets) {

    var snippet = _selectSnippet(receptor, snippets.Response, snippets.Void, snippets.TracedResponse, snippets.TracedVoid);

    // Every shipped snippet carries the ReceptorInfo constructor, which ReceptorRegistrySnippetInvariantTests
    // pins for all four snippets _selectSnippet can return, so extraction always finds it. A manual
    // fallback used to stand here; it was a second copy of the entry shape that no snippet change
    // updated, so it would have emitted drifted entries had it ever run, and the test is the guard.
    var entryTemplate = _extractReceptorInfoFromSnippet(snippet)!;
    entryTemplate = _withReceptorResolution(entryTemplate, receptor, snippets);
    var entry = _applyReceptorReplacements(entryTemplate, receptor, syncAttributesCode, handlerCount);
    // #3427: a receptor's [LongRunning] declaration is set on its entry; an entry without one is unchanged
    return receptor.LongRunningTicks is { } ticks
      ? entry + " { LongRunning = global::Whizbang.Core.Messaging.LongRunningDeclaration.Inline(global::System.TimeSpan.FromTicks("
        + ticks.ToString(CultureInfo.InvariantCulture) + "L)) }"
      : entry;
  }

  /// <summary>
  /// Fills the route's <c>__RESOLVE_RECEPTOR__</c> line. A receptor discovery registers in DI is resolved with
  /// <c>GetRequiredService</c>, so a registration that is genuinely missing fails loudly. A receptor declared
  /// <c>[SuppressReceptorRegistration]</c> is registered by its owner, by hand or only at runtime, so its route resolves
  /// through <c>SuppressedReceptorRoute</c> and skips the receptor when nothing in DI is it (#2309); a traced route
  /// records the skip as an early return.
  /// </summary>
  private static string _withReceptorResolution(string entryTemplate, ReceptorInfo receptor, RegistrySnippets snippets) {
    var resolve = snippets.Resolve;
    if (receptor.SuppressesRegistration) {
      resolve = receptor.HasTraceAttribute ? snippets.SuppressedTracedResolve : snippets.SuppressedResolve;
    }
    var at = entryTemplate.IndexOf(PLACEHOLDER_RESOLVE_RECEPTOR, StringComparison.Ordinal);
    var lineStart = entryTemplate.LastIndexOf('\n', at) + 1;
    var indentation = entryTemplate[lineStart..at];
    var indented = TemplateUtilities.IndentCode(resolve.TrimEnd(), indentation).TrimStart();
    return entryTemplate.Replace(PLACEHOLDER_RESOLVE_RECEPTOR, indented)
      .Replace(PLACEHOLDER_RECEPTOR_SERVICE, receptor.IsVoid ? VOID_RECEPTOR_SERVICE : RESPONSE_RECEPTOR_SERVICE);
  }

  /// <summary>
  /// Selects the appropriate snippet based on receptor trace and void attributes.
  /// </summary>
  private static string _selectSnippet(
      ReceptorInfo receptor,
      string responseSnippet,
      string voidSnippet,
      string tracedResponseSnippet,
      string tracedVoidSnippet) {
    if (receptor.HasTraceAttribute) {
      return receptor.IsVoid ? tracedVoidSnippet : tracedResponseSnippet;
    }
    return receptor.IsVoid ? voidSnippet : responseSnippet;
  }

  /// <summary>
  /// Extracts the ReceptorInfo constructor call from a snippet by matching parentheses.
  /// Returns null if the expected pattern is not found.
  /// </summary>
  private static string? _extractReceptorInfoFromSnippet(string snippet) {
    const string marker = "new global::Whizbang.Core.Messaging.ReceptorInfo(";
    var entryStart = snippet.IndexOf(marker, StringComparison.Ordinal);

    // Single exit: a snippet without the marker never enters the loop, and one whose parentheses do
    // not balance runs off the end of it. Both leave the result at null, which is the "pattern not
    // found" answer the caller falls back on.
    string? entry = null;
    int parenDepth = 0;
    for (int i = entryStart; i >= 0 && i < snippet.Length && entry is null; i++) {
      if (snippet[i] == '(') {
        parenDepth++;
      } else if (snippet[i] == ')') {
        parenDepth--;
        if (parenDepth == 0) {
          entry = snippet[entryStart..(i + 1)];
        }
      }
    }

    return entry;
  }

  /// <summary>
  /// Applies placeholder replacements to a ReceptorInfo entry template.
  /// </summary>
  private static string _applyReceptorReplacements(
      string entryTemplate,
      ReceptorInfo receptor,
      string syncAttributesCode,
      int handlerCount) {
    var result = receptor.IsSync ? _asSyncReceptorEntry(entryTemplate, receptor) : entryTemplate;
    result = result
        .Replace(PLACEHOLDER_RECEPTOR_INTERFACE, StandardInterfaceNames.I_RECEPTOR)
        .Replace(PLACEHOLDER_MESSAGE_TYPE, receptor.MessageType)
        .Replace(PLACEHOLDER_RECEPTOR_CLASS, receptor.ClassName)
        .Replace(PLACEHOLDER_SYNC_ATTRIBUTES, syncAttributesCode)
        .Replace(PLACEHOLDER_FIRE_DURING_REPLAY, receptor.HasFireDuringReplayAttribute ? BOOL_TRUE_LITERAL : BOOL_FALSE_LITERAL)
        .Replace(PLACEHOLDER_IS_IDEMPOTENT, receptor.IsIdempotent ? BOOL_TRUE_LITERAL : BOOL_FALSE_LITERAL)
        .Replace(PLACEHOLDER_IS_ONCE_ACROSS_SERVICES, receptor.IsOnceAcrossServices ? BOOL_TRUE_LITERAL : BOOL_FALSE_LITERAL)
        .Replace(PLACEHOLDER_RUN_ON_REPAIR, receptor.RunsOnRepair ? BOOL_TRUE_LITERAL : BOOL_FALSE_LITERAL)
        // The receptor's [DefaultRouting], so a cascade from a worker stage routes its result as a local call does
        .Replace(PLACEHOLDER_DEFAULT_ROUTING, receptor.HasDefaultRouting ? $"({receptor.DefaultRouting})" : "null");

    if (!receptor.IsVoid && receptor.ResponseType is not null) {
      result = result.Replace(PLACEHOLDER_RESPONSE_TYPE, receptor.ResponseType);
    }

    if (receptor.HasTraceAttribute) {
      result = result
          .Replace(PLACEHOLDER_HANDLER_COUNT, handlerCount.ToString(CultureInfo.InvariantCulture))
          .Replace(PLACEHOLDER_IS_EXPLICIT, "true");
    }

    return result;
  }

  /// <summary>
  /// Widens a send-table entry for a receptor declared on an interface or base type so it also matches
  /// every concrete type implementing it; the entry's casts and service lookups keep the declared type.
  /// </summary>
  private static string _widenToConcreteSubtypes(string generatedCode, string messageType,
      Dictionary<string, List<string>> concreteTypesByPolymorphicMessage) {
    if (!concreteTypesByPolymorphicMessage.TryGetValue(messageType, out var concreteTypes) || concreteTypes.Count == 0) {
      return generatedCode;
    }
    var exactCondition = $"if (messageType == typeof({messageType}))";
    var widenedCondition = "if (messageType == typeof(" + messageType + ")"
      + string.Concat(concreteTypes.Select(t => $" || messageType == typeof({t})")) + ")";
    return generatedCode.Replace(exactCondition, widenedCondition);
  }

  /// <summary>
  /// Rewrites a registry entry for a sync receptor: it is registered as <c>ISyncReceptor</c> and handles
  /// a message with <c>Handle</c>, so resolving the async interface found nothing and the worker stage
  /// threw (#1410 follow-up). The entry's delegate stays async because the registry's shape is.
  /// </summary>
  private static string _asSyncReceptorEntry(string entryTemplate, ReceptorInfo receptor) {
    const string asyncCall = "await receptor.HandleAsync((" + PLACEHOLDER_MESSAGE_TYPE + ")msg, ct)";
    const string syncCall = "receptor.Handle((" + PLACEHOLDER_MESSAGE_TYPE + ")msg)";
    var rewritten = entryTemplate.Replace(PLACEHOLDER_RECEPTOR_INTERFACE, StandardInterfaceNames.I_SYNC_RECEPTOR);
    return receptor.IsVoid
      ? rewritten.Replace(asyncCall + ";", syncCall + "; await global::System.Threading.Tasks.Task.CompletedTask;")
      : rewritten.Replace(asyncCall, "await global::System.Threading.Tasks.ValueTask.FromResult(" + syncCall + ")");
  }

  /// <summary>
  /// Generates diagnostic registration code that adds receptor discovery
  /// information to the central WhizbangDiagnostics collection.
  /// Uses template-based generation for IDE support.
  /// Uses assembly-specific namespace to avoid conflicts when multiple assemblies use Whizbang.
  /// </summary>
  private static string _generateDiagnosticsSource(ReceptorCompilationFacts facts, ImmutableArray<ReceptorInfo> receptors) {
    // Determine namespace from assembly name
    var assemblyName = facts.AssemblyName ?? DEFAULT_NAMESPACE;
    var namespaceName = $"{assemblyName}.Generated";

    // Deterministic: wall-clock here would change the compiled output hash every build.
    var timestamp = TemplateUtilities.GetDeterministicBuildStamp(typeof(ReceptorDiscoveryGenerator).Assembly);

    // Load template from embedded resource
    var template = TemplateUtilities.GetEmbeddedTemplate(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        "ReceptorDiscoveryDiagnosticsTemplate.cs"
    );

    // Load diagnostic message snippet
    var messageSnippet = TemplateUtilities.ExtractSnippet(
        typeof(ReceptorDiscoveryGenerator).Assembly,
        TEMPLATE_SNIPPET_FILE,
        "DIAGNOSTIC_MESSAGE_SNIPPET"
    );

    // Generate diagnostic messages using snippet
    var messages = new StringBuilder();
    for (int i = 0; i < receptors.Length; i++) {
      var receptor = receptors[i];
      var responseTypeName = receptor.IsVoid ? "void" : TypeNameUtilities.GetSimpleName(receptor.ResponseType!);
      var generatedCode = messageSnippet
          .Replace(PLACEHOLDER_INDEX, (i + 1).ToString(CultureInfo.InvariantCulture))
          .Replace(PLACEHOLDER_RECEPTOR_NAME, TypeNameUtilities.GetSimpleName(receptor.ClassName))
          .Replace(PLACEHOLDER_MESSAGE_NAME, TypeNameUtilities.GetSimpleName(receptor.MessageType))
          .Replace(PLACEHOLDER_RESPONSE_NAME, responseTypeName);

      messages.Append(TemplateUtilities.IndentCode(generatedCode, "            "));

      // Add blank line between receptors (except after last one)
      if (i < receptors.Length - 1) {
        messages.AppendLine("            message.AppendLine();");
      }
    }

    // Replace template markers
    var result = template;
    result = TemplateUtilities.ReplaceHeaderRegion(typeof(ReceptorDiscoveryGenerator).Assembly, result);
    result = TemplateUtilities.ReplaceRegion(result, REGION_NAMESPACE, $"namespace {namespaceName} {{");
    result = result.Replace(PLACEHOLDER_RECEPTOR_COUNT, receptors.Length.ToString(CultureInfo.InvariantCulture));
    result = result.Replace("{{TIMESTAMP}}", timestamp);
    result = TemplateUtilities.ReplaceRegion(result, "DIAGNOSTIC_MESSAGES", messages.ToString());

    return result;
  }
}

/// <summary>
/// What the receptor sources read from the compilation, as values: the assembly name and the concrete subtypes of
/// every polymorphic message type a receptor handles. Value-equal while those facts are, so an edit that changes
/// none of them leaves the generated sources cached.
/// </summary>
/// <param name="AssemblyName">The compilation's assembly name.</param>
/// <param name="Subtypes">The concrete subtypes of each polymorphic message type a receptor handles.</param>
internal sealed record ReceptorCompilationFacts(string? AssemblyName, EquatableArray<PolymorphicMessageSubtypes> Subtypes) {
  /// <summary>Reads the facts for <paramref name="receptors"/> from <paramref name="compilation"/>.</summary>
  public static ReceptorCompilationFacts From(Compilation compilation, ImmutableArray<ReceptorInfo> receptors) {
    var messageTypes = receptors
        .Where(static r => r.IsPolymorphicMessageType)
        .Select(static r => r.MessageType)
        .Distinct()
        .ToList();
    var index = ConcreteSubtypeIndex.Build(compilation, messageTypes);
    return new(compilation.AssemblyName, [.. messageTypes
        .Select(messageType => new PolymorphicMessageSubtypes(messageType, [.. index.SubtypesOf(messageType)]))]);
  }

  /// <summary>The concrete subtypes of <paramref name="messageType"/>, one of the polymorphic types a receptor handles.</summary>
  public EquatableArray<string> ConcreteSubtypesOf(string messageType) =>
    Subtypes.First(s => s.MessageType == messageType).ConcreteTypes;
}

/// <summary>A polymorphic message type and the concrete types that derive from or implement it.</summary>
/// <param name="MessageType">The fully qualified polymorphic message type.</param>
/// <param name="ConcreteTypes">The fully qualified concrete subtypes, in discovery order.</param>
internal sealed record PolymorphicMessageSubtypes(string MessageType, EquatableArray<string> ConcreteTypes);
