// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Sagas;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Generates IPerspectiveRunner implementations for perspectives that implement IPerspectiveFor&lt;TModel, TEvent&gt;.
/// Runners handle unit-of-work event replay with UUID7 ordering, configurable batching, and checkpoint management.
/// Supports both single-stream (IPerspectiveFor) and multi-stream (IGlobalPerspectiveFor) perspectives.
/// </summary>
[Generator]
public class PerspectiveRunnerGenerator : IIncrementalGenerator {
  /// <summary>
  /// Separates a member's name from its default expression inside one <c>MemberDefaults</c> entry. A control
  /// character, because the expression can be a string literal containing any printable separator; C# escaping
  /// renders a real control character as <c>\uXXXX</c>, so it can never appear in the literal text itself.
  /// </summary>
  private const char MEMBER_DEFAULT_SEPARATOR = '\u0001';

  private const string PERSPECTIVE_FOR_INTERFACE_NAME = "Whizbang.Core.Perspectives.IPerspectiveFor";
  private const string PERSPECTIVE_WITH_ACTIONS_FOR_INTERFACE_NAME = "Whizbang.Core.Perspectives.IPerspectiveWithActionsFor";
  private const string GLOBAL_PERSPECTIVE_FOR_INTERFACE_NAME = "Whizbang.Core.Perspectives.IGlobalPerspectiveFor";
  private const string PERSPECTIVE_SCOPE_FOR_INTERFACE_NAME = "Whizbang.Core.Perspectives.IPerspectiveScopeFor";

  /// <summary>
  /// Spells a bool the way C# source does. ToString() would emit "True"/"False", which does not
  /// compile in the generated file.
  /// </summary>
  private static string _csharpBool(bool value) => value ? "true" : "false";

  /// <summary>The marker of an overwrite-only perspective (#1869).</summary>
  private const string OVERWRITE_ONLY_ATTRIBUTE = "Whizbang.Core.Attributes.OverwriteOnlyAttribute";
  private const string INHERITDOC_LINE = "/// <inheritdoc/>";

  private const string MUST_EXIST_ATTRIBUTE_NAME = "Whizbang.Core.Perspectives.MustExistAttribute";

