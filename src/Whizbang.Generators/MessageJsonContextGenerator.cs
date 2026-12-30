// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Ledger;
using Whizbang.Generators.Sagas;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithSingleCommand_GeneratesWhizbangJsonContextAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithCommand_GeneratesMessageEnvelopeFactoryAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithMultipleMessages_GeneratesAllFactoriesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_GeneratesGetTypeInfoSwitchAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_GeneratesMessageEnvelopeFactoryMethodAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_GeneratesPropertyHelperMethodAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_GeneratesCoreValueObjectFactoriesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_GeneratesGetTypeInfoInternalMethodAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_ImplementsIJsonTypeInfoResolverAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_ReportsDiagnostic_ForDiscoveredMessageTypeAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithNoMessages_GeneratesOnlyCoreTypesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithNestedNamespaces_GeneratesFullyQualifiedNamesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithNonMessageType_SkipsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithEmptyProject_GeneratesEmptyContextAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:MessageJsonContextGenerator_TypeImplementingBothInterfaces_GeneratesAsCommandAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:MessageJsonContextGenerator_ClassImplementingICommand_GeneratesJsonTypeInfoAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_NoMessageTypes_ReportsDiagnosticWithZeroCountAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithMultipleProperties_GeneratesValidJsonObjectCreatorAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_InternalCommand_SkipsNonPublicTypeAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithNestedCustomType_DiscoversAndGeneratesForBothAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithPrimitiveListProperty_SkipsNestedTypeDiscoveryAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithInternalNestedType_IncludesReferenceButSkipsFactoryAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithGetOnlyProperty_UsesNullSetterAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithRecordStructNestedType_DiscoversStructAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithReadonlyRecordStruct_UsesConstructorInitializationAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextPropertyNameTests.cs</tests>
/// <tests>tests/Whizbang.Core.Tests/Serialization/GeneratedContextJsonPropertyNameTests.cs</tests>
/// <docs>extending/source-generators/json-contexts</docs>
/// Source generator that discovers message types (ICommand, IEvent) and generates
/// WhizbangJsonContext with JsonTypeInfo for AOT-compatible serialization.
/// This context handles message types discovered in the current assembly.
/// Use with WhizbangInfrastructureJsonContext for complete Whizbang serialization support.
/// </summary>
[Generator]
public partial class MessageJsonContextGenerator : IIncrementalGenerator {
  private const string I_COMMAND = "Whizbang.Core.ICommand";
  private const string I_EVENT = "Whizbang.Core.IEvent";
  private const string I_COMPOSITE_EVENT = "Whizbang.Core.Minting.ICompositeEvent";
  private const string WHIZBANG_CORE_ASSEMBLY = "Whizbang.Core";
  private const string JSON_IGNORE_ATTRIBUTE = "System.Text.Json.Serialization.JsonIgnoreAttribute";
  private const string JSON_PROPERTY_NAME_ATTRIBUTE = "System.Text.Json.Serialization.JsonPropertyNameAttribute";

  // The two halves of the emitted RegisterTypeName call; the alias arguments between them
  // differ per call site, the surrounding call does not.
  private const string REGISTER_TYPE_NAME_OPEN = "  global::Whizbang.Core.Serialization.JsonContextRegistry.RegisterTypeName(\n";
  private const string REGISTER_TYPE_NAME_CLOSE = "    MessageJsonContext.Default);";

  private const string IGNORE_ALWAYS = "Always";

  /// <summary>
  /// The condition of the property's <c>[JsonIgnore]</c> as a <c>JsonIgnoreCondition</c> member name:
  /// <c>Always</c> for the attribute without a condition, <see langword="null"/> when the property has
  /// no <c>[JsonIgnore]</c>. An <c>Always</c> property is excluded from the generated JsonTypeInfo; a
  /// conditional one stays in it and is skipped only when writing, as System.Text.Json does.
  /// </summary>
  private static string? _jsonIgnoreCondition(IPropertySymbol property) {
    var attribute = property.GetAttributes().FirstOrDefault(static a => $"{a.AttributeClass}" == JSON_IGNORE_ATTRIBUTE);
    if (attribute is null) {
      return null;
    }
    var condition = attribute.NamedArguments.FirstOrDefault(static n => n.Key == "Condition").Value;
    // The enum's underlying value, named through the enum's own members rather than a copy of them.
    return condition.Type?.GetMembers().OfType<IFieldSymbol>()
        .FirstOrDefault(f => Equals(f.ConstantValue, condition.Value))?.Name
      ?? IGNORE_ALWAYS;
  }

  /// <summary>
  /// The statement that applies a conditional <c>[JsonIgnore]</c> to the property at
  /// <paramref name="index"/>, or <see langword="null"/> when there is nothing to apply. The
  /// predicate is the one System.Text.Json uses for the condition; <c>WhenReading</c> needs no
  /// statement because it does not affect writing, and reads are not filtered by the generated
  /// context.
  /// </summary>
  private static string? _ignoreConditionStatement(PropertyInfo prop, int index) => prop.IgnoreCondition switch {
    "WhenWritingNull" => $"  properties[{index}].ShouldSerialize = ShouldSerializeWhenNotNull;",
    "WhenWritingDefault" => $"  properties[{index}].ShouldSerialize = ShouldSerializeWhenNotDefault<{prop.Type}>;",
    "WhenWriting" => $"  properties[{index}].ShouldSerialize = ShouldSerializeNever;",
    _ => null,
  };

  /// <summary>
  /// The name from the property's own <c>[JsonPropertyName]</c>, or <see langword="null"/> when it has
  /// none. Read from the property symbol itself, as System.Text.Json reads it: an override without
  /// the attribute does not inherit its base property's name.
  /// </summary>
  /// <remarks>
  /// The attribute class is compared through its display string, which renders an unbound (null)
  /// class as empty rather than needing a null check of its own.
  /// </remarks>
  private static string? _jsonPropertyName(IPropertySymbol property) =>
      property.GetAttributes()
          .FirstOrDefault(static a => $"{a.AttributeClass}" == JSON_PROPERTY_NAME_ATTRIBUTE)
          ?.ConstructorArguments.FirstOrDefault().Value as string;

  /// <summary>
  /// <paramref name="value"/> escaped for use between the quotes of a generated C# string literal.
  /// A <c>[JsonPropertyName]</c> value is arbitrary text: a quote or backslash in it must not end the
  /// literal early. (<c>FormatLiteral</c> escapes quotes only when it adds them, so they are added and
  /// then trimmed.)
  /// </summary>
  private static string _stringLiteralContent(string value) {
    var literal = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, quote: true);
    return literal[1..^1];
  }

  /// <summary>
  /// Describes one property for serialization. The one place a property symbol becomes a
  /// <see cref="PropertyInfo"/>, so message, nested and polymorphic types cannot drift apart.
  /// </summary>
  private static PropertyInfo _toPropertyInfo(IPropertySymbol p) => new(
      Name: p.Name,
#pragma warning disable RS0030 // local format keeps UseSpecialTypes (string?/int keywords), which the shared FullyQualifiedWithNullability lacks
      Type: TypeNameUtilities.Display(p.Type, _fullyQualifiedWithNullabilityFormat),
#pragma warning restore RS0030
      IsValueType: _isValueType(p.Type),
      IsInitOnly: p.SetMethod?.IsInitOnly ?? false,
      CanWrite: p.SetMethod != null,
      JsonName: _jsonPropertyName(p),
      IgnoreCondition: _jsonIgnoreCondition(p),
      IsRequired: _isRequiredMember(p),
      IsRequiredKeyword: p.IsRequired,
      InitAccessorOwner: p.SetMethod is { IsInitOnly: true } && _initAccessorIsReachable(p.ContainingType)
        ? TypeNameUtilities.FullyQualified(p.ContainingType)
        : null,
      VectorForm: _storedVectorForm(p));

  /// <summary>
  /// Whether generated code can call an init accessor <paramref name="owner"/> declares through
  /// <c>[UnsafeAccessor]</c>: the accessor is looked up on the exact type the declaration names, which a generic type
  /// or a type nested in one cannot be named as without its type parameters, and a struct would need a by-ref target.
  /// </summary>
  private static bool _initAccessorIsReachable(INamedTypeSymbol owner) {
    for (var type = owner; type is not null; type = type.ContainingType) {
      if (type.IsGenericType || type.TypeKind != TypeKind.Class) {
        return false;
      }
    }
    return true;
  }

  private const string JSON_REQUIRED_ATTRIBUTE = "System.Text.Json.Serialization.JsonRequiredAttribute";

  /// <summary>
  /// Whether a document missing the property is refused rather than read as the property's default: a
  /// <see langword="required"/> member or one carrying <c>[JsonRequired]</c>, as System.Text.Json's own generator
  /// marks them, unless the property's type admits null (#1874).
  /// </summary>
  /// <remarks>
  /// The framework's options omit a null when writing (<c>JsonIgnoreCondition.WhenWritingNull</c>), so a member
  /// that may hold null may legitimately be absent from a document the framework wrote; refusing its absence would
  /// refuse a value read back from its own write. A value type that is not <see cref="Nullable{T}"/> and a reference
  /// annotated as non-nullable are always written.
  /// </remarks>
  private static bool _isRequiredMember(IPropertySymbol property) =>
    (property.IsRequired || property.GetAttributes().Any(static a => $"{a.AttributeClass}" == JSON_REQUIRED_ATTRIBUTE))
    && !_admitsNull(property.Type);

  private static bool _admitsNull(ITypeSymbol type) =>
    type.IsValueType
      ? type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
      : type.NullableAnnotation != NullableAnnotation.NotAnnotated;
  private const string GRAPHQL_NAME_ATTRIBUTE = "HotChocolate.GraphQLNameAttribute";
  private const string WHIZBANG_ID_ATTRIBUTE = "Whizbang.Core.WhizbangIdAttribute";
  private const string WHIZBANG_SERIALIZABLE = "Whizbang.WhizbangSerializableAttribute";

  // Template placeholders
  private const string TEMPLATE_SNIPPET_FILE = "JsonContextSnippets.cs";
  private const string PLACEHOLDER_TYPE_NAME = "__TYPE_NAME__";
  private const string PLACEHOLDER_MESSAGE_ID = "MessageId";
  private const string PLACEHOLDER_FULLY_QUALIFIED_NAME = "__FULLY_QUALIFIED_NAME__";
#pragma warning disable S1144 // Used extensively in template replacement (e.g., lines 562, 943, 1014, 2495)
  private const string PLACEHOLDER_UNIQUE_IDENTIFIER = "__UNIQUE_IDENTIFIER__";
#pragma warning restore S1144
  private const string PLACEHOLDER_GLOBAL = "global::";
  private const string PLACEHOLDER_INDEX = "__INDEX__";
  private const string PLACEHOLDER_PROPERTY_TYPE = "__PROPERTY_TYPE__";
  private const string PLACEHOLDER_PROPERTY_NAME = "__PROPERTY_NAME__";
  private const string PLACEHOLDER_JSON_PROPERTY_NAME = "__JSON_PROPERTY_NAME__";
  private const string PLACEHOLDER_MESSAGE_TYPE = "__MESSAGE_TYPE__";
  private const string PLACEHOLDER_SETTER = "__SETTER__";

  /// <summary>The receiver a property's type info is resolved through: the context itself, or the parameter naming it.</summary>
  private const string PLACEHOLDER_CONTEXT = "__CONTEXT__";

  /// <summary>The parameter a metadata class's static factories receive the context through.</summary>
  private const string METADATA_CLASS_CONTEXT = "context";
  private const string PLACEHOLDER_PARAMETER_NAME = "__PARAMETER_NAME__";
  private const string PLACEHOLDER_ELEMENT_TYPE = "__ELEMENT_TYPE__";
  private const string PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER = "__ELEMENT_UNIQUE_IDENTIFIER__";
  private const string PLACEHOLDER_COLLECTION_DEFINITION = "__COLLECTION_DEFINITION__";
  private const string PLACEHOLDER_COLLECTION_NAME = "__COLLECTION_NAME__";
  private const string PLACEHOLDER_INTERFACE_TYPE = "__INTERFACE_TYPE__";
  private const string PLACEHOLDER_INTERFACE_NAME = "__INTERFACE_NAME__";
  private const string GLOBAL_SYSTEM_PREFIX = "global::System.";
  private const string GLOBAL_WHIZBANG_CORE_IMESSAGE = "global::Whizbang.Core.IMessage";
  private const string GLOBAL_WHIZBANG_CORE_IEVENT = "global::Whizbang.Core.IEvent";
  private const string GLOBAL_WHIZBANG_CORE_ICOMMAND = "global::Whizbang.Core.ICommand";
  private const string INTERFACE_NAME_IMESSAGE = "IMessage";
  private const string INTERFACE_NAME_IEVENT = "IEvent";
  private const string INTERFACE_NAME_ICOMMAND = "ICommand";
  private const string PRAGMA_DISABLE_CS0169 = "#pragma warning disable CS0169  // Field is never used";
  private const string PRAGMA_RESTORE_CS0169 = "#pragma warning restore CS0169";

  /// <summary>
  /// Syntax predicate: admits a class or record with a base list or an attribute, or nested in another type (a possible perspective model).
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsMessageTypeCandidate(SyntaxNode node) =>
      (node is RecordDeclarationSyntax rec &&
          (rec.BaseList?.Types.Any() == true || rec.AttributeLists.Any() || rec.Parent is TypeDeclarationSyntax)) ||
      (node is ClassDeclarationSyntax cls &&
          (cls.BaseList?.Types.Any() == true || cls.AttributeLists.Any() || cls.Parent is TypeDeclarationSyntax));

  /// <summary>
  /// Syntax predicate: admits a class with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Discover message types (commands, events, and types with [WhizbangSerializable])
    // Predicate includes:
    // 1. Records/classes with base types (ICommand, IEvent, IPerspectiveFor, etc.)
    // 2. Records/classes with attributes ([WhizbangSerializable], [GraphQLName], etc.)
    // 3. Nested records/classes (potential perspective models like ChatSession.ChatSessionModel)
    var messageTypes = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsMessageTypeCandidate(node),
        transform: static (ctx, ct) => _extractMessageTypeInfo(ctx, ct)
    ).Where(static info => info is not null);

    // Discover the message types this assembly CONSUMES that live in referenced assemblies: event
    // types from perspective interfaces (IPerspectiveFor<TModel, TEvent1, TEvent2, ...>) and message
    // types from receptor interfaces (IReceptor<TMessage>, ISyncReceptor<TMessage>, ...). These are
    // often in a shared contracts assembly that the syntactic predicate can't see, but classes in this
    // assembly name them as type arguments, which semantic analysis resolves. Perspective events are
    // required for drain mode's DeserializeStreamEvents; handled message types must be resolvable by
    // this assembly's own context because a composite's inner list is polymorphic IMessage (#915).
    var perspectiveEventTypes = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractConsumedMessageTypes(ctx, ct)
    ).Where(static info => !info.IsDefaultOrEmpty)
     .SelectMany(static (arr, _) => arr);

    // Composites declared in referenced assemblies (#915). A consumer that handles only a composite's
    // inner events never names the composite, yet it receives the composite on the wire and stores it
    // as an ordinary inbox row before fanning it out at dispatch, so its own context must carry the
    // composite's metadata. The contract assembly's own context cannot be relied on: its module
    // initializer runs only when code in that assembly first runs, which can be after this service's
    // JSON options were built. Which inner types a composite carries is not knowable at compile time,
    // so every concrete public composite in a referenced assembly that builds on Whizbang is included.
    var referencedComposites = context.CompilationProvider
        .Select(static (compilation, ct) => _discoverReferencedComposites(compilation, ct));

    // Rename platform (P1): read the committed .whizbang/pinned-type-ledger.json (AdditionalFiles) and flatten it
    // into former-name → current-name aliases. Empty when no ledger is present, so the feature is opt-in per project.
    var renameAliases = context.AdditionalTextsProvider
        .Where(static f => PinnedTypeLedger.IsLedgerPath(f.Path))
        .Select(static (f, ct) => _readLedgerAliases(f, ct))
        .SelectMany(static (aliases, _) => aliases)
        .Collect();

    // Synthesize the saga event types the SAGA generator will emit into this assembly. Source
    // generators never observe each other's output, so the nine nested event classes a [Saga] type
    // gains do not exist in the compilation this generator reads — without synthesis the consumer's
    // own MessageJsonContext carries no JsonTypeInfo for its own saga events and the first
    // InitiateSagaAsync throws NotSupportedException at serialization. The [Saga] attribute alone
    // determines the shapes (see SagaEventShapes), so they can be described without the symbols.
    var sagaEventTypes = context.SyntaxProvider
        .ForAttributeWithMetadataName(
            SagaEventShapes.SAGA_ATTRIBUTE,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, ct) => _extractSagaEventTypes(ctx, ct))
        .Where(static arr => !arr.IsDefaultOrEmpty)
        .SelectMany(static (arr, _) => arr);

    var genericSagaEventTypes = context.SyntaxProvider
        .ForAttributeWithMetadataName(
            SagaEventShapes.SAGA_ATTRIBUTE_GENERIC,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, ct) => _extractSagaEventTypes(ctx, ct))
        .Where(static arr => !arr.IsDefaultOrEmpty)
        .SelectMany(static (arr, _) => arr);

    var allSagaEventTypes = sagaEventTypes.Collect()
        .Combine(genericSagaEventTypes.Collect())
        .Select(static (pair, _) => pair.Left.AddRange(pair.Right));

    // Analyze the discovered types against the compilation, and generate from the analysis. The compilation is a
    // new object on every edit, so it is read in this step and nowhere downstream: the analysis is a value, equal
    // while the types it describes are, and an edit that changes none of them leaves the generated context cached.
    var analysis = messageTypes.Collect()
        .Combine(perspectiveEventTypes.Collect())
        .Combine(allSagaEventTypes)
        .Combine(referencedComposites)
        .Combine(context.CompilationProvider)
        .Select(static (all, _) => {
          var ((((discovered, consumed), sagaEvents), composites), compilation) = all;
          // Merge message types (nullable-filtered) with perspective event types (non-nullable)
          var messages = discovered.Where(static m => m is not null).Select(static m => m!).ToImmutableArray();
          // Saga events lead: _analyzeJsonContext dedupes by fully qualified name keeping the
          // FIRST entry, and the synthesized description is the complete one. A consumer who also
          // hand-restated a saga event partial (a known workaround) would otherwise contribute a
          // property-less duplicate that wins and silently drops every property from the wire.
          var combined = sagaEvents.Select(static e => e.Type).ToImmutableArray()
              .AddRange(messages)
              .AddRange(consumed)
              .AddRange(composites);
          var sagaInheritance = sagaEvents.SelectMany(static e => e.Inheritance).ToImmutableArray();
          return _analyzeJsonContext(combined, compilation, sagaInheritance);
        });

    // Generate WhizbangJsonContext from the analysis
    context.RegisterSourceOutput(
        analysis.Combine(renameAliases),
        static (ctx, all) => _generateWhizbangJsonContext(ctx, all.Left, all.Right));
  }

  /// <summary>
  /// Describes the nine event classes the saga generator will emit into a <c>[Saga]</c>-marked
  /// partial class, as <see cref="JsonMessageTypeInfo"/> entries the JSON context generator can emit
  /// metadata for. Returns empty when the saga type could not carry generated public nested types
  /// (non-public, generic, or a non-public containing type), since the generated context — which is
  /// public — could not reference them.
  /// </summary>
  /// <docs>fundamentals/sagas/whizbang-sagas</docs>
  private static ImmutableArray<SagaSynthesizedEvent> _extractSagaEventTypes(
      GeneratorAttributeSyntaxContext context,
      CancellationToken ct) {

    if (context.TargetSymbol is not INamedTypeSymbol sagaType || sagaType.IsGenericType) {
      return [];
    }

    // The generated JsonTypeInfo lives in a public context class, so every link in the containment
    // chain must be public for the emitted code to compile.
    if (!_isPubliclyReachable(sagaType)) {
      return [];
    }

    // ForAttributeWithMetadataName only yields a context that carries at least one matching attribute.
    var attribute = context.Attributes[0];

    var includeHooks = _readIncludeHooks(attribute);

    // [Saga<TEventBase>] supplies the base explicitly; [Saga] falls back to SagaEventBase. Either way
    // the base is a real referenced type, so its properties (MessageId, OccurredAt, correlation ids,
    // plus whatever a consumer's own base adds) come from the semantic model.
    var eventBase = attribute.AttributeClass is { TypeArguments.Length: 1 } &&
                    attribute.AttributeClass.TypeArguments[0] is INamedTypeSymbol explicitBase
        ? explicitBase
        : context.SemanticModel.Compilation.GetTypeByMetadataName(SagaEventShapes.DEFAULT_EVENT_BASE);

    var baseProperties = eventBase is null
        ? []
        : _extractPropertiesFromType(eventBase);

    var sagaFullyQualifiedName = TypeNameUtilities.FullyQualified(sagaType);
    var sagaClrTypeName = _getClrTypeName(sagaType);

    // Inheritance the event base contributes (its own base chain and interfaces), computed once and
    // re-pointed at each event below — every emitted event inherits exactly this set.
    var inheritedFromBase = eventBase is null ? [] : _extractInheritanceInfo(eventBase);

    var builder = ImmutableArray.CreateBuilder<SagaSynthesizedEvent>();
    foreach (var shape in SagaEventShapes.All) {
      ct.ThrowIfCancellationRequested();

      if (shape.IsHookEvent && !includeHooks) {
        continue;
      }

      var eventFullyQualifiedName = $"{sagaFullyQualifiedName}.{shape.ClassName}";

      builder.Add(new SagaSynthesizedEvent(
          Type: new JsonMessageTypeInfo(
              FullyQualifiedName: eventFullyQualifiedName,
              ClrTypeName: $"{sagaClrTypeName}+{shape.ClassName}",
              SimpleName: shape.ClassName,
              IsCommand: false,
              IsEvent: true,
              IsSerializable: false,
              IsComposite: false,
              Properties: _mergeSagaEventProperties(shape, baseProperties),
              ConstructorArgumentCount: 0),
          Inheritance: [.. _synthesizeSagaEventInheritance(
              eventFullyQualifiedName, eventBase, inheritedFromBase, shape, context.SemanticModel.Compilation)]));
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
  /// The saga attribute's <c>IncludeHooks</c> named argument; <see langword="true"/> when it is not set.
  /// The last occurrence wins.
  /// </summary>
  private static bool _readIncludeHooks(AttributeData attribute) {
    var includeHooks = true;
    foreach (var namedArgument in attribute.NamedArguments) {
      if (namedArgument.Key == SagaEventShapes.INCLUDE_HOOKS_ARGUMENT && namedArgument.Value.Value is bool value) {
        includeHooks = value;
      }
    }
    return includeHooks;
  }

  /// <summary>
  /// A saga event class the saga generator will emit, described both as a serializable type and as a
  /// set of polymorphic base relationships. The two travel together because neither can be recovered
  /// from the compilation — the class does not exist in it yet.
  /// </summary>
  private sealed record SagaSynthesizedEvent(
      JsonMessageTypeInfo Type,
      EquatableArray<InheritanceInfo> Inheritance);

  /// <summary>
  /// Builds the polymorphic base relationships for one emitted saga event, matching what
  /// <see cref="_extractInheritanceInfo"/> returns for a hand-written class of the same shape: the
  /// event base itself, everything the event base inherits or implements, and the saga contract
  /// interface the emitted class carries (plus that interface's own bases). Without this the events
  /// serialize fine on their own but are missing from every generated <c>CreatePolymorphic_*</c>
  /// list, so a member typed as the event base or a saga contract interface would not resolve them.
  ///
  /// <para>Every saga names its event classes identically, so two sagas in one assembly collide on
  /// the simple-name discriminator — see <see cref="_assignPolymorphicDiscriminators"/>, which is
  /// what makes registering them here safe.</para>
  /// </summary>
  private static ImmutableArray<InheritanceInfo> _synthesizeSagaEventInheritance(
      string eventFullyQualifiedName,
      INamedTypeSymbol? eventBase,
      InheritanceInfo[] inheritedFromBase,
      SagaEventShape shape,
      Compilation compilation) {

    var builder = ImmutableArray.CreateBuilder<InheritanceInfo>();

    if (eventBase is not null) {
      var eventBaseName = TypeNameUtilities.FullyQualified(eventBase);
      if (!_isInheritanceChainTerminator(eventBaseName)) {
        builder.Add(new InheritanceInfo(eventFullyQualifiedName, eventBaseName, IsInterface: false));
      }
    }

    // The base's own relationships are the event's too — same names, new derived type.
    foreach (var inherited in inheritedFromBase) {
      builder.Add(new InheritanceInfo(eventFullyQualifiedName, inherited.BaseTypeName, inherited.IsInterface));
    }

    var marker = compilation.GetTypeByMetadataName(shape.MarkerInterface);
    if (marker is not null) {
      foreach (var iface in new[] { marker }.Concat(marker.AllInterfaces)) {
        var interfaceName = TypeNameUtilities.FullyQualified(iface);
        if (_isPolymorphicBaseInterface(interfaceName)) {
          builder.Add(new InheritanceInfo(eventFullyQualifiedName, interfaceName, IsInterface: true));
        }
      }
    }

    return builder.ToImmutable();
  }

  /// <summary>
  /// Merges the properties the saga generator declares on an event class with those it inherits from
  /// the event base. Declared properties win a name collision, matching C# member hiding.
  ///
  /// <para>Ordering matches what <see cref="_getAllPropertiesIncludingInherited"/> produces for a
  /// hand-written type of the same shape: inherited group first, then the declaring type's own group,
  /// each group in REVERSE source order (that helper reverses a derived-then-base list wholesale). The
  /// base group already arrives that way — it comes from the same helper — so only the shape table's
  /// own entries, which are written in emission order for readability, need flipping. Getting this
  /// right makes the emitted metadata byte-identical to the hand-written equivalent rather than merely
  /// equivalent, so saga events serialize with the same key order as every other message.</para>
  /// </summary>
  private static PropertyInfo[] _mergeSagaEventProperties(SagaEventShape shape, PropertyInfo[] baseProperties) {
    // Enumerable.Reverse, spelled out: the instance-method form would bind to Array.Reverse and
    // reorder the shared static shape table in place.
    //
    // RCS1196 ("call extension method as instance method") rewrites this to
    // shape.Properties.Reverse() and is wrong here for exactly the reason above. It is disabled
    // rather than merely reverted because an automated sweep reapplies it on every run: this time
    // the receiver was an array so it failed loudly as CS0023 (Array.Reverse returns void), but on
    // a List<T> the same rewrite compiles and silently reorders shared state.
#pragma warning disable RCS1196
    var declared = Enumerable.Reverse(shape.Properties)
        .Select(p => new PropertyInfo(
            Name: p.Name,
            Type: p.Type,
            IsValueType: p.IsValueType,
            IsInitOnly: false,
            CanWrite: true))
        .ToArray();
#pragma warning restore RCS1196

    var declaredNames = new HashSet<string>(declared.Select(p => p.Name), StringComparer.Ordinal);
    return [.. baseProperties.Where(p => !declaredNames.Contains(p.Name)), .. declared];
  }

  /// <summary>Parses a ledger additional file into rename aliases. Returns empty on a missing/blank/malformed ledger.</summary>
  private static ImmutableArray<RenameAlias> _readLedgerAliases(AdditionalText file, System.Threading.CancellationToken ct) {
    var ledger = PinnedTypeLedger.TryParse(file.GetText(ct)?.ToString());
    return ledger is null ? [] : [.. ledger.ToRenameAliases()];
  }

  /// <summary>
  /// Symbol display format that includes nullable reference type annotations.
  /// This is critical for generating correct nullable-aware code in CS8619/CS8603 scenarios.
  /// </summary>
  private static readonly SymbolDisplayFormat _fullyQualifiedWithNullabilityFormat = new(
      globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
      typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
      genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
      miscellaneousOptions: SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier |
                            SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

  /// <summary>
  /// Gets the correct typeof() expression for a property based on its type and whether it's a value type.
  /// For nullable value types (decimal?), keeps the '?' to get typeof(decimal?).
  /// For nullable reference types (string?), strips the '?' to get typeof(string) since typeof(string?) is invalid C#.
  /// </summary>
  /// <param name="prop">Property information including type name and value type status</param>
  /// <returns>Type name suitable for typeof() expression</returns>
  private static string _getTypeOfExpression(PropertyInfo prop) {
    // If the type has a nullable marker '?'
    if (prop.Type.EndsWith("?", StringComparison.Ordinal)) {
      if (prop.IsValueType) {
        // Nullable value type: typeof(decimal?) is valid - keep the '?'
        return prop.Type;
      } else {
        // Nullable reference type: typeof(string?) is invalid - strip the '?'
        return prop.Type[..^1];
      }
    }

    // Non-nullable type - use as-is
    return prop.Type;
  }

  /// <summary>
  /// Determines if a type symbol represents a value type (struct, enum, primitive).
  /// This includes Nullable&lt;T&gt; where T is a value type.
  /// Used to determine correct typeof() expression for nullable types.
  /// </summary>
  /// <param name="typeSymbol">The type symbol to check</param>
  /// <returns>True if the type is a value type or Nullable&lt;T&gt; where T is a value type</returns>
  private static bool _isValueType(ITypeSymbol typeSymbol) {
    // Nullable<T> needs no separate arm: it is itself a struct, so IsValueType already answers
    // true for int?, DateTime?, and every other nullable value type. A second check against
    // System_Nullable_T underneath this one is unreachable.
    return typeSymbol.IsValueType;
  }

  /// <summary>
  /// Gets the CLR-format type name for runtime type resolution.
  /// CLR uses "+" for nested types instead of "." (which is C# syntax).
  /// E.g., "MyApp.AuthContracts+LoginCommand" instead of "MyApp.AuthContracts.LoginCommand"
  /// </summary>
  /// <param name="symbol">The type symbol</param>
  /// <returns>CLR-format type name without global:: prefix</returns>
  /// <summary>
  /// The CLR type name, through the shared helper only. This was a private re-implementation of
  /// the <c>+</c> rendering (issue #697 audit): same output for non-generic types, a second place
  /// to drift, and no generic arity, where the runtime mirror (<c>Type.FullName</c>) carries it.
  /// </summary>
  private static string _getClrTypeName(INamedTypeSymbol symbol) => TypeNameUtilities.BuildClrTypeName(symbol);

  /// <summary>
  /// Determines the message kind for diagnostic reporting.
  /// </summary>
  private static string _getMessageKind(JsonMessageTypeInfo message) {
    if (message.IsCommand) {
      return "command";
    }
    if (message.IsEvent) {
      return "event";
    }
    return "serializable type";
  }

  /// <summary>
  /// Extracts message type information from syntax node using semantic analysis.
  /// Returns null if the node is not a serializable type.
  /// Discovers: ICommand, IEvent, [WhizbangSerializable], [GraphQLName], and perspective model types.
  /// </summary>
  private static JsonMessageTypeInfo? _extractMessageTypeInfo(
      GeneratorSyntaxContext context,
      CancellationToken ct) {

    // Predicate guarantees node is RecordDeclarationSyntax or ClassDeclarationSyntax (both inherit from TypeDeclarationSyntax)
    // Defensive guard: throws if Roslyn returns null (indicates compiler bug)
    // See RoslynGuards.cs for rationale - no branch created, eliminates coverage gap
    var typeSymbol = RoslynGuards.GetTypeSymbolFromNode(context.Node, context.SemanticModel, ct);

    // Skip non-public types - generated code can't access them
    if (typeSymbol.DeclaredAccessibility != Accessibility.Public) {
      return null;
    }

    // Skip abstract types - they cannot be instantiated for deserialization, so the generated
    // JsonTypeInfo object factory would fail to compile (CS0144). Only concrete wire types are
    // serialized; e.g. an abstract CompositeEventBase is never on the wire — only its concrete
    // subclasses are (discovered separately and registered as IMessage derived types).
    if (typeSymbol.IsAbstract) {
      return null;
    }

    // Check if implements ICommand or IEvent
    bool isCommand = typeSymbol.AllInterfaces.Any(i =>
        TypeNameUtilities.FullyQualified(i) == $"global::{I_COMMAND}");

    bool isEvent = typeSymbol.AllInterfaces.Any(i =>
        TypeNameUtilities.FullyQualified(i) == $"global::{I_EVENT}");

    // Check if implements ICompositeEvent — a wire-only event that fans out into inner events at the
    // receiver. Composites implement IMessage (NOT IEvent), so without explicit discovery they are
    // neither serialized nor registered as an IMessage derived type, and MessageEnvelope<ICompositeEvent>
    // fails to round-trip. They must register as IMessage but NOT as IEvent (never persisted).
    bool isComposite = typeSymbol.AllInterfaces.Any(i =>
        TypeNameUtilities.FullyQualified(i) == $"global::{I_COMPOSITE_EVENT}");

    // Check if marked with [WhizbangSerializable] attribute
    bool isSerializable = typeSymbol.GetAttributes()
        .Any(a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, $"global::{WHIZBANG_SERIALIZABLE}"));

    // Check if marked with [GraphQLName] attribute (implies GraphQL serialization needed)
    bool hasGraphQLName = typeSymbol.GetAttributes()
        .Any(a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, $"global::{GRAPHQL_NAME_ATTRIBUTE}"));

    // Check if this type is a perspective model (used as TModel in IPerspectiveFor<TModel, ...>)
    // Look for sibling or nested types that implement IPerspectiveFor<ThisType, ...>
    bool isPerspectiveModel = _isPerspectiveModelType(typeSymbol);

    // Type must be a command, event, composite event, explicitly marked as serializable, has GraphQL attribute, or is a perspective model
    if (!isCommand && !isEvent && !isComposite && !isSerializable && !hasGraphQLName && !isPerspectiveModel) {
      // Check if this type IS a perspective class (implements IPerspectiveBase<TModel, TEvent>)
      // If so, extract TModel and return its type info for JSON serialization
      // This handles the case where TModel is a plain record with no base types/attributes
      // that would otherwise be filtered out by the syntactic predicate
      var perspectiveModelInfo = _extractPerspectiveModelFromPerspectiveClass(typeSymbol);
      return perspectiveModelInfo;
    }

    // A generic declaration is an open type: it has no closed form to name a JsonTypeInfo for (#1481). A generic
    // perspective class still names its model above, which is why this check comes after that path.
    if (typeSymbol.IsGenericType) {
      return null;
    }

    return _buildMessageTypeInfo(typeSymbol, isCommand, isEvent, isSerializable, isComposite, isPerspectiveModel);
  }

  /// <summary>
  /// Reports diagnostics for each discovered message type.
  /// </summary>
  private static void _reportMessageTypeDiagnostics(SourceProductionContext context, ImmutableArray<JsonMessageTypeInfo> messages) {
    foreach (var message in messages) {
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.JsonSerializableTypeDiscovered,
          Location.None,
          message.SimpleName,
          _getMessageKind(message)
      ));
    }
  }

  /// <summary>
  /// Reports diagnostics for discovered nested types.
  /// </summary>
  private static void _reportTypeDiscoveryDiagnostics(SourceProductionContext context, ImmutableArray<JsonMessageTypeInfo> types, string kind) {
    foreach (var type in types) {
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.JsonSerializableTypeDiscovered,
          Location.None,
          type.SimpleName,
          kind
      ));
    }
  }

  /// <summary>
  /// Reports diagnostics for discovered collection and special types.
  /// </summary>
  private static void _reportCollectionTypeDiagnostics(
      SourceProductionContext context,
      ImmutableArray<ListTypeInfo> listTypes,
      ImmutableArray<ReadOnlyListTypeInfo> iReadOnlyListTypes,
      ImmutableArray<ArrayTypeInfo> arrayTypes,
      ImmutableArray<DictionaryTypeInfo> dictionaryTypes,
      ImmutableArray<JsonEnumInfo> enumTypes) {

    foreach (var t in listTypes) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.JsonSerializableTypeDiscovered, Location.None, $"List<{t.ElementSimpleName}>", "collection type"));
    }
    foreach (var t in iReadOnlyListTypes) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.JsonSerializableTypeDiscovered, Location.None, $"{t.CollectionName}<{t.ElementSimpleName}>", "collection interface type"));
    }
    foreach (var t in arrayTypes) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.JsonSerializableTypeDiscovered, Location.None, $"{t.ElementSimpleName}[]", "array type"));
    }
    foreach (var t in dictionaryTypes) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.JsonSerializableTypeDiscovered, Location.None, $"Dictionary<{t.KeyTypeName}, {t.ValueSimpleName}>", "dictionary type"));
    }
    foreach (var t in enumTypes) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.JsonSerializableTypeDiscovered, Location.None, t.SimpleName, "enum type"));
    }
  }

  /// <summary>
  /// Discovers and merges polymorphic types from both message inheritance and property analysis.
  /// </summary>
  private static ImmutableArray<PolymorphicTypeInfo> _discoverAndMergePolymorphicTypes(
      ImmutableArray<JsonMessageTypeInfo> messages,
      ImmutableArray<PolymorphicTypeInfo> propertyPolymorphicTypes,
      Compilation compilation,
      ImmutableArray<InheritanceInfo> synthesizedInheritance) {

    var allInheritanceInfo = _collectAllInheritanceInfo(messages, compilation).AddRange(synthesizedInheritance);
    var synthesizedDerivedTypes = new HashSet<string>(
        synthesizedInheritance.Select(i => i.DerivedTypeName), StringComparer.Ordinal);
    var messagePolymorphicTypes = _buildPolymorphicRegistry(
        allInheritanceInfo, compilation, synthesizedDerivedTypes);

    // Merge: property-derived types take precedence (they have [JsonDerivedType] attributes)
    var polymorphicTypeDict = new Dictionary<string, PolymorphicTypeInfo>();
    foreach (var polyType in messagePolymorphicTypes) {
      polymorphicTypeDict[polyType.BaseTypeName] = polyType;
    }
    foreach (var polyType in propertyPolymorphicTypes) {
      polymorphicTypeDict[polyType.BaseTypeName] = polyType;
    }
    return [.. polymorphicTypeDict.Values];
  }

  /// <summary>
  /// Reads, from the compilation, everything the generated JSON context needs beyond the discovered types: the nested
  /// types their properties use, the enums among them, and the polymorphic base types with their derived types.
  /// </summary>
  private static JsonContextAnalysis _analyzeJsonContext(
      ImmutableArray<JsonMessageTypeInfo> allMessages,
      Compilation compilation,
      ImmutableArray<InheritanceInfo> synthesizedInheritance) {

    // Deduplicate messages by FullyQualifiedName — perspective models can be discovered
    // through both the nested type path (syntactic predicate) and the perspective class
    // extraction path (_extractPerspectiveModelFromPerspectiveClass), producing duplicates.
    var seen = new HashSet<string>();
    var messages = allMessages.Where(m => seen.Add(m.FullyQualifiedName)).ToImmutableArray();

    // Discover nested custom types used in message properties
    var (nestedTypes, propertyPolymorphicTypes) = _discoverNestedTypes(messages, compilation);

    // Combine messages and nested types for code generation
    var allTypes = messages.Concat(nestedTypes).ToImmutableArray();

    // Discover and merge polymorphic types
    var polymorphicTypes = _discoverAndMergePolymorphicTypes(
        messages, propertyPolymorphicTypes, compilation, synthesizedInheritance);

    // A model found by two discovery paths may be kept from the one that did not recognize it as a model, so the
    // models are read from every entry, before deduplication.
    var models = allMessages.Where(static m => m.IsPerspectiveModel).Select(static m => m.FullyQualifiedName);
    var reading = _requiredMemberReadings(messages, allTypes, polymorphicTypes, [.. models]);

    var analysis = new JsonContextAnalysis(
        compilation.AssemblyName,
        [.. messages.Select(m => _withReading(m, reading))],
        [.. nestedTypes.Select(t => _withReading(t, reading))],
        [.. _discoverEnumTypes(allTypes, compilation)],
        [.. polymorphicTypes]);
    // #3248: the framework-package build (Whizbang.Generators.FrameworkPackage, which defines the symbol) leaves the bases
    // consumers extend to their own contexts; the consumer build generates from the analysis as read.
#if WHIZBANG_FRAMEWORK_PACKAGE
    return _leavingOpenBasesToConsumers(analysis, [.. propertyPolymorphicTypes.Select(static p => p.BaseTypeName)]);
#else
    return analysis;
#endif
  }

