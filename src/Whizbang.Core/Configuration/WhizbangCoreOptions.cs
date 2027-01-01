// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;
using Whizbang.Core.Tags;
using Whizbang.Core.Tracing;

namespace Whizbang.Core.Configuration;

/// <summary>
/// Configuration options for AddWhizbang() setup.
/// Provides access to subsystem configuration like Tags.
/// </summary>
/// <remarks>
/// <para>
/// Use this class to configure Whizbang behavior at startup through the AddWhizbang() method.
/// Tag processing can be configured via the <see cref="Tags"/> property.
/// </para>
/// <example>
/// <code>
/// services.AddWhizbang(options => {
///   options.Tags.UseHook&lt;SignalTagAttribute, SignalRNotificationHook&gt;();
///   options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
/// });
/// </code>
/// </example>
/// </remarks>
/// <docs>operations/configuration/whizbang-options</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangCoreOptionsTests.cs</tests>
public sealed class WhizbangCoreOptions {
  /// <summary>
  /// Gets the tag system configuration.
  /// </summary>
  /// <remarks>
  /// Use this property to register tag hooks that process messages after successful handling.
  /// </remarks>
  public TagOptions Tags { get; } = new();

  /// <summary>
  /// Gets the consumer-side priority classification (priority step 2): rules by namespace, by type, or by a
  /// predicate that decide the effective priority of received messages. See <see cref="Whizbang.Core.Priority.PriorityOptions"/>.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#declaring-with-tags</docs>
  public Whizbang.Core.Priority.PriorityOptions Priority { get; } = new();

  /// <summary>
  /// Gets the tracing system configuration.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Use this property to configure handler and message tracing.
  /// Tracing supports both OpenTelemetry spans and structured logging.
  /// </para>
  /// <example>
  /// <code>
  /// services.AddWhizbang(options => {
  ///   options.Tracing.Verbosity = TraceVerbosity.Verbose;
  ///   options.Tracing.Components = TraceComponents.Handlers | TraceComponents.Lifecycle;
  ///   options.Tracing.TracedHandlers["ReseedSystemEventHandler"] = TraceVerbosity.Debug;
  /// });
  /// </code>
  /// </example>
  /// </remarks>
  /// <docs>operations/observability/tracing#configuration</docs>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangCoreOptionsTests.cs:Constructor_InitializesTracingOptions_NotNullAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangCoreOptionsTests.cs:Tracing_VerbosityDefaultsToOff_Async</tests>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangCoreOptionsTests.cs:Tracing_CanBeConfigured_Async</tests>
  public TracingOptions Tracing { get; } = new();

  /// <summary>
  /// Gets the service registration configuration for auto-discovered services.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Use this property to control how lenses and perspectives are registered.
  /// These options are passed to the source-generated registration callbacks.
  /// </para>
  /// <example>
  /// <code>
  /// services.AddWhizbang(options => {
  ///   options.Services.IncludeSelfRegistration = false;  // Only register interfaces
  /// });
  /// </code>
  /// </example>
  /// </remarks>
  /// <docs>operations/configuration/service-registration-options</docs>
  public ServiceRegistrationOptions Services { get; } = new();

  /// <summary>
  /// When <see langword="true"/> (the default — turnkey), <see cref="ServiceCollectionExtensions.AddWhizbang"/>
  /// automatically folds in <c>AddWhizbangAspNet()</c> if the Whizbang.Hosting.AspNet assembly is loaded
  /// (health checks + the schema-availability gate wired via startup filters). Set to
  /// <see langword="false"/> to opt out and call <c>AddWhizbangAspNet()</c> yourself — e.g. if you need
  /// to control its position relative to other registrations.
  /// </summary>
  public bool AutoRegisterAspNetHosting { get; set; } = true;

  /// <summary>
  /// When <see langword="true"/> (the default, turnkey), <see cref="ServiceCollectionExtensions.AddWhizbang"/> runs the
  /// registration of every storage provider package that is loaded (#2502), such as Whizbang.Storage.AzureBlob: each of
  /// its features activates when its configuration names an account. Set to <see langword="false"/> to keep a loaded
  /// package inactive, and register what you want from it yourself.
  /// </summary>
  /// <docs>fundamentals/storage/azure-blob#opting-out</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Configuration/StorageProviderTurnkeyTests.cs:AddWhizbang_RunsEveryLoadedStorageProvider_UnlessTheHostOptsOutAsync</tests>
  public bool AutoRegisterStorageProviders { get; set; } = true;

