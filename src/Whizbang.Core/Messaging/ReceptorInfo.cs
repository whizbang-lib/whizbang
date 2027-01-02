// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Contains metadata about a receptor for AOT-compatible invocation.
/// Used by <see cref="IReceptorRegistry"/> to provide compile-time discovered receptor information.
/// </summary>
/// <remarks>
/// The source generator categorizes receptors at compile time, so there's no need to store
/// FireAtStages here - the registry lookup already includes the stage.
/// </remarks>
/// <param name="MessageType">The message type this receptor handles.</param>
/// <param name="ReceptorId">Unique identifier for this receptor (typically the type name).</param>
/// <param name="InvokeAsync">
/// Pre-compiled delegate for AOT-compatible invocation.
/// Parameters: (service provider for scoped resolution, message object, source envelope for debugging/logging, caller info from dispatch site, cancellation token)
/// Returns: The receptor's return value (null for void receptors, IEvent for event-producing receptors).
/// The service provider should be from a scope created by the invoker.
/// </param>
/// <param name="SyncAttributes">
/// Optional list of perspective sync attributes from the receptor class.
/// When present, the invoker will await perspective sync before invoking the receptor.
/// </param>
/// <param name="CallerInfo">
/// Optional caller info captured from the dispatch site.
/// Populated by the invoker from the envelope's first Current hop before invocation.
/// </param>
/// <param name="FireDuringReplay">
/// Whether this receptor is fully idempotent — i.e., should fire for every applied event
/// during Replay and Rebuild, including events that were already processed in a prior run.
/// Set to true when the receptor is decorated with <see cref="ReceptorIdempotentAttribute"/>
/// with <c>AlwaysFire = true</c>. Default is false — receptors fire only for new events
/// during Replay/Rebuild (driven by <see cref="ILifecycleContext.IsNewEvent"/>).
/// </param>
/// <param name="IsIdempotent">
/// Whether this receptor has declared itself safe to re-invoke for the same event id via
/// <see cref="ReceptorIdempotentAttribute"/> — regardless of the <c>AlwaysFire</c> value.
/// The <see cref="ReceptorInvoker"/>'s double-fire guardrail consults this flag: a receptor
/// that has already fired for a message is normally skipped, but an idempotent receptor is
/// allowed through. Distinct from <see cref="FireDuringReplay"/>, which only flips when
/// <c>AlwaysFire = true</c>.
/// </param>
/// <param name="IsOnceAcrossServices">
/// Whether this receptor runs once for a message across every service that registers it, set when it
/// is decorated with <see cref="ReceptorOnceAcrossServicesAttribute"/>. By default a prior invocation
/// stops a receptor only in the service that recorded it; with this flag, one from any service does.
/// </param>
/// <param name="RuntimeInstance">
/// The receptor instance behind a RUNTIME registration (<see cref="IReceptorRegistry.Register{TMessage}"/>),
/// null for a compile-time receptor. One instance registered at several stages is one handler: the
/// invoker uses this to recognize, at PreOutbox, a runtime receptor that already ran when the message
/// was dispatched locally.
/// </param>
/// <param name="DefaultRouting">
/// The receptor's <c>[DefaultRouting]</c>, if it declares one: where a message it returns goes when the
/// message carries no route of its own. A cascade from a lifecycle stage applies it, as a local call does.
/// </param>
/// <param name="ReceptorType">
/// The receptor class, which a receptor interceptor is asked about before the receptor runs. Generated entries set it;
/// a runtime registration leaves it null and is identified by <paramref name="RuntimeInstance"/>'s type instead.
/// </param>
/// <param name="RunOnRepair">
/// Whether this receptor runs for a repaired event this service can prove it never handled, set when it is decorated
/// with <see cref="RunOnRepairAttribute"/>. Default false: a repaired event never runs the receptor (#2273).
/// </param>
/// <docs>fundamentals/receptors/lifecycle-receptors</docs>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
/// <docs>fundamentals/security/security#receptor-permission-gate</docs>
/// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Messaging/ReceptorInvokerInterceptorTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerRepairTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerLongRunningTests.cs</tests>
public sealed record ReceptorInfo(
    Type MessageType,
    string ReceptorId,
    Func<IServiceProvider, object, IMessageEnvelope, ICallerInfo?, CancellationToken, ValueTask<object?>> InvokeAsync,
    IReadOnlyList<ReceptorSyncAttributeInfo>? SyncAttributes = null,
    ICallerInfo? CallerInfo = null,
    bool FireDuringReplay = false,
    bool IsIdempotent = false,
    bool IsOnceAcrossServices = false,
    object? RuntimeInstance = null,
    Dispatch.DispatchModes? DefaultRouting = null,
    Type? ReceptorType = null,
    bool RunOnRepair = false
) {
  /// <summary>
  /// The receptor's long-running declaration (<see cref="LongRunningAttribute"/>, or what a runtime registration
  /// stated), null when it declares none. An inbox dispatch whose inline stage runs a declared receptor keeps its row
  /// leased for the declaration's maximum instead of the default renewal cap (#3427).
  /// </summary>
  /// <docs>fundamentals/receptors/long-running-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerLongRunningTests.cs</tests>
  public LongRunningDeclaration? LongRunning { get; init; }
}

/// <summary>
/// Contains the extracted data from an <see cref="AwaitPerspectiveSyncAttribute"/> on a receptor.
/// </summary>
/// <remarks>
/// This record stores the attribute data in a form suitable for runtime use.
/// </remarks>
/// <param name="PerspectiveType">The type of perspective to wait for.</param>
/// <param name="EventTypes">Optional event types to filter. Null means all events.</param>
/// <param name="TimeoutMs">The raw timeout in milliseconds. Use -1 for default.</param>
/// <param name="FireBehavior">The behavior when sync completes or times out.</param>
/// <docs>fundamentals/perspectives/perspective-sync</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerTests.cs:InvokeAsync_ReceptorWithSyncAttribute_AwaitsBeforeInvokingAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerTests.cs:InvokeAsync_SyncAttribute_PassesCorrectOptionsToAwaiterAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerTests.cs:InvokeAsync_MultipleSyncAttributes_AwaitsAllInOrderAsync</tests>
public sealed record ReceptorSyncAttributeInfo(
    Type PerspectiveType,
    IReadOnlyList<Type>? EventTypes,
    int TimeoutMs,
    SyncFireBehavior FireBehavior
) {
  /// <summary>
  /// Gets the effective timeout in milliseconds that will be used for sync.
  /// </summary>
  /// <remarks>
  /// Returns <see cref="TimeoutMs"/> if explicitly set (not -1),
  /// otherwise returns <see cref="AwaitPerspectiveSyncAttribute.DefaultTimeoutMs"/>.
  /// </remarks>
  public int EffectiveTimeoutMs => TimeoutMs == -1 ? AwaitPerspectiveSyncAttribute.DefaultTimeoutMs : TimeoutMs;
}