#if WHIZBANG_FRAMEWORK_PACKAGE
  /// <summary>
  /// The analysis without the package's open bases (#3248): a base its own messages derive from, which consumers extend
  /// (the default saga event base, the saga contract interfaces). A consumer's generated context describes such a base
  /// with the consumer's derived types; the package's context describing it too, knowing only the package's derived
  /// types, would answer first and read a consumer's event through the base as the base. So the package describes
  /// neither the base polymorphically nor, when it is a message itself, the base's own metadata and wire names: a base is
  /// never sent as itself. A polymorphic property's declared derived types are the package's own and are kept. The
  /// catalog is a separate generator and still lists the base.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/FrameworkPackageGeneratorsTests.cs:AnOpenBaseThePackageDeclares_IsLeftToItsConsumersContexts_AndStaysCatalogedAsync</tests>
  private static JsonContextAnalysis _leavingOpenBasesToConsumers(
      JsonContextAnalysis analysis, HashSet<string> propertyPolymorphicBases) {
    var openBases = new HashSet<string>(
      analysis.PolymorphicTypes.Select(static p => p.BaseTypeName).Where(b => !propertyPolymorphicBases.Contains(b)),
      StringComparer.Ordinal);
    return analysis with {
      Messages = [.. analysis.Messages.Where(m => !openBases.Contains(m.FullyQualifiedName))],
      PolymorphicTypes = [.. analysis.PolymorphicTypes.Where(p => !openBases.Contains(p.BaseTypeName))],
    };
  }
#endif

  private static JsonMessageTypeInfo _withReading(JsonMessageTypeInfo type, Dictionary<string, RequiredMemberReading> reading) =>
    reading.TryGetValue(type.FullyQualifiedName, out var r) ? type with { RequiredMembers = r } : type;

  /// <summary>
  /// Decides how each type's reader treats a missing required member (#1874): refused on a type only perspective
  /// models reach, reported (read as its default, and declared to the startup check) on a type a perspective model
  /// shares with an event, a command or another message, and tolerated, by omission from the result, everywhere else.
  /// </summary>
  /// <remarks>
  /// One JsonTypeInfo serves a type wherever it appears, so a type an event carries cannot be strict inside a row and
  /// tolerant inside the event. History wins: a replay must never fail because a later change added
  /// <see langword="required"/>. A type is reached through its properties, collection elements and dictionary values
  /// (as nested-type discovery reads them) and through the derived types of a polymorphic property.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextRequiredMemberTests.cs</tests>
  private static Dictionary<string, RequiredMemberReading> _requiredMemberReadings(
      ImmutableArray<JsonMessageTypeInfo> messages,
      ImmutableArray<JsonMessageTypeInfo> allTypes,
      ImmutableArray<PolymorphicTypeInfo> polymorphicTypes,
      HashSet<string> models) {
    var byName = allTypes.ToDictionary(static t => t.FullyQualifiedName, StringComparer.Ordinal);
    var derivedByBase = polymorphicTypes.ToDictionary(static p => p.BaseTypeName, static p => p.DerivedTypes, StringComparer.Ordinal);
    var isRow = messages.ToLookup(m => models.Contains(m.FullyQualifiedName));
    var rows = _reachableFrom(isRow[true], byName, derivedByBase);
    var history = _reachableFrom(isRow[false], byName, derivedByBase);
    return rows.ToDictionary(
      static name => name,
      name => history.Contains(name) ? RequiredMemberReading.Reported : RequiredMemberReading.Refused,
      StringComparer.Ordinal);
  }

  /// <summary>The names of <paramref name="roots"/> and every discovered type their properties reach.</summary>
  private static HashSet<string> _reachableFrom(
      IEnumerable<JsonMessageTypeInfo> roots,
      Dictionary<string, JsonMessageTypeInfo> byName,
      Dictionary<string, EquatableArray<string>> derivedByBase) {
    var reached = new HashSet<string>(StringComparer.Ordinal);
    var pending = new Stack<JsonMessageTypeInfo>();
    foreach (var root in roots) {
      reached.Add(root.FullyQualifiedName);
      pending.Push(root);
    }
    while (pending.Count > 0) {
      foreach (var property in pending.Pop().Properties) {
        // Every property names a type: a collection's element when it is one, the property's own type otherwise.
        var name = _extractElementType(property.Type) ?? property.Type.TrimEnd('?');
        IEnumerable<string> names = derivedByBase.TryGetValue(name, out var derived) ? [.. derived] : [name];
        foreach (var candidate in names) {
          if (byName.TryGetValue(candidate, out var type) && reached.Add(candidate)) {
            pending.Push(type);
          }
        }
      }
    }
    return reached;
  }

  /// <summary>
  /// Generates WhizbangJsonContext.g.cs with JsonTypeInfo objects for all discovered message types
  /// and Whizbang core types (MessageId, CorrelationId, etc.).
  /// </summary>
  private static void _generateWhizbangJsonContext(
      SourceProductionContext context,
      JsonContextAnalysis analysis,
      ImmutableArray<RenameAlias> renameAliases) {

    ImmutableArray<JsonMessageTypeInfo> messages = [.. analysis.Messages];
    ImmutableArray<JsonMessageTypeInfo> nestedTypes = [.. analysis.NestedTypes];

    // Report that generator is running
    context.ReportDiagnostic(Diagnostic.Create(
        DiagnosticDescriptors.MessageJsonContextRunning,
        Location.None,
        analysis.AssemblyName ?? "Unknown",
        messages.Length
    ));

    _reportMessageTypeDiagnostics(context, messages);
    _reportTypeDiscoveryDiagnostics(context, nestedTypes, "nested type");

    // Combine messages and nested types for code generation
    var allTypes = messages.Concat(nestedTypes).ToImmutableArray();

    // Discover collection and special types
    var listTypes = _discoverListTypes(allTypes);
    var iReadOnlyListTypes = _discoverIReadOnlyListTypes(allTypes);
    var arrayTypes = _discoverArrayTypes(allTypes);
    var dictionaryTypes = _discoverDictionaryTypes(allTypes);
    ImmutableArray<JsonEnumInfo> enumTypes = [.. analysis.EnumTypes];

    // Report collection/special type diagnostics
    _reportCollectionTypeDiagnostics(context, listTypes, iReadOnlyListTypes, arrayTypes, dictionaryTypes, enumTypes);

    ImmutableArray<PolymorphicTypeInfo> polymorphicTypes = [.. analysis.PolymorphicTypes];
    foreach (var polyType in polymorphicTypes) {
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.PolymorphicBaseTypeDiscovered,
          Location.None,
          polyType.BaseSimpleName,
          polyType.DerivedTypes.Length
      ));
    }

    // Determine namespace from assembly name
    var assemblyName = analysis.AssemblyName ?? "Whizbang.Core";
    var namespaceName = $"{assemblyName}.Generated";

    // Load template
    var assembly = typeof(MessageJsonContextGenerator).Assembly;
    var template = TemplateUtilities.GetEmbeddedTemplate(assembly, "WhizbangJsonContextTemplate.cs");

    // Replace NAMESPACE region with assembly-specific namespace
    template = TemplateUtilities.ReplaceRegion(template, "NAMESPACE", $"namespace {namespaceName};");

    // Replace HEADER region with timestamp
    template = TemplateUtilities.ReplaceHeaderRegion(assembly, template);

    // Generate lazy fields (messages + nested types + lists + ireadonlylists + arrays + dictionaries + enums + polymorphic)
    var lazyFields = new System.Text.StringBuilder();
    lazyFields.Append(_generateLazyFields(assembly, allTypes));
    lazyFields.Append(_generateListLazyFields(assembly, listTypes));
    lazyFields.Append(_generateIReadOnlyListLazyFields(assembly, iReadOnlyListTypes));
    lazyFields.Append(_generateArrayLazyFields(assembly, arrayTypes));
    lazyFields.Append(_generateDictionaryLazyFields(assembly, dictionaryTypes));
    lazyFields.Append(_generateEnumLazyFields(assembly, enumTypes));
    lazyFields.Append(_generatePolymorphicLazyFields(assembly, polymorphicTypes));

    // Generate factory methods (messages + lists + ireadonlylists + arrays + dictionaries + enums + polymorphic)
    var factories = new System.Text.StringBuilder();
    factories.Append(_generateMessageTypeFactories(assembly, allTypes));
    factories.Append(_generateListFactories(assembly, listTypes));
    factories.Append(_generateIReadOnlyListFactories(assembly, iReadOnlyListTypes));
    factories.Append(_generateArrayFactories(assembly, arrayTypes));
    factories.Append(_generateDictionaryFactories(assembly, dictionaryTypes));
    factories.Append(_generateEnumFactories(assembly, enumTypes));
    factories.Append(_generatePolymorphicFactories(assembly, polymorphicTypes));

    // Discover WhizbangId converters by examining message property types
    var converters = _discoverWhizbangIdConverters(allTypes);

    // Generate and replace each region
    template = TemplateUtilities.ReplaceRegion(template, "LAZY_FIELDS", lazyFields.ToString());
    template = TemplateUtilities.ReplaceRegion(template, "LAZY_PROPERTIES", _generateInterfaceProperties(assembly, allTypes));
    template = TemplateUtilities.ReplaceRegion(template, "ASSEMBLY_AWARE_HELPER", _generateAssemblyAwareHelper(assembly, converters, messages, analysis.AssemblyName, renameAliases));
    template = TemplateUtilities.ReplaceRegion(template, "GET_DISCOVERED_TYPE_INFO", _generateGetTypeInfo(assembly,
      new JsonTypeCollections(allTypes, listTypes, iReadOnlyListTypes, arrayTypes, dictionaryTypes, enumTypes, polymorphicTypes)));
    template = TemplateUtilities.ReplaceRegion(template, "HELPER_METHODS", _generateHelperMethods(assembly));
    template = TemplateUtilities.ReplaceRegion(template, "GET_TYPE_INFO_BY_NAME", _generateGetTypeInfoByName(allTypes, analysis.AssemblyName));
    template = TemplateUtilities.ReplaceRegion(template, "CORE_TYPE_FACTORIES", _generateCoreTypeFactories(assembly));
    template = TemplateUtilities.ReplaceRegion(template, "MESSAGE_TYPE_FACTORIES", factories.ToString());
    template = TemplateUtilities.ReplaceRegion(template, "MESSAGE_ENVELOPE_FACTORIES", _generateMessageEnvelopeFactories(assembly));

    context.AddSource("MessageJsonContext.g.cs", template);

    _generateWhizbangJsonContextFacade(context, assembly, assemblyName, namespaceName, converters);
    var vectorPaths = _discoverStoredVectorPaths(messages, allTypes, polymorphicTypes);
    _reportUnpackedVectors(context, vectorPaths);
    _generateMessageJsonContextInitializer(context, assembly, namespaceName, messages, allTypes, vectorPaths);
  }

  /// <summary>
  /// Generates WhizbangJsonContext.g.cs facade with converter registrations.
  /// </summary>
  private static void _generateWhizbangJsonContextFacade(
      SourceProductionContext context,
      System.Reflection.Assembly assembly,
      string assemblyName,
      string namespaceName,
      ImmutableArray<WhizbangIdTypeInfo> converters) {
    var facadeTemplate = TemplateUtilities.GetEmbeddedTemplate(assembly, "WhizbangJsonContextFacadeTemplate.cs");
    facadeTemplate = TemplateUtilities.ReplaceHeaderRegion(assembly, facadeTemplate);
    facadeTemplate = facadeTemplate.Replace("__ASSEMBLY_NAME__", assemblyName);
    facadeTemplate = facadeTemplate.Replace("__NAMESPACE__", namespaceName);

    // Reuse converters already discovered for facade generation
    // Generate converter registration code
    var converterRegistrations = new System.Text.StringBuilder();
    if (!converters.IsEmpty) {
      converterRegistrations.AppendLine();
      converterRegistrations.AppendLine("    // Register WhizbangId converters");
      foreach (var converter in converters) {
        converterRegistrations.AppendLine($"    options.Converters.Add(new global::{converter.FullyQualifiedTypeName}());");
      }
    }
    facadeTemplate = facadeTemplate.Replace("__CONVERTER_REGISTRATIONS__", converterRegistrations.ToString());

    context.AddSource("WhizbangJsonContext.g.cs", facadeTemplate);
  }

  /// <summary>
  /// Generates MessageJsonContextInitializer.g.cs with RegisterDerivedType calls for polymorphic serialization.
  /// </summary>
  private static void _generateMessageJsonContextInitializer(
      SourceProductionContext context,
      System.Reflection.Assembly assembly,
      string namespaceName,
      ImmutableArray<JsonMessageTypeInfo> messages,
      ImmutableArray<JsonMessageTypeInfo> allTypes,
      StoredVectorDiscovery vectorPaths) {
    var initializerTemplate = TemplateUtilities.GetEmbeddedTemplate(assembly, "MessageJsonContextInitializerTemplate.cs");
    initializerTemplate = TemplateUtilities.ReplaceHeaderRegion(assembly, initializerTemplate);
    initializerTemplate = initializerTemplate.Replace("__NAMESPACE__", namespaceName);

    // Generate RegisterDerivedType calls for each message type
    var derivedTypeRegistrations = _generateDerivedTypeRegistrations(messages);
    initializerTemplate = TemplateUtilities.ReplaceRegion(initializerTemplate, "DERIVED_TYPE_REGISTRATIONS", derivedTypeRegistrations);
    initializerTemplate = TemplateUtilities.ReplaceRegion(initializerTemplate, "REQUIRED_MEMBER_DECLARATIONS", _generateRequiredMemberDeclarations(allTypes));
    initializerTemplate = TemplateUtilities.ReplaceRegion(initializerTemplate, "STORED_VECTOR_PATHS", _generateStoredVectorPathRegistrations(assembly, vectorPaths));
    initializerTemplate = TemplateUtilities.ReplaceRegion(initializerTemplate, "PROTECTED_TYPES", _generateProtectedTypeRegistrations(messages));

    context.AddSource("MessageJsonContextInitializer.g.cs", initializerTemplate);
  }

  /// <summary>
  /// Declares to <c>DeclaredRequiredMembers</c>, by declared JSON name, the required members of every type a
  /// perspective model shares with history (<see cref="RequiredMemberReading.Reported"/>): their reader tolerates a
  /// missing one, and the startup check of perspective rows reads the declaration to report it (#1874).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextRequiredMemberTests.cs:Generator_ATypeAModelSharesWithAnEvent_IsReadTolerantly_AndDeclaredToTheStartupCheckAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextRequiredMemberTests.cs:Generator_ADeclarationOfASharedType_CompilesAsync</tests>
  private static string _generateRequiredMemberDeclarations(ImmutableArray<JsonMessageTypeInfo> allTypes) {
    var sb = new StringBuilder();
    foreach (var type in allTypes.Where(static t => t.RequiredMembers == RequiredMemberReading.Reported)) {
      var names = type.Properties.Where(static p => p.IsRequired).Select(static p => $"\"{_stringLiteralContent(p.WireName)}\"").ToArray();
      if (names.Length > 0) {
        sb.AppendLine($"    global::Whizbang.Core.Serialization.DeclaredRequiredMembers.Register(typeof({type.FullyQualifiedName}), {string.Join(", ", names)});");
      }
    }
    return sb.ToString();
  }

  /// <summary>
  /// Generates RegisterDerivedType calls for all discovered message types.
  /// Each event type is registered with IEvent, each command type with ICommand.
  /// Uses fully qualified type name as discriminator to avoid collisions when
  /// multiple types have the same simple name in different namespaces.
  /// </summary>
  private static string _generateDerivedTypeRegistrations(ImmutableArray<JsonMessageTypeInfo> messages) {
    var sb = new System.Text.StringBuilder();

    foreach (var message in messages) {
      // Use fully qualified name without global:: prefix for discriminator to ensure uniqueness
      var discriminator = message.FullyQualifiedName.Replace(PLACEHOLDER_GLOBAL, "");

      if (message.IsEvent) {
        sb.AppendLine($"    global::Whizbang.Core.Serialization.JsonContextRegistry.RegisterDerivedType<global::Whizbang.Core.IEvent, {message.FullyQualifiedName}>(\"{discriminator}\");");
      }

      if (message.IsCommand) {
        sb.AppendLine($"    global::Whizbang.Core.Serialization.JsonContextRegistry.RegisterDerivedType<global::Whizbang.Core.ICommand, {message.FullyQualifiedName}>(\"{discriminator}\");");
      }

      // All message types (events, commands, and composite events) are also IMessage. Composites
      // register ONLY here — as IMessage (so MessageEnvelope<ICompositeEvent> round-trips), never as
      // IEvent/ICommand — because they are wire-only and must not be persisted to the event store.
      if (message.IsEvent || message.IsCommand || message.IsComposite) {
        sb.AppendLine($"    global::Whizbang.Core.Serialization.JsonContextRegistry.RegisterDerivedType<global::Whizbang.Core.IMessage, {message.FullyQualifiedName}>(\"{discriminator}\");");
      }
    }

    return sb.ToString();
  }

  private static string _generateLazyFields(Assembly assembly, ImmutableArray<JsonMessageTypeInfo> allTypes) {
    var sb = new System.Text.StringBuilder();

    // Suppress CS0169 warning for unused fields (fields are reserved for future lazy initialization)
    sb.AppendLine(PRAGMA_DISABLE_CS0169);
    sb.AppendLine();

    // Load snippets
    var valueObjectFieldSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "LAZY_FIELD_VALUE_OBJECT");

    var messageFieldSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "LAZY_FIELD_MESSAGE");

    var envelopeFieldSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "LAZY_FIELD_MESSAGE_ENVELOPE");

    // Core Whizbang types that require custom converters (Vogen value objects)
    sb.AppendLine(valueObjectFieldSnippet.Replace(PLACEHOLDER_TYPE_NAME, PLACEHOLDER_MESSAGE_ID));
    sb.AppendLine(valueObjectFieldSnippet.Replace(PLACEHOLDER_TYPE_NAME, "CorrelationId"));
    sb.AppendLine();

    // Discovered types (messages + nested types) - need JsonTypeInfo for AOT
    foreach (var type in allTypes) {
      var field = messageFieldSnippet
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, type.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, type.UniqueIdentifier);
      sb.AppendLine(field);
    }
    sb.AppendLine();

    // MessageEnvelope<T> for actual message types (commands/events/composites), not nested types.
    // Composites MUST be included. They implement IMessage rather than IEvent, so an IsCommand||IsEvent
    // filter silently drops them: no lazy envelope field is emitted, while the metadata class dispatchers (_appendMetadataClassDispatcher)
    // below still dispatches for them, so the resolver returns null and the receive side can never bind
    // that envelope type. A composite arriving on the wire then fails typed binding permanently, which
    // surfaces at the broker as repeated delivery attempts against missing JsonTypeInfo rather than as
    // anything that looks like a serialization bug. This filter must stay in step with the set covered
    // by _appendMetadataClassDispatcher and the RegisterTypeName envelope map.
    foreach (var type in allTypes.Where(t => t.IsCommand || t.IsEvent || t.IsComposite)) {
      var field = envelopeFieldSnippet
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, type.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, type.UniqueIdentifier);
      sb.AppendLine(field);
    }
    sb.AppendLine();

    // Interface lazy fields - always generate for IEvent, ICommand, IMessage
    // These delegate to JsonContextRegistry which aggregates derived types from all assemblies
    var hasEvents = allTypes.Any(t => t.IsEvent);
    var hasCommands = allTypes.Any(t => t.IsCommand);

    if (hasEvents || hasCommands) {
      var interfaceFieldSnippet = TemplateUtilities.ExtractSnippet(
          assembly,
          TEMPLATE_SNIPPET_FILE,
          "LAZY_FIELD_INTERFACE");
      var messageEnvelopeInterfaceFieldSnippet = TemplateUtilities.ExtractSnippet(
          assembly,
          TEMPLATE_SNIPPET_FILE,
          "LAZY_FIELD_MESSAGE_ENVELOPE_INTERFACE");
      var listInterfaceFieldSnippet = TemplateUtilities.ExtractSnippet(
          assembly,
          TEMPLATE_SNIPPET_FILE,
          "LAZY_FIELD_LIST_INTERFACE");

      sb.AppendLine("  // Interface lazy fields for polymorphic serialization");

      // IMessage (always if we have any messages)
      sb.AppendLine(interfaceFieldSnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IMESSAGE)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IMESSAGE));
      sb.AppendLine(messageEnvelopeInterfaceFieldSnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IMESSAGE)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IMESSAGE));
      sb.AppendLine(listInterfaceFieldSnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IMESSAGE)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IMESSAGE));

      // IEvent (only if we have events)
      if (hasEvents) {
        sb.AppendLine(interfaceFieldSnippet
            .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IEVENT)
            .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IEVENT));
        sb.AppendLine(messageEnvelopeInterfaceFieldSnippet
            .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IEVENT)
            .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IEVENT));
        sb.AppendLine(listInterfaceFieldSnippet
            .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IEVENT)
            .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IEVENT));
      }

      // ICommand (only if we have commands)
      if (hasCommands) {
        sb.AppendLine(interfaceFieldSnippet
            .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_ICOMMAND)
            .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_ICOMMAND));
        sb.AppendLine(messageEnvelopeInterfaceFieldSnippet
            .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_ICOMMAND)
            .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_ICOMMAND));
        sb.AppendLine(listInterfaceFieldSnippet
            .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_ICOMMAND)
            .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_ICOMMAND));
      }
    }

    // Restore CS0169 warning
    sb.AppendLine();
    sb.AppendLine(PRAGMA_RESTORE_CS0169);

    return sb.ToString();
  }

  /// <summary>
  /// Generates interface properties that delegate to JsonContextRegistry for polymorphic serialization.
  /// Properties are generated for IEvent, ICommand, IMessage and their MessageEnvelope/List variants.
  /// </summary>
  private static string _generateInterfaceProperties(Assembly assembly, ImmutableArray<JsonMessageTypeInfo> allTypes) {
    var sb = new StringBuilder();

    var hasEvents = allTypes.Any(t => t.IsEvent);
    var hasCommands = allTypes.Any(t => t.IsCommand);

    if (!hasEvents && !hasCommands) {
      sb.AppendLine("// No message types discovered - interface properties not generated");
      return sb.ToString();
    }

    var interfacePropertySnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "INTERFACE_PROPERTY");
    var messageEnvelopeInterfacePropertySnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "MESSAGE_ENVELOPE_INTERFACE_PROPERTY");
    var listInterfacePropertySnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "LIST_INTERFACE_PROPERTY");

    sb.AppendLine("// Interface properties for polymorphic serialization");
    sb.AppendLine("// These delegate to JsonContextRegistry which aggregates derived types from all assemblies");
    sb.AppendLine();

    // IMessage (always if we have any messages)
    sb.AppendLine(interfacePropertySnippet
        .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IMESSAGE)
        .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IMESSAGE));
    sb.AppendLine(messageEnvelopeInterfacePropertySnippet
        .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IMESSAGE)
        .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IMESSAGE));
    sb.AppendLine(listInterfacePropertySnippet
        .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IMESSAGE)
        .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IMESSAGE));

    // IEvent (only if we have events)
    if (hasEvents) {
      sb.AppendLine(interfacePropertySnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IEVENT)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IEVENT));
      sb.AppendLine(messageEnvelopeInterfacePropertySnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IEVENT)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IEVENT));
      sb.AppendLine(listInterfacePropertySnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_IEVENT)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_IEVENT));
    }

    // ICommand (only if we have commands)
    if (hasCommands) {
      sb.AppendLine(interfacePropertySnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_ICOMMAND)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_ICOMMAND));
      sb.AppendLine(messageEnvelopeInterfacePropertySnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_ICOMMAND)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_ICOMMAND));
      sb.AppendLine(listInterfacePropertySnippet
          .Replace(PLACEHOLDER_INTERFACE_TYPE, GLOBAL_WHIZBANG_CORE_ICOMMAND)
          .Replace(PLACEHOLDER_INTERFACE_NAME, INTERFACE_NAME_ICOMMAND));
    }

    return sb.ToString();
  }

  /// <summary>
  /// Holds pre-loaded snippet templates for GetTypeInfo generation.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Positional record whose purpose is to group the nine per-category snippet strings for GetTypeInfo generation — it is itself the fix for S107 on the load/generate helpers that would otherwise take these values individually.")]
  private sealed record GetTypeInfoSnippets(
      string ValueObject,
      string Message,
      string Envelope,
      string List,
      string IReadOnlyList,
      string Array,
      string Dictionary,
      string Enum,
      string NullableEnum
  );

  /// <summary>
  /// Groups the per-category type arrays that feed GetTypeInfo generation so helper signatures
  /// don't need a long parameter list.
  /// </summary>
  private sealed record JsonTypeCollections(
      ImmutableArray<JsonMessageTypeInfo> AllTypes,
      ImmutableArray<ListTypeInfo> ListTypes,
      ImmutableArray<ReadOnlyListTypeInfo> IReadOnlyListTypes,
      ImmutableArray<ArrayTypeInfo> ArrayTypes,
      ImmutableArray<DictionaryTypeInfo> DictionaryTypes,
      ImmutableArray<JsonEnumInfo> EnumTypes,
      ImmutableArray<PolymorphicTypeInfo> PolymorphicTypes
  );

  /// <summary>
  /// Loads all snippet templates needed for GetTypeInfo generation.
  /// </summary>
  private static GetTypeInfoSnippets _loadGetTypeInfoSnippets(Assembly assembly) {
    return new GetTypeInfoSnippets(
        ValueObject: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_VALUE_OBJECT"),
        Message: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_MESSAGE"),
        Envelope: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_MESSAGE_ENVELOPE"),
        List: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_LIST"),
        IReadOnlyList: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_IREADONLYLIST"),
        Array: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_ARRAY"),
        Dictionary: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_DICTIONARY"),
        Enum: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_ENUM"),
        NullableEnum: TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "GET_TYPE_INFO_NULLABLE_ENUM")
    );
  }

  // S3776: Type-info generation for all serializable types — complexity from many type categories (messages, lists, arrays, dicts, enums, polymorphic)
