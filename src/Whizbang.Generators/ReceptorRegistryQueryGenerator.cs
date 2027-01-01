// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Emits a static class <c>WhizbangReceptorRegistryQuery</c> that the receive boundary uses to
/// decide whether a message has any consumer registered in the compilation, and which lifecycle
/// stages have receptors. Compile-time-known via source generation. Zero runtime reflection in
/// the consumer code — the generated class is HashSet lookups against fully-qualified type-name strings.
/// </summary>
/// <remarks>
/// <para>Slice 1 of plans/pump-then-process.md. Independent of the existing
/// <see cref="ReceptorDiscoveryGenerator"/> + <see cref="PerspectiveDiscoveryGenerator"/> per the
/// "Multiple Independent Generators" pattern (cache isolation).</para>
///
/// <para>Three discovery pipelines feed into the generated lookup:</para>
/// <list type="bullet">
///   <item>Receptors with their lifecycle stages (from <c>[FireAt(LifecycleStage.X)]</c>) — gives both per-stage lookup and the inbox-handler set</item>
///   <item>Perspectives — gives event types that are consumed by projections even when no receptor is registered</item>
///   <item>Notification-tag attributes (<c>[NotificationTag]</c> / <c>[NotificationIdTag]</c>) — gives event types that drive UI tag notifications</item>
/// </list>
///
/// <para>The receive boundary uses <c>HasAnyConsumer(messageType)</c> to drop unsubscribed
/// messages immediately (no INSERT, no deserialize) and <c>HasReceptors(stage, messageType)</c>
/// to skip lifecycle deserialize when no receptors are registered for that stage+type.</para>
/// </remarks>
[Generator]
public class ReceptorRegistryQueryGenerator : IIncrementalGenerator {

  private const string IRECEPTOR_PREFIX = "global::Whizbang.Core.IReceptor";
  private const string ISYNCRECEPTOR_PREFIX = "global::Whizbang.Core.ISyncReceptor";
  private const string IPERSPECTIVE_PREFIX = "global::Whizbang.Core.Perspectives.IPerspectiveFor";
  private const string IPERSPECTIVE_WITH_ACTIONS_PREFIX = "global::Whizbang.Core.Perspectives.IPerspectiveWithActionsFor";

  // Stripped from fully qualified names before they go into the registry keys, which are
  // compared against names the runtime builds without the alias qualifier.
  private const string GLOBAL_PREFIX = "global::";
  private const string ICOMPOSITE_EVENT_INTERFACE = "global::Whizbang.Core.Minting.ICompositeEvent";
  private const string ICOLLECTIVE_EVENT_INTERFACE = "global::Whizbang.Core.Messaging.ICollectiveEvent";
  private const string IEVENT_INTERFACE = "global::Whizbang.Core.IEvent";
  private const string IMESSAGE_INTERFACE = "global::Whizbang.Core.IMessage";
  // Closes one emitted array property of the contribution initializer.
  private const string CLOSE_ARRAY_PROPERTY = "      },";
  private const string NOTIFICATION_TAG_ATTRIBUTE = "Whizbang.Core.NotificationTagAttribute";
  private const string NOTIFICATION_ID_TAG_ATTRIBUTE = "Whizbang.Core.NotificationIdTagAttribute";

  /// <summary>The lifecycle stages we expose lookups for. Mirror of <c>Whizbang.Core.Messaging.LifecycleStage</c> values
  /// that the receive boundary cares about (PreInbox + PostInbox).</summary>
  private static readonly string[] _exposedStages = [
    "PreInboxDetached",
    "PreInboxInline",
    "PostInboxDetached",
    "PostInboxInline",
  ];

  /// <summary>
  /// Syntax predicate: admits a class with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <summary>
  /// Syntax predicate: admits a class or record declaration with at least one attribute.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsAttributedClassOrRecordCandidate(SyntaxNode node) =>
      (node is ClassDeclarationSyntax c && c.AttributeLists.Any()) || (node is RecordDeclarationSyntax r && r.AttributeLists.Any());