  /// <summary>
  /// Validate at startup that every registered type's constructor can be satisfied. Default true.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A dependency that is declared but never registered produces no error on its own: the container
  /// supplies null and the dependent type runs in a degraded mode nobody chose. This turns that into
  /// a startup failure naming both the missing service and the type that wanted it.
  /// </para>
  /// <para>
  /// The check reads service descriptors and never resolves anything, so it constructs nothing and
  /// fires no factory side effects. Set false for a partial composition that deliberately registers
  /// only a subset, such as a test fixture exercising one worker in isolation.
  /// </para>
  /// </remarks>
  public bool ValidateRegistrations { get; set; } = true;

  /// <summary>
  /// How long graceful shutdown may spend deregistering this instance before giving up.
  /// Default: 15 seconds.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Deregistration is not a single-row delete — it releases <em>every lease this instance holds</em>
  /// (outbox, inbox, perspective events, receptor processing, active streams) before removing the
  /// instance row, all in one call. Its cost therefore scales with how much work the instance had
  /// claimed, which can be tens of thousands of rows on a backlogged service.
  /// </para>
  /// <para>
  /// It is also <strong>all-or-nothing</strong>: the whole thing runs in a single implicit
  /// transaction, so a timeout rolls it back and releases nothing. Setting this too low does not
  /// degrade gracefully — it guarantees the leases stay held until they expire on their own, and
  /// leaves the instance row for stale cleanup.
  /// </para>
  /// <para>
  /// The ceiling is the orchestrator's termination grace period (commonly 30s): overrun it and the
  /// process is hard-killed, losing the clean exit entirely. The default leaves room for the rest of
  /// shutdown. Raise it for services that routinely hold large claim backlogs; lower it only if you
  /// would rather abandon deregistration quickly than delay shutdown.
  /// </para>
  /// </remarks>
  public TimeSpan ShutdownDeregistrationTimeout { get; set; } = TimeSpan.FromSeconds(15);

  /// <summary>
  /// Gets or sets whether tag processing is enabled.
  /// Default: true (process tags after receptor completion).
  /// </summary>
  /// <remarks>
  /// When disabled, no tag hooks will be invoked regardless of registered hooks.
  /// </remarks>
  public bool EnableTagProcessing { get; set; } = true;

  /// <summary>
  /// When a receptor returns a value that is neither a command nor an event, and nothing in this service
  /// handles it (by its exact type, or as a mediator would, by any interface or base type it implements),
  /// the call fails (true, the default) or the value is skipped with a warning (false). #1418.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#mediator-lookup</docs>
  public bool RequireReceptorForReturnedResult { get; set; } = true;

  /// <summary>
  /// Gets or sets the tag processing mode.
  /// Default: <see cref="TagProcessingMode.AfterReceptorCompletion"/>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <see cref="TagProcessingMode.AfterReceptorCompletion"/> processes tags immediately
  /// after the receptor completes, before lifecycle stages.
  /// </para>
  /// <para>
  /// <see cref="TagProcessingMode.AsLifecycleStage"/> processes tags during lifecycle
  /// invocation, after other lifecycle receptors have completed.
  /// </para>
  /// </remarks>
  public TagProcessingMode TagProcessingMode { get; set; } = TagProcessingMode.AfterReceptorCompletion;

  /// <summary>
  /// Gets or sets the default query scope used by <see cref="ILensQuery{TModel}.DefaultScope"/>.
  /// Controls the default level of scope filtering applied to lens queries.
  /// Default: <see cref="QueryScope.Tenant"/>.
  /// </summary>
  /// <remarks>
  /// This setting determines how lens queries filter data when the caller uses
  /// <c>.DefaultScope.Query</c> or <c>.DefaultScope.GetByIdAsync()</c> without
  /// explicitly choosing a scope level.
  /// </remarks>
  /// <docs>fundamentals/lenses/scoped-queries#default-scope</docs>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/DefaultQueryScopeOptionsTests.cs:DefaultQueryScope_DefaultsToTenantAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/DefaultQueryScopeOptionsTests.cs:DefaultQueryScope_CanBeSetToGlobalAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/DefaultQueryScopeOptionsTests.cs:DefaultQueryScope_CanBeSetToAllValuesAsync</tests>
  public QueryScope DefaultQueryScope { get; set; } = QueryScope.Tenant;

