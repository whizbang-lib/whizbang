// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Source generator that creates zero-reflection stream key extractors.
/// Replaces runtime reflection in StreamIdResolver with compile-time code generation.
/// </summary>
[Generator]
public class StreamIdGenerator : IIncrementalGenerator {
  private const string PLACEHOLDER_GLOBAL = "global::";
  private const string SNIPPET_FILE = "StreamIdSnippets.cs";
  private const string PLACEHOLDER_EVENT_TYPE = "__EVENT_TYPE__";
  private const string PLACEHOLDER_INDEX = "__INDEX__";
  private const string STREAM_ID_LOCAL = "streamId";
  private const string PLACEHOLDER_PROPERTY_NAME = "__PROPERTY_NAME__";
  private const string PLACEHOLDER_COMMAND_TYPE = "__COMMAND_TYPE__";
  private const string TYPE_STRING = "string";
  private const string PLACEHOLDER_MESSAGE_TYPE = "__MESSAGE_TYPE__";
  private const string PLACEHOLDER_STRONG_ID_TYPE = "__STRONG_ID_TYPE__";

  /// <summary>
  /// Syntax predicate: admits a class or record with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassOrRecordWithBaseListCandidate(SyntaxNode node) =>
      node is RecordDeclarationSyntax { BaseList.Types.Count: > 0 } || node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Discover IEvent types with [StreamId] attribute
    var eventsWithStreamId = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassOrRecordWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractStreamIdInfo(ctx, ct)
    ).Where(static info => info is not null);

    // Discover IEvent types WITHOUT [StreamId] for diagnostics
    var eventsWithoutStreamId = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassOrRecordWithBaseListCandidate(node),
        transform: static (ctx, ct) => _findEventWithoutStreamId(ctx, ct)
    ).Where(static info => info is not null);

    // Discover ICommand types with [StreamId] attribute
    var commandsWithStreamId = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassOrRecordWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractCommandStreamIdInfo(ctx, ct)
    ).Where(static info => info is not null);

    // Discover ICompositeEvent types with [StreamId]. A composite is IMessage-not-IEvent, but carries
    // [StreamId] (via CompositeEventBase) — the stream its fanned-out inner events inherit. The extractor
    // must resolve it via the object-typed resolver so producer-side fan-out routes children correctly.
    var compositesWithStreamId = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassOrRecordWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractCompositeStreamIdInfo(ctx, ct)
    ).Where(static info => info is not null);

    // Generate extractor methods from collected events, commands, and composites
    // Combine compilation with discovered types to get assembly name for namespace
    var compilationAndData = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName)
        .Combine(eventsWithStreamId.Collect())
        .Combine(eventsWithoutStreamId.Collect())
        .Combine(commandsWithStreamId.Collect())
        .Combine(compositesWithStreamId.Collect());

    context.RegisterSourceOutput(
        compilationAndData,
        static (ctx, data) => {
          var compilationAssemblyName = data.Left.Left.Left.Left;
          var withStreamId = data.Left.Left.Left.Right;
          var withoutStreamId = data.Left.Left.Right;
          var commandsWithId = data.Left.Right;
          var compositesWithId = data.Right;
          _generateStreamIdExtractors(ctx, compilationAssemblyName, withStreamId!, withoutStreamId!, commandsWithId!, compositesWithId!);
        }
    );
  }

  // S3776: Complexity from sequential validation checks with early returns — already well-structured
#pragma warning disable S3776
  private static StreamIdInfo? _extractStreamIdInfo(
      GeneratorSyntaxContext context,
      CancellationToken ct) {
#pragma warning restore S3776

    // Predicate guarantees node is RecordDeclarationSyntax or ClassDeclarationSyntax (both inherit from TypeDeclarationSyntax)
    // Defensive guard: throws if Roslyn returns null (indicates compiler bug)
    // See RoslynGuards.cs for rationale - no branch created, eliminates coverage gap
    var typeSymbol = RoslynGuards.GetTypeSymbolFromNode(context.Node, context.SemanticModel, ct);

    // Skip non-public types (can't access from generated code)
    if (typeSymbol.DeclaredAccessibility != Accessibility.Public) {
      return null;
    }

    // Check if implements IEvent
    if (!TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_EVENT)) {
      return null;
    }

    // The [StreamId] the analyzer agrees on: an override, then the nearest property, then a constructor parameter
    return _selectStreamId(typeSymbol, context.SemanticModel.Compilation);
  }

  /// <summary>
  /// Discovers a concrete <c>ICompositeEvent</c> with a [StreamId] property. A composite is
  /// IMessage-not-IEvent (so never event-stored), but carries [StreamId] (via CompositeEventBase) — the
  /// stream its fanned-out inner events inherit. We register an extractor on the object-typed resolver so
  /// producer-side fan-out routes children to the composite's declared stream, not its MessageId.
  /// Abstract types (e.g. CompositeEventBase itself) are skipped — only concrete composites are registered.
  /// </summary>
  // S3776: Sequential validation checks with early returns — mirrors _extractStreamIdInfo's structure.
