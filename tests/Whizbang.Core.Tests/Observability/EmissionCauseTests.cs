// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Observability;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

/// <summary>
/// The id an envelope reports as the cause of what is emitted while its message is handled
/// (<see cref="IMessageEnvelope.EmissionCause"/>): the handled message's own id, or the id it is stored
/// under when a dispatch path keeps a separate id for the local run. Never the handled message's causation id.
/// </summary>
/// <docs>fundamentals/messages/cascade-context#returned-message-lineage</docs>
public class EmissionCauseTests {

  [Test]
  public async Task Envelope_WithNoStoredId_ReportsItsOwnIdAsync() {
    IMessageEnvelope envelope = _envelope();

    await Assert.That(envelope.EmissionCause).IsEqualTo(envelope.MessageId);
  }

  [Test]
  public async Task Envelope_StoredUnderAnotherId_ReportsTheStoredIdAsync() {
    var envelope = _envelope();
    var storedId = MessageId.New();
    envelope.StoredMessageId = storedId;

    await Assert.That(((IMessageEnvelope)envelope).EmissionCause).IsEqualTo(storedId);
  }

  [Test]
  public async Task AnEnvelopeThatDoesNotOverrideIt_ReportsItsOwnIdAsync() {
    IMessageEnvelope envelope = new MinimalEnvelope();

    await Assert.That(envelope.EmissionCause).IsEqualTo(envelope.MessageId);
  }

  [Test]
  public async Task Wrapper_WithNoCascadedMessage_ReportsWhatTheWrappedEnvelopeReportsAsync() {
    var inner = _envelope();
    var storedId = MessageId.New();
    inner.StoredMessageId = storedId;
    IMessageEnvelope wrapper = new CascadeEnvelopeWrapper(inner);

    await Assert.That(wrapper.EmissionCause).IsEqualTo(storedId);
  }

  [Test]
  public async Task Wrapper_HandedToTheReceptorsOfACascadedMessage_ReportsThatMessagesIdAsync() {
    var inner = _envelope();
    var cascaded = MessageId.New();
    IMessageEnvelope wrapper = new CascadeEnvelopeWrapper(inner) { CascadedMessageId = cascaded };

    await Assert.That(wrapper.EmissionCause).IsEqualTo(cascaded)
      .Because("what the cascaded message's receptors return is caused by it, not by the wrapped message, which is its parent");
    await Assert.That(wrapper.MessageId).IsEqualTo(inner.MessageId);
  }

  private static MessageEnvelope<string> _envelope() => new() {
    MessageId = MessageId.New(),
    Payload = "handled",
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Timestamp = DateTimeOffset.UnixEpoch,
        CorrelationId = CorrelationId.New(),
        CausationId = MessageId.New(),
      },
    ],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };

  /// <summary>An envelope from outside the library: it implements only what the interface requires.</summary>
  private sealed class MinimalEnvelope : IMessageEnvelope {
    public int Version => 1;
    public MessageDispatchContext DispatchContext { get; } = new() { Mode = DispatchModes.Local, Source = MessageSource.Local };
    public MessageId MessageId { get; } = MessageId.New();
    public object Payload => "payload";
    public List<MessageHop> Hops { get; } = [];
    public void AddHop(MessageHop hop) => Hops.Add(hop);
    public DateTimeOffset GetMessageTimestamp() => DateTimeOffset.UnixEpoch;
    public CorrelationId? GetCorrelationId() => null;
    public MessageId? GetCausationId() => null;
    public JsonElement? GetMetadata(string key) => null;
    public ScopeContext? GetCurrentScope() => null;
    [Obsolete("Use GetCurrentScope() instead.")]
    public SecurityContext? GetCurrentSecurityContext() => null;
  }
}
