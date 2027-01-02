// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Ledger;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Generates an AOT-safe <c>IMessageTypeCatalog</c> implementation listing every concrete
/// <c>IMessage</c> and <c>IPerspectiveFor&lt;&gt;</c> type in the consumer assembly with its
/// kind and optional pinned_id.
/// </summary>
/// <remarks>
/// Feeds <c>IMessageTypeRegistryPopulator</c> (Phase 3b) and the rename tool (Phase 5).
/// Independent of <c>PinnedIdRegistryGenerator</c> for cache isolation — pinned and
/// unpinned types both land in this catalog, so a change to one [PinnedId] here does
/// not invalidate the pinned-id-only registry's cache.
/// </remarks>
[Generator]
public class MessageTypeCatalogGenerator : IIncrementalGenerator {
  /// <summary>
  /// Syntax predicate: admits a class, record or struct that can implement an interface (a base list, or
  /// partial). The transform takes only messages and perspectives, which a type implements no other way.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsCatalogTypeCandidate(SyntaxNode node) =>
      node is (ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax) and TypeDeclarationSyntax type &&
      SyntaxCandidates.MayHaveBaseTypes(type);

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var entries = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsCatalogTypeCandidate(node),
        transform: static (ctx, ct) => _extractEntry(ctx, ct)
    ).Where(static info => info is not null);

    // Rename platform: read the committed .whizbang/pinned-type-ledger.json so each pinned entry can carry the
    // FORMER names the type has had. Empty when no ledger is present (opt-in), so the catalog is unchanged.
    var ledgerFormers = context.AdditionalTextsProvider
        .Where(static f => PinnedTypeLedger.IsLedgerPath(f.Path))
        .Select(static (f, ct) => _readPinnedFormerNames(f, ct))
        .SelectMany(static (a, _) => a)
        .Collect();

    var combined = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName).Combine(entries.Collect()).Combine(ledgerFormers);

    context.RegisterSourceOutput(
        combined,
        static (ctx, data) => {
          var compilationAssemblyName = data.Left.Left;
          var infos = data.Left.Right;
          var formerNames = data.Right;
          _generateCatalog(ctx, compilationAssemblyName, infos!, formerNames);
        }
    );
  }

  /// <summary>Parses a ledger additional file into flattened (pinned id → former name) pairs. Empty on missing/blank/invalid.</summary>
  private static ImmutableArray<PinnedFormerName> _readPinnedFormerNames(
      AdditionalText file, System.Threading.CancellationToken ct) {
    var ledger = PinnedTypeLedger.TryParse(file.GetText(ct)?.ToString());
    return ledger is null
      ? []
      : [.. ledger.ToPinnedFormerNames()];
  }

  /// <summary>The type's non-blank <c>[PinnedId]</c> value, or null when it has none.</summary>
  private static string? _pinnedId(INamedTypeSymbol typeSymbol) {
    var pinnedIdAttribute = typeSymbol.GetAttributes().FirstOrDefault(attr =>
        TypeNameUtilities.IsFullyQualifiedNamed(attr.AttributeClass, StandardInterfaceNames.PINNED_ID_ATTRIBUTE));

    return pinnedIdAttribute?.ConstructorArguments.Length > 0 &&
        pinnedIdAttribute.ConstructorArguments[0].Value is string pinnedIdValue &&
        !string.IsNullOrWhiteSpace(pinnedIdValue)
      ? pinnedIdValue
      : null;
  }

  private static MessageTypeCatalogEntryInfo? _extractEntry(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {
    var typeDeclaration = (TypeDeclarationSyntax)context.Node;
    var semanticModel = context.SemanticModel;

    // The bind guard shares the abstract-type exit: neither an unbound declaration, an abstract type nor
    // a generic declaration (an open type, #1481) is a message the catalog can name a constructible type for.
    if (semanticModel.GetDeclaredSymbol(typeDeclaration, cancellationToken) is not INamedTypeSymbol typeSymbol
        || typeSymbol.IsAbstract || typeSymbol.IsGenericType) {
      return null;
    }

    if (typeSymbol.DeclaredAccessibility != Accessibility.Public) {
      return null;
    }

    if (_kindOf(typeSymbol) is not { } kind) {
      return null;
    }

    var fullTypeName = TypeNameHelper.GetFullyQualifiedName(typeSymbol);
    // CLR type name (no assembly, '+' for nested types) — the SAME shared builder used by
    // PerspectiveDiscoveryGenerator / PerspectiveRunnerRegistryGenerator for perspective
    // clr_type_name, so a nested MESSAGE type registers as "Ns.Outer+Nested" and matches the
    // registry/rename-tool comparison instead of the C# '.' display form.
    var clrTypeName = TypeNameUtilities.BuildClrTypeName(typeSymbol);

    var pinnedId = _pinnedId(typeSymbol);

    // Ephemeral mode is an EVENT property. Commands are never ephemeral, and a perspective's effective
    // mode is DERIVED from the events it applies (a separate step), not read from an attribute here.
    // EphemeralResolver is the single source of truth shared with the analyzer.
    (string Destruction, string Storage)? ephemeral = kind == EVENT_KIND ? EphemeralResolver.Resolve(typeSymbol) : null;
    var rewindGrace = kind == EVENT_KIND ? EphemeralResolver.ResolveRewindGraceSeconds(typeSymbol) : -1;
    var ttlSeconds = kind == EVENT_KIND ? EphemeralResolver.ResolveTtlSeconds(typeSymbol) : -1;
    // #1729: only an event is stored on a stream, so only an event can supersede another.
    // #2123: with the key's [JsonPropertyName], so a JSON payload missing the key is told from one carrying a default
    // value; #2124: and the superseding group, registered with the type so the write paths stamp it beside the key.
    var superseding = kind == EVENT_KIND ? SupersedingResolver.Resolve(typeSymbol) : default;

    // #2542: the type's sequence integrity, read here so the runtime policy needs no reflection.
    var sequenceIntegrity = _sequenceIntegrity(typeSymbol);

    return new MessageTypeCatalogEntryInfo(
        TypeName: fullTypeName,
        ClrTypeName: clrTypeName,
        Kind: kind,
        PinnedId: pinnedId,
        EphemeralDestruction: ephemeral?.Destruction,
        EphemeralStorage: ephemeral?.Storage,
        EphemeralRewindGraceSeconds: rewindGrace,
        EphemeralTtlSeconds: ttlSeconds,
        SettingsHash: _computeSettingsHash(ephemeral, superseding.IsSuperseding),
        SchemaHash: _computeSchemaHash(typeSymbol),
        IsCollective: _implementsInterface(typeSymbol, COLLECTIVE_EVENT_INTERFACE),
        IsComposite: _implementsInterface(typeSymbol, COMPOSITE_EVENT_INTERFACE),
        IsCompacted: _implementsInterface(typeSymbol, COMPACTED_EVENT_INTERFACE),
        MaxPayloadBytes: _maxPayloadBytes(typeSymbol),
        SequenceIntegrity: sequenceIntegrity?.Mode,
        SequenceHoldMilliseconds: sequenceIntegrity?.HoldMilliseconds ?? 0,
        SequenceGapWaitMilliseconds: sequenceIntegrity?.GapWaitMilliseconds ?? 0,
        DefaultRouting: _defaultRouting(typeSymbol),
        // WS-3 S4: a terminal event ends its stream. Only an event is stored on a stream, so only an event can be one.
        IsTerminal: kind == EVENT_KIND && _isTerminal(typeSymbol),
        // #1740: the end-of-life policy of the streams an event opens. Only an event opens a stream.
        StreamEndOfLife: kind == EVENT_KIND ? _streamEndOfLife(typeSymbol, clrTypeName) : null,
        // #3359: an event only a run's stream holds, so every service that references the contracts knows a run by it.
        RunStreamEvent: kind == EVENT_KIND ? _runStreamEvent(typeSymbol, clrTypeName) : null,
        IsSuperseding: superseding.IsSuperseding,
        SupersedingKey: superseding.Key,
        SupersedingKeyJsonName: superseding.KeyJsonName,
        SupersedingGroup: superseding.Group,
        SupersedingLayout: superseding.Layout
    );
  }

  /// <summary>
  /// The kind the catalog records for a type: perspective, command, event or plain message, or null when it is none of
  /// them and has no entry.
  /// </summary>
  private static string? _kindOf(INamedTypeSymbol typeSymbol) {
    var isEvent = TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_EVENT);
    var isCommand = TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_COMMAND);
    var isMessage = isEvent || isCommand || TypeNameHelper.ImplementsInterface(typeSymbol, StandardInterfaceNames.I_MESSAGE);

    var isPerspective = TypeNameHelper.ImplementsGenericInterface(
        typeSymbol,
        StandardInterfaceNames.I_PERSPECTIVE_FOR) ||
      TypeNameHelper.ImplementsGenericInterface(
        typeSymbol,
        StandardInterfaceNames.I_PERSPECTIVE_WITH_ACTIONS_FOR);

    if (!isMessage && !isPerspective) {
      return null;
    }

    // #2074: a message that is neither a command nor an event is a plain "message", never an event, so the receive path
    // never classifies it as one (and never stores it). The pinned-type ledger already uses the same four kinds.
    var messageKind = (isCommand, isEvent) switch {
      (true, _) => COMMAND_KIND,
      (_, true) => EVENT_KIND,
      _ => MESSAGE_KIND,
    };
    return isPerspective ? "perspective" : messageKind;
  }

  // Marker interfaces stamped onto the entry so the transport receive path can derive EventFlags by
  // type name — an incoming payload is a JsonElement there, so runtime `payload is` checks are blind.
  private const string COLLECTIVE_EVENT_INTERFACE = "global::Whizbang.Core.Messaging.ICollectiveEvent";
  private const string COMPOSITE_EVENT_INTERFACE = "global::Whizbang.Core.Minting.ICompositeEvent";
  private const string COMPACTED_EVENT_INTERFACE = "global::Whizbang.Core.ICompactedEvent";

  // The two kinds the catalog records, spelled as they appear in the emitted metadata.
  private const string COMMAND_KIND = "command";
  private const string EVENT_KIND = "event";
  private const string MESSAGE_KIND = "message";

  private const string MAX_PAYLOAD_SIZE_ATTRIBUTE = "global::Whizbang.Core.Attributes.MaxPayloadSizeAttribute";

  // The type's own payload limit, from [MaxPayloadSize] on it or the nearest base type that declares
  // one (the attribute is inherited), or null when none does and the framework default applies.
  private static long? _maxPayloadBytes(INamedTypeSymbol typeSymbol) {
    for (var type = typeSymbol; type is not null; type = type.BaseType) {
      var attribute = type.GetAttributes().FirstOrDefault(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, MAX_PAYLOAD_SIZE_ATTRIBUTE));
      if (attribute?.ConstructorArguments.FirstOrDefault().Value is { } value) {
        return System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
      }
    }
    return null;
  }

  private const string SEQUENCE_INTEGRITY_ATTRIBUTE = "global::Whizbang.Core.Attributes.SequenceIntegrityAttribute";
  private const string SEQUENCE_INTEGRITY = "global::Whizbang.Core.Messaging.SequenceIntegrity";

  // The type's [SequenceIntegrity] (on it or the nearest base type that declares one; the attribute is inherited),
  // rendered as the enum member, the hold time and the gap wait (#1627) it names, or null when none does and the configured
  // default applies.
  private static (string Mode, int HoldMilliseconds, int GapWaitMilliseconds)? _sequenceIntegrity(INamedTypeSymbol typeSymbol) {
    for (var type = typeSymbol; type is not null; type = type.BaseType) {
      var attribute = type.GetAttributes().FirstOrDefault(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, SEQUENCE_INTEGRITY_ATTRIBUTE));
      if (attribute?.ConstructorArguments.FirstOrDefault().Value is { } value) {
        var mode = System.Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        var literal = mode switch {
          0 => $"{SEQUENCE_INTEGRITY}.None",
          1 => $"{SEQUENCE_INTEGRITY}.Bounded",
          2 => $"{SEQUENCE_INTEGRITY}.UntilStamped",
          _ => $"({SEQUENCE_INTEGRITY}){mode.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        };
        // The hold time is the optional second argument, which Roslyn supplies with its default when it is omitted.
        var hold = attribute.ConstructorArguments.Skip(1)
          .Select(a => System.Convert.ToInt32(a.Value, System.Globalization.CultureInfo.InvariantCulture))
          .FirstOrDefault();
        // #1627: the gap wait is a named argument; absent, the receiver takes the configured one.
        var gapWait = attribute.NamedArguments
          .Where(a => a.Key == "GapWaitMilliseconds")
          .Select(a => System.Convert.ToInt32(a.Value.Value, System.Globalization.CultureInfo.InvariantCulture))
          .FirstOrDefault();
        return (literal, hold, gapWait);
      }
    }
    return null;
  }

  private const string TERMINAL_EVENT_ATTRIBUTE = "global::Whizbang.Core.Attributes.TerminalEventAttribute";

  // [TerminalEvent] on the type or a base type (the attribute is inherited).
  private static bool _isTerminal(INamedTypeSymbol typeSymbol) {
    for (var type = typeSymbol; type is not null; type = type.BaseType) {
      if (type.GetAttributes().Any(a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, TERMINAL_EVENT_ATTRIBUTE))) {
        return true;
      }
    }
    return false;
  }

  private const string STREAM_END_OF_LIFE_ATTRIBUTE = "global::Whizbang.Core.Attributes.StreamEndOfLifeAttribute";
  private const string STREAM_LIFECYCLE_ACTION = "global::Whizbang.Core.Archival.StreamLifecycleAction";

  // [StreamEndOfLife] on the type or a base type (the attribute is inherited), rendered as the arguments of a
  // StreamEndOfLifeDeclaration keyed by the CLR type name the ledger records as the stream type; null when none.
  private static string? _streamEndOfLife(INamedTypeSymbol typeSymbol, string clrTypeName) {
    for (var type = typeSymbol; type is not null; type = type.BaseType) {
      var attribute = type.GetAttributes().FirstOrDefault(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, STREAM_END_OF_LIFE_ATTRIBUTE));
      if (attribute is not null) {
        var named = attribute.NamedArguments.ToDictionary(a => a.Key, a => a.Value.Value);
        string text(string name) => named.TryGetValue(name, out var value) && value is string s ? _literal(s) : "null";
        long number(string name) => named.TryGetValue(name, out var value)
          ? System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)
          : 0L;
        var action = named.TryGetValue("Action", out var raw)
          ? System.Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture)
          : 0;
        return $"{_literal(clrTypeName)}, {text("IdleTtl")}, {text("MaxAge")}, {number("KeepTailVersions")}L, " +
          $"{number("TenantByteCap")}L, ({STREAM_LIFECYCLE_ACTION}){action}";
      }
    }
    return null;
  }

  private const string SAGA_INITIATED_EVENT = "global::Whizbang.Sagas.ISagaInitiatedEvent";

  // The saga contracts whose events are stored on the run's own stream, beside the one that opens it. ISagaEvent alone says
  // only which saga an event belongs to, and ISagaCompensatingEvent is a domain event on a stream of its own.
  private static readonly string[] _runEventInterfaces = [
    "global::Whizbang.Sagas.ISagaItemsDispatchedEvent",
    "global::Whizbang.Sagas.ISagaCompletedEvent",
    "global::Whizbang.Sagas.ISagaHookEvent",
    "global::Whizbang.Sagas.ISagaOutcomeEvent",
    "global::Whizbang.Sagas.ISagaCompletionStalledEvent",
    "global::Whizbang.Sagas.ISagaCompletionWatchdogTickEvent",
    "global::Whizbang.Sagas.ISagaContinuationRequestedEvent",
    "global::Whizbang.Sagas.ISagaStreamEvent",
  ];

  // The contracts that name an item, whose event may be stored on the item's own stream: never a run's, whatever else it is.
  private static readonly string[] _itemEventInterfaces = [
    "global::Whizbang.Sagas.ISagaItemEvent",
    "global::Whizbang.Sagas.ISagaResetEvent",
  ];

  // The arguments of the RunStreamEvent an event is registered as (#3359), or null when it is not a run's. An event that
  // opens a run is its own run stream type, a derived one of its own; any other says only that a stream is some run's,
  // because contracts do not say which saga an event several of them can store belongs to.
  private static string? _runStreamEvent(INamedTypeSymbol typeSymbol, string clrTypeName) {
    if (System.Array.Exists(_itemEventInterfaces, i => _implementsInterface(typeSymbol, i))) {
      return null;
    }
    var name = _literal(clrTypeName);
    if (_implementsInterface(typeSymbol, SAGA_INITIATED_EVENT)) {
      return $"{name}, {name}";
    }
    return System.Array.Exists(_runEventInterfaces, i => _implementsInterface(typeSymbol, i)) ? $"null, {name}" : null;
  }

  // A C# string literal of the value.
  private static string _literal(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

  private const string DEFAULT_ROUTING_ATTRIBUTE = "global::Whizbang.Core.Dispatch.DefaultRoutingAttribute";
  private const string DISPATCH_MODES = "global::Whizbang.Core.Dispatch.DispatchModes";

  // The message type's [DefaultRouting], found on the type or a base type (the attribute is inherited),
  // rendered as source: a named DispatchModes member when the value has one, otherwise a cast.
  private static string? _defaultRouting(INamedTypeSymbol typeSymbol) {
    for (var type = typeSymbol; type is not null; type = type.BaseType) {
      var attribute = type.GetAttributes().FirstOrDefault(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, DEFAULT_ROUTING_ATTRIBUTE));
      if (attribute?.ConstructorArguments.FirstOrDefault().Value is { } value) {
        var mode = System.Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        return mode switch {
          0 => $"{DISPATCH_MODES}.None",
          1 => $"{DISPATCH_MODES}.LocalDispatch",
          2 => $"{DISPATCH_MODES}.Outbox",
          3 => $"{DISPATCH_MODES}.Both",
          4 => $"{DISPATCH_MODES}.EventStoreOnly",
          5 => $"{DISPATCH_MODES}.Local",
          _ => $"({DISPATCH_MODES}){mode.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        };
      }
    }
    return null;
  }

  private static bool _implementsInterface(INamedTypeSymbol typeSymbol, string fullyQualifiedInterface)
    => typeSymbol.AllInterfaces.Any(i =>
      TypeNameUtilities.FullyQualified(i) == fullyQualifiedInterface);

  // ── Type-definition fingerprint (F-3) ────────────────────────────────────────────────────────────
  // Deterministic per-type content hashes stamped onto the catalog entry so the startup reconciler can
  // diff the code's current definition against wh_type_definitions and detect drift. Determinism is
  // load-bearing: identical definitions MUST hash identically across builds/machines, so every input is
  // canonically ordered and fully-qualified.

  /// <summary>
  /// Hash of the type's behavioral settings: its Sourced/Ephemeral mode + destruction/storage, and whether it is
  /// superseding (#2110). The superseding part is appended only for a superseding type, so every other type keeps the
  /// hash it had and drifts on no upgrade, while a type that becomes superseding registers a new definition.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#history-stored-before-the-declaration</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MessageTypeCatalogFingerprintTests.cs:SettingsHash_ChangesWhenATypeBecomesSuperseding_AndASourcedTypeKeepsItsHashAsync</tests>
  private static string _computeSettingsHash((string Destruction, string Storage)? ephemeral, bool isSuperseding) {
    var canonical = ephemeral is { } e
      ? $"ephemeral;destruction={e.Destruction};storage={e.Storage}"
      : "sourced";
    return _sha256Hex(isSuperseding ? canonical + ";superseding" : canonical);
  }

  /// <summary>
  /// Hash of the payload schema: a canonical, ORDERED signature of the type's serializable properties
  /// (name + fully-qualified declared type), ONE level deep. One level keeps it incremental-safe — the
  /// hash depends only on the type's own declaration, so a sibling type's internal change can't leave it
  /// stale — while still catching the common changes (property added / removed / renamed / retyped). Deep
  /// nested-DTO evolution is the job of explicit <c>[SchemaVersion]</c>.
  /// </summary>
  private static string _computeSchemaHash(INamedTypeSymbol type) {
    var props = _serializableProperties(type)
      .Select(p => p.Name + ":" + TypeNameUtilities.FullyQualified(p.Type))
      .OrderBy(s => s, System.StringComparer.Ordinal);
    return _sha256Hex("{" + string.Join(",", props) + "}");
  }

  /// <summary>
  /// Public instance properties with a public getter, across the type and its base types, deduped by name
  /// (derived wins). Excludes indexers and the compiler-generated record <c>EqualityContract</c>.
  /// </summary>
  private static IEnumerable<IPropertySymbol> _serializableProperties(INamedTypeSymbol type) {
    var seen = new HashSet<string>(System.StringComparer.Ordinal);
    for (INamedTypeSymbol? t = type; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType) {
      foreach (var member in t.GetMembers().OfType<IPropertySymbol>()) {
        if (_isSerializableProperty(member) && seen.Add(member.Name)) {
          yield return member;
        }
      }
    }
  }

  /// <summary>
  /// A public, non-static, non-indexer property with a public getter that is not the compiler-generated
  /// record <c>EqualityContract</c>.
  /// </summary>
  private static bool _isSerializableProperty(IPropertySymbol member) {
    if (member.IsStatic || member.IsIndexer) {
      return false;
    }
    if (member.DeclaredAccessibility != Accessibility.Public) {
      return false;
    }
    if (member.GetMethod is null || member.GetMethod.DeclaredAccessibility != Accessibility.Public) {
      return false;
    }
    return member.Name != "EqualityContract";
  }

  private static string _sha256Hex(string input) {
    using var sha = System.Security.Cryptography.SHA256.Create();
    var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));
    var sb = new StringBuilder(bytes.Length * 2);
    foreach (var b in bytes) {
      sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
    }
    return sb.ToString();
  }

  private static void _generateCatalog(
      SourceProductionContext context,
      string? compilationAssemblyName,
      ImmutableArray<MessageTypeCatalogEntryInfo> infos,
      ImmutableArray<PinnedFormerName> formerNames) {

    if (infos.IsEmpty) {
      return;
    }

    var assemblyName = compilationAssemblyName ?? "UnknownAssembly";
    var namespaceName = $"{assemblyName}.Generated";

    var formerByPinnedId = _indexFormerNamesByPinnedId(formerNames);

    var ordered = infos.OrderBy(i => i.TypeName, System.StringComparer.Ordinal).ToList();

    var source = new StringBuilder();
    source.AppendLine("// <auto-generated/>");
    source.AppendLine($"// Generated by MessageTypeCatalogGenerator at {Whizbang.Generators.Shared.Utilities.TemplateUtilities.DeterministicBuildStamp}");
    source.AppendLine("// DO NOT EDIT - Changes will be overwritten");
    source.AppendLine("#nullable enable");
    source.AppendLine();
    source.AppendLine("using System;");
    source.AppendLine("using System.Collections.Generic;");
    source.AppendLine("using Microsoft.Extensions.DependencyInjection;");
    source.AppendLine("using Whizbang.Core;");
    source.AppendLine();
    source.AppendLine($"namespace {namespaceName};");
    source.AppendLine();

    source.AppendLine("/// <summary>");
    source.AppendLine($"/// Auto-generated catalog of {ordered.Count} concrete IMessage / IPerspectiveFor&lt;&gt; type(s).");
    source.AppendLine("/// Provides zero-reflection enumeration for the type registry populator and rename tool.");
    source.AppendLine("/// </summary>");
    source.AppendLine("public sealed class GeneratedMessageTypeCatalog : IMessageTypeCatalog {");
    source.AppendLine();

    source.AppendLine("  private static readonly IReadOnlyList<MessageTypeCatalogEntry> _all = new MessageTypeCatalogEntry[] {");
    foreach (var info in ordered) {
      source.AppendLine(_buildCatalogEntryLine(info, formerByPinnedId));
    }
    source.AppendLine("  };");
    source.AppendLine();

    source.AppendLine("  /// <inheritdoc/>");
    source.AppendLine("  public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => _all;");
    source.AppendLine("}");
    source.AppendLine();

    source.AppendLine("/// <summary>");
    source.AppendLine("/// Module initializer that wires GeneratedMessageTypeCatalog into AddWhizbang().");
    source.AppendLine("/// </summary>");
    source.AppendLine("internal static class MessageTypeCatalogModuleInitializer {");
    source.AppendLine("  [global::System.Runtime.CompilerServices.ModuleInitializer]");
    source.AppendLine("  internal static void Initialize() {");
    // #2243: named by this assembly, so a host's catalog unions only its own service's
    source.AppendLine($"    ServiceRegistrationCallbacks.RegisterMessageTypeCatalog({CSharpStringLiteral.Of(assemblyName)}, static services =>");
    source.AppendLine("      services.AddSingleton<IMessageTypeCatalog, GeneratedMessageTypeCatalog>());");
    // Message-type [DefaultRouting], registered without DI so the cascade can read it without
    // reflection from any dispatcher, however it was built.
    foreach (var info in ordered.Where(i => i.DefaultRouting is not null)) {
      source.AppendLine($"    global::Whizbang.Core.Dispatch.MessageDefaultRouting.Register(typeof({info.TypeName}), {info.DefaultRouting});");
    }
    // [TerminalEvent] (WS-3 S4), registered without DI so every path that derives an event's flags stamps the
    // terminal bit without reflection, however its dispatcher or event store was built.
    foreach (var info in ordered.Where(i => i.IsTerminal)) {
      source.AppendLine($"    global::Whizbang.Core.Lifecycle.TerminalEvents.Register(typeof({info.TypeName}));");
    }
    // [StreamEndOfLife] (#1740), registered without DI so the lifecycle options start from it however they were built.
    foreach (var info in ordered.Where(i => i.StreamEndOfLife is not null)) {
      source.AppendLine($"    global::Whizbang.Core.Archival.StreamEndOfLifeDeclarations.Register(new global::Whizbang.Core.Archival.StreamEndOfLifeDeclaration({info.StreamEndOfLife}));");
    }
    // A run's events (#3359), registered without DI and without a closed claim: only the service that runs the saga has one.
    // An array, so the call compiles in any language version.
    var runEvents = ordered.Where(i => i.RunStreamEvent is not null).ToList();
    if (runEvents.Count > 0) {
      source.AppendLine("    global::Whizbang.Core.Archival.RunStreamDeclarations.RegisterEvents(new global::Whizbang.Core.Archival.RunStreamEvent[] {");
      foreach (var info in runEvents) {
        source.AppendLine($"      new global::Whizbang.Core.Archival.RunStreamEvent({info.RunStreamEvent}),");
      }
      source.AppendLine("    });");
    }
    // [Superseding] (#1729), with a generated accessor for its [SupersedingKey], so the flag and the key are stamped on
    // every path without reflection. A keyed type also registers its key member and [JsonPropertyName] (#2123), so a JSON
    // payload missing the key is read as no key rather than as the key type's default.
    foreach (var info in ordered.Where(i => i.IsSuperseding)) {
      var keyJsonName = info.SupersedingKeyJsonName is null
        ? "null"
        : Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(info.SupersedingKeyJsonName, quote: true);
      var registration = info.SupersedingKey is null
        ? "null"
        : $"static p => global::Whizbang.Core.Lifecycle.SupersedingEvents.KeyText((({info.TypeName})p).{info.SupersedingKey}), " +
          $"\"{info.SupersedingKey}\", {keyJsonName}";
      source.AppendLine(
        $"    global::Whizbang.Core.Lifecycle.SupersedingEvents.Register(typeof({info.TypeName}), {_withGroup(registration, info)});");
      // The layout its attribute names (#2435), by number, so a layout a later release adds needs no generator change. A
      // type that names none declares none, so its generated code stays as it was.
      if (info.SupersedingLayout != 0) {
        source.AppendLine(
          $"    global::Whizbang.Core.Lifecycle.SupersedingEvents.DeclareLayout(typeof({info.TypeName}), " +
          $"(global::Whizbang.Core.Lifecycle.SupersedeLayout){info.SupersedingLayout.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
      }
    }
    source.AppendLine("  }");
    source.AppendLine("}");

    context.AddSource("MessageTypeCatalog.g.cs", source.ToString());
  }

  /// <summary>
  /// The superseding registration's arguments with the type's group (#2124) appended, padding a keyless registration's
  /// key member and JSON name with null; unchanged for an ungrouped type, so its generated call stays as it was.
  /// </summary>
  private static string _withGroup(string registration, MessageTypeCatalogEntryInfo info) {
    if (info.SupersedingGroup is null) {
      return registration;
    }
    var group = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(info.SupersedingGroup, quote: true);
    return info.SupersedingKey is null ? $"null, null, null, {group}" : $"{registration}, {group}";
  }

  /// <summary>
  /// Pinned id to distinct former CLR type names, from the committed ledger.
  /// </summary>
  private static Dictionary<string, List<string>> _indexFormerNamesByPinnedId(ImmutableArray<PinnedFormerName> formerNames) {
    var formerByPinnedId = new Dictionary<string, List<string>>(System.StringComparer.OrdinalIgnoreCase);
    foreach (var pf in formerNames) {
      if (!formerByPinnedId.TryGetValue(pf.PinnedId, out var list)) {
        list = [];
        formerByPinnedId[pf.PinnedId] = list;
      }
      if (!list.Contains(pf.FormerClrTypeName)) {
        list.Add(pf.FormerClrTypeName);
      }
    }
    return formerByPinnedId;
  }

  private const string SNIPPETS_FILE = "MessageTypeCatalogSnippets.cs";

  // The snippets file, read once: every entry of every catalog takes several snippets from it.
  private static readonly System.Lazy<string> _snippets = new(() => TemplateUtilities.GetEmbeddedTemplate(
    typeof(MessageTypeCatalogGenerator).Assembly, SNIPPETS_FILE, "Whizbang.Generators.Templates.Snippets"));

  /// <summary>A snippet of <see cref="SNIPPETS_FILE"/>, its placeholder (<c>__VALUE__</c> unless named) replaced.</summary>
  private static string _snippet(string region, string value, string placeholder = "__VALUE__") =>
    TemplateUtilities.ExtractSnippetFrom(_snippets.Value, region, SNIPPETS_FILE).Trim().Replace(placeholder, value);

  private static string _number(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

  /// <summary>
  /// One <c>new(typeof(...), ...) { ... }</c> element of the generated catalog array, without the line break, from the
  /// <c>CATALOG_ENTRY</c> snippet and the <c>INIT_*</c> snippets of the parts the type declares.
  /// </summary>
  private static string _buildCatalogEntryLine(
      MessageTypeCatalogEntryInfo info,
      Dictionary<string, List<string>> formerByPinnedId) {
    var pinnedIdLiteral = info.PinnedId is null ? "null" : $"\"{info.PinnedId}\"";
    var initParts = new List<string>();
    if (info.PinnedId is not null &&
        formerByPinnedId.TryGetValue(info.PinnedId, out var formers) &&
        formers.Count > 0) {
      initParts.Add(_snippet("INIT_FORMER_NAMES", string.Join(", ", formers.Select(f => $"\"{f}\""))));
    }
    if (info.EphemeralDestruction is not null) {
      initParts.Add(_snippet("INIT_EPHEMERAL", info.EphemeralDestruction, "__DESTRUCTION__")
        .Replace("__STORAGE__", info.EphemeralStorage)
        .Replace("__REWIND_GRACE_SECONDS__", _number(info.EphemeralRewindGraceSeconds))
        .Replace("__TTL_SECONDS__", _number(info.EphemeralTtlSeconds)));
    }
    foreach (var (flag, set) in new[] {
      ("IsCollective", info.IsCollective), ("IsComposite", info.IsComposite), ("IsCompacted", info.IsCompacted),
      ("IsTerminal", info.IsTerminal), ("IsSuperseding", info.IsSuperseding),
    }) {
      if (set) {
        initParts.Add(_snippet("INIT_FLAG", flag, "__NAME__"));
      }
    }
    if (info.MaxPayloadBytes is { } maxPayloadBytes) {
      initParts.Add(_snippet("INIT_MAX_PAYLOAD_BYTES", _number(maxPayloadBytes)));
    }
    if (info.SequenceIntegrity is { } sequenceIntegrity) {
      initParts.Add(_snippet("INIT_SEQUENCE_INTEGRITY", sequenceIntegrity));
    }
    if (info.SequenceHoldMilliseconds > 0) {
      initParts.Add(_snippet("INIT_SEQUENCE_HOLD_MILLISECONDS", _number(info.SequenceHoldMilliseconds)));
    }
    // #1627: the receiver's gap wait for the type's missing predecessor.
    if (info.SequenceGapWaitMilliseconds > 0) {
      initParts.Add(_snippet("INIT_SEQUENCE_GAP_WAIT_MILLISECONDS", _number(info.SequenceGapWaitMilliseconds)));
    }
    if (info.DefaultRouting is { } defaultRouting) {
      initParts.Add(_snippet("INIT_DEFAULT_ROUTING", defaultRouting));
    }
    // Type-definition fingerprint (F-3): every entry carries its deterministic settings + schema hashes.
    // These two are always added, so initParts is never empty — the initializer is unconditional.
    initParts.Add(_snippet("INIT_SETTINGS_HASH", info.SettingsHash));
    initParts.Add(_snippet("INIT_SCHEMA_HASH", info.SchemaHash));
    return "    " + _snippet("CATALOG_ENTRY", info.TypeName, "__TYPE__")
      .Replace("__CLR_TYPE_NAME__", info.ClrTypeName)
      .Replace("__KIND__", info.Kind)
      .Replace("__PINNED_ID__", pinnedIdLiteral)
      .Replace("__INITIALIZER__", string.Join(", ", initParts));
  }
}

/// <summary>
/// Value type containing information about a discovered catalog entry.
/// Uses value equality for incremental generator caching.
/// </summary>
internal sealed record MessageTypeCatalogEntryInfo(
    string TypeName,
    string ClrTypeName,
    string Kind,
    string? PinnedId,
    string? EphemeralDestruction = null,
    string? EphemeralStorage = null,
    int EphemeralRewindGraceSeconds = -1,
    int EphemeralTtlSeconds = -1,
    string SettingsHash = "",
    string SchemaHash = "",
    bool IsCollective = false,
    bool IsComposite = false,
    bool IsCompacted = false,
    long? MaxPayloadBytes = null,
    string? SequenceIntegrity = null,
    int SequenceHoldMilliseconds = 0,
    int SequenceGapWaitMilliseconds = 0,
    string? DefaultRouting = null,
    bool IsTerminal = false,
    string? StreamEndOfLife = null,
    string? RunStreamEvent = null,
    bool IsSuperseding = false,
    string? SupersedingKey = null,
    string? SupersedingKeyJsonName = null,
    string? SupersedingGroup = null,
    int SupersedingLayout = 0
);