#pragma warning disable S3776
  private static StreamIdInfo? _extractCompositeStreamIdInfo(
      GeneratorSyntaxContext context,
      CancellationToken ct) {
#pragma warning restore S3776

    var typeSymbol = RoslynGuards.GetTypeSymbolFromNode(context.Node, context.SemanticModel, ct);

    // Skip non-public types (can't access from generated code)
    if (typeSymbol.DeclaredAccessibility != Accessibility.Public) {
      return null;
    }

    // Skip abstract types — CompositeEventBase carries the [StreamId] but is never instantiated; only
    // concrete composites are dispatched and fanned out.
    if (typeSymbol.IsAbstract) {
      return null;
    }

    // Must be an ICompositeEvent (IMessage-not-IEvent). IEvent/ICommand composites would already be
    // handled by their own discovery paths, so exclude those to avoid duplicate extractor overloads.
    if (!TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_COMPOSITE_EVENT)) {
      return null;
    }
    if (TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_EVENT)
        || TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_COMMAND)) {
      return null;
    }

    // The inherited CompositeEventBase.StreamId, unless the composite overrides it or declares a nearer one.
    return _selectStreamId(typeSymbol, context.SemanticModel.Compilation);
  }

  /// <summary>
  /// The [StreamId] a message type's extractor reads, chosen by <see cref="StreamIdSelection"/> so the generator and the
  /// WHIZ006 analyzer agree (#1512, #1833). [GenerateStreamId] is read from the parameter when the stream id came from
  /// one, else from the property, and from the class in either case.
  /// </summary>
  private static (StreamIdSelection.Choice Choice, bool HasGenerate, bool OnlyIfEmpty)? _resolveStreamId(INamedTypeSymbol typeSymbol) {
    var choice = StreamIdSelection.Select(typeSymbol);
    if (choice is null) {
      return null;
    }
    var (hasGenerate, onlyIfEmpty) = choice.Parameter is null
        ? _extractGenerateStreamIdInfo(choice.Property, typeSymbol)
        : _resolveGenerateStreamIdForParameter(choice.Parameter, typeSymbol);
    return (choice, hasGenerate, onlyIfEmpty);
  }

  /// <summary>
  /// The strong-id facts of a chosen stream id (#2072): its type, whether the setter can build it, and the accept
  /// clauses for the source types its <c>InheritFrom</c> lists. All empty for a stream id that is not a strong id.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StrongIdStreamInheritanceGeneratorTests.cs</tests>
  private static (string? Type, bool Settable, string Clauses) _strongIdFacts(StreamIdSelection.Choice choice, Compilation compilation) =>
    StrongIdStreamIds.Resolve(choice.Property, choice.Parameter) is { } id
      ? (id.TypeName, id.HasGuidFactory, StrongIdStreamIds.AcceptClauses(choice.Attribute, id.TypeName, compilation))
      : (null, false, "");

  /// <summary>
  /// Builds the extractor info for an event or composite from its chosen [StreamId].
  /// </summary>
  private static StreamIdInfo? _selectStreamId(INamedTypeSymbol typeSymbol, Compilation compilation) {
    if (_isOpenGeneric(typeSymbol) || _resolveStreamId(typeSymbol) is not { } resolved) {
      return null;
    }
    var (choice, hasGenerate, onlyIfEmpty) = resolved;
    var property = choice.Property;
    var (strongIdType, strongIdSettable, inheritFromClauses) = _strongIdFacts(choice, compilation);
    return new StreamIdInfo(
        EventType: TypeNameHelper.GetFullyQualifiedName(typeSymbol),
        PropertyName: property.Name,
        PropertyType: TypeNameHelper.GetFullyQualifiedName(property.Type),
        IsPropertyValueType: property.Type.IsValueType || strongIdType is not null,
        HasGenerate: hasGenerate,
        OnlyIfEmpty: onlyIfEmpty,
        IsPropertyInitOnly: _isInitOnlyOrReadOnly(property),
        PropertyLocation: LocationUtilities.FirstOrNone(property),
        InheritanceDepth: _inheritanceDepth(typeSymbol),
        DeclinesInheritedGenerate: _declinesInheritedGenerate(typeSymbol, property, hasGenerate)
    ) {
      StrongIdType = strongIdType,
      StrongIdSettable = strongIdSettable,
      InheritFromClauses = inheritFromClauses,
      EffectivePolicy = _effectivePolicy(typeSymbol),
    };
  }

  /// <summary>
  /// Resolves [GenerateStreamId] for a constructor parameter, checking both the parameter and class.
  /// </summary>
  private static (bool HasGenerate, bool OnlyIfEmpty) _resolveGenerateStreamIdForParameter(
      IParameterSymbol parameter,
      INamedTypeSymbol typeSymbol) {
    // The attribute found here is the one OnlyIfEmpty is read from, so it is kept rather than looked
    // up a second time by a helper that would then have to allow for not finding it.
    var generateOnParam = parameter.GetAttributes().FirstOrDefault(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.GENERATE_STREAM_ID_ATTRIBUTE));

    var (hasGenerateOnClass, classOnlyIfEmpty) = _extractGenerateStreamIdFromClass(typeSymbol);
    var hasGenerate = generateOnParam is not null || hasGenerateOnClass;

    var onlyIfEmpty = false;
    if (generateOnParam is not null) {
      onlyIfEmpty = _extractOnlyIfEmptyFromAttribute(generateOnParam);
    } else if (hasGenerateOnClass) {
      onlyIfEmpty = classOnlyIfEmpty;
    }

    return (hasGenerate, onlyIfEmpty);
  }

  private static EventWithoutStreamIdInfo? _findEventWithoutStreamId(
      GeneratorSyntaxContext context,
      CancellationToken ct) {

    // Predicate guarantees node is RecordDeclarationSyntax or ClassDeclarationSyntax (both inherit from TypeDeclarationSyntax)
    // Defensive guard: throws if Roslyn returns null (indicates compiler bug)
    // See RoslynGuards.cs for rationale - no branch created, eliminates coverage gap
    var typeSymbol = RoslynGuards.GetTypeSymbolFromNode(context.Node, context.SemanticModel, ct);

    // Skip non-public types (can't access from generated code)
    if (typeSymbol.DeclaredAccessibility != Accessibility.Public) {
      return null;
    }

    // Check if implements IEvent
    if (!TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_EVENT)) {
      return null;
    }

    // Has a stream id the extractor can read (an override anywhere in the chain, an inherited property, or a record parameter)
    if (StreamIdSelection.Select(typeSymbol) is not null) {
      return null;
    }

    var hasStreamIdOnParameter = typeSymbol.Constructors.Any(ctor =>
        ctor.Parameters.Any(param =>
            param.GetAttributes().Any(a =>
                TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.STREAM_ID_ATTRIBUTE))));

    if (hasStreamIdOnParameter) {
      return null;
    }

    // IEvent without [StreamId] - return type name and location
    return new EventWithoutStreamIdInfo(
        EventType: TypeNameHelper.GetFullyQualifiedName(typeSymbol),
        Location: context.Node.GetLocation()
    );
  }

  private static CommandStreamIdInfo? _extractCommandStreamIdInfo(
      GeneratorSyntaxContext context,
      CancellationToken ct) {

    // Predicate guarantees node is RecordDeclarationSyntax or ClassDeclarationSyntax
    var typeSymbol = RoslynGuards.GetTypeSymbolFromNode(context.Node, context.SemanticModel, ct);

    // Skip non-public types (can't access from generated code)
    if (typeSymbol.DeclaredAccessibility != Accessibility.Public) {
      return null;
    }

    // Check if implements ICommand
    if (!TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_COMMAND)) {
      return null;
    }

    // The [StreamId] the analyzer agrees on: an override, then the nearest property, then a constructor parameter
    if (_isOpenGeneric(typeSymbol) || _resolveStreamId(typeSymbol) is not { } resolved) {
      return null;
    }
    var (choice, hasGenerate, onlyIfEmpty) = resolved;
    var property = choice.Property;
    var (strongIdType, strongIdSettable, inheritFromClauses) = _strongIdFacts(choice, context.SemanticModel.Compilation);
    return new CommandStreamIdInfo(
        CommandType: TypeNameHelper.GetFullyQualifiedName(typeSymbol),
        PropertyName: property.Name,
        PropertyType: TypeNameHelper.GetFullyQualifiedName(property.Type),
        IsPropertyValueType: property.Type.IsValueType || strongIdType is not null,
        HasGenerate: hasGenerate,
        OnlyIfEmpty: onlyIfEmpty,
        IsPropertyInitOnly: _isInitOnlyOrReadOnly(property),
        PropertyLocation: LocationUtilities.FirstOrNone(property),
        InheritanceDepth: _inheritanceDepth(typeSymbol),
        DeclinesInheritedGenerate: _declinesInheritedGenerate(typeSymbol, property, hasGenerate)
    ) {
      StrongIdType = strongIdType,
      StrongIdSettable = strongIdSettable,
      InheritFromClauses = inheritFromClauses,
      EffectivePolicy = _effectivePolicy(typeSymbol),
    };
  }

  /// <summary>
  /// Whether <paramref name="typeSymbol"/> declares type parameters, such as a <c>BaseCommand&lt;TStreamId&gt;</c> whose
  /// <c>[StreamId]</c> is a <c>TStreamId</c>. Generated code cannot name an open type, so it gets no extractor of its
  /// own; each type that closes it (<c>CreateOrder : BaseCommand&lt;OrderId&gt;</c>) is discovered on its own and reads
  /// the inherited property with its type argument substituted (#2072).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StrongIdStreamIdGeneratorTests.cs:GenericBaseWithAStrongIdStreamId_TheGeneratedCodeCompilesAsync</tests>
  private static bool _isOpenGeneric(INamedTypeSymbol typeSymbol) => typeSymbol.TypeParameters.Length > 0;

  /// <summary>
  /// Whether <paramref name="typeSymbol"/> declares its own <c>[StreamId]</c> (plain or <c>Override = true</c>) with
  /// no <c>[GenerateStreamId]</c> of its own while a base type's policy generates. Such a type does not inherit the
  /// base's <c>[GenerateStreamId]</c>: the policy follows the stream id, so a type that names its own stream id names
  /// its own policy too, and the generated policy lookup gets an explicit "do not generate" case for it ahead of the
  /// base's check (#1893). A type with no <c>[StreamId]</c> of its own still inherits the base's stream id and policy.
  /// </summary>
  /// <docs>extending/attributes/generatestreamid</docs>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs:ADerivedTypeWithItsOwnStreamIdAndNoGenerateStreamId_DoesNotInheritTheBasesGenerateStreamIdAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs:ADerivedOverrideWithNoGenerateStreamId_DoesNotInheritTheBasesClassLevelGenerateStreamIdAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs:ADerivedTypeWithItsOwnStreamIdAndGenerateStreamId_UsesItsOwnGenerationPolicyAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs:ADerivedTypeWithNoStreamIdOfItsOwn_InheritsTheBasesGenerateStreamIdAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs:ATypeWithNoStreamIdOfItsOwn_InheritsTheGenerationPolicyOfItsNearestBaseAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs:ATypeWithItsOwnStreamId_DoesNotInheritAGenerateStreamIdFromAnyLevelAboveAsync</tests>
  private static bool _declinesInheritedGenerate(INamedTypeSymbol typeSymbol, IPropertySymbol streamIdProperty, bool hasGenerate) =>
    !hasGenerate
    && SymbolEqualityComparer.Default.Equals(streamIdProperty.ContainingType, typeSymbol)
    && _anyBaseGenerates(typeSymbol);

  /// <summary>
  /// The <c>[GenerateStreamId]</c> policy that applies to exactly <paramref name="typeSymbol"/> (#1905, #1908): that of
  /// the nearest level of its chain, itself first, that generates or, by declaring its own stream id, declines a base's
  /// generation (#1893); (false, false) when no level does. Every level is read from its symbol, so a base compiled in
  /// another assembly counts as one in this assembly does, and the answer needs no ordering of type checks at runtime.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdTypeTableGeneratorTests.cs</tests>
  private static (bool ShouldGenerate, bool OnlyIfEmpty) _effectivePolicy(INamedTypeSymbol typeSymbol) {
    for (var level = typeSymbol; level is not null; level = level.BaseType) {
      if (_resolveStreamId(level) is { } resolved
          && (resolved.HasGenerate || _declinesInheritedGenerate(level, resolved.Choice.Property, resolved.HasGenerate))) {
        return (resolved.HasGenerate, resolved.OnlyIfEmpty);
      }
    }
    return (false, false);
  }

  /// <summary>
  /// Whether any base type of <paramref name="typeSymbol"/> resolves to a stream id with <c>[GenerateStreamId]</c>,
  /// so the generated policy lookup's check for that base would also match an instance of this type.
  /// </summary>
  private static bool _anyBaseGenerates(INamedTypeSymbol typeSymbol) {
    for (var level = typeSymbol.BaseType; level is not null; level = level.BaseType) {
      if (_resolveStreamId(level) is { HasGenerate: true }) {
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Generates stream key extractors with assembly-specific namespace to avoid conflicts.
  /// </summary>
  // S3776: Code generation method — complexity from template assembly + multiple type categories (events, commands, generation policies)
#pragma warning disable S3776
  private static void _generateStreamIdExtractors(
      SourceProductionContext context,
      string? compilationAssemblyName,
      ImmutableArray<StreamIdInfo> eventsWithStreamId,
      ImmutableArray<EventWithoutStreamIdInfo> eventsWithoutStreamId,
      ImmutableArray<CommandStreamIdInfo> commandsWithStreamId,
      ImmutableArray<StreamIdInfo> compositesWithStreamId) {
#pragma warning restore S3776

    // Determine namespace from assembly name
    var assemblyName = compilationAssemblyName ?? "Whizbang.Core";
    var namespaceName = $"{assemblyName}.Generated";

    // Most-derived first in every region that dispatches on type, so a base type's check never shadows a derived
    // type's own [StreamId] (#1893).
    var events = _mostDerivedFirst(eventsWithStreamId);
    var commands = _mostDerivedFirst(commandsWithStreamId);
    var composites = _mostDerivedFirst(compositesWithStreamId);

    _reportStreamIdDiagnostics(context, events, eventsWithoutStreamId);
    _reportGenerateStreamIdOnInitOnly(context, events, commands);

    _reportCommandStreamIdDiscovered(context, commands);

    // Load and prepare template
    var template = TemplateUtilities.GetEmbeddedTemplate(
        typeof(StreamIdGenerator).Assembly,
        "StreamIdExtractorsTemplate.cs"
    );
    template = TemplateUtilities.ReplaceHeaderRegion(typeof(StreamIdGenerator).Assembly, template);
    template = TemplateUtilities.ReplaceRegion(template, "NAMESPACE", $"namespace {namespaceName};");

    // The per-type members go into nested classes of bounded size, cut from the most-derived-first lists, and every
    // dispatch asks the classes in that order (#2859).
    var classes = _extractorClasses(events, commands, composites);
    template = _generateDispatchRegions(template, classes);
    template = TemplateUtilities.ReplaceRegion(template, "EXTRACTOR_CLASSES",
        string.Join("\n\n", classes.Select(_renderExtractorClass)));

    // Generate [ModuleInitializer] registration code
    template = _generateModuleInitializerRegion(template, events, commands, composites);

    context.AddSource("StreamIdExtractors.g.cs", template);
  }

  /// <summary>
  /// How many base types <paramref name="typeSymbol"/> has: zero for a type with none, one for a direct subclass of
  /// <see cref="object"/>, and one more for each further level.
  /// </summary>
  private static int _inheritanceDepth(INamedTypeSymbol typeSymbol) {
    var depth = 0;
    for (var baseType = typeSymbol.BaseType; baseType is not null; baseType = baseType.BaseType) {
      depth++;
    }
    return depth;
  }

  /// <summary>
  /// Orders events or composites for type dispatch: deepest inheritance first, then by type name, so a base type's
  /// <c>is</c> check comes after every type derived from it and the generated file does not depend on discovery order.
  /// </summary>
  private static ImmutableArray<StreamIdInfo> _mostDerivedFirst(ImmutableArray<StreamIdInfo> infos) =>
    [.. infos.OrderByDescending(i => i.InheritanceDepth).ThenBy(i => i.EventType, StringComparer.Ordinal)];

  /// <summary>
  /// Orders commands for type dispatch: deepest inheritance first, then by type name (see the event overload).
  /// </summary>
  private static ImmutableArray<CommandStreamIdInfo> _mostDerivedFirst(ImmutableArray<CommandStreamIdInfo> infos) =>
    [.. infos.OrderByDescending(i => i.InheritanceDepth).ThenBy(i => i.CommandType, StringComparer.Ordinal)];

  /// <summary>
  /// Reports diagnostics for events with and without stream keys.
  /// </summary>
  private static void _reportStreamIdDiagnostics(
      SourceProductionContext context,
      ImmutableArray<StreamIdInfo> eventsWithStreamId,
      ImmutableArray<EventWithoutStreamIdInfo> eventsWithoutStreamId) {

    foreach (var info in eventsWithStreamId) {
      var simpleName = info.EventType.Split('.')[^1].Replace(PLACEHOLDER_GLOBAL, "");
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.StreamIdDiscovered,
          Location.None,
          simpleName,
          info.PropertyName
      ));
    }

    foreach (var info in eventsWithoutStreamId) {
      var simpleName = info.EventType.Split('.')[^1].Replace(PLACEHOLDER_GLOBAL, "");
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.MissingStreamIdAttribute,
          info.Location,
          simpleName
      ));
    }
  }

  /// <summary>
  /// Reports WHIZ013 for any event/command that has [GenerateStreamId] on an init-only [StreamId] — the
  /// generated SetStreamId writer can't target init-only, so the minted id would silently never be written.
  /// </summary>
  private static void _reportGenerateStreamIdOnInitOnly(
      SourceProductionContext context,
      ImmutableArray<StreamIdInfo> eventsWithStreamId,
      ImmutableArray<CommandStreamIdInfo> commandsWithStreamId) {

    foreach (var info in eventsWithStreamId) {
      if (info.HasGenerate && info.IsPropertyInitOnly && _isWritableStreamIdType(info.PropertyType, info.StrongIdSettable)) {
        var simpleName = info.EventType.Split('.')[^1].Replace(PLACEHOLDER_GLOBAL, "");
        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.GenerateStreamIdOnInitOnly, info.PropertyLocation, simpleName, info.PropertyName));
      }
    }

    foreach (var info in commandsWithStreamId) {
      if (info.HasGenerate && info.IsPropertyInitOnly && _isWritableStreamIdType(info.PropertyType, info.StrongIdSettable)) {
        var simpleName = info.CommandType.Split('.')[^1].Replace(PLACEHOLDER_GLOBAL, "");
        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.GenerateStreamIdOnInitOnly, info.PropertyLocation, simpleName, info.PropertyName));
      }
    }
  }

  /// <summary>
  /// The most message types one nested extractor class holds. Each costs the class up to three methods (its extractor,
  /// its Guid extractor and its writer) and the class's closure class up to two (its table entry's reader and writer), so
  /// a class stays near 1,500 methods and its closure class near 1,000, far below the 65,535 a .NET type can hold (#2859).
  /// A class also checks at most this many types in each dispatch method, which keeps each method's frame small.
  /// </summary>
  private const int MESSAGE_TYPES_PER_EXTRACTOR_CLASS = 512;

  /// <summary>The kind of message a nested extractor class holds, which decides its snippets and its dispatch.</summary>
  private enum ExtractorKind {
    /// <summary>Events: resolved and written through <c>IEvent</c>.</summary>
    Event,

    /// <summary>Commands: resolved and written through <c>ICommand</c>.</summary>
    Command,

    /// <summary>Composites: resolved as Guids through the object-typed dispatch only, and never written.</summary>
    Composite,
  }

  /// <summary>
  /// One nested extractor class: its name, its kind, the message types it holds in dispatch order, and the types among
  /// them it gives a table entry (all of them, except a command that is also an event, whose entry is the event's).
  /// </summary>
  private sealed record ExtractorClass(string Name, ExtractorKind Kind, ImmutableArray<StreamIdInfo> Types, ImmutableArray<StreamIdInfo> TableTypes);

  /// <summary>
  /// The nested extractor classes: each list, already most derived first, cut in order into slices of at most
  /// <see cref="MESSAGE_TYPES_PER_EXTRACTOR_CLASS"/> types. Because the slices keep the list's order and the dispatch asks
  /// them in turn, a derived type's check still precedes its base's when the two land in different classes (#1893).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Component.Tests/StreamIdExtractorsMethodLimitTests.cs</tests>
  private static List<ExtractorClass> _extractorClasses(
      ImmutableArray<StreamIdInfo> events,
      ImmutableArray<CommandStreamIdInfo> commands,
      ImmutableArray<StreamIdInfo> composites) {
    var eventTypes = new HashSet<string>(events.Select(static e => e.EventType), StringComparer.Ordinal);
    var classes = new List<ExtractorClass>();
    _addSlices(classes, "EventExtractors", ExtractorKind.Event, events, static _ => true);
    _addSlices(classes, "CommandExtractors", ExtractorKind.Command, [.. commands.Select(_asStreamIdInfo)],
        c => !eventTypes.Contains(c.EventType));
    _addSlices(classes, "CompositeExtractors", ExtractorKind.Composite, composites, static _ => true);
    return classes;
  }

  private static void _addSlices(
      List<ExtractorClass> classes, string prefix, ExtractorKind kind, ImmutableArray<StreamIdInfo> types,
      Func<StreamIdInfo, bool> hasTableEntry) {
    for (var start = 0; start < types.Length; start += MESSAGE_TYPES_PER_EXTRACTOR_CLASS) {
      var slice = types.Skip(start).Take(MESSAGE_TYPES_PER_EXTRACTOR_CLASS).ToImmutableArray();
      var name = prefix + (start / MESSAGE_TYPES_PER_EXTRACTOR_CLASS).ToString(CultureInfo.InvariantCulture);
      classes.Add(new ExtractorClass(name, kind, slice, [.. slice.Where(hasTableEntry)]));
    }
  }

  /// <summary>A command's stream id in the shape an event's takes, so one renderer serves both.</summary>
  private static StreamIdInfo _asStreamIdInfo(CommandStreamIdInfo command) =>
    new(command.CommandType, command.PropertyName, command.PropertyType, command.IsPropertyValueType, command.HasGenerate,
        command.OnlyIfEmpty, command.IsPropertyInitOnly, command.PropertyLocation, command.InheritanceDepth,
        command.DeclinesInheritedGenerate) {
      StrongIdType = command.StrongIdType,
      StrongIdSettable = command.StrongIdSettable,
      InheritFromClauses = command.InheritFromClauses,
      EffectivePolicy = command.EffectivePolicy,
    };

  /// <summary>
  /// Reports the command stream ids discovered, one diagnostic each.
  /// </summary>
  private static void _reportCommandStreamIdDiscovered(SourceProductionContext context, ImmutableArray<CommandStreamIdInfo> commands) {
    foreach (var info in commands) {
      var simpleName = info.CommandType.Split('.')[^1].Replace(PLACEHOLDER_GLOBAL, "");
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.CommandStreamIdDiscovered,
          Location.None,
          simpleName,
          info.PropertyName
      ));
    }
  }

  /// <summary>
  /// Fills each public dispatch method of <c>StreamIdExtractors</c> with one call per nested class that can answer it,
  /// in class order: events, then commands, then composites, each most derived first. A class answers with whether it
  /// knows the type, so a type it knows whose answer is null or false (an unparseable stream id, a refused value, a
  /// declined policy) stops the dispatch rather than falling through to a base type's class.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Component.Tests/StreamIdExtractorsMethodLimitTests.cs:Generator_LargeMessageSet_EveryMessageAnswersThroughEveryEntryPointAsync</tests>
  private static string _generateDispatchRegions(string template, List<ExtractorClass> classes) {
    var resolveEvent = new StringBuilder();
    var resolveCommand = new StringBuilder();
    var tryEvent = new StringBuilder();
    var tryCommand = new StringBuilder();
    var tryOther = new StringBuilder();
    var policy = new StringBuilder();
    var set = new StringBuilder();
    var type = new StringBuilder();
    var entries = new StringBuilder();
    for (var i = 0; i < classes.Count; i++) {
      var c = classes[i];
      var n = i.ToString(CultureInfo.InvariantCulture);
      type.AppendLine($"if ({c.Name}.GetStreamIdType(messageType) is {{ }} type{n}) {{\n      return type{n};\n    }}");
      entries.AppendLine($"..{c.Name}.TypeEntries(),");
      switch (c.Kind) {
        case ExtractorKind.Event:
          resolveEvent.AppendLine(_matchedCall($"{c.Name}.Resolve(@event)", STREAM_ID_LOCAL + n));
          tryEvent.AppendLine(_matchedCall($"{c.Name}.TryResolveAsGuid(@event)", STREAM_ID_LOCAL + n));
          break;
        case ExtractorKind.Command:
          resolveCommand.AppendLine(_matchedCall($"{c.Name}.Resolve(command)", STREAM_ID_LOCAL + n));
          tryCommand.AppendLine(_matchedCall($"{c.Name}.TryResolveAsGuid(command)", STREAM_ID_LOCAL + n));
          break;
        default:
          tryOther.AppendLine(_matchedCall($"{c.Name}.TryResolveAsGuid(message)", STREAM_ID_LOCAL + n));
          continue;
      }
      policy.AppendLine(_matchedCall($"{c.Name}.GetGenerationPolicy(message)", "policy" + n));
      set.AppendLine($"if ({c.Name}.SetStreamId(message, streamId, sourceStreamIdType) is {{ }} set{n}) {{\n      return set{n};\n    }}");
    }

    template = TemplateUtilities.ReplaceRegion(template, "RESOLVE_EVENT_DISPATCH", resolveEvent.ToString().TrimEnd());
    template = TemplateUtilities.ReplaceRegion(template, "RESOLVE_COMMAND_DISPATCH", resolveCommand.ToString().TrimEnd());
    template = TemplateUtilities.ReplaceRegion(template, "TRY_RESOLVE_EVENT_DISPATCH", tryEvent.ToString().TrimEnd());
    template = TemplateUtilities.ReplaceRegion(template, "TRY_RESOLVE_COMMAND_DISPATCH", tryCommand.ToString().TrimEnd());
    template = TemplateUtilities.ReplaceRegion(template, "TRY_RESOLVE_OTHER_DISPATCH", tryOther.ToString().TrimEnd());
    template = TemplateUtilities.ReplaceRegion(template, "GENERATION_POLICY_DISPATCH", policy.ToString().TrimEnd());
    template = TemplateUtilities.ReplaceRegion(template, "SET_STREAM_ID_DISPATCH", set.ToString().TrimEnd());
    template = TemplateUtilities.ReplaceRegion(template, "GET_STREAM_ID_TYPE_DISPATCH", type.ToString().TrimEnd());
    return TemplateUtilities.ReplaceRegion(template, "TYPE_ENTRIES", entries.ToString().TrimEnd());
  }

  /// <summary>A call to a class's dispatch method that returns its answer when the class knows the type.</summary>
  private static string _matchedCall(string call, string local) =>
    $"if ({call} is (true, var {local})) {{\n      return {local};\n    }}";

  /// <summary>
  /// One nested extractor class: its dispatch methods over its own types, its slice of the per-type table with the table
  /// entries' writers, and each type's extractors.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdTypeTableGeneratorTests.cs</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs</tests>
  private static string _renderExtractorClass(ExtractorClass extractorClass) {
    var kind = extractorClass.Kind;
    var types = extractorClass.Types;
    var prefix = kind == ExtractorKind.Command ? "COMMAND_" : "";
    var tryCases = kind == ExtractorKind.Composite
        ? _cases(types, "OTHER_TRY_DISPATCH_CASE", PLACEHOLDER_EVENT_TYPE)
        : _cases(types, prefix + "TRY_DISPATCH_CASE", _typePlaceholder(kind));
    var members = new StringBuilder();
    var (entries, setters) = _tableSlice(extractorClass);
    members.Append(setters);
    foreach (var info in types) {
      if (kind != ExtractorKind.Composite) {
        members.AppendLine(_extractor(info, kind));
      }
      members.AppendLine(_tryExtractor(info, kind));
    }

    var snippet = kind == ExtractorKind.Composite ? "COMPOSITE_EXTRACTOR_CLASS" : "MESSAGE_EXTRACTOR_CLASS";
    return TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE, snippet)
        .Replace("__CLASS_NAME__", extractorClass.Name)
        .Replace("__MESSAGE_INTERFACE__", kind == ExtractorKind.Command ? "ICommand" : "IEvent")
        .Replace("__PARAMETER__", kind == ExtractorKind.Command ? "command" : "@event")
        .Replace("__RESOLVE_CASES__", kind == ExtractorKind.Composite ? "" : _cases(types, prefix + "DISPATCH_CASE", _typePlaceholder(kind)))
        .Replace("__TRY_RESOLVE_CASES__", tryCases)
        .Replace("__POLICY_CASES__", kind == ExtractorKind.Composite ? "" : _policyCases(types))
        .Replace("__SET_CASES__", kind == ExtractorKind.Composite ? "" : _setCases(types, kind))
        .Replace("__STREAM_ID_TYPE_CASES__", _streamIdTypeCases(types))
        .Replace("__TYPE_ENTRIES__", entries)
        .Replace("__MEMBERS__", members.ToString().TrimEnd());
  }

  /// <summary>The placeholder a kind's snippets name the message type with.</summary>
  private static string _typePlaceholder(ExtractorKind kind) =>
    kind == ExtractorKind.Command ? PLACEHOLDER_COMMAND_TYPE : PLACEHOLDER_EVENT_TYPE;

  /// <summary>One dispatch case per type, numbered within the class.</summary>
  private static string _cases(ImmutableArray<StreamIdInfo> types, string snippetName, string typePlaceholder) {
    var snippet = TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE, snippetName);
    var code = new StringBuilder();
    for (var i = 0; i < types.Length; i++) {
      code.AppendLine(snippet
          .Replace(typePlaceholder, types[i].EventType)
          .Replace(PLACEHOLDER_INDEX, i.ToString(CultureInfo.InvariantCulture)));
    }
    return code.ToString().TrimEnd();
  }

  /// <summary>
  /// The generation-policy cases: one for each type with [GenerateStreamId], and a "do not generate" case for each type
  /// that declines a base type's policy (see <see cref="_declinesInheritedGenerate"/>). The types are most derived first,
  /// so each case precedes its base's.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdDerivedFirstGeneratorTests.cs:ADerivedTypeWithItsOwnStreamIdAndNoGenerateStreamId_DoesNotInheritTheBasesGenerateStreamIdAsync</tests>
  private static string _policyCases(ImmutableArray<StreamIdInfo> types) {
    var snippet = TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE, "GENERATION_POLICY_CASE");
    var code = new StringBuilder();
    foreach (var info in types.Where(static t => t.HasGenerate || t.DeclinesInheritedGenerate)) {
      code.AppendLine(snippet
          .Replace(PLACEHOLDER_EVENT_TYPE, info.EventType)
          .Replace("__SHOULD_GENERATE__", _csharpBool(info.HasGenerate))
          .Replace("__ONLY_IF_EMPTY__", _csharpBool(info.OnlyIfEmpty)));
    }
    return code.ToString().TrimEnd();
  }

  /// <summary>
  /// The SetStreamId cases for the types with a mutable Guid or strong-id [StreamId] property. A strong id is checked
  /// against the source's stream-id type and built with its <c>From</c> (#2072).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StrongIdStreamInheritanceGeneratorTests.cs</tests>
  private static string _setCases(ImmutableArray<StreamIdInfo> types, ExtractorKind kind) {
    var code = new StringBuilder();
    var strongIdIndex = 0;
    for (var i = 0; i < types.Length; i++) {
      var info = types[i];
      if (info.IsPropertyInitOnly) {
        continue;
      }
      if (info.StrongIdSettable) {
        code.AppendLine(_strongIdSetterCase(info.EventType, info.PropertyName, info.StrongIdType!, info.InheritFromClauses, strongIdIndex++));
      } else if (_isGuidProperty(info.PropertyType)) {
        code.AppendLine(_guidSetterCase(info, kind, i));
      }
    }
    return code.ToString().TrimEnd();
  }

  /// <summary>The setter case for a Guid stream id, in the snippet of the type's kind.</summary>
  private static string _guidSetterCase(StreamIdInfo info, ExtractorKind kind, int index) =>
    TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE,
        kind == ExtractorKind.Command ? "SET_STREAM_ID_COMMAND_CASE" : "SET_STREAM_ID_EVENT_CASE")
      .Replace(_typePlaceholder(kind), info.EventType)
      .Replace(PLACEHOLDER_PROPERTY_NAME, info.PropertyName)
      .Replace(PLACEHOLDER_INDEX, index.ToString(CultureInfo.InvariantCulture));

  /// <summary>The C# literal for <paramref name="value"/>.</summary>
  private static string _csharpBool(bool value) => value ? "true" : "false";

  /// <summary>
  /// One setter case for a strong-id stream id: the source's stream-id type must be null (a plain Guid), the id's own
  /// type or a type <c>InheritFrom</c> lists, and the id's <c>From</c> must take the value; otherwise the setter
  /// returns false and writes nothing (#2072).
  /// </summary>
  private static string _strongIdSetterCase(string messageType, string propertyName, string strongIdType, string inheritFromClauses, int index) =>
    TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE, "SET_STREAM_ID_STRONG_ID_CASE")
      .Replace(PLACEHOLDER_MESSAGE_TYPE, messageType)
      .Replace(PLACEHOLDER_PROPERTY_NAME, propertyName)
      .Replace(PLACEHOLDER_STRONG_ID_TYPE, strongIdType)
      .Replace("__ACCEPTED_SOURCES__", inheritFromClauses)
      .Replace(PLACEHOLDER_INDEX, index.ToString(CultureInfo.InvariantCulture));

  /// <summary>
  /// The stream-id type cases: for each type, most derived first, the strong-id type of its stream id, or
  /// <c>typeof(Guid)</c> for one that is not a strong id, so a derived type's own Guid stream id is not reported as its
  /// base's strong id (#2072). Every type the extractor knows gets an answer, so the registry, which takes the first
  /// extractor's answer, never asks a base type's assembly about a derived type this assembly extracts.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StrongIdStreamInheritanceGeneratorTests.cs:GetStreamIdType_ReportsTheStrongIdOfEachMessageTypeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StrongIdStreamInheritanceGeneratorTests.cs:AnAssemblyWithOnlyGuidStreamIds_ReportsGuidForEachAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/StrongIdStreamInheritanceGeneratorTests.cs:ADerivedGuidStreamIdInAnotherAssembly_IsNotReportedAsItsBasesStrongIdAsync</tests>
  private static string _streamIdTypeCases(ImmutableArray<StreamIdInfo> types) {
    var snippet = TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE, "STREAM_ID_TYPE_CASE");
    var code = new StringBuilder();
    foreach (var info in types) {
      code.AppendLine(snippet
        .Replace(PLACEHOLDER_MESSAGE_TYPE, info.EventType)
        .Replace("__STREAM_ID_TYPE__", $"typeof({info.StrongIdType ?? "global::System.Guid"})"));
    }
    return code.ToString().TrimEnd();
  }

  /// <summary>
  /// A class's slice of the per-type table and the writers its entries use: one entry per type the class gives one,
  /// holding the type's own reader, stream-id type, effective policy and, when its stream id can be written, a writer of
  /// its own (#1905, #1908).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdTypeTableGeneratorTests.cs</tests>
  private static (string Entries, string Setters) _tableSlice(ExtractorClass extractorClass) {
    var entrySnippet = TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE, "TYPE_ENTRY");
    var setterSnippet = TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE, "TYPE_ENTRY_SETTER");
    var extractor = extractorClass.Kind == ExtractorKind.Command ? "TryExtractAsGuidFromCommand" : "TryExtractAsGuid";
    var entries = new StringBuilder();
    var setters = new StringBuilder();
    for (var i = 0; i < extractorClass.TableTypes.Length; i++) {
      var info = extractorClass.TableTypes[i];
      var index = i.ToString(CultureInfo.InvariantCulture);
      var set = "null";
      if (_setterCase(info, extractorClass.Kind) is { } setterCase) {
        set = $"static (message, streamId, sourceStreamIdType) => SetStreamIdOf{index}(message, streamId, sourceStreamIdType)";
        setters.AppendLine(setterSnippet
          .Replace("__SETTER_CASE__", setterCase)
          .Replace(PLACEHOLDER_INDEX, index));
      }
      entries.AppendLine(entrySnippet
        .Replace(PLACEHOLDER_MESSAGE_TYPE, info.EventType)
        .Replace("__EXTRACT__", extractor)
        .Replace("__STREAM_ID_TYPE__", info.StrongIdType ?? "global::System.Guid")
        .Replace("__SHOULD_GENERATE__", _csharpBool(info.EffectivePolicy.ShouldGenerate))
        .Replace("__ONLY_IF_EMPTY__", _csharpBool(info.EffectivePolicy.OnlyIfEmpty))
        .Replace("__SET__", set));
    }
    return (entries.ToString().TrimEnd(), setters.ToString());
  }

  /// <summary>
  /// The setter case for one table entry, the same one the type-ordered <c>SetStreamId</c> uses (a strong id through its
  /// <c>From</c>, a Guid directly), or null when the stream id cannot be written. A composite's never is.
  /// </summary>
  private static string? _setterCase(StreamIdInfo info, ExtractorKind kind) {
    if (kind == ExtractorKind.Composite || info.IsPropertyInitOnly) {
      return null;
    }
    if (info.StrongIdSettable) {
      return _strongIdSetterCase(info.EventType, info.PropertyName, info.StrongIdType!, info.InheritFromClauses, 0);
    }
    return _isGuidProperty(info.PropertyType) ? _guidSetterCase(info, kind, 0) : null;
  }

  /// <summary>The extractor of one event or command, which throws for a null or empty stream id.</summary>
  private static string _extractor(StreamIdInfo info, ExtractorKind kind) {
    var simpleName = info.EventType.Split('.')[^1].Replace(PLACEHOLDER_GLOBAL, "");
    var isNullable = info.PropertyType.EndsWith("?", StringComparison.Ordinal) ||
                     info.PropertyType.Contains(TYPE_STRING) ||
                     info.PropertyType.Contains("String");
    var prefix = kind == ExtractorKind.Command ? "COMMAND_" : "";
    return TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE,
          prefix + (isNullable ? "EXTRACTOR_NULLABLE" : "EXTRACTOR_NON_NULLABLE"))
      .Replace(_typePlaceholder(kind), info.EventType)
      .Replace(kind == ExtractorKind.Command ? "__COMMAND_NAME__" : "__EVENT_NAME__", simpleName)
      .Replace(PLACEHOLDER_PROPERTY_NAME, info.PropertyName);
  }

  /// <summary>The Guid extractor of one event, command or composite.</summary>
  private static string _tryExtractor(StreamIdInfo info, ExtractorKind kind) {
    var simpleName = info.EventType.Split('.')[^1].Replace(PLACEHOLDER_GLOBAL, "");
    var prefix = kind == ExtractorKind.Command ? "COMMAND_" : "";
    return TemplateUtilities.ExtractSnippet(typeof(StreamIdGenerator).Assembly, SNIPPET_FILE,
          prefix + _getTryExtractorSnippetName(info.PropertyType, info.IsPropertyValueType))
      .Replace(_typePlaceholder(kind), info.EventType)
      .Replace(kind == ExtractorKind.Command ? "__COMMAND_NAME__" : "__EVENT_NAME__", simpleName)
      .Replace(PLACEHOLDER_PROPERTY_NAME, info.PropertyName);
  }

  /// <summary>
  /// Generates MODULE_INITIALIZER_REGISTRATION region.
  /// </summary>
  private static string _generateModuleInitializerRegion(
      string template,
      ImmutableArray<StreamIdInfo> eventsWithStreamId,
      ImmutableArray<CommandStreamIdInfo> commandsWithStreamId,
      ImmutableArray<StreamIdInfo> compositesWithStreamId) {

    var hasExtractors = !eventsWithStreamId.IsEmpty || !commandsWithStreamId.IsEmpty || !compositesWithStreamId.IsEmpty;
    if (hasExtractors) {
      const string registrationCode = "global::Whizbang.Core.Registry.StreamIdTypeRegistry.Register(StreamIdExtractors.TypeEntries());";
      return TemplateUtilities.ReplaceRegion(template, "MODULE_INITIALIZER_REGISTRATION", registrationCode);
    }

    return TemplateUtilities.ReplaceRegion(template, "MODULE_INITIALIZER_REGISTRATION", "// No extractors in this assembly - skipping registration");
  }

  /// <summary>
  /// Determines which TRY_EXTRACTOR snippet to use based on property type; a command's takes the COMMAND_ prefix.
  /// </summary>
  /// <param name="propertyTypeName">The fully qualified property type name</param>
  /// <param name="isValueType">Whether the property type is a value type (struct)</param>
  private static string _getTryExtractorSnippetName(string propertyTypeName, bool isValueType) {
    // Normalize the type name for comparison
    var normalizedType = propertyTypeName
        .Replace(PLACEHOLDER_GLOBAL, "")
        .Replace("System.", "");

    // Check for Guid types
    if (normalizedType is "Guid" or "System.Guid") {
      return "TRY_EXTRACTOR_GUID";
    }

    if (normalizedType is "Guid?" or "System.Guid?" or "Nullable<Guid>" or "Nullable<System.Guid>") {
      return "TRY_EXTRACTOR_NULLABLE_GUID";
    }

    // Check for string types (reference type, can be null)
    if (normalizedType.Contains(TYPE_STRING, StringComparison.OrdinalIgnoreCase)) {
      return "TRY_EXTRACTOR_STRING";
    }

    // Value types (structs including Vogen value objects) cannot be null-checked
    // Use VALUE_TYPE snippet which calls ToString() directly
    if (isValueType && !normalizedType.EndsWith("?", StringComparison.Ordinal)) {
      return "TRY_EXTRACTOR_VALUE_TYPE";
    }

    // For nullable value types and other reference types
    return "TRY_EXTRACTOR_OTHER";
  }
  /// <summary>
  /// Checks if a property type is a Guid (for SetStreamId generation).
  /// </summary>
  private static bool _isGuidProperty(string propertyTypeName) {
    var normalized = propertyTypeName.Replace(PLACEHOLDER_GLOBAL, "").Replace("System.", "");
    return normalized is "Guid" or "System.Guid";
  }

  /// <summary>
  /// Whether the generated SetStreamId can write a stream id of this type: a Guid, or a strong id it can build with
  /// <c>From</c> (#2072).
  /// </summary>
  private static bool _isWritableStreamIdType(string propertyTypeName, bool strongIdSettable) =>
    strongIdSettable || _isGuidProperty(propertyTypeName);

  /// <summary>
  /// Checks if a property is init-only or read-only (no settable set accessor).
  /// </summary>
  private static bool _isInitOnlyOrReadOnly(IPropertySymbol property) {
    return property.SetMethod?.IsInitOnly != false;
  }

  /// <summary>
  /// Extracts [GenerateStreamId] info from a property or its owning class.
  /// Checks property first, then falls back to class-level attribute.
  /// </summary>
  private static (bool HasGenerate, bool OnlyIfEmpty) _extractGenerateStreamIdInfo(
      IPropertySymbol property,
      INamedTypeSymbol typeSymbol) {
    // Check for [GenerateStreamId] on the property itself
    var propertyAttr = property.GetAttributes().FirstOrDefault(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.GENERATE_STREAM_ID_ATTRIBUTE));

    if (propertyAttr is not null) {
      var onlyIfEmpty = _extractOnlyIfEmptyFromAttribute(propertyAttr);
      return (true, onlyIfEmpty);
    }

    // Check for [GenerateStreamId] on the class/record itself (for inherited [StreamId] scenarios)
    return _extractGenerateStreamIdFromClass(typeSymbol);
  }

  /// <summary>
  /// Checks for [GenerateStreamId] on the class/record declaration.
  /// </summary>
  private static (bool HasGenerate, bool OnlyIfEmpty) _extractGenerateStreamIdFromClass(INamedTypeSymbol typeSymbol) {
    var classAttr = typeSymbol.GetAttributes().FirstOrDefault(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.GENERATE_STREAM_ID_ATTRIBUTE));

    if (classAttr is not null) {
      var onlyIfEmpty = _extractOnlyIfEmptyFromAttribute(classAttr);
      return (true, onlyIfEmpty);
    }

    return (false, false);
  }

  /// <summary>
  /// Extracts OnlyIfEmpty named argument from a single AttributeData.
  /// </summary>
  private static bool _extractOnlyIfEmptyFromAttribute(AttributeData attr) {
    foreach (var namedArg in attr.NamedArguments) {
      if (namedArg.Key == "OnlyIfEmpty" && namedArg.Value.Value is bool boolValue) {
        return boolValue;
      }
    }
    return false;
  }
}