  /// <summary>
  /// The engine that runs request-composed queries over perspective rows (#3166, #3177). One setting for every feature it
  /// governs; there are no per-feature switches. Default: <see cref="Querying.QueryEngine.WhizbangSql"/>.
  /// </summary>
  /// <remarks>
  /// Today it governs GraphQL filtering, sorting, paging and projection on generated lens fields:
  /// <see cref="Querying.QueryEngine.WhizbangSql"/> translates them to SQL and runs them on the connection directly, which
  /// runs under native AOT; <see cref="Querying.QueryEngine.EFCore"/> composes them as LINQ for Entity Framework Core, as
  /// before. Read once, when the GraphQL schema is built. Bound from <c>Whizbang:Core:QueryEngine</c>.
  /// </remarks>
  /// <docs>apis/graphql/query-engines</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Querying/PerspectiveScopePredicateTests.cs:TheEngineSwitch_DefaultsToTheWhizbangSqlEngineAsync</tests>
  public Querying.QueryEngine QueryEngine { get; set; } = Querying.QueryEngine.WhizbangSql;

  /// <summary>
  /// Gets or sets whether the Whizbang ASCII art banner is printed to console on startup.
  /// The version log line ("Whizbang v{Version} initialized") always prints regardless.
  /// Default: true.
  /// </summary>
  /// <docs>operations/configuration/whizbang-options#banner</docs>
  /// <remarks>The configuration key is <c>Whizbang:ShowBanner</c>, which binds over this value (#1014).</remarks>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:WhizbangCoreOptions_ShowBanner_ConfigurationOverridesCodeWhenReadableAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:WhizbangCoreOptions_ShowBannerHasOneKey_NotASecondUnderCoreAsync</tests>
  public bool ShowBanner { get; set; } = true;

  /// <summary>
  /// Warning threshold for ImmediateDetached chain depth. Logs a warning when exceeded.
  /// No hard limit — chains run until the queue is empty.
  /// Default: 10.
  /// </summary>
  /// <remarks>
  /// ImmediateDetached receptors may dispatch further events that themselves have ImmediateDetached
  /// receptors, creating chains. This threshold triggers a warning log when chain depth
  /// reaches a multiple of this value, helping identify potentially unbounded chains.
  /// </remarks>
  /// <docs>fundamentals/lifecycle/lifecycle-stages#immediate-async</docs>
  public int ImmediateDetachedChainWarningThreshold { get; set; } = 10;

  /// <summary>
  /// Governs how Whizbang handles rows whose <c>stream_id</c> is
  /// <see cref="System.Guid.Empty"/> (the all-zeros UUID, distinct from NULL).
  /// Default: <see cref="EmptyStreamIdPolicy.Reject"/> — producers see a typed
  /// exception at INSERT time. Operators with legacy producers can flip to
  /// <see cref="EmptyStreamIdPolicy.FallbackToMessageId"/> until the source is
  /// fixed.
  /// </summary>
  /// <remarks>
  /// A production forensic investigation found a single producer wrote hundreds of
  /// silent-stuck rows over 24 h because Empty <c>stream_id</c> bypassed the
  /// <c>r.StreamId ?? r.WorkId</c> NULL-only fallback. The
  /// <see cref="EmptyStreamIdPolicy.Reject"/> default closes that surface
  /// at the producer; the coordinator-side Empty→WorkId recovery is
  /// unconditional so already-stored bad rows can still drain.
  /// </remarks>
  /// <docs>operations/configuration/empty-stream-id-policy</docs>
  public EmptyStreamIdPolicy EmptyStreamIdPolicy { get; set; } = EmptyStreamIdPolicy.Reject;

  /// <summary>
  /// The largest serialized message payload the framework accepts, in bytes. Default 5 MiB; null or zero
  /// turns the limit off.
  /// </summary>
  /// <remarks>
  /// Every consumer of a message materializes its whole payload, so one oversized message can exhaust the
  /// memory of every service that receives it. Checked where the message is serialized, before it is stored
  /// or sent, and thrown as <see cref="Messaging.MessagePayloadTooLargeException"/>. A message type overrides
  /// it with <c>[MaxPayloadSize]</c>, and one dispatch with <c>DispatchOptions.WithMaxPayloadBytes</c>.
  /// </remarks>
  /// <docs>fundamentals/messages/payload-size-limit</docs>
  public long? MaxMessagePayloadBytes { get; set; } = 5L * 1024 * 1024;

  /// <summary>
  /// The fraction of the limit at which a payload is logged and metered as a warning, without being rejected,
  /// so growth is visible before it breaks anything. Default 0.8.
  /// </summary>
  /// <docs>fundamentals/messages/payload-size-limit</docs>
  public double MessagePayloadWarningRatio { get; set; } = 0.8;