  /// <summary>
  /// Syntax predicate: admits a class with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Extract perspective info or warning for models missing StreamId
    var perspectiveResults = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractPerspectiveOrWarning(ctx, ct)
    ).Where(static result => result is not null);

    // Combine with compilation to get assembly name
    var compilationAndResults = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName).Combine(perspectiveResults.Collect());

    context.RegisterSourceOutput(
        compilationAndResults,
        static (ctx, data) => {
          var compilationAssemblyName = data.Left;
          var results = data.Right;

          // Report warnings for perspectives missing StreamId on model
          foreach (var result in results) {
            if (result!.Warning is { } warning) {
              ctx.ReportDiagnostic(Diagnostic.Create(
                  DiagnosticDescriptors.PerspectiveModelMissingStreamId,
                  warning.Location,
                  warning.PerspectiveName,
                  warning.ModelName
              ));
            }
          }

          // Generate runners for valid perspectives only
          var validPerspectives = results
              .Where(r => r!.Info is not null)
              .Select(r => r!.Info!)
              .ToImmutableArray();

          // A Split class whose init-only promoted field can only be stripped through a copy, which it cannot make.
          foreach (var (Model, Problem) in validPerspectives
              .Where(p => p.ModelCopy?.Problem is not null)
              .Select(p => (Model: p.InterfaceTypeArguments[0].Replace("global::", ""), p.ModelCopy!.Problem))
              .Distinct()) {
            ctx.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.SplitClassModelCannotBeCopied, Location.None, Model, Problem));
          }

          _generatePerspectiveRunners(ctx, compilationAssemblyName, validPerspectives);
        }
    );
  }

  /// <summary>
  /// Extracts perspective information or warning from a class declaration.
  /// Returns null if the class doesn't implement IPerspectiveFor or IGlobalPerspectiveFor.
  /// Returns a warning if the model is missing [StreamId] attribute.
  /// </summary>
  private static PerspectiveOrWarning? _extractPerspectiveOrWarning(
      GeneratorSyntaxContext context,
      System.Threading.CancellationToken cancellationToken) {

    var classDeclaration = (ClassDeclarationSyntax)context.Node;
    var semanticModel = context.SemanticModel;

    var classSymbol = RoslynGuards.GetClassSymbolOrThrow(classDeclaration, semanticModel, cancellationToken);

    // Skip abstract classes
    if (classSymbol.IsAbstract) {
      return null;
    }

    // Extract perspective interfaces
    var singleStreamInterfaces = _extractSingleStreamInterfaces(classSymbol);
    var withActionsInterfaces = _extractWithActionsInterfaces(classSymbol);
    var globalInterfaces = _extractGlobalInterfaces(classSymbol);

    // Combine single-stream and with-actions interfaces (both use same model/event pattern)
    var combinedSingleStreamInterfaces = singleStreamInterfaces.Concat(withActionsInterfaces).ToList();

    // Extract model type (from combined single-stream interfaces) and the event types from all of
    // them. A class carrying none of the three interface shapes has no model type and no events, so
    // "not a perspective at all", "no model type" and "no event types" are one and the same test —
    // written once rather than as three exits, only the first of which any input reaches.
    var modelType = _extractModelType(combinedSingleStreamInterfaces, globalInterfaces);
    var (eventTypes, eventTypeSymbols) = _extractEventTypesFromInterfaces(combinedSingleStreamInterfaces, globalInterfaces);

    if (modelType is null || eventTypes.Count == 0) {
      return null;
    }

    var modelTypeName = TypeNameUtilities.FullyQualified(modelType);

    // A perspective is ephemeral-tainted (viral) if it applies ANY ephemeral event. Ephemeral perspectives
    // snapshot on their own aggressive, single-slot cadence so a fresh rewind floor exists within the grace
    // window before consumed bodies are reaped. Resolved at compile time — zero reflection.
    var isEphemeral = eventTypeSymbols.Any(static s => EphemeralResolver.IsEphemeral(s));

    // #2295: whether it keeps a rewind floor is decided by what it consumes. Applying only ephemeral events (and not
    // opting in with [KeepEphemeralRewindFloor]), it takes no snapshots; the EF Core association generator reads the same
    // classification to register the marker the reaper reads.
    var keepsRewindFloor = !EphemeralConsumption.KeepsNoRewindFloor(classSymbol, eventTypeSymbols);

    // #2463: a perspective that applies both kinds keeps a tip snapshot beside its reap-boundary floor.
    var keepsTipSnapshot = EphemeralConsumption.KeepsTipSnapshot(eventTypeSymbols);

    // TtlRow perspective-row expiry (E2-4d): resolved virally like isEphemeral. If ANY applied [Ephemeral]
    // event chose TransientStorage.TtlRow, the perspective's rows expire; the TTL is the LONGEST of its
    // TtlRow events' TtlSeconds (keep the row until its longest-lived contributing data expires). -1 = the
    // rows never expire (no TtlRow event). The generator emits a [ModuleInitializer] to register this TTL.
    var ttlRowSeconds = _resolveEphemeralTtlRowSeconds(eventTypeSymbols);

    // Perspective row retention: an explicit [RowTtl] on the perspective class OUTRANKS the
    // ephemeral-derived TTL (the override ladder — the read model's own declaration is more
    // specific than what its events imply). This is also what opens row expiry to Sourced
    // perspectives, which have no [Ephemeral] events to derive from: their rows can age out
    // while the log stays durable, because the event-time expiry anchor keeps rebuilds
    // deterministic and a reaped row re-folds from the log on wake.
    var explicitTtl = _resolveExplicitRowTtlSeconds(classSymbol);
    if (explicitTtl >= 0) {
      ttlRowSeconds = explicitTtl;
    }

    // Row cap: bounds how MANY rows a perspective keeps per scope, the companion to [RowTtl]'s bound on
    // how OLD they get. Resolved only from the perspective's own declaration — unlike the TTL there is no
    // ephemeral-derived source, because cardinality is a read-model property with nothing in the event
    // stream to derive it from. PerScope partitions per (tenant, user), PerTenant across the tenant; the
    // scope key is what the SQL sweep's ROW_NUMBER() partitions by, so it travels with the number.
    var (rowCapPerScope, rowCapScopeKey) = _resolveRowCap(classSymbol);

    // Stream groups: each [StreamGroup] declaration is one membership with its own dials, encoded
    // compactly (key|announce|follow|bridge;...) so the record stays equatable for incremental
    // caching. Repeatable — a perspective in two groups is the case the dials exist for.
    var streamGroupSpec = _buildStreamGroupSpec(classSymbol);

    // A1-6b: a perspective marked [FullHistory] needs every event and cannot resume from a carry-forward /
    // closing event — the A1 close guard refuses a discard-close of any stream it consumes. Resolved at compile
    // time; the generator registers the perspective's name so the runtime guard can key off it.
    var isFullHistory = classSymbol.GetAttributes().Any(
        static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "FullHistoryAttribute" or "FullHistory");

    // #1739: what happens to this perspective's rows when their stream is archived whole. -1 when undeclared, so an
    // explicit Keep (0) stays distinct from no declaration: an explicit Keep outvotes another perspective that drops.
    var archivedStreamRowPolicy = _resolveArchivedStreamRows(classSymbol);

    // #2246: the write mode a perspective declares with [PerspectiveWriteMode], or -1 to take the service's.
    var writeMode = _resolveWriteMode(classSymbol);

    // #2788: the order guarantee a perspective declares with [PerspectiveOrderGuarantee], or -1 to take the service's.
    var orderGuarantee = ResolveOrderGuarantee(classSymbol);

    // Find StreamId property on model
    var streamKeyPropertyName = _findModelStreamIdProperty(modelType);
    if (streamKeyPropertyName is null) {
      // Return warning instead of silently skipping (WHIZ033)
      return _missingStreamIdWarning(classDeclaration, classSymbol, modelType);
    }

    // Only a named type declares properties (an array, a type parameter or dynamic has none of its own), so a model
    // with a [StreamId] property is always one. Everything below reads the model's members and attributes, and takes
    // it as the named type that guarantee makes it rather than re-testing a shape it cannot have.
    var namedModel = (INamedTypeSymbol)modelType;

    // Build the CreateEmptyModel object initializer at generation time so the
    // runner constructs the model directly (no Activator, no reflection).
    var emptyModelInitializer = _buildEmptyModelInitializer(modelType, streamKeyPropertyName);

    // Extract StreamId properties from event types
    var eventStreamIds = _extractEventStreamIdsFromTypes(eventTypes, eventTypeSymbols);

    // Build type arguments and message type names
    var typeArguments = new[] { modelTypeName }.Concat(eventTypes).ToArray();
    var messageTypeNames = _buildMessageTypeNames(eventTypeSymbols);

    // #1936: each event is dispatched through the interface Apply that lists it, and what the runner reads off an
    // Apply ([MustExist], a body that can only purge) is read off the method that implements that member.
    var dispatches = _resolveDispatches(classSymbol, combinedSingleStreamInterfaces.Concat(globalInterfaces), eventTypes);
    string[] mustExistEventTypes = [.. dispatches.Where(static d => _hasMustExist(d.Implementation)).Select(static d => d.Info.EventTypeName)];
    EventReturnTypeInfo[] eventReturnTypes = [.. dispatches.Select(static d => d.Info)];
    string[] unconditionalPurges = [.. dispatches.Where(static d => _canOnlyPurge(d.Implementation)).Select(static d => d.Info.EventTypeName)];
    string[] neverChanges = [.. dispatches.Where(static d => _canOnlyLeaveTheRow(d.Implementation)).Select(static d => d.Info.EventTypeName)];
    var (isOverwriteOnly, overwriteDecisive) = _extractOverwriteOnly(classSymbol, eventReturnTypes);

    // Compute nested-aware simple name for unique hintNames
    var simpleName = TypeNameUtilities.GetSimpleName(classSymbol);

    // Compute CLR format name for database storage (uses + for nested types)
    var clrTypeName = TypeNameUtilities.BuildClrTypeName(classSymbol);

    // Discover physical fields (including vector fields) on model properties
    var physicalFields = _discoverPhysicalFields(namedModel);

    // Discover what each member reads as when the document has no key for it (#1044)
    var memberDefaults = _discoverMemberDefaults(namedModel);

    // Extract storage mode from [PerspectiveStorage] attribute on model type
    var storageMode = _extractStorageMode(namedModel);

    // Check if model is a record type (supports 'with {}' expressions for immutable copies)
    var isModelRecord = namedModel.IsRecord;

    // Issue #1002: a Split class with an init-only promoted field is stripped and loaded through a copy, because a
    // class can set an init-only property only while an instance is being created.
    var modelCopy = storageMode == 2 && !isModelRecord && physicalFields.Any(f => f.IsInitOnly)
        ? ModelCopy.For(namedModel, semanticModel.Compilation.Assembly)
        : null;

    // Check if perspective implements IPerspectiveScopeFor<TModel> for IScopeEvent handling
    var hasScopeInterface = _hasScopeForInterface(classSymbol);

    // Extract [InheritScope].OnCreate flags from the model. Default 63 = ScopeFields.All
    // when the attribute is absent (preserves legacy copy-everything behavior). Adding
    // [InheritScope] opts the perspective into the safer per-field default.
    var (inheritScopeOnCreate, inheritScopeAlways) = _extractInheritScope(modelType);

    // #3063: where the model's soft-deleted records are kept ([DeletedLives] on the perspective), and the model's
    // pre-upgrade deletion marker ([SoftDeleteMarker] on one member), each registered by a [ModuleInitializer].
    var (deletedLivesRetention, deletedLivesArchiveAfterDays) = _resolveDeletedLives(classSymbol);
    var (softDeleteMarker, softDeleteMarkerIsBool) = _resolveSoftDeleteMarker(namedModel);

    return new PerspectiveOrWarning(
        Info: new PerspectiveInfo(
            ClassName: TypeNameUtilities.FullyQualified(classSymbol),
            SimpleName: simpleName,
            ClrTypeName: clrTypeName,
            InterfaceTypeArguments: typeArguments,
            EventTypes: [.. eventTypes],
            MessageTypeNames: messageTypeNames,
            EmptyModelInitializer: emptyModelInitializer,
            EventStreamIds: eventStreamIds.Count > 0 ? [.. eventStreamIds] : null,
            MustExistEventTypes: mustExistEventTypes.Length > 0 ? mustExistEventTypes : null,
            EventReturnTypes: eventReturnTypes,
            PhysicalFields: physicalFields.Length > 0 ? physicalFields : null,
            StorageMode: storageMode,
            IsModelRecord: isModelRecord,
            HasScopeInterface: hasScopeInterface,
            InheritScopeOnCreate: inheritScopeOnCreate,
            InheritScopeAlways: inheritScopeAlways,
            IsEphemeral: isEphemeral,
            KeepsRewindFloor: keepsRewindFloor,
            KeepsTipSnapshot: keepsTipSnapshot,
            TtlRowSeconds: ttlRowSeconds,
            IsFullHistory: isFullHistory,
            ArchivedStreamRowPolicy: archivedStreamRowPolicy,
            RowCapPerScope: rowCapPerScope,
            RowCapScopeKey: rowCapScopeKey,
            StreamGroupSpec: streamGroupSpec,
            ModelCopy: modelCopy,
            MemberDefaults: memberDefaults.Length > 0 ? memberDefaults : null,
            UnconditionalPurgeEventTypes: unconditionalPurges.Length > 0 ? unconditionalPurges : null,
            IsOverwriteOnly: isOverwriteOnly,
            OverwriteDecisiveEventTypes: overwriteDecisive,
            WriteMode: writeMode,
            OrderGuarantee: orderGuarantee,
            DeletedLivesRetention: deletedLivesRetention,
            DeletedLivesArchiveAfterDays: deletedLivesArchiveAfterDays,
            SoftDeleteMarkerJsonName: softDeleteMarker,
            SoftDeleteMarkerIsBool: softDeleteMarkerIsBool,
            NeverChangingEventTypes: neverChanges.Length > 0 ? neverChanges : null),
        Warning: null
    );
  }

  /// <summary>
  /// Builds the WHIZ033 warning result for a perspective whose model has no [StreamId] property.
  /// </summary>
  private static PerspectiveOrWarning _missingStreamIdWarning(
      ClassDeclarationSyntax classDeclaration,
      INamedTypeSymbol classSymbol,
      ITypeSymbol modelType) {
    return new PerspectiveOrWarning(
        Info: null,
        Warning: new PerspectiveMissingStreamIdWarning(
            PerspectiveName: TypeNameUtilities.SimpleName(classSymbol),
            ModelName: TypeNameUtilities.SimpleName(modelType),
            Location: classDeclaration.Identifier.GetLocation()
        )
    );
  }

  /// <summary>
  /// #1869: whether the perspective is marked [OverwriteOnly] (explicit; the generator never infers it), and the events
  /// whose Apply can decide its row alone. Its rewind applies only the stream's last event, which decides the row alone
  /// only when the interface listing it declares the model as Apply's return (IPerspectiveFor, IGlobalPerspectiveFor): an
  /// IPerspectiveWithActionsFor event can purge. Null when none can, including for every unmarked perspective.
  /// </summary>
  private static (bool IsOverwriteOnly, string[]? DecisiveEventTypes) _extractOverwriteOnly(
      INamedTypeSymbol classSymbol, EventReturnTypeInfo[] eventReturnTypes) {
    if (!classSymbol.GetAttributes().Any(static a => TypeNameUtilities.IsNamed(a.AttributeClass, OVERWRITE_ONLY_ATTRIBUTE))) {
      return (false, null);
    }
    string[] decisive = [.. eventReturnTypes
        .Where(static r => r.ReturnType is ApplyReturnType.Model)
        .Select(static r => r.EventTypeName)
        .Distinct(System.StringComparer.Ordinal)];
    return (true, decisive.Length > 0 ? decisive : null);
  }

  /// <summary>
  /// TtlRow perspective-row expiry (E2-4d), resolved virally: if ANY applied [Ephemeral] event chose
  /// TransientStorage.TtlRow, the perspective's rows expire, with the LONGEST of those events' TtlSeconds.
  /// Returns -1 when no applied event is TtlRow (the rows never expire).
  /// </summary>
  private static int _resolveEphemeralTtlRowSeconds(List<ITypeSymbol> eventTypeSymbols) {
    var ttlRowSeconds = -1;
    foreach (var s in eventTypeSymbols) {
      if (s is INamedTypeSymbol named && EphemeralResolver.Resolve(named) is { Storage: "TtlRow" }) {
        var ttl = EphemeralResolver.ResolveTtlSeconds(named);
        if (ttl > ttlRowSeconds) {
          ttlRowSeconds = ttl;
        }
      }
    }
    return ttlRowSeconds;
  }

  /// <summary>The [ModuleInitializer]s that register a perspective's soft-delete declarations (#3063); empty for none.</summary>
  private static string _softDeleteRegistration(PerspectiveInfo perspective, string modelTypeName) {
    var registration = new StringBuilder();
    if (perspective.DeletedLivesRetention >= 0) {
      registration.Append("[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerDeletedLives() =>\n")
        .Append("      global::Whizbang.Core.Perspectives.PerspectiveSoftDeleteRetention.Register(typeof(").Append(modelTypeName)
        .Append("), (global::Whizbang.Core.Perspectives.DeletedLivesRetention)").Append(perspective.DeletedLivesRetention.ToString(CultureInfo.InvariantCulture))
        .Append(", ").Append(perspective.DeletedLivesArchiveAfterDays.ToString(CultureInfo.InvariantCulture)).Append(");\n");
    }
    if (perspective.SoftDeleteMarkerJsonName is { } marker) {
      registration.Append("  [global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerSoftDeleteMarker() =>\n")
        .Append("      global::Whizbang.Core.Perspectives.PerspectiveSoftDeleteMarkers.Register(\"").Append(perspective.ClrTypeName)
        .Append("\", typeof(").Append(modelTypeName).Append("), \"").Append(marker).Append("\", ")
        .Append(perspective.SoftDeleteMarkerIsBool ? "true" : "false").Append(");");
    }
    return registration.ToString();
  }

  /// <summary>
  /// Reads a [DeletedLives] on the perspective class (#3063): the retention as its number, and the days a deleted record
  /// stays in the table, or -1 for each when undeclared (the days are -1 too when the attribute names none).
  /// </summary>
  private static (int Retention, int ArchiveAfterDays) _resolveDeletedLives(INamedTypeSymbol classSymbol) {
    var attribute = classSymbol.GetAttributes().FirstOrDefault(
        static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "DeletedLivesAttribute" or "DeletedLives");
    if (attribute is null || attribute.ConstructorArguments.Length == 0 || attribute.ConstructorArguments[0].Value is not int retention) {
      return (-1, -1);
    }
    var days = attribute.NamedArguments.FirstOrDefault(static n => n.Key == "ArchiveAfterDays").Value.Value is int d ? d : -1;
    return (retention, days);
  }

  /// <summary>
  /// The model member marked [SoftDeleteMarker] (#3063), by the name the document stores it under, and whether it is a
  /// <see cref="bool"/> (deleted when true) rather than a timestamp (deleted when set); null when none is marked.
  /// </summary>
  private static (string? JsonName, bool IsBool) _resolveSoftDeleteMarker(INamedTypeSymbol model) {
    for (var type = model; type is not null; type = type.BaseType) {
      foreach (var member in type.GetMembers()) {
        if (member is not (IPropertySymbol or IFieldSymbol)
            || !member.GetAttributes().Any(static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "SoftDeleteMarkerAttribute" or "SoftDeleteMarker")) {
          continue;
        }
        var memberType = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;
        var jsonName = member.GetAttributes()
          .FirstOrDefault(static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "JsonPropertyNameAttribute")?
          .ConstructorArguments.FirstOrDefault().Value as string ?? member.Name;
        return (jsonName, memberType.SpecialType == SpecialType.System_Boolean);
      }
    }
    return (null, false);
  }

  /// <summary>
  /// Reads an explicit [RowTtl] on the perspective class, in seconds. Seconds outranks Days when both
  /// are declared. Returns a negative value when the attribute is absent or declares neither.
  /// </summary>
  private static int _resolveExplicitRowTtlSeconds(INamedTypeSymbol classSymbol) {
    var rowTtlAttribute = classSymbol.GetAttributes().FirstOrDefault(
        static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "RowTtlAttribute" or "RowTtl");
    if (rowTtlAttribute is null) {
      return -1;
    }
    var explicitDays = -1;
    var explicitSeconds = -1;
    foreach (var namedArg in rowTtlAttribute.NamedArguments) {
      if (namedArg.Key == "Days" && namedArg.Value.Value is int d) {
        explicitDays = d;
      } else if (namedArg.Key == "Seconds" && namedArg.Value.Value is int sec) {
        explicitSeconds = sec;
      }
    }
    if (explicitSeconds >= 0) {
      return explicitSeconds;
    }
    if (explicitDays >= 0) {
      return explicitDays * 86400;
    }
    return -1;
  }

  /// <summary>
  /// Reads [ArchivedStreamRows] on the perspective class (#1739): the policy's value, or -1 when the class declares none
  /// or the declaration carries no policy (a declaration that does not compile registers nothing).
  /// </summary>
  private static int _resolveArchivedStreamRows(INamedTypeSymbol classSymbol) =>
    classSymbol.GetAttributes()
      .Where(static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "ArchivedStreamRowsAttribute" or "ArchivedStreamRows")
      .Select(static a => a.ConstructorArguments is [{ Value: int policy }] ? policy : -1)
      .DefaultIfEmpty(-1)
      .First();

  /// <summary>
  /// Reads [PerspectiveWriteMode] on the perspective class (#2246): the declared mode's value, or -1 when the class
  /// declares none (it then takes the service's mode).
  /// </summary>
  private static int _resolveWriteMode(INamedTypeSymbol classSymbol) =>
    classSymbol.GetAttributes()
      .Where(static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "PerspectiveWriteModeAttribute" or "PerspectiveWriteMode")
      // The attribute's one argument is the mode; an attribute that binds no argument (code that does not compile)
      // declares nothing, and the class takes the service's mode.
      .Select(static a => a.ConstructorArguments)
      .Where(static arguments => arguments.Length == 1)
      .Select(static arguments => arguments[0].Value)
      .OfType<int>()
      .DefaultIfEmpty(-1)
      .First();

  /// <summary>
  /// Reads [PerspectiveOrderGuarantee] on the perspective class (#2788): the declared guarantee's value, or -1 when the
  /// class declares none (it then takes the service's).
  /// </summary>
  internal static int ResolveOrderGuarantee(INamedTypeSymbol classSymbol) =>
    classSymbol.GetAttributes()
      .Where(static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "PerspectiveOrderGuaranteeAttribute" or "PerspectiveOrderGuarantee")
      .Select(static a => a.ConstructorArguments)
      .Where(static arguments => arguments.Length == 1)
      .Select(static arguments => arguments[0].Value)
      .OfType<int>()
      .DefaultIfEmpty(-1)
      .First();

  /// <summary>
  /// Reads [RowCap] on the perspective class. PerProperty (with Max) is the most specific partition, then PerScope, then
  /// PerTenant. Returns (-1, null) when no cap is declared.
  /// </summary>
  private static (int PerScope, string? ScopeKey) _resolveRowCap(INamedTypeSymbol classSymbol) {
    var rowCapAttribute = classSymbol.GetAttributes().FirstOrDefault(
        static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "RowCapAttribute" or "RowCap");
    if (rowCapAttribute is null) {
      return (-1, null);
    }
    var perScope = -1;
    var perTenant = -1;
    var max = -1;
    string? perProperty = null;
    foreach (var namedArg in rowCapAttribute.NamedArguments) {
      switch (namedArg.Key) {
        case "PerScope" when namedArg.Value.Value is int ps:
          perScope = ps;
          break;
        case "PerTenant" when namedArg.Value.Value is int pt:
          perTenant = pt;
          break;
        case "Max" when namedArg.Value.Value is int m:
          max = m;
          break;
        case "PerProperty" when namedArg.Value.Value is string prop && !string.IsNullOrWhiteSpace(prop):
          perProperty = prop;
          break;
      }
    }
    // #2330: a per-property cap is the most specific partition: the newest Max rows per value of that model property,
    // read by the sweep from the stored document (data ->> name).
    if (perProperty is not null && max >= 0) {
      return (max, "data:" + perProperty);
    }
    if (perScope >= 0) {
      return (perScope, "u");
    }
    if (perTenant >= 0) {
      return (perTenant, "t");
    }
    return (-1, null);
  }

  /// <summary>
  /// Encodes every [StreamGroup] declaration on the perspective class as key|announce|follow|bridge,
  /// joined with ';'. Returns null when the class declares no valid membership.
  /// </summary>
  private static string? _buildStreamGroupSpec(INamedTypeSymbol classSymbol) {
    var streamGroupParts = new List<string>();
    foreach (var groupAttribute in classSymbol.GetAttributes().Where(
        static a => TypeNameUtilities.SimpleNameOrNull(a.AttributeClass) is "StreamGroupAttribute" or "StreamGroup")) {
      var encoded = _encodeStreamGroupMembership(groupAttribute);
      if (encoded is not null) {
        streamGroupParts.Add(encoded);
      }
    }
    return streamGroupParts.Count > 0 ? string.Join(";", streamGroupParts) : null;
  }

  /// <summary>
  /// Encodes one [StreamGroup] membership as key|announce|follow|bridge (1/0 flags).
  /// Returns null when the group key is missing or empty.
  /// </summary>
  private static string? _encodeStreamGroupMembership(AttributeData groupAttribute) {
    if (groupAttribute.ConstructorArguments.Length == 0 ||
        groupAttribute.ConstructorArguments[0].Value is not string groupKey ||
        string.IsNullOrEmpty(groupKey)) {
      return null;
    }
    var announce = true;
    var follow = true;
    var bridge = false;
    foreach (var namedArg in groupAttribute.NamedArguments) {
      if (namedArg.Key == "Announce" && namedArg.Value.Value is bool announceValue) {
        announce = announceValue;
      } else if (namedArg.Key == "Follow" && namedArg.Value.Value is bool followValue) {
        follow = followValue;
      } else if (namedArg.Key == "Bridge" && namedArg.Value.Value is bool bridgeValue) {
        bridge = bridgeValue;
      }
    }
    return $"{groupKey}|{(announce ? 1 : 0)}|{(follow ? 1 : 0)}|{(bridge ? 1 : 0)}";
  }

  /// <summary>
  /// Reads <c>[InheritScope]</c>'s <c>OnCreate</c> and <c>Always</c> flags from the supplied model type, as
  /// ints. With no attribute, and for a property the attribute does not set, the values are the
  /// attribute's own defaults: <c>OnCreate</c> every field (63), so creation records ownership, and
  /// <c>Always</c> none (0), so scope is set once.
  /// </summary>
  private static (int OnCreate, int Always) _extractInheritScope(ITypeSymbol modelType) {
    const int defaultOnCreate = 63;
    const int defaultAlways = 0;
    foreach (var attr in modelType.GetAttributes()) {
      var name = TypeNameUtilities.SimpleNameOrNull(attr.AttributeClass);
      if (name != "InheritScopeAttribute" && name != "InheritScope") {
        continue;
      }
      var onCreate = defaultOnCreate;
      var always = defaultAlways;
      // The attribute has two settable properties, OnCreate and Always, both ScopeFields.
      foreach (var named in attr.NamedArguments) {
        var flags = System.Convert.ToInt32(named.Value.Value, System.Globalization.CultureInfo.InvariantCulture);
        if (named.Key == "OnCreate") {
          onCreate = flags;
        } else {
          always = flags;
        }
      }
      return (onCreate, always);
    }
    return (defaultOnCreate, defaultAlways);
  }

  /// <summary>
  /// Extracts the StreamId property name from an event type: the one the generated extractor reads, or null when
  /// the event has no [StreamId].
  /// </summary>
  private static string? _extractStreamIdProperty(ITypeSymbol eventTypeSymbol) {
    // The [StreamId] the extractor uses (#1833): searched from the most derived type up, an override ahead of an
    // inherited one. GetMembers() returns only declared members, so the chain is walked by StreamIdSelection. A saga event
    // this project's saga generator has not emitted yet is read from SagaId, as discovery reads it (#2763).
    return eventTypeSymbol is INamedTypeSymbol namedType ? SagaEventShapes.StreamIdPropertyOf(namedType) : null;
  }

  /// <summary>The namespace the runners are generated into, named by the assembly.</summary>
  private static string _generatedNamespace(string? compilationAssemblyName) =>
      $"{compilationAssemblyName ?? "Whizbang.Core"}.Generated";

  /// <summary>
  /// Generates IPerspectiveRunner implementations for all discovered perspectives with models.
  /// </summary>
  private static void _generatePerspectiveRunners(
      SourceProductionContext context,
      string? compilationAssemblyName,
      ImmutableArray<PerspectiveInfo> perspectives) {

    if (perspectives.IsEmpty) {
      return;
    }

    // The runner template, its namespace and its header are the same for every perspective: read them once (#1689).
    var assembly = typeof(PerspectiveRunnerGenerator).Assembly;
    var template = TemplateUtilities.GetEmbeddedTemplate(assembly, "PerspectiveRunnerClassTemplate.cs");
    template = TemplateUtilities.ReplaceRegion(template, "NAMESPACE", $"namespace {_generatedNamespace(compilationAssemblyName)};");
    template = TemplateUtilities.ReplaceHeaderRegion(assembly, template);

    // Generate a runner for each perspective
    foreach (var perspective in perspectives) {
      var runnerSource = _generateRunnerSource(template, perspective);
      var runnerName = _getRunnerName(perspective.SimpleName);
      context.AddSource($"{runnerName}.g.cs", runnerSource);

      // Report diagnostic
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.PerspectiveRunnerGenerated,
          Location.None,
          perspective.SimpleName,
          runnerName
      ));
    }
  }

  /// <summary>
  /// Generates the C# source code for a perspective runner: only what its perspective varies (its event list, traits,
  /// Apply dispatch, empty model, optional overrides and registrations). The runner logic every perspective shares is in
  /// the generic base it derives from (#2401).
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerGeneratedSizeTests.cs:ARunner_EmitsOnlyWhatItsPerspectiveVaries_NotTheSharedRunnerLogicAsync</tests>
  private static string _generateRunnerSource(string template, PerspectiveInfo perspective) {
    var runnerName = _getRunnerName(perspective.SimpleName);
    var perspectiveSimpleName = perspective.SimpleName;

    // Model type is always the first type argument
    var modelTypeName = perspective.InterfaceTypeArguments[0];
    var modelSimpleName = TypeNameUtilities.GetSimpleName(modelTypeName);

    var result = template;
    result = TemplateUtilities.ReplaceRegion(result, "EVENT_TYPES", string.Join(",\n", perspective.EventTypes.Select(static t => $"typeof({t})")));
    result = TemplateUtilities.ReplaceRegion(result, "TRAITS", _buildTraits(perspective));
    // AOT-compatible switch cases for event application
    result = TemplateUtilities.ReplaceRegion(result, "EVENT_APPLY_CASES", _buildApplyCases(perspective, modelSimpleName, perspectiveSimpleName).ToString());
    result = TemplateUtilities.ReplaceRegion(result, "EXTRACT_STREAM_ID_METHODS", _buildExtractStreamIdMethods(perspective).ToString());
    result = TemplateUtilities.ReplaceRegion(result, "OVERRIDES", _buildOverrides(perspective, modelTypeName));
    // E2-4d: a TtlRow perspective registers its row TTL via a [ModuleInitializer] so the upsert stamps
    // expires_at. Non-TtlRow perspectives emit nothing (their rows never expire).
    result = TemplateUtilities.ReplaceRegion(result, "TTL_REGISTRATION", perspective.TtlRowSeconds >= 0
        ? $"[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerRowTtl() =>\n      global::Whizbang.Core.Perspectives.PerspectiveTtlRegistry.Register(typeof({modelTypeName}), {perspective.TtlRowSeconds});"
        : "");
    // The cap registers itself the same turnkey way the TTL does, a [ModuleInitializer], no consumer
    // code, no reflection. Emitting nothing when undeclared keeps "absent" distinct from a cap of zero.
    result = TemplateUtilities.ReplaceRegion(result, "ROW_CAP_REGISTRATION", perspective.RowCapPerScope >= 0
        ? $"[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerRowCap() =>\n      global::Whizbang.Core.Perspectives.PerspectiveRowCapRegistry.Register(typeof({modelTypeName}), {perspective.RowCapPerScope}, \"{perspective.RowCapScopeKey}\");"
        : "");
    // #3063: a [DeletedLives] perspective registers its model's retention, and a [SoftDeleteMarker] its marker.
    result = TemplateUtilities.ReplaceRegion(result, "SOFT_DELETE_REGISTRATION", _softDeleteRegistration(perspective, modelTypeName));
    // A1-6b: register a [FullHistory] perspective's name (matching its association target_name = its ClrTypeName)
    // so the close guard can refuse a discard-close of any stream it consumes. Empty for resumable perspectives.
    result = TemplateUtilities.ReplaceRegion(result, "FULL_HISTORY_REGISTRATION", perspective.IsFullHistory
        ? $"[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerFullHistory() =>\n      global::Whizbang.Core.Perspectives.FullHistoryPerspectiveRegistry.Register(\"{perspective.ClrTypeName}\");"
        : "");
    // #1739: every runner knows its perspective's name in the form cursors are keyed by, and its missing-row probe asks
    // the policy registry under it, so a policy configured on a perspective that declares none reaches the probe too. A
    // declaration registers itself the same turnkey way the cap does; no declaration emits no registration.
    result = TemplateUtilities.ReplaceRegion(result, "ARCHIVED_STREAM_ROWS",
        $"private const string _archivedStreamRowsName = \"{perspective.ClrTypeName}\";"
        + (perspective.ArchivedStreamRowPolicy >= 0
          ? "\n  [global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerArchivedStreamRows() =>\n"
            + $"      global::Whizbang.Core.Archival.ArchivedStreamRowPolicies.Register(_archivedStreamRowsName, (global::Whizbang.Core.Archival.ArchivedStreamRowPolicy){perspective.ArchivedStreamRowPolicy});"
          : ""));
    // #2246: every generated runner registers its perspective's write mode, so the worker chooses each pair's path
    // without resolving the runner: the declared mode, or null to take the service's. A perspective with no generated
    // runner is never registered and is always written per stream.
    result = TemplateUtilities.ReplaceRegion(result, "WRITE_MODE_REGISTRATION",
        "[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerWriteMode() =>\n"
        + "      global::Whizbang.Core.Perspectives.PerspectiveWriteModes.Register(_archivedStreamRowsName, "
        + (perspective.WriteMode >= 0 ? $"(global::Whizbang.Core.Perspectives.PerspectiveWriteMode){perspective.WriteMode});" : "null);"));
    // #2788: every generated runner registers its perspective's model and declared order guarantee (null to take the
    // service's), turnkey like the write mode, so the host can refuse a strict perspective a collective is applied to.
    result = TemplateUtilities.ReplaceRegion(result, "ORDER_GUARANTEE_REGISTRATION",
        "[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerOrderGuarantee() =>\n"
        + "      global::Whizbang.Core.Perspectives.PerspectiveOrderGuarantees.Register(_archivedStreamRowsName, "
        + $"typeof({modelTypeName}), "
        + (perspective.OrderGuarantee >= 0 ? $"(global::Whizbang.Core.Perspectives.PerspectiveOrderGuarantee){perspective.OrderGuarantee});" : "null);"));
    // Stream groups register turnkey like the TTL and the cap: one [ModuleInitializer] per
    // membership, decoded from the compact spec, so the maintenance cascade can compute the
    // eviction closure without reflection.
    result = TemplateUtilities.ReplaceRegion(result, "STREAM_GROUP_REGISTRATION",
        _buildStreamGroupRegistrations(perspective.StreamGroupSpec, modelTypeName));
    // Physical fields register turnkey too: the collective apply path reads the column names and storage mode
    // to send a setter or a condition on a physical property to its column (no reflection at run time).
    result = TemplateUtilities.ReplaceRegion(result, "PHYSICAL_FIELD_REGISTRATION",
        _buildPhysicalFieldRegistration(perspective, modelTypeName));
    // Member defaults register the same turnkey way: the collective predicate compiler reads them so a document
    // with no key for a member is filtered as the value a rebuild sees, rather than as SQL NULL (#1044).
    result = TemplateUtilities.ReplaceRegion(result, "MEMBER_DEFAULT_REGISTRATION",
        // Discovery records a model with no declared defaults as null, never as an empty list.
        perspective.MemberDefaults is not null ? _buildMemberDefaultRegistration(perspective, modelTypeName) : "");
    // Issue #977: a Split model's promoted fields live only in their columns, so the store has to read them
    // back into the model the next event is applied to. The copy is generated here, where the fields are known.
    result = TemplateUtilities.ReplaceRegion(result, "SPLIT_PHYSICAL_FIELD_REGISTRATION",
        _buildSplitPhysicalFieldRegistration(perspective, modelTypeName));
    result = result.Replace("__RUNNER_CLASS_NAME__", runnerName);
    result = result.Replace("__PERSPECTIVE_CLASS_NAME__", perspective.ClassName);
    result = result.Replace("__MODEL_TYPE_NAME__", modelTypeName);
    result = result.Replace("__EMPTY_MODEL_INITIALIZER__", perspective.EmptyModelInitializer);
    result = result.Replace("__PERSPECTIVE_SIMPLE_NAME__", perspectiveSimpleName);

    return result;
  }

  /// <summary>
  /// The runner traits that differ from their defaults, as object-initializer lines: the model's [InheritScope] fields,
  /// whether its streams are ephemeral and keep a rewind floor and a tip snapshot, whether it is overwrite-only, whether it decides the
  /// scope an IScopeEvent sets, and whether its snapshot is taken before the write.
  /// </summary>
  private static string _buildTraits(PerspectiveInfo perspective) {
    var lines = new List<string>();
    if (perspective.InheritScopeOnCreate != 63) {
      lines.Add($"InheritScopeOnCreate = (global::Whizbang.Core.Lenses.ScopeFields){perspective.InheritScopeOnCreate},");
    }
    if (perspective.InheritScopeAlways != 0) {
      lines.Add($"InheritScopeAlways = (global::Whizbang.Core.Lenses.ScopeFields){perspective.InheritScopeAlways},");
    }
    if (perspective.IsEphemeral) {
      lines.Add("IsEphemeral = true,");
    }
    if (!perspective.KeepsRewindFloor) {
      lines.Add("KeepsRewindFloor = false,");
    }
    if (perspective.KeepsTipSnapshot) {
      lines.Add("KeepsTipSnapshot = true,");
    }
    if (perspective.IsOverwriteOnly) {
      lines.Add("IsOverwriteOnly = true,");
    }
    if (perspective.HasScopeInterface) {
      lines.Add("HasScopeInterface = true,");
    }
    if (_snapshotsBeforeWrite(perspective)) {
      // The write strips this model's promoted fields in place, so its snapshot is taken first (issue #983).
      lines.Add("SnapshotsBeforeWrite = true,");
    }
    // #3063: a perspective whose Apply can return an action, or whose model declares a pre-upgrade deletion marker, can
    // leave a stream with a deleted record and no live one, so its missing-row read asks for the deleted record.
    // The runner generator resolves a return type for every routed event (_resolveDispatches), so the list is always set.
    if (perspective.EventReturnTypes!.Any(static r => r.ReturnType == ApplyReturnType.ApplyResult)
        || perspective.SoftDeleteMarkerJsonName is not null) {
      lines.Add("KeepsLives = true,");
    }
    return string.Join("\n", lines);
  }

  /// <summary>
  /// The overrides a perspective needs beyond the base's defaults: the events whose Apply can only purge (#1151), the
  /// events that decide an overwrite-only row alone (#1869), and the physical field values with their Split stripping.
  /// </summary>
  private static string _buildOverrides(PerspectiveInfo perspective, string modelTypeName) {
    var sb = new StringBuilder();
    if (perspective.UnconditionalPurgeEventTypes is { Length: > 0 } purgeTypes) {
      sb.AppendLine(INHERITDOC_LINE);
      sb.AppendLine($"protected override bool IsUnconditionalPurge(global::Whizbang.Core.IEvent @event) => @event is {string.Join(" or ", purgeTypes)};");
      sb.AppendLine();
    }
    if (perspective.NeverChangingEventTypes is { Length: > 0 } neverChanging) {
      sb.AppendLine(INHERITDOC_LINE);
      sb.AppendLine($"protected override bool NeverChangesTheRow(global::Whizbang.Core.IEvent @event) => @event is {string.Join(" or ", neverChanging)};");
      sb.AppendLine();
    }
    if (perspective.OverwriteDecisiveEventTypes is { Length: > 0 } decisive) {
      sb.AppendLine(INHERITDOC_LINE);
      sb.AppendLine($"protected override bool DecidesTheRowAlone(global::Whizbang.Core.IEvent @event) => @event is {string.Join(" or ", decisive)};");
      sb.AppendLine();
    }
    // #2774: the row this runner writes is registered too, from the same static code its overrides call, so a row
    // written outside a runner (a test's seed through the store) is exactly the runner's.
    var values = "static _ => null";
    var strip = "static model => model";
    if (perspective.PhysicalFields is { Length: > 0 }) {
      values = "_physicalFieldValuesOf";
      sb.AppendLine(INHERITDOC_LINE);
      sb.AppendLine($"protected override global::System.Collections.Generic.Dictionary<string, object?>? PhysicalFieldValues({modelTypeName} model) => _physicalFieldValuesOf(model);");
      sb.AppendLine();
      sb.AppendLine($"private static global::System.Collections.Generic.Dictionary<string, object?>? _physicalFieldValuesOf({modelTypeName} model) {{");
      _appendPhysicalFieldValuesDictionary(sb, perspective);
      sb.AppendLine("  return physicalFieldValues;");
      sb.AppendLine("}");
      sb.AppendLine();
      if (perspective.StorageMode == 2) {
        strip = "_stripPhysicalFieldsOf";
        sb.AppendLine(INHERITDOC_LINE);
        sb.AppendLine($"protected override {modelTypeName} StripPhysicalFields({modelTypeName} model) => _stripPhysicalFieldsOf(model);");
        sb.AppendLine();
        sb.AppendLine($"private static {modelTypeName} _stripPhysicalFieldsOf({modelTypeName} model) {{");
        _appendSplitModePhysicalFieldStripping(sb, perspective);
        sb.AppendLine("  return model;");
        sb.AppendLine("}");
        sb.AppendLine();
      }
    }
    sb.Append("[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerRowForm() =>\n"
      + $"      global::Whizbang.Core.Perspectives.PerspectiveRowForms.Register<{modelTypeName}>({values}, {strip});\n");
    return sb.ToString();
  }

  /// <summary>
  /// Builds the AOT-compatible switch cases that dispatch each event type to its Apply method through the interface
  /// that lists the event (#1936): a direct interface call, nothing allocated, and never a call by the method's name on
  /// the class, so an explicit implementation runs like an implicit one. The interface declares the return, so each
  /// case wraps the model (with no action) or unpacks the ApplyResult into a (model, action) tuple.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerInterfaceDispatchTests.cs:EachEvent_IsAppliedThroughTheInterfaceThatListsItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ExplicitApplyRunnerTests.cs:APerspectiveThatImplementsApplyOnlyExplicitly_IsRunThroughItsInterfacesAsync</tests>
  private static StringBuilder _buildApplyCases(PerspectiveInfo perspective, string modelSimpleName, string perspectiveSimpleName) {
    var mustExistEvents = perspective.MustExistEventTypes ?? [];
    // The runner generator resolves a dispatch for every routed event (_resolveDispatches).
    var dispatches = perspective.EventReturnTypes!.ToDictionary(static x => x.EventTypeName);
    var applyCases = new StringBuilder();
    foreach (var eventType in perspective.EventTypes) {
      var eventSimpleName = TypeNameUtilities.GetSimpleName(eventType);
      var dispatch = dispatches[eventType];
      var call = $"(({dispatch.InterfaceName})perspective).Apply(currentModel!, typedEvent)";

      applyCases.AppendLine($"        case {eventType} typedEvent:");
      if (mustExistEvents.Contains(eventType)) {
        applyCases.AppendLine("          if (currentModel == null)");
        applyCases.AppendLine("            throw new global::System.InvalidOperationException(");
        applyCases.AppendLine($"              \"{modelSimpleName} must exist when applying {eventSimpleName} in {perspectiveSimpleName}\");");
      }

      // currentModel is nullable in the template; the interface's Apply takes the model, which the runner never passes
      // as null (a stream with no row gets an empty model).
      if (dispatch.ReturnType == ApplyReturnType.ApplyResult) {
        applyCases.AppendLine($"          var result_{eventSimpleName} = {call};");
        applyCases.AppendLine($"          return (result_{eventSimpleName}.Model, result_{eventSimpleName}.Action);");
      } else {
        applyCases.AppendLine($"          return ({call}, global::Whizbang.Core.Perspectives.ModelAction.None);");
      }
      applyCases.AppendLine();
    }
    return applyCases;
  }

  /// <summary>
  /// Emits the <c>[ModuleInitializer]</c> that registers a Split model's promoted columns and the code that
  /// copies them into a model loaded from its document. Empty for any other storage mode, whose document
  /// already holds every field.
  /// </summary>
  /// <remarks>
  /// A record is copied with a <c>with</c> expression, so an init-only property is set the same way the
  /// runner strips it before the write; a class is assigned in place. A vector property that is not
  /// nullable takes an empty array for a null column, as the strip does.
  /// </remarks>
  private static string _buildSplitPhysicalFieldRegistration(PerspectiveInfo perspective, string modelTypeName) {
    // A Split model reads every promoted field back from its column. Any other model reads back its jsonb
    // columns: the EF Core model keeps them out of the mapped document, so the column is where they are.
    EquatableArray<PhysicalFieldInfoCompact> promoted = perspective.PhysicalFields ?? [];
    var fields = perspective.StorageMode == 2
      ? promoted
      : [.. promoted.Where(f => PhysicalFieldScalar.IsJsonb(f.ColumnType))];
    if (fields.Length == 0) {
      return "";
    }

    var columns = string.Join(", ", fields.Select(f =>
        $"new global::Whizbang.Core.Perspectives.SplitPhysicalColumn(\"{f.ColumnName}\", {_csharpBool(f.IsVectorField)}){(f.IsSharedVector ? " { IsSharedVector = true }" : "")}"));
    var reads = fields.Select(f => (f.PropertyName, Read: _splitColumnRead(f))).ToArray();
    string hydrate;
    if (perspective.IsModelRecord) {
      hydrate = $"static (model, read) => model with {{ {string.Join(", ", reads.Select(r => $"{r.PropertyName} = {r.Read}"))} }}";
    } else if (perspective.ModelCopy is { Problem: null } copy) {
      hydrate = "static (model, read) => "
          + ModelCopy.Render(modelTypeName, copy, "model", reads.ToDictionary(r => r.PropertyName, r => r.Read, StringComparer.Ordinal));
    } else {
      // An init-only field of a class that cannot be copied is reported (WHIZ808) rather than assigned.
      var assigned = reads.Where(r => !fields.Any(f => f.PropertyName == r.PropertyName && f.IsInitOnly));
      hydrate = $"static (model, read) => {{ {string.Concat(assigned.Select(r => $"model.{r.PropertyName} = {r.Read}; "))}return model; }}";
    }

    return "[global::System.Runtime.CompilerServices.ModuleInitializer]\n" +
        "  internal static void _registerSplitPhysicalFields() =>\n" +
        $"      global::Whizbang.Core.Perspectives.SplitPhysicalFieldRegistry.Register(new global::Whizbang.Core.Perspectives.SplitPhysicalFieldMap<{modelTypeName}>(\n" +
        $"          new[] {{ {columns} }},\n" +
        $"          {hydrate}));";
  }

  /// <summary>
  /// Builds one ExtractStreamId overload per event type that carries a [StreamId] property.
  /// </summary>
  private static StringBuilder _buildExtractStreamIdMethods(PerspectiveInfo perspective) {
    var extractStreamIdMethods = new StringBuilder();
    if (perspective.EventStreamIds != null) {
      foreach (var eventStreamId in perspective.EventStreamIds) {
        extractStreamIdMethods.AppendLine("/// <summary>");
        extractStreamIdMethods.AppendLine($"/// Extracts the stream ID from {TypeNameUtilities.GetSimpleName(eventStreamId.EventTypeName)} event.");
        extractStreamIdMethods.AppendLine("/// </summary>");
        extractStreamIdMethods.AppendLine($"private static string ExtractStreamId({eventStreamId.EventTypeName} @event) {{");
        extractStreamIdMethods.AppendLine($"  return @event.{eventStreamId.StreamIdPropertyName}.ToString();");
        extractStreamIdMethods.AppendLine("}");
        extractStreamIdMethods.AppendLine();
      }
    }
    return extractStreamIdMethods;
  }

  /// <summary>
  /// Whether the runner snapshots this model before the write rather than after it (issue #983).
  /// </summary>
  /// <remarks>
  /// The write of a Split model strips its promoted fields so the document never holds them. A record is
  /// stripped as a copy, but a class is stripped in place (it has no <c>with</c>), so the instance the runner
  /// snapshots after the write has lost them, and a rewind that starts from that snapshot writes their
  /// defaults over the columns. For that model the snapshot is serialized before the write, when snapshots are on
  /// and only on a run whose snapshot is due (issue #1002); every other model is snapshotted after the write.
  /// </remarks>
  private static bool _snapshotsBeforeWrite(PerspectiveInfo perspective) =>
      perspective.StorageMode == 2
      && perspective.PhysicalFields is { Length: > 0 }
      && !perspective.IsModelRecord
      && perspective.ModelCopy is not { Problem: null };

  /// <summary>The expression that reads one promoted column as its property's type.</summary>
  private static string _splitColumnRead(PhysicalFieldInfoCompact field) {
    if (!field.IsVectorField) {
      return $"read.Read<{field.TypeName}>(\"{field.ColumnName}\")";
    }
    var read = $"read.GetVector(\"{field.ColumnName}\")";
    return field.TypeName.EndsWith("?", StringComparison.Ordinal) ? read : $"{read} ?? global::System.Array.Empty<float>()";
  }

  private static string _buildStreamGroupRegistrations(string? streamGroupSpec, string modelTypeName) {
    if (string.IsNullOrEmpty(streamGroupSpec)) {
      return "";
    }
    var registrations = new List<string>();
    var memberships = streamGroupSpec!.Split(';');
    for (var i = 0; i < memberships.Length; i++) {
      var parts = memberships[i].Split('|');
      if (parts.Length != 4) {
        continue;
      }
      registrations.Add(
        $"[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerStreamGroup{i}() =>\n      global::Whizbang.Core.Perspectives.PerspectiveStreamGroupRegistry.Register(typeof({modelTypeName}), \"{parts[0]}\", {_csharpBool(parts[1] == "1")}, {_csharpBool(parts[2] == "1")}, {_csharpBool(parts[3] == "1")});");
    }
    return string.Join("\n\n  ", registrations);
  }

  /// <summary>
  /// Emits the <c>[ModuleInitializer]</c> that registers the model's physical fields in
  /// <c>PerspectivePhysicalFieldRegistry</c>: one call per field with its column name, the model's storage mode
  /// and whether it is a vector. Empty when the model has no physical fields.
  /// </summary>
  private static string _buildPhysicalFieldRegistration(PerspectiveInfo perspective, string modelTypeName) {
    if (perspective.PhysicalFields is not { Length: > 0 } fields) {
      return "";
    }
    var mode = perspective.StorageMode switch {
      1 => "Extracted",
      2 => "Split",
      _ => "JsonOnly",
    };
    var sb = new StringBuilder();
    sb.Append("[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerPhysicalFields() {");
    foreach (var field in fields) {
      sb.Append("\n    global::Whizbang.Core.Perspectives.PerspectivePhysicalFieldRegistry.Register(typeof(")
        .Append(modelTypeName).Append("), \"").Append(field.PropertyName).Append("\", \"").Append(field.ColumnName)
        .Append("\", global::Whizbang.Core.Perspectives.FieldStorageMode.").Append(mode)
        .Append(", isVector: ").Append(_csharpBool(field.IsVectorField));

      // An enumeration's column holds its underlying number unless the author declared the column's type.
      if (field.EnumScalarType is { } scalar && string.IsNullOrWhiteSpace(field.ColumnType)) {
        sb.Append(", scalarType: typeof(global::").Append(scalar).Append(')');
      }
      if (!string.IsNullOrWhiteSpace(field.ColumnType)) {
        sb.Append(", columnType: \"").Append(field.ColumnType!.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
      }
      sb.Append(");");
      if (field.IsSharedVector) {
        sb.Append("\n    global::Whizbang.Core.Perspectives.PerspectivePhysicalFieldRegistry.MarkSharedVector(typeof(")
          .Append(modelTypeName).Append("), \"").Append(field.PropertyName).Append("\");");
      }
    }
    sb.Append("\n  }");
    return sb.ToString();
  }

  /// <summary>
  /// Emits the <c>physicalFieldValues</c> dictionary initialiser. Vector fields are converted
  /// from <c>float[]</c> to <c>Pgvector.Vector</c> at compile time so AOT compatibility is
  /// preserved (no reflection).
  /// </summary>
  private static void _appendPhysicalFieldValuesDictionary(StringBuilder sb, PerspectiveInfo perspective) {
    sb.AppendLine("  // Extract physical field values from model (including vector fields)");
    sb.AppendLine("  // Vector fields are converted from float[] to Pgvector.Vector for EF Core compatibility");
    sb.AppendLine("  var physicalFieldValues = new global::System.Collections.Generic.Dictionary<string, object?>");
    sb.AppendLine("  {");

    for (int i = 0; i < perspective.PhysicalFields!.Length; i++) {
      var field = perspective.PhysicalFields[i];
      var comma = i < perspective.PhysicalFields.Length - 1 ? "," : "";
      if (field.IsSharedVector) {
        // A shared vector's reference is written as a null beside it (#2629), so every writer names both columns: the
        // trigger moves the vector into its vector table and writes the hash, and an upsert that meets its row copies
        // the hash its insert computed from EXCLUDED.
        sb.AppendLine($"    {{ \"{field.ColumnName}\", model.{field.PropertyName} != null ? new Pgvector.Vector(model.{field.PropertyName}) : null }},");
        sb.AppendLine($"    {{ \"{SharedVectorSql.HashColumn(field.ColumnName)}\", null }}{comma}");
      } else if (field.IsVectorField) {
        sb.AppendLine($"    {{ \"{field.ColumnName}\", model.{field.PropertyName} != null ? new Pgvector.Vector(model.{field.PropertyName}) : null }}{comma}");
      } else {
        sb.AppendLine($"    {{ \"{field.ColumnName}\", model.{field.PropertyName} }}{comma}");
      }
    }

    sb.AppendLine("  };");
    sb.AppendLine();
  }

  /// <summary>
  /// Split mode (StorageMode == 2): strips physical fields from the model before JSONB
  /// serialization so the JSONB payload only contains non-physical fields. Physical field
  /// values are already captured in the <c>physicalFieldValues</c> dictionary for column
  /// storage. Records use <c>with { ... }</c> for an immutable copy; a class with an <c>init</c>-only promoted field is
  /// copied with an object initializer (issue #1002); other classes mutate in place.
  /// Vector fields get <c>System.Array.Empty&lt;float&gt;()</c> because EF Core's
  /// JsonCollectionOfStructsReaderWriter crashes on a null JSON token.
  /// </summary>
  private static void _appendSplitModePhysicalFieldStripping(StringBuilder sb, PerspectiveInfo perspective) {
    sb.AppendLine("  // Split mode: exclude physical fields from JSONB: values stored in physical columns only");
    if (perspective.IsModelRecord) {
      var withProps = string.Join(", ", perspective.PhysicalFields!.Select(f =>
        f.IsVectorField ? $"{f.PropertyName} = global::System.Array.Empty<float>()" : $"{f.PropertyName} = default!"));
      sb.AppendLine($"  model = model with {{ {withProps} }};");
    } else if (perspective.ModelCopy is { Problem: null } copy) {
      // An init-only field cannot be assigned once the instance exists, so the document is written from a copy, and
      // the instance the runner applied keeps its fields for the snapshot taken after the write (issue #1002).
      var stripped = perspective.PhysicalFields!.ToDictionary(
          f => f.PropertyName, f => f.IsVectorField ? "global::System.Array.Empty<float>()" : "default!", StringComparer.Ordinal);
      sb.AppendLine($"  model = {ModelCopy.Render(perspective.InterfaceTypeArguments[0], copy, "model", stripped)};");
    } else {
      // An init-only field of a class that cannot be copied is reported (WHIZ808) rather than assigned.
      foreach (var field in perspective.PhysicalFields!.Where(f => !f.IsInitOnly)) {
        if (field.IsVectorField) {
          sb.AppendLine($"  model.{field.PropertyName} = global::System.Array.Empty<float>();");
        } else {
          sb.AppendLine($"  model.{field.PropertyName} = default!;");
        }
      }
    }
    sb.AppendLine();
  }

  // ========================================
  // Helper Methods for _extractPerspectiveInfo Complexity Reduction
  // ========================================

  /// <summary>
  /// Extracts single-stream IPerspectiveFor interfaces from a class symbol.
  /// </summary>
  private static List<INamedTypeSymbol> _extractSingleStreamInterfaces(INamedTypeSymbol classSymbol) {
    return [.. classSymbol.AllInterfaces
        .Where(i => {
          var originalDef = TypeNameUtilities.Display(i.OriginalDefinition);
          // Match IPerspectiveFor / IPerspectiveWithActionsFor<TModel, TEvent1, ...> with any number of event types (1-50)
          return (originalDef.StartsWith(PERSPECTIVE_FOR_INTERFACE_NAME + "<TModel, TEvent", StringComparison.Ordinal)
               || originalDef.StartsWith(PERSPECTIVE_WITH_ACTIONS_FOR_INTERFACE_NAME + "<TModel, TEvent", StringComparison.Ordinal))
                 && i.TypeArguments.Length >= 2;
        })];
  }

  /// <summary>
  /// Extracts global IGlobalPerspectiveFor interfaces from a class symbol.
  /// </summary>
  private static List<INamedTypeSymbol> _extractGlobalInterfaces(INamedTypeSymbol classSymbol) {
    return [.. classSymbol.AllInterfaces
        .Where(i => {
          var originalDef = TypeNameUtilities.Display(i.OriginalDefinition);
          // Match IGlobalPerspectiveFor<TModel, TPartitionKey, TEvent1, ...> with any number of event types (1-50)
          return originalDef.StartsWith(GLOBAL_PERSPECTIVE_FOR_INTERFACE_NAME + "<TModel, TPartitionKey, TEvent", StringComparison.Ordinal)
                 && i.TypeArguments.Length >= 3;
        })];
  }

  /// <summary>
  /// Extracts IPerspectiveWithActionsFor interfaces from a class symbol.
  /// These interfaces return ApplyResult&lt;TModel&gt; instead of TModel, supporting Delete/Purge operations.
  /// </summary>
  private static List<INamedTypeSymbol> _extractWithActionsInterfaces(INamedTypeSymbol classSymbol) {
    return [.. classSymbol.AllInterfaces
        .Where(i => {
          var originalDef = TypeNameUtilities.Display(i.OriginalDefinition);
          // Match IPerspectiveWithActionsFor<TModel, TEvent1, ...> with any number of event types (1-50)
          return originalDef.StartsWith(PERSPECTIVE_WITH_ACTIONS_FOR_INTERFACE_NAME + "<TModel, TEvent", StringComparison.Ordinal)
                 && i.TypeArguments.Length >= 2;
        })];
  }

  /// <summary>
  /// Checks if a class implements IPerspectiveScopeFor&lt;TModel&gt;.
  /// </summary>
  private static bool _hasScopeForInterface(INamedTypeSymbol classSymbol) {
    return classSymbol.AllInterfaces
        .Any(i => {
          var originalDef = TypeNameUtilities.Display(i.OriginalDefinition);
          return originalDef == PERSPECTIVE_SCOPE_FOR_INTERFACE_NAME + "<TModel>"
                 && i.TypeArguments.Length == 1;
        });
  }

  /// <summary>
  /// Extracts model type (first type argument) from perspective interfaces.
  /// </summary>
  /// <remarks>Null when neither list holds an interface, which is how the caller recognizes a class
  /// that is not a perspective at all.</remarks>
  private static ITypeSymbol? _extractModelType(List<INamedTypeSymbol> singleStreamInterfaces, List<INamedTypeSymbol> globalInterfaces) {
    if (singleStreamInterfaces.Count > 0) {
      return singleStreamInterfaces[0].TypeArguments[0];
    }
    return globalInterfaces.Count > 0 ? globalInterfaces[0].TypeArguments[0] : null;
  }

  /// <summary>
  /// Extracts event types from all perspective interfaces.
  /// Returns both event type names and their symbols.
  /// </summary>
  private static (List<string> EventTypes, List<ITypeSymbol> EventTypeSymbols) _extractEventTypesFromInterfaces(
      List<INamedTypeSymbol> singleStreamInterfaces,
      List<INamedTypeSymbol> globalInterfaces) {

    // Extract from single-stream: skip TModel (index 0), all others are events
    var singleStreamEvents = singleStreamInterfaces
        .SelectMany(iface => iface.TypeArguments.Skip(1))
        .Select(symbol => (symbol, fqn: TypeNameUtilities.FullyQualified(symbol)))
        .GroupBy(x => x.fqn)
        .Select(g => g.First());

    // Extract from global: skip TModel (index 0) and TPartitionKey (index 1), rest are events
    var globalEvents = globalInterfaces
        .SelectMany(iface => iface.TypeArguments.Skip(2))
        .Select(symbol => (symbol, fqn: TypeNameUtilities.FullyQualified(symbol)))
        .GroupBy(x => x.fqn)
        .Select(g => g.First());

    // Combine and deduplicate all events
    var allEvents = singleStreamEvents.Concat(globalEvents)
        .GroupBy(x => x.fqn)
        .Select(g => g.First())
        .ToList();
    var eventTypes = allEvents.ConvertAll(x => x.fqn);
    var eventTypeSymbols = allEvents.ConvertAll(x => x.symbol);

    return (eventTypes, eventTypeSymbols);
  }

  /// <summary>
  /// Finds the property with [StreamId] attribute on a model type.
  /// </summary>
  /// <summary>
  /// Builds the object-initializer text for the generated CreateEmptyModel.
  /// Assigns the stream key directly (Guid, Guid?, string, or a strongly-typed
  /// id with a static From(Guid) factory) and initializes any other required
  /// members to default! so the generated code compiles. No reflection.
  /// </summary>
  private static string _buildEmptyModelInitializer(ITypeSymbol modelType, string streamKeyPropertyName) {
    var assignments = new List<string>();

    var properties = modelType.GetMembers().OfType<IPropertySymbol>().ToArray();
    var streamKeyProperty = properties.FirstOrDefault(p => p.Name == streamKeyPropertyName);

    var streamKeyAssigned = false;
    if (streamKeyProperty is { SetMethod: not null }) {
      var expression = _buildStreamKeyInitExpression(streamKeyProperty.Type);
      if (expression is not null) {
        assignments.Add($"{streamKeyPropertyName} = {expression}");
        streamKeyAssigned = true;
      }
    }

    // Required members must appear in the object initializer or the generated
    // runner will not compile. default! matches the previous behavior of
    // leaving them unset on the empty model.
    foreach (var property in properties) {
      var isUnassignedStreamKey = property.Name == streamKeyPropertyName && !streamKeyAssigned;
      if (property.IsRequired
          && property.SetMethod is not null
          && (property.Name != streamKeyPropertyName || isUnassignedStreamKey)) {
        assignments.Add($"{property.Name} = default!");
      }
    }

    return assignments.Count == 0 ? "{ }" : "{ " + string.Join(", ", assignments) + " }";
  }

  /// <summary>
  /// Returns the C# expression that converts the runner's Guid streamId into
  /// the stream key property's type, or null when no safe conversion exists
  /// (in which case the property is left unset, as the reflection-based
  /// implementation did for unwritable properties).
  /// </summary>
  private static string? _buildStreamKeyInitExpression(ITypeSymbol propertyType) {
    var displayName = TypeNameUtilities.Display(propertyType);
    if (displayName is "System.Guid") {
      return "streamId";
    }
    if (displayName is "System.Guid?") {
      return "streamId";
    }
    if (propertyType.SpecialType == SpecialType.System_String) {
      return "streamId.ToString()";
    }

    // Strongly-typed ids: a static From(System.Guid) factory returning the
    // property type (the convention used by generated value-object ids).
    var hasFromFactory = propertyType.GetMembers("From").OfType<IMethodSymbol>().Any(m =>
        m.IsStatic
        && m.DeclaredAccessibility == Accessibility.Public
        && m.Parameters.Length == 1
        && TypeNameUtilities.IsNamed(m.Parameters[0].Type, "System.Guid")
        && SymbolEqualityComparer.Default.Equals(m.ReturnType, propertyType));
    if (hasFromFactory) {
      return $"{TypeNameUtilities.FullyQualified(propertyType)}.From(streamId)";
    }

    return null;
  }

  private static string? _findModelStreamIdProperty(ITypeSymbol modelType) {
    foreach (var member in modelType.GetMembers()) {
      if (member is IPropertySymbol property) {
        var hasStreamIdAttribute = property.GetAttributes()
            .Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, "Whizbang.Core.StreamIdAttribute"));

        if (hasStreamIdAttribute) {
          return property.Name;
        }
      }
    }
    return null;
  }

  /// <summary>
  /// Extracts StreamId properties from event types.
  /// </summary>
  private static List<EventStreamIdInfo> _extractEventStreamIdsFromTypes(List<string> eventTypes, List<ITypeSymbol> eventTypeSymbols) {
    var eventStreamIds = new List<EventStreamIdInfo>();
    for (int i = 0; i < eventTypes.Count; i++) {
      var eventTypeName = eventTypes[i];
      var eventTypeSymbol = eventTypeSymbols[i];

      var eventStreamIdProp = _extractStreamIdProperty(eventTypeSymbol);
      if (eventStreamIdProp != null) {
        eventStreamIds.Add(new EventStreamIdInfo(
            EventTypeName: eventTypeName,
            StreamIdPropertyName: eventStreamIdProp
        ));
      }
    }
    return eventStreamIds;
  }

  /// <summary>
  /// Builds message type names in database format (TypeName, AssemblyName).
  /// </summary>
  private static string[] _buildMessageTypeNames(List<ITypeSymbol> eventTypeSymbols) {
    // Shared runtime formatter ("Ns.Outer+Nested, Assembly") — the same builder
    // PerspectiveDiscoveryGenerator uses for the emitted MessageAssociation keys, so every
    // generator renders the database type-name identically (CLR '+' for nested types).
    return [.. eventTypeSymbols.Select(TypeNameUtilities.FormatTypeNameForRuntime)];
  }

  /// <summary>One routed event: how the runner calls its Apply, and the method that implements that Apply.</summary>
  private readonly record struct EventDispatch(EventReturnTypeInfo Info, IMethodSymbol? Implementation);

  /// <summary>
  /// For each routed event, the interface <c>Apply</c> that declares it (the first interface listing the event), the
  /// shape that interface declares, and the class's implementation of it, explicit or not (#1936). Every event comes
  /// from these interfaces' type arguments, so each one has a declaring member. The implementation is null only for
  /// code that does not compile.
  /// </summary>
  private static List<EventDispatch> _resolveDispatches(
      INamedTypeSymbol classSymbol, IEnumerable<INamedTypeSymbol> interfaces, List<string> eventTypes) {
    var declared = interfaces
      .SelectMany(static i => i.GetMembers("Apply").OfType<IMethodSymbol>().Select(m => (Interface: i, Member: m)))
      .ToList();
    return eventTypes.ConvertAll(eventType => {
      var (iface, member) = declared.First(d => TypeNameUtilities.FullyQualified(d.Member.Parameters[1].Type) == eventType);
      var returnType = TypeNameUtilities.Display(iface.OriginalDefinition).StartsWith(PERSPECTIVE_WITH_ACTIONS_FOR_INTERFACE_NAME, StringComparison.Ordinal)
        ? ApplyReturnType.ApplyResult
        : ApplyReturnType.Model;
      return new EventDispatch(
        new EventReturnTypeInfo(eventType, returnType, TypeNameUtilities.FullyQualified(iface)),
        classSymbol.FindImplementationForInterfaceMember(member) as IMethodSymbol);
    });
  }

  /// <summary>Whether the implementing Apply carries [MustExist]: the model has to exist before it runs.</summary>
  private static bool _hasMustExist(IMethodSymbol? implementation) =>
    implementation?.GetAttributes().Any(static a => TypeNameUtilities.IsNamed(a.AttributeClass, MUST_EXIST_ATTRIBUTE_NAME)) == true;

  /// <summary>
  /// Whether the implementing Apply can do nothing but purge the row (#1151): a body that is exactly
  /// <c>ApplyResult&lt;T&gt;.Purge()</c>, <c>ModelAction.Purge</c> or <c>(null, ModelAction.Purge)</c> (the last two convert
  /// to <c>ApplyResult&lt;T&gt;</c>), as an expression body or a block holding only that return. Anything else, a condition,
  /// another statement, is left out: a wrong call deletes a row that should have survived, so the analysis only says
  /// yes when the body leaves no other outcome. The perspective registry reads the same rule (#2314).
  /// </summary>
  internal static bool CanOnlyPurge(IMethodSymbol? implementation) => _canOnlyPurge(implementation);

  private static bool _canOnlyPurge(IMethodSymbol? implementation) => _canOnlyReturn(implementation, "Purge");

  /// <summary>
  /// Whether the implementing Apply can do nothing but leave the row as it is: the same rule as <see cref="_canOnlyPurge"/>
  /// for <c>ApplyResult&lt;T&gt;.None()</c>, <c>ModelAction.None</c> and <c>(null, ModelAction.None)</c>. An Apply with a
  /// condition is left out: a wrong call loses a write, and a row that skips an event whose answer depends on the row
  /// could no longer tell that a late event belongs before it.
  /// </summary>
  private static bool _canOnlyLeaveTheRow(IMethodSymbol? implementation) => _canOnlyReturn(implementation, "None");

  private static bool _canOnlyReturn(IMethodSymbol? implementation, string action) =>
    implementation is { DeclaringSyntaxReferences.Length: 1 }
    && implementation.DeclaringSyntaxReferences[0].GetSyntax() is MethodDeclarationSyntax declaration
    && _onlyReturned(declaration) is { } returned
    && _isAction(returned, action);

  private static ExpressionSyntax? _onlyReturned(MethodDeclarationSyntax declaration) =>
    declaration.ExpressionBody?.Expression
      ?? (declaration.Body is { Statements.Count: 1 } body && body.Statements[0] is ReturnStatementSyntax { Expression: { } expression }
        ? expression
        : null);

  private static bool _isAction(ExpressionSyntax expression, string action) {
    while (expression is ParenthesizedExpressionSyntax parenthesized) {
      expression = parenthesized.Expression;
    }
    return expression switch {
      // ApplyResult<T>.Purge(), for the action Purge
      InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0, Expression: MemberAccessExpressionSyntax access } =>
        access.Name.Identifier.ValueText == action && _names(access.Expression, "ApplyResult"),
      // ModelAction.Purge, likewise
      MemberAccessExpressionSyntax access => _isModelAction(access, action),
      // (null, ModelAction.Purge)
      TupleExpressionSyntax { Arguments.Count: 2 } tuple =>
        tuple.Arguments[0].Expression is LiteralExpressionSyntax literal
          && (literal.IsKind(SyntaxKind.NullLiteralExpression) || literal.IsKind(SyntaxKind.DefaultLiteralExpression))
          && tuple.Arguments[1].Expression is MemberAccessExpressionSyntax second
          && _isModelAction(second, action),
      _ => false,
    };
  }

  private static bool _isModelAction(MemberAccessExpressionSyntax access, string action) =>
    access.Name.Identifier.ValueText == action && _names(access.Expression, "ModelAction");

  // The receiver is the named type, written bare, generic or qualified (ApplyResult<T>, Perspectives.ModelAction,
  // global::…ApplyResult<T>): a qualified name is a member access whose last name is the type.
  private static bool _names(ExpressionSyntax receiver, string typeName) =>
    (receiver is MemberAccessExpressionSyntax qualified ? qualified.Name : receiver as SimpleNameSyntax)?.Identifier.ValueText
      == typeName;

  /// <summary>
  /// Gets the runner class name from a perspective simple name.
  /// E.g., "OrderPerspective" -> "OrderPerspectiveRunner"
  /// E.g., "OrderStatus.Projection" -> "OrderStatusProjectionRunner"
  /// </summary>
  private static string _getRunnerName(string simpleName) {
    // Remove dots from nested type names to create valid C# identifier
    return $"{simpleName.Replace(".", "")}Runner";
  }

  /// <summary>
  /// Extracts the FieldStorageMode from the [PerspectiveStorage] attribute on the model type.
  /// Returns 0 (JsonOnly) if the attribute is not present.
  /// </summary>
  private static int _extractStorageMode(INamedTypeSymbol modelType) {
    foreach (var attribute in modelType.GetAttributes()) {
      if (TypeNameUtilities.SimpleNameOrNull(attribute.AttributeClass) == "PerspectiveStorageAttribute" &&
          attribute.ConstructorArguments.Length > 0 &&
          attribute.ConstructorArguments[0].Value is int mode) {
        return mode;
      }
    }

    return 0; // JsonOnly
  }

  /// <summary>
  /// Discovers physical fields (marked with [PhysicalField] or [VectorField]) on model properties.
  /// These fields need to be extracted and passed to UpsertWithPhysicalFieldsAsync.
  /// </summary>
  /// <remarks>A model that is not a named type — an array satisfies the interface's <c>class</c>
  /// constraint — declares no properties, so the loop never runs and the result is the same empty
  /// set.</remarks>
  /// <summary>
  /// Emits the <c>[ModuleInitializer]</c> that registers what each member reads as when the document has no key
  /// for it, in <c>PerspectiveMemberDefaultRegistry</c>. Empty when the model declares none.
  /// </summary>
  private static string _buildMemberDefaultRegistration(PerspectiveInfo perspective, string modelTypeName) {
    var defaults = perspective.MemberDefaults!;
    var sb = new StringBuilder();
    sb.Append("[global::System.Runtime.CompilerServices.ModuleInitializer]\n  internal static void _registerMemberDefaults() {");
    foreach (var entry in defaults) {
      var parts = entry.Split(MEMBER_DEFAULT_SEPARATOR);
      if (parts.Length != 2) {
        continue;
      }
      sb.Append("\n    global::Whizbang.Core.Perspectives.PerspectiveMemberDefaultRegistry.Register(typeof(")
        .Append(modelTypeName).Append("), \"").Append(parts[0]).Append("\", ").Append(parts[1]).Append(");");
    }
    sb.Append("\n  }");
    return sb.ToString();
  }

  /// <summary>
  /// What each of the model's members reads as when the stored document has no key for it, as
  /// <c>Name\u0001&lt;C# expression&gt;</c> entries. A document lacks a key whenever the member was added after
  /// those rows were written; a rebuild deserializes them and the member holds this value, so a collective
  /// predicate has to filter on it rather than on SQL NULL (#1044).
  /// </summary>
  private static string[] _discoverMemberDefaults(INamedTypeSymbol modelType) {
    var defaults = new List<string>();

    foreach (var property in modelType.GetAllProperties()) {
      var declared = _tryDeclaredDefault(property);
      if (declared is not null) {
        defaults.Add(property.Name + MEMBER_DEFAULT_SEPARATOR + declared);
      }
    }

    return [.. defaults];
  }

  /// <summary>
  /// The C# expression for what one member reads as when the stored document has no key for it, or null when the
  /// declaration does not say.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A member is registered when what an absent key reads as is KNOWABLE from the declaration alone. Registering a
  /// guess that differs from what a rebuild produces is worse than registering nothing, so an expression that could
  /// evaluate to anything is skipped — but a compile-time constant is not a guess. An enumeration member and a cast
  /// of a literal name the same value every rebuild produces, and they are how a status-like member ordinarily
  /// declares its eligible default, so testing for literal SYNTAX left exactly those members filtered on SQL NULL
  /// while the replay they are meant to agree with saw the default.
  /// </para>
  /// <para>
  /// Nullability alone does not skip a member. That skip holds only because an absent key reads as null on BOTH
  /// paths, which is true of a nullable member with no initializer and false of one with an initializer: a rebuild
  /// runs the initializer and the member holds its value.
  /// </para>
  /// <para>
  /// A member whose declaration is not in this compilation is skipped — whether it carries an initializer cannot be
  /// known from metadata. A constant declared on ANOTHER type (<c>= Defaults.Phase</c>) is skipped too: resolving it
  /// needs a semantic model, and taking one would bind this step to compilation identity and cost it its
  /// incremental cacheability.
  /// </para>
  /// </remarks>
  private static string? _tryDeclaredDefault(IPropertySymbol property) {
    // A member declared outside this compilation has no syntax to read.
    var declaration = property.DeclaringSyntaxReferences
      .Select(reference => reference.GetSyntax())
      .OfType<PropertyDeclarationSyntax>()
      .FirstOrDefault();

    if (declaration is null) {
      return null;
    }

    var type = property.Type;
    var typeName = TypeNameUtilities.FullyQualified(type);

    if (declaration.Initializer is null) {
      // No initializer: an absent key reads as the CLR default, which is null for anything nullable and for a
      // reference type — a value both paths already agree on, so there is nothing to declare.
      var nullable = type.NullableAnnotation == NullableAnnotation.Annotated
        || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
      return !nullable && type.IsValueType ? $"default({typeName})" : null;
    }

    return _tryKnowableValue(declaration.Initializer.Value, type, typeName);
  }

  /// <summary>
  /// The C# expression for an initializer whose value the declaration states outright, or null when reading it
  /// would mean evaluating an expression.
  /// </summary>
  private static string? _tryKnowableValue(ExpressionSyntax expression, ITypeSymbol type, string typeName) =>
    expression switch {
      // `= null` says the member reads as null, which is what registering nothing already means.
      LiteralExpressionSyntax literal when literal.Token.IsKind(SyntaxKind.NullKeyword) => null,
      // A value type's literal is cast to the member's own type so the registered value boxes as that type —
      // `= 5` on a long must arrive as a long, not an int, or it binds against the column as the wrong type.
      LiteralExpressionSyntax literal => type.IsValueType ? $"({typeName}){literal.Token.Text}" : literal.Token.Text,
      // Unary minus only parses ahead of a numeric literal, so the member is necessarily a value type.
      PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax negated } unary
          when unary.OperatorToken.IsKind(SyntaxKind.MinusToken) => $"({typeName})(-{negated.Token.Text})",
      // `(Stage)2` names the same constant the member does; the form it is written in changes nothing. A cast of
      // anything else is still that unresolvable thing, which the recursion reports.
      CastExpressionSyntax cast => _tryKnowableValue(cast.Expression, type, typeName),
      // `Stage.Active` — a member of the member's OWN enumeration resolves from the type symbol alone.
      MemberAccessExpressionSyntax access => _tryEnumMember(type, access.Name.Identifier.ValueText),
      _ => null,
    };

  /// <summary>
  /// The fully qualified name of <paramref name="memberName"/> when it names a member of <paramref name="type"/>'s
  /// enumeration, or null when it names anything else.
  /// </summary>
  /// <remarks>
  /// A nullable enumeration is unwrapped first: <c>Stage? x = Stage.Retired</c> names a Stage member, and the value
  /// registered for it boxes as Stage, which is what the column stores.
  /// </remarks>
  private static string? _tryEnumMember(ITypeSymbol type, string memberName) {
    var enumType = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
      ? nullable.TypeArguments[0]
      : type;

    if (enumType.TypeKind != TypeKind.Enum) {
      return null;
    }

    foreach (var member in enumType.GetMembers()) {
      // An enumeration's members are its constant fields; it also carries the non-constant `value__`.
      if (member is IFieldSymbol { HasConstantValue: true } && member.Name == memberName) {
        return TypeNameUtilities.FullyQualified(enumType) + "." + memberName;
      }
    }

    return null;
  }

  private static PhysicalFieldInfoCompact[] _discoverPhysicalFields(INamedTypeSymbol modelType) {
    var physicalFields = new List<PhysicalFieldInfoCompact>();

    foreach (var property in modelType.GetAllProperties()) {
      var fieldInfo = _tryExtractPhysicalField(property);
      if (fieldInfo is not null) {
        physicalFields.Add(fieldInfo);
      }
    }

    return [.. physicalFields];
  }

  /// <summary>
  /// Tries to extract physical field info from a property's attributes.
  /// Returns null if the property has no [PhysicalField] or [VectorField] attribute.
  /// </summary>
  private static PhysicalFieldInfoCompact? _tryExtractPhysicalField(IPropertySymbol property) {
    const string PHYSICAL_FIELD_ATTRIBUTE = "Whizbang.Core.Perspectives.PhysicalFieldAttribute";
    const string VECTOR_FIELD_ATTRIBUTE = "Whizbang.Core.Perspectives.VectorFieldAttribute";

    foreach (var attribute in property.GetAttributes()) {
      var attrClassName = TypeNameUtilities.DisplayOrNull(attribute.AttributeClass);

      if (attrClassName != PHYSICAL_FIELD_ATTRIBUTE && attrClassName != VECTOR_FIELD_ATTRIBUTE) {
        continue;
      }

      var isVectorField = attrClassName == VECTOR_FIELD_ATTRIBUTE;

      // Extract ColumnName (and a declared ColumnType) from the named arguments if provided
      string? columnName = null;
      string? columnType = null;
      foreach (var namedArg in attribute.NamedArguments) {
        if (namedArg.Key == "ColumnName" && namedArg.Value.Value is string cn) {
          columnName = cn;
        } else if (namedArg.Key == "ColumnType" && namedArg.Value.Value is string ct) {
          columnType = ct;
        }
      }

      // The declared name, else the snake_case of the property, folded as PostgreSQL folds a bare name (#2686)
      columnName = PostgresIdentifiers.ColumnName(columnName, property.Name);

      return new PhysicalFieldInfoCompact(
          PropertyName: property.Name,
          ColumnName: columnName,
          IsVectorField: isVectorField,
          EnumScalarType: PhysicalFieldScalar.EnumColumnScalar(property.Type),
          // An object, a collection or a dictionary is a jsonb column unless the author declared otherwise.
          ColumnType: columnType ?? PhysicalFieldScalar.DefaultColumnType(property.Type),
          TypeName: TypeNameUtilities.FullyQualifiedWithNullability(property.Type),
          // Not assignable on an instance that exists: an init setter, or no setter at all. Either way the field is
          // set only through a copy, and a get-only one that stores a value makes the class uncopyable (WHIZ808).
          IsInitOnly: property.SetMethod is not { IsInitOnly: false },
          IsSharedVector: isVectorField && VectorFieldDiscovery.IsShared(attribute)
      );
    }

    return null;
  }

}
