// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Value type containing information about a discovered perspective.
/// This record uses value equality which is critical for incremental generator performance.
/// A perspective class implements IPerspectiveFor&lt;TModel, TEvent1, TEvent2, ...&gt; with all type arguments.
/// </summary>
/// <param name="ClassName">Fully qualified class name implementing IPerspectiveFor (with global:: prefix for code generation)</param>
/// <param name="SimpleName">Simple class name including parent type for nested classes (e.g., "OrderStatus.Projection" or "OrderPerspective")</param>
/// <param name="ClrTypeName">CLR format type name for database storage (e.g., "Namespace.Parent+Child" - uses + for nested types)</param>
/// <param name="InterfaceTypeArguments">All type arguments from IPerspectiveFor interface (TModel, TEvent1, TEvent2, ...) as fully qualified names with global:: prefix for code generation</param>
/// <param name="EventTypes">Array of fully qualified event type names with global:: prefix for code generation (extracted from InterfaceTypeArguments for diagnostics)</param>
/// <param name="MessageTypeNames">Array of event type names in database format (TypeName, AssemblyName - no global:: prefix) for message association registration</param>
/// <param name="EmptyModelInitializer">Object-initializer text used by the generated CreateEmptyModel to construct the model directly (no reflection): assigns the stream key and sets any other required members to default!</param>
/// <param name="EventStreamIds">Map of event type name to its StreamId property name</param>
/// <param name="EventValidationErrors">Array of validation errors for event types (event name, error type)</param>
/// <param name="MustExistEventTypes">Array of event type names (fully qualified) whose Apply methods have [MustExist] attribute</param>
/// <param name="InheritScopeOnCreate">ScopeFields flag set declared via [InheritScope(OnCreate = ...)] on the perspective model. Default 63 = ScopeFields.All: creation records ownership, with or without the attribute.</param>
/// <param name="InheritScopeAlways">ScopeFields flag set declared via [InheritScope(Always = ...)] on the perspective model: fields that follow the latest writer. Default 0 = ScopeFields.None, so scope is set once, at creation.</param>
/// <param name="KeepsRewindFloor">False for a perspective that applies only ephemeral events and does not opt in with <c>[KeepEphemeralRewindFloor]</c>: it takes no snapshots (#2295)</param>
/// <param name="KeepsTipSnapshot">True for a perspective that applies both ephemeral and durable events: it keeps a tip snapshot beside its reap-boundary floor (#2463)</param>
/// <param name="ModelCopy">For a Split class model with an <c>init</c>-only promoted field, how the runner copies it to strip and load those fields (issue #1002); null for every other model</param>
/// <param name="InterfaceName">The fully qualified perspective interface this info was read from (discovery only), which the typed appliers call <c>Apply</c> through (#1936); null where the generator reading the info does not need it</param>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveDiscoveryGeneratorTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveSchemaGeneratorTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerGeneratorTests.cs</tests>
internal sealed record PerspectiveInfo(
    string ClassName,
    string SimpleName,
    string ClrTypeName,
    EquatableArray<string> InterfaceTypeArguments,
    EquatableArray<string> EventTypes,
    EquatableArray<string> MessageTypeNames,
    string EmptyModelInitializer = "{ }",
    EquatableArray<EventStreamIdInfo>? EventStreamIds = null,
    EquatableArray<EventValidationError>? EventValidationErrors = null,
    EquatableArray<string>? MustExistEventTypes = null,
    EquatableArray<EventReturnTypeInfo>? EventReturnTypes = null,
    EquatableArray<PhysicalFieldInfoCompact>? PhysicalFields = null,
    bool IsWithActionsInterface = false,
    int StorageMode = 0,
    bool IsModelRecord = false,
    bool HasScopeInterface = false,
    int InheritScopeOnCreate = 63,
    int InheritScopeAlways = 0,
    bool IsEphemeral = false,
    bool KeepsRewindFloor = true,
    bool KeepsTipSnapshot = false,
    int TtlRowSeconds = -1,
    bool IsFullHistory = false,
    int ArchivedStreamRowPolicy = -1,
    int RowCapPerScope = -1,
    string? RowCapScopeKey = null,
    string? StreamGroupSpec = null,
    Whizbang.Generators.Shared.Models.ModelCopyInfo? ModelCopy = null,
    EquatableArray<string>? MemberDefaults = null,
    EquatableArray<string>? UnconditionalPurgeEventTypes = null,
    bool IsOverwriteOnly = false,
    EquatableArray<string>? OverwriteDecisiveEventTypes = null,
    string? InterfaceName = null,
    int WriteMode = -1,
    int OrderGuarantee = -1,
    int DeletedLivesRetention = -1,
    int DeletedLivesArchiveAfterDays = -1,
    string? SoftDeleteMarkerJsonName = null,
    bool SoftDeleteMarkerIsBool = false,
    EquatableArray<string>? NeverChangingEventTypes = null
);

