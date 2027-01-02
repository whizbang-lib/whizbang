// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Value type containing information about a discovered receptor.
/// This record uses value equality which is critical for incremental generator performance.
/// Supports both IReceptor&lt;TMessage, TResponse&gt; and IReceptor&lt;TMessage&gt; (void) patterns.
/// Also supports ISyncReceptor&lt;TMessage, TResponse&gt; and ISyncReceptor&lt;TMessage&gt; (sync) patterns.
/// Enhanced in Phase 2 to include lifecycle stage information from [FireAt] attributes.
/// </summary>
/// <param name="ClassName">Fully qualified class name (e.g., "MyApp.Receptors.OrderReceptor")</param>
/// <param name="MessageType">Fully qualified message type (e.g., "MyApp.Commands.CreateOrder")</param>
/// <param name="ResponseType">Fully qualified response type (e.g., "MyApp.Events.OrderCreated"), or null for void receptors</param>
/// <param name="LifecycleStages">Lifecycle stages at which this receptor should fire (from [FireAt] attributes). Empty if no [FireAt] attributes (defaults to ImmediateDetached).</param>
/// <param name="IsSync">True if this is a sync receptor (ISyncReceptor), false for async receptor (IReceptor).</param>
/// <param name="DefaultRouting">Default dispatch routing from [DefaultRouting] attribute on the receptor class. Null if no attribute.</param>
/// <param name="SyncAttributes">Perspective sync attributes from [AwaitPerspectiveSync] attributes. Empty if no attributes.</param>
/// <param name="HasTraceAttribute">True if receptor class has [WhizbangTrace] attribute for explicit tracing.</param>
/// <param name="IsMessageAnEvent">True if the message type implements IEvent. Used to determine if perspective sync should be generated.</param>
/// <param name="IsPolymorphicMessageType">True if the message type is an interface or non-sealed class, meaning concrete subtypes should be expanded at compile time.</param>
/// <param name="HasFireDuringReplayAttribute">True if receptor class has [FireDuringReplay] attribute, indicating it should fire during replay/rebuild.</param>
/// <param name="IsIdempotent">True if receptor class has [ReceptorIdempotent] (regardless of AlwaysFire value). The receptor is declaring that it is safe to re-invoke for the same event id, so the ReceptorInvoker guardrail should let it fire even when a prior invocation exists in the envelope.</param>
/// <param name="SuppressesRegistration">True if the receptor class carries [SuppressReceptorRegistration], declaring that its owner constructs it by hand. Such a receptor is still discovered and still routed; only the DI registration is skipped, because its constructor takes arguments the container cannot supply. Its routes resolve the owner's instance through SuppressedReceptorRoute and skip the receptor when the owner registered none in DI (#2309). Registering one anyway leaves an un-constructible descriptor, and under container validation a single un-constructible descriptor aborts the ENTIRE service provider rather than just that receptor.</param>
/// <param name="LikelyNotInjectableParameter">"name|type" of the first constructor parameter dependency injection is unlikely to supply (a delegate, or a bare primitive/string), or null when none. Carried as a STRING rather than a symbol so the record keeps value equality — incremental generator caching depends on it, and a Location or ISymbol would defeat that. Drives the WHIZ014 warning, which is suppressed when the receptor opts out of registration.</param>
/// <param name="IsOnceAcrossServices">True if receptor class has [ReceptorOnceAcrossServices]. The receptor runs once for a message across every service that registers it, so the ReceptorInvoker guardrail skips it on a prior invocation recorded by any service rather than only by its own.</param>
/// <param name="Priority">The receptor's [ReceptorPriority], or the middle default (500) when it declares none. Orders the receptors that run for one message (#1412); lower runs first.</param>
/// <param name="NotInjectableLocation">Where the parameter <paramref name="LikelyNotInjectableParameter"/> names is declared, set only when that parameter is set, so WHIZ014 is reported at it (#1429). Only the rare receptor that reports carries a location, so it costs incremental caching nothing on every other receptor.</param>
/// <param name="RunsOnRepair">True if receptor class has [RunOnRepair]: it runs for a repaired event this service can prove it never handled (#2273). Without it a repaired event is state only for the receptor.</param>
/// <param name="LongRunningTicks">The MaxDuration of the receptor's [LongRunning(LongRunningExecution.Inline, ...)] in ticks, or null when it declares none or its declaration is invalid (#3427). Carried as ticks so the record keeps value equality.</param>
/// <param name="LongRunningProblem">What is wrong with the receptor's [LongRunning] declaration, or null when it is valid or absent. Drives WHIZ904.</param>
/// <param name="LongRunningLocation">Where the invalid [LongRunning] is written, set only with <paramref name="LongRunningProblem"/>, so WHIZ904 is reported at it and no other receptor carries a location.</param>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorInfoTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorLongRunningTests.cs</tests>
public sealed record ReceptorInfo(
    string ClassName,
    string MessageType,
    string? ResponseType,
    EquatableArray<string> LifecycleStages,
    bool IsSync = false,
    string? DefaultRouting = null,
    EquatableArray<SyncAttributeInfo>? SyncAttributes = null,
    bool HasTraceAttribute = false,
    bool IsMessageAnEvent = false,
    bool IsPolymorphicMessageType = false,
    bool HasFireDuringReplayAttribute = false,
    bool IsIdempotent = false,
    bool SuppressesRegistration = false,
    string? LikelyNotInjectableParameter = null,
    bool IsOnceAcrossServices = false,
    int Priority = ReceptorInfo.DEFAULT_PRIORITY,
    Microsoft.CodeAnalysis.Location? NotInjectableLocation = null,
    bool RunsOnRepair = false,
    long? LongRunningTicks = null,
    string? LongRunningProblem = null,
    Microsoft.CodeAnalysis.Location? LongRunningLocation = null
) {
  /// <summary>The priority of a receptor that declares none: the middle of the range (ReceptorPriority.DEFAULT).</summary>
  public const int DEFAULT_PRIORITY = 500;

  /// <summary>
  /// True if this is a void receptor (IReceptor&lt;TMessage&gt; or ISyncReceptor&lt;TMessage&gt;), false if it returns a response.
  /// </summary>
  public bool IsVoid => ResponseType is null;

  /// <summary>
  /// True if receptor has no [FireAt] attributes (registered at the default stages, LocalImmediateInline and PostInboxDetached).
  /// </summary>
  public bool HasDefaultStage => LifecycleStages.Length == 0;

  /// <summary>
  /// True if local dispatch (SendAsync, SendManyAsync, LocalInvokeAsync) invokes this receptor as the
  /// message's handler: it has no [FireAt], or it declares LocalImmediateInline, the stage the caller waits for.
  /// A receptor declared only at other stages, LocalImmediateDetached included, is a lifecycle hook (#1392).
  /// </summary>
  public bool FiresOnLocalDispatch => HasDefaultStage
    || LifecycleStages.Any(static stage => stage.EndsWith(".LocalImmediateInline", System.StringComparison.Ordinal));

  /// <summary>
  /// True if receptor has a [DefaultRouting] attribute.
  /// </summary>
  public bool HasDefaultRouting => DefaultRouting is not null;

  /// <summary>
  /// True if receptor has any [AwaitPerspectiveSync] attributes.
  /// </summary>
  public bool HasSyncAttributes => SyncAttributes is { Length: > 0 };
};

/// <summary>
/// Value type containing information about a perspective sync attribute.
/// Uses string representations of types for value equality and serialization.
/// </summary>
/// <param name="PerspectiveType">Fully qualified perspective type name.</param>
/// <param name="EventTypes">Fully qualified event type names, or null for all events.</param>
/// <param name="TimeoutMs">The timeout in milliseconds.</param>
/// <param name="FireBehavior">The fire behavior value (0=FireOnSuccess, 1=FireAlways, 2=FireOnEachEvent).</param>
public sealed record SyncAttributeInfo(
    string PerspectiveType,
    EquatableArray<string>? EventTypes,
    int TimeoutMs,
    int FireBehavior
);
