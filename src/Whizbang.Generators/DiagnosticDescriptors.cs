// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Whizbang.Generators;

/// <summary>
/// Diagnostic descriptors for the Whizbang source generator.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/DiagnosticDescriptorsTests.cs</tests>
public static class DiagnosticDescriptors {
  /// <summary>
  /// Diagnostic IDs that have been retired: declared but never reported (#1427), or no longer needed (WHIZ810, #1911:
  /// a dictionary member is now stored as an array of key/value pairs, so nothing asks for the rewrite it suggested).
  /// WHIZ611 (#2613) was folded into WHIZ612, which reports every wait raced by hand, not only channel waits.
  /// A retired ID is never given a new meaning, so a suppression or a search for it can never match something else.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/DiagnosticDescriptorsTests.cs:RetiredDiagnosticIds_AreNeverDeclaredAgainAsync</tests>
  public static readonly System.Collections.Immutable.ImmutableArray<string> RETIRED_IDS = [
    "WHIZ003", "WHIZ005", "WHIZ017", "WHIZ020", "WHIZ023", "WHIZ042", "WHIZ050", "WHIZ051", "WHIZ052", "WHIZ057", "WHIZ611", "WHIZ803", "WHIZ810", "WHIZ813",
  ];

  private const string CATEGORY = "Whizbang.SourceGeneration";

  /// <summary>The category of the diagnostics about what a receptor does in its own body.</summary>
  private const string RECEPTOR_SAFETY_CATEGORY = "Whizbang.ReceptorSafety";

  /// <summary>
  /// WHIZ001: Info - Receptor discovered during source generation.
  /// </summary>
  /// <docs>operations/diagnostics/whiz001</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_ReportsDiscoveredReceptorsAsync</tests>
  public static readonly DiagnosticDescriptor ReceptorDiscovered = new(
      id: "WHIZ001",
      title: "Receptor Discovered",
      messageFormat: "Found receptor '{0}' handling {1} → {2}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A receptor implementation was discovered and will be registered."
  );

  /// <summary>
  /// WHIZ002: Info - No receptors or perspectives found in the compilation.
  /// Only shows if BOTH IReceptor AND IPerspectiveFor are absent.
  /// Example: BFF with 5 IPerspectiveFor implementations but no IReceptor should NOT warn.
  /// </summary>
  /// <docs>operations/diagnostics/whiz002</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithNoReceptors_GeneratesInfoAsync</tests>
  public static readonly DiagnosticDescriptor NoReceptorsFound = new(
      id: "WHIZ002",
      title: "No Message Handlers Found",
      messageFormat: "No IReceptor or IPerspectiveFor implementations were found in the compilation",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "The source generator did not find any classes implementing IReceptor<TMessage, TResponse> or IPerspectiveFor<TEvent>."
  );

  /// <summary>
  /// WHIZ004: Info - Stream ID property discovered on command.
  /// </summary>
  /// <docs>operations/diagnostics/whiz004</docs>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdGeneratorCoverageTests.cs:Generator_CommandWithGuidStreamIdProperty_GeneratesCommandExtractorsAsync</tests>
  public static readonly DiagnosticDescriptor CommandStreamIdDiscovered = new(
      id: "WHIZ004",
      title: "Command Stream ID Discovered",
      messageFormat: "Found [StreamId] on command {0}.{1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A stream ID property was discovered on a command and will be accessible via PolicyContext."
  );


  /// <summary>
  /// WHIZ006: Warning - Multiple [StreamId] attributes on same type.
  /// </summary>
  /// <docs>operations/diagnostics/whiz006</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdAttributeAnalyzerTests.cs:TwoStreamIds_ReportWhiz006OnTheSecondNamingTheOneUsedAsync</tests>
  public static readonly DiagnosticDescriptor MultipleStreamIdAttributes = new(
      id: "WHIZ006",
      title: "Multiple Stream ID Attributes",
      messageFormat: "Type {0} has multiple [StreamId] attributes. Only the first property '{1}' will be used.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A message type should only have one property marked with [StreamId]. Additional attributes are ignored."
  );