/// <summary>
/// Compact physical field info for perspective runner generation.
/// Contains only the data needed for runtime extraction of values.
/// </summary>
/// <param name="PropertyName">Name of the property on the model</param>
/// <param name="ColumnName">Database column name (snake_case)</param>
/// <param name="IsVectorField">True if this is a [VectorField] requiring Pgvector.Vector conversion</param>
/// <param name="EnumScalarType">For an enumeration, the CLR name of the scalar its column holds; null otherwise.</param>
/// <param name="ColumnType">The column type declared with <c>[PhysicalField(ColumnType = …)]</c>, if any.</param>
/// <param name="TypeName">The property's fully qualified type, which a Split load reads its column as</param>
/// <param name="IsInitOnly">True when the property cannot be assigned on an instance that exists (its setter is <c>init</c>, or it has none), which a class model sets only through a copy (issue #1002)</param>
internal sealed record PhysicalFieldInfoCompact(
    string PropertyName,
    string ColumnName,
    bool IsVectorField = false,
    string? EnumScalarType = null,
    string? ColumnType = null,
    string TypeName = "object",
    bool IsInitOnly = false,
    bool IsSharedVector = false
);

/// <summary>
/// Maps an event type to its StreamId property for stream ID extraction.
/// </summary>
/// <param name="EventTypeName">Fully qualified event type name</param>
/// <param name="StreamIdPropertyName">Name of the property marked with [StreamId]</param>
internal sealed record EventStreamIdInfo(
    string EventTypeName,
    string StreamIdPropertyName
);

/// <summary>
/// Represents a validation error for an event type in a perspective.
/// </summary>
/// <param name="EventTypeName">Simple name of the event type with the error</param>
/// <param name="ErrorType">Type of validation error (MissingStreamId or MultipleStreamIds)</param>
internal sealed record EventValidationError(
    string EventTypeName,
    StreamIdErrorType ErrorType
);

/// <summary>
/// Types of StreamId validation errors.
/// </summary>
internal enum StreamIdErrorType {
  MissingStreamId,
  MultipleStreamIds
}

/// <summary>
/// How the runner calls one event's Apply: through the interface that lists the event, and what that interface
/// declares Apply returns (#1936).
/// </summary>
/// <param name="EventTypeName">Fully qualified event type name</param>
/// <param name="ReturnType">The return the interface declares for the event's Apply</param>
/// <param name="InterfaceName">The fully qualified interface the runner casts the perspective to before calling Apply</param>
internal sealed record EventReturnTypeInfo(
    string EventTypeName,
    ApplyReturnType ReturnType,
    string InterfaceName
);

/// <summary>
/// The return an interface declares for Apply, which decides how the runner unpacks it.
/// </summary>
/// <remarks>
/// The runner calls Apply through the interface (#1936), so the result is always the interface's declared return:
/// the model for <c>IPerspectiveFor</c> and <c>IGlobalPerspectiveFor</c>, <c>ApplyResult&lt;TModel&gt;</c> for
/// <c>IPerspectiveWithActionsFor</c>. A class's own <c>Apply</c> with another return (a bare <c>ModelAction</c>, the
/// tuple) is never what runs, and WHIZ115 reports it.
/// </remarks>
internal enum ApplyReturnType {
  /// <summary>The interface's Apply returns TModel: the model, with no action.</summary>
  Model,

  /// <summary>The interface's Apply returns ApplyResult&lt;TModel&gt;: a model and an action.</summary>
  ApplyResult
}

/// <summary>
/// Result of perspective extraction - either valid info or a warning about missing StreamId.
/// Used by PerspectiveRunnerGenerator to report WHIZ033 diagnostics.
/// </summary>
/// <param name="Info">Valid perspective info (null if warning)</param>
/// <param name="Warning">Warning about missing StreamId on model (null if valid)</param>
internal sealed record PerspectiveOrWarning(
    PerspectiveInfo? Info,
    PerspectiveMissingStreamIdWarning? Warning
);

/// <summary>
/// Warning data when a perspective model is missing [StreamId] attribute.
/// </summary>
/// <param name="PerspectiveName">Simple name of the perspective class</param>
/// <param name="ModelName">Simple name of the model class</param>
/// <param name="Location">
/// The perspective class's name in source. A location in the syntax tree, not an external-file one rebuilt from a
/// path and line, so the warning can be suppressed where it appears (#1429).
/// </param>
internal sealed record PerspectiveMissingStreamIdWarning(
    string PerspectiveName,
    string ModelName,
    Location Location
);
