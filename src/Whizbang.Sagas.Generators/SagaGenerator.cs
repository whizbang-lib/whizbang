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
using Microsoft.CodeAnalysis.Text;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Sagas.Generators;

/// <summary>
/// Incremental source generator for <c>[Saga&lt;TBase&gt;("Name")]</c> and
/// <c>[Saga("Name")]</c>. Discovers partial classes carrying the
/// attribute and emits nine nested event classes, a typed
/// <c>Service</c> subclass of <c>BaseSagaService</c>, and a
/// <c>Add{SagaName}Saga</c> extension method.
/// </summary>
[Generator]
public sealed class SagaGenerator : IIncrementalGenerator {
  private const string CONTINUES_WITH_ATTRIBUTE = "Whizbang.Sagas.ContinuesWithAttribute";
  private const string SIGNALS_OUTCOME_ATTRIBUTE = "Whizbang.Sagas.SignalsOutcomeAttribute";
  private const int OUTCOME_COMMIT = 1;     // SagaOutcome.Commit
  private const int OUTCOME_ROLLBACK = 2;   // SagaOutcome.Rollback
  private const int PROGRESS_ARCHIVE = 1;   // SagaProgressDisposition.Archive

  // Members every generated saga state carries. They are emitted by each of the state
  // shapes below, so each declaration lives here once and the shapes agree by construction.
  private const string SAGA_NAME_PROPERTY_PREFIX = "    public string SagaName { get; set; } = \"";
  private const string ENTITY_ID_PROPERTY = "    public global::System.Guid EntityId { get; set; }";
  // Every generated event is stored on the saga's own stream, keyed by the saga id, like the watchdog tick,
  // the abandonment and the continuation request (#1000). The entity id rides along for filtering.
  private const string SAGA_ID_PROPERTY = "    [global::Whizbang.Core.StreamId] public global::System.Guid SagaId { get; set; }";
  // The same, for an event base that declares a [StreamId] of its own: the saga's stream replaces it, on purpose, so the
  // perspective generators in a project that references these events read one stream id rather than two (#2763).
  private const string SAGA_ID_OVERRIDE_PROPERTY = "    [global::Whizbang.Core.StreamId(Override = true)] public global::System.Guid SagaId { get; set; }";
  private const string STREAM_ID_ATTRIBUTE = "Whizbang.Core.StreamIdAttribute";
  private const string STREAM_EVENT_INTERFACE = ", global::Whizbang.Sagas.ISagaStreamEvent {";
  private const string ITEM_IDENTIFIER_PROPERTY = "    public string ItemIdentifier { get; set; } = \"\";";
  private const string DISPLAY_NAME_PROPERTY = "    public string? DisplayName { get; set; }";


  // SagaAttribute and SagaAttribute<TEventBase> live in
  // Whizbang.Sagas.Contracts as regular runtime types — not emitted via
  // post-init source. dotnet format and other tools that don't fully
  // execute generators see them like any other declared attribute,
  // which keeps the build-then-verify-format pipeline clean.

  /// <summary>
  /// WHIZ038: a saga that declares no abandon timeframe, or one that is not a positive duration. An error from the
  /// start, with no default: how long a run may go without an outcome is a property of the domain.
  /// </summary>
  /// <docs>operations/diagnostics/whiz038</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaGeneratorAbandonAfterTests.cs:Generator_SagaWithoutAbandonAfter_ReportsTheErrorAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaGeneratorAbandonAfterTests.cs:Generator_AbandonAfterNotADuration_ReportsTheErrorAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaGeneratorAbandonAfterTests.cs:Generator_AbandonAfterZeroOrNegative_ReportsTheErrorAsync</tests>
  private static readonly DiagnosticDescriptor _whiz038NoAbandonTimeframe = new(
    id: "WHIZ038",
    title: "Saga declares no abandon timeframe",
    messageFormat: "Saga '{0}' {1}",
    category: "Whizbang.Sagas",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "Every saga declares how long a run may go without an outcome before it is abandoned and rolled back, as AbandonAfter on its [Saga] attribute, in the invariant TimeSpan form d.hh:mm:ss. There is no default.",
    helpLinkUri: "https://whizbang-lib.github.io/docs/operations/diagnostics/whiz038");

  /// <summary>The three things WHIZ038 says, after the saga's name.</summary>
  internal const string ABANDON_AFTER_MISSING =
    "must declare AbandonAfter: how long a run may go without an outcome before it is abandoned and rolled back (for example AbandonAfter = \"1.00:00:00\" for one day)";
  internal const string ABANDON_AFTER_NOT_A_DURATION = "AbandonAfter '{0}' is not a duration in the form d.hh:mm:ss";
  internal const string ABANDON_AFTER_NOT_POSITIVE = "AbandonAfter must be greater than zero";

  private static readonly DiagnosticDescriptor _wsaga004NotPartial = new(
    id: "WSAGA004",
    title: "[Saga] type must be partial",
    messageFormat: "The [Saga]-marked type '{0}' must be declared 'partial' so the generator can emit nested event classes into it",
    category: "Whizbang.Sagas",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true);

  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var sagaDecls = context.SyntaxProvider
      .ForAttributeWithMetadataName(
        "Whizbang.Sagas.SagaAttribute",
        predicate: static (node, _) => node is ClassDeclarationSyntax,
        transform: static (ctx, _) => _extractSagaInfo(ctx, hasTypeArg: false))
      .Where(static info => info is not null)
      .Select(static (info, _) => info!);

    var genericDecls = context.SyntaxProvider
      .ForAttributeWithMetadataName(
        "Whizbang.Sagas.SagaAttribute`1",
        predicate: static (node, _) => node is ClassDeclarationSyntax,
        transform: static (ctx, _) => _extractSagaInfo(ctx, hasTypeArg: true))
      .Where(static info => info is not null)
      .Select(static (info, _) => info!);