  /// <summary>
  /// WHIZ007: Info - Perspective discovered during source generation.
  /// </summary>
  /// <docs>operations/diagnostics/whiz007</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveDiscoveryGeneratorTests.cs:PerspectiveDiscoveryGenerator_GeneratesDiagnosticForDiscoveredPerspectiveAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveDiscovered = new(
      id: "WHIZ007",
      title: "Perspective Discovered",
      messageFormat: "Found perspective '{0}' listening to {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A perspective implementation was discovered and will be registered. It is informational and reported without a location, so it does not surface as an issue on every declaration in an IDE or a code-quality tool; turn it off for a project in .globalconfig or NoWarn."
  );

  /// <summary>
  /// WHIZ008: Warning - Perspective model may exceed JSONB size thresholds.
  /// </summary>
  /// <docs>operations/diagnostics/whiz008</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveSchemaGeneratorTests.cs:Generator_WithLargePerspective_GeneratesSizeWarningAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveSizeWarning = new(
      id: "WHIZ008",
      title: "Perspective Model Size Warning",
      messageFormat: "Perspective '{0}' model estimated at ~{1} bytes. Consider splitting if approaching 2KB (compression) or 7KB (externalization) thresholds.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Static analysis estimates the perspective model may be large. PostgreSQL JSONB columns have performance cliffs at 2KB (compression) and 7KB (externalization)."
  );

  /// <summary>
  /// WHIZ009: Warning - IEvent implementation missing [StreamId] attribute (commands are not checked).
  /// </summary>
  /// <docs>operations/diagnostics/whiz009</docs>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdGeneratorTests.cs:Generator_WithNoStreamIds_OnEvent_ReportsWarningAsync</tests>
  public static readonly DiagnosticDescriptor MissingStreamIdAttribute = new(
      id: "WHIZ009",
      title: "Missing StreamId Attribute",
      messageFormat: "Event '{0}' has no property or parameter marked with [StreamId]. Stream ID resolution will fail at runtime.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Every IEvent implementation should have exactly one property or constructor parameter marked with [StreamId] to identify the stream. Commands are not checked."
  );

  /// <summary>
  /// WHIZ010: Info - StreamId property discovered during source generation.
  /// </summary>
  /// <docs>operations/diagnostics/whiz010</docs>
  /// <tests>tests/Whizbang.Generators.Tests/StreamIdGeneratorCoverageTests.cs:Generator_EventRecordWithStreamIdOnParameter_GeneratesExtractorAsync</tests>
  public static readonly DiagnosticDescriptor StreamIdDiscovered = new(
      id: "WHIZ010",
      title: "StreamId Discovered",
      messageFormat: "Found [StreamId] on {0}.{1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A stream ID property was discovered and an extractor method will be generated."
  );

  /// <summary>
  /// WHIZ013: Error - [GenerateStreamId] on an init-only [StreamId] property is a silent no-op.
  /// </summary>
  /// <docs>operations/diagnostics/whiz013</docs>
  /// <tests>tests/Whizbang.Generators.Tests/DiagnosticLocationTests.cs:Whiz013_IsReportedAtThePropertyAsync</tests>
  public static readonly DiagnosticDescriptor GenerateStreamIdOnInitOnly = new(
      id: "WHIZ013",
      title: "GenerateStreamId requires a settable StreamId",
      messageFormat: "Type '{0}' has [GenerateStreamId] on the init-only property '{1}'. The framework mints the id at dispatch and writes it back through a generated setter, which cannot target an init-only property, so the id would silently stay empty and dispatch would fail at the outbox. Change '{1}' to a mutable 'get; set;' property.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "[GenerateStreamId] auto-generates the stream id at dispatch; the value is written back via a generated SetStreamId writer that only targets mutable Guid properties. An init-only [StreamId] makes the attribute a silent no-op. Checked on events and commands."
  );

  /// <summary>
  /// WHIZ011: Info - Message type discovered for JSON serialization.
  /// </summary>
  /// <docs>operations/diagnostics/whiz011</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_ReportsDiagnostic_ForDiscoveredMessageTypeAsync</tests>
  public static readonly DiagnosticDescriptor JsonSerializableTypeDiscovered = new(
      id: "WHIZ011",
      title: "JSON Serializable Type Discovered",
      messageFormat: "Found {1} '{0}' - adding to JsonSerializerContext for AOT-compatible serialization",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A message type (ICommand or IEvent), or a type a message carries, was discovered and will be included in the generated JsonSerializerContext. It is informational and reported without a location, so it does not surface as an issue on every declaration in an IDE or a code-quality tool; turn it off for a project in .globalconfig or NoWarn."
  );

  /// <summary>
  /// WHIZ012: Info - Perspective invoker routing generated, reported once per perspective with the events it routes.
  /// </summary>
  /// <docs>operations/diagnostics/whiz012</docs>
  /// <tests>tests/Whizbang.Generators.Tests/DiagnosticLocationTests.cs:InformationalDiagnostics_HaveNoLocationAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveInvokerGenerated = new(
      id: "WHIZ012",
      title: "Perspective Invoker Routing Generated",
      messageFormat: "Generated perspective invoker routing for '{0}' → {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "AOT-compatible routing code was generated to invoke perspectives when events are queued. It is informational and reported without a location, so it does not surface as an issue on every declaration in an IDE or a code-quality tool; turn it off for a project in .globalconfig or NoWarn."
  );

  /// <summary>
  /// WHIZ021: Warning - [WhizbangId] on non-partial struct.
  /// </summary>
  /// <docs>operations/diagnostics/whiz021</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdGeneratorTests.cs:Generator_WithNonPartialStruct_ProducesDiagnosticAsync</tests>
  public static readonly DiagnosticDescriptor WhizbangIdMustBePartial = new(
      id: "WHIZ021",
      title: "WhizbangId Must Be Partial",
      messageFormat: "[WhizbangId] on {0} requires the struct to be declared as 'partial'",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "The [WhizbangId] attribute can only be used on partial structs to allow source generation."
  );

  /// <summary>
  /// WHIZ022: Info - Topic filter discovered for command.
  /// </summary>
  /// <docs>operations/diagnostics/whiz022</docs>
  /// <tests>tests/Whizbang.Generators.Tests/TopicFilterGeneratorTests.cs:Generator_ReportsEachDiscoveredFilterAtItsAttributeAsync</tests>
  public static readonly DiagnosticDescriptor TopicFilterDiscovered = new(
      id: "WHIZ022",
      title: "Topic Filter Discovered",
      messageFormat: "Found topic filter '{1}' on command '{0}'",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A topic filter was discovered on a command and will be included in the generated registry."
  );

  /// <summary>
  /// WHIZ024: Warning - Duplicate WhizbangId type name in different namespace.
  /// </summary>
  /// <docs>operations/diagnostics/whiz024</docs>
  /// <tests>tests/Whizbang.Generators.Tests/DiagnosticLocationTests.cs:Whiz024_IsReportedAtTheAttributeAsync</tests>
  public static readonly DiagnosticDescriptor WhizbangIdDuplicateName = new(
      id: "WHIZ024",
      title: "Duplicate WhizbangId Type Name",
      messageFormat: "WhizbangId type '{0}' exists in multiple namespaces ({1} and {2}). This may cause confusion. Set SuppressDuplicateWarning = true to suppress.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Multiple WhizbangId types with the same name exist in different namespaces."
  );

  /// <summary>
  /// WHIZ029: Warning - Two [WhizbangId] attributes for the same id disagree on AcceptAnyVersion.
  /// </summary>
  /// <docs>operations/diagnostics/whiz029</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdAcceptAnyVersionTests.cs:RoutesThatDisagree_KeepTheUuidV7RuleAndReportWhiz029AtTheOptInAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdVersionsTests.cs:AcceptAnyVersionAgainstAList_TakesTheListAndReportsWhiz029Async</tests>
  public static readonly DiagnosticDescriptor WhizbangIdAcceptAnyVersionDisagrees = new(
      id: "WHIZ029",
      title: "WhizbangId AcceptAnyVersion Disagrees",
      messageFormat: "AcceptAnyVersion = true on this [WhizbangId] is ignored: another [WhizbangId] for '{0}' does not set it, so the id accepts {1} only. Set AcceptAnyVersion the same on every [WhizbangId] for this id.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "The same strongly-typed id is declared through more than one [WhizbangId] (the type, a property or a parameter), and only some of them set AcceptAnyVersion. The generated id takes the versions the others accept (UUIDv7, or their Versions list), whatever order the attributes are found in."
  );

  /// <summary>
  /// WHIZ048: Warning - A [WhizbangId] Versions list is narrowed by another [WhizbangId] for the same id (#2516).
  /// </summary>
  /// <docs>operations/diagnostics/whiz048</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdVersionsTests.cs:RoutesThatDisagree_TakeTheCommonVersionsAndReportWhiz048AtTheNarrowedListAsync</tests>
  public static readonly DiagnosticDescriptor WhizbangIdVersionsNarrowed = new(
      id: "WHIZ048",
      title: "WhizbangId Versions Narrowed",
      messageFormat: "The Versions on this [WhizbangId] are narrowed: the [WhizbangId] declarations for '{0}' list different versions, so the id accepts the ones they have in common, {1}. List the same Versions on every [WhizbangId] for this id.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "The same strongly-typed id is declared through more than one [WhizbangId] (the type, a property or a parameter), and they list different Versions (an omitted Versions is UUIDv7). The generated id accepts only the versions every declaration lists, whatever order the attributes are found in."
  );

  /// <summary>
  /// WHIZ039: Error - A [WhizbangId] writes both AcceptAnyVersion = true and Versions (#2516).
  /// </summary>
  /// <docs>operations/diagnostics/whiz039</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdVersionsTests.cs:AcceptAnyVersionAndVersions_ReportWhiz039AtTheAttributeAsync</tests>
  public static readonly DiagnosticDescriptor WhizbangIdAcceptAnyVersionWithVersions = new(
      id: "WHIZ039",
      title: "WhizbangId AcceptAnyVersion With Versions",
      messageFormat: "This [WhizbangId] for '{0}' writes both AcceptAnyVersion = true and Versions. Write Versions to list the accepted versions, or AcceptAnyVersion = true to accept any non-empty Guid, not both.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "AcceptAnyVersion = true accepts any non-empty Guid and Versions lists the accepted UUID versions; together they contradict each other."
  );

  /// <summary>
  /// WHIZ045: Error - A [WhizbangId] type declares a member named IsAccepted, which the generated id declares (#2516).
  /// </summary>
  /// <docs>operations/diagnostics/whiz045</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdVersionsTests.cs:AnIdThatDeclaresIsAccepted_ReportsWhiz045Async</tests>
  public static readonly DiagnosticDescriptor WhizbangIdDeclaresIsAccepted = new(
      id: "WHIZ045",
      title: "WhizbangId Declares IsAccepted",
      messageFormat: "'{0}' declares a member named IsAccepted, which the generated id declares to say whether its version rule accepts a value. Rename the member.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Every generated WhizbangId declares public static bool IsAccepted(Guid), which the stream-id report and an allow-list id's From use. A member of the same name on the id type, as written, collides with it."
  );

  /// <summary>
  /// WHIZ046: Error - <c>DeriveFrom</c> is called on a pinned [WhizbangId] that refuses UUIDv7, the version it derives
  /// (#2516, #2604). Reported at the call; a pinned id that is never derived is not an error.
  /// </summary>
  /// <docs>operations/diagnostics/whiz046</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdDeriveFromTests.cs:ADeriveFromCall_OnAPinnedIdThatRefusesUuidV7_ReportsWhiz046AtTheCallAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdDeriveFromTests.cs:APinnedIdThatRefusesUuidV7_WithNoDeriveFromCall_StaysQuietAsync</tests>
  public static readonly DiagnosticDescriptor WhizbangIdDerivesARefusedVersion = new(
      id: "WHIZ046",
      title: "DeriveFrom On A WhizbangId That Refuses UUIDv7",
      messageFormat: "'{0}.DeriveFrom' derives a UUIDv7, but '{0}' accepts only {1}, so its own From would refuse every id it derives. Add UuidVersions.V7 to its Versions, or create these ids another way.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "DeriveFrom(handling, purpose) derives every id as a UUIDv7 from the id type's pin. Called on a pinned id whose Versions leave out version 7, it would derive values that id's own From, Parse and JSON reader refuse, so the call is an error. The pin alone is not: a pinned id that is never derived reports nothing."
  );

  /// <summary>
  /// WHIZ043: Error - A [WhizbangId] accepts no UUID version (#2516).
  /// </summary>
  /// <docs>operations/diagnostics/whiz043</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdVersionsTests.cs:EmptyVersions_ReportWhiz043Async</tests>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdVersionsTests.cs:RoutesWithNoVersionInCommon_ReportWhiz043Async</tests>
  public static readonly DiagnosticDescriptor WhizbangIdAcceptsNoVersion = new(
      id: "WHIZ043",
      title: "WhizbangId Accepts No Version",
      messageFormat: "'{0}' accepts no UUID version: {1}. List at least one version in Versions, the same on every [WhizbangId] for this id.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A strongly-typed id must accept at least one UUID version through From, Parse, the explicit cast and JSON. Its Versions list is empty, or the [WhizbangId] declarations for it (the type, a property, a parameter) list no version in common."
  );

  /// <summary>
  /// WHIZ044: Error - A [WhizbangId] Versions value has bits outside versions 1 to 8 (#2516).
  /// </summary>
  /// <docs>operations/diagnostics/whiz044</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdVersionsTests.cs:VersionsWithBitsOutsideOneToEight_ReportWhiz044Async</tests>
  public static readonly DiagnosticDescriptor WhizbangIdVersionsOutOfRange = new(
      id: "WHIZ044",
      title: "WhizbangId Versions Outside 1 To 8",
      messageFormat: "'{0}' lists bits {1} in Versions that name no UUID version. Use the UuidVersions flags (V1 to V8) only.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Each UuidVersions flag is the bit of its version number, 1 to 8. A cast such as (UuidVersions)1 or a bit above 8 names no version and would otherwise be dropped without a word, leaving an id that accepts fewer versions than written."
  );

  /// <summary>
  /// WHIZ025: Warning - TopicFilter attribute on non-ICommand type.
  /// </summary>
  /// <docs>operations/diagnostics/whiz025</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/TopicFilterTargetAnalyzerTests.cs:ATopicFilterOnAnEvent_ReportsWhiz025Async</tests>
  public static readonly DiagnosticDescriptor TopicFilterOnNonCommand = new(
      id: "WHIZ025",
      title: "TopicFilter On Non-Command",
      messageFormat: "[TopicFilter] on type '{0}' which does not implement ICommand. Filter will be ignored.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "The [TopicFilter] attribute can only be used on types implementing ICommand."
  );

  /// <summary>
  /// WHIZ026: Info - No topic filters found in assembly.
  /// </summary>
  /// <docs>operations/diagnostics/whiz026</docs>
  /// <tests>tests/Whizbang.Generators.Tests/TopicFilterGeneratorTests.cs:Generator_ReportsNoFiltersFoundWithoutALocationAsync</tests>
  public static readonly DiagnosticDescriptor NoTopicFiltersFound = new(
      id: "WHIZ026",
      title: "No Topic Filters Found",
      messageFormat: "No [TopicFilter] attributes were found in the compilation. TopicFilterRegistry will not be generated.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "The source generator did not find any commands with [TopicFilter] attributes. Reported without a location, because it concerns the whole compilation rather than any one declaration."
  );

  /// <summary>
  /// WHIZ027: Info - Perspective runner generated for perspective with model.
  /// </summary>
  /// <docs>operations/diagnostics/whiz027</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerGeneratorTests.cs:PerspectiveRunnerGenerator_GeneratesDiagnosticAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveRunnerGenerated = new(
      id: "WHIZ027",
      title: "Perspective Runner Generated",
      messageFormat: "Generated perspective runner '{1}' for perspective '{0}'",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A perspective runner implementation was generated for a perspective implementing IPerspectiveFor, IPerspectiveWithActionsFor or IGlobalPerspectiveFor. It is informational and reported without a location, so it does not surface as an issue on every declaration in an IDE or a code-quality tool; turn it off for a project in .globalconfig or NoWarn."
  );

  /// <summary>
  /// WHIZ028: Info - Perspective runner registry generated.
  /// </summary>
  /// <docs>operations/diagnostics/whiz028</docs>
  /// <tests>tests/Whizbang.Generators.Tests/CompilationNoticeDiagnosticTests.cs:Whiz028_ReportsTheRunnerCountAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveRunnerRegistryGenerated = new(
      id: "WHIZ028",
      title: "Perspective Runner Registry Generated",
      messageFormat: "Generated perspective runner registry with {0} runner(s) for zero-reflection lookup (AOT-compatible)",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A static registry was generated to enable zero-reflection perspective runner lookup in PerspectiveWorker. It is reported without a location because it is about the whole compilation, not one declaration; turn it off for a project in .globalconfig or NoWarn."
  );

  /// <summary>
  /// WHIZ030: Error - Event type used in perspective is missing [StreamId] attribute.
  /// </summary>
  /// <docs>operations/diagnostics/whiz030</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveDiscoveryGeneratorTests.cs:PerspectiveDiscoveryGenerator_EventMissingStreamId_ReportsWHIZ030DiagnosticAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveEventMissingStreamId = new(
      id: "WHIZ030",
      title: "Perspective Event Missing StreamId",
      messageFormat: "Event type '{0}' used in perspective '{1}' must have exactly one property marked with [StreamId] attribute",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Events used in perspectives must have a property marked with [StreamId] to identify the stream/aggregate for ordered processing."
  );

  /// <summary>
  /// WHIZ031: Error - Event type has multiple [StreamId] attributes.
  /// </summary>
  /// <docs>operations/diagnostics/whiz031</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveDiscoveryGeneratorTests.cs:PerspectiveDiscoveryGenerator_EventWithMultipleStreamIds_ReportsWHIZ031DiagnosticAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveEventMultipleStreamIds = new(
      id: "WHIZ031",
      title: "Multiple StreamId Attributes",
      messageFormat: "Event type '{0}' has multiple properties marked with [StreamId]. Only one property can be the stream ID.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Each event type can only have one property marked with [StreamId] attribute."
  );

  /// <summary>
  /// WHIZ032: Error - Perspective name collision detected.
  /// </summary>
  /// <docs>operations/diagnostics/whiz032</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerRegistryGeneratorTests.cs:Generator_WithDuplicateNames_EmitsCollisionErrorAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveNameCollision = new(
      id: "WHIZ032",
      title: "Perspective Name Collision",
      messageFormat: "Multiple perspectives found with name '{0}': {1}. Use unique class names.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Two or more perspective classes resolve to the same name, which would cause duplicate switch cases in the runner registry."
  );

  /// <summary>
  /// WHIZ033: Warning - Perspective model missing [StreamId] attribute.
  /// </summary>
  /// <docs>operations/diagnostics/whiz033</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerGeneratorTests.cs:PerspectiveRunnerGenerator_ModelMissingStreamId_EmitsWarningAsync</tests>
  public static readonly DiagnosticDescriptor PerspectiveModelMissingStreamId = new(
      id: "WHIZ033",
      title: "Perspective Model Missing StreamId",
      messageFormat: "Perspective '{0}' will not generate a runner because model '{1}' has no property with [StreamId] attribute",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Perspectives require their model type to have a property marked with [StreamId] to identify the stream."
  );

  // ========================================
  // Service Registration Diagnostics (WHIZ040-049)
  // ========================================

  /// <summary>
  /// WHIZ040: Info - User service discovered during source generation.
  /// Reports when a user-defined interface extending Whizbang interfaces is registered.
  /// </summary>
  /// <docs>operations/diagnostics/whiz040</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ServiceRegistrationGeneratorTests.cs</tests>
  public static readonly DiagnosticDescriptor UserServiceDiscovered = new(
      id: "WHIZ040",
      title: "User Service Discovered",
      messageFormat: "Registered {0} '{1}' as transient service implementing '{2}'",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A user-defined service implementing a Whizbang interface was discovered and will be registered with the DI container. It is informational and reported without a location, so it does not surface as an issue on every declaration in an IDE or a code-quality tool; turn it off for a project in .globalconfig or NoWarn."
  );

  /// <summary>
  /// WHIZ041: Info - Abstract class skipped for service registration.
  /// Reports when an abstract class implementing Whizbang interfaces is skipped.
  /// </summary>
  /// <docs>operations/diagnostics/whiz041</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ServiceRegistrationGeneratorTests.cs</tests>
  public static readonly DiagnosticDescriptor AbstractClassSkipped = new(
      id: "WHIZ041",
      title: "Abstract Class Skipped",
      messageFormat: "Abstract class '{0}' implementing '{1}' skipped for service registration",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "An abstract class implementing a Whizbang interface was skipped because abstract classes cannot be instantiated. It is informational and reported without a location, so it does not surface as an issue on every declaration in an IDE or a code-quality tool; turn it off for a project in .globalconfig or NoWarn."
  );

  // ========================================
  // Test Linking Diagnostics (WHIZ050-069)
  // ========================================

  /// <summary>
  /// WHIZ053: Info - Failed to load code-docs-map.json for VSCode tooling.
  /// </summary>
  /// <docs>operations/diagnostics/whiz053</docs>
  /// <tests>tests/Whizbang.Generators.Component.Tests/MessageRegistryGeneratorCoverageTests.cs:MessageRegistryGenerator_MalformedMapFiles_ReportsInfoDiagnosticsAndStillGeneratesAsync</tests>
  public static readonly DiagnosticDescriptor FailedToLoadDocsMap = new(
      id: "WHIZ053",
      title: "Failed to Load Documentation Map",
      messageFormat: "Could not load code-docs-map.json from documentation repository: {0}. Documentation URLs will not be included in message-registry.json.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "The MessageRegistryGenerator could not load the documentation mapping file for VSCode tooling enhancement."
  );

  /// <summary>
  /// WHIZ054: Info - Failed to load code-tests-map.json for VSCode tooling.
  /// </summary>
  /// <docs>operations/diagnostics/whiz054</docs>
  /// <tests>tests/Whizbang.Generators.Component.Tests/MessageRegistryGeneratorCoverageTests.cs:MessageRegistryGenerator_MalformedMapFiles_ReportsInfoDiagnosticsAndStillGeneratesAsync</tests>
  public static readonly DiagnosticDescriptor FailedToLoadTestsMap = new(
      id: "WHIZ054",
      title: "Failed to Load Tests Map",
      messageFormat: "Could not load code-tests-map.json from documentation repository: {0}. Test counts will not be included in message-registry.json.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "The MessageRegistryGenerator could not load the test mapping file for VSCode tooling enhancement."
  );

  // ========================================
  // Serialization Validation Diagnostics (WHIZ060-069)
  // ========================================

  /// <summary>
  /// WHIZ060: Error - Property uses non-serializable type 'object'.
  /// </summary>
  /// <docs>operations/diagnostics/whiz060</docs>
  /// <tests>tests/Whizbang.Generators.Tests/SerializablePropertyAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor NonSerializablePropertyObject = new(
      id: "WHIZ060",
      title: "Property uses non-serializable type 'object'",
      messageFormat: "Property '{0}' on '{1}' uses type 'object' which cannot be serialized for AOT. Use a concrete type instead.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Properties of type 'object' require runtime reflection for serialization, which is not compatible with AOT."
  );

  /// <summary>
  /// WHIZ061: Error - Property uses non-serializable type 'dynamic'.
  /// </summary>
  /// <docs>operations/diagnostics/whiz061</docs>
  /// <tests>tests/Whizbang.Generators.Tests/SerializablePropertyAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor NonSerializablePropertyDynamic = new(
      id: "WHIZ061",
      title: "Property uses non-serializable type 'dynamic'",
      messageFormat: "Property '{0}' on '{1}' uses type 'dynamic' which cannot be serialized for AOT. Use a concrete type instead.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Properties of type 'dynamic' require runtime reflection for serialization."
  );

  /// <summary>
  /// WHIZ062: Error - Property uses non-serializable interface type.
  /// </summary>
  /// <docs>operations/diagnostics/whiz062</docs>
  /// <tests>tests/Whizbang.Generators.Tests/SerializablePropertyAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor NonSerializablePropertyInterface = new(
      id: "WHIZ062",
      title: "Property uses non-serializable interface type",
      messageFormat: "Property '{0}' on '{1}' uses interface type '{2}' which cannot be serialized for AOT. Use a concrete type or generic collection instead.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Interface properties (without generic parameters) require runtime type discovery."
  );

  /// <summary>
  /// WHIZ063: Error - Nested type contains non-serializable property.
  /// </summary>
  /// <docs>operations/diagnostics/whiz063</docs>
  /// <tests>tests/Whizbang.Generators.Tests/SerializablePropertyAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor NonSerializableNestedProperty = new(
      id: "WHIZ063",
      title: "Nested type contains non-serializable property",
      messageFormat: "Nested type '{0}' (used by '{1}') contains non-serializable property '{2}' of type '{3}'",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Nested types used in messages must also have serializable properties."
  );

  /// <summary>
  /// WHIZ064: Info - A vector property an event reaches stays a JSON array in the stored body, because no stored-vector
  /// path can name it: it is inside a collection element, behind a polymorphic member, or in a type that refers back
  /// to itself (#2624).
  /// </summary>
  /// <docs>operations/diagnostics/whiz064</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextStoredVectorTests.cs:Generator_AVectorInsideACollectionElement_GetsNoPath_AndIsReportedAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextStoredVectorTests.cs:Generator_ATypeThatRefersBackToItself_StopsAtTheCycle_AndIsReportedAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextStoredVectorTests.cs:Generator_AVectorBehindAPolymorphicMember_GetsNoPath_AndIsReportedAsync</tests>
  public static readonly DiagnosticDescriptor VectorStoredAsJsonArray = new(
      id: "WHIZ064",
      title: "Vector stays a JSON array in the stored event body",
      messageFormat: "The vector reached through '{0}' on event '{1}' stays a JSON array in the stored body: {2}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "Vector properties of stored events are packed as binary32 by default, by path. A vector inside a collection element, behind a polymorphic member, or in a type that refers back to itself has no path, so it is stored as JSON numbers. Nothing is lost; it takes more space."
  );

  // ========================================
  // Guid Usage Diagnostics (WHIZ055-057)
  // ========================================

  /// <summary>
  /// WHIZ055: Warning - Guid.NewGuid() detected.
  /// Will be upgraded to Error after Phase 5 migration is complete.
  /// </summary>
  /// <docs>operations/diagnostics/whiz055</docs>
  /// <tests>tests/Whizbang.Generators.Tests/GuidUsageAnalyzerTests.cs:Analyzer_GuidNewGuid_ReportsWHIZ055WarningAsync</tests>
  public static readonly DiagnosticDescriptor GuidNewGuidUsage = new(
      id: "WHIZ055",
      title: "Guid.NewGuid() Usage",
      messageFormat: "Use TrackedGuid.New() or a [WhizbangId] type instead of Guid.NewGuid(). UUIDv4 is not time-ordered; with interception on (the default) this call is replaced with TrackedGuid.New().", // review-checks:allow (the message names the call; it does not make one)
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Guid.NewGuid() creates UUIDv4, which is not time-ordered. With Guid interception on (the default) the call is replaced with TrackedGuid.New(), a UUIDv7 with sub-millisecond precision; write TrackedGuid.New() or a [WhizbangId] type so the code says what it gets. [SuppressGuidInterception] keeps a deliberate v4." // review-checks:allow (the description names the call; it does not make one)
  );

  /// <summary>
  /// WHIZ056: Warning - Guid.CreateVersion7() detected.
  /// Will be upgraded to Error after Phase 5 migration is complete.
  /// </summary>
  /// <docs>operations/diagnostics/whiz056</docs>
  /// <tests>tests/Whizbang.Generators.Tests/GuidUsageAnalyzerTests.cs:Analyzer_GuidCreateVersion7_ReportsWHIZ056WarningAsync</tests>
  public static readonly DiagnosticDescriptor GuidCreateVersion7Usage = new(
      id: "WHIZ056",
      title: "Guid.CreateVersion7() Usage",
      messageFormat: "Use TrackedGuid.New() for sub-millisecond precision instead of Guid.CreateVersion7(); with interception on (the default) this call is replaced with TrackedGuid.New()",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Guid.CreateVersion7() only has millisecond precision. With Guid interception on (the default) the call is replaced with TrackedGuid.New(), which orders within a millisecond by its counter; write TrackedGuid.New() or a [WhizbangId] type so the code says what it gets."
  );

  /// <summary>
  /// WHIZ037: Warning - a Guid built from bytes or a string, or parsed, flows into a message id, an event id or a
  /// [StreamId] member (#2528). Interception cannot reach a constructor or a value from the wire.
  /// </summary>
  /// <docs>operations/diagnostics/whiz037</docs>
  /// <tests>tests/Whizbang.Generators.Tests/NonTimeOrderedIdAnalyzerTests.cs:FlaggedShape_ReportsWHIZ037WarningAsync</tests>
  public static readonly DiagnosticDescriptor NonTimeOrderedIdFlowsIntoId = new(
      id: "WHIZ037",
      title: "A Constructed Or Parsed Guid Flows Into An Id",
      messageFormat: "{0} flows into {1}; event and message ids must be UUIDv7 (time-ordered) and stream ids should be. Mint it with TrackedGuid.New() or a [WhizbangId] type, or derive it from a message id.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A Guid built with new Guid(bytes) or new Guid(\"...\"), or read with Guid.Parse or Guid.TryParse, carries whatever version its source had. Event and message ids that are not UUIDv7 are refused at run time, and a stream id that is not costs index locality. Guid interception cannot reach a constructor or a value from the wire, so this warning names the flow at compile time."
  );

  /// <summary>
  /// WHIZ058: Info - Guid generation call intercepted and replaced with TrackedGuid.New() (#2528).
  /// </summary>
  /// <docs>operations/diagnostics/whiz058</docs>
  /// <tests>tests/Whizbang.Generators.Tests/GuidInterceptorGeneratorTests.cs:Generator_InterceptedCall_ReportsWHIZ058DiagnosticAsync</tests>
  public static readonly DiagnosticDescriptor GuidCallIntercepted = new(
      id: "WHIZ058",
      title: "Guid Call Intercepted",
      messageFormat: "Intercepted {0} at {1}:{2} - replaced with TrackedGuid.New(), a time-ordered UUIDv7",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A Guid generation call was intercepted and replaced with TrackedGuid.New(), a UUIDv7 with counter precision, so the id is time-ordered wherever it is used. Interception is on by default; WhizbangGuidInterceptionEnabled=false turns it off, which is strongly advised against, and [SuppressGuidInterception] keeps one deliberate v4."
  );

  /// <summary>
  /// WHIZ059: Info - Guid interception suppressed via attribute or pragma.
  /// </summary>
  /// <docs>operations/diagnostics/whiz059</docs>
  /// <tests>tests/Whizbang.Generators.Tests/GuidInterceptorGeneratorTests.cs:Generator_SuppressedCall_ReportsWHIZ059DiagnosticAsync</tests>
  public static readonly DiagnosticDescriptor GuidInterceptionSuppressed = new(
      id: "WHIZ059",
      title: "Guid Interception Suppressed",
      messageFormat: "Interception suppressed for {0} at {1}:{2} via {3}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "Guid interception was suppressed by a [SuppressGuidInterception] attribute or #pragma warning disable WHIZ058 directive."
  );

  // ========================================
  // RPC Handler Validation Diagnostics (WHIZ080-089)
  // ========================================

  /// <summary>
  /// WHIZ080: Warning - Multiple handlers detected for RPC message type (with return value).
  /// RPC patterns (LocalInvoke with result) require exactly one handler because we can only return one result.
  /// Multiple handlers are allowed for void receptors (event handlers) but not for RPC (command handlers with response).
  /// Note: Disabled by default pending implementation of key-based RPC handler selection.
  /// Future: Handlers can be decorated with [RpcKey] and RPC calls can specify which handler to use.
  /// </summary>
  /// <docs>operations/diagnostics/whiz080</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorTests.cs:Generator_WithMultipleRpcHandlers_NoWarningWhenDisabledAsync</tests>
  public static readonly DiagnosticDescriptor MultipleHandlersForRpcMessage = new(
      id: "WHIZ080",
      title: "Multiple Handlers for RPC Message",
      messageFormat: "Multiple handlers found for '{0}' which returns a response (found: {1}), but RPC requires exactly one handler",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: false,  // Disabled pending key-based RPC handler selection feature
      description: "When using LocalInvoke<TMessage, TResponse>() (RPC pattern), only one handler can be registered because we need to return a single result. For event-style dispatch where multiple handlers should respond, use IReceptor<TMessage> (void receptor) instead."
  );

  // ========================================
  // Physical Field and Table Storage Diagnostics (WHIZ801-809)
  // ========================================

  /// <summary>
  /// WHIZ801: Error - [VectorField] can only be applied to float[] properties.
  /// </summary>
  /// <docs>operations/diagnostics/whiz801</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFieldAnalyzerTests.cs:AVectorFieldOnAnotherType_ReportsWhiz801Async</tests>
  public static readonly DiagnosticDescriptor VectorFieldInvalidType = new(
      id: "WHIZ801",
      title: "VectorField Invalid Type",
      messageFormat: "[VectorField] on {0}.{1} requires property type float[] or Single[]",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The [VectorField] attribute can only be applied to properties of type float[] (System.Single[])."
  );

  /// <summary>
  /// WHIZ802: Error - [VectorField] dimensions must be positive.
  /// </summary>
  /// <docs>operations/diagnostics/whiz802</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFieldAnalyzerTests.cs:AVectorFieldWithNonPositiveDimensions_ReportsWhiz802Async</tests>
  public static readonly DiagnosticDescriptor VectorFieldInvalidDimensions = new(
      id: "WHIZ802",
      title: "VectorField Invalid Dimensions",
      messageFormat: "[VectorField] on {0}.{1} has invalid dimensions {2}. Dimensions must be a positive integer.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The [VectorField] attribute requires a positive integer for dimensions."
  );

  /// <summary>
  /// WHIZ804: Error - A [PerspectiveTableStorage] value is outside the range PostgreSQL accepts.
  /// </summary>
  /// <docs>operations/diagnostics/whiz804</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveTableStorageAnalyzerTests.cs:AValueOutOfRange_ReportsWhiz804Async</tests>
  public static readonly DiagnosticDescriptor TableStorageValueOutOfRange = new(
      id: "WHIZ804",
      title: "Table storage value out of range",
      messageFormat: "[PerspectiveTableStorage] on '{0}' sets {1} = {2}, which PostgreSQL does not accept: the range is {3} to {4}. Use a value in the range, or a negative value to keep the server's setting.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A perspective table's storage parameters are set by the schema pass at startup, and PostgreSQL refuses a value outside its range, which would fail the pass. The schema generators leave such a value out, and this diagnostic reports it where it is declared. fillfactor accepts 10 to 100, toast_tuple_target 128 to 8160, and each autovacuum scale factor 0 to 100."
  );

  /// <summary>
  /// WHIZ805: Warning - Split mode with no [PhysicalField] is equivalent to JsonOnly.
  /// </summary>
  /// <docs>operations/diagnostics/whiz805</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFieldAnalyzerTests.cs:ASplitModelWithNoPhysicalField_ReportsWhiz805Async</tests>
  public static readonly DiagnosticDescriptor SplitModeNoPhysicalFields = new(
      id: "WHIZ805",
      title: "Split Mode No Physical Fields",
      messageFormat: "Model '{0}' is stored Split but has no [PhysicalField] or [VectorField] property, so it is stored exactly as JsonOnly. Mark the fields that need columns, or use JsonOnly.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Using Split mode without any physical fields is unnecessary. Consider removing [PerspectiveStorage] or adding physical fields."
  );

  /// <summary>
  /// WHIZ807: Info - Model has physical field(s) discovered.
  /// </summary>
  /// <docs>operations/diagnostics/whiz807</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PhysicalFieldDiscoveryTests.cs:Generator_ReportsDiagnostic_WhenPhysicalFieldsDiscoveredAsync</tests>
  public static readonly DiagnosticDescriptor PhysicalFieldsDiscovered = new(
      id: "WHIZ807",
      title: "Physical Fields Discovered",
      messageFormat: "Model '{0}' has {1} physical field(s) in {2} mode",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "Physical fields were discovered on a perspective model and will be included as database columns."
  );

  /// <summary>
  /// WHIZ808: Error - A Split class model with an init-only promoted field cannot be copied.
  /// </summary>
  /// <docs>operations/diagnostics/whiz808</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerSplitInitOnlyTests.cs:AnUncopyableSplitClass_IsWHIZ808Async</tests>
  public static readonly DiagnosticDescriptor SplitClassModelCannotBeCopied = new(
      id: "WHIZ808",
      title: "Split class model cannot be copied",
      messageFormat: "The Split model {0} has an init-only promoted field, which the runner strips and loads through a copy, and {0} cannot be copied: {1}. Make the model a record, make the promoted field settable, or make the class copyable.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A Split model's promoted fields live only in their columns, so the runner strips them before the write and copies the columns back into a model it loads. A class can set an init-only property only while an instance is created, so the runner creates a copy: from a public or internal parameterless constructor, carrying every public property with a public or internal setter. A get-only property that stores a value, or a setter the generated code cannot reach, would be lost."
  );

  // ========================================
  // Vector Dependency Diagnostics (WHIZ070)
  // ========================================

  /// <summary>
  /// WHIZ070: Error - [VectorField] requires Pgvector.EntityFrameworkCore package.
  /// </summary>
  /// <docs>operations/diagnostics/whiz070</docs>
  /// <tests>tests/Whizbang.Generators.Tests/VectorDependencyAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor VectorFieldMissingPackage = new(
      id: "WHIZ070",
      title: "Missing Pgvector.EntityFrameworkCore Package",
      messageFormat: "Property '{0}' uses [VectorField] but Pgvector.EntityFrameworkCore package is not referenced. Add <PackageReference Include=\"Pgvector.EntityFrameworkCore\" Version=\"0.3.0\" /> to your .csproj file.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The [VectorField] attribute requires the Pgvector.EntityFrameworkCore package for vector similarity queries."
  );

  // ========================================
  // Polymorphic Serialization Diagnostics (WHIZ072-079; WHIZ070-071 belong to the EF Core vector checks)
  // ========================================

  /// <summary>
  /// WHIZ072: Info - Polymorphic base type discovered with derived types.
  /// Reports when a base class or interface is discovered with derived types
  /// that will be registered for polymorphic JSON serialization.
  /// </summary>
  /// <docs>operations/diagnostics/whiz072</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithPolymorphicBase_ReportsWHIZ072DiagnosticAsync</tests>
  public static readonly DiagnosticDescriptor PolymorphicBaseTypeDiscovered = new(
      id: "WHIZ072",
      title: "Polymorphic Base Type Discovered",
      messageFormat: "Discovered polymorphic base type '{0}' with {1} derived type(s) for automatic JSON serialization",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "A polymorphic base type was discovered through inheritance tracking. All derived types will be registered for JSON serialization."
  );

  // ========================================
  // MessageTag Attribute Parameter Diagnostics (WHIZ090-099)
  // ========================================

  /// <summary>
  /// WHIZ090: Error - Constructor parameter in MessageTagAttribute subclass does not match any property.
  /// Whizbang's source generators extract attribute values using constructor parameter names.
  /// Parameters must match property names (case-insensitive) for values to be extracted correctly.
  /// </summary>
  /// <docs>operations/diagnostics/whiz090</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageTagParameterAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageTagParameterMismatch = new(
      id: "WHIZ090",
      title: "MessageTag Parameter Naming",
      messageFormat: "Constructor parameter '{0}' in '{1}' does not match any property. Rename to '{2}' to match property '{3}'.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Whizbang's source generators extract attribute values using constructor parameter names. Parameters must match property names (case-insensitive) for values to be extracted correctly."
  );

  // ==========================================================================
  // WHIZ110-112: Pinned identity
  // ==========================================================================

  /// <summary>
  /// WHIZ110: Warning — concrete IMessage (IEvent or ICommand) missing [PinnedId].
  /// Adds a stable identity for the type so it survives namespace restructuring.
  /// </summary>
  /// <docs>operations/diagnostics/whiz110</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PinnedIdAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageMissingPinnedId = new(
      id: "WHIZ110",
      title: "Message Missing [PinnedId]",
      messageFormat: "Message type '{0}' is missing [PinnedId]. Apply the code fix to add a stable pinned identity.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Concrete IEvent and ICommand types should carry [PinnedId] so stored events can survive namespace restructuring. This is a warning, not an error, to allow gradual adoption."
  );

  /// <summary>
  /// WHIZ111: Warning — concrete IPerspectiveFor&lt;&gt; missing [PinnedId].
  /// </summary>
  /// <docs>operations/diagnostics/whiz111</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PinnedIdAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor PerspectiveMissingPinnedId = new(
      id: "WHIZ111",
      title: "Perspective Missing [PinnedId]",
      messageFormat: "Perspective type '{0}' is missing [PinnedId]. Apply the code fix to add a stable pinned identity.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Concrete IPerspectiveFor<> types should carry [PinnedId] so perspective registrations survive namespace restructuring."
  );

  /// <summary>
  /// WHIZ112: Error — [PinnedId] value is not a valid GUID string.
  /// </summary>
  /// <docs>operations/diagnostics/whiz112</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PinnedIdAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor PinnedIdNotAValidGuid = new(
      id: "WHIZ112",
      title: "Invalid [PinnedId] GUID",
      messageFormat: "[PinnedId] value '{0}' on '{1}' is not a valid GUID. Use a value parseable by Guid.Parse (e.g., '00000000-0000-0000-0000-000000000000').",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The [PinnedId] attribute requires its argument to be a parseable GUID string so it can uniquely identify the type across services and environments."
  );

  /// <summary>
  /// WHIZ120: Error — a [PinnedId] type was renamed without acknowledging it in the pinned-type ledger.
  /// </summary>
  /// <docs>operations/diagnostics/whiz120</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PinnedTypeRenameAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor PinnedTypeRenamedWithoutAcknowledgment = new(
      id: "WHIZ120",
      title: "Pinned Type Renamed Without Ledger Acknowledgment",
      messageFormat: "Pinned type '{0}' (id {1}) has CLR name '{2}' but the pinned-type ledger records '{3}'. This is a rename: in .whizbang/pinned-type-ledger.json, add '{3}' to this entry's formerNames and set its clrTypeName to '{2}' so old stored events still resolve to this type.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A pinned type's identity is its PinnedId; its CLR name is a versioned label. When the name changes, the former name must be recorded as an alias in the committed pinned-type ledger so events written under the old name (immutable in the event store) still deserialize to the current type. Renames must be acknowledged, not silently dropped.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ121: Warning — the pinned-type ledger has an entry whose PinnedId is no longer present in the compilation.
  /// </summary>
  /// <docs>operations/diagnostics/whiz121</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PinnedTypeRenameAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor LedgerEntryHasNoLivingType = new(
      id: "WHIZ121",
      title: "Pinned-Type Ledger Entry Has No Living Type",
      messageFormat: "The pinned-type ledger records id {0} ('{1}') but no [PinnedId] type with that id exists in this compilation. The type was removed or its PinnedId changed; prune or reconcile the ledger entry.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "The pinned-type ledger should track exactly the [PinnedId] types in the assembly. An entry with no matching living type indicates a removed type or a changed PinnedId, and its aliases will register against nothing.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ122: Warning — the pinned-type ledger file exists but could not be parsed (malformed JSON).
  /// </summary>
  /// <docs>operations/diagnostics/whiz122</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PinnedTypeRenameAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor PinnedTypeLedgerMalformed = new(
      id: "WHIZ122",
      title: "Pinned-Type Ledger Could Not Be Parsed",
      messageFormat: "The pinned-type ledger '{0}' exists but is not valid JSON, so rename governance (WHIZ120/WHIZ121) is silently disabled for this project. Fix or restore the ledger.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A malformed pinned-type ledger is treated as 'no baseline', which silently disables rename governance: an un-acknowledged rename could then slip through and break deserialization of stored events. The build is not failed (a broken ledger shouldn't block compilation), but the corruption is surfaced so it can be fixed rather than drifting undetected.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  // ==========================================================================
  // WHIZ210-229: Message contract locking
  // ==========================================================================

  /// <summary>
  /// WHIZ210: Error: message changed without a new message contract version (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz210</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractChanged = new(
      id: "WHIZ210",
      title: "Message Changed Without a New Message Contract Version",
      messageFormat: "'{0}' changed since version {1} of message '{2}' was locked: {3}. Give the change a new version that says why, with [InVersions] on the member or [SchemaVersion] on the type, then run 'whizbang contracts lock --new' or 'dotnet build -p:WhizbangLockContracts=new'. If version {1} was never released, 'whizbang contracts lock --update' or 'dotnet build -p:WhizbangLockContracts=update' rewrites it instead.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Services on other versions and events already stored depend on the shape a version was locked with. A change under the same version number leaves them no way to tell the two shapes apart.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ211: Error: message contract version not locked (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz211</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractVersionNotLocked = new(
      id: "WHIZ211",
      title: "Message Contract Version Not Locked",
      messageFormat: "'{0}' is version {1} of message '{2}', which is not locked. Run 'whizbang contracts lock --new' or 'dotnet build -p:WhizbangLockContracts=new', and commit the file it writes.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The message contract lock is the record every later change is compared with, so a version isn't complete until its lock is committed.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ212: Error: messages have no message contract locks (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz212</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractsNeverLocked = new(
      id: "WHIZ212",
      title: "Messages Have No Message Contract Locks",
      messageFormat: "This project declares {0} message(s) and no message contract locks. Run 'whizbang contracts lock --new' or 'dotnet build -p:WhizbangLockContracts=new' once, and commit .whizbang/contracts. To leave the project out of message contract locking, set WhizbangContractLocks to false.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The first lock records every message as it is now. From then on a change to a message needs a new version.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ213: Error: message contract version out of order (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz213</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractVersionSkipped = new(
      id: "WHIZ213",
      title: "Message Contract Version Out of Order",
      messageFormat: "'{0}' is version {1} of message '{2}', but the next version is {3}. Versions go up by one, so a reader knows it has every step between two of them.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A version that was skipped, or that is lower than the latest one locked, leaves a gap no converter can cross.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ214: Error: message contract version needs a reason (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz214</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractReasonMissing = new(
      id: "WHIZ214",
      title: "Message Contract Version Needs a Reason",
      messageFormat: "'{0}' is version {1} of message '{2}' and does not say why. Add Reason = \"...\" to its [SchemaVersion]. Set WhizbangRequireContractReason to false to turn this rule off.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The reason is copied into the message contract lock, where it tells the teams that read the message what the change was for.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ215: Error: message contract lock can't be used (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz215</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractLockUnusable = new(
      id: "WHIZ215",
      title: "Message Contract Lock Can't Be Used",
      messageFormat: "The message contract lock '{0}' can't be used: {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A lock that can't be read is never treated as one that isn't there, because that would let a changed message through.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ216: Error: message contract versions point at each other (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz216</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractVersionLoop = new(
      id: "WHIZ216",
      title: "Message Contract Versions Point at Each Other",
      messageFormat: "'{0}' names a type in [SchemaVersion(typeof(...))] that leads back to '{0}', so no type says which message this is. Let one of them give the message's name.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A type may point at an earlier version of its message, which may point at an earlier one still, but the last of them has to be the message itself.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ217: Error: two types are the same message contract version (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz217</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractVersionClaimedTwice = new(
      id: "WHIZ217",
      title: "Two Types Are the Same Message Contract Version",
      messageFormat: "'{0}' and '{1}' are both version {2} of message '{3}'. Give one of them the next version.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A message and version stand for one shape. With two types for it, which of them a stored message becomes would be chance.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ218: Error: two messages share a pinned id (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz218</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessagePinnedIdShared = new(
      id: "WHIZ218",
      title: "Two Messages Share a Pinned Id",
      messageFormat: "'{0}' and '{1}' have the same [PinnedId]. Give the newer one an id of its own.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A pinned id says which message a type is after it was renamed. Two types with one id leave no way to tell which of them has the history.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ219: Error: locked message was given another name (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz219</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractKeyChanged = new(
      id: "WHIZ219",
      title: "Locked Message Was Given Another Name",
      messageFormat: "'{0}' is locked as message '{1}' and now gives another name. A message keeps the name it was first locked with: use [SchemaVersion(\"{1}\", ...)], or leave the name out.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The name is what other services and stored events know the message by. Under a new name it would be a different message with no history.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ220: Error: type has a locked message's name but not its pinned id (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz220</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessagePinnedIdDiffersFromLock = new(
      id: "WHIZ220",
      title: "Type Has a Locked Message's Name but Not Its Pinned Id",
      messageFormat: "'{0}' has the name of locked message '{1}' but not its pinned id. If it is that message, restore its [PinnedId]. If it is a new one, give it a name of its own with [SchemaVersion(\"...\", 1)].",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Events stored under the name belong to the locked message. A new message that took the name would be handed its history.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ221: Error: locked event has no type (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz221</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractVersionGone = new(
      id: "WHIZ221",
      title: "Locked Event Has No Type",
      messageFormat: "Version {1} of event '{2}' is locked as '{0}', and no type in this project is that version or a later one. Its stored events can't be read without one: restore the type, or record that it was removed with 'whizbang contracts remove {2} --reason \"...\"'.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Events are never deleted with the class that described them. As long as one may be stored, a type that can read it has to exist.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ222: Error: lock command has no mode (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz222</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractLockModeUnknown = new(
      id: "WHIZ222",
      title: "Lock Command Has No Mode",
      messageFormat: "WhizbangLockContracts is '{0}'. Set it to 'new' to lock each changed message as a new version, or to 'update' to rewrite versions that were never released.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Locking a change as a new version and rewriting an unreleased one leave different histories, so neither is assumed.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ223: Info: message contract lock to write (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz223</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractLockContent = new(
      id: "WHIZ223",
      title: "Message Contract Lock To Write",
      messageFormat: "Version {1} of message '{0}' is ready to lock",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "Reported only by a lock command. The build writes the file it carries.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ226: Error: member missing from some versions has no default (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz226</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageMemberNotInEveryVersionNeedsDefault = new(
      id: "WHIZ226",
      title: "Member Missing From Some Versions Has No Default",
      messageFormat: "'{0}.{1}' isn't in every version of its message, so documents without it have to be readable. Make it nullable or give it a default, and don't mark it required.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A version without the member is read into the same class. A required member would refuse it, and a reference with no default would be null where the class says it can't be.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ227: Error: member versions can't be right (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz227</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageMemberVersionsInvalid = new(
      id: "WHIZ227",
      title: "Member Versions Can't Be Right",
      messageFormat: "The versions given for '{0}.{1}' can't be right: {2}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Each [InVersions] on a member names versions from 1 up, in order, that no other one on the member names.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ228: Error: two members have one name (#3372, #3375).
  /// </summary>
  /// <docs>operations/diagnostics/whiz228</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageMemberNameUsedTwice = new(
      id: "WHIZ228",
      title: "Two Members Have One Name",
      messageFormat: "'{0}.{1}' is called '{2}' in version {3}, and '{0}.{4}' in version {5}. Nothing tells whose value an older message holds under it: give one of them another name.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A name belongs to one member for as long as the message exists. A message at version 1 doesn't say its version, so a name that changed hands would put an old value in the wrong member.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ229: Error: inversions outside a message (#3372).
  /// </summary>
  /// <docs>operations/diagnostics/whiz229</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
  public static readonly DiagnosticDescriptor InVersionsOutsideMessage = new(
      id: "WHIZ229",
      title: "InVersions Outside a Message",
      messageFormat: "[InVersions] on '{0}.{1}' has no effect: '{0}' is not a message, and its members are part of whichever message uses it. Version the message instead, and mark a renamed member [FormerName].",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Versions belong to a message. A type used inside several messages would need a different version for each of them.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ234: Error: a member's former name can't be read (#3375).
  /// </summary>
  /// <docs>operations/diagnostics/whiz234</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
  public static readonly DiagnosticDescriptor FormerNameUnreadable = new(
      id: "WHIZ234",
      title: "A Member's Former Name Can't Be Read",
      messageFormat: "'{0}.{1}' can't be read from messages that call it '{2}': generated code can't set it once '{0}' is constructed. Give it a set accessor, or an init accessor in a class that isn't generic.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A message written before a member was renamed is read into it after construction. A member without a setter, or in a struct, would lose the value.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ235: Error: former name can't be right (#3375).
  /// </summary>
  /// <docs>operations/diagnostics/whiz235</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
  public static readonly DiagnosticDescriptor FormerNameInvalid = new(
      id: "WHIZ235",
      title: "A Former Name Can't Be Right",
      messageFormat: "[FormerName] on '{0}.{1}' can't be right: {2}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "[FormerName] gives a member of a type messages carry a name it had before it was renamed. The name has to have been that member's alone. A message's own members use [InVersions].",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ236: Error: removed event has a type (#3375).
  /// </summary>
  /// <docs>operations/diagnostics/whiz236</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor MessageContractRemovedButThere = new(
      id: "WHIZ236",
      title: "Removed Event Has a Type",
      messageFormat: "Event '{0}' is recorded as removed ({1}), and a type in this project still is it. Delete the type, or take the record back with 'whizbang contracts restore {0}'.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A record that says an event was removed while its class is there would hide the class's later deletion.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  // ==========================================================================
  // WHIZ230-233: Reading another service's message as a local type
  // ==========================================================================

  /// <summary>
  /// WHIZ230: Error: type can't represent a message (#3373).
  /// </summary>
  /// <docs>operations/diagnostics/whiz230</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor RepresentsMessageInvalid = new(
      id: "WHIZ230",
      title: "Type Can't Represent a Message",
      messageFormat: "'{0}' can't represent a message: {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A type that stands for another service's message is read in its place, so it has to be a message that can be created, and only that.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ231: Error: two types represent one message (#3373).
  /// </summary>
  /// <docs>operations/diagnostics/whiz231</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor RepresentsMessageTwice = new(
      id: "WHIZ231",
      title: "Two Types Represent One Message",
      messageFormat: "'{0}' and '{1}' both represent {2} of message '{3}'. Keep one of them, or give them different versions.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "One message is read as one type. With two that claim it, which one would be chance.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ232: Warning: represented message is here already (#3373).
  /// </summary>
  /// <docs>operations/diagnostics/whiz232</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor RepresentedMessageIsHere = new(
      id: "WHIZ232",
      title: "Represented Message Is Here Already",
      messageFormat: "'{0}' represents message '{1}', and this project can use the real type '{2}'. The real type is always the one used, so '{0}' is never read.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A type that stands for a message is for a service without the sender's code. Handle the real type, or drop the reference to it.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ233: Error: type can't read the message it represents (#3373).
  /// </summary>
  /// <docs>operations/diagnostics/whiz233</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor RepresentationIncompatible = new(
      id: "WHIZ233",
      title: "Type Can't Read the Message It Represents",
      messageFormat: "'{0}' can't read message '{1}': {2}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The sender's message contract lock says what the message holds. A member this type requires has to be in it, with a type this one can hold.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ118: Error: <c>DeriveFrom</c> is called on a strong id that has no pinned id (#2604).
  /// </summary>
  /// <docs>operations/diagnostics/whiz118</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StrongIdDeriveFromAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor StrongIdDeriveFromNeedsPinnedId = new(
      id: "WHIZ118",
      title: "DeriveFrom on a strong id with no pinned id",
      messageFormat: "'{0}' has no pinned id, so '{0}.DeriveFrom' cannot derive an id that survives a rename. Pin it with [PinnedId(\"<guid>\")] on its declaration, or [WhizbangId(PinnedId = \"<guid>\")] where it is declared.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A strong id derived from a handling is fixed by the id type's pinned id, never its name, so renaming or moving the type keeps the ids it derives. An id type with no pinned id has nothing to derive from; its generated DeriveFrom throws, and a call to it does not compile."
  );

  /// <summary>
  /// WHIZ119: Error: the pinned-type ledger records a strong id whose pinned id no living id carries (#2604).
  /// </summary>
  /// <docs>operations/diagnostics/whiz119</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PinnedStrongIdTests.cs</tests>
  public static readonly DiagnosticDescriptor StrongIdPinnedIdChanged = new(
      id: "WHIZ119",
      title: "A strong id's pinned id is gone from the compilation",
      messageFormat: "The pinned-type ledger records strong id {0} ('{1}') but no [WhizbangId] in this compilation carries that pinned id. Changing a strong id's pinned id changes every id it derives; restore it, or, if the id type was removed on purpose, remove its entry from .whizbang/pinned-type-ledger.json.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A strong id's pinned id is the input every id it derives from a handling is fixed by. A changed pinned id makes a retry across the deploy derive different ids, so the ledger treats it as an error rather than the warning (WHIZ121) a message or perspective entry gets.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ123: Error: the declarations of one strong id pin it differently (#2604).
  /// </summary>
  /// <docs>operations/diagnostics/whiz123</docs>
  /// <tests>tests/Whizbang.Generators.Tests/WhizbangIdDeriveFromTests.cs</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PinnedIdAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor WhizbangIdPinnedIdDisagrees = new(
      id: "WHIZ123",
      title: "A strong id is pinned two ways",
      messageFormat: "Pinned id '{0}' for '{1}' disagrees with '{2}', which another declaration of the same id pins. Pin the id once, or the same way everywhere it is declared.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A strong id can be declared by a struct, a property or a parameter, and pinned by [PinnedId] on the struct or [WhizbangId(PinnedId = ...)] on any declaration. One id has one pinned id: the ids it derives depend on it."
  );

  // ==========================================================================
  // WHIZ124-WHIZ129, WHIZ143: Perspective fan-out from another stream (#2618, #2620)
  // A fan-out (IPerspectiveFanOutFor<TModel, TEvent>) targets the rows whose key column holds a foreign event's
  // stream id. The key is read at build time, so it must be a declared, indexed column that holds a stream id and
  // changes only through the row's own events. The generator leaves out every declaration that breaks a rule.
  // ==========================================================================

  /// <summary>
  /// WHIZ124: Error - a fan-out's Targets does not name one key property of the model (#2618).
  /// </summary>
  /// <docs>operations/diagnostics/whiz124</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:Whiz124_TargetsThatDoNotNameAKeyProperty_IsAnErrorAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:Whiz124_ATargetsThatDoesNotReturnTheKeyDirectly_IsAnErrorAsync</tests>
  public static readonly DiagnosticDescriptor FanOutTargetsNamesNoKey = new(
      id: "WHIZ124",
      title: "Fan-out Targets does not name a key property",
      messageFormat: "Targets on '{0}' does not name a key: write FanOut.By<{1}>(row => row.Key), naming one property of {1}, so the build can read the column the foreign event's rows are found by",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A fan-out's key is read from Targets at build time, to register the column a foreign event's rows are found by. Targets must return FanOut.By<TModel>(row => row.Key) directly (an expression body, a getter that only returns it, or an auto-property initializer), and the selector must read one property off the row. Any other form cannot be read, so the fan-out is never registered."
  );

  /// <summary>
  /// WHIZ125: Error - a fan-out's key is not a physical field (#2618).
  /// </summary>
  /// <docs>operations/diagnostics/whiz125</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:AKeyThatBreaksOneRule_IsReportedForThatRuleAloneAsync</tests>
  public static readonly DiagnosticDescriptor FanOutKeyNotPhysicalField = new(
      id: "WHIZ125",
      title: "Fan-out key is not a physical field",
      messageFormat: "The fan-out key {0}.{1} that '{2}' targets rows by is not a [PhysicalField], so its rows cannot be found by a column. Mark it [PhysicalField].",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A foreign event updates the rows whose key column holds its stream id, with one set-based UPDATE filtered on that column, and a rebuild finds the foreign events of a row by the same value. Both need the key to be a real column, which [PhysicalField] declares."
  );

  /// <summary>
  /// WHIZ126: Error - a fan-out's key has no index (#2618).
  /// </summary>
  /// <docs>operations/diagnostics/whiz126</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:AKeyThatBreaksOneRule_IsReportedForThatRuleAloneAsync</tests>
  public static readonly DiagnosticDescriptor FanOutKeyNotIndexed = new(
      id: "WHIZ126",
      title: "Fan-out key is not indexed",
      messageFormat: "The fan-out key {0}.{1} that '{2}' targets rows by has no [Indexed], so every foreign event would scan the table for its rows. Mark it [Indexed].",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Every foreign event a fan-out receives filters the perspective's table on the key column. Without an index each one reads the whole table, so the key must carry [Indexed]."
  );

  /// <summary>
  /// WHIZ127: Error - a fan-out's key cannot hold a stream id (#2618).
  /// </summary>
  /// <docs>operations/diagnostics/whiz127</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:AKeyThatBreaksOneRule_IsReportedForThatRuleAloneAsync</tests>
  public static readonly DiagnosticDescriptor FanOutKeyCannotHoldStreamId = new(
      id: "WHIZ127",
      title: "Fan-out key cannot hold a stream id",
      messageFormat: "The fan-out key {0}.{1} that '{2}' targets rows by is '{3}', which cannot hold a stream id. A key is a Guid or a strongly typed id over one, nullable or not.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A fan-out targets the rows whose key equals the foreign event's stream id, so the key holds stream ids: a Guid, or a strongly typed id over one. A key of any other type never equals a stream id, and the fan-out would change no row."
  );

  /// <summary>
  /// WHIZ128: Error - a set-based apply assigns a fan-out key (#2618).
  /// </summary>
  /// <docs>operations/diagnostics/whiz128</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:Whiz128_ASetThatAssignsTheKey_IsAnErrorAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:Whiz128_ACollectiveHandlerThatAssignsAFanOutKey_IsAnErrorAsync</tests>
  public static readonly DiagnosticDescriptor FanOutKeyAssigned = new(
      id: "WHIZ128",
      title: "Fan-out key is assigned by a set-based apply",
      messageFormat: "'{0}' assigns {1}.{2}, the key '{3}' targets rows by. A fan-out key changes only through the row's own events; remove the setter, or change the key in the Apply of the row's own event.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A rebuild finds the foreign events that target a row from the key values the row takes while its own events are folded. A set-based apply (a fan-out's Apply or a [CollectiveApplyFor] handler) that assigned the key would move rows without the rebuild seeing it, so live and rebuilt rows would differ.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ129: Error - a fan-out names a type the generated registry cannot reach (#2620).
  /// </summary>
  /// <docs>operations/diagnostics/whiz129</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:Whiz129_AFanOutTheGeneratedRegistryCannotReach_IsAnErrorAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:Whiz129_AFanOutOfAModelOrEventTheRegistryCannotReach_IsAnErrorAsync</tests>
  public static readonly DiagnosticDescriptor FanOutTypeUnreachable = new(
      id: "WHIZ129",
      title: "Fan-out names a type the generated registry cannot reach",
      messageFormat: "The fan-out declared by '{0}' names {1}, which is private or protected, so the fan-out registry generated beside it cannot name it. Make {1} internal or public.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Each fan-out is registered by code generated into the declaring assembly, which casts to the perspective, the model and the foreign event. A private or protected nested type cannot be named there, so the fan-out is left out of the registry and would never apply. Internal and public types are reachable."
  );

  /// <summary>
  /// WHIZ143: Error - a fan-out's foreign event is a collective event (#2620).
  /// </summary>
  /// <docs>operations/diagnostics/whiz143</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveFanOutAnalyzerTests.cs:Whiz143_AFanOutOfACollectiveEvent_IsAnErrorAsync</tests>
  public static readonly DiagnosticDescriptor FanOutOfCollectiveEvent = new(
      id: "WHIZ143",
      title: "Fan-out of a collective event",
      messageFormat: "'{0}' fans out {1}, a collective event. A collective carries its own scope and is applied from its own row; apply it with a [CollectiveApplyFor] handler on {2}, or fan out an event that is not collective.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The collective sink applies a collective event through its [CollectiveApplyFor] handlers, scoped by the scope the event carries; it never applies a collective as a fan-out, so a fan-out of one would be silently ignored. A collective is applied to a model with a [CollectiveApplyFor] handler; a fan-out is for an ordinary event of another stream."
  );

  // ==========================================================================
  // WHIZ160-WHIZ163: Type-name handling (issue #698)
  // Type-name strings are keys all over the framework (clr_type_name, event_type, perspective
  // names, registry JSON). There is exactly one correct rendering per form, produced by the
  // shared helpers (TypeNameUtilities in generators, TypeNameFormatter and
  // EventTypeMatchingHelper at runtime). These rules catch the residue the banned-API layer and
  // the typed keys cannot: a name composed, dissected, compared or assigned by hand. Heuristic by
  // nature, so they ship as warnings.
  // ==========================================================================

  /// <summary>
  /// WHIZ160: Warning — a type name is composed by string concatenation or interpolation with a
  /// CLR or wire separator ('+' between nested types, ", " before an assembly name).
  /// </summary>
  /// <docs>operations/diagnostics/whiz160</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/TypeNameHandlingAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor TypeNameComposedByHand = new(
      id: "WHIZ160",
      title: "Type Name Composed By Hand",
      messageFormat: "This expression composes a type name with the separator '{0}'. Render the form you need with TypeNameFormatter (runtime) or TypeNameUtilities (generators) instead; a local rendering drifts from the key the other side looks up.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Nested types render with '+' in the CLR form and '.' in display strings; the wire form appends ', AssemblyName'. Composing these by hand has silently broken row retention, routing and registry lookups. Use the shared helpers so both sides agree."
  );

  /// <summary>
  /// WHIZ161: Warning — a type name is dissected by hand (Split on ',', IndexOf('+'), Substring,
  /// Replace("global::", ...)) instead of parsed through the shared helpers.
  /// </summary>
  /// <docs>operations/diagnostics/whiz161</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/TypeNameHandlingAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor TypeNameDissectedByHand = new(
      id: "WHIZ161",
      title: "Type Name Dissected By Hand",
      messageFormat: "'{0}' is applied to a type name. Parse it with TypeNameFormatter.Parse / GetSimpleName / GetNamespace (runtime) or TypeNameUtilities (generators) instead; hand parsing misses version decoration, nested '+' and generic arity.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A persisted type name may carry version, culture and public-key decoration, nested-type '+' separators and generic arity. Splitting or trimming it locally reproduces one of those cases and misses the rest."
  );

  /// <summary>
  /// WHIZ162: Warning — two type-name values are compared with ==, !=, or string.Equals instead of
  /// EventTypeMatchingHelper, so a version-decorated name never matches its bare form.
  /// </summary>
  /// <docs>operations/diagnostics/whiz162</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/TypeNameHandlingAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor TypeNamesComparedWithoutTheMatchingHelper = new(
      id: "WHIZ162",
      title: "Type Names Compared Without The Matching Helper",
      messageFormat: "'{0}' and '{1}' are compared as plain strings. A persisted type name may be version-decorated; normalize both sides with EventTypeMatchingHelper.NormalizeTypeName (or resolve through TryResolveType) so the bare and decorated forms agree.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "The wire form of a type name is sometimes carried with assembly version decoration and sometimes bare. Ordinal equality between a persisted name and a registered one therefore fails on a build change; the matching helper normalizes both sides."
  );

  /// <summary>
  /// WHIZ163: Warning — a type-name key (a member or parameter named *ClrTypeName*, *TypeName* or
  /// *EventType*) is assigned from a string built by hand.
  /// </summary>
  /// <docs>operations/diagnostics/whiz163</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/TypeNameHandlingAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor TypeNameKeyAssignedFromAHandBuiltString = new(
      id: "WHIZ163",
      title: "Type-Name Key Assigned From A Hand-Built String",
      messageFormat: "'{0}' is a type-name key but is assigned from a string built by hand. Assign a TypeNameFormatter / TypeNameUtilities result (or a typed key) so the key matches what the other side renders.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Members and parameters that carry a type-name key are looked up by the other side of the framework. A value composed locally (an interpolated or concatenated string) is a second rendering that can drift from the helper's."
  );

  // ==========================================================================
  // WHIZ180: Audit settings the generator cannot register
  // ==========================================================================

  /// <summary>
  /// WHIZ180: Warning - an event type carries [AuditEvent] but generated code cannot name it, so its audit settings are
  /// not registered.
  /// </summary>
  /// <docs>operations/diagnostics/whiz180</docs>
  /// <tests>tests/Whizbang.Generators.Tests/AuditEventRegistryGeneratorTests.cs:Generator_AnUnreachableType_IsReportedNotRegisteredAsync</tests>
  public static readonly DiagnosticDescriptor AuditEventTypeNotRegistrable = new(
      id: "WHIZ180",
      title: "Audit settings of an unreachable event type are not registered",
      messageFormat: "{0} carries [AuditEvent], but generated code cannot name it, so audit decisions will treat it as unattributed. Make it internal or public, or register it with AuditEventRegistry.Register.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Audit decisions read each event type's [AuditEvent] from a registry the generator fills at module load, because Whizbang.Core reads no attribute by reflection. A private or protected nested type cannot be named from the generated registration."
  );

  // ==========================================================================
  // WHIZ181: A [RequiresCapability] receptor the generator cannot register
  // ==========================================================================

  /// <summary>
  /// WHIZ181: Error - a class carries [RequiresCapability] but generated code cannot name it, so the operating state
  /// would not be applied to it (#2714).
  /// </summary>
  /// <docs>operations/diagnostics/whiz181</docs>
  /// <tests>tests/Whizbang.Generators.Tests/RequiresCapabilityRegistryGeneratorTests.cs:Generator_AnUnnameableReceptor_IsReportedNotRegisteredAsync</tests>
  public static readonly DiagnosticDescriptor RequiresCapabilityNotRegistrable = new(
      id: "WHIZ181",
      title: "A [RequiresCapability] receptor cannot be registered",
      messageFormat: "{0} carries [RequiresCapability], but generated code cannot name it, so its capability would never be checked. Make it a non-generic internal or public class.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The operating state is applied to a receptor from a registry the generator fills at module load, because Whizbang.Core reads no attribute by reflection. A private or protected nested class, or an open generic one, cannot be named from the generated registration, and a receptor whose external effect is never gated must not build."
  );

  // ==========================================================================
  // WHIZ183-WHIZ193: Named locks (#1390)
  // ==========================================================================

  /// <summary>
  /// WHIZ183: A [LockDefinition] class must be a top-level partial class.
  /// </summary>
  /// <docs>operations/diagnostics/whiz183</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_ADefinitionThatIsNotPartial_IsReportedAsync</tests>
  public static readonly DiagnosticDescriptor LockDefinitionNotPartial = new(
      id: "WHIZ183",
      title: "A [LockDefinition] class must be a top-level partial class",
      messageFormat: "{0} carries [LockDefinition], but the generator can only add its Definition to a top-level, non-generic partial class. Declare it 'public sealed partial class'.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A lock is referenced by its type everywhere; the generator writes the type's static Definition into the class itself, which needs a partial, top-level, non-generic declaration."
  );

  /// <summary>
  /// WHIZ184: A lock definition is invalid.
  /// </summary>
  /// <docs>operations/diagnostics/whiz184</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_AnInvalidDefinition_IsReportedWithItsProblemAsync</tests>
  public static readonly DiagnosticDescriptor LockDefinitionInvalid = new(
      id: "WHIZ184",
      title: "A lock definition is invalid",
      messageFormat: "Lock definition {0} is invalid: {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A lock's name is its stored identity and must not be blank; only a semaphore has more than one permit; Lease and WaitTimeout must be positive TimeSpan texts. The definition is checked when it is built so it never fails at its first use."
  );

  /// <summary>
  /// WHIZ185: Two lock definitions share a name.
  /// </summary>
  /// <docs>operations/diagnostics/whiz185</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_TwoDefinitionsWithOneName_AreReportedAsync</tests>
  public static readonly DiagnosticDescriptor LockNameNotUnique = new(
      id: "WHIZ185",
      title: "Two lock definitions share a name",
      messageFormat: "{0} and {1} are both named '{2}'; a lock's name is its stored identity and must be unique",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Holdings are stored by lock name. Two definitions with one name would share keys while disagreeing about kind, order or lease."
  );

  /// <summary>
  /// WHIZ186: Two lock definitions share an Order.
  /// </summary>
  /// <docs>operations/diagnostics/whiz186</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_TwoDefinitionsWithOneOrder_AreReportedAsync</tests>
  public static readonly DiagnosticDescriptor LockOrderTie = new(
      id: "WHIZ186",
      title: "Two lock definitions share an Order",
      messageFormat: "{0} and {1} share Order {2}; give every lock its own Order so the acquisition order is total",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A later step may only take a lock with a higher Order than every lock its operation holds, which prevents deadlock only when the order is total; a tie makes it partial."
  );

  /// <summary>
  /// WHIZ187: A lock use cannot be registered.
  /// </summary>
  /// <docs>operations/diagnostics/whiz187</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_AnInvalidUse_IsReportedWithItsProblemAsync</tests>
  public static readonly DiagnosticDescriptor LockUseInvalid = new(
      id: "WHIZ187",
      title: "A lock use cannot be registered",
      messageFormat: "{0}: {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A [TakesLock], [ReleasesLock] or [RequiresLock] the generator cannot register would be silently ignored at run time, so every problem it can see (a missing or unreadable key or operation property, an operation id that is not a Guid, a session lock taken declaratively, an event taking a lock, a mode or a permit count the lock does not allow) stops the build."
  );

  /// <summary>
  /// WHIZ188: A lock use waits without a timeout.
  /// </summary>
  /// <docs>operations/diagnostics/whiz188</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_AWaitWithNoTimeout_IsReportedAsync</tests>
  public static readonly DiagnosticDescriptor LockWaitWithoutTimeout = new(
      id: "WHIZ188",
      title: "A lock use waits without a timeout",
      messageFormat: "{0} waits for lock {1} on contention, but neither the use nor the lock names a WaitTimeout",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A wait is bounded: a use that resolves to Wait must say how long, on the use or on its definition (3.1 of the plan)."
  );

  /// <summary>
  /// WHIZ189: A command's locks disagree about contention.
  /// </summary>
  /// <docs>operations/diagnostics/whiz189</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_MixedContention_IsAWarningAsync</tests>
  public static readonly DiagnosticDescriptor LockMixedContention = new(
      id: "WHIZ189",
      title: "A command's locks disagree about contention",
      messageFormat: "{0} takes {1} with different contention policies; the whole acquire waits only when every lock resolves to Wait, otherwise it is refused at once",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A multi-lock acquire is one all-or-nothing call with one policy, so mixing Wait and Reject behaves as Reject."
  );

  /// <summary>
  /// WHIZ190: A command takes one read-write lock both shared and exclusive.
  /// </summary>
  /// <docs>operations/diagnostics/whiz190</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_TakingOneLockSharedAndExclusive_IsReportedAsync</tests>
  public static readonly DiagnosticDescriptor LockUpgrade = new(
      id: "WHIZ190",
      title: "A command takes one read-write lock both shared and exclusive",
      messageFormat: "{0} takes lock {1} both shared and exclusive; a shared holding is never upgraded",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Two readers upgrading is the textbook deadlock, so a shared holding is never upgraded to exclusive (D11)."
  );

  /// <summary>
  /// WHIZ191: A fenced step takes a lock out of order.
  /// </summary>
  /// <docs>operations/diagnostics/whiz191</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_AFencedStepTakingALowerOrder_IsReportedAsync</tests>
  public static readonly DiagnosticDescriptor LockStepOrder = new(
      id: "WHIZ191",
      title: "A fenced step takes a lock out of order",
      messageFormat: "{0} requires lock {1} (Order {2}) and takes lock {3} (Order {4}); a later step may only take a lock with a higher Order than the locks its operation holds",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A fenced step runs while its operation holds the required lock; taking a lower-ordered lock then can wait in a cycle no single acquire sees."
  );

  /// <summary>
  /// WHIZ192: A saga's lock is invalid.
  /// </summary>
  /// <docs>operations/diagnostics/whiz192</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_AnInvalidSagaLock_IsReportedAndNotRegisteredAsync</tests>
  public static readonly DiagnosticDescriptor SagaLockInvalid = new(
      id: "WHIZ192",
      title: "A saga's lock is invalid",
      messageFormat: "[HoldsLock] on {0} cannot be registered: {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A saga holds a lock for its life or over a range of its hooks (5 of the plan); a declaration the generator cannot register would leave the saga running without the lock."
  );

  /// <summary>
  /// WHIZ193: A saga takes a step-range lock out of order.
  /// </summary>
  /// <docs>operations/diagnostics/whiz193</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_AStepRangeLockOrderedBelowALifetimeLock_IsReportedAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs:Generator_TwoStepRangesSharingAStep_WithTheLaterOneOrderedLower_IsReportedAsync</tests>
  public static readonly DiagnosticDescriptor SagaLockOrder = new(
      id: "WHIZ193",
      title: "A saga takes a step-range lock out of order",
      messageFormat: "{0} takes lock {1} (Order {2}) at hook '{3}' while it holds lock {4} (Order {5}); a step range's lock must have a higher Order than every lock the run holds when it starts",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A run's id is the operation for all its locks, so the run-time order rule refuses a step range whose lock is ordered at or below a lock the run already holds; the build reports it instead."
  );

  // ==========================================================================
  // WHIZ194: Keyed perspectives (#3013)
  // ==========================================================================

  /// <summary>
  /// WHIZ194: Error - a keyed perspective or its model cannot be generated (#3013).
  /// </summary>
  /// <docs>operations/diagnostics/whiz194</docs>
  /// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs:Generator_ARouteOneWithNoRowKey_ReportsWhiz194AndGeneratesNoRunnerAsync</tests>
  public static readonly DiagnosticDescriptor KeyedPerspectiveCannotBeGenerated = new(
      id: "WHIZ194",
      title: "Keyed perspective cannot be generated",
      messageFormat: "Keyed perspective '{0}' over '{1}' cannot be generated: {2}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A keyed perspective's runner, table and typed lookups are built from its model's [StreamId] and [RowKey] properties and from a RowKey(TEvent) method per IRouteOne event. When one of them is missing or cannot be used, no runner is generated and the build fails with the reason."
  );

  /// <summary>
  /// WHIZ205: Error - a keyed perspective in a project that uses the Dapper driver, which has no keyed store (#3013).
  /// </summary>
  /// <docs>operations/diagnostics/whiz205</docs>
  /// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs:Generator_AKeyedPerspectiveOnTheDapperDriver_ReportsWhiz205Async</tests>
  public static readonly DiagnosticDescriptor KeyedPerspectiveNeedsEFCoreDriver = new(
      id: "WHIZ205",
      title: "Keyed perspective needs the EF Core PostgreSQL driver",
      messageFormat: "Keyed perspective '{0}' over '{1}' needs the EF Core PostgreSQL driver: this project uses the Dapper driver, which has no keyed store, table or typed lookups",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A keyed perspective's composite-keyed table, its store and its typed lookups are provided by Whizbang.Data.EFCore.Postgres. A project that references a Dapper driver and not the EF Core PostgreSQL driver would build, then fail when the perspective's runner asks for a store no driver registered, so the build refuses it instead."
  );

  // ==========================================================================
  // WHIZ182: An external-effect decorator the generator cannot write
  // ==========================================================================

  /// <summary>
  /// WHIZ182: Error - <c>AddExternalEffect&lt;T&gt;</c> names a type the generator cannot decorate (#2714).
  /// </summary>
  /// <docs>operations/diagnostics/whiz182</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ExternalEffectDecoratorGeneratorTests.cs:Generator_AnUndecoratableType_IsReportedAsync</tests>
  public static readonly DiagnosticDescriptor ExternalEffectNotDecoratable = new(
      id: "WHIZ182",
      title: "An external-effect decorator cannot be generated",
      messageFormat: "AddExternalEffect<{0}> cannot gate {0}: {1}",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "AddExternalEffect<T> routes every call on T through the external-effect gate with a decorator generated at compile time. T must be an interface generated code can name, and every member must be a method without ref, out or in parameters or returns and without type parameters, a property, or an event."
  );

  // ==========================================================================
  // WHIZ900: Perspective sync in receptor safety
  // ==========================================================================

  /// <summary>
  /// WHIZ900: Error: WaitForStreamAsync/WaitAsync called inside an Inline-stage receptor.
  /// This will deadlock the work coordinator because the single-threaded coordinator cannot
  /// process perspective commits while blocked by the synchronous wait.
  /// </summary>
  /// <docs>operations/diagnostics/whiz900</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveSyncInReceptorAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor PerspectiveSyncInInlineReceptor = new(
      id: "WHIZ900",
      title: "Perspective Sync in Inline Receptor",
      messageFormat: "Receptor '{0}' calls {1} but fires at Inline stage '{2}'. This will deadlock. Use [FireAt(LifecycleStage.{3})] or event enrichment.",
      category: RECEPTOR_SAFETY_CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "Calling WaitForStreamAsync, WaitAsync or WaitForAppliedAsync inside an Inline-stage receptor deadlocks the work coordinator. Use a Detached stage instead. IsCaughtUpAsync does not wait and is not reported."
  );

  // ==========================================================================
  // WHIZ901-903: Reading a stream's model as of its latest events (#2640)
  // ==========================================================================

  /// <summary>
  /// WHIZ901: Warning: a request for <c>IStreamModel&lt;TModel&gt;</c> of a model that has no stream model, because it
  /// is not the model of exactly one perspective keyed by a single stream. The generator registers none for it, so the
  /// request fails when it is resolved.
  /// </summary>
  /// <docs>operations/diagnostics/whiz901</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamModelRequestAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor StreamModelUnavailable = new(
      id: "WHIZ901",
      title: "No stream model exists for this model",
      messageFormat: "IStreamModel<{0}> is not registered: {1}. Read it through a lens instead, or give it a single-stream perspective of its own.",
      category: RECEPTOR_SAFETY_CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A stream model folds one stream's events onto the row of the one perspective keyed by that stream. A global (multi-stream) perspective keys its rows by a partition, a model two perspectives maintain has two folds, and a model with no [StreamId] property has no runner, so none of them is registered.",
      customTags: WellKnownDiagnosticTags.CompilationEnd
  );

  /// <summary>
  /// WHIZ902: Warning: a receptor reads its own message's stream through a lens, which answers with the row as the
  /// perspective last wrote it and can miss the stream's latest events.
  /// </summary>
  /// <docs>operations/diagnostics/whiz902</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/OwnStreamLensReadAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor OwnStreamLensRead = new(
      id: "WHIZ902",
      title: "Receptor reads its own stream through a lens",
      messageFormat: "Receptor '{0}' reads the stream of {1} through a lens, which may not hold that stream's latest events yet. Inject IStreamModel<{2}> and call GetAsync to read the model as of every committed event, scoped to the caller as the lens's default scope is.",
      category: RECEPTOR_SAFETY_CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A perspective applies a stream's events after they are committed, so a lens read of the receptor's own stream can miss the events the stream's earlier messages appended. A command validated against that row can be refused although it is valid. IStreamModel folds the stream's committed and pending events onto the row instead, and its GetAsync applies the caller's scope as the lens's default scope does (GetUnscopedAsync reads across scopes)."
  );

  /// <summary>
  /// WHIZ903: Warning: <c>[AwaitPerspectiveSync]</c> on a receptor of a command. A local send never waits before a
  /// command's receptor, and the inbox holds the command until the perspective catches up; the stream model reads the
  /// stream's latest events without waiting either way.
  /// </summary>
  /// <docs>operations/diagnostics/whiz903</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveSyncOnCommandReceptorAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor PerspectiveSyncOnCommandReceptor = new(
      id: "WHIZ903",
      title: "[AwaitPerspectiveSync] on a command receptor",
      messageFormat: "Receptor '{0}' handles the command '{1}': [AwaitPerspectiveSync] does not wait before it on a local send, and on the inbox it holds the command until the perspective catches up. Inject {2} and call GetAsync to read the stream's model as of every committed event without waiting.",
      category: RECEPTOR_SAFETY_CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A command has no perspective that applies it. The dispatcher's local path never waits before a command's receptor, so a local sender gets no wait at all, and the inbox path waits for the stream's tracked events, which ties the command's latency to the perspective's backlog and holds the stream while it waits. A command receptor that must see its stream's earlier events reads IStreamModel, which folds them onto the stored row without waiting."
  );

  /// <summary>
  /// WHIZ014: Warning — a discovered receptor takes a constructor parameter dependency injection is
  /// very unlikely to supply, so registering it risks an un-constructible descriptor.
  /// </summary>
  /// <docs>operations/diagnostics/whiz014</docs>
  /// <remarks>
  /// <para>
  /// Deliberately a HEURISTIC, and deliberately a warning. A source generator cannot know what a
  /// given application registers — <c>Action&lt;T&gt;</c> and <c>ILogger&lt;T&gt;</c> are both just
  /// parameter types to it — so constructibility genuinely cannot be decided at compile time. What it
  /// CAN spot is the shape that is essentially never registered: a delegate, or a bare
  /// primitive/string. Those signal a receptor meant to be constructed by hand.
  /// </para>
  /// <para>
  /// It earns its place because the failure is so disproportionate. The container validates every
  /// registered descriptor when the provider is built with validation enabled, so ONE
  /// un-constructible receptor aborts construction of the ENTIRE provider — every service in the
  /// assembly — and the runtime error names the receptor without ever explaining why it was
  /// registered. This trades an inexplicable startup crash for a message at the declaration site.
  /// </para>
  /// <para>
  /// Silenced by <c>[SuppressReceptorRegistration]</c>, which is also the fix: it declares that the
  /// owner constructs this receptor, skipping DI registration while leaving discovery and routing
  /// intact.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/ReceptorRegistrationSuppressionTests.cs</tests>
  public static readonly DiagnosticDescriptor ReceptorLikelyNotInjectable = new(
      id: "WHIZ014",
      title: "Receptor May Not Be Constructible by Dependency Injection",
      messageFormat: "Receptor '{0}' takes constructor parameter '{1}' of type '{2}', which dependency injection is unlikely to supply. If it is constructed by hand, mark it [SuppressReceptorRegistration]; otherwise register that dependency. An un-constructible receptor aborts the ENTIRE service provider under container validation, not just itself.",
      category: RECEPTOR_SAFETY_CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Receptor discovery registers every IReceptor implementation. A receptor whose constructor takes a delegate or a bare primitive is almost certainly built by its owner rather than resolved, and registering it leaves a descriptor the container cannot construct. Because container validation fails the whole provider on the first such descriptor, one of these takes down every service in the assembly. Mark it [SuppressReceptorRegistration] to declare manual construction, or register the missing dependency. This is a heuristic (a generator cannot know what an application registers), so it warns rather than errors."
  );

  /// <summary>
  /// WHIZ500: Warning - a service constructed inside a DI factory omits an injectable parameter.
  /// </summary>
  /// <docs>operations/diagnostics/whiz500</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/DiFactoryConstructionAnalyzerTests.cs:OmittingAnOptionalDependencyInsideAFactoryIsReportedAsync</tests>
  /// <remarks>
  /// The container is not building this object; the registration is. Anything the author does not
  /// pass is defaulted by the compiler, so the dependency is null at run time with no error
  /// anywhere. That is how a decorator shipped with its logger and instance provider absent in
  /// every composed application while every unit test passed.
  /// </remarks>
  public static readonly DiagnosticDescriptor DiFactoryOmitsDependency = new(
      id: "WHIZ500",
      title: "Hand-constructed service omits an injectable dependency",
      messageFormat: "'{0}' is constructed without '{1}' ({2}), which will be null at run time",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A service built with new inside a DI factory silently defaults any omitted parameter. Supply it from the provider, or pass null explicitly so the omission is a visible decision rather than an oversight."
  );

  /// <summary>
  /// WHIZ501: Info - a constructor declares an optional injected (interface-typed) parameter.
  /// </summary>
  /// <docs>operations/diagnostics/whiz501</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/OptionalInjectedParameterAnalyzerTests.cs:AnOptionalInterfaceParameterIsReportedAsync</tests>
  /// <remarks>
  /// This declaration is what makes silent omission possible at a construction site. Reported as
  /// information rather than a warning because the existing surface is large, and a rule that turns
  /// an established codebase red on first build gets suppressed globally and then catches nothing.
  /// </remarks>
  public static readonly DiagnosticDescriptor OptionalInjectedParameter = new(
      id: "WHIZ501",
      title: "Optional injected dependency",
      messageFormat: "'{0}' is an optional injected dependency of '{1}' and will be null wherever it is not passed",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "Make the parameter required and register a default with TryAdd, so a construction site cannot drop the dependency and a missing registration fails loudly instead of silently."
  );

  /// <summary>
  /// WHIZ502: Error - a registration hosts the transport consumer worker outside <c>AddTransportConsumer</c> (#3144).
  /// </summary>
  /// <docs>operations/diagnostics/whiz502</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/TransportConsumerHostingAnalyzerTests.cs:AddWhizbangWorker_OfTheConsumer_IsReportedAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/TransportConsumerHostingAnalyzerTests.cs:AddWhizbangWorker_WithAFactoryThatBuildsTheConsumer_IsReportedOnceAsync</tests>
  /// <remarks>
  /// <c>AddTransportConsumer</c> is the one registration that brings what the worker depends on; a host that registers
  /// the worker itself failed container validation on the first dependency it lacked, or ran without health, readiness
  /// and broker filtering once it registered just enough. An error, because no correct host needs the other path.
  /// </remarks>
  public static readonly DiagnosticDescriptor TransportConsumerHostedByHand = new(
      id: "WHIZ502",
      title: "Transport consumer worker hosted outside AddTransportConsumer",
      messageFormat: "'{0}' is registered by '{1}', which skips what it depends on (its resilience and processing options, receptor invoker, inbox channel, broker filtering, health checks and readiness). Call AddTransportConsumer() to consume the destinations routing derives, or AddTransportConsumer([destinations]) to consume the ones this host names.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The transport consumer worker is hosted by AddTransportConsumer, which registers everything it needs. Registering it any other way, by type argument, a factory that builds it, or typeof, leaves the host to fail container validation on the first missing dependency, or to run without health checks, readiness and broker filtering."
  );

  /// <summary>
  /// WHIZ049: Error - a model declares <c>[SoftDeleteMarker]</c> on more than one member (#3063).
  /// </summary>
  /// <remarks>
  /// A model maps one pre-upgrade deletion marker to framework state, once, by the one-time backfill. A second marker
  /// would be silently ignored, so the records it marks would stay live.
  /// </remarks>
  /// <docs>operations/diagnostics/whiz049</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/SoftDeleteMarkerAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor DuplicateSoftDeleteMarker = new(
      id: "WHIZ049",
      title: "A model declares more than one soft-delete marker",
      messageFormat: "'{0}' declares [SoftDeleteMarker] on '{1}' and on '{2}'; a model maps one pre-upgrade deletion marker to framework state. Keep the marker the model's deletions were recorded in and remove the attribute from the other.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "The one-time soft-delete backfill reads one member per model to decide which records were deleted before the upgrade. A second marker would be ignored, and the records only it marks would stay live."
  );

  /// <summary>
  /// WHIZ015: Warning - a message type is generic, so the generators skip it.
  /// </summary>
  /// <docs>operations/diagnostics/whiz015</docs>
  /// <remarks>
  /// An open generic type has no closed form generated code can name, so the dispatcher, the message
  /// catalog, the topic registry and the serialization context leave it out (#1481). Before this, the
  /// generators emitted the open type literally and the project failed to build with errors pointing
  /// into generated files. A closed form a receptor handles is still routed for local dispatch, but it
  /// has no generated serializer, so it cannot cross a transport.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/GenericMessageTypeAnalyzerTests.cs</tests>
  public static readonly DiagnosticDescriptor GenericMessageType = new(
      id: "WHIZ015",
      title: "Generic message types are not supported",
      messageFormat: "Message type '{0}' is generic, so the source generators skip it: it is not in the message catalog, the topic registry or the serialization context, and it cannot be sent across a transport. Declare a non-generic message type instead.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "Generated code must name a closed type, and an open generic message type has none. The generators leave it out rather than emit code that cannot compile. A closed form handled by a receptor is routed for local dispatch only."
  );

  /// <summary>
  /// WHIZ016: Warning - <c>[StreamId(Override = true)]</c> where no base type declares a <c>[StreamId]</c>.
  /// </summary>
  /// <docs>operations/diagnostics/whiz016</docs>
  /// <remarks>
  /// The option says a derived stream id replaces an inherited one on purpose, which is what keeps WHIZ006 quiet
  /// (#1833). With nothing inherited it replaces nothing; it is reported so it cannot linger after a base type stops
  /// declaring a stream id. The marked property is still the stream id.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdAttributeAnalyzerTests.cs:AnOverrideWithNothingToOverride_ReportsWhiz016OnTheAttributeAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdAttributeAnalyzerTests.cs:TheAnalyzer_DeclaresWhiz016AsAWarningAsync</tests>
  public static readonly DiagnosticDescriptor StreamIdOverrideWithNothingToOverride = new(
      id: "WHIZ016",
      title: "Stream ID Override Has Nothing to Override",
      messageFormat: "Type {0} marks '{1}' as a [StreamId] override, but no base type declares a [StreamId] to override",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "[StreamId(Override = true)] says a derived stream id replaces an inherited one on purpose. When no base type declares a [StreamId], there is nothing to replace; remove Override = true."
  );

  /// <summary>
  /// WHIZ018: Error - <c>[StreamId(InheritFrom = ...)]</c> lists a type that is not a strong id (#2072).
  /// </summary>
  /// <docs>operations/diagnostics/whiz018</docs>
  /// <remarks>
  /// A source message's stream-id type is reported only for a strong id, so a listed Guid, string or other type can
  /// never match and the entry does nothing.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdInheritFromAnalyzerTests.cs:AListedTypeThatIsNotAStrongId_ReportsWhiz018Async</tests>
  public static readonly DiagnosticDescriptor InheritFromNotAStrongId = new(
      id: "WHIZ018",
      title: "Stream ID Inherits From A Type That Is Not A Strong ID",
      messageFormat: "InheritFrom on {1}.{2} lists '{0}', which is not a strong id ([WhizbangId] or IWhizbangId); a source's stream-id type is only ever a strong id, so this entry never matches. List only strong-id types.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "[StreamId(InheritFrom = ...)] names the strong-id types whose stream a cascaded message may inherit. A source whose stream id is not a strong id is always accepted, so only strong-id types belong in the list."
  );

  /// <summary>
  /// WHIZ019: Error - <c>[StreamId(InheritFrom = ...)]</c> on a stream id that is not a strong id (#2072).
  /// </summary>
  /// <docs>operations/diagnostics/whiz019</docs>
  /// <remarks>
  /// Only a strong-id stream id refuses a source of another id type; a Guid stream id inherits any source's stream, so
  /// the option would have no effect.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdInheritFromAnalyzerTests.cs:InheritFromOnAStreamIdThatIsNotAStrongId_ReportsWhiz019Async</tests>
  public static readonly DiagnosticDescriptor InheritFromOnAStreamIdThatIsNotAStrongId = new(
      id: "WHIZ019",
      title: "InheritFrom On A Stream ID That Is Not A Strong ID",
      messageFormat: "{0}.{1} sets InheritFrom, but its type '{2}' is not a strong id; a stream id that is not a strong id inherits any source's stream, so InheritFrom has no effect. Remove InheritFrom, or make {1} a [WhizbangId] type.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "[StreamId(InheritFrom = ...)] lets a strong-id stream id inherit the stream of a source with another id type. On a stream id that is not a strong id it does nothing."
  );

  /// <summary>
  /// WHIZ034: Warning - <c>[StreamId(InheritFrom = ...)]</c> lists the stream id's own type (#2072).
  /// </summary>
  /// <docs>operations/diagnostics/whiz034</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdInheritFromAnalyzerTests.cs:ListingTheStreamIdsOwnType_ReportsWhiz034Async</tests>
  public static readonly DiagnosticDescriptor InheritFromListsTheStreamIdsOwnType = new(
      id: "WHIZ034",
      title: "InheritFrom Lists The Stream ID's Own Type",
      messageFormat: "InheritFrom on {0}.{1} lists '{2}', the stream id's own type, which is always accepted. Remove it from the list.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "A strong-id stream id always inherits the stream of a source with the same id type, so listing its own type in InheritFrom changes nothing."
  );

  /// <summary>
  /// WHIZ035: Warning - a message implements <c>IHasStreamId</c> and its <c>[StreamId]</c> is a strong id (#2072).
  /// </summary>
  /// <docs>operations/diagnostics/whiz035</docs>
  /// <remarks>
  /// The dispatcher writes a generated or inherited stream id through <c>IHasStreamId</c> when a message implements it,
  /// so the strong-id <c>[StreamId]</c> is never written by the dispatcher and its <c>InheritFrom</c> never applies.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdInheritFromAnalyzerTests.cs:IHasStreamIdWithAStrongIdStreamId_ReportsWhiz035Async</tests>
  public static readonly DiagnosticDescriptor HasStreamIdOverStrongIdStreamId = new(
      id: "WHIZ035",
      title: "IHasStreamId Is Written Instead Of A Strong-ID Stream ID",
      messageFormat: "{0} implements IHasStreamId and its [StreamId] '{1}' is a strong id; the dispatcher writes generated and inherited stream ids through IHasStreamId, so '{1}' is not written and its InheritFrom does not apply. Remove IHasStreamId, or make the [StreamId] a Guid.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "IHasStreamId is the explicit runtime contract and wins over the generated setter. With a strong-id [StreamId] the two disagree: the stream id the dispatcher writes is not the one the message is routed by."
  );

  /// <summary>
  /// WHIZ036: Error - a type gets <c>[StreamId]</c> from two or more sources naming different properties and declares none
  /// of its own (#1908).
  /// </summary>
  /// <docs>operations/diagnostics/whiz036</docs>
  /// <remarks>
  /// The sources are interfaces the type implements and the stream id its base type resolves to. One property named by
  /// several of them is one source. Depth defines no winner between two interfaces, or between an interface and a base
  /// class, so the type has no stream id and no extractor; the fix is to say which one it is with a <c>[StreamId]</c> on
  /// the type itself.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdAmbiguityAnalyzerTests.cs:TwoInterfacesNamingDifferentProperties_ReportWhiz036Async</tests>
  /// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamIdAmbiguityAnalyzerTests.cs:TheAnalyzer_DeclaresWhiz036AsAnErrorAsync</tests>
  public static readonly DiagnosticDescriptor AmbiguousInheritedStreamId = new(
      id: "WHIZ036",
      title: "Stream ID Is Ambiguous",
      messageFormat: "{0} gets [StreamId] from more than one source naming different properties ({1}) and declares none of its own, so it has no stream id. Declare [StreamId] on the property of {0} that is its stream id.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Error,
      isEnabledByDefault: true,
      description: "A type that inherits [StreamId] from two interfaces, or from an interface and a base class, that name different properties has no single stream id. Declaring [StreamId] on the type itself settles which one it is."
  );

  /// <summary>
  /// WHIZ099: Info - MessageJsonContextGenerator ran, and how many message types it found.
  /// </summary>
  /// <docs>operations/diagnostics/whiz099</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_NoMessageTypes_ReportsDiagnosticWithZeroCountAsync</tests>
  public static readonly DiagnosticDescriptor MessageJsonContextRunning = new(
      id: "WHIZ099",
      title: "MessageJsonContextGenerator Running",
      messageFormat: "MessageJsonContextGenerator invoked for assembly '{0}' with {1} message type(s)",
      category: "Whizbang.SourceGeneration",
      defaultSeverity: DiagnosticSeverity.Info,
      isEnabledByDefault: true,
      description: "Reports that the generator ran and how many message types it found. It is reported without a location "
          + "because it is about the whole compilation, not one declaration; turn it off for a project in "
          + ".globalconfig or NoWarn."
  );

}