  /// <summary>
  /// Syntax predicate: admits a method declaration with at least one attribute, the shape a [CollectiveApplyFor]
  /// handler has (#2145). It is the collective generator's own predicate, so both bind the same methods.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsAttributedMethodCandidate(SyntaxNode node) =>
      CollectiveApplyDiscoveryGenerator.IsAttributedMethodCandidate(node);

  /// <summary>
  /// Syntax predicate: admits a class or record with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassOrRecordWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 } || node is RecordDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var receptors = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractReceptorEntry(ctx, ct)
    ).Where(static info => info is not null);

    var perspectives = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractPerspectiveEntry(ctx, ct)
    ).Where(static info => info is not null);

    var taggedTypes = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsAttributedClassOrRecordCandidate(node),
        transform: static (ctx, ct) => _extractTaggedMessageEntry(ctx, ct)
    ).Where(static name => name is not null);

    // Composite events are consumed by the dispatch-time fan-out seam (no receptor / perspective /
    // tag needed). They must register as consumers so the receive-boundary drop-gate keeps them
    // alive long enough to fan out. See plans/composite-events-turnkey.md, Phase A.
    var compositeTypes = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassOrRecordWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractCompositeEntry(ctx, ct)
    ).Where(static name => name is not null);

    // Collective events are consumed by the perspective worker's __collective__ sink (via a
    // [CollectiveApplyFor] handler), not by a receptor or perspective. Like composites, they must register
    // as consumers so the inbox/receive drop-gate keeps them alive long enough to be stored and routed to
    // the sink (migration 061). Without this the inbox row is discarded ("no consumer registered") before
    // storage and the collective apply never runs.
    var collectiveTypes = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassOrRecordWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractCollectiveEntry(ctx, ct)
    ).Where(static name => name is not null);

    // #2145: the collective event types a [CollectiveApplyFor] handler applies, as distinct from the collective types
    // merely consumed above. The store gates its __collective__ rows on this list, so it is bound by the same shape the
    // collective generator binds (CollectiveApplyShape): a method that generator rejects handles nothing.
    var handledCollectiveTypes = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsAttributedMethodCandidate(node),
        transform: static (ctx, ct) => _extractHandledCollectiveType(ctx, ct)
    ).Where(static name => name is not null);

    var combined = receptors.Collect()
      .Combine(perspectives.Collect())
      .Combine(taggedTypes.Collect())
      .Combine(compositeTypes.Collect())
      .Combine(collectiveTypes.Collect())
      .Combine(handledCollectiveTypes.Collect())
      .Combine(context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName));

    context.RegisterSourceOutput(combined, static (ctx, all) => {
      var (((((receptorEntries, perspectiveEntries), taggedEntries), compositeEntries), collectiveEntries), handledCollectiveEntries) = all.Left;
      _emitRegistryQuery(ctx, new RegistryQuerySources(
        receptorEntries, perspectiveEntries, taggedEntries, compositeEntries, collectiveEntries, handledCollectiveEntries, all.Right));
    });
  }

  // ===== Discovery: receptors =====

  /// <summary>
  /// One entry per (receptor class × stage) — so a receptor with two FireAt attributes produces
  /// two entries. Receptors with no FireAt fall back to ImmediateDetached (which we don't expose
  /// in the gate; it's not Pre/PostInbox), but we still record them as inbox handlers.
  /// ContractNamespace (lowercase-invariant CLR namespace) and Kind (MessageKind member name,
  /// mirroring MessageKindDetector's priority rules) feed the HandledMessages enumeration
  /// (topology arc phase 3). Written holds the wire form of every message the class's receptors
  /// return, from every receptor interface it implements (#2900).
  /// </summary>
  private sealed record ReceptorRegistryEntry(
      ConsumedTypeEntry Message,
      EquatableArray<string> Stages,
      bool IsInboxHandler,
      string ContractNamespace,
      string Kind,
      EquatableArray<string> Written
  ) {
    public string MessageType => Message.Name;
  }

  /// <summary>
  /// One consumed type in the two forms the registry needs (#2058): the C# display name the receive boundary's
  /// predicate keys on, and the assembly-qualified wire form the enumeration carries, with whether it is an event.
  /// </summary>
  private sealed record ConsumedTypeEntry(string Name, string WireType, bool IsEvent);

  private static ConsumedTypeEntry _consumedType(ITypeSymbol symbol) => new(
    TypeNameUtilities.FullyQualified(symbol).Replace(GLOBAL_PREFIX, ""),
    TypeNameUtilities.FormatTypeNameForRuntime(symbol),
    symbol.AllInterfaces.Any(i => TypeNameUtilities.FullyQualified(i) == IEVENT_INTERFACE));

  private static ReceptorRegistryEntry? _extractReceptorEntry(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken ct) {
    var classDeclaration = (ClassDeclarationSyntax)context.Node;
    if (context.SemanticModel.GetDeclaredSymbol(classDeclaration, ct) is not INamedTypeSymbol classSymbol || classSymbol.IsAbstract) {
      return null;
    }

    var receptorInterface = classSymbol.AllInterfaces.FirstOrDefault(i => {
      var s = TypeNameUtilities.FullyQualified(i.OriginalDefinition);
      return s.StartsWith(IRECEPTOR_PREFIX, System.StringComparison.Ordinal)
          || s.StartsWith(ISYNCRECEPTOR_PREFIX, System.StringComparison.Ordinal);
    });
    if (receptorInterface is null || receptorInterface.TypeArguments.Length == 0) {
      return null;
    }

    var messageTypeSymbol = receptorInterface.TypeArguments[0];
    // Classification is shared with the ownership analyzer (WHIZ151) via
    // CompileTimeMessageClassification — one mirror, no drift.
    var contractNamespace = CompileTimeMessageClassification.ContractNamespaceOf(messageTypeSymbol);
    var kind = CompileTimeMessageClassification.DetectMessageKind(messageTypeSymbol);

    var stages = CompileTimeMessageClassification.FireAtStagesOf(classSymbol);
    var isInboxHandler = CompileTimeMessageClassification.IsInboxHandler(stages);

    return new ReceptorRegistryEntry(
      _consumedType(messageTypeSymbol), [.. stages], isInboxHandler, contractNamespace, kind, [.. _writtenTypes(classSymbol)]);
  }

  /// <summary>
  /// The wire form of every concrete command or event the class's receptors return (#2900), unwrapped the way the
  /// cascade unwraps a response (<see cref="ReceptorResponseShape"/>). An abstract type or an interface names no concrete
  /// message, so it is left out.
  /// </summary>
  private static IEnumerable<string> _writtenTypes(INamedTypeSymbol receptor) =>
    receptor.AllInterfaces
      .Where(ReceptorResponseShape.IsResponseReceptor)
      .SelectMany(response => ReceptorResponseShape.Messages(response.TypeArguments[1], _isMessage))
      .Where(static message => !message.IsAbstract)
      .Select(TypeNameUtilities.FormatTypeNameForRuntime);

  private static bool _isMessage(INamedTypeSymbol type) =>
    type.AllInterfaces.Any(i => TypeNameUtilities.FullyQualified(i) == IMESSAGE_INTERFACE);

  // ===== Discovery: perspectives =====

  /// <summary>One entry per (perspective × event type). Perspectives consume events even when
  /// no receptor is registered for that type.</summary>
  private sealed record PerspectiveRegistryEntry(ConsumedTypeEntry Event);

  private static EquatableArray<PerspectiveRegistryEntry>? _extractPerspectiveEntry(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken ct) {
    var classDeclaration = (ClassDeclarationSyntax)context.Node;
    if (context.SemanticModel.GetDeclaredSymbol(classDeclaration, ct) is not INamedTypeSymbol classSymbol || classSymbol.IsAbstract) {
      return null;
    }

    var entries = ImmutableArray.CreateBuilder<PerspectiveRegistryEntry>();
    foreach (var iface in classSymbol.AllInterfaces) {
      var prefix = TypeNameUtilities.FullyQualified(iface.OriginalDefinition);
      if (!prefix.StartsWith(IPERSPECTIVE_PREFIX, System.StringComparison.Ordinal)
          && !prefix.StartsWith(IPERSPECTIVE_WITH_ACTIONS_PREFIX, System.StringComparison.Ordinal)) {
        continue;
      }
      // IPerspectiveFor<TModel, TEvent1, TEvent2, ...> — first type arg is the model, rest are events
      for (var i = 1; i < iface.TypeArguments.Length; i++) {
        entries.Add(new PerspectiveRegistryEntry(_consumedType(iface.TypeArguments[i])));
      }
    }
    return entries.Count == 0 ? null : entries.ToArray();
  }

  // ===== Discovery: tagged messages =====

  /// <summary>
  /// Type names of message types decorated with [NotificationTag] or [NotificationIdTag].
  /// These have a downstream consumer (the SignalR tagged-notification dispatcher) even without
  /// a receptor or perspective.
  /// </summary>
  private static ConsumedTypeEntry? _extractTaggedMessageEntry(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken ct) {
    var typeDecl = context.Node;
    if (context.SemanticModel.GetDeclaredSymbol(typeDecl, ct) is not INamedTypeSymbol symbol || symbol.IsAbstract) {
      return null;
    }
    var hasTag = symbol.GetAttributes().Any(a =>
      TypeNameUtilities.IsNamed(a.AttributeClass, NOTIFICATION_TAG_ATTRIBUTE)
      || TypeNameUtilities.IsNamed(a.AttributeClass, NOTIFICATION_ID_TAG_ATTRIBUTE));
    if (!hasTag) {
      return null;
    }
    return _consumedType(symbol);
  }

  // ===== Discovery: composite events =====

  /// <summary>
  /// Type names of concrete (non-abstract) message types implementing <c>ICompositeEvent</c>.
  /// A composite is consumed by the dispatch-time fan-out seam — it has no receptor / perspective /
  /// tag of its own, so without this it would be dropped at the receive-boundary drop-gate before
  /// it could fan out. The abstract <c>CompositeEventBase</c> itself is skipped (never dispatched).
  /// </summary>
  private static ConsumedTypeEntry? _extractCompositeEntry(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken ct) {
    var typeDecl = context.Node;
    if (context.SemanticModel.GetDeclaredSymbol(typeDecl, ct) is not INamedTypeSymbol symbol || symbol.IsAbstract) {
      return null;
    }
    var implementsComposite = symbol.AllInterfaces.Any(i =>
      TypeNameUtilities.FullyQualified(i) == ICOMPOSITE_EVENT_INTERFACE);
    if (!implementsComposite) {
      return null;
    }
    return _consumedType(symbol);
  }

  // ===== Discovery: collective events =====

  /// <summary>
  /// Type names of concrete (non-abstract) message types implementing <c>ICollectiveEvent</c>.
  /// A collective event is consumed by the perspective worker's <c>__collective__</c> sink (a
  /// <c>[CollectiveApplyFor]</c> handler), not a receptor or perspective — so without this it would be
  /// dropped at the inbox/receive drop-gate before it could be stored and routed (migration 061). The
  /// abstract <c>CollectiveEventBase</c> itself is skipped (never dispatched).
  /// </summary>
  private static ConsumedTypeEntry? _extractCollectiveEntry(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken ct) {
    var typeDecl = context.Node;
    if (context.SemanticModel.GetDeclaredSymbol(typeDecl, ct) is not INamedTypeSymbol symbol || symbol.IsAbstract) {
      return null;
    }
    var implementsCollective = symbol.AllInterfaces.Any(i =>
      TypeNameUtilities.FullyQualified(i) == ICOLLECTIVE_EVENT_INTERFACE);
    if (!implementsCollective) {
      return null;
    }
    return _consumedType(symbol);
  }

  // ===== Discovery: handled collective events =====

  /// <summary>
  /// The wire form of the collective event a <c>[CollectiveApplyFor]</c> method applies (#2145), or null for a method
  /// that is not a collective handler the framework binds.
  /// </summary>
  private static string? _extractHandledCollectiveType(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken ct) {
    var methodDecl = (MethodDeclarationSyntax)context.Node;
    if (context.SemanticModel.GetDeclaredSymbol(methodDecl, ct) is not IMethodSymbol method
        || CollectiveApplyShape.Attribute(method) is null
        || CollectiveApplyShape.BoundModel(method) is null) {
      return null;
    }
    return TypeNameUtilities.FormatTypeNameForRuntime(method.Parameters[0].Type);
  }

  // ===== Emission =====

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Generator emission walks every (receptor, perspective) pair and renders the routing branches inline; splitting would require building intermediate models for each branch shape, which costs incremental-cache parity.")]
  private static void _emitRegistryQuery(SourceProductionContext context, RegistryQuerySources sources) {
    var (receptors, perspectives, taggedTypes, compositeTypes, collectiveTypes, handledCollectiveTypes, assemblyName) = sources;

    // The wire form of every consumed type, keyed by the display name the predicate sets hold (#2058).
    var consumed = new System.Collections.Generic.Dictionary<string, ConsumedTypeEntry>(System.StringComparer.Ordinal);

    // Per-stage type sets (Pre/PostInbox only — those are what the receive boundary gates on)
    var stageTypes = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.HashSet<string>>(System.StringComparer.Ordinal);
    foreach (var stage in _exposedStages) {
      stageTypes[stage] = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
    }

    var inboxHandlerTypes = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);

    // Handled-message enumeration (topology arc phase 3): every receptor's message type with
    // its contract namespace + compile-time-detected kind, deduplicated by type name.
    var handledMessages = new System.Collections.Generic.SortedDictionary<string, (string ContractNamespace, string Kind)>(System.StringComparer.Ordinal);

    // Every receptor message type goes here regardless of which stage(s) it fires at.
    // Critical for HasAnyConsumer correctness: a receptor [FireAt(PostAllPerspectivesDetached)]
    // would otherwise be missed by anyConsumerTypes (since PostAllPerspectives is NOT an
    // exposed stage AND a FireAt receptor is not an inbox handler), causing the slice 3
    // drop-gate to silently drop messages whose only consumer is at that stage.
    var allReceptorMessageTypes = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);

    // #2900: what this assembly's receptors write, in the wire form, for the author registry.
    var writtenTypes = new System.Collections.Generic.SortedSet<string>(System.StringComparer.Ordinal);

    foreach (var entry in receptors) {
      if (entry is null) {
        continue;
      }
      allReceptorMessageTypes.Add(entry.MessageType);
      consumed[entry.MessageType] = entry.Message;
      writtenTypes.UnionWith(entry.Written);
      foreach (var stage in entry.Stages) {
        if (stageTypes.TryGetValue(stage, out var set)) {
          set.Add(entry.MessageType);
        }
      }
      if (entry.IsInboxHandler) {
        inboxHandlerTypes.Add(entry.MessageType);
      }
      if (!handledMessages.ContainsKey(entry.MessageType)) {
        handledMessages[entry.MessageType] = (entry.ContractNamespace, entry.Kind);
      }
    }

    // Default-stage void receptors (no [FireAt]) fire at PostInboxDetached/PostInboxInline
    // when messages arrive via transport. Register them in the per-stage lookup so the
    // InboxDispatchWorker gate (HasReceptors check) doesn't skip their invocation.
    stageTypes["PostInboxDetached"].UnionWith(inboxHandlerTypes);
    stageTypes["PostInboxInline"].UnionWith(inboxHandlerTypes);

    var anyConsumerTypes = new System.Collections.Generic.HashSet<string>(inboxHandlerTypes, System.StringComparer.Ordinal);
    anyConsumerTypes.UnionWith(allReceptorMessageTypes);
    foreach (var set in stageTypes.Values) {
      anyConsumerTypes.UnionWith(set);
    }
    foreach (var perspectiveEntries in perspectives) {
      if (perspectiveEntries is null) {
        continue;
      }
      foreach (var p in perspectiveEntries) {
        anyConsumerTypes.Add(p.Event.Name);
        consumed[p.Event.Name] = p.Event;
      }
    }
    foreach (var other in taggedTypes.Concat(compositeTypes).Concat(collectiveTypes)) {
      if (other is not null) {
        anyConsumerTypes.Add(other.Name);
        consumed[other.Name] = other;
      }
    }

    var sb = new StringBuilder();
    sb.AppendLine("// <auto-generated/>");
    sb.AppendLine("// Generated by Whizbang.Generators.ReceptorRegistryQueryGenerator");
    sb.AppendLine("// DO NOT EDIT - regenerated each build.");
    sb.AppendLine("#nullable enable");
    sb.AppendLine();
    sb.AppendLine("using System.Collections.Generic;");
    sb.AppendLine("using System.Runtime.CompilerServices;");
    sb.AppendLine("using Whizbang.Core.Messaging;");
    sb.AppendLine("using Whizbang.Core.Registry;");
    sb.AppendLine();
    sb.AppendLine("namespace Whizbang.Core.Generated;");
    sb.AppendLine();
    sb.AppendLine("/// <summary>");
    sb.AppendLine("/// Per-assembly registration of receptor / lifecycle-stage / handler / consumer info");
    sb.AppendLine("/// into the shared <see cref=\"AssemblyRegistry{T}\"/> of");
    sb.AppendLine("/// <see cref=\"ReceptorRegistryContribution\"/>. Runs at assembly load time via");
    sb.AppendLine("/// <see cref=\"ModuleInitializerAttribute\"/>. The aggregating");
    sb.AppendLine("/// <see cref=\"WhizbangReceptorRegistryQuery\"/> static reads the merged set across");
    sb.AppendLine("/// every loaded assembly.");
    sb.AppendLine("/// </summary>");
    sb.AppendLine("/// <remarks>");
    sb.AppendLine("/// Originally the generator emitted a duplicate <c>WhizbangReceptorRegistryQuery</c>");
    sb.AppendLine("/// static class with HashSets baked into every consuming assembly. Whizbang.Core's");
    sb.AppendLine("/// in-Core adapter bound at compile time to Whizbang.Core's empty copy — silently");
    sb.AppendLine("/// dropped every message at the receive-boundary drop-gate in production. Now uses");
    sb.AppendLine("/// the same <c>AssemblyRegistry&lt;T&gt;</c> primitive as <c>AutoPopulatePopulatorRegistry</c>,");
    sb.AppendLine("/// <c>JsonContextRegistry</c>, and <c>WhizbangIdProviderRegistry</c>.");
    sb.AppendLine("/// </remarks>");
    sb.AppendLine("internal static class WhizbangReceptorRegistryQueryRegistration {");
    sb.AppendLine("#pragma warning disable CA2255");
    sb.AppendLine("  [ModuleInitializer]");
    sb.AppendLine("#pragma warning restore CA2255");
    sb.AppendLine("  internal static void Register() {");
    sb.AppendLine();
    sb.AppendLine("    var stageTypes = new Dictionary<LifecycleStage, IReadOnlyCollection<string>>();");
    foreach (var stage in _exposedStages) {
      sb.AppendLine($"    stageTypes[LifecycleStage.{stage}] = new string[] {{");
      foreach (var type in stageTypes[stage].OrderBy(s => s, System.StringComparer.Ordinal)) {
        sb.AppendLine($"      \"{type}\",");
      }
      sb.AppendLine("    };");
    }
    sb.AppendLine();
    sb.AppendLine("    var contribution = new ReceptorRegistryContribution {");
    // #2243: named by this assembly, so a host's query counts only its own service's receptors
    if (assemblyName is not null) {
      sb.AppendLine($"      AssemblyName = {ServiceAssemblyFactsGenerator.Literal(assemblyName)},");
    }
    sb.AppendLine("      AnyConsumerTypes = new string[] {");
    foreach (var type in anyConsumerTypes.OrderBy(s => s, System.StringComparer.Ordinal)) {
      sb.AppendLine($"        \"{type}\",");
    }
    sb.AppendLine(CLOSE_ARRAY_PROPERTY);
    sb.AppendLine("      InboxHandlerTypes = new string[] {");
    foreach (var type in inboxHandlerTypes.OrderBy(s => s, System.StringComparer.Ordinal)) {
      sb.AppendLine($"        \"{type}\",");
    }
    sb.AppendLine(CLOSE_ARRAY_PROPERTY);
    sb.AppendLine("      StageTypes = stageTypes,");
    // ConsumedMessages: the list form of AnyConsumerTypes, one entry per name, in the same order (#2058).
    sb.AppendLine("      ConsumedMessages = new global::Whizbang.Core.Messaging.ConsumedMessageInfo[] {");
    foreach (var type in anyConsumerTypes.OrderBy(s => s, System.StringComparer.Ordinal)) {
      var entry = consumed[type];
      sb.AppendLine($"        new global::Whizbang.Core.Messaging.ConsumedMessageInfo(\"{entry.WireType}\", {(entry.IsEvent ? "true" : "false")}),");
    }
    sb.AppendLine(CLOSE_ARRAY_PROPERTY);
    // HandledMessages: fully-qualified type references so consumer types named
    // HandledMessageInfo / MessageKind can never collide with the emitted code.
    sb.AppendLine("      HandledMessages = new global::Whizbang.Core.Messaging.HandledMessageInfo[] {");
    foreach (var kvp in handledMessages) {
      sb.AppendLine($"        new global::Whizbang.Core.Messaging.HandledMessageInfo(\"{kvp.Key}\", \"{kvp.Value.ContractNamespace}\", global::Whizbang.Core.Routing.MessageKind.{kvp.Value.Kind}),");
    }
    sb.AppendLine(CLOSE_ARRAY_PROPERTY);
    // HandledCollectiveEventTypes (#2145): always emitted, so an empty list says "no handler here" and only a
    // contribution an older generator built reads as unknown.
    sb.AppendLine("      HandledCollectiveEventTypes = new string[] {");
    foreach (var type in handledCollectiveTypes.OfType<string>().Distinct(System.StringComparer.Ordinal).OrderBy(s => s, System.StringComparer.Ordinal)) {
      sb.AppendLine($"        \"{type}\",");
    }
    sb.AppendLine(CLOSE_ARRAY_PROPERTY);
    // WrittenMessageTypes (#2900): always emitted, so an empty list says "writes nothing here" and only a contribution
    // an older generator built reads as unknown.
    sb.AppendLine("      WrittenMessageTypes = new string[] {");
    foreach (var type in writtenTypes) {
      sb.AppendLine($"        \"{type}\",");
    }
    sb.AppendLine(CLOSE_ARRAY_PROPERTY);
    sb.AppendLine("    };");
    sb.AppendLine();
    sb.AppendLine("    AssemblyRegistry<ReceptorRegistryContribution>.Register(contribution);");
    sb.AppendLine("  }");
    sb.AppendLine("}");

    context.AddSource("WhizbangReceptorRegistryQueryRegistration.g.cs", sb.ToString());
  }

  /// <summary>Everything the receptor registry query is emitted from: one compilation's discovered entries and its name.</summary>
  /// <param name="Receptors">The receptors.</param>
  /// <param name="Perspectives">Each perspective's handled events.</param>
  /// <param name="TaggedTypes">Tagged message types consumed.</param>
  /// <param name="CompositeTypes">Composite types consumed.</param>
  /// <param name="CollectiveTypes">Collective types consumed.</param>
  /// <param name="HandledCollectiveTypes">Collective event types a handler applies (#2145).</param>
  /// <param name="AssemblyName">The compilation's assembly name, which names the contribution (#2243).</param>
  private sealed record RegistryQuerySources(
      ImmutableArray<ReceptorRegistryEntry?> Receptors,
      ImmutableArray<EquatableArray<PerspectiveRegistryEntry>?> Perspectives,
      ImmutableArray<ConsumedTypeEntry?> TaggedTypes,
      ImmutableArray<ConsumedTypeEntry?> CompositeTypes,
      ImmutableArray<ConsumedTypeEntry?> CollectiveTypes,
      ImmutableArray<string?> HandledCollectiveTypes,
      string? AssemblyName);
}