    var allDecls = sagaDecls.Collect().Combine(genericDecls.Collect());

    context.RegisterSourceOutput(allDecls, (spc, tuple) => {
      var (plain, generic) = tuple;
      foreach (var info in plain) {
        _emit(spc, info);
      }
      foreach (var info in generic) {
        _emit(spc, info);
      }
    });
  }

  private static SagaInfo? _extractSagaInfo(GeneratorAttributeSyntaxContext ctx, bool hasTypeArg) {
    // The predicate admits class declarations only, and ForAttributeWithMetadataName yields a context only for a
    // target that carries at least one matching attribute.
    var typeSymbol = (INamedTypeSymbol)ctx.TargetSymbol;
    var classDecl = (ClassDeclarationSyntax)ctx.TargetNode;
    var isPartial = classDecl.Modifiers.Any(m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword));
    var attrData = ctx.Attributes[0];

    // A [Saga] with no name, or a blank one, is the attribute's own error; nothing is generated for it.
    if (attrData.ConstructorArguments.FirstOrDefault().Value is not string sagaName || string.IsNullOrWhiteSpace(sagaName)) {
      return null;
    }

    var includeHooks = _namedArgument(attrData, "IncludeHooks") is not false;
    var generateService = _namedArgument(attrData, "GenerateService") is not false;
    var abandonAfter = _namedArgument(attrData, "AbandonAfter") as string;
    // The enum's underlying value; Delete (0), the default, needs no registration.
    var progress = _namedArgument(attrData, "Progress") as int? ?? 0;

    string eventBaseFullName = "global::Whizbang.Sagas.SagaEventBase";
    var eventBaseHasStreamId = false;
    if (hasTypeArg && attrData.AttributeClass!.TypeArguments[0] is INamedTypeSymbol baseSymbol) {
      eventBaseFullName = TypeNameUtilities.FullyQualified(baseSymbol);
      eventBaseHasStreamId = _declaresStreamId(baseSymbol);
    }

    return new SagaInfo(
      @namespace: TypeNameUtilities.NamespaceOf(typeSymbol).IsGlobalNamespace ? null : TypeNameUtilities.Display(TypeNameUtilities.NamespaceOf(typeSymbol)),
      className: TypeNameUtilities.SimpleName(typeSymbol),
      sagaName: sagaName,
      eventBaseFullName: eventBaseFullName,
      options: new SagaEmitOptions(includeHooks, generateService, isPartial, _readOutcomeDeclaration(typeSymbol)),
      location: classDecl.Identifier.GetLocation(),
      continuations: _readContinuations(typeSymbol)) {
      AbandonAfter = _parseAbandonAfter(abandonAfter),
      Progress = progress,
      AttributeLocation = attrData.ApplicationSyntaxReference!.GetSyntax().GetLocation(),
      EventBaseHasStreamId = eventBaseHasStreamId,
    };
  }

  /// <summary>
  /// Whether <paramref name="eventBase"/> or a type it derives from declares a <c>[StreamId]</c>, on a property or a
  /// constructor parameter: one the generated <c>SagaId</c> replaces (#2763).
  /// </summary>
  private static bool _declaresStreamId(INamedTypeSymbol eventBase) {
    for (var level = eventBase; level is not null && level.SpecialType != SpecialType.System_Object; level = level.BaseType) {
      var members = level.GetMembers().OfType<IPropertySymbol>().Cast<ISymbol>()
        .Concat(level.InstanceConstructors.SelectMany(static c => c.Parameters));
      if (members.Any(static m => m.GetAttributes().Any(static a => TypeNameUtilities.IsNamed(a.AttributeClass, STREAM_ID_ATTRIBUTE)))) {
        return true;
      }
    }
    return false;
  }

  /// <summary>The <c>SagaId</c> every event declares: an override of the event base's own stream id when it has one.</summary>
  private static string _sagaIdProperty(SagaInfo info) => info.EventBaseHasStreamId ? SAGA_ID_OVERRIDE_PROPERTY : SAGA_ID_PROPERTY;

  /// <summary>The value of an attribute's named argument, or <see langword="null"/> when it is not set.</summary>
  private static object? _namedArgument(AttributeData attribute, string name) {
    foreach (var named in attribute.NamedArguments) {
      if (named.Key == name) {
        return named.Value.Value;
      }
    }
    return null;
  }

  /// <summary>
  /// The saga's abandon timeframe as ticks, or why it has none: missing, not a duration in the invariant
  /// <c>TimeSpan</c> form, or not greater than zero. Parsed here, at build time, so nothing is parsed at run time.
  /// </summary>
  private static AbandonAfterDeclaration _parseAbandonAfter(string? declared) {
    if (declared is null) {
      return new AbandonAfterDeclaration(null, ABANDON_AFTER_MISSING);
    }
    if (!TimeSpan.TryParseExact(declared, "c", CultureInfo.InvariantCulture, out var abandonAfter)) {
      return new AbandonAfterDeclaration(null, string.Format(CultureInfo.InvariantCulture, ABANDON_AFTER_NOT_A_DURATION, declared));
    }
    return abandonAfter <= TimeSpan.Zero
      ? new AbandonAfterDeclaration(null, ABANDON_AFTER_NOT_POSITIVE)
      : new AbandonAfterDeclaration(abandonAfter.Ticks, null);
  }

  private static void _emit(SourceProductionContext spc, SagaInfo info) {
    if (!info.IsPartial) {
      spc.ReportDiagnostic(Diagnostic.Create(_wsaga004NotPartial, info.Location, info.ClassName));
      return;
    }
    // The saga's types are still generated beside the error, so the build reports the one thing to fix rather than
    // every use of a type that is missing.
    if (info.AbandonAfter.Error is { } abandonAfterError) {
      spc.ReportDiagnostic(Diagnostic.Create(_whiz038NoAbandonTimeframe, info.AttributeLocation, info.SagaName, abandonAfterError));
    }

    var sb = new StringBuilder();
    sb.AppendLine("// <auto-generated/>");
    sb.AppendLine("#nullable enable");
    if (info.Namespace is not null) {
      sb.Append("namespace ").Append(info.Namespace).AppendLine(";");
      sb.AppendLine();
    }
    sb.Append("partial class ").Append(info.ClassName).AppendLine(" {");
    sb.Append("  public const string SagaName = \"").Append(info.SagaName).AppendLine("\";");
    sb.AppendLine();

    _emitInitiated(sb, info);
    _emitItemsDispatched(sb, info);
    _emitItemStarted(sb, info);
    _emitItemCompleted(sb, info);
    _emitItemFailed(sb, info);
    _emitCompleted(sb, info);
    _emitReset(sb, info);
    if (info.IncludeHooks) {
      _emitHookStarted(sb, info);
      _emitHookCompleted(sb, info);
    }

    if (info.GenerateService) {
      _emitService(sb, info);
      _emitRecoveryReceptors(sb);
    }

    sb.AppendLine("}");

    if (info.GenerateService) {
      _emitServiceCollectionExtension(sb, info);
    }

    if (info.Continuations.Length > 0) {
      _emitContinuationRegistration(sb, info);
    }

    if (info.OnCompletedWithFailures is { } onCompletedWithFailures) {
      _emitOutcomeRegistration(sb, info, onCompletedWithFailures);
    }

    if (info.AbandonAfter.Ticks is { } abandonAfterTicks) {
      _emitAbandonRegistration(sb, info, abandonAfterTicks);
    }

    if (info.Progress != 0) {
      _emitProgressRegistration(sb, info);
    }

    // Every saga's runs are stored on a run stream (#2765), whatever else it declares.
    _emitRunStreamRegistration(sb, info);

    var fileName = (info.Namespace is null ? "" : info.Namespace + ".") + info.ClassName + ".g.cs";
    spc.AddSource(fileName, SourceText.From(sb.ToString(), Encoding.UTF8));
  }

  // ── Per-event emitters ───────────────────────────────────────────────

  private static void _emitInitiated(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class InitiatedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaInitiatedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine("    public global::System.Collections.Generic.IReadOnlyList<string> ItemIdentifiers { get; set; } = global::System.Array.Empty<string>();");
    sb.AppendLine("    public int TotalItems { get; set; }");
    sb.AppendLine("    public global::System.Collections.Generic.IReadOnlyList<string>? HookNames { get; set; }");
    sb.AppendLine("    public global::System.Guid? PredecessorSagaId { get; set; }");
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitItemsDispatched(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class ItemsDispatchedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaItemsDispatchedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine("    public int TotalItems { get; set; }");
    sb.AppendLine("    public int SuccessfullyDispatched { get; set; }");
    sb.AppendLine("    public int FailedToDispatch { get; set; }");
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitItemStarted(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class ItemStartedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaItemStartedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine(ITEM_IDENTIFIER_PROPERTY);
    sb.AppendLine(DISPLAY_NAME_PROPERTY);
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitItemCompleted(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class ItemCompletedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaItemCompletedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine(ITEM_IDENTIFIER_PROPERTY);
    sb.AppendLine(DISPLAY_NAME_PROPERTY);
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitItemFailed(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class ItemFailedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaItemFailedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine(ITEM_IDENTIFIER_PROPERTY);
    sb.AppendLine(DISPLAY_NAME_PROPERTY);
    sb.AppendLine("    public string ErrorMessage { get; set; } = \"\";");
    sb.AppendLine("    public string? ErrorDetails { get; set; }");
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitCompleted(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class CompletedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaCompletedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine("    public global::Whizbang.Sagas.SagaStatus FinalStatus { get; set; }");
    sb.AppendLine("    public string? CompletedByItemIdentifier { get; set; }");
    sb.AppendLine("    public int CompletedItems { get; set; }");
    sb.AppendLine("    public int FailedItems { get; set; }");
    sb.AppendLine("    public int TotalItems { get; set; }");
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitReset(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class ResetEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaResetEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine(ITEM_IDENTIFIER_PROPERTY);
    sb.AppendLine("    public global::Whizbang.Sagas.SagaItemState PreviousStatus { get; set; }");
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitHookStarted(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class HookStartedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaHookStartedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine("    public string HookName { get; set; } = \"\";");
    sb.AppendLine(DISPLAY_NAME_PROPERTY);
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  private static void _emitHookCompleted(StringBuilder sb, SagaInfo info) {
    sb.Append("  public sealed partial class HookCompletedEvent : ").Append(info.EventBaseFullName).Append(", global::Whizbang.Sagas.ISagaHookCompletedEvent").AppendLine(STREAM_EVENT_INTERFACE);
    sb.Append(SAGA_NAME_PROPERTY_PREFIX).Append(info.SagaName).AppendLine("\";");
    sb.AppendLine(ENTITY_ID_PROPERTY);
    sb.AppendLine(_sagaIdProperty(info));
    sb.AppendLine("    public string HookName { get; set; } = \"\";");
    sb.AppendLine(DISPLAY_NAME_PROPERTY);
    sb.AppendLine("    public global::Whizbang.Sagas.SagaItemState Status { get; set; }");
    sb.AppendLine("    public string? ErrorMessage { get; set; }");
    sb.AppendLine("    public string? ErrorDetails { get; set; }");
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  // ── Service class ────────────────────────────────────────────────────

  private static void _emitService(StringBuilder sb, SagaInfo info) {
    sb.AppendLine("  public sealed class Service : global::Whizbang.Sagas.Services.BaseSagaService<");
    sb.AppendLine("    InitiatedEvent, ItemsDispatchedEvent, ItemStartedEvent, ItemCompletedEvent,");
    sb.AppendLine("    ItemFailedEvent, CompletedEvent, ResetEvent, HookStartedEvent, HookCompletedEvent> {");
    sb.AppendLine();
    // The one constructor takes the host's registered options, so the container builds every instance from them: their
    // Whizbang:Sagas settings, the host's saga metrics and the run-state memory all of the host's saga services share.
    // The base class refuses null options, so a generated service cannot quietly run on settings of its own (#2736, #2737).
    sb.AppendLine("    public Service(global::Whizbang.Sagas.Services.ISagaEventEmitter emitter,");
    sb.AppendLine("                   global::Whizbang.Sagas.SagaOptions options,");
    sb.AppendLine("                   global::Microsoft.Extensions.Logging.ILogger<Service> logger)");
    sb.Append("      : base(").Append(info.ClassName).AppendLine(".SagaName, emitter, itemRepository: null, terminalReader: null, options, logger) { }");
    sb.AppendLine();
    sb.AppendLine("    protected override InitiatedEvent BuildInitiatedEvent(global::Whizbang.Sagas.SagaContext ctx, global::System.Collections.Generic.IReadOnlyList<string> itemIdentifiers, global::System.Collections.Generic.IReadOnlyList<string>? hookNames, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifiers = itemIdentifiers, TotalItems = itemIdentifiers.Count, HookNames = hookNames };");
    sb.AppendLine();
    sb.AppendLine("    protected override InitiatedEvent BuildInitiatedEvent(global::Whizbang.Sagas.SagaContext ctx, global::System.Collections.Generic.IReadOnlyList<string> itemIdentifiers, global::System.Collections.Generic.IReadOnlyList<string>? hookNames, global::System.Guid? predecessorSagaId, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifiers = itemIdentifiers, TotalItems = itemIdentifiers.Count, HookNames = hookNames, PredecessorSagaId = predecessorSagaId };");
    sb.AppendLine();
    sb.AppendLine("    protected override ItemsDispatchedEvent BuildItemsDispatchedEvent(global::Whizbang.Sagas.SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, TotalItems = totalItems, SuccessfullyDispatched = successfullyDispatched, FailedToDispatch = failedToDispatch };");
    sb.AppendLine();
    sb.AppendLine("    protected override ItemStartedEvent BuildItemStartedEvent(global::Whizbang.Sagas.SagaContext ctx, string itemIdentifier, string? displayName, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, DisplayName = displayName };");
    sb.AppendLine();
    sb.AppendLine("    protected override ItemCompletedEvent BuildItemCompletedEvent(global::Whizbang.Sagas.SagaContext ctx, string itemIdentifier, string? displayName, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, DisplayName = displayName };");
    sb.AppendLine();
    sb.AppendLine("    protected override ItemFailedEvent BuildItemFailedEvent(global::Whizbang.Sagas.SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, DisplayName = displayName, ErrorMessage = errorMessage, ErrorDetails = errorDetails };");
    sb.AppendLine();
    sb.AppendLine("    protected override CompletedEvent BuildCompletedEvent(global::Whizbang.Sagas.SagaContext ctx, global::Whizbang.Sagas.SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, FinalStatus = finalStatus, CompletedByItemIdentifier = completedByItemIdentifier, CompletedItems = completedItems, FailedItems = failedItems, TotalItems = totalItems };");
    sb.AppendLine();
    sb.AppendLine("    protected override ResetEvent BuildResetEvent(global::Whizbang.Sagas.SagaContext ctx, string itemIdentifier, global::Whizbang.Sagas.SagaItemState previousStatus, global::System.DateTimeOffset sentAt) =>");
    sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, PreviousStatus = previousStatus };");
    sb.AppendLine();
    if (info.IncludeHooks) {
      sb.AppendLine("    protected override HookStartedEvent BuildHookStartedEvent(global::Whizbang.Sagas.SagaContext ctx, string hookName, string? displayName, global::System.DateTimeOffset sentAt) =>");
      sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, HookName = hookName, DisplayName = displayName };");
      sb.AppendLine();
      sb.AppendLine("    protected override HookCompletedEvent BuildHookCompletedEvent(global::Whizbang.Sagas.SagaContext ctx, string hookName, global::Whizbang.Sagas.SagaItemState status, string? errorMessage, string? errorDetails, global::System.DateTimeOffset sentAt) =>");
      sb.AppendLine("      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, HookName = hookName, Status = status, ErrorMessage = errorMessage, ErrorDetails = errorDetails };");
    } else {
      sb.AppendLine("    protected override HookStartedEvent BuildHookStartedEvent(global::Whizbang.Sagas.SagaContext ctx, string hookName, string? displayName, global::System.DateTimeOffset sentAt) =>");
      sb.AppendLine("      throw new global::System.InvalidOperationException(\"This saga was generated with IncludeHooks = false.\");");
      sb.AppendLine();
      sb.AppendLine("    protected override HookCompletedEvent BuildHookCompletedEvent(global::Whizbang.Sagas.SagaContext ctx, string hookName, global::Whizbang.Sagas.SagaItemState status, string? errorMessage, string? errorDetails, global::System.DateTimeOffset sentAt) =>");
      sb.AppendLine("      throw new global::System.InvalidOperationException(\"This saga was generated with IncludeHooks = false.\");");
    }
    sb.AppendLine("  }");
  }

  // Every generated recovery receptor opens with this saga-name filter: the framework's types are shared by every saga
  // in the service.
  private const string RECEPTOR_SAGA_NAME_FILTER = "      if (@event.SagaName != SagaName) return;";

  // Closes a generated recovery receptor's HandleAsync.
  private const string RECEPTOR_METHOD_END = "    }";

  // The framework receptors received at the pre-inbox stage (the tick, the deadline, the cancel and the reclaim) carry this.
  private const string PRE_INBOX_FIRE_AT = "  [global::Whizbang.Core.Messaging.FireAt(global::Whizbang.Core.Messaging.LifecycleStage.PreInboxInline)]";

  // Opens each generated registration class.
  private const string INTERNAL_STATIC_CLASS = "internal static class ";

  // Marks each generated registration's initializer, so it runs when the assembly loads.
  private const string MODULE_INITIALIZER = "  [global::System.Runtime.CompilerServices.ModuleInitializer]";

  /// <summary>
  /// Emits the six recovery receptors that bridge per-item terminal events,
  /// the auto-armed watchdog tick and the run's abandon deadline to the framework-owned recovery path
  /// (<c>BaseSagaService.TryRecoverViaWatchdogAsync</c> + the
  /// <c>TryRecoverViaWatchdogTickAsync</c> re-arm-or-abandon lifecycle). Under
  /// multi-pod fan-out the framework's in-memory completion tracker is per-pod
  /// sharded and can never reach Total alone; the per-item terminal handlers
  /// nudge recovery on every terminal event so the last item across all pods
  /// drives <c>SagaCompletedEvent</c> via <c>PublishOnceAsync</c>. The watchdog
  /// tick handler is the safety net the framework re-arms with backoff (and
  /// eventually stalls via <c>SagaCompletionStalledEvent</c>); the deadline handler abandons a run that reached its
  /// declared timeframe (<c>BaseSagaService.AbandonAtDeadlineAsync</c>); the reclaim handler tries to reclaim a closed
  /// run's progress (<c>BaseSagaService.ReclaimClosedRunAsync</c>); the cancel handler cancels a run on another
  /// service's request (<c>BaseSagaService.CancelAsync</c>).
  /// </summary>
  private static void _emitRecoveryReceptors(StringBuilder sb) {
    sb.AppendLine();
    sb.AppendLine("  /// <summary>Bridges every per-item completed terminal to the framework's recovery path so the last completing item drives SagaCompletedEvent under multi-pod fan-out.</summary>");
    sb.AppendLine("  [global::Whizbang.Core.Messaging.FireAt(global::Whizbang.Core.Messaging.LifecycleStage.PostAllPerspectivesInline)]");
    sb.AppendLine("  public sealed class SagaItemCompletedRecoveryHandler(Service _svc) : global::Whizbang.Core.IReceptor<ItemCompletedEvent> {");
    sb.AppendLine("    public async global::System.Threading.Tasks.ValueTask HandleAsync(ItemCompletedEvent @event, global::System.Threading.CancellationToken ct) {");
    sb.AppendLine(RECEPTOR_SAGA_NAME_FILTER);
    sb.AppendLine("      var ctx = new global::Whizbang.Sagas.SagaContext(@event.SagaId, @event.EntityId);");
    sb.AppendLine("      await _svc.TryRecoverViaWatchdogAsync(ctx, ct).ConfigureAwait(false);");
    sb.AppendLine(RECEPTOR_METHOD_END);
    sb.AppendLine("  }");

    sb.AppendLine();
    sb.AppendLine("  /// <summary>Bridges every per-item failed terminal to the framework's recovery path; mirrors <see cref=\"SagaItemCompletedRecoveryHandler\"/> for failed items.</summary>");
    sb.AppendLine("  [global::Whizbang.Core.Messaging.FireAt(global::Whizbang.Core.Messaging.LifecycleStage.PostAllPerspectivesInline)]");
    sb.AppendLine("  public sealed class SagaItemFailedRecoveryHandler(Service _svc) : global::Whizbang.Core.IReceptor<ItemFailedEvent> {");
    sb.AppendLine("    public async global::System.Threading.Tasks.ValueTask HandleAsync(ItemFailedEvent @event, global::System.Threading.CancellationToken ct) {");
    sb.AppendLine(RECEPTOR_SAGA_NAME_FILTER);
    sb.AppendLine("      var ctx = new global::Whizbang.Sagas.SagaContext(@event.SagaId, @event.EntityId);");
    sb.AppendLine("      await _svc.TryRecoverViaWatchdogAsync(ctx, ct).ConfigureAwait(false);");
    sb.AppendLine(RECEPTOR_METHOD_END);
    sb.AppendLine("  }");

    sb.AppendLine();
    sb.AppendLine("  /// <summary>Drives the auto-armed watchdog tick through its re-arm / abandon lifecycle via <see cref=\"global::Whizbang.Sagas.Services.BaseSagaService{TInit,TItemsDispatched,TItemStarted,TItemCompleted,TItemFailed,TCompleted,TReset,THookStarted,THookCompleted}.TryRecoverViaWatchdogTickAsync\"/>.</summary>");
    // Received at the pre-inbox stage, as the framework's router is: it runs once for every inbox row
    // whichever service published it, where the post-inbox default skips a tick this same service
    // published, which is nearly every tick a saga has. It also keeps the receiver off the publish path,
    // so an unscheduled tick is handled on the receiving side like any other.
    sb.AppendLine(PRE_INBOX_FIRE_AT);
    sb.AppendLine("  public sealed class SagaCompletionWatchdogTickHandler(Service _svc) : global::Whizbang.Core.IReceptor<global::Whizbang.Sagas.SagaCompletionWatchdogTickEvent> {");
    sb.AppendLine("    public async global::System.Threading.Tasks.ValueTask HandleAsync(global::Whizbang.Sagas.SagaCompletionWatchdogTickEvent @event, global::System.Threading.CancellationToken ct) {");
    sb.AppendLine(RECEPTOR_SAGA_NAME_FILTER);
    sb.AppendLine("      await _svc.TryRecoverViaWatchdogTickAsync(@event, ct).ConfigureAwait(false);");
    sb.AppendLine(RECEPTOR_METHOD_END);
    sb.AppendLine("  }");

    // A run's abandon deadline is scheduled by this saga's service and received by it, at the pre-inbox stage for the
    // reasons the tick is.
    sb.AppendLine();
    sb.AppendLine("  /// <summary>Abandons a run of this saga when its abandon deadline arrives and it is still not final.</summary>");
    sb.AppendLine(PRE_INBOX_FIRE_AT);
    sb.AppendLine("  public sealed class SagaAbandonDeadlineHandler(Service _svc) : global::Whizbang.Core.IReceptor<global::Whizbang.Sagas.SagaAbandonDeadlineEvent> {");
    sb.AppendLine("    public async global::System.Threading.Tasks.ValueTask HandleAsync(global::Whizbang.Sagas.SagaAbandonDeadlineEvent @event, global::System.Threading.CancellationToken ct) {");
    sb.AppendLine(RECEPTOR_SAGA_NAME_FILTER);
    sb.AppendLine("      await _svc.AbandonAtDeadlineAsync(@event, ct).ConfigureAwait(false);");
    sb.AppendLine(RECEPTOR_METHOD_END);
    sb.AppendLine("  }");

    // A closed run's reclaim trigger (#2695) is scheduled by this saga's service when the books close and received by
    // it, at the pre-inbox stage for the reasons the tick is.
    sb.AppendLine();
    sb.AppendLine("  /// <summary>Tries to reclaim a closed run of this saga when its reclaim trigger arrives; the run's bookkeeping decides.</summary>");
    sb.AppendLine(PRE_INBOX_FIRE_AT);
    sb.AppendLine("  public sealed class SagaReclaimDueHandler(Service _svc) : global::Whizbang.Core.IReceptor<global::Whizbang.Sagas.SagaReclaimDueEvent> {");
    sb.AppendLine("    public async global::System.Threading.Tasks.ValueTask HandleAsync(global::Whizbang.Sagas.SagaReclaimDueEvent @event, global::System.Threading.CancellationToken ct) {");
    sb.AppendLine(RECEPTOR_SAGA_NAME_FILTER);
    sb.AppendLine("      await _svc.ReclaimClosedRunAsync(@event, ct).ConfigureAwait(false);");
    sb.AppendLine(RECEPTOR_METHOD_END);
    sb.AppendLine("  }");

    // Another service cancels a run of this saga by sending the framework's cancel command (#2694). Filtered by saga
    // name, since every saga in the service receives it; the service answers or refuses the sender.
    sb.AppendLine();
    sb.AppendLine("  /// <summary>Cancels a run of this saga on another service's request: the cross-service form of CancelSagaAsync.</summary>");
    sb.AppendLine(PRE_INBOX_FIRE_AT);
    sb.AppendLine("  public sealed class SagaCancelHandler(Service _svc) : global::Whizbang.Core.IReceptor<global::Whizbang.Sagas.CancelSagaCommand> {");
    sb.AppendLine("    public async global::System.Threading.Tasks.ValueTask HandleAsync(global::Whizbang.Sagas.CancelSagaCommand @event, global::System.Threading.CancellationToken ct) {");
    sb.AppendLine(RECEPTOR_SAGA_NAME_FILTER);
    sb.AppendLine("      await _svc.CancelAsync(@event, ct).ConfigureAwait(false);");
    sb.AppendLine(RECEPTOR_METHOD_END);
    sb.AppendLine("  }");
  }

  /// <summary>
  /// The <c>[ContinuesWith]</c> declarations on a saga class, in source order.
  /// </summary>
  /// <remarks>
  /// Read from the class symbol rather than the generator's attribute context, which holds only the
  /// <c>[Saga]</c> attribute that triggered this generator.
  /// </remarks>
  private static ImmutableArray<ContinuationDeclaration> _readContinuations(INamedTypeSymbol typeSymbol) {
    var declarations = ImmutableArray.CreateBuilder<ContinuationDeclaration>();

    foreach (var attribute in typeSymbol.GetAttributes()) {
      if (!TypeNameUtilities.IsNamed(attribute.AttributeClass, CONTINUES_WITH_ATTRIBUTE)) {
        continue;
      }
      if (attribute.ConstructorArguments.FirstOrDefault().Value is not string name || string.IsNullOrWhiteSpace(name)) {
        continue;   // a blank name is the attribute's own argument check, not this generator's
      }

      // The trigger is an optional constructor parameter, so a bound attribute always carries it, the default included.
      var trigger = (int)attribute.ConstructorArguments[1].Value!;

      declarations.Add(new ContinuationDeclaration(name, trigger));
    }

    return declarations.ToImmutable();
  }

  /// <summary>
  /// Emits the registration that puts this saga's chain in the runtime registry.
  /// </summary>
  /// <remarks>
  /// A module initializer rather than the DI extension, so the chain is registered even for a saga
  /// generated with <c>GenerateService = false</c>, and so it does not depend on the host remembering
  /// to call an Add method. This is the same shape the generated message registration of every Whizbang
  /// package uses.
  /// </remarks>
  private static void _emitContinuationRegistration(StringBuilder sb, SagaInfo info) {
    sb.AppendLine();
    sb.Append(INTERNAL_STATIC_CLASS).Append(info.ClassName).AppendLine("ContinuationRegistration {");
    sb.AppendLine(MODULE_INITIALIZER);
    sb.AppendLine("  internal static void RegisterContinuations() {");

    foreach (var continuation in info.Continuations) {
      sb.AppendLine("    global::Whizbang.Sagas.SagaContinuationRegistry.Register(");
      sb.Append("      \"").Append(info.SagaName).AppendLine("\",");
      sb.Append("      new global::Whizbang.Sagas.SagaContinuation(\"").Append(continuation.SagaName).Append("\", ")
        .Append(_renderTrigger(continuation.Trigger)).AppendLine("));");
    }

    sb.AppendLine("  }");
    sb.AppendLine("}");
  }

  /// <summary>
  /// The <c>[SignalsOutcome]</c> declaration on a saga class, as the outcome it gives a partly failed
  /// run, or <see langword="null"/> when the saga does not signal an outcome.
  /// </summary>
  private static int? _readOutcomeDeclaration(INamedTypeSymbol typeSymbol) {
    foreach (var attribute in typeSymbol.GetAttributes()) {
      if (!TypeNameUtilities.IsNamed(attribute.AttributeClass, SIGNALS_OUTCOME_ATTRIBUTE)) {
        continue;
      }

      return _namedArgument(attribute, "OnCompletedWithFailures") is int declared ? declared : OUTCOME_ROLLBACK;
    }

    return null;
  }

  /// <summary>
  /// Emits the registration that puts this saga's outcome policy in the runtime registry.
  /// </summary>
  /// <remarks>
  /// A module initializer for the reason the continuation registration is one: it registers the saga
  /// whether or not a service was generated, and without the host calling an Add method.
  /// </remarks>
  private static void _emitOutcomeRegistration(StringBuilder sb, SagaInfo info, int onCompletedWithFailures) {
    var outcome = onCompletedWithFailures == OUTCOME_COMMIT ? "Commit" : "Rollback";
    sb.AppendLine();
    sb.Append(INTERNAL_STATIC_CLASS).Append(info.ClassName).AppendLine("OutcomeRegistration {");
    sb.AppendLine(MODULE_INITIALIZER);
    sb.AppendLine("  internal static void RegisterOutcome() {");
    sb.AppendLine("    global::Whizbang.Sagas.SagaOutcomeRegistry.Register(");
    sb.Append("      \"").Append(info.SagaName).AppendLine("\",");
    sb.Append("      new global::Whizbang.Sagas.SagaOutcomePolicy(global::Whizbang.Sagas.SagaOutcome.").Append(outcome).AppendLine("));");
    sb.AppendLine("  }");
    sb.AppendLine("}");
  }

  /// <summary>
  /// Emits the registration that puts this saga's abandon timeframe in the runtime registry, parsed at build time.
  /// </summary>
  /// <remarks>
  /// A module initializer for the reason the outcome registration is one: it registers the saga whether or not a
  /// service was generated, and without the host calling an Add method.
  /// </remarks>
  private static void _emitAbandonRegistration(StringBuilder sb, SagaInfo info, long abandonAfterTicks) {
    sb.AppendLine();
    sb.Append(INTERNAL_STATIC_CLASS).Append(info.ClassName).AppendLine("AbandonRegistration {");
    sb.AppendLine(MODULE_INITIALIZER);
    sb.AppendLine("  internal static void RegisterAbandonAfter() {");
    sb.Append("    global::Whizbang.Sagas.SagaAbandonRegistry.Register(\"").Append(info.SagaName)
      .Append("\", global::System.TimeSpan.FromTicks(").Append(abandonAfterTicks.ToString(CultureInfo.InvariantCulture)).AppendLine("L));");
    sb.AppendLine("  }");
    sb.AppendLine("}");
  }

  /// <summary>
  /// Emits the registration that puts this saga's declared progress disposition in the runtime registry, when it
  /// declared one other than the default.
  /// </summary>
  /// <remarks>
  /// A module initializer for the reason the abandon registration is one: it registers the saga whether or not a service
  /// was generated, and without the host calling an Add method.
  /// </remarks>
  private static void _emitProgressRegistration(StringBuilder sb, SagaInfo info) {
    var disposition = info.Progress == PROGRESS_ARCHIVE ? "Archive" : "Keep";
    sb.AppendLine();
    sb.Append(INTERNAL_STATIC_CLASS).Append(info.ClassName).AppendLine("ProgressRegistration {");
    sb.AppendLine(MODULE_INITIALIZER);
    sb.AppendLine("  internal static void RegisterProgress() {");
    sb.Append("    global::Whizbang.Sagas.SagaProgressRegistry.Register(\"").Append(info.SagaName)
      .Append("\", global::Whizbang.Sagas.SagaProgressDisposition.").Append(disposition).AppendLine(");");
    sb.AppendLine("  }");
    sb.AppendLine("}");
  }

  /// <summary>
  /// Emits the registration that makes this saga's run stream a run stream (#2765): the run's own events land on an
  /// archived run stream (AppendToArchived AutoRestore by default) and an open run is never archived for being quiet.
  /// </summary>
  /// <remarks>
  /// A module initializer for the reason the abandon registration is one: it registers the saga whether or not a service
  /// was generated, and without the host calling an Add method.
  /// </remarks>
  private static void _emitRunStreamRegistration(StringBuilder sb, SagaInfo info) {
    sb.AppendLine();
    sb.Append(INTERNAL_STATIC_CLASS).Append(info.ClassName).AppendLine("RunStreamRegistration {");
    sb.AppendLine(MODULE_INITIALIZER);
    sb.AppendLine("  internal static void RegisterRunStream() {");
    sb.Append("    global::Whizbang.Sagas.SagaRunStreams.Register<").Append(info.ClassName).Append(".InitiatedEvent, ")
      .Append(info.ClassName).Append(".CompletedEvent, ").Append(info.ClassName).Append(".ResetEvent>(")
      .Append(info.ClassName).AppendLine(".SagaName);");
    // #3359: every other event the declaration stores on the run's stream. Never an item event, which a consumer may store on
    // a stream of the item's own.
    string[] runEvents = info.IncludeHooks
      ? ["ItemsDispatchedEvent", "CompletedEvent", "ResetEvent", "HookStartedEvent", "HookCompletedEvent"]
      : ["ItemsDispatchedEvent", "CompletedEvent", "ResetEvent"];
    sb.Append("    global::Whizbang.Sagas.SagaRunStreams.RegisterEvents<").Append(info.ClassName).Append(".InitiatedEvent>(")
      .Append(string.Join(", ", runEvents.Select(e => $"typeof({info.ClassName}.{e})"))).AppendLine(");");
    sb.AppendLine("  }");
    sb.AppendLine("}");
  }

  /// <summary>
  /// The trigger as named flags, so the generated call reads like the declaration it came from.
  /// </summary>
  private static string _renderTrigger(int trigger) {
    var names = new List<string>();
    if ((trigger & 1) != 0) { names.Add("Completed"); }
    if ((trigger & 2) != 0) { names.Add("CompletedWithFailures"); }
    if ((trigger & 4) != 0) { names.Add("Failed"); }
    if ((trigger & 8) != 0) { names.Add("Canceled"); }
    if ((trigger & 16) != 0) { names.Add("Abandoned"); }
    if (names.Count == 0) { names.Add("None"); }

    return string.Join(" | ", names.Select(static n => "global::Whizbang.Sagas.SagaContinuationTriggers." + n));
  }

  private static void _emitServiceCollectionExtension(StringBuilder sb, SagaInfo info) {
    sb.AppendLine();
    sb.Append("public static class ").Append(info.ClassName).AppendLine("ServiceCollectionExtensions {");
    sb.Append("  public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection Add").Append(info.ClassName).AppendLine("(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services) {");
    // Registering a saga brings the saga infrastructure when the container does not have it yet (#2739).
    sb.AppendLine("    global::Whizbang.Sagas.SagaServiceCollectionExtensions.TryAddWhizbangSagas(services);");
    sb.Append("    return global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<").Append(info.Namespace is null ? "" : info.Namespace + ".").Append(info.ClassName).AppendLine(".Service>(services);");
    sb.AppendLine("  }");
    sb.AppendLine("}");
  }

  /// <summary>A saga's abandon timeframe as ticks, or the WHIZ038 clause saying why it has none.</summary>
  private readonly struct AbandonAfterDeclaration(long? ticks, string? error) {
    public long? Ticks { get; } = ticks;
    public string? Error { get; } = error;
  }

  /// <summary>One <c>[ContinuesWith]</c> declaration read off a saga class.</summary>
  private readonly struct ContinuationDeclaration(string sagaName, int trigger) {
    public string SagaName { get; } = sagaName;
    public int Trigger { get; } = trigger;
  }

  /// <summary>
  /// What the generator was asked to emit, as opposed to what the saga is called.
  /// </summary>
  /// <remarks>
  /// Grouped rather than passed alongside the names because they answer a different question, and
  /// because a constructor that keeps growing one flag at a time is how a parameter list reaches the
  /// point where call sites stop being readable.
  /// </remarks>
  private readonly struct SagaEmitOptions(bool includeHooks, bool generateService, bool isPartial, int? onCompletedWithFailures) {
    public bool IncludeHooks { get; } = includeHooks;
    public bool GenerateService { get; } = generateService;
    public bool IsPartial { get; } = isPartial;
    /// <summary>The outcome a partly failed run gets, or null when the saga does not signal an outcome.</summary>
    public int? OnCompletedWithFailures { get; } = onCompletedWithFailures;
  }

  private sealed class SagaInfo(
      string? @namespace,
      string className,
      string sagaName,
      string eventBaseFullName,
      SagaEmitOptions options,
      Location location,
      ImmutableArray<ContinuationDeclaration> continuations) {
    public ImmutableArray<ContinuationDeclaration> Continuations { get; } = continuations;
    public string? Namespace { get; } = @namespace;
    public string ClassName { get; } = className;
    public string SagaName { get; } = sagaName;
    public string EventBaseFullName { get; } = eventBaseFullName;
    public bool IncludeHooks => options.IncludeHooks;
    public bool GenerateService => options.GenerateService;
    public bool IsPartial => options.IsPartial;
    public int? OnCompletedWithFailures => options.OnCompletedWithFailures;
    public Location Location { get; } = location;
    public AbandonAfterDeclaration AbandonAfter { get; init; }
    /// <summary>The declared <c>Progress</c> disposition's underlying value: 0 Delete (the default), 1 Archive, 2 Keep.</summary>
    public int Progress { get; init; }
    /// <summary>Where the <c>[Saga]</c> attribute is applied: what WHIZ038 points at, and what its code fix edits.</summary>
    public Location AttributeLocation { get; init; } = Location.None;
    /// <summary>Whether the event base declares a <c>[StreamId]</c> of its own, which every generated <c>SagaId</c> overrides.</summary>
    public bool EventBaseHasStreamId { get; init; }
  }
}
