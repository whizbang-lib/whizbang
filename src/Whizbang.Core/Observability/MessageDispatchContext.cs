// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Observability;

/// <summary>
/// Immutable context describing how a message was dispatched.
/// Carried on the envelope so lifecycle stages can make routing decisions
/// (e.g., skip PreOutboxInline when LocalDispatch already fired).
/// </summary>
/// <remarks>
/// <para>
/// Added in envelope version 2. Version 1 envelopes that predate this field
/// take the v1 context (Outbox from Local) during deserialization for backward compatibility.
/// </para>
/// <para>
/// <strong>AOT-compatible:</strong> This is a plain record with no reflection.
/// All properties are known at compile time.
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/routing#dispatch-context</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeVersionTests.cs:NewEnvelope_DispatchContext_IsSetAsync</tests>
/// <tests>tests/Whizbang.Core.Tests/Observability/CascadeEnvelopeWrapperTests.cs:DispatchContext_FlipsIsDefaultDispatchTrueAsync</tests>
/// <tests>tests/Whizbang.Core.Tests/Observability/CascadeEnvelopeWrapperTests.cs:DispatchContext_PreservesModeAndSourceFromInnerAsync</tests>
public sealed record MessageDispatchContext {
  /// <summary>
  /// The dispatch mode flags indicating which paths this message takes
  /// (Local, Outbox, Both, EventStoreOnly).
  /// </summary>
  [System.Text.Json.Serialization.JsonPropertyName("m")]
  public required DispatchModes Mode { get; init; }

  /// <summary>
  /// The origin of this message — whether it was dispatched locally,
  /// published to the outbox, or received from the inbox (transport).
  /// </summary>
  [System.Text.Json.Serialization.JsonPropertyName("s")]
  public required MessageSource Source { get; init; }

  /// <summary>
  /// True when this message is in its default dispatch path (cascade from receptor return).
  /// When true, only default-stage receptors fire. Explicit [FireAt] receptors are skipped
  /// by the GetUntypedReceptorPublisher — they fire later via ReceptorInvoker at their
  /// declared lifecycle stage.
  /// </summary>
  [System.Text.Json.Serialization.JsonPropertyName("d")]
  public bool IsDefaultDispatch { get; init; }

  /// <summary>
  /// True on the outbox copy of a message whose local handling was deferred to its scheduled time:
  /// this service handles the copy when it comes back, so the same-service PostInbox skip does not
  /// apply to it (#1401).
  /// </summary>
  /// <docs>fundamentals/dispatcher/dispatch-policy#scheduling</docs>
  [System.Text.Json.Serialization.JsonPropertyName("ld")]
  [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
  public bool LocalDeferred { get; init; }

  /// <summary>
  /// True on an inbox message this service must finish handling before it is done with it (#3241): the inbox worker runs the
  /// message's handlers, those with no <c>[FireAt]</c> included, and completes the row only once they all succeeded. A
  /// handler that fails, or an instance that stops in the middle, leaves the row to be tried again, and dead-lettered when
  /// its attempts run out. Any other inbox message is completed before its PostInbox handlers run.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#completed-after-handling</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerCompletesAfterHandlingTests.cs</tests>
  [System.Text.Json.Serialization.JsonPropertyName("ca")]
  [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
  public bool CompletesAfterHandling { get; init; }

  /// <summary>
  /// The inbox handler this envelope is being dispatched for, when the dispatch is one handler row of an
  /// inbound message. Two handlers of the same message in one service run as separate rows; naming the
  /// handler here lets an emission derive an identity that cannot collide with the sibling handler's
  /// (see <see cref="Messaging.EmissionIdentity"/>). In-process only: the inbox worker stamps it from the
  /// row it is dispatching, and it is never serialized, so persisted and transported envelopes are
  /// unchanged. Null for root dispatches.
  /// </summary>
  [System.Text.Json.Serialization.JsonIgnore]
  public string? HandlerName { get; init; }

  /// <summary>
  /// The scheme the inbox row this envelope is dispatched for records (#2633): how a receptor its handling invokes locally
  /// derives its ids. In-process only, as <see cref="HandlerName"/> is: the inbox worker stamps it from the row, the
  /// scheme the row first ran under or <see cref="HandlingDerivationScheme.SharedWithCaller"/> for a row that records
  /// none. Null for a dispatch that is not an inbox row, which runs under this build's scheme.
  /// </summary>
  /// <docs>fundamentals/identity/whizbang-ids#a-receptor-invoked-locally</docs>
  [System.Text.Json.Serialization.JsonIgnore]
  public HandlingDerivationScheme? DerivationScheme { get; init; }

  /// <summary>
  /// Returns a copy of this context with <see cref="IsDefaultDispatch"/> set to true.
  /// Used by cascade paths to signal that only default-stage receptors should fire.
  /// </summary>
  public MessageDispatchContext WithDefaultDispatch() =>
    this with { IsDefaultDispatch = true };
}