  /// <summary>
  /// The sequence integrity of an outgoing event whose type declares none and whose dispatch sets none. Default
  /// <see cref="Messaging.SequenceIntegrity.Bounded"/>. Bound from <c>Whizbang:Core:SequenceIntegrity</c>.
  /// </summary>
  /// <remarks>
  /// An event published before the commit-order stamper reaches it carries no origin position, and a receiver can then
  /// order it only approximately. A bounded hold waits for the stamp, which normally lands within milliseconds and wakes
  /// the outbox at once, and publishes anyway once <see cref="SequenceHoldTime"/> passes.
  /// </remarks>
  /// <docs>fundamentals/messaging/sequence-integrity#the-configured-default</docs>
  public Messaging.SequenceIntegrity SequenceIntegrity { get; set; } = Messaging.SequenceIntegrity.Bounded;

  /// <summary>
  /// The longest a <see cref="Messaging.SequenceIntegrity.Bounded"/> event is held for its stamp when neither its type
  /// nor its dispatch names a hold time. Default 1 second. Bound from <c>Whizbang:Core:SequenceHoldTime</c>.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#the-configured-default</docs>
  public TimeSpan SequenceHoldTime { get; set; } = TimeSpan.FromSeconds(1);

  /// <summary>
  /// The age past which the oldest outbox message held for its stamp is logged as a warning. Default 1 minute. Bound
  /// from <c>Whizbang:Core:SequenceHoldWarningAge</c>.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#watching-held-messages</docs>
  public TimeSpan SequenceHoldWarningAge { get; set; } = TimeSpan.FromMinutes(1);

  /// <summary>
  /// How often each instance measures the age of the oldest outbox message it holds for its stamp. Default 15 seconds;
  /// zero or less turns the measurement off. Bound from <c>Whizbang:Core:SequenceHoldSampleInterval</c>.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#watching-held-messages</docs>
  public TimeSpan SequenceHoldSampleInterval { get; set; } = TimeSpan.FromSeconds(15);

  /// <summary>
  /// The longest a received order-critical event (<see cref="Messaging.SequenceIntegrity.UntilStamped"/>) waits for its
  /// stream's previous published event when the transport delivered the two out of order and this service consumes the
  /// predecessor's type, unless the event's type names its own (<c>[SequenceIntegrity(GapWaitMilliseconds = ...)]</c>).
  /// Default 30 seconds; zero or less turns the wait off. Bound from <c>Whizbang:Core:SequenceGapWait</c>.
  /// </summary>
  /// <remarks>
  /// At the bound the event proceeds, and the read model is corrected by the rewind a late event triggers, so a lost,
  /// at-most-once or filtered predecessor never stalls the stream (#1627).
  /// </remarks>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SequenceGapWaitPolicyTests.cs:OutOfTheBox_AnEventWaitsThirtySecondsForAConsumedPredecessorAsync</tests>
  public TimeSpan SequenceGapWait { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Defines when tag processing occurs in the message dispatch pipeline.
/// </summary>
/// <docs>operations/configuration/whizbang-options#tag-processing-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangCoreOptionsTests.cs:TagProcessingMode_DefaultsToAfterReceptorCompletion_Async</tests>
/// <tests>tests/Whizbang.Core.Tests/Configuration/WhizbangCoreOptionsTests.cs:TagProcessingMode_CanBeSetToAsLifecycleStage_Async</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/DispatcherTagProcessingTests.cs:LocalInvokeAsync_WithLifecycleStageMode_SkipsImmediateProcessingAsync</tests>
public enum TagProcessingMode {
  /// <summary>
  /// Process tags immediately after receptor completes (default).
  /// Tags fire before lifecycle stages like LocalImmediateDetached.
  /// </summary>
  /// <remarks>
  /// Use this mode when tag hooks need to execute as early as possible
  /// after message handling, or when hooks don't depend on lifecycle receptors.
  /// </remarks>
  AfterReceptorCompletion,

  /// <summary>
  /// Process tags as a lifecycle stage (PostLocalImmediateInline).
  /// Use when tag hooks need to run after other lifecycle receptors.
  /// </summary>
  /// <remarks>
  /// Use this mode when tag hooks depend on state changes made by
  /// lifecycle receptors, or when you need hooks to run after all
  /// local lifecycle processing is complete.
  /// </remarks>
  AsLifecycleStage
}