#pragma warning disable S3776
  private static string _generateGetTypeInfo(Assembly assembly, JsonTypeCollections collections) {
    var allTypes = collections.AllTypes;
    var listTypes = collections.ListTypes;
    var iReadOnlyListTypes = collections.IReadOnlyListTypes;
    var arrayTypes = collections.ArrayTypes;
    var dictionaryTypes = collections.DictionaryTypes;
    var enumTypes = collections.EnumTypes;
    var polymorphicTypes = collections.PolymorphicTypes;
#pragma warning restore S3776
    var sb = new System.Text.StringBuilder();

    // Load all snippets up front
    var snippets = _loadGetTypeInfoSnippets(assembly);

    // Implement IJsonTypeInfoResolver.GetTypeInfo(Type, JsonSerializerOptions)
    // Must track types being created to detect circular references
    sb.AppendLine("JsonTypeInfo? IJsonTypeInfoResolver.GetTypeInfo(Type type, JsonSerializerOptions options) {");
    sb.AppendLine("  // Check for circular reference - if we're already creating this type, return null");
    sb.AppendLine("  // to let the resolver chain try other resolvers and break the recursion");
    sb.AppendLine("  if (TypesBeingCreated.Contains(type)) {");
    sb.AppendLine("    return null;");
    sb.AppendLine("  }");
    sb.AppendLine();
    sb.AppendLine("  TypesBeingCreated.Add(type);");
    sb.AppendLine("  try {");
    sb.AppendLine("    return GetTypeInfoInternal(type, options);");
    sb.AppendLine("  } finally {");
    sb.AppendLine("    TypesBeingCreated.Remove(type);");
    sb.AppendLine("  }");
    sb.AppendLine("}");
    sb.AppendLine();

    // Override base GetTypeInfo(Type) for compatibility
    sb.AppendLine("/// <inheritdoc/>");
    sb.AppendLine("public override JsonTypeInfo? GetTypeInfo(Type type) {");
    sb.AppendLine("  // When called directly (not in resolver chain), Options might be null");
    sb.AppendLine("  if (Options == null) return null;");
    sb.AppendLine();
    sb.AppendLine("  // Check for circular reference");
    sb.AppendLine("  if (TypesBeingCreated.Contains(type)) {");
    sb.AppendLine("    return null;");
    sb.AppendLine("  }");
    sb.AppendLine();
    sb.AppendLine("  TypesBeingCreated.Add(type);");
    sb.AppendLine("  try {");
    sb.AppendLine("    return GetTypeInfoInternal(type, Options);");
    sb.AppendLine("  } finally {");
    sb.AppendLine("    TypesBeingCreated.Remove(type);");
    sb.AppendLine("  }");
    sb.AppendLine("}");
    sb.AppendLine();

    // A primitive the facade answers for itself defers to a converter registered on the options
    // before its built-in one. A fixed built-in here meant that whenever this facade came before
    // the framework's own contexts in a resolver chain, a converter registered for that type never
    // ran: the persistence profile stores a date as a number through exactly such a converter, and
    // a document serialized through a facade-first chain was written as a rendering the mapping
    // could not read. A factory is asked for its converter as the serializer would ask it. No
    // reflection: the candidates are the options' own list.
    sb.AppendLine("/// <summary>");
    sb.AppendLine("/// A value type info using the converter registered on the options for the type, if any, or the built-in one.");
    sb.AppendLine("/// </summary>");
    // Oblivious to nullability on purpose: the built-in string converter is JsonConverter<string?>
    // and the value info is JsonTypeInfo<string>, a difference that is annotation rather than type.
    sb.AppendLine("#nullable disable");
    sb.AppendLine("private static JsonTypeInfo<TValue> _registeredOrBuiltIn<TValue>(JsonSerializerOptions options, JsonConverter<TValue> builtIn) =>");
    sb.AppendLine("  _registered<TValue>(options) ?? JsonMetadataServices.CreateValueInfo<TValue>(options, builtIn);");
    sb.AppendLine();
    // The same question for a dictionary: a perspective document stores one as key/value pairs through a converter
    // the persistence profile registers (#1911), and the built-in dictionary form here would otherwise answer first.
    sb.AppendLine("/// <summary>A value type info using the converter registered on the options for the type, or null when none is.</summary>");
    sb.AppendLine("private static JsonTypeInfo<TValue> _registered<TValue>(JsonSerializerOptions options) {");
    sb.AppendLine("  foreach (var candidate in options.Converters) {");
    sb.AppendLine("    if (!candidate.CanConvert(typeof(TValue))) {");
    sb.AppendLine("      continue;");
    sb.AppendLine("    }");
    sb.AppendLine("    var converter = candidate is JsonConverterFactory factory ? factory.CreateConverter(typeof(TValue), options) : candidate;");
    sb.AppendLine("    if (converter is JsonConverter<TValue> typed) {");
    sb.AppendLine("      return JsonMetadataServices.CreateValueInfo<TValue>(options, typed);");
    sb.AppendLine("    }");
    sb.AppendLine("  }");
    sb.AppendLine("  return null;");
    sb.AppendLine("}");
    sb.AppendLine("#nullable restore");
    sb.AppendLine();

    // Shared implementation
    sb.AppendLine("private JsonTypeInfo? GetTypeInfoInternal(Type type, JsonSerializerOptions options) {");
    sb.AppendLine("  // Core Whizbang value objects with custom converters");
    sb.AppendLine(snippets.ValueObject.Replace(PLACEHOLDER_TYPE_NAME, PLACEHOLDER_MESSAGE_ID));
    sb.AppendLine(snippets.ValueObject.Replace(PLACEHOLDER_TYPE_NAME, "CorrelationId"));
    sb.AppendLine();

    // Primitive types - create directly using JsonMetadataServices (AOT-compatible)
    // IMPORTANT: Do NOT delegate to GetOrCreateTypeInfo<T>() here because the caller
    // (IJsonTypeInfoResolver.GetTypeInfo) has already added this type to TypesBeingCreated,
    // which would trigger a false "circular reference" error in GetOrCreateTypeInfo.
    sb.AppendLine("  // Primitive types (common property types in messages)");
    sb.AppendLine("  // Create directly using JsonMetadataServices - do NOT use GetOrCreateTypeInfo to avoid false circular reference detection");
    // The built-in string converter is JsonConverter<string?>; the forgiving operator settles an
    // annotation difference that is not a type difference.
    sb.AppendLine("  if (type == typeof(string)) return _registeredOrBuiltIn<string>(options, JsonMetadataServices.StringConverter!);");
    sb.AppendLine("  if (type == typeof(int)) return _registeredOrBuiltIn<int>(options, JsonMetadataServices.Int32Converter);");
    sb.AppendLine("  if (type == typeof(long)) return _registeredOrBuiltIn<long>(options, JsonMetadataServices.Int64Converter);");
    sb.AppendLine("  if (type == typeof(bool)) return _registeredOrBuiltIn<bool>(options, JsonMetadataServices.BooleanConverter);");
    sb.AppendLine("  if (type == typeof(Guid)) return _registeredOrBuiltIn<Guid>(options, JsonMetadataServices.GuidConverter);");
    sb.AppendLine("  if (type == typeof(DateTime)) return _registeredOrBuiltIn<DateTime>(options, JsonMetadataServices.DateTimeConverter);");
    sb.AppendLine("  if (type == typeof(DateTimeOffset)) return _registeredOrBuiltIn<DateTimeOffset>(options, new global::Whizbang.Core.Serialization.LenientDateTimeOffsetConverter());");
    sb.AppendLine("  if (type == typeof(TimeSpan)) return _registeredOrBuiltIn<TimeSpan>(options, JsonMetadataServices.TimeSpanConverter);");
    sb.AppendLine("  if (type == typeof(DateOnly)) return _registeredOrBuiltIn<DateOnly>(options, JsonMetadataServices.DateOnlyConverter);");
    sb.AppendLine("  if (type == typeof(TimeOnly)) return _registeredOrBuiltIn<TimeOnly>(options, JsonMetadataServices.TimeOnlyConverter);");
    sb.AppendLine("  if (type == typeof(decimal)) return _registeredOrBuiltIn<decimal>(options, JsonMetadataServices.DecimalConverter);");
    sb.AppendLine("  if (type == typeof(double)) return _registeredOrBuiltIn<double>(options, JsonMetadataServices.DoubleConverter);");
    sb.AppendLine("  if (type == typeof(float)) return _registeredOrBuiltIn<float>(options, JsonMetadataServices.SingleConverter);");
    sb.AppendLine("  if (type == typeof(byte)) return _registeredOrBuiltIn<byte>(options, JsonMetadataServices.ByteConverter);");
    sb.AppendLine("  if (type == typeof(sbyte)) return _registeredOrBuiltIn<sbyte>(options, JsonMetadataServices.SByteConverter);");
    sb.AppendLine("  if (type == typeof(short)) return _registeredOrBuiltIn<short>(options, JsonMetadataServices.Int16Converter);");
    sb.AppendLine("  if (type == typeof(ushort)) return _registeredOrBuiltIn<ushort>(options, JsonMetadataServices.UInt16Converter);");
    sb.AppendLine("  if (type == typeof(uint)) return _registeredOrBuiltIn<uint>(options, JsonMetadataServices.UInt32Converter);");
    sb.AppendLine("  if (type == typeof(ulong)) return _registeredOrBuiltIn<ulong>(options, JsonMetadataServices.UInt64Converter);");
    sb.AppendLine("  if (type == typeof(char)) return _registeredOrBuiltIn<char>(options, JsonMetadataServices.CharConverter);");
    sb.AppendLine();
    sb.AppendLine("  // Nullable primitive types - create underlying type info first, then wrap with nullable converter");
    sb.AppendLine("  if (type == typeof(int?)) { var u = _registeredOrBuiltIn<int>(options, JsonMetadataServices.Int32Converter); return JsonMetadataServices.CreateValueInfo<int?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(long?)) { var u = _registeredOrBuiltIn<long>(options, JsonMetadataServices.Int64Converter); return JsonMetadataServices.CreateValueInfo<long?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(bool?)) { var u = _registeredOrBuiltIn<bool>(options, JsonMetadataServices.BooleanConverter); return JsonMetadataServices.CreateValueInfo<bool?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(Guid?)) { var u = _registeredOrBuiltIn<Guid>(options, JsonMetadataServices.GuidConverter); return JsonMetadataServices.CreateValueInfo<Guid?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(DateTime?)) { var u = _registeredOrBuiltIn<DateTime>(options, JsonMetadataServices.DateTimeConverter); return JsonMetadataServices.CreateValueInfo<DateTime?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    // The optional form falls back to the same lenient reader the required form does; a strict
    // built-in here refused the renderings the required form accepts.
    sb.AppendLine("  if (type == typeof(DateTimeOffset?)) { var u = _registeredOrBuiltIn<DateTimeOffset>(options, new global::Whizbang.Core.Serialization.LenientDateTimeOffsetConverter()); return JsonMetadataServices.CreateValueInfo<DateTimeOffset?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(TimeSpan?)) { var u = _registeredOrBuiltIn<TimeSpan>(options, JsonMetadataServices.TimeSpanConverter); return JsonMetadataServices.CreateValueInfo<TimeSpan?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(DateOnly?)) { var u = _registeredOrBuiltIn<DateOnly>(options, JsonMetadataServices.DateOnlyConverter); return JsonMetadataServices.CreateValueInfo<DateOnly?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(TimeOnly?)) { var u = _registeredOrBuiltIn<TimeOnly>(options, JsonMetadataServices.TimeOnlyConverter); return JsonMetadataServices.CreateValueInfo<TimeOnly?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(decimal?)) { var u = _registeredOrBuiltIn<decimal>(options, JsonMetadataServices.DecimalConverter); return JsonMetadataServices.CreateValueInfo<decimal?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(double?)) { var u = _registeredOrBuiltIn<double>(options, JsonMetadataServices.DoubleConverter); return JsonMetadataServices.CreateValueInfo<double?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(float?)) { var u = _registeredOrBuiltIn<float>(options, JsonMetadataServices.SingleConverter); return JsonMetadataServices.CreateValueInfo<float?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(byte?)) { var u = _registeredOrBuiltIn<byte>(options, JsonMetadataServices.ByteConverter); return JsonMetadataServices.CreateValueInfo<byte?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(sbyte?)) { var u = _registeredOrBuiltIn<sbyte>(options, JsonMetadataServices.SByteConverter); return JsonMetadataServices.CreateValueInfo<sbyte?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(short?)) { var u = _registeredOrBuiltIn<short>(options, JsonMetadataServices.Int16Converter); return JsonMetadataServices.CreateValueInfo<short?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(ushort?)) { var u = _registeredOrBuiltIn<ushort>(options, JsonMetadataServices.UInt16Converter); return JsonMetadataServices.CreateValueInfo<ushort?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(uint?)) { var u = _registeredOrBuiltIn<uint>(options, JsonMetadataServices.UInt32Converter); return JsonMetadataServices.CreateValueInfo<uint?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(ulong?)) { var u = _registeredOrBuiltIn<ulong>(options, JsonMetadataServices.UInt64Converter); return JsonMetadataServices.CreateValueInfo<ulong?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine("  if (type == typeof(char?)) { var u = _registeredOrBuiltIn<char>(options, JsonMetadataServices.CharConverter); return JsonMetadataServices.CreateValueInfo<char?>(options, JsonMetadataServices.GetNullableConverter(u)); }");
    sb.AppendLine();

    // List<primitive> types - needed for nested collections like List<List<string>>
    // When List<List<string>> is created, it needs JsonTypeInfo for List<string> as element type
    sb.AppendLine("  // List<primitive> types - enables nested collections like List<List<string>>");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<string>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<string>(options, JsonMetadataServices.StringConverter!);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<string>, string>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<string>> { ObjectCreator = static () => new global::System.Collections.Generic.List<string>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<int>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<int>(options, JsonMetadataServices.Int32Converter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<int>, int>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<int>> { ObjectCreator = static () => new global::System.Collections.Generic.List<int>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<long>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<long>(options, JsonMetadataServices.Int64Converter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<long>, long>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<long>> { ObjectCreator = static () => new global::System.Collections.Generic.List<long>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<bool>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<bool>(options, JsonMetadataServices.BooleanConverter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<bool>, bool>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<bool>> { ObjectCreator = static () => new global::System.Collections.Generic.List<bool>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<Guid>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<Guid>(options, JsonMetadataServices.GuidConverter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<Guid>, Guid>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<Guid>> { ObjectCreator = static () => new global::System.Collections.Generic.List<Guid>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<DateTime>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<DateTime>(options, JsonMetadataServices.DateTimeConverter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<DateTime>, DateTime>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<DateTime>> { ObjectCreator = static () => new global::System.Collections.Generic.List<DateTime>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<DateTimeOffset>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<DateTimeOffset>(options, new global::Whizbang.Core.Serialization.LenientDateTimeOffsetConverter());");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<DateTimeOffset>, DateTimeOffset>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<DateTimeOffset>> { ObjectCreator = static () => new global::System.Collections.Generic.List<DateTimeOffset>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<decimal>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<decimal>(options, JsonMetadataServices.DecimalConverter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<decimal>, decimal>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<decimal>> { ObjectCreator = static () => new global::System.Collections.Generic.List<decimal>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<double>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<double>(options, JsonMetadataServices.DoubleConverter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<double>, double>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<double>> { ObjectCreator = static () => new global::System.Collections.Generic.List<double>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<float>)) {");
    sb.AppendLine("    var elementInfo = _registeredOrBuiltIn<float>(options, JsonMetadataServices.SingleConverter);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<float>, float>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<float>> { ObjectCreator = static () => new global::System.Collections.Generic.List<float>(), ElementInfo = elementInfo });");
    sb.AppendLine("  }");
    sb.AppendLine();

    // List<List<primitive>> types - needed for deeply nested collections like List<List<string>>
    // When List<List<string>> is serialized, STJ needs explicit JsonTypeInfo for the outer list type in AOT mode
    sb.AppendLine("  // List<List<primitive>> types - enables deeply nested collections");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<string>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<string>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<string>>, global::System.Collections.Generic.List<string>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<string>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<string>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<int>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<int>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<int>>, global::System.Collections.Generic.List<int>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<int>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<int>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<long>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<long>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<long>>, global::System.Collections.Generic.List<long>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<long>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<long>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<bool>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<bool>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<bool>>, global::System.Collections.Generic.List<bool>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<bool>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<bool>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<Guid>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<Guid>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<Guid>>, global::System.Collections.Generic.List<Guid>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<Guid>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<Guid>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<decimal>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<decimal>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<decimal>>, global::System.Collections.Generic.List<decimal>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<decimal>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<decimal>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<double>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<double>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<double>>, global::System.Collections.Generic.List<double>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<double>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<double>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine("  if (type == typeof(global::System.Collections.Generic.List<global::System.Collections.Generic.List<float>>)) {");
    sb.AppendLine("    var innerListInfo = GetOrCreateTypeInfo<global::System.Collections.Generic.List<float>>(options);");
    sb.AppendLine("    return JsonMetadataServices.CreateListInfo<global::System.Collections.Generic.List<global::System.Collections.Generic.List<float>>, global::System.Collections.Generic.List<float>>(options, new JsonCollectionInfoValues<global::System.Collections.Generic.List<global::System.Collections.Generic.List<float>>> { ObjectCreator = static () => new global::System.Collections.Generic.List<global::System.Collections.Generic.List<float>>(), ElementInfo = innerListInfo });");
    sb.AppendLine("  }");
    sb.AppendLine();

    // All discovered types (messages + nested types) and the envelopes of the messages among them
    _appendDiscoveredTypeChecks(sb, allTypes);

    // Collection and dictionary types discovered in messages
    _appendCollectionTypeChecks(sb, snippets, listTypes, iReadOnlyListTypes, arrayTypes, dictionaryTypes);

    // Enum types discovered in message and nested type properties (both non-nullable and nullable)
    _appendEnumTypeChecks(sb, snippets, enumTypes);

    // Polymorphic and interface types
    _appendPolymorphicTypeChecks(sb, assembly, allTypes, polymorphicTypes);

    sb.AppendLine("  // Return null for types we don't handle - let next resolver in chain handle them");
    sb.AppendLine("  return null;");
    sb.AppendLine("}");

    return sb.ToString();
  }

  /// <summary>
  /// Appends the dispatch for every discovered type and its envelope: one call per metadata class, whose
  /// <c>TryCreate</c> holds the type checks for its own types (<see cref="_appendMetadataClassDispatcher"/>). Checks
  /// written inline for every type made this one method grow with the type count until its stack frame alone
  /// overflowed a 1 MB thread stack for a large message set (#2840).
  /// </summary>
  private static void _appendDiscoveredTypeChecks(StringBuilder sb, ImmutableArray<JsonMessageTypeInfo> allTypes) {
    sb.AppendLine("  // Discovered types (messages + nested types) and their envelopes, dispatched by each metadata class");
    var classes = _metadataClasses(allTypes);
    if (classes.Count == 0) {
      return;
    }
    sb.AppendLine("  JsonTypeInfo? discovered;");
    for (var index = 0; index < classes.Count; index++) {
      sb.AppendLine($"  if ((discovered = {_metadataClassName(index)}.TryCreate(type, this, options)) is not null) return discovered;");
    }
    sb.AppendLine();
  }

  /// <summary>
  /// Appends a metadata class's <c>TryCreate</c>: the type checks for its own types, and for the envelope of each that
  /// is a message. The envelope set must stay the SAME set the RegisterTypeName envelope map covers
  /// (commands/events/composites/serializables): a name-registered envelope whose resolver cannot dispatch it resolves
  /// to null, and the receive side can never bind that envelope type (a redelivery composite arriving on the wire
  /// failed typed binding forever). Composites are wire-only but they ARE received and expanded, so their envelope must
  /// be dispatchable. Every check is an exact type match, so the order across classes changes no answer.
  /// </summary>
  private static void _appendMetadataClassDispatcher(StringBuilder sb, GetTypeInfoSnippets snippets, List<JsonMessageTypeInfo> types) {
    sb.AppendLine("internal static JsonTypeInfo? TryCreate(Type type, MessageJsonContext context, JsonSerializerOptions options) {");
    foreach (var type in types) {
      sb.AppendLine(snippets.Message
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, type.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, type.UniqueIdentifier));
    }
    foreach (var type in types.Where(static t => t.IsCommand || t.IsEvent || t.IsComposite || t.IsSerializable)) {
      sb.AppendLine(snippets.Envelope
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, type.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, type.UniqueIdentifier));
    }
    sb.AppendLine("  return null;");
    sb.AppendLine("}");
    sb.AppendLine();
  }

  /// <summary>
  /// Appends type checks for List, IReadOnlyList, Array, and Dictionary types.
  /// </summary>
  private static void _appendCollectionTypeChecks(
      StringBuilder sb,
      GetTypeInfoSnippets snippets,
      ImmutableArray<ListTypeInfo> listTypes,
      ImmutableArray<ReadOnlyListTypeInfo> iReadOnlyListTypes,
      ImmutableArray<ArrayTypeInfo> arrayTypes,
      ImmutableArray<DictionaryTypeInfo> dictionaryTypes) {
    if (!listTypes.IsEmpty) {
      sb.AppendLine("  // List<T> types discovered in messages");
      foreach (var listType in listTypes) {
        var check = snippets.List
            .Replace(PLACEHOLDER_ELEMENT_TYPE, listType.ElementTypeName)
            .Replace(PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER, listType.ElementUniqueIdentifier);
        sb.AppendLine(check);
        sb.AppendLine();
      }
    }

    if (!iReadOnlyListTypes.IsEmpty) {
      sb.AppendLine("  // IReadOnlyList<T> types discovered in messages");
      foreach (var iReadOnlyListType in iReadOnlyListTypes) {
        var check = _fillCollectionSnippet(snippets.IReadOnlyList, iReadOnlyListType);
        sb.AppendLine(check);
        sb.AppendLine();
      }
    }

    if (!arrayTypes.IsEmpty) {
      sb.AppendLine("  // Array types (T[]) discovered in messages");
      foreach (var arrayType in arrayTypes) {
        var check = snippets.Array
            .Replace(PLACEHOLDER_ELEMENT_TYPE, arrayType.ElementTypeName)
            .Replace(PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER, arrayType.ElementUniqueIdentifier);
        sb.AppendLine(check);
        sb.AppendLine();
      }
    }

    if (!dictionaryTypes.IsEmpty) {
      sb.AppendLine("  // Dictionary<TKey, TValue> types discovered in messages");
      foreach (var dictType in dictionaryTypes) {
        var check = snippets.Dictionary
            .Replace("__KEY_TYPE__", dictType.KeyTypeName)
            .Replace("__VALUE_TYPE__", dictType.ValueTypeName)
            .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, dictType.UniqueIdentifier);
        sb.AppendLine(check);
        sb.AppendLine();
      }
    }
  }

  /// <summary>
  /// Appends type checks for enum types (both non-nullable and nullable).
  /// </summary>
  private static void _appendEnumTypeChecks(
      StringBuilder sb,
      GetTypeInfoSnippets snippets,
      ImmutableArray<JsonEnumInfo> enumTypes) {
    if (enumTypes.IsEmpty) {
      return;
    }

    sb.AppendLine("  // Enum types discovered in messages and nested types");
    foreach (var enumType in enumTypes) {
      // Non-nullable enum
      var check = snippets.Enum
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, enumType.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, enumType.UniqueIdentifier);
      sb.AppendLine(check);
      sb.AppendLine();

      // Nullable enum (always generate both - no need to discover which are used as nullable)
      var nullableCheck = snippets.NullableEnum
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, enumType.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, enumType.UniqueIdentifier);
      sb.AppendLine(nullableCheck);
      sb.AppendLine();
    }
  }

  /// <summary>
  /// Appends type checks for polymorphic base types and interface types (IEvent, ICommand, IMessage).
  /// </summary>
  private static void _appendPolymorphicTypeChecks(
      StringBuilder sb,
      Assembly assembly,
      ImmutableArray<JsonMessageTypeInfo> allTypes,
      ImmutableArray<PolymorphicTypeInfo> polymorphicTypes) {
    var hasEvents = allTypes.Any(t => t.IsEvent);
    var hasCommands = allTypes.Any(t => t.IsCommand);

    // A Whizbang interface that the registry dispatch below covers must not be answered by this
    // context's own polymorphic factory first: that factory has no quarantine, so one derived type
    // whose property graph cannot configure would fail every serialize reaching the interface.
    var dispatchedToRegistry = new HashSet<string>(StringComparer.Ordinal);
    if (hasEvents || hasCommands) {
      dispatchedToRegistry.Add(GLOBAL_WHIZBANG_CORE_IMESSAGE);
    }
    if (hasEvents) {
      dispatchedToRegistry.Add(GLOBAL_WHIZBANG_CORE_IEVENT);
    }
    if (hasCommands) {
      dispatchedToRegistry.Add(GLOBAL_WHIZBANG_CORE_ICOMMAND);
    }

    var ownPolymorphicTypes = polymorphicTypes.Where(p => !dispatchedToRegistry.Contains(p.BaseTypeName)).ToList();
    if (ownPolymorphicTypes.Count > 0) {
      var polymorphicCheckSnippet = TemplateUtilities.ExtractSnippet(
          assembly,
          TEMPLATE_SNIPPET_FILE,
          "GET_TYPE_INFO_POLYMORPHIC");

      sb.AppendLine("  // Polymorphic base types");
      foreach (var polyType in ownPolymorphicTypes) {
        var check = polymorphicCheckSnippet
            .Replace("__BASE_TYPE__", polyType.BaseTypeName)
            .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, polyType.GetUniqueIdentifier());
        sb.AppendLine(check);
        sb.AppendLine();
      }
    }

    if (hasEvents || hasCommands) {
      _appendInterfaceTypeChecks(sb, assembly, hasEvents, hasCommands);
    }
  }

  /// <summary>
  /// Appends interface type checks for IMessage, IEvent, and ICommand polymorphic serialization.
  /// </summary>
  private static void _appendInterfaceTypeChecks(
      StringBuilder sb,
      Assembly assembly,
      bool hasEvents,
      bool hasCommands) {
    var interfaceCheckSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "GET_TYPE_INFO_INTERFACE");
    var messageEnvelopeInterfaceCheckSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "GET_TYPE_INFO_MESSAGE_ENVELOPE_INTERFACE");
    var listInterfaceCheckSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "GET_TYPE_INFO_LIST_INTERFACE");

    sb.AppendLine("  // Interface types for polymorphic serialization");
    sb.AppendLine("  // These delegate to JsonContextRegistry which aggregates derived types from all assemblies");

    // IMessage (always if we have any messages)
    _appendSingleInterfaceCheck(sb, interfaceCheckSnippet, messageEnvelopeInterfaceCheckSnippet, listInterfaceCheckSnippet,
        GLOBAL_WHIZBANG_CORE_IMESSAGE, INTERFACE_NAME_IMESSAGE);

    if (hasEvents) {
      _appendSingleInterfaceCheck(sb, interfaceCheckSnippet, messageEnvelopeInterfaceCheckSnippet, listInterfaceCheckSnippet,
          GLOBAL_WHIZBANG_CORE_IEVENT, INTERFACE_NAME_IEVENT);
    }

    if (hasCommands) {
      _appendSingleInterfaceCheck(sb, interfaceCheckSnippet, messageEnvelopeInterfaceCheckSnippet, listInterfaceCheckSnippet,
          GLOBAL_WHIZBANG_CORE_ICOMMAND, INTERFACE_NAME_ICOMMAND);
    }
  }

  /// <summary>
  /// Appends the three interface check snippets for a single interface type.
  /// </summary>
  private static void _appendSingleInterfaceCheck(
      StringBuilder sb,
      string interfaceCheckSnippet,
      string messageEnvelopeInterfaceCheckSnippet,
      string listInterfaceCheckSnippet,
      string interfaceType,
      string interfaceName) {
    sb.AppendLine(interfaceCheckSnippet
        .Replace(PLACEHOLDER_INTERFACE_TYPE, interfaceType)
        .Replace(PLACEHOLDER_INTERFACE_NAME, interfaceName));
    sb.AppendLine(messageEnvelopeInterfaceCheckSnippet
        .Replace(PLACEHOLDER_INTERFACE_TYPE, interfaceType)
        .Replace(PLACEHOLDER_INTERFACE_NAME, interfaceName));
    sb.AppendLine(listInterfaceCheckSnippet
        .Replace(PLACEHOLDER_INTERFACE_TYPE, interfaceType)
        .Replace(PLACEHOLDER_INTERFACE_NAME, interfaceName));
    sb.AppendLine();
  }

  private static string _generateHelperMethods(Assembly assembly) {
    var sb = new StringBuilder();

    // Load helper snippets
    var createPropertySnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "HELPER_CREATE_PROPERTY");

    // Thread-local field for circular reference detection in GetOrCreateTypeInfo
    var typesBeingCreatedSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "TYPES_BEING_CREATED_FIELD");

    var getOrCreateTypeInfoSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "HELPER_GET_OR_CREATE_TYPE_INFO");

    // TryGetOrCreateTypeInfo for graceful circular reference handling in collections
    var tryGetOrCreateTypeInfoSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "HELPER_TRY_GET_OR_CREATE_TYPE_INFO");

    sb.AppendLine(createPropertySnippet);
    sb.AppendLine();
    sb.AppendLine(TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "HELPER_SHOULD_SERIALIZE"));
    sb.AppendLine();
    sb.AppendLine(typesBeingCreatedSnippet);
    sb.AppendLine();
    sb.AppendLine(getOrCreateTypeInfoSnippet);
    sb.AppendLine();
    sb.AppendLine(tryGetOrCreateTypeInfoSnippet);

    return sb.ToString();
  }

  /// <summary>
  /// Generates AOT-safe GetTypeInfoByName method that maps assembly-qualified type names to JsonTypeInfo
  /// using compile-time typeof() calls instead of runtime Type.GetType().
  /// This avoids IL2057 trimming warnings by using static type references.
  /// NOTE: Deprecated in favor of JsonContextRegistry.GetTypeInfoByName for cross-assembly support.
  /// </summary>
  private static string _generateGetTypeInfoByName(ImmutableArray<JsonMessageTypeInfo> allTypes, string? compilationAssemblyName) {
    var sb = new StringBuilder();

    // Get the actual assembly name from the compilation
    var actualAssemblyName = compilationAssemblyName ?? "Unknown";

    sb.AppendLine("/// <summary>");
    sb.AppendLine("/// Gets JsonTypeInfo for a message type by its assembly-qualified name.");
    sb.AppendLine("/// Uses compile-time typeof() calls for AOT compatibility (avoids IL2057 trimming warnings).");
    sb.AppendLine("/// This method is generated per-assembly and knows only about types in this assembly.");
    sb.AppendLine("/// DEPRECATED: Use JsonContextRegistry.GetTypeInfoByName() instead for cross-assembly support.");
    sb.AppendLine("/// </summary>");
    sb.AppendLine("/// <param name=\"assemblyQualifiedTypeName\">Assembly-qualified type name (e.g., \"YourNamespace.Commands.CreateOrder, YourAssembly\")</param>");
    sb.AppendLine("/// <param name=\"options\">JsonSerializerOptions to use for creating JsonTypeInfo</param>");
    sb.AppendLine("/// <returns>JsonTypeInfo for the type, or null if not found in this assembly</returns>");
    sb.AppendLine("[global::System.Obsolete(\"Use JsonContextRegistry.GetTypeInfoByName() for cross-assembly type resolution with fuzzy matching support.\")]");
    sb.AppendLine("public static JsonTypeInfo? GetTypeInfoByName(string assemblyQualifiedTypeName, JsonSerializerOptions options) {");
    sb.AppendLine("  if (string.IsNullOrEmpty(assemblyQualifiedTypeName)) return null;");
    sb.AppendLine("  if (options == null) return null;");
    sb.AppendLine();
    sb.AppendLine("  // Create a temporary context instance to access GetTypeInfoInternal");
    sb.AppendLine("  var context = new MessageJsonContext(options);");
    sb.AppendLine();
    sb.AppendLine("  // Use switch expression for AOT-safe type name mapping");
    sb.AppendLine("  // Each case uses typeof() which is compile-time and AOT-safe");
    sb.AppendLine("  var typeInfo = assemblyQualifiedTypeName switch {");

    // Only generate mappings for actual message types (commands/events/composites), not nested types.
    // Composites are included so the (deprecated) per-assembly switch stays consistent with the modern
    // JsonContextRegistry name map — both must resolve composites by name for outbox/inbox fan-out.
    var messageTypes = allTypes.Where(t => t.IsCommand || t.IsEvent || t.IsComposite);
    var typeMappings = messageTypes.Select(type => {
      // Use CLR type name format (uses + for nested types) for runtime type resolution
      // ClrTypeName is like "MyApp.Commands.CreateOrder" or "MyApp.AuthContracts+LoginCommand"
      return $"    \"{type.ClrTypeName}, {actualAssemblyName}\" => context.GetTypeInfoInternal(typeof({type.FullyQualifiedName}), options),";
    });
    sb.AppendLine(string.Join("\n", typeMappings));

    sb.AppendLine("    _ => (JsonTypeInfo?)null  // Type not found in this assembly");
    sb.AppendLine("  };");
    sb.AppendLine();
    sb.AppendLine("  return typeInfo;");
    sb.AppendLine("}");

    return sb.ToString();
  }

  private static string _generateCoreTypeFactories(Assembly assembly) {
    var sb = new System.Text.StringBuilder();

    // Load snippet
    var coreTypeFactorySnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "CORE_TYPE_FACTORY");

    // MessageId factory - use custom AOT-compatible converter
    sb.AppendLine(coreTypeFactorySnippet.Replace(PLACEHOLDER_TYPE_NAME, PLACEHOLDER_MESSAGE_ID));
    sb.AppendLine();

    // CorrelationId factory - use custom AOT-compatible converter
    sb.AppendLine(coreTypeFactorySnippet.Replace("__TYPE_NAME__", "CorrelationId"));
    sb.AppendLine();

    // Infrastructure types will use default serialization - we only need special handling for MessageId and CorrelationId

    return sb.ToString();
  }

  private static string _generateMessageTypeFactories(Assembly assembly, ImmutableArray<JsonMessageTypeInfo> messages) {
    var sb = new StringBuilder();

    // Load snippets
    var propertyCreationSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "PROPERTY_CREATION_CALL");

    var parameterInfoSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "PARAMETER_INFO_VALUES");

    var vectorConverterSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "STORED_VECTOR_CONVERTER");

    var getTypeInfoSnippets = _loadGetTypeInfoSnippets(assembly);
    var classes = _metadataClasses(messages);
    for (var index = 0; index < classes.Count; index++) {
      sb.AppendLine("/// <summary>Metadata factories for a share of the context's types, so no one type holds them all (#2840).</summary>");
      // Compiler-generated, as the closure class that held these lambdas before was: a tool that walks DeclaringType
      // while the type is [CompilerGenerated] reaches the context, so the context's own code is never read as a caller.
      sb.AppendLine("[global::System.Runtime.CompilerServices.CompilerGenerated]");
      sb.AppendLine($"private static class {_metadataClassName(index)} {{");
      _appendMetadataClassDispatcher(sb, getTypeInfoSnippets, classes[index]);
      foreach (var message in classes[index]) {
        var constructionMembers = _constructionMembers(message);

        _generateFactoryMethod(sb, message, constructionMembers);
        _generatePropertyCreationMethod(sb, message, constructionMembers, propertyCreationSnippet, vectorConverterSnippet);
        if (constructionMembers.Length > 0) {
          _generateCtorParamsMethod(sb, message, constructionMembers, parameterInfoSnippet);
        }
      }
      sb.AppendLine("}");
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// The most methods a metadata class is given, counting the lambdas the compiler moves into its closure class.
  /// A .NET type holds at most 65,535 methods, and the assembly fails to load past that while the build stays green.
  /// </summary>
  private const int METADATA_CLASS_METHOD_BUDGET = 2_048;

  /// <summary>
  /// The methods a type's metadata costs its class, an upper bound: its factory, property and constructor-parameter
  /// methods and its creator lambda, then per property a getter, a setter and an init accessor.
  /// </summary>
  private static int _metadataMethodWeight(JsonMessageTypeInfo type) => 4 + (3 * type.Properties.Length);

  /// <summary>
  /// Splits the context's types, in order, into the nested classes their metadata factories are written in (#2840).
  /// Each class takes types until the next would pass <see cref="METADATA_CLASS_METHOD_BUDGET"/>, so no class, and no
  /// closure class the compiler generates for its lambdas, grows with the number of types the assembly carries. A type
  /// heavier than the budget gets a class of its own.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Component.Tests/MessageJsonContextMethodLimitTests.cs</tests>
  private static List<List<JsonMessageTypeInfo>> _metadataClasses(ImmutableArray<JsonMessageTypeInfo> types) {
    var classes = new List<List<JsonMessageTypeInfo>>();
    var current = new List<JsonMessageTypeInfo>();
    var weight = 0;
    foreach (var type in types) {
      var typeWeight = _metadataMethodWeight(type);
      if (current.Count > 0 && weight + typeWeight > METADATA_CLASS_METHOD_BUDGET) {
        classes.Add(current);
        current = [];
        weight = 0;
      }
      current.Add(type);
      weight += typeWeight;
    }
    if (current.Count > 0) {
      classes.Add(current);
    }
    return classes;
  }

  /// <summary>The name of the metadata class at <paramref name="index"/>.</summary>
  private static string _metadataClassName(int index) =>
    "MessageTypeMetadata" + index.ToString(CultureInfo.InvariantCulture);

  /// <summary>
  /// The writable members a construction sets, in the order the creator's arguments carry them: the leading
  /// <see cref="JsonMessageTypeInfo.ConstructorArgumentCount"/> the public constructor takes, then those the object
  /// initializer must set. Every other writable member is set after construction through its setter, and only when the
  /// document holds its key, so a member the document lacks keeps its initializer (#2374).
  /// </summary>
  private static PropertyInfo[] _constructionMembers(JsonMessageTypeInfo message) {
    var writable = message.Properties.Where(static p => p.CanWrite).ToArray();
    var bound = message.ConstructorArgumentCount;
    return [.. writable.Take(bound), .. writable.Skip(bound).Where(_staysInInitializer)];
  }

  /// <summary>
  /// Whether a writable member past the constructor's arguments is set in the object initializer rather than after
  /// construction: a <see langword="required"/> member, which a construction must set to compile; a member declared
  /// required for reading, whose absence the reader decides (#1874); and an init-only member whose accessor generated
  /// code cannot reach. Each of these reads as its type's default when the document lacks its key.
  /// </summary>
  private static bool _staysInInitializer(PropertyInfo prop) =>
    prop.IsRequiredKeyword || prop.IsRequired || (prop.IsInitOnly && prop.InitAccessorOwner is null);

  /// <summary>
  /// Generates the main Create_ factory method with deferred property initialization.
  /// Supports both parameterized constructors and object initializers.
  /// </summary>
  private static void _generateFactoryMethod(StringBuilder sb, JsonMessageTypeInfo message, PropertyInfo[] constructionMembers) {
    sb.AppendLine($"internal static JsonTypeInfo<{message.FullyQualifiedName}> Create_{message.UniqueIdentifier}(MessageJsonContext context, JsonSerializerOptions options) {{");

    // Generate different code based on constructor type
    sb.AppendLine($"  var objectInfo = new JsonObjectInfoValues<{message.FullyQualifiedName}> {{");
    _appendObjectCreator(sb, message, constructionMembers);
    if (constructionMembers.Length == 0) {
      sb.AppendLine($"      PropertyMetadataInitializer = _ => CreatePropertiesFor_{message.UniqueIdentifier}(context, options)");
    } else {
      sb.AppendLine($"      PropertyMetadataInitializer = _ => CreatePropertiesFor_{message.UniqueIdentifier}(context, options),");
      sb.AppendLine($"      ConstructorParameterMetadataInitializer = () => CreateCtorParamsFor_{message.UniqueIdentifier}()");
    }
    sb.AppendLine("  };");
    sb.AppendLine();

    // Create JsonTypeInfo and CACHE IT IMMEDIATELY before returning
    // This is critical for self-referencing types
    sb.AppendLine("  var jsonTypeInfo = JsonMetadataServices.CreateObjectInfo(options, objectInfo);");
    if (message.Protection is { IsDocument: false }) {
      // #2850: the object's subject ids are current while its protected members are written.
      sb.AppendLine("  jsonTypeInfo.OnSerializing = global::Whizbang.Core.DataProtection.SubjectKeyLeaseScope.EnterObject;");
      sb.AppendLine("  jsonTypeInfo.OnSerialized = global::Whizbang.Core.DataProtection.SubjectKeyLeaseScope.ExitObject;");
    }
    sb.AppendLine($"  TypeInfoCacheFor(options)[typeof({message.FullyQualifiedName})] = jsonTypeInfo;");
    sb.AppendLine("  jsonTypeInfo.OriginatingResolver = context;");
    sb.AppendLine("  return jsonTypeInfo;");
    sb.AppendLine("}");
    sb.AppendLine();
  }

  /// <summary>
  /// Appends the creator that builds the type from the construction members (<see cref="_constructionMembers"/>): the
  /// leading <see cref="JsonMessageTypeInfo.ConstructorArgumentCount"/> go to the public constructor that takes them,
  /// and the rest are set in an object initializer after it. A positional record whose base record contributes members
  /// of its own has only the positional constructor, so it takes both (#2016); a parameterless construction does not
  /// compile. A type with no construction members is built by its parameterless constructor, and every member the
  /// document holds is set through its setter (#2374).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextPositionalRecordTests.cs:Generator_APositionalRecordDerivingFromOpeningBalance_PassesThePositionalMemberAndInitializesTheBaseAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextMemberInitializerTests.cs</tests>
  private static void _appendObjectCreator(StringBuilder sb, JsonMessageTypeInfo message, PropertyInfo[] constructionMembers) {
    if (constructionMembers.Length == 0) {
      sb.AppendLine($"      ObjectCreator = static () => new {message.FullyQualifiedName}(),");
      return;
    }

    var bound = message.ConstructorArgumentCount;
    if (bound == 0) {
      sb.AppendLine($"      ObjectWithParameterizedConstructorCreator = static args => new {message.FullyQualifiedName}() {{");
      _appendObjectInitializerArgs(sb, constructionMembers, 0);
      sb.AppendLine("      },");
      return;
    }

    sb.AppendLine($"      ObjectWithParameterizedConstructorCreator = static args => new {message.FullyQualifiedName}(");
    _appendConstructorArgs(sb, constructionMembers, bound);
    if (bound == constructionMembers.Length) {
      sb.AppendLine("      ),");
      return;
    }
    sb.AppendLine("      ) {");
    _appendObjectInitializerArgs(sb, constructionMembers, bound);
    sb.AppendLine("      },");
  }

  /// <summary>
  /// Appends typed constructor argument casts for the first <paramref name="count"/> writable properties.
  /// </summary>
  private static void _appendConstructorArgs(StringBuilder sb, PropertyInfo[] writableProperties, int count) {
    for (int i = 0; i < count; i++) {
      var prop = writableProperties[i];
      var comma = i < count - 1 ? "," : "";
      sb.AppendLine($"          ({prop.Type})args[{i}]{comma}");
    }
  }

  /// <summary>
  /// Appends object initializer assignments for the writable properties from <paramref name="start"/> on.
  /// </summary>
  private static void _appendObjectInitializerArgs(StringBuilder sb, PropertyInfo[] writableProperties, int start) {
    for (int i = start; i < writableProperties.Length; i++) {
      var prop = writableProperties[i];
      var comma = i < writableProperties.Length - 1 ? "," : "";
      sb.AppendLine($"          {prop.Name} = ({prop.Type})args[{i}]{comma}");
    }
  }

  /// <summary>
  /// Generates the deferred property creation method for a message type, preceded by the <c>[UnsafeAccessor]</c> that
  /// calls the init accessor of each init-only member set after construction (#2374).
  /// </summary>
  private static void _generatePropertyCreationMethod(
      StringBuilder sb, JsonMessageTypeInfo message, PropertyInfo[] constructionMembers, string propertyCreationSnippet,
      string vectorConverterSnippet) {
    var construction = new HashSet<string>(constructionMembers.Select(static p => p.Name), StringComparer.Ordinal);
    foreach (var prop in message.Properties.Where(p => p.IsInitOnly && !construction.Contains(p.Name))) {
      sb.AppendLine($"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"set_{prop.Name}\")]");
      sb.AppendLine($"private static extern void {_initAccessorName(message, prop)}({prop.InitAccessorOwner} target, {prop.Type} value);");
      sb.AppendLine();
    }

    sb.AppendLine($"private static JsonPropertyInfo[] CreatePropertiesFor_{message.UniqueIdentifier}(MessageJsonContext context, JsonSerializerOptions options) {{");
    sb.AppendLine($"  var properties = new JsonPropertyInfo[{message.Properties.Length}];");
    sb.AppendLine();

    for (int i = 0; i < message.Properties.Length; i++) {
      var prop = message.Properties[i];
      var refused = prop.IsRequired && message.RequiredMembers == RequiredMemberReading.Refused;
      var setter = _setter(message, prop, construction.Contains(prop.Name), refused);

      var propertyCode = propertyCreationSnippet
          .Replace(PLACEHOLDER_INDEX, i.ToString(CultureInfo.InvariantCulture))
          .Replace(PLACEHOLDER_PROPERTY_TYPE, prop.Type)
          .Replace(PLACEHOLDER_PROPERTY_NAME, prop.Name)
          .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, _stringLiteralContent(prop.WireName))
          .Replace(PLACEHOLDER_MESSAGE_TYPE, message.FullyQualifiedName)
          .Replace(PLACEHOLDER_SETTER, setter)
          .Replace(PLACEHOLDER_CONTEXT, METADATA_CLASS_CONTEXT);

      sb.AppendLine(propertyCode);
      if (_ignoreConditionStatement(prop, i) is { } ignoreCondition) {
        sb.AppendLine(ignoreCondition);
      }
      if (refused) {
        sb.AppendLine($"  properties[{i}].IsRequired = true;");
      }
      if (_storedVectorConverterStatement(vectorConverterSnippet, prop, i) is { } vectorConverter) {
        sb.AppendLine(vectorConverter);
      }
      if (_protectedMemberConverterStatement(message, prop, i) is { } protectedConverter) {
        sb.AppendLine(protectedConverter);
      }
      sb.AppendLine();
    }
    sb.AppendLine("  return properties;");
    sb.AppendLine("}");
    sb.AppendLine();
  }

  /// <summary>
  /// The setter System.Text.Json calls for a member the document holds. A read-only member or a construction member
  /// has none (<see cref="_boundThroughConstructorSetter"/>); any other member is set after construction, an init-only
  /// one through its <c>[UnsafeAccessor]</c>, so a member the document lacks keeps its initializer (#2374).
  /// </summary>
  private static string _setter(JsonMessageTypeInfo message, PropertyInfo prop, bool isConstructionMember, bool refused) {
    if (!prop.CanWrite || isConstructionMember) {
      return _boundThroughConstructorSetter(prop, refused);
    }
    return prop.IsInitOnly
      ? $"static (obj, value) => {_initAccessorName(message, prop)}(({prop.InitAccessorOwner})obj, value!)"
      : $"(obj, value) => (({message.FullyQualifiedName})obj).{prop.Name} = value!";
  }

  /// <summary>The name of the generated <c>[UnsafeAccessor]</c> for an init-only member of a message.</summary>
  private static string _initAccessorName(JsonMessageTypeInfo message, PropertyInfo prop) =>
    $"InitAccessorFor_{message.UniqueIdentifier}_{prop.Name}";

  /// <summary>
  /// The setter of a property set only through its constructor parameter (an init-only or positional member):
  /// none, unless the reader refuses a document missing it. System.Text.Json refuses a required property with no
  /// setter even when a constructor parameter fills it, and never calls the setter of a property a parameter fills, so
  /// a refused one gets a setter that says so if it is ever reached (#1874).
  /// </summary>
  private static string _boundThroughConstructorSetter(PropertyInfo prop, bool refused) =>
    refused
      ? $"static (_, _) => throw new global::System.InvalidOperationException(\"{prop.Name} is set through its constructor parameter.\")"
      : "null";

  /// <summary>
  /// Generates the deferred constructor params creation method for a message type.
  /// </summary>
  private static void _generateCtorParamsMethod(StringBuilder sb, JsonMessageTypeInfo message, PropertyInfo[] constructionMembers, string parameterInfoSnippet) {
    sb.AppendLine($"private static JsonParameterInfoValues[] CreateCtorParamsFor_{message.UniqueIdentifier}() {{");
    sb.AppendLine($"  var ctorParams = new JsonParameterInfoValues[{constructionMembers.Length}];");
    for (int i = 0; i < constructionMembers.Length; i++) {
      var prop = constructionMembers[i];
      var parameterCode = parameterInfoSnippet
          .Replace(PLACEHOLDER_INDEX, i.ToString(CultureInfo.InvariantCulture))
          .Replace(PLACEHOLDER_PARAMETER_NAME, prop.Name)
          .Replace(PLACEHOLDER_PROPERTY_TYPE, _getTypeOfExpression(prop));

      sb.AppendLine(parameterCode);
    }
    sb.AppendLine("  return ctorParams;");
    sb.AppendLine("}");
    sb.AppendLine();
  }

  /// <summary>The type parameter the one generic envelope factory is written over.</summary>
  private const string ENVELOPE_PAYLOAD_TYPE = "TMessage";

  /// <summary>
  /// The envelope, hop list and message id types the generic envelope factory names, fully qualified: the factory is
  /// emitted into every context, and a consumer namespace that declares a type of the same simple name would otherwise
  /// capture the reference.
  /// </summary>
  private const string ENVELOPE_TYPE = "global::Whizbang.Core.Observability.MessageEnvelope<" + ENVELOPE_PAYLOAD_TYPE + ">";
  private const string ENVELOPE_HOPS_TYPE = "global::System.Collections.Generic.List<global::Whizbang.Core.Observability.MessageHop>";
  private const string ENVELOPE_MESSAGE_ID_TYPE = "global::Whizbang.Core.ValueObjects.MessageId";

  /// <summary>
  /// Generates the one generic factory every <c>MessageEnvelope&lt;T&gt;</c> is built by (#2840). The envelope's
  /// members are the same for every message type, so its getters, setters, <c>ShouldSerialize</c> predicates and
  /// constructor are written once over <c>TMessage</c>: a message type adds no method to the context, and an
  /// envelope field costs a constant number of methods however many message types the assembly carries. Emitting
  /// them per message type put two methods per field per type into one compiler-generated closure class, and a
  /// large contracts assembly crossed the CLR's 65,535-methods-per-type limit and failed to load.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Component.Tests/MessageJsonContextMethodLimitTests.cs</tests>
  private static string _generateMessageEnvelopeFactories(Assembly assembly) {
    var sb = new StringBuilder();

    // Load snippets
    var propertyCreationSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "PROPERTY_CREATION_CALL");

    var parameterInfoSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "PARAMETER_INFO_VALUES");

    sb.AppendLine($"private JsonTypeInfo<{ENVELOPE_TYPE}> CreateMessageEnvelope<{ENVELOPE_PAYLOAD_TYPE}>(JsonSerializerOptions options) {{");

    // Generate properties array for MessageEnvelope<T>: MessageId, Payload, Hops, Target, StateOnly, Priority,
    // then the init-only envelope fields the wire carries (version, dispatch context, origin, causality).
    sb.AppendLine($"  var properties = new JsonPropertyInfo[{6 + _initOnlyEnvelopeFields.Length}];");
    sb.AppendLine();

    // Property 0: MessageId using snippet - JSON name is "id" per [JsonPropertyName] on MessageEnvelope
    var messageIdProperty = propertyCreationSnippet
        .Replace(PLACEHOLDER_INDEX, "0")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, ENVELOPE_MESSAGE_ID_TYPE)
        .Replace(PLACEHOLDER_PROPERTY_NAME, PLACEHOLDER_MESSAGE_ID)
        .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, "id")
        .Replace(PLACEHOLDER_MESSAGE_TYPE, ENVELOPE_TYPE)
        .Replace(PLACEHOLDER_CONTEXT, "this")
        .Replace(PLACEHOLDER_SETTER, "null,  // MessageEnvelope uses constructor, no setter needed");
    sb.AppendLine(messageIdProperty);
    sb.AppendLine();

    // Property 1: Payload using snippet - JSON name is "p" per [JsonPropertyName] on MessageEnvelope
    var payloadProperty = propertyCreationSnippet
        .Replace(PLACEHOLDER_INDEX, "1")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, ENVELOPE_PAYLOAD_TYPE)
        .Replace(PLACEHOLDER_PROPERTY_NAME, "Payload")
        .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, "p")
        .Replace(PLACEHOLDER_MESSAGE_TYPE, ENVELOPE_TYPE)
        .Replace(PLACEHOLDER_CONTEXT, "this")
        .Replace(PLACEHOLDER_SETTER, "null,  // MessageEnvelope uses constructor, no setter needed");
    sb.AppendLine(payloadProperty);
    sb.AppendLine();

    // Property 2: Hops using snippet - JSON name is "h" per [JsonPropertyName] on MessageEnvelope
    var hopsProperty = propertyCreationSnippet
        .Replace(PLACEHOLDER_INDEX, "2")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, ENVELOPE_HOPS_TYPE)
        .Replace(PLACEHOLDER_PROPERTY_NAME, "Hops")
        .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, "h")
        .Replace(PLACEHOLDER_MESSAGE_TYPE, ENVELOPE_TYPE)
        .Replace(PLACEHOLDER_CONTEXT, "this")
        .Replace(PLACEHOLDER_SETTER, "null,  // MessageEnvelope uses constructor, no setter needed");
    sb.AppendLine(hopsProperty);
    sb.AppendLine();

    // Properties 3+4: Target ("tgt") + StateOnly ("sto"): the two envelope fields the
    // conversion layer deliberately preserves (directed delivery + Phase S state-only). The
    // wire (serialized via the attribute-honoring MessageEnvelope<JsonElement> shape) carries
    // both; a typed receive factory that drops them un-directs the envelope and re-fires
    // trigger receptors on backfilled history at the consumer. Both are settable, so they ride
    // as setter properties beside the 3-arg constructor.
    var targetProperty = propertyCreationSnippet
        .Replace(PLACEHOLDER_INDEX, "3")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, "string?")
        .Replace(PLACEHOLDER_PROPERTY_NAME, "Target")
        .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, "tgt")
        .Replace(PLACEHOLDER_MESSAGE_TYPE, ENVELOPE_TYPE)
        .Replace(PLACEHOLDER_CONTEXT, "this")
        .Replace(PLACEHOLDER_SETTER, $"(obj, value) => (({ENVELOPE_TYPE})obj).Target = value");
    sb.AppendLine(targetProperty);
    sb.AppendLine();

    var stateOnlyProperty = propertyCreationSnippet
        .Replace(PLACEHOLDER_INDEX, "4")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, "bool")
        .Replace(PLACEHOLDER_PROPERTY_NAME, "StateOnly")
        .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, "sto")
        .Replace(PLACEHOLDER_MESSAGE_TYPE, ENVELOPE_TYPE)
        .Replace(PLACEHOLDER_CONTEXT, "this")
        .Replace(PLACEHOLDER_SETTER, $"(obj, value) => (({ENVELOPE_TYPE})obj).StateOnly = value");
    sb.AppendLine(stateOnlyProperty);
    sb.AppendLine();

    // Property 5: Priority ("pri"): priority step 1. The number the producer declared rides the typed
    // receive like Target and StateOnly; a factory that drops it hands every typed envelope to the consumer
    // undeclared. Omitted when zero, the same as the attribute-honoring MessageEnvelope<JsonElement> shape.
    var priorityProperty = propertyCreationSnippet
        .Replace(PLACEHOLDER_INDEX, "5")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, "int")
        .Replace(PLACEHOLDER_PROPERTY_NAME, "Priority")
        .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, "pri")
        .Replace(PLACEHOLDER_MESSAGE_TYPE, ENVELOPE_TYPE)
        .Replace(PLACEHOLDER_CONTEXT, "this")
        .Replace(PLACEHOLDER_SETTER, $"(obj, value) => (({ENVELOPE_TYPE})obj).Priority = value");
    sb.AppendLine(priorityProperty);
    sb.AppendLine("  properties[5].ShouldSerialize = ShouldSerializeWhenNonZero;");
    sb.AppendLine();

    _appendInitOnlyEnvelopeProperties(sb, propertyCreationSnippet);

    // Constructor parameters using snippet
    sb.AppendLine($"  var ctorParams = new JsonParameterInfoValues[{3 + _initOnlyEnvelopeFields.Length}];");

    var messageIdParam = parameterInfoSnippet
        .Replace(PLACEHOLDER_INDEX, "0")
        .Replace(PLACEHOLDER_PARAMETER_NAME, "messageId")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, ENVELOPE_MESSAGE_ID_TYPE);
    sb.AppendLine(messageIdParam);

    var payloadParam = parameterInfoSnippet
        .Replace(PLACEHOLDER_INDEX, "1")
        .Replace(PLACEHOLDER_PARAMETER_NAME, "payload")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, ENVELOPE_PAYLOAD_TYPE);
    sb.AppendLine(payloadParam);

    var hopsParam = parameterInfoSnippet
        .Replace(PLACEHOLDER_INDEX, "2")
        .Replace(PLACEHOLDER_PARAMETER_NAME, "hops")
        .Replace(PLACEHOLDER_PROPERTY_TYPE, ENVELOPE_HOPS_TYPE);
    sb.AppendLine(hopsParam);
    _appendInitOnlyEnvelopeParameters(sb);
    sb.AppendLine();

    // Create JsonObjectInfoValues. Version and DispatchContext bind through the constructor (which keeps
    // the v1 default when dc is absent); the origin and causality fields are init-only member initializers.
    sb.AppendLine($"  var objectInfo = new JsonObjectInfoValues<{ENVELOPE_TYPE}> {{");
    sb.AppendLine($"      ObjectWithParameterizedConstructorCreator = static args => new {ENVELOPE_TYPE}(");
    sb.AppendLine($"          ({ENVELOPE_MESSAGE_ID_TYPE})args[0],");
    sb.AppendLine($"          ({ENVELOPE_PAYLOAD_TYPE})args[1],");
    sb.AppendLine($"          ({ENVELOPE_HOPS_TYPE})args[2],");
    sb.AppendLine("          (int)args[3],");
    sb.AppendLine($"          ({MESSAGE_DISPATCH_CONTEXT_TYPE}?)args[4]) {{");
    for (var i = 2; i < _initOnlyEnvelopeFields.Length; i++) {
      var field = _initOnlyEnvelopeFields[i];
      sb.AppendLine($"        {field.PropertyName} = ({field.Type})args[{3 + i}],");
    }
    sb.AppendLine("      },");
    sb.AppendLine("      PropertyMetadataInitializer = _ => properties,");
    sb.AppendLine("      ConstructorParameterMetadataInitializer = () => ctorParams");
    sb.AppendLine("  };");
    sb.AppendLine();

    // Create JsonTypeInfo
    sb.AppendLine("  var jsonTypeInfo = JsonMetadataServices.CreateObjectInfo(options, objectInfo);");
    sb.AppendLine("  jsonTypeInfo.OriginatingResolver = this;");
    sb.AppendLine("  return jsonTypeInfo;");
    sb.AppendLine("}");
    sb.AppendLine();

    return sb.ToString();
  }

  /// <summary>Fully qualified name of the envelope's dispatch context type, as generated code spells it.</summary>
  private const string MESSAGE_DISPATCH_CONTEXT_TYPE = "global::Whizbang.Core.Observability.MessageDispatchContext";

  /// <summary>
  /// The init-only <c>MessageEnvelope&lt;T&gt;</c> fields the wire carries beside the six settable ones, in
  /// constructor-parameter order after <c>messageId</c>, <c>payload</c> and <c>hops</c>. The first two are
  /// constructor parameters; the rest bind as member initializers. Every wire name matches the
  /// <c>[JsonPropertyName]</c> the attribute-honoring <c>MessageEnvelope&lt;JsonElement&gt;</c> shape writes:
  /// a typed receive that does not name <c>sid</c>/<c>sseq</c> stores every received event as locally
  /// originated, and stream integrity can no longer attribute it (#1029).
  /// </summary>
  private static readonly (string PropertyName, string ParameterName, string WireName, string Type, bool OmitWhenNull)[] _initOnlyEnvelopeFields = [
    ("Version", "version", "v", "int", false),
    ("DispatchContext", "dispatchContext", "dc", MESSAGE_DISPATCH_CONTEXT_TYPE, false),
    ("SourceServiceId", "SourceServiceId", "sid", "global::System.Guid", false),
    ("SourceCommitSequence", "SourceCommitSequence", "sseq", "long", false),
    ("CausedByServiceId", "CausedByServiceId", "cbid", "global::System.Guid?", false),
    ("CausedByCommitSequence", "CausedByCommitSequence", "cbseq", "long?", false),
    // #1627: an order-critical event's published predecessor. Omitted when null, as the attribute-honoring shape omits
    // it, so the normal flow puts nothing new on the wire.
    ("PredecessorCommitSequence", "PredecessorCommitSequence", "pseq", "long?", true),
    ("PredecessorType", "PredecessorType", "ptyp", "string?", true),
    // #2800: the version the origin appended the event at, so an event published before its stamp keeps a position.
    // Omitted when null, so a message that is not an event puts nothing new on the wire.
    ("SourceStreamVersion", "SourceStreamVersion", "sver", "long?", true),
    // #2832: the fingerprint of the inputs a derived id came from, so a receiver's store can tell a retry from a
    // collision. Omitted when null, so a message with a minted id puts nothing new on the wire.
    ("DerivationFingerprint", "DerivationFingerprint", "dfp", "int?", true),
    // #3216: an ordinary composite's child positions by ordinal. Omitted when null, so every other message puts nothing
    // new on the wire.
    ("InnerSourceCommitSequences", "InnerSourceCommitSequences", "iseq", POSITION_LIST_TYPE, true),
    ("InnerSourceStreamVersions", "InnerSourceStreamVersions", "iver", POSITION_LIST_TYPE, true),
  ];

  /// <summary>The type of an envelope's list of child positions (#3216), as generated code spells it.</summary>
  private const string POSITION_LIST_TYPE = "global::System.Collections.Generic.List<long>?";

  /// <summary>Appends the init-only envelope fields as read-only properties (indices 6 onward).</summary>
  private static void _appendInitOnlyEnvelopeProperties(StringBuilder sb, string propertyCreationSnippet) {
    for (var i = 0; i < _initOnlyEnvelopeFields.Length; i++) {
      var field = _initOnlyEnvelopeFields[i];
      sb.AppendLine(propertyCreationSnippet
          .Replace(PLACEHOLDER_INDEX, (6 + i).ToString(CultureInfo.InvariantCulture))
          .Replace(PLACEHOLDER_PROPERTY_TYPE, field.Type)
          .Replace(PLACEHOLDER_PROPERTY_NAME, field.PropertyName)
          .Replace(PLACEHOLDER_JSON_PROPERTY_NAME, field.WireName)
          .Replace(PLACEHOLDER_MESSAGE_TYPE, ENVELOPE_TYPE)
          .Replace(PLACEHOLDER_CONTEXT, "this")
          .Replace(PLACEHOLDER_SETTER, "null,  // init-only: bound through the constructor call"));
      if (field.OmitWhenNull) {
        sb.AppendLine($"  properties[{(6 + i).ToString(CultureInfo.InvariantCulture)}].ShouldSerialize = ShouldSerializeWhenNotNull;");
      }
      sb.AppendLine();
    }
  }

  /// <summary>
  /// Appends the constructor parameters for the init-only envelope fields (positions 3 onward). A wire written
  /// before a field existed binds to the unstamped value instead of failing: a missing <c>v</c> is version 1
  /// (declared here, since its type default is 0), and every other missing field takes its type default,
  /// so a missing <c>dc</c> reaches the constructor as null and becomes the v1 dispatch context.
  /// </summary>
  private static void _appendInitOnlyEnvelopeParameters(StringBuilder sb) {
    for (var i = 0; i < _initOnlyEnvelopeFields.Length; i++) {
      var field = _initOnlyEnvelopeFields[i];
      var position = (3 + i).ToString(CultureInfo.InvariantCulture);
      var isVersion = field.WireName == "v";
      sb.AppendLine($"  ctorParams[{position}] = new JsonParameterInfoValues {{");
      sb.AppendLine($"    Name = \"{field.ParameterName}\",");
      // typeof() takes no nullable reference annotation: string? is typeof(string).
      var parameterType = field.Type is "string?" or POSITION_LIST_TYPE ? field.Type.TrimEnd('?') : field.Type;
      sb.AppendLine($"    ParameterType = typeof({parameterType}),");
      sb.AppendLine($"    Position = {position},");
      sb.AppendLine($"    HasDefaultValue = {(isVersion ? "true" : "false")},");
      sb.AppendLine($"    DefaultValue = {(isVersion ? "1" : "null")}");
      sb.AppendLine("  };");
    }
  }

  private static string _generateAssemblyAwareHelper(Assembly assembly, ImmutableArray<WhizbangIdTypeInfo> converters, ImmutableArray<JsonMessageTypeInfo> messages, string? compilationAssemblyName, ImmutableArray<RenameAlias> renameAliases) {
    // Load snippet template
    var createOptionsSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "HELPER_CREATE_OPTIONS");

    // Get assembly name for type registrations
    var actualAssemblyName = compilationAssemblyName ?? "Unknown";

    // Build all registrations using helper methods
    var registrations = new System.Text.StringBuilder();

    // Generate converter registrations (WhizbangId types)
    _generateConverterRegistrations(registrations, converters);

    // Generate message type registrations for cross-assembly resolution.
    // Composites MUST be included: the outbox-flush and inbox fan-out lifecycle deserializers resolve every
    // row BY NAME via JsonContextRegistry.GetTypeInfoByName. A composite is IMessage but not IEvent, so
    // without this it gets RegisterDerivedType (polymorphism) only, never RegisterTypeName → GetTypeInfoByName
    // returns null → "Failed to resolve message type" storm and the composite never fans out.
    var messageTypes = messages.Where(m => m.IsCommand || m.IsEvent || m.IsComposite || m.IsSerializable).ToList();
    _generateMessageTypeRegistrations(registrations, messageTypes, actualAssemblyName);

    // Generate MessageEnvelope<T> wrapper type registrations for transport
    _generateEnvelopeTypeRegistrations(registrations, messageTypes, actualAssemblyName);

    // Rename platform (P1): register FORMER type-name aliases so events written under a prior CLR name resolve.
    _generateRenameAliasRegistrations(registrations, messageTypes, actualAssemblyName, renameAliases);

    // Replace placeholder and return
    return createOptionsSnippet.Replace("__CONVERTER_REGISTRATIONS__", registrations.ToString());
  }

  /// <summary>
  /// Discovers nested custom types used in message properties (e.g., OrderLineItem inside List&lt;OrderLineItem&gt;).
  /// Uses queue-based recursion to discover deeply nested types (e.g., Event → Stage → Step → Action).
  /// Also discovers types used as direct properties (non-collection), not just collection element types.
  /// These types need JsonTypeInfo generated for AOT serialization to work properly.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithDeeplyNestedTypes_DiscoversAllLevelsAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithCircularReferences_HandlesWithoutInfiniteLoopAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithSelfReferencingType_HandlesCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithDirectPropertyNestedType_DiscoversNestedTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithDeepDirectPropertyNesting_DiscoversAllTypesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithMixedCollectionAndDirectNestedTypes_DiscoversAllTypesAsync</tests>
  private static (ImmutableArray<JsonMessageTypeInfo> NestedTypes, ImmutableArray<PolymorphicTypeInfo> PolymorphicTypes) _discoverNestedTypes(
      ImmutableArray<JsonMessageTypeInfo> messages,
      Compilation compilation) {

    var nestedTypes = new Dictionary<string, JsonMessageTypeInfo>();
    var discoveredPolymorphicTypes = new Dictionary<string, PolymorphicTypeInfo>();

    // Use a queue to process types recursively - starts with all message types
    var typesToProcess = new Queue<JsonMessageTypeInfo>(messages);

    // Track all processed types to prevent infinite loops (circular references, self-references)
    var processedTypes = new HashSet<string>(messages.Select(m => m.FullyQualifiedName));

    while (typesToProcess.Count > 0) {
      var currentType = typesToProcess.Dequeue();

      foreach (var property in currentType.Properties) {
        _processPropertyForNestedTypeDiscovery(
          property, compilation, nestedTypes, discoveredPolymorphicTypes, processedTypes, typesToProcess);
      }
    }

    return (nestedTypes.Values.ToImmutableArray(), discoveredPolymorphicTypes.Values.ToImmutableArray());
  }

  private static void _processPropertyForNestedTypeDiscovery(
      PropertyInfo property,
      Compilation compilation,
      Dictionary<string, JsonMessageTypeInfo> nestedTypes,
      Dictionary<string, PolymorphicTypeInfo> discoveredPolymorphicTypes,
      HashSet<string> processedTypes,
      Queue<JsonMessageTypeInfo> typesToProcess) {

    // Try to extract type from collections first, then check for direct property types
    var elementTypeName = _extractElementType(property.Type);
    var typeNameToProcess = elementTypeName ?? _extractDirectPropertyType(property.Type);

    if (typeNameToProcess == null ||
        processedTypes.Contains(typeNameToProcess) ||
        _isPrimitiveOrFrameworkType(typeNameToProcess) ||
        typeNameToProcess.StartsWith(GLOBAL_SYSTEM_PREFIX, StringComparison.Ordinal)) {
      return;
    }

    var typeSymbol = _tryGetPublicTypeSymbol(typeNameToProcess, compilation);
    if (typeSymbol == null || typeSymbol.TypeKind == TypeKind.Enum) {
      return;
    }

    // Handle abstract types with [JsonPolymorphic] - discover their derived types
    if (typeSymbol.IsAbstract) {
      _processAbstractPolymorphicType(typeSymbol, typeNameToProcess, nestedTypes, discoveredPolymorphicTypes, processedTypes, typesToProcess);
      processedTypes.Add(typeNameToProcess);
      return;
    }

    // Skip [WhizbangId] types - they have their own converters
    if (_hasWhizbangIdAttribute(typeSymbol)) {
      return;
    }

    // Extract properties and detect constructor
    var nestedProperties = _extractPropertiesFromType(typeSymbol);
    var clrTypeName = _getClrTypeName(typeSymbol);

    var nestedTypeInfo = new JsonMessageTypeInfo(
        FullyQualifiedName: typeNameToProcess,
        ClrTypeName: clrTypeName,
        SimpleName: TypeNameUtilities.SimpleName(typeSymbol),
        IsCommand: false,
        IsEvent: false,
        IsSerializable: false,
        IsComposite: false,
        Properties: nestedProperties,
        ConstructorArgumentCount: _constructorArgumentCount(typeSymbol, nestedProperties)
    );

    nestedTypes[typeNameToProcess] = nestedTypeInfo;
    processedTypes.Add(typeNameToProcess);
    typesToProcess.Enqueue(nestedTypeInfo);
  }

  /// <summary>
  /// Processes an abstract type with [JsonPolymorphic] attribute, discovering its derived types.
  /// </summary>
  private static void _processAbstractPolymorphicType(
      INamedTypeSymbol typeSymbol,
      string typeNameToProcess,
      Dictionary<string, JsonMessageTypeInfo> nestedTypes,
      Dictionary<string, PolymorphicTypeInfo> discoveredPolymorphicTypes,
      HashSet<string> processedTypes,
      Queue<JsonMessageTypeInfo> typesToProcess) {

    if (!_hasJsonPolymorphicAttribute(typeSymbol)) {
      return;
    }

    var derivedTypes = _discoverDerivedTypesFromAttributes(typeSymbol);
    var derivedTypeNames = new List<string>();

    foreach (var derivedType in derivedTypes) {
      var derivedTypeName = TypeNameUtilities.FullyQualified(derivedType);
      derivedTypeNames.Add(derivedTypeName);

      if (processedTypes.Contains(derivedTypeName)) {
        continue;
      }

      var derivedProperties = _extractPropertiesFromType(derivedType);
      var derivedClrTypeName = _getClrTypeName(derivedType);

      var derivedTypeInfo = new JsonMessageTypeInfo(
          FullyQualifiedName: derivedTypeName,
          ClrTypeName: derivedClrTypeName,
          SimpleName: TypeNameUtilities.SimpleName(derivedType),
          IsCommand: false,
          IsEvent: false,
          IsSerializable: false,
          IsComposite: false,
          Properties: derivedProperties,
          ConstructorArgumentCount: _constructorArgumentCount(derivedType, derivedProperties)
      );

      nestedTypes[derivedTypeName] = derivedTypeInfo;
      processedTypes.Add(derivedTypeName);
      typesToProcess.Enqueue(derivedTypeInfo);
    }

    if (derivedTypeNames.Count > 0 && !discoveredPolymorphicTypes.ContainsKey(typeNameToProcess)) {
      discoveredPolymorphicTypes[typeNameToProcess] = new PolymorphicTypeInfo(
          BaseTypeName: typeNameToProcess,
          BaseSimpleName: TypeNameUtilities.SimpleName(typeSymbol),
          DerivedTypes: [.. derivedTypeNames]
      );
    }
  }

  /// <summary>
  /// Discovers enum types used in message properties and nested type properties.
  /// Enums need JsonTypeInfo generated for AOT serialization to work properly.
  /// Recursively discovers enums in all types (messages + nested types).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithEnumProperty_DiscoversEnumAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_NestedTypeWithEnumProperty_DiscoversEnumAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_DeeplyNestedEnumProperty_DiscoversEnumAsync</tests>
  private static ImmutableArray<JsonEnumInfo> _discoverEnumTypes(
      ImmutableArray<JsonMessageTypeInfo> allTypes,
      Compilation compilation) {

    var discoveredEnums = new Dictionary<string, JsonEnumInfo>();

    // S3267: Loop has side effects (mutating discoveredEnums dictionary) — LINQ not appropriate
#pragma warning disable S3267
    foreach (var type in allTypes) {
      foreach (var property in type.Properties) {
        _tryDiscoverEnum(property.Type, compilation, discoveredEnums);
      }
    }

    // A dictionary's key and value are serialized through their own metadata too: an enumeration keying a dictionary
    // (a perspective document stores each key as its type writes it, #1911) needs a type info like any member's.
    foreach (var dictionary in _discoverDictionaryTypes(allTypes)) {
      _tryDiscoverEnum(dictionary.KeyTypeName, compilation, discoveredEnums);
      _tryDiscoverEnum(dictionary.ValueTypeName, compilation, discoveredEnums);
    }
#pragma warning restore S3267

    return [.. discoveredEnums.Values];
  }

  /// <summary>
  /// Inspects a single type and adds it to the enum dictionary if it is a user-defined enum type.
  /// Skips nullable wrappers, collections, primitives, framework types, and framework enums.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/DictionaryMemberDiscoveryTests.cs:AnEnumerationKeyingADictionary_HasItsOwnTypeInfoAsync</tests>
  private static void _tryDiscoverEnum(
      string typeName,
      Compilation compilation,
      Dictionary<string, JsonEnumInfo> discoveredEnums) {
    var propertyTypeName = typeName;

    // Strip nullable suffix if present
    if (propertyTypeName.EndsWith("?", StringComparison.Ordinal)) {
      propertyTypeName = propertyTypeName[..^1];
    }

    if (discoveredEnums.ContainsKey(propertyTypeName)) {
      return;
    }

    // Skip collection types, primitives, and framework enums
    if (_extractElementType(typeName) != null ||
        _isPrimitiveOrFrameworkType(propertyTypeName) ||
        _isFrameworkEnum(propertyTypeName)) {
      return;
    }

    var typeSymbol = _tryGetPublicTypeSymbol(propertyTypeName, compilation);
    if (typeSymbol is null || typeSymbol.TypeKind != TypeKind.Enum) {
      return;
    }

    discoveredEnums[propertyTypeName] = new JsonEnumInfo(
        FullyQualifiedName: propertyTypeName,
        SimpleName: TypeNameUtilities.SimpleName(typeSymbol)
    );
  }

  /// <summary>
  /// Checks if a type is a framework enum that System.Text.Json handles natively.
  /// </summary>
  private static bool _isFrameworkEnum(string fullyQualifiedTypeName) {
    var frameworkEnums = new[] {
      "global::System.DayOfWeek",
      "global::System.DateTimeKind",
      "global::System.StringComparison",
      "global::System.EnvironmentVariableTarget",
      "global::System.IO.FileMode",
      "global::System.IO.FileAccess",
      "global::System.IO.FileShare"
    };

    return frameworkEnums.Contains(fullyQualifiedTypeName);
  }

  /// <summary>
  /// Extracts the element type from a generic collection type.
  /// For example: "global::System.Collections.Generic.List&lt;global::MyApp.OrderLineItem&gt;" returns "global::MyApp.OrderLineItem"
  /// For Dictionary types, extracts the VALUE type (second type parameter).
  /// For example: "global::System.Collections.Generic.Dictionary&lt;string, global::MyApp.SeedSectionContext&gt;" returns "global::MyApp.SeedSectionContext"
  /// For nested collections (e.g., Dictionary&lt;string, List&lt;T&gt;&gt;), recursively extracts until reaching a non-collection type.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithDictionaryProperty_DiscoversValueTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithNestedDictionaryValue_DiscoversDeepTypesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithIDictionaryProperty_DiscoversValueTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_DictionaryWithNestedGenericValue_DiscoversInnerTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_NestedDictionaryValue_DiscoversDeepestTypeAsync</tests>
  private static string? _extractElementType(string fullyQualifiedTypeName) {
    var elementType = _extractElementTypeSingleLevel(fullyQualifiedTypeName);

    // If the extracted element type is itself a collection, recursively extract
    // This handles cases like Dictionary<string, List<T>> -> T
    // or Dictionary<string, Dictionary<int, T>> -> T
    while (elementType != null) {
      var nestedElementType = _extractElementTypeSingleLevel(elementType);
      if (nestedElementType == null) {
        // No more nesting, return the current element type
        break;
      }
      elementType = nestedElementType;
    }

    return elementType;
  }

  /// <summary>
  /// Extracts the element type from a generic collection type (single level, no recursion).
  /// For List/IEnumerable types, returns the type argument.
  /// For Dictionary types, returns the VALUE type (second type parameter).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_TripleNestedCollections_DiscoversDeepestTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_DictionaryWithArrayValue_DiscoversArrayElementTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_TripleNestedList_DiscoversDeepestTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_DictionaryWithIEnumerableValue_DiscoversElementTypeAsync</tests>
  private static string? _extractElementTypeSingleLevel(string fullyQualifiedTypeName) {
    // Strip nullable suffix for analysis (e.g., "T[]?" -> "T[]")
    var typeName = fullyQualifiedTypeName;
    if (typeName.EndsWith("?", StringComparison.Ordinal)) {
      typeName = typeName[..^1];
    }

    // Check for array types (T[]) - extract element type T
    if (typeName.EndsWith("[]", StringComparison.Ordinal)) {
      return typeName[..^2]; // Remove "[]" suffix to get element type
    }

    // Check for common generic collection types (single type parameter)
    var singleTypeParamCollections = new[] {
      "global::System.Collections.Generic.List<",
      "global::System.Collections.Generic.IList<",
      "global::System.Collections.Generic.IReadOnlyList<",
      "global::System.Collections.Generic.ICollection<",
      "global::System.Collections.Generic.IReadOnlyCollection<",
      "global::System.Collections.Generic.IEnumerable<",
      "global::System.Collections.Immutable.ImmutableList<"
    };

    var matchingPrefix = singleTypeParamCollections.FirstOrDefault(prefix =>
        typeName.StartsWith(prefix, StringComparison.Ordinal));

    if (matchingPrefix != null) {
      // Extract the type argument between < and >
      var startIndex = matchingPrefix.Length;
      var endIndex = typeName.LastIndexOf('>');
      if (endIndex > startIndex) {
        return typeName[startIndex..endIndex];
      }
    }

    // Check for dictionary types (extract VALUE type - second type parameter)
    var dictionaryTypes = new[] {
      "global::System.Collections.Generic.Dictionary<",
      "global::System.Collections.Generic.IDictionary<",
      "global::System.Collections.Generic.IReadOnlyDictionary<"
    };

    var matchingDictPrefix = dictionaryTypes.FirstOrDefault(prefix =>
        typeName.StartsWith(prefix, StringComparison.Ordinal));

    if (matchingDictPrefix != null) {
      // Extract the VALUE type (second type argument)
      // Format: Dictionary<TKey, TValue>
      var startIndex = matchingDictPrefix.Length;
      var endIndex = typeName.LastIndexOf('>');
      if (endIndex > startIndex) {
        var typeArgs = typeName[startIndex..endIndex];
        // Find the comma separating TKey and TValue (accounting for nested generics)
        var commaIndex = _findTopLevelComma(typeArgs);
        if (commaIndex > 0) {
          // Return TValue (everything after comma, trimmed)
          return typeArgs[(commaIndex + 1)..].Trim();
        }
      }
    }

    return null;
  }

  /// <summary>
  /// Finds the index of the first top-level comma in a type arguments string.
  /// This correctly handles nested generics like "string, Dictionary&lt;int, string&gt;".
  /// </summary>
  /// <param name="typeArgs">The type arguments string (e.g., "string, MyType" or "int, List&lt;string&gt;")</param>
  /// <returns>The index of the top-level comma, or -1 if not found</returns>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_DictionaryWithNonStringKey_DiscoversValueTypeOnlyAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_DictionaryWithNestedGenericValue_DiscoversInnerTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_NestedDictionaryValue_DiscoversDeepestTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_TripleNestedCollections_DiscoversDeepestTypeAsync</tests>
  private static int _findTopLevelComma(string typeArgs) {
    int depth = 0;
    // Single exit so the "no top-level comma" answer is the initial value rather than a separate
    // return statement that today's callers, which only ever pass a two-argument dictionary argument
    // list, never reach.
    int index = -1;
    for (int i = 0; i < typeArgs.Length && index < 0; i++) {
      char c = typeArgs[i];
      if (c == '<') {
        depth++;
      } else if (c == '>') {
        depth--;
      } else if (c == ',' && depth == 0) {
        index = i;
      }
    }
    return index;
  }

  /// <summary>
  /// Extracts type name from a direct (non-collection) property.
  /// Returns null if the type is a primitive, framework type, or collection.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithDirectPropertyNestedType_DiscoversNestedTypeAsync</tests>
  private static string? _extractDirectPropertyType(string fullyQualifiedTypeName) {
    // Strip nullable suffix if present
    var typeName = fullyQualifiedTypeName;
    if (typeName.EndsWith("?", StringComparison.Ordinal)) {
      typeName = typeName[..^1];
    }

    // Nothing to discover for: primitive and framework types; anything under System.*, which is
    // either handled natively by STJ or not worth discovering, collection types included (their
    // element type _extractElementType already pulled out); and array types, likewise. All answer
    // the same way, so they share one test instead of early returns.
    if (_isPrimitiveOrFrameworkType(typeName)
        || typeName.StartsWith(GLOBAL_SYSTEM_PREFIX, StringComparison.Ordinal)
        || typeName.EndsWith("[]", StringComparison.Ordinal)) {
      return null;
    }

    // Return the type name for non-primitive, non-collection types
    return typeName;
  }

  /// <summary>
  /// Checks if a type is a primitive or framework type that doesn't need custom JsonTypeInfo.
  /// </summary>
  private static bool _isPrimitiveOrFrameworkType(string fullyQualifiedTypeName) {
    var frameworkTypes = new[] {
      "global::System.String",
      "global::System.Int32",
      "global::System.Int64",
      "global::System.Decimal",
      "global::System.Double",
      "global::System.Single",
      "global::System.Boolean",
      "global::System.DateTime",
      "global::System.DateTimeOffset",
      "global::System.TimeSpan",
      "global::System.DateOnly",
      "global::System.TimeOnly",
      "global::System.Guid",
      "global::System.Byte",
      "global::System.SByte",
      "global::System.Int16",
      "global::System.UInt16",
      "global::System.UInt32",
      "global::System.UInt64",
      "global::System.Char"
    };

    return frameworkTypes.Contains(fullyQualifiedTypeName);
  }

  /// <summary>
  /// Normalizes C# keyword aliases to their fully qualified CLR type names.
  /// This ensures consistent naming for generated identifiers (e.g., CreateList_System_Int32__Nullable instead of CreateList_int__Nullable).
  /// Handles both nullable (int?) and non-nullable (int) forms.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithListOfNullableInt_GeneratesListFactoryAsync</tests>
  private static string _normalizeKeywordAliases(string typeName) {
    // Map of C# keyword aliases to their fully qualified CLR names
    var keywordToClrType = new Dictionary<string, string> {
      { "int", "global::System.Int32" },
      { "uint", "global::System.UInt32" },
      { "long", "global::System.Int64" },
      { "ulong", "global::System.UInt64" },
      { "short", "global::System.Int16" },
      { "ushort", "global::System.UInt16" },
      { "byte", "global::System.Byte" },
      { "sbyte", "global::System.SByte" },
      { "bool", "global::System.Boolean" },
      { "char", "global::System.Char" },
      { "float", "global::System.Single" },
      { "double", "global::System.Double" },
      { "decimal", "global::System.Decimal" },
      { "string", "global::System.String" },
      { "object", "global::System.Object" }
    };

    // Check for nullable suffix
    var isNullable = typeName.EndsWith("?", StringComparison.Ordinal);
    var baseTypeName = isNullable ? typeName[..^1] : typeName;

    // Try to normalize the base type
    if (keywordToClrType.TryGetValue(baseTypeName, out var clrTypeName)) {
      return isNullable ? clrTypeName + "?" : clrTypeName;
    }

    // Return as-is if not a keyword alias
    return typeName;
  }

  /// <summary>
  /// Discovers WhizbangId JSON converters by examining property types in messages.
  /// Infers converter names for types that look like ID types (e.g., ProductId -> ProductIdJsonConverter).
  /// Uses naming conventions since source generators run in parallel and generated types may not be visible.
  /// Returns info about converters that need to be registered in JsonSerializerOptions.
  /// </summary>
  private static ImmutableArray<WhizbangIdTypeInfo> _discoverWhizbangIdConverters(
      ImmutableArray<JsonMessageTypeInfo> allTypes) {

    var converters = allTypes
        .SelectMany(type => type.Properties)
        .Where(property => !_isPrimitiveOrFrameworkType(property.Type) && _extractElementType(property.Type) == null)
        .Select(property => {
          // Extract simple type name from fully qualified name
          // e.g., "global::ECommerce.Contracts.Commands.ProductId" -> "ProductId"
          var parts = property.Type.Replace(PLACEHOLDER_GLOBAL, "").Split('.');
          var typeName = parts[^1];
          return (property, parts, typeName);
        })
        .Where(x => x.typeName.EndsWith("Id", StringComparison.Ordinal))
        .Select(x => {
          // Infer converter name: {TypeName}JsonConverter
          var converterTypeName = $"{x.typeName}JsonConverter";

          // Infer converter namespace (same as the property type)
          var propertyTypeNamespace = string.Join(".", x.parts.Take(x.parts.Length - 1));
          var converterFullName = $"{propertyTypeNamespace}.{converterTypeName}";

          // Add the converter (optimistic registration - if it doesn't exist, compilation will fail with clear error)
          return new WhizbangIdTypeInfo(
              TypeName: converterTypeName,
              FullyQualifiedTypeName: converterFullName
          );
        })
        .GroupBy(c => c.TypeName)
        .Select(g => g.First())
        .ToImmutableArray();

    return converters;
  }

  /// <summary>
  /// Discovers array types (T[]) used in message properties.
  /// Returns info needed to generate explicit T[] JsonTypeInfo for AOT compatibility.
  /// Arrays are treated similarly to List&lt;T&gt; - when we discover a type, we support arrays of it.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithArrayProperty_DiscoversArrayTypeAsync</tests>
  private static ImmutableArray<ArrayTypeInfo> _discoverArrayTypes(ImmutableArray<JsonMessageTypeInfo> allTypes) {
    var arrayTypes = new Dictionary<string, ArrayTypeInfo>();

    // S3267: Multi-statement loop body — LINQ would reduce readability
#pragma warning disable S3267
    foreach (var type in allTypes) {
      foreach (var property in type.Properties) {
        var rawTypeName = property.Type;

        // Strip nullable suffix if present (T[]? becomes T[])
        if (rawTypeName.EndsWith("?", StringComparison.Ordinal)) {
          rawTypeName = rawTypeName[..^1];
        }

        // Check if it's an array type
        if (!rawTypeName.EndsWith("[]", StringComparison.Ordinal)) {
          continue;
        }

        // Extract element type (remove the [] suffix)
        var elementTypeName = rawTypeName[..^2];

        // Normalize C# keyword aliases (int, bool, decimal) to fully qualified names
        elementTypeName = _normalizeKeywordAliases(elementTypeName);

        // Create key: ElementType[]
        var arrayTypeName = $"{elementTypeName}[]";
        if (arrayTypes.ContainsKey(arrayTypeName)) {
          continue;
        }

        // Extract simple name from fully qualified element type
        var parts = elementTypeName.Split('.');
        var elementSimpleName = parts[^1].Replace(PLACEHOLDER_GLOBAL, "");

        arrayTypes[arrayTypeName] = new ArrayTypeInfo(
            ElementTypeName: elementTypeName,
            ElementSimpleName: elementSimpleName
        );
      }
    }
#pragma warning restore S3267

    return [.. arrayTypes.Values];
  }

  /// <summary>
  /// Discovers List&lt;T&gt; types used in message properties.
  /// Returns info needed to generate explicit List&lt;T&gt; JsonTypeInfo for AOT compatibility.
  /// </summary>
  private static ImmutableArray<ListTypeInfo> _discoverListTypes(ImmutableArray<JsonMessageTypeInfo> allTypes) {
    var listTypes = new Dictionary<string, ListTypeInfo>();

    foreach (var type in allTypes) {
      foreach (var property in type.Properties) {
        var rawElementTypeName = _extractElementType(property.Type);
        if (rawElementTypeName == null) {
          continue;
        }

        // Normalize C# keyword aliases (int, bool, decimal) to fully qualified names
        // This ensures consistent naming for generated identifiers (e.g., CreateList_System_Int32__Nullable)
        var elementTypeName = _normalizeKeywordAliases(rawElementTypeName);

        // Skip nested collection types (List<List<T>>, List<IEnumerable<T>>, etc.)
        // System.Text.Json handles nested collections natively - no custom factory needed
        // This also prevents invalid method names with <> characters
        // BUT: DO include nullable value types (Guid?, int?, DateTime?, etc.)
        if (_isNestedCollectionType(elementTypeName)) {
          continue;
        }

        // Create key: List<ElementType>
        var listTypeName = $"global::System.Collections.Generic.List<{elementTypeName}>";
        if (listTypes.ContainsKey(listTypeName)) {
          continue;
        }

        // Extract simple name from fully qualified element type
        var parts = elementTypeName.Split('.');
        var elementSimpleName = parts[^1].Replace(PLACEHOLDER_GLOBAL, "");

        listTypes[listTypeName] = new ListTypeInfo(
            ListTypeName: listTypeName,
            ElementTypeName: elementTypeName,
            ElementSimpleName: elementSimpleName
        );
      }
    }

    return [.. listTypes.Values];
  }

  /// <summary>
  /// Determines whether an element type is a nested collection type.
  /// Nested collections (List&lt;List&lt;T&gt;&gt;, List&lt;IEnumerable&lt;T&gt;&gt;, etc.) are handled natively by System.Text.Json.
  /// This returns false for value types like Guid?, int?, DateTime? which need explicit List&lt;T&gt; factories.
  /// </summary>
  private static bool _isNestedCollectionType(string elementTypeName) {
    // Only skip actual collection types, not value types like Guid?, int?, etc.
    // Collection types live under System.Collections.* or System.Linq.*
    return elementTypeName.StartsWith("global::System.Collections.", StringComparison.Ordinal) ||
           elementTypeName.StartsWith("global::System.Linq.", StringComparison.Ordinal);
  }

  /// <summary>
  /// Generates lazy fields for List&lt;T&gt; types.
  /// </summary>
  private static string _generateListLazyFields(Assembly assembly, ImmutableArray<ListTypeInfo> listTypes) {
    if (listTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();

    // Suppress CS0169 warning for unused fields (fields are reserved for future lazy initialization)
    sb.AppendLine(PRAGMA_DISABLE_CS0169);
    sb.AppendLine();

    var snippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "LAZY_FIELD_LIST");

    foreach (var listType in listTypes) {
      var field = snippet
          .Replace(PLACEHOLDER_ELEMENT_TYPE, listType.ElementTypeName)
          .Replace(PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER, listType.ElementUniqueIdentifier);
      sb.AppendLine(field);
    }

    // Restore CS0169 warning
    sb.AppendLine();
    sb.AppendLine(PRAGMA_RESTORE_CS0169);

    return sb.ToString();
  }


  /// <summary>
  /// Generates factory methods for List&lt;T&gt; types.
  /// </summary>
  private static string _generateListFactories(Assembly assembly, ImmutableArray<ListTypeInfo> listTypes) {
    if (listTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();
    var snippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "LIST_TYPE_FACTORY");

    foreach (var listType in listTypes) {
      var factory = snippet
          .Replace(PLACEHOLDER_ELEMENT_TYPE, listType.ElementTypeName)
          .Replace(PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER, listType.ElementUniqueIdentifier);
      sb.AppendLine(factory);
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// Discovers IReadOnlyList&lt;T&gt; types used in message properties.
  /// Returns info needed to generate explicit IReadOnlyList&lt;T&gt; JsonTypeInfo for AOT compatibility.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithIReadOnlyListProperty_GeneratesIReadOnlyListFactoryAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MultipleIReadOnlyListProperties_GeneratesAllFactoriesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_BugReport_IReadOnlyListCatalogItem_GeneratesFactoryAsync</tests>
  private static ImmutableArray<ReadOnlyListTypeInfo> _discoverIReadOnlyListTypes(ImmutableArray<JsonMessageTypeInfo> allTypes) {
    var iReadOnlyListTypes = new Dictionary<string, ReadOnlyListTypeInfo>();

    foreach (var type in allTypes) {
      foreach (var property in type.Properties) {
        _discoverIReadOnlyListType(property.Type, iReadOnlyListTypes);
      }
    }

    return [.. iReadOnlyListTypes.Values];
  }

  /// <summary>
  /// Extracts IReadOnlyList type info from a fully qualified type name if it's an IReadOnlyList type.
  /// </summary>
  private static void _discoverIReadOnlyListType(string fullyQualifiedTypeName, Dictionary<string, ReadOnlyListTypeInfo> iReadOnlyListTypes) {
    // Strip nullable suffix for analysis
    var typeName = fullyQualifiedTypeName;
    if (typeName.EndsWith("?", StringComparison.Ordinal)) {
      typeName = typeName[..^1];
    }

    var definition = _collectionDefinitionOf(typeName);
    if (definition is not null) {
      var startIndex = definition.Length + 1;
      var endIndex = typeName.LastIndexOf('>');
      if (endIndex > startIndex) {
        var rawElementTypeName = typeName[startIndex..endIndex];
        var elementTypeName = _normalizeKeywordAliases(rawElementTypeName);

        // Create key using the collection type
        var collectionTypeName = $"{definition}<{elementTypeName}>";
        if (iReadOnlyListTypes.ContainsKey(collectionTypeName)) {
          return;
        }

        // Extract simple name from element type
        var parts = elementTypeName.Split('.');
        var elementSimpleName = parts[^1].Replace(PLACEHOLDER_GLOBAL, "").TrimEnd('?');

        iReadOnlyListTypes[collectionTypeName] = new ReadOnlyListTypeInfo(
            IReadOnlyListTypeName: collectionTypeName,
            ElementTypeName: elementTypeName,
            ElementSimpleName: elementSimpleName,
            CollectionDefinition: definition
        );

        // Recursively discover collections in the element type
        _discoverIReadOnlyListType(elementTypeName, iReadOnlyListTypes);
      }
    }

    // Also check if this is a collection containing one (e.g., List<IReadOnlyList<T>>)
    var elementType = _extractElementTypeSingleLevel(typeName);
    if (elementType != null) {
      _discoverIReadOnlyListType(elementType, iReadOnlyListTypes);
    }
  }

  /// <summary>
  /// The collections that need metadata of their own: every collection interface a model or message can declare
  /// (the serializer cannot construct an interface, and the opaque path accepts each of them, #2114) and ImmutableList
  /// (which cannot be filled one element at a time). Each interface is read into a List, which implements all of them.
  /// </summary>
  private static readonly string[] _ownMetadataCollections = [
    ReadOnlyListTypeInfo.READ_ONLY_LIST,
    ReadOnlyListTypeInfo.LIST_INTERFACE,
    ReadOnlyListTypeInfo.COLLECTION_INTERFACE,
    ReadOnlyListTypeInfo.READ_ONLY_COLLECTION,
    ReadOnlyListTypeInfo.ENUMERABLE,
    ReadOnlyListTypeInfo.IMMUTABLE_LIST,
  ];

  /// <summary>The collection definition the type is constructed from, when it is one that needs its own metadata.</summary>
  private static string? _collectionDefinitionOf(string typeName) {
    foreach (var definition in _ownMetadataCollections) {
      if (typeName.StartsWith(definition + "<", StringComparison.Ordinal)) {
        return definition;
      }
    }
    return null;
  }

  /// <summary>
  /// Fills a collection snippet: the collection's definition and name first, since the name sits against the element
  /// identifier placeholder in the generated identifiers, then the element.
  /// </summary>
  private static string _fillCollectionSnippet(string snippet, ReadOnlyListTypeInfo collection) =>
    snippet
      .Replace(PLACEHOLDER_COLLECTION_DEFINITION, collection.CollectionDefinition)
      .Replace(PLACEHOLDER_COLLECTION_NAME, collection.CollectionName)
      .Replace(PLACEHOLDER_ELEMENT_TYPE, collection.ElementTypeName)
      .Replace(PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER, collection.ElementUniqueIdentifier);

  /// <summary>
  /// Generates lazy fields for IReadOnlyList&lt;T&gt; types.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithIReadOnlyListProperty_GeneratesIReadOnlyListFactoryAsync</tests>
  private static string _generateIReadOnlyListLazyFields(Assembly assembly, ImmutableArray<ReadOnlyListTypeInfo> iReadOnlyListTypes) {
    if (iReadOnlyListTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();

    // Suppress CS0169 warning for unused fields (fields are reserved for future lazy initialization)
    sb.AppendLine(PRAGMA_DISABLE_CS0169);
    sb.AppendLine();

    var snippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "LAZY_FIELD_IREADONLYLIST");

    foreach (var iReadOnlyListType in iReadOnlyListTypes) {
      var field = _fillCollectionSnippet(snippet, iReadOnlyListType);
      sb.AppendLine(field);
    }

    // Restore CS0169 warning
    sb.AppendLine();
    sb.AppendLine(PRAGMA_RESTORE_CS0169);

    return sb.ToString();
  }

  /// <summary>
  /// Generates factory methods for IReadOnlyList&lt;T&gt; types.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithIReadOnlyListProperty_GeneratesIReadOnlyListFactoryAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_IReadOnlyListWithNestedGenericElement_GeneratesFactoryAsync</tests>
  private static string _generateIReadOnlyListFactories(Assembly assembly, ImmutableArray<ReadOnlyListTypeInfo> iReadOnlyListTypes) {
    if (iReadOnlyListTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();
    var filled = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "IREADONLYLIST_TYPE_FACTORY");
    var immutable = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "IMMUTABLE_COLLECTION_TYPE_FACTORY");

    foreach (var iReadOnlyListType in iReadOnlyListTypes) {
      var factory = _fillCollectionSnippet(iReadOnlyListType.IsImmutable ? immutable : filled, iReadOnlyListType);
      sb.AppendLine(factory);
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// Generates lazy fields for array types (T[]).
  /// </summary>
  private static string _generateArrayLazyFields(Assembly assembly, ImmutableArray<ArrayTypeInfo> arrayTypes) {
    if (arrayTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();

    // Suppress CS0169 warning for unused fields (fields are reserved for future lazy initialization)
    sb.AppendLine(PRAGMA_DISABLE_CS0169);
    sb.AppendLine();

    var snippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "LAZY_FIELD_ARRAY");

    foreach (var arrayType in arrayTypes) {
      var field = snippet
          .Replace(PLACEHOLDER_ELEMENT_TYPE, arrayType.ElementTypeName)
          .Replace(PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER, arrayType.ElementUniqueIdentifier);
      sb.AppendLine(field);
    }

    // Restore CS0169 warning
    sb.AppendLine();
    sb.AppendLine(PRAGMA_RESTORE_CS0169);

    return sb.ToString();
  }

  /// <summary>
  /// Generates factory methods for array types (T[]).
  /// </summary>
  private static string _generateArrayFactories(Assembly assembly, ImmutableArray<ArrayTypeInfo> arrayTypes) {
    if (arrayTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();
    var snippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "ARRAY_TYPE_FACTORY");

    foreach (var arrayType in arrayTypes) {
      var factory = snippet
          .Replace(PLACEHOLDER_ELEMENT_TYPE, arrayType.ElementTypeName)
          .Replace(PLACEHOLDER_ELEMENT_UNIQUE_IDENTIFIER, arrayType.ElementUniqueIdentifier);
      sb.AppendLine(factory);
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// Discovers Dictionary&lt;TKey, TValue&gt; types used in message properties.
  /// Returns info needed to generate explicit Dictionary JsonTypeInfo for AOT compatibility.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithDictionaryProperty_GeneratesDictionaryFactoryAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MultipleDictionaryProperties_GeneratesAllFactoriesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MultipleDictionaryProperties_DiscoversAllValueTypesAsync</tests>
  private static ImmutableArray<DictionaryTypeInfo> _discoverDictionaryTypes(ImmutableArray<JsonMessageTypeInfo> allTypes) {
    var dictionaryTypes = new Dictionary<string, DictionaryTypeInfo>();

    foreach (var type in allTypes) {
      foreach (var property in type.Properties) {
        _discoverDictionaryType(property.Type, dictionaryTypes);
      }
    }

    return [.. dictionaryTypes.Values];
  }

  /// <summary>
  /// Extracts Dictionary type info from a fully qualified type name if it's a Dictionary type.
  /// </summary>
  private static void _discoverDictionaryType(string fullyQualifiedTypeName, Dictionary<string, DictionaryTypeInfo> dictionaryTypes) {
    // Strip nullable suffix for analysis
    var typeName = fullyQualifiedTypeName;
    if (typeName.EndsWith("?", StringComparison.Ordinal)) {
      typeName = typeName[..^1];
    }

    // Check for dictionary types
    var dictionaryPrefixes = new[] {
      "global::System.Collections.Generic.Dictionary<",
      "global::System.Collections.Generic.IDictionary<",
      "global::System.Collections.Generic.IReadOnlyDictionary<"
    };

    var matchingPrefix = dictionaryPrefixes.FirstOrDefault(prefix =>
        typeName.StartsWith(prefix, StringComparison.Ordinal));

    if (matchingPrefix != null) {
      var startIndex = matchingPrefix.Length;
      var endIndex = typeName.LastIndexOf('>');
      if (endIndex > startIndex) {
        var typeArgs = typeName[startIndex..endIndex];
        var commaIndex = _findTopLevelComma(typeArgs);
        if (commaIndex > 0) {
          var keyType = _normalizeKeywordAliases(typeArgs[..commaIndex].Trim());
          var valueType = _normalizeKeywordAliases(typeArgs[(commaIndex + 1)..].Trim());

          // Create key using the concrete Dictionary type (not interface)
          var dictionaryTypeName = $"global::System.Collections.Generic.Dictionary<{keyType}, {valueType}>";
          if (dictionaryTypes.ContainsKey(dictionaryTypeName)) {
            return;
          }

          // Extract simple name from value type
          var parts = valueType.Split('.');
          var valueSimpleName = parts[^1].Replace(PLACEHOLDER_GLOBAL, "").TrimEnd('?');

          dictionaryTypes[dictionaryTypeName] = new DictionaryTypeInfo(
              DictionaryTypeName: dictionaryTypeName,
              KeyTypeName: keyType,
              ValueTypeName: valueType,
              ValueSimpleName: valueSimpleName
          );

          // Recursively discover dictionaries in the value type
          _discoverDictionaryType(valueType, dictionaryTypes);
        }
      }
    }

    // Also check if this is a collection containing dictionaries (e.g., List<Dictionary<K,V>>)
    var elementType = _extractElementTypeSingleLevel(typeName);
    if (elementType != null) {
      _discoverDictionaryType(elementType, dictionaryTypes);
    }
  }

  /// <summary>
  /// Generates lazy fields for Dictionary&lt;TKey, TValue&gt; types.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithDictionaryProperty_GeneratesDictionaryFactoryAsync</tests>
  private static string _generateDictionaryLazyFields(Assembly assembly, ImmutableArray<DictionaryTypeInfo> dictionaryTypes) {
    if (dictionaryTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();

    // Suppress CS0169 warning for unused fields (fields are reserved for future lazy initialization)
    sb.AppendLine(PRAGMA_DISABLE_CS0169);
    sb.AppendLine();

    var snippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "LAZY_FIELD_DICTIONARY");

    foreach (var dictType in dictionaryTypes) {
      var field = snippet
          .Replace("__KEY_TYPE__", dictType.KeyTypeName)
          .Replace("__VALUE_TYPE__", dictType.ValueTypeName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, dictType.UniqueIdentifier);
      sb.AppendLine(field);
    }

    // Restore CS0169 warning
    sb.AppendLine();
    sb.AppendLine(PRAGMA_RESTORE_CS0169);

    return sb.ToString();
  }

  /// <summary>
  /// Generates factory methods for Dictionary&lt;TKey, TValue&gt; types.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithDictionaryProperty_GeneratesDictionaryFactoryAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_DictionaryWithNestedGenericValue_GeneratesFactoryAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MultipleDictionaryProperties_GeneratesAllFactoriesAsync</tests>
  private static string _generateDictionaryFactories(Assembly assembly, ImmutableArray<DictionaryTypeInfo> dictionaryTypes) {
    if (dictionaryTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();
    var snippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "DICTIONARY_TYPE_FACTORY");

    foreach (var dictType in dictionaryTypes) {
      var factory = snippet
          .Replace("__KEY_TYPE__", dictType.KeyTypeName)
          .Replace("__VALUE_TYPE__", dictType.ValueTypeName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, dictType.UniqueIdentifier);
      sb.AppendLine(factory);
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// Generates lazy fields for enum types (both non-nullable and nullable versions).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithEnumProperty_DiscoversEnumAsync</tests>
  private static string _generateEnumLazyFields(Assembly assembly, ImmutableArray<JsonEnumInfo> enumTypes) {
    if (enumTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();

    // Suppress CS0169 warning for unused fields (fields are reserved for future lazy initialization)
    sb.AppendLine(PRAGMA_DISABLE_CS0169);
    sb.AppendLine();

    var enumSnippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "LAZY_FIELD_ENUM");
    var nullableEnumSnippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "LAZY_FIELD_NULLABLE_ENUM");

    foreach (var enumType in enumTypes) {
      // Non-nullable enum
      var field = enumSnippet
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, enumType.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, enumType.UniqueIdentifier);
      sb.AppendLine(field);

      // Nullable enum (always generate both - no need to discover which are used as nullable)
      var nullableField = nullableEnumSnippet
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, enumType.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, enumType.UniqueIdentifier);
      sb.AppendLine(nullableField);
    }

    // Restore CS0169 warning
    sb.AppendLine();
    sb.AppendLine(PRAGMA_RESTORE_CS0169);

    return sb.ToString();
  }

  /// <summary>
  /// Generates factory methods for enum types (both non-nullable and nullable versions).
  /// Uses JsonMetadataServices.GetEnumConverter for non-nullable and GetNullableConverter for nullable.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_MessageWithEnumProperty_DiscoversEnumAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_NestedTypeWithEnumProperty_DiscoversEnumAsync</tests>
  private static string _generateEnumFactories(Assembly assembly, ImmutableArray<JsonEnumInfo> enumTypes) {
    if (enumTypes.IsEmpty) {
      return string.Empty;
    }

    var sb = new System.Text.StringBuilder();
    var enumSnippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "ENUM_TYPE_FACTORY");
    var nullableEnumSnippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "NULLABLE_ENUM_TYPE_FACTORY");

    foreach (var enumType in enumTypes) {
      // Non-nullable enum factory
      var factory = enumSnippet
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, enumType.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, enumType.UniqueIdentifier);
      sb.AppendLine(factory);
      sb.AppendLine();

      // Nullable enum factory (always generate both - no need to discover which are used as nullable)
      var nullableFactory = nullableEnumSnippet
          .Replace(PLACEHOLDER_FULLY_QUALIFIED_NAME, enumType.FullyQualifiedName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, enumType.UniqueIdentifier);
      sb.AppendLine(nullableFactory);
      sb.AppendLine();
    }

    return sb.ToString();
  }

  // ========================================
  // Helper Methods for _discoverNestedTypes Complexity Reduction
  // ========================================

  /// <summary>
  /// Checks if a type has the [WhizbangId] attribute.
  /// Types with [WhizbangId] have their own JSON converters generated by WhizbangIdGenerator
  /// and should NOT have JsonTypeInfo generated by MessageJsonContextGenerator.
  /// We check for the attribute (not IWhizbangId interface) because generators run in parallel -
  /// MessageJsonContextGenerator may not see the interface that WhizbangIdGenerator adds.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithWhizbangIdProperty_SkipsConverterGenerationAsync</tests>
  private static bool _hasWhizbangIdAttribute(INamedTypeSymbol typeSymbol) {
    return typeSymbol.GetAttributes().Any(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, $"global::{WHIZBANG_ID_ATTRIBUTE}"));
  }

  /// <summary>
  /// Checks if a type is used as a perspective model (TModel in IPerspectiveFor&lt;TModel, ...&gt;).
  /// Perspective models are stored as JSONB in the database and need JSON serialization.
  /// Looks for containing type, sibling types, or nested types that implement IPerspectiveFor with this type as TModel.
  /// </summary>
  private static bool _isPerspectiveModelType(INamedTypeSymbol typeSymbol) {
    // Get the containing type (for nested types) or containing namespace members
    var containingType = typeSymbol.ContainingType;

    // Build list of types to check for IPerspectiveFor<ThisType, ...> implementations
    var typesToCheck = new List<INamedTypeSymbol>();

    if (containingType != null) {
      // For nested types:
      // 1. Check the containing type itself (e.g., ChatSession implements IPerspectiveFor<ChatSessionModel>)
      typesToCheck.Add(containingType);
      // 2. Check all sibling types nested in the same container
      typesToCheck.AddRange(containingType.GetTypeMembers());
    } else {
      // For top-level types, check other types in the same namespace.
      // This is more expensive but handles the common case of projection classes. A type with no
      // containing namespace contributes no candidates, so it reaches the Any() below over an empty
      // list, which is the same false a separate guard returned.
      var containingNamespace = TypeNameUtilities.NamespaceOf(typeSymbol);
      if (containingNamespace != null) {
        typesToCheck.AddRange(containingNamespace.GetTypeMembers());
      }
    }

    return typesToCheck.Any(candidateType => _implementsPerspectiveForModel(candidateType, typeSymbol));
  }

  /// <summary>
  /// Checks if a candidate type implements IPerspectiveFor/IPerspectiveBase/IPerspectiveWithActionsFor
  /// with the given type as TModel (first type argument).
  /// </summary>
  private static bool _implementsPerspectiveForModel(
      INamedTypeSymbol candidateType,
      INamedTypeSymbol modelTypeSymbol) {
    foreach (var iface in candidateType.AllInterfaces) {
      // Check if it's a perspective interface -- use default format to match shared helper
      var originalDef = TypeNameUtilities.Display(iface.OriginalDefinition);
      if (!_isPerspectiveInterfaceDefinition(originalDef)) {
        continue;
      }

      // Check if the first type argument is our type
      if (iface.TypeArguments.Length > 0) {
        var modelType = iface.TypeArguments[0];
        if (SymbolEqualityComparer.Default.Equals(modelType, modelTypeSymbol)) {
          return true;
        }
      }
    }

    return false;
  }

  /// <summary>
  /// Checks if an interface original definition string matches a perspective interface pattern.
  /// </summary>
  private static bool _isPerspectiveInterfaceDefinition(string originalDef) {
    return originalDef.StartsWith("Whizbang.Core.Perspectives.IPerspectiveBase<TModel, TEvent", System.StringComparison.Ordinal) ||
           originalDef.StartsWith("Whizbang.Core.Perspectives.IPerspectiveFor<TModel, TEvent", System.StringComparison.Ordinal) ||
           originalDef.StartsWith("Whizbang.Core.Perspectives.IPerspectiveWithActionsFor<TModel, TEvent", System.StringComparison.Ordinal);
  }

  /// <summary>
  /// The message types a class in this assembly consumes: the event types (TEvent1, TEvent2, ...) of
  /// its perspective interfaces, and the message types of its receptor interfaces that are declared in
  /// a referenced assembly. Returns a <see cref="JsonMessageTypeInfo"/> for each so the source-generated
  /// JSON context can (de)serialize them — drain mode's DeserializeStreamEvents needs the perspective
  /// events, and a composite's polymorphic inner list needs every inner event this assembly handles.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextReferencedCompositeTests.cs:Generator_ReceptorForReferencedEvent_RegistersInnerEventAsMessageAsync</tests>
  private static ImmutableArray<JsonMessageTypeInfo> _extractConsumedMessageTypes(
      GeneratorSyntaxContext context,
      CancellationToken ct) {
    var results = ImmutableArray.CreateBuilder<JsonMessageTypeInfo>();
    // The predicate admits only class declarations, and Roslyn declares a named type for every one of
    // them, even one written where no type may appear (inside a method body, an enum, an attribute
    // list). The guard stays for any other node, which would yield nothing; it wraps the work rather
    // than returning early so the empty answer below is the one both cases give.
    if (context.SemanticModel.GetDeclaredSymbol(context.Node, ct) is INamedTypeSymbol typeSymbol) {
      if (typeSymbol.DeclaredAccessibility == Accessibility.Public) {
        _addPerspectiveEventTypes(typeSymbol, results);
      }
      // A receptor may be internal; the message type it names is what must be reachable.
      _addReferencedReceptorMessageTypes(typeSymbol, results);
    }

    return results.Count > 0 ? results.ToImmutable() : [];
  }

  /// <summary>Adds the event types (index 1 onward) of every perspective interface the type implements.</summary>
  private static void _addPerspectiveEventTypes(
      INamedTypeSymbol typeSymbol, ImmutableArray<JsonMessageTypeInfo>.Builder results) {
    foreach (var iface in typeSymbol.AllInterfaces) {
      var originalDef = TypeNameUtilities.Display(iface.OriginalDefinition);
      if (!_isPerspectiveInterfaceDefinition(originalDef)) {
        continue;
      }

      // Event types start at index 1 (index 0 is TModel)
      for (int i = 1; i < iface.TypeArguments.Length; i++) {
        if (iface.TypeArguments[i] is not INamedTypeSymbol eventType) {
          continue;
        }

        if (eventType.DeclaredAccessibility != Accessibility.Public) {
          continue;
        }

        results.Add(_buildMessageTypeInfo(eventType, isCommand: false, isEvent: true, isSerializable: false, isComposite: false));
      }
    }
  }

  /// <summary>
  /// Adds the message type of every receptor interface the type implements when that message type is
  /// declared in a referenced assembly other than the framework's own. Types declared in this assembly
  /// are already discovered from their own declarations, and the framework's types are registered by the
  /// framework's context. Only concrete, publicly reachable commands and events qualify.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextReferencedCompositeTests.cs:Generator_ReceptorForReferencedCommandWithResponse_RegistersCommandAsync</tests>
  private static void _addReferencedReceptorMessageTypes(
      INamedTypeSymbol typeSymbol, ImmutableArray<JsonMessageTypeInfo>.Builder results) {
    foreach (var iface in typeSymbol.AllInterfaces) {
      if (!_isReceptorInterfaceDefinition(TypeNameUtilities.Display(iface.OriginalDefinition))
          || iface.TypeArguments[0] is not INamedTypeSymbol messageType
          || !_isReferencedConsumerType(messageType, TypeNameUtilities.AssemblyOf(typeSymbol))) {
        continue;
      }

      var isCommand = _implements(messageType, $"global::{I_COMMAND}");
      var isEvent = _implements(messageType, $"global::{I_EVENT}");
      if (isCommand || isEvent) {
        results.Add(_buildMessageTypeInfo(messageType, isCommand, isEvent, isSerializable: false, isComposite: false));
      }
    }
  }

  /// <summary>The four receptor interface definitions whose first type argument is the consumed message.</summary>
  private static bool _isReceptorInterfaceDefinition(string originalDef) =>
      originalDef is "Whizbang.Core.IReceptor<TMessage>"
          or "Whizbang.Core.IReceptor<TMessage, TResponse>"
          or "Whizbang.Core.ISyncReceptor<TMessage>"
          or "Whizbang.Core.ISyncReceptor<TMessage, TResponse>";

  /// <summary>
  /// True for a concrete, non-generic, publicly reachable type declared in a referenced assembly that
  /// is neither <paramref name="self"/> nor the framework (whose own context registers its types).
  /// </summary>
  private static bool _isReferencedConsumerType(INamedTypeSymbol type, IAssemblySymbol self) =>
      !type.IsAbstract
      && !type.IsGenericType
      && _isPubliclyReachable(type)
      && !SymbolEqualityComparer.Default.Equals(TypeNameUtilities.AssemblyOf(type), self)
      && TypeNameUtilities.SimpleName(TypeNameUtilities.AssemblyOf(type)) != WHIZBANG_CORE_ASSEMBLY;

  /// <summary>True when the type implements the interface with the given fully qualified name.</summary>
  private static bool _implements(INamedTypeSymbol type, string fullyQualifiedInterfaceName) =>
      type.AllInterfaces.Any(i => TypeNameUtilities.FullyQualified(i) == fullyQualifiedInterfaceName);

  /// <summary>
  /// Every concrete, non-generic, publicly reachable <c>ICompositeEvent</c> declared in a referenced
  /// assembly that builds on Whizbang (references Whizbang.Core), excluding Whizbang.Core itself, whose
  /// own context registers the framework's composites (#915).
  /// </summary>
  /// <remarks>
  /// Runs off the compilation, so it re-runs when the compilation changes; the walk is confined to the
  /// referenced assemblies that reference the framework — a service's contract assemblies — and reads
  /// only type declarations, never members, until a composite is found.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextReferencedCompositeTests.cs:Generator_ConsumerHandlesOnlyInnerEvent_EmitsMetadataForReferencedCompositeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextReferencedCompositeTests.cs:Generator_ReferencedComposites_OnlyConcretePublicNonGenericOnesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextReferencedCompositeTests.cs:Generator_FrameworkComposites_NotDuplicatedIntoConsumerAsync</tests>
  private static ImmutableArray<JsonMessageTypeInfo> _discoverReferencedComposites(
      Compilation compilation, CancellationToken ct) {
    var compositeInterface = compilation.GetTypeByMetadataName(I_COMPOSITE_EVENT);
    if (compositeInterface is null) {
      return [];
    }

    var framework = TypeNameUtilities.AssemblyOf(compositeInterface);
    var results = ImmutableArray.CreateBuilder<JsonMessageTypeInfo>();
    foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols) {
      if (!SymbolEqualityComparer.Default.Equals(assembly, framework) && _referencesAssembly(assembly, framework)) {
        _collectComposites(assembly.GlobalNamespace, compositeInterface, results, ct);
      }
    }
    return results.ToImmutable();
  }

  /// <summary>True when any module of <paramref name="assembly"/> references <paramref name="target"/>.</summary>
  private static bool _referencesAssembly(IAssemblySymbol assembly, IAssemblySymbol target) =>
      assembly.Modules.Any(m => m.ReferencedAssemblySymbols.Any(r => SymbolEqualityComparer.Default.Equals(r, target)));

  private static void _collectComposites(
      INamespaceSymbol ns, INamedTypeSymbol compositeInterface,
      ImmutableArray<JsonMessageTypeInfo>.Builder results, CancellationToken ct) {
    ct.ThrowIfCancellationRequested();
    foreach (var type in ns.GetTypeMembers()) {
      _collectCompositeTypes(type, compositeInterface, results);
    }
    foreach (var child in ns.GetNamespaceMembers()) {
      _collectComposites(child, compositeInterface, results, ct);
    }
  }

  /// <summary>
  /// Adds the type when it is a concrete, non-generic composite, then recurses into its nested types.
  /// A non-public type stops the walk: nothing nested in it can be named from generated code.
  /// </summary>
  private static void _collectCompositeTypes(
      INamedTypeSymbol type, INamedTypeSymbol compositeInterface, ImmutableArray<JsonMessageTypeInfo>.Builder results) {
    if (type.DeclaredAccessibility != Accessibility.Public) {
      return;
    }

    if (!type.IsAbstract && !type.IsGenericType
        && type.AllInterfaces.Contains(compositeInterface, SymbolEqualityComparer.Default)) {
      results.Add(_buildMessageTypeInfo(
          type,
          isCommand: _implements(type, $"global::{I_COMMAND}"),
          isEvent: _implements(type, $"global::{I_EVENT}"),
          isSerializable: false,
          isComposite: true));
    }

    foreach (var nested in type.GetTypeMembers()) {
      _collectCompositeTypes(nested, compositeInterface, results);
    }
  }

  /// <summary>
  /// Builds the serialization description of a type from its symbol: names, every property including
  /// inherited ones (with nullability), and whether a public constructor takes exactly the writable
  /// properties. The one place the several discovery paths describe a type, so they cannot drift.
  /// </summary>
  private static JsonMessageTypeInfo _buildMessageTypeInfo(
      INamedTypeSymbol type, bool isCommand, bool isEvent, bool isSerializable, bool isComposite, bool isPerspectiveModel = false) {
    // Use custom format that includes nullability annotations to avoid CS8619/CS8603 warnings
    var properties = _getAllPropertiesIncludingInherited(type)
        .Select(static p => _toPropertyInfo(p))
        .ToArray();

    return new JsonMessageTypeInfo(
        FullyQualifiedName: TypeNameUtilities.FullyQualified(type),
        ClrTypeName: _getClrTypeName(type),
        SimpleName: TypeNameUtilities.SimpleName(type),
        IsCommand: isCommand,
        IsEvent: isEvent,
        IsSerializable: isSerializable,
        IsComposite: isComposite,
        Properties: properties,
        ConstructorArgumentCount: _constructorArgumentCount(type, properties)
    ) {
      IsPerspectiveModel = isPerspectiveModel,
      // #2850: a command's or event's protected members get the converter that seals them under their subject's key;
      // #2918: a perspective model's get the document converter, which stores each in its projection storage.
      Protection = isCommand || isEvent || isPerspectiveModel
        ? ProtectedDataResolver.Resolve(type, isDocument: !isCommand && !isEvent)
        : null,
    };
  }

  /// <summary>
  /// When a type implements IPerspectiveBase&lt;TModel, TEvent&gt; (or IPerspectiveFor/IPerspectiveWithActionsFor),
  /// extracts TModel and returns its JsonMessageTypeInfo for JSON context inclusion.
  /// This handles the case where TModel is a plain record/class with no base types or attributes,
  /// which would otherwise be filtered out by the syntactic predicate.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_IPerspectiveWithActionsFor_ModelIncludedInJsonContextAsync</tests>
  private static JsonMessageTypeInfo? _extractPerspectiveModelFromPerspectiveClass(INamedTypeSymbol typeSymbol) {
    foreach (var iface in typeSymbol.AllInterfaces) {
      var originalDef = TypeNameUtilities.Display(iface.OriginalDefinition);
      if (!_isPerspectiveInterfaceDefinition(originalDef)) {
        continue;
      }

      if (iface.TypeArguments.Length < 1) {
        continue;
      }

      // Extract TModel (first type argument)
      if (iface.TypeArguments[0] is not INamedTypeSymbol modelType) {
        continue;
      }

      // Skip non-public models - generated code can't access them
      if (modelType.DeclaredAccessibility != Accessibility.Public) {
        continue;
      }

      return _buildMessageTypeInfo(modelType, isCommand: false, isEvent: false, isSerializable: true, isComposite: false,
        isPerspectiveModel: true);
    }

    return null;
  }

  /// <summary>
  /// Checks if a type has the [JsonPolymorphic] attribute.
  /// Types with this attribute indicate they have derived types that should be discovered.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonPolymorphicAbstractType_DiscoversDerivedTypesAsync</tests>
  private static bool _hasJsonPolymorphicAttribute(INamedTypeSymbol typeSymbol) {
    return typeSymbol.GetAttributes().Any(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, "global::System.Text.Json.Serialization.JsonPolymorphicAttribute"));
  }

  /// <summary>
  /// Discovers derived types from [JsonDerivedType] attributes on a polymorphic base type.
  /// Returns public, non-abstract derived types that can be instantiated.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonDerivedTypeAttributes_DiscoversDerivedTypesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonDerivedTypeInDifferentNamespace_DiscoversAsync</tests>
  private static List<INamedTypeSymbol> _discoverDerivedTypesFromAttributes(
      INamedTypeSymbol polymorphicBaseType) {

    var discoveredTypes = new List<INamedTypeSymbol>();

    foreach (var attr in polymorphicBaseType.GetAttributes()) {
      // Check for [JsonDerivedType(typeof(DerivedType), ...)]
      if (attr.AttributeClass is not { } attributeClass || TypeNameUtilities.FullyQualified(attributeClass) !=
          "global::System.Text.Json.Serialization.JsonDerivedTypeAttribute") {
        continue;
      }

      // First constructor argument is the derived type
      if (attr.ConstructorArguments.Length == 0) {
        continue;
      }

      var typeArg = attr.ConstructorArguments[0];
      if (typeArg.Value is not INamedTypeSymbol derivedType) {
        continue;
      }

      // Skip abstract types (they need their own discovery)
      if (derivedType.IsAbstract) {
        continue;
      }

      // Skip non-public types
      if (derivedType.DeclaredAccessibility != Accessibility.Public) {
        continue;
      }

      discoveredTypes.Add(derivedType);
    }

    return discoveredTypes;
  }

  /// <summary>
  /// Attempts to get a public type symbol from the compilation.
  /// Returns null if type doesn't exist or isn't public.
  /// Handles nested types by trying progressively converting '.' to '+' from right to left.
  /// </summary>
  /// <remarks>
  /// <para>GetTypeByMetadataName expects metadata format with '+' for nested types:
  /// - Top-level: "Namespace.ClassName"
  /// - Nested: "Namespace.ContainerClass+NestedClass"</para>
  ///
  /// <para>But property types come from ToDisplayString which uses '.' for nested types:
  /// - "global::Namespace.ContainerClass.NestedClass"</para>
  ///
  /// <para>This method tries both formats to handle nested types correctly.</para>
  /// </remarks>
  private static INamedTypeSymbol? _tryGetPublicTypeSymbol(string elementTypeName, Compilation compilation) {
    var typeName = elementTypeName.Replace(PLACEHOLDER_GLOBAL, "");

    // First try direct lookup (works for non-nested types)
    var typeSymbol = compilation.GetTypeByMetadataName(typeName);
    if (typeSymbol != null && typeSymbol.DeclaredAccessibility == Accessibility.Public) {
      return typeSymbol;
    }

    // If not found, try converting '.' to '+' for potential nested types
    // Start from the rightmost '.' and work left (handles deeper nesting levels)
    // Example: "Namespace.Container.Nested" -> try "Namespace.Container+Nested"
    // Example: "Ns.A.B.C" for nested B.C -> try "Ns.A+B.C", then "Ns.A+B+C"
    var chars = typeName.ToCharArray();
    for (int i = chars.Length - 1; i >= 0; i--) {
      if (chars[i] == '.') {
        chars[i] = '+';
        var candidate = new string(chars);
        typeSymbol = compilation.GetTypeByMetadataName(candidate);
        if (typeSymbol != null && typeSymbol.DeclaredAccessibility == Accessibility.Public) {
          return typeSymbol;
        }
      }
    }

    return null;
  }

  /// <summary>
  /// Extracts property information from a type symbol, including inherited properties.
  /// </summary>
  private static PropertyInfo[] _extractPropertiesFromType(INamedTypeSymbol typeSymbol) {
    return [.. _getAllPropertiesIncludingInherited(typeSymbol).Select(static p => _toPropertyInfo(p))];
  }

  /// <summary>
  /// Gets all public instance properties from a type, including inherited properties.
  /// For types with parameterized constructors (records), properties are ordered to match
  /// the constructor parameter order for correct JSON deserialization.
  /// For other types, properties are returned in base→derived order.
  /// Uses property name to dedupe (derived class property overrides base class property).
  /// </summary>
  private static List<IPropertySymbol> _getAllPropertiesIncludingInherited(INamedTypeSymbol typeSymbol) {
    // GetAllProperties returns derived→base order; reverse to get base→derived order.
    // Honor [JsonIgnore] — STJ excludes such properties, and the generated JsonTypeInfo must match
    // (e.g. CompositeEventBase.InnerEvents is a [JsonIgnore] computed view over Inner; serializing it
    // would both duplicate data and create an IEnumerable<IMessage> polymorphism cycle).
    var allProperties = typeSymbol.GetAllProperties().Reverse()
        .Where(static p => _jsonIgnoreCondition(p) != IGNORE_ALWAYS)
        .ToList();

    // For types with a primary constructor, order properties to match constructor parameters
    // This is critical for JSON deserialization which passes args[i] positionally
    var primaryCtor = typeSymbol.Constructors
        .FirstOrDefault(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length > 0);

    if (primaryCtor is not null) {
      // Build a lookup of property name -> property
      var propertyLookup = allProperties.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

      // Order properties by constructor parameter order, then any remaining properties (in base→derived order)
      var ordered = new List<IPropertySymbol>();
      // S3267: Loop has side effects (removing from propertyLookup dictionary) — LINQ not appropriate
#pragma warning disable S3267
      foreach (var param in primaryCtor.Parameters) {
        if (propertyLookup.TryGetValue(param.Name, out var prop)) {
          ordered.Add(prop);
          propertyLookup.Remove(param.Name);
        }
      }
#pragma warning restore S3267

      // Add any remaining properties (computed properties, inherited properties not in ctor)
      // Keep them in base→derived order
      ordered.AddRange(allProperties.Where(prop => propertyLookup.ContainsKey(prop.Name)));
      return ordered;
    }

    return allProperties;
  }

  /// <summary>
  /// How many of the type's writable properties, from the first, a public constructor takes in that order: all of
  /// them for a positional record, only the positional ones for a positional record whose base record contributes
  /// members of its own (#2016), and none when the only fitting constructor is the parameterless one. The properties
  /// are already ordered with the constructor's parameters first (<see cref="_getAllPropertiesIncludingInherited"/>);
  /// computed properties (CanWrite = false) are not counted. Names match case-insensitively, as a class's camelCase
  /// parameters bind to its PascalCase properties.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextPositionalRecordTests.cs</tests>
  private static int _constructorArgumentCount(INamedTypeSymbol typeSymbol, PropertyInfo[] properties) {
    var writable = properties.Where(static p => p.CanWrite).Select(static p => p.Name).ToArray();
    return typeSymbol.Constructors
        .Where(c => c.DeclaredAccessibility == Accessibility.Public
            && c.Parameters.Length <= writable.Length
            && c.Parameters.Select(static (p, i) => (p.Name, i))
                .All(parameter => writable[parameter.i].Equals(parameter.Name, StringComparison.OrdinalIgnoreCase)))
        .Select(static c => c.Parameters.Length)
        .DefaultIfEmpty(0)
        .Max();
  }

  // ========================================
  // Helper Methods for _generateAssemblyAwareHelper Complexity Reduction
  // ========================================

  /// <summary>
  /// Generates converter registration code for ModuleInitializer.
  /// </summary>
  private static void _generateConverterRegistrations(
      System.Text.StringBuilder sb,
      ImmutableArray<WhizbangIdTypeInfo> converters) {

    if (converters.IsEmpty) {
      return;
    }

    foreach (var converter in converters) {
      sb.AppendLine($"  global::Whizbang.Core.Serialization.JsonContextRegistry.RegisterConverter(new global::{converter.FullyQualifiedTypeName}());");
    }
  }

  /// <summary>
  /// Generates message type registration code for cross-assembly resolution.
  /// </summary>
  private static void _generateMessageTypeRegistrations(
      System.Text.StringBuilder sb,
      List<JsonMessageTypeInfo> messageTypes,
      string actualAssemblyName) {

    if (messageTypes.Count == 0) {
      return;
    }

    sb.AppendLine();
    sb.AppendLine("  // Register type name mappings for cross-assembly resolution");

    var typeRegistrations = messageTypes.Select(message => {
      // Use CLR type name format (uses + for nested types) for runtime type resolution
      var assemblyQualifiedName = $"{message.ClrTypeName}, {actualAssemblyName}";

      return REGISTER_TYPE_NAME_OPEN +
             $"    \"{assemblyQualifiedName}\",\n" +
             $"    typeof({message.FullyQualifiedName}),\n" +
             REGISTER_TYPE_NAME_CLOSE;
    });
    sb.AppendLine(string.Join("\n", typeRegistrations));
  }

  /// <summary>
  /// Generates MessageEnvelope wrapper type registrations for transport deserialization.
  /// </summary>
  private static void _generateEnvelopeTypeRegistrations(
      System.Text.StringBuilder sb,
      List<JsonMessageTypeInfo> messageTypes,
      string actualAssemblyName) {

    if (messageTypes.Count == 0) {
      return;
    }

    sb.AppendLine();
    sb.AppendLine("  // Register MessageEnvelope<T> wrapper types for transport deserialization");

    var envelopeRegistrations = messageTypes.Select(message => {
      // Use CLR type name format (uses + for nested types) for runtime type resolution
      var envelopeTypeName = $"Whizbang.Core.Observability.MessageEnvelope`1[[{message.ClrTypeName}, {actualAssemblyName}]], Whizbang.Core";

      return REGISTER_TYPE_NAME_OPEN +
             $"    \"{envelopeTypeName}\",\n" +
             $"    typeof(global::Whizbang.Core.Observability.MessageEnvelope<{message.FullyQualifiedName}>),\n" +
             REGISTER_TYPE_NAME_CLOSE;
    });
    sb.AppendLine(string.Join("\n", envelopeRegistrations));
  }

  /// <summary>
  /// Generates FORMER type-name alias registrations (rename platform, P1). For each former name a pinned type
  /// has had — sourced from <c>.whizbang/pinned-type-ledger.json</c> — emits a
  /// <c>RegisterTypeName(formerName, typeof(currentType), …)</c> (bare + MessageEnvelope&lt;T&gt; forms) so events
  /// written into the append-only log under a prior CLR name still deserialize to the current type.
  /// </summary>
  /// <remarks>
  /// Correlates the ledger's <c>currentClrTypeName</c> to a message in THIS assembly by CLR name (the P0 analyzer
  /// guarantees they agree). Skips a former name that collides with a living type's own CLR name (name reuse) so
  /// the alias never shadows a live registration, and de-dupes repeated former names.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextRenameAliasTests.cs</tests>
  /// <docs>fundamentals/identity/pinned-type-ledger</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextRenameAliasTests.cs:Generator_LedgerRecordsFormerName_EmitsAliasRegistrationAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextRenameAliasTests.cs:Generator_NoLedger_EmitsNoAliasAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextRenameAliasTests.cs:Generator_LedgerFormerName_GeneratedAliasCompilesAsync</tests>
  private static void _generateRenameAliasRegistrations(
      System.Text.StringBuilder sb,
      List<JsonMessageTypeInfo> messageTypes,
      string actualAssemblyName,
      ImmutableArray<RenameAlias> renameAliases) {

    if (renameAliases.IsDefaultOrEmpty || messageTypes.Count == 0) {
      return;
    }

    var fqnByClrName = new Dictionary<string, string>(StringComparer.Ordinal);
    var livingQualifiedNames = new HashSet<string>(StringComparer.Ordinal);
    foreach (var message in messageTypes) {
      fqnByClrName[message.ClrTypeName] = message.FullyQualifiedName;
      livingQualifiedNames.Add($"{message.ClrTypeName}, {actualAssemblyName}");
    }

    var emitted = new List<string>();
    var seenFormerNames = new HashSet<string>(StringComparer.Ordinal);
    foreach (var alias in renameAliases) {
      // Only alias former names whose CURRENT type lives in this assembly (another assembly aliases its own).
      if (!fqnByClrName.TryGetValue(alias.CurrentClrTypeName, out var fullyQualifiedName)) {
        continue;
      }
      // A bare former name lived in this assembly; one the ledger records with an assembly (the type moved from another
      // assembly, #2264) is the name its old events carry, as recorded.
      var formerQualified = PinnedTypeLedger.AssemblyOf(alias.FormerClrTypeName) is null
        ? $"{alias.FormerClrTypeName}, {actualAssemblyName}"
        : alias.FormerClrTypeName;
      // Never shadow a live type that reuses the former name, and de-dupe.
      if (livingQualifiedNames.Contains(formerQualified) || !seenFormerNames.Add(formerQualified)) {
        continue;
      }

      emitted.Add(
        REGISTER_TYPE_NAME_OPEN +
        $"    \"{formerQualified}\",\n" +
        $"    typeof({fullyQualifiedName}),\n" +
        REGISTER_TYPE_NAME_CLOSE);

      var formerEnvelope = $"Whizbang.Core.Observability.MessageEnvelope`1[[{formerQualified}]], Whizbang.Core";
      emitted.Add(
        REGISTER_TYPE_NAME_OPEN +
        $"    \"{formerEnvelope}\",\n" +
        $"    typeof(global::Whizbang.Core.Observability.MessageEnvelope<{fullyQualifiedName}>),\n" +
        REGISTER_TYPE_NAME_CLOSE);
    }

    if (emitted.Count == 0) {
      return;
    }

    sb.AppendLine();
    sb.AppendLine("  // Register FORMER type-name aliases (rename platform) so events written under a prior CLR");
    sb.AppendLine("  // name still resolve to the current type. Sourced from .whizbang/pinned-type-ledger.json.");
    sb.AppendLine(string.Join("\n", emitted));
  }

  // ========================================
  // Polymorphic Type Discovery and Generation
  // ========================================

  /// <summary>
  /// Extracts inheritance relationships from a type symbol.
  /// Records each derived-to-base relationship for polymorphic serialization support.
  /// Skips System.* and Whizbang.Core.I* interfaces (ICommand, IEvent, IMessage).
  /// </summary>
  /// <param name="typeSymbol">The type symbol to extract inheritance from</param>
  /// <returns>Array of InheritanceInfo records for each base class and interface</returns>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithUserBaseClass_AutoDiscoversPolymorphicTypesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithDeepInheritance_DiscoversAllLevelsAsync</tests>
  /// <docs>extending/source-generators/polymorphic-serialization</docs>
  private static InheritanceInfo[] _extractInheritanceInfo(INamedTypeSymbol typeSymbol) {
    var inheritanceList = new List<InheritanceInfo>();
    var derivedTypeName = TypeNameUtilities.FullyQualified(typeSymbol);

    // Walk up base type chain (classes only)
    var currentBase = typeSymbol.BaseType;
    while (currentBase != null) {
      var baseTypeName = TypeNameUtilities.FullyQualified(currentBase);

      // Skip System.* types (object, ValueType, etc.)
      // Also skip C# keyword aliases like "object", "string" which FullyQualifiedFormat may return
      if (_isInheritanceChainTerminator(baseTypeName)) {
        break; // Stop walking up the chain once we hit System types
      }

      // Record the relationship for both abstract and non-abstract base classes
      // so derived types are discovered for polymorphic serialization. A constructed generic base
      // ("BaseCommand<OrderId>") has no metadata name, so the by-name check that leaves abstract bases
      // out cannot see it; an abstract one is left out here, where its symbol is at hand (#2072).
      if (!(currentBase.IsGenericType && currentBase.IsAbstract)) {
        inheritanceList.Add(new InheritanceInfo(
            DerivedTypeName: derivedTypeName,
            BaseTypeName: baseTypeName,
            IsInterface: false
        ));
      }

      currentBase = currentBase.BaseType;
    }

    // Process interfaces (excluding core Whizbang interfaces and System interfaces)
    foreach (var iface in typeSymbol.AllInterfaces) {
      var interfaceName = TypeNameUtilities.FullyQualified(iface);

      if (!_isPolymorphicBaseInterface(interfaceName)) {
        continue;
      }

      inheritanceList.Add(new InheritanceInfo(
          DerivedTypeName: derivedTypeName,
          BaseTypeName: interfaceName,
          IsInterface: true
      ));
    }

    return [.. inheritanceList];
  }

  /// <summary>
  /// True once the base-type walk reaches a type that is not a user polymorphic base — System.*
  /// (object, ValueType, …) or a C# keyword alias FullyQualifiedFormat may return.
  /// </summary>
  private static bool _isInheritanceChainTerminator(string baseTypeName) =>
      baseTypeName.StartsWith(GLOBAL_SYSTEM_PREFIX, StringComparison.Ordinal) ||
      baseTypeName == "object" ||
      baseTypeName == "string";

  /// <summary>
  /// True if an implemented interface should become a polymorphic base. System.* interfaces never
  /// are; among Whizbang.Core's, only ICommand and IEvent qualify (IMessage, IHasId, … are plumbing).
  /// Consumer and satellite-package interfaces — including the saga contract interfaces — do.
  /// </summary>
  private static bool _isPolymorphicBaseInterface(string interfaceName) {
    if (interfaceName.StartsWith(GLOBAL_SYSTEM_PREFIX, StringComparison.Ordinal)) {
      return false;
    }

    return !interfaceName.StartsWith("global::Whizbang.Core.", StringComparison.Ordinal) ||
           interfaceName == $"global::{I_COMMAND}" ||
           interfaceName == $"global::{I_EVENT}";
  }

  /// <summary>
  /// Builds a polymorphic registry by grouping inheritance info by base type.
  /// Excludes base types that already have explicit [JsonPolymorphic] attribute.
  /// </summary>
  /// <param name="allInheritanceInfo">All inheritance relationships discovered from message types</param>
  /// <param name="compilation">The compilation for type lookup</param>
  /// <returns>Array of PolymorphicTypeInfo records for each polymorphic base type</returns>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithExplicitJsonPolymorphic_UsesUserAttributesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithAbstractDerivedType_ExcludesItAsync</tests>
  /// <docs>extending/source-generators/polymorphic-serialization</docs>
  private static ImmutableArray<PolymorphicTypeInfo> _buildPolymorphicRegistry(
      ImmutableArray<InheritanceInfo> allInheritanceInfo,
      Compilation compilation,
      ISet<string> synthesizedDerivedTypes) {

    // Group inheritance info by base type
    var grouped = allInheritanceInfo
        .GroupBy(i => i.BaseTypeName)
        .Where(g => g.Any()); // At least one derived type

    var registry = new List<PolymorphicTypeInfo>();

    foreach (var group in grouped) {
      var baseTypeName = group.Key;
      var isInterface = group.First().IsInterface;

      // Skip base types that are ineligible for polymorphic generation
      if (_shouldSkipBaseType(baseTypeName, isInterface, compilation)) {
        continue;
      }

      var simpleName = _extractSimpleName(baseTypeName);

      // Get all derived type names, excluding abstract and non-public types
      var derivedTypes = _getConcretePublicDerivedTypes(group, compilation, synthesizedDerivedTypes);
      if (derivedTypes.Length == 0) {
        continue;
      }

      registry.Add(new PolymorphicTypeInfo(
          BaseTypeName: baseTypeName,
          BaseSimpleName: simpleName,
          DerivedTypes: [.. derivedTypes]
      ));
    }

    return [.. registry];
  }

  /// <summary>
  /// Determines whether a base type should be skipped for polymorphic registry generation.
  /// Skips types with explicit [JsonPolymorphic], non-public types, and abstract non-interface types.
  /// </summary>
  private static bool _shouldSkipBaseType(string baseTypeName, bool isInterface, Compilation compilation) {
    var baseSymbol = _tryGetTypeSymbolByName(baseTypeName, compilation);
    if (baseSymbol == null) {
      return false;
    }

    if (_hasJsonPolymorphicAttribute(baseSymbol)) {
      return true;
    }

    if (baseSymbol.DeclaredAccessibility != Accessibility.Public) {
      return true;
    }

    // Abstract classes can't be instantiated; interfaces are allowed
    if (!isInterface && baseSymbol.IsAbstract) {
      return true;
    }

    return false;
  }

  /// <summary>
  /// Filters derived types to only include concrete, public types that can be instantiated.
  /// </summary>
  private static ImmutableArray<string> _getConcretePublicDerivedTypes(
      IGrouping<string, InheritanceInfo> group,
      Compilation compilation,
      ISet<string> synthesizedDerivedTypes) {
    return [.. group
        .Select(i => i.DerivedTypeName)
        .Distinct()
        .Where(derivedName =>
            // Synthesized saga events have no symbol to inspect — they do not exist in this
            // compilation. They are concrete and public by construction: the saga generator emits
            // every event as `public sealed partial class`, and synthesis already refused any saga
            // whose containment chain is not public.
            synthesizedDerivedTypes.Contains(derivedName) ||
            _isConcretePublicType(derivedName, compilation))];
  }

  /// <summary>
  /// Checks whether a type is concrete (non-abstract) and public.
  /// </summary>
  private static bool _isConcretePublicType(string typeName, Compilation compilation) {
    // A derived name that is not synthesized came from a message whose symbol this same lookup
    // resolved when the inheritance was collected, so it resolves here too.
    var symbol = _tryGetTypeSymbolByName(typeName, compilation)!;
    return !symbol.IsAbstract && symbol.DeclaredAccessibility == Accessibility.Public;
  }

  /// <summary>
  /// Extracts simple type name from fully qualified name.
  /// E.g., "global::MyApp.Events.BaseEvent" → "BaseEvent"
  /// </summary>
  private static string _extractSimpleName(string fullyQualifiedName) {
    var name = fullyQualifiedName.Replace(PLACEHOLDER_GLOBAL, "");
    var lastDot = name.LastIndexOf('.');
    return lastDot >= 0 ? name[(lastDot + 1)..] : name;
  }

  /// <summary>
  /// Tries to get a type symbol by its fully qualified name.
  /// Returns null if the type cannot be found.
  /// </summary>
  private static INamedTypeSymbol? _tryGetTypeSymbolByName(string fullyQualifiedName, Compilation compilation) {
    // Remove global:: prefix for GetTypeByMetadataName
    var metadataName = fullyQualifiedName.Replace(PLACEHOLDER_GLOBAL, "");
    var symbol = compilation.GetTypeByMetadataName(metadataName);
    // A nested type's metadata name joins it to its container with '+' where the display name has '.' (#1176): try
    // each dot from the right as a nesting boundary until the type resolves.
    for (var dot = metadataName.LastIndexOf('.'); symbol is null && dot > 0; dot = metadataName.LastIndexOf('.', dot - 1)) {
      metadataName = metadataName.Remove(dot, 1).Insert(dot, "+");
      symbol = compilation.GetTypeByMetadataName(metadataName);
    }
    return symbol;
  }

  /// <summary>
  /// Generates lazy fields for polymorphic base types.
  /// </summary>
  private static string _generatePolymorphicLazyFields(Assembly assembly, ImmutableArray<PolymorphicTypeInfo> polymorphicTypes) {
    if (polymorphicTypes.IsEmpty) {
      return "";
    }

    var sb = new System.Text.StringBuilder();

    // Suppress CS0169 warning for unused fields (fields are reserved for future lazy initialization)
    sb.AppendLine(PRAGMA_DISABLE_CS0169);
    sb.AppendLine();

    var lazyFieldSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "LAZY_FIELD_POLYMORPHIC");

    sb.AppendLine("  // Polymorphic base types for automatic JSON serialization");
    foreach (var polyType in polymorphicTypes) {
      var field = lazyFieldSnippet
          .Replace("__BASE_TYPE__", polyType.BaseTypeName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, polyType.GetUniqueIdentifier());
      sb.AppendLine(field);
    }

    // Restore CS0169 warning
    sb.AppendLine();
    sb.AppendLine(PRAGMA_RESTORE_CS0169);

    return sb.ToString();
  }

  /// <summary>
  /// Generates factory methods for polymorphic base types.
  /// </summary>
  private static string _generatePolymorphicFactories(Assembly assembly, ImmutableArray<PolymorphicTypeInfo> polymorphicTypes) {
    if (polymorphicTypes.IsEmpty) {
      return "";
    }

    var sb = new System.Text.StringBuilder();
    var factorySnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "POLYMORPHIC_TYPE_FACTORY");
    var derivedRegistrationSnippet = TemplateUtilities.ExtractSnippet(
        assembly,
        TEMPLATE_SNIPPET_FILE,
        "POLYMORPHIC_DERIVED_REGISTRATION");

    foreach (var polyType in polymorphicTypes) {
      // Build derived type registrations
      var discriminators = _assignPolymorphicDiscriminators(polyType.DerivedTypes);
      var registrations = new System.Text.StringBuilder();
      foreach (var derivedType in polyType.DerivedTypes) {
        var registration = derivedRegistrationSnippet
            .Replace("__DERIVED_TYPE__", derivedType)
            .Replace("__DERIVED_TYPE_DISCRIMINATOR__", discriminators[derivedType]);
        registrations.AppendLine(registration);
      }

      // Generate factory method
      var factory = factorySnippet
          .Replace("__BASE_TYPE__", polyType.BaseTypeName)
          .Replace(PLACEHOLDER_UNIQUE_IDENTIFIER, polyType.GetUniqueIdentifier())
          .Replace("__DERIVED_TYPE_REGISTRATIONS__", registrations.ToString());
      sb.AppendLine(factory);
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// Assigns each derived type its <c>$type</c> discriminator for one polymorphic base.
  ///
  /// <para>The simple name is the discriminator — it is the wire format already in stored payloads,
  /// so it must not change for a base whose derived types have distinct simple names. But simple
  /// names are NOT unique in general: two types with the same name in different namespaces (or two
  /// sagas, whose generated event classes are named identically by construction) collide, and STJ
  /// rejects a duplicate discriminator by throwing when it configures the base — taking down the
  /// whole base typeinfo, not just the colliding pair. Where that happens, the colliding types
  /// (and only those) fall back to their fully qualified name, which is unique by definition.</para>
  ///
  /// <para>This changes no discriminator that works today: a base whose simple names are already
  /// distinct emits byte-identical output, and a base with a collision could not be configured at
  /// all, so it had no working wire format to preserve.</para>
  /// </summary>
  /// <returns>Map of fully qualified derived type name to the discriminator to emit.</returns>
  /// <docs>extending/source-generators/polymorphic-serialization</docs>
  private static Dictionary<string, string> _assignPolymorphicDiscriminators(EquatableArray<string> derivedTypes) {
    var collidingSimpleNames = derivedTypes
        .GroupBy(_extractSimpleName, StringComparer.Ordinal)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToImmutableHashSet(StringComparer.Ordinal);

    var assigned = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var derivedType in derivedTypes) {
      var simpleName = _extractSimpleName(derivedType);
      assigned[derivedType] = collidingSimpleNames.Contains(simpleName)
          ? derivedType.Replace(PLACEHOLDER_GLOBAL, "")
          : simpleName;
    }

    return assigned;
  }

  /// <summary>
  /// Collects inheritance information from all message types for polymorphic serialization.
  /// </summary>
  /// <param name="messages">All discovered message types (commands, events, serializable types)</param>
  /// <param name="compilation">The compilation for type symbol lookup</param>
  /// <returns>Flat array of all inheritance relationships</returns>
  /// <docs>extending/source-generators/polymorphic-serialization</docs>
  private static ImmutableArray<InheritanceInfo> _collectAllInheritanceInfo(
      ImmutableArray<JsonMessageTypeInfo> messages,
      Compilation compilation) {

    var allInheritance = new List<InheritanceInfo>();

    foreach (var message in messages) {
      // Get the type symbol for this message
      var typeSymbol = _tryGetTypeSymbolByName(message.FullyQualifiedName, compilation);
      if (typeSymbol == null) {
        continue;
      }

      // Extract inheritance info for this type
      var inheritanceInfo = _extractInheritanceInfo(typeSymbol);
      allInheritance.AddRange(inheritanceInfo);
    }

    return [.. allInheritance];
  }
}
