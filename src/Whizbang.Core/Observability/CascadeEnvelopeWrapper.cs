// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Observability;

/// <summary>
/// Lightweight wrapper that delegates to a source envelope but overrides DispatchContext
/// with IsDefaultDispatch = true. Used by cascade paths to signal that only default-stage
/// receptors should fire during the cascade.
/// </summary>
/// <docs>fundamentals/dispatcher/dispatcher#cascade-default-dispatch</docs>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherStageFireTests.cs</tests>
internal sealed class CascadeEnvelopeWrapper(IMessageEnvelope inner) : IMessageEnvelope {
  private readonly IMessageEnvelope _inner = inner;

  /// <summary>
  /// The id of the cascaded message this wrapper carries into a nested local dispatch. The wrapper
  /// reports the inbound message's <see cref="MessageId"/> and handler, so without an anchor a receptor
  /// handling the cascaded message would derive the same emission ids as the top-level handler and its
  /// emissions would be silently deduplicated. Emissions made through this wrapper derive from the anchor
  /// instead (see <see cref="Messaging.EmissionIdentity"/>). Null only when the cascade had no source.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherEmissionIdentityTests.cs</tests>
  public Guid? EmissionAnchor { get; init; }

  /// <summary>
  /// The id of the cascaded message this wrapper is handed to the receptors of: what they return is caused by
  /// that message, not by the wrapped one, which is its parent. Null when the wrapper stands for the wrapped
  /// message itself (a nested local invocation's handling), whose own cause then applies.
  /// </summary>
  /// <docs>fundamentals/messages/cascade-context#returned-message-lineage</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EmissionCauseTests.cs</tests>
  public MessageId? CascadedMessageId { get; set; }

  MessageId IMessageEnvelope.EmissionCause => CascadedMessageId ?? _inner.EmissionCause;

  public int Version => _inner.Version;
  public MessageDispatchContext DispatchContext { get; } = inner.DispatchContext.WithDefaultDispatch();
  public MessageId MessageId => _inner.MessageId;
  public object Payload => _inner.Payload;
  /// <inheritdoc />
  public MessageContractStamp? Contract => _inner.Contract;
  public List<MessageHop> Hops => _inner.Hops;
  // Delegate the per-instance treatment flags (e.g. NoRebroadcast) to the wrapped envelope — wrapping
  // for cascade must not silently drop a fan-out child's flags.
  public Messaging.EventFlags Flags => _inner.Flags;
  public List<ReceptorInvocationRecord>? ReceptorInvocations => _inner.ReceptorInvocations;
  public List<ReceptorInvocationRecord> GetOrCreateReceptorInvocations() => _inner.GetOrCreateReceptorInvocations();
  public void AddHop(MessageHop hop) => _inner.AddHop(hop);
  public DateTimeOffset GetMessageTimestamp() => _inner.GetMessageTimestamp();
  public CorrelationId? GetCorrelationId() => _inner.GetCorrelationId();
  // A child cascaded from the wrapped message is caused BY that message — its causation is the wrapped
  // envelope's own MessageId, NOT the wrapped message's causation (which is the grandparent). Mirrors
  // CascadeContextFactory.FromEnvelope (causation = envelope.MessageId).
  public MessageId? GetCausationId() => _inner.MessageId;
  public JsonElement? GetMetadata(string key) => _inner.GetMetadata(key);
  public ScopeContext? GetCurrentScope() => _inner.GetCurrentScope();

#pragma warning disable CS0618 // Obsolete GetCurrentSecurityContext
  public SecurityContext? GetCurrentSecurityContext() => _inner.GetCurrentSecurityContext();
#pragma warning restore CS0618
}
