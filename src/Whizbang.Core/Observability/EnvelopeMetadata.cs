// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metadata structure for serializing envelope metadata to JSONB.
/// Contains MessageId and Hops - serialized directly by System.Text.Json.
/// Public for AOT source generation, but not intended for external use.
/// </summary>
/// <tests>tests/Whizbang.Core.Tests/Generated/InfrastructureJsonContextTests.cs:InfrastructureJsonContext_SerializesEnvelopeMetadata_Async</tests>
public sealed class EnvelopeMetadata {
  /// <summary>The unique identifier for the message this metadata belongs to.</summary>
  /// <remarks>
  /// Not required when read: a stored row leaves the message id out when it equals the row's event id (#2323), and
  /// readers take it from the row through <see cref="MessageIdOf"/>. Every writer still sets it.
  /// </remarks>
  /// <docs>data/event-store#row-values</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeMetadataRowValuesTests.cs:Read_MetadataWithoutAMessageId_ReadsTheRest_AndTheMessageIdIsTheRowsEventIdAsync</tests>
  public MessageId MessageId { get; init; }
  /// <summary>The ordered list of hops recording the message's journey through the system.</summary>
  public required List<MessageHop> Hops { get; init; }
  /// <summary>
  /// Dispatch context describing how the message was dispatched (mode + source).
  /// Nullable for backward compatibility with v1 events stored before this field existed.
  /// </summary>
  [System.Text.Json.Serialization.JsonPropertyName("dc")]
  public MessageDispatchContext? DispatchContext { get; init; }

  /// <summary>
  /// Per-receptor invocation records captured after each receptor fires. Parallel to
  /// <see cref="Hops"/>: hops describe the message's journey across services; these records
  /// describe which receptors ran against this specific message. Nullable for backward
  /// compatibility with envelopes persisted before this field existed.
  /// </summary>
  /// <remarks>
  /// NOT consulted by security, scope, source-service, or trace-context extraction —
  /// those walk <see cref="Hops"/> only. This list exists solely for the
  /// <see cref="Messaging.IReceptorDedupStore">receptor deduplication</see> guardrail.
  /// </remarks>
  [System.Text.Json.Serialization.JsonPropertyName("rin")]
  public List<ReceptorInvocationRecord>? ReceptorInvocations { get; set; }

  /// <summary>
  /// TTL in seconds for a <see cref="Attributes.Destruction.AfterTtl"/> ephemeral event, stamped at dispatch
  /// (the same seam that derives the ephemeral flag). Rides the event into <c>wh_event_body.metadata</c>,
  /// where the emit chain materialises the absolute expiry as <c>created_at + ttl</c> (anchored to the event's
  /// authoritative DB creation timestamp + DB clock, NOT the C# dispatch moment) and the reaper reads that as
  /// the age-based reap floor. Null for Sourced and WhenConsumed events (no TTL).
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  [System.Text.Json.Serialization.JsonPropertyName("ett")]
  public int? EphemeralTtlSeconds { get; init; }

  /// <summary>
  /// The key of a superseding event (<c>[Superseding]</c>, <c>[SupersedingKey]</c>), stamped at dispatch and on receipt.
  /// The emit chains copy it into <c>wh_event_store.supersede_key</c> for an event flagged
  /// <c>EventFlags.Superseding</c>. Empty for a superseding type that declares no key; null otherwise.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#the-key</docs>
  [System.Text.Json.Serialization.JsonPropertyName("sk")]
  public string? SupersedingKey { get; init; }

  /// <summary>
  /// The superseding group of a superseding event (<c>[Superseding(Group = "...")]</c>, #2124), stamped beside
  /// <see cref="SupersedingKey"/>. The emit chains copy it into <c>wh_event_store.supersede_group</c> for an event flagged
  /// <c>EventFlags.Superseding</c>. Null for an ungrouped type, which the store matches by its event type.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#superseding-groups</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeMetadataSlimFormTests.cs:ToSlim_KeepsWhatReadersTakeFromAStoredEventAsync</tests>
  [System.Text.Json.Serialization.JsonPropertyName("sg")]
  public string? SupersedingGroup { get; init; }

  /// <summary>
  /// The subjects a protected event's values belong to (#2850), stamped at dispatch and on receipt from its
  /// <c>[DataSubjectId]</c> members. The emit chains copy it into <c>wh_event_store.subject_ids</c>, the erasure locator.
  /// Null for an event with nothing protected.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedPayloadEntryPointTests.cs:EnvelopeMetadata_CarriesTheSubjectIds_AsDs_ThroughTheSlimFormAsync</tests>
  [System.Text.Json.Serialization.JsonPropertyName("ds")]
  public List<Guid>? SubjectIds { get; init; }

  /// <summary>
  /// Which version of which message the stored payload was written as (#3372), as its envelope carried it, or null when that
  /// is not known, which is not the same as version 1.
  /// </summary>
  /// <docs>fundamentals/events/message-contract-versions</docs>
  [System.Text.Json.Serialization.JsonPropertyName("cv")]
  [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
  public MessageContractStamp? Contract { get; init; }

  /// <summary>
  /// The message id of a stored event: the one its metadata holds, or, when the row left it out because it equals the
  /// row's event id (#2323), the event id.
  /// </summary>
  /// <param name="metadata">The row's metadata, or null for a row read without it.</param>
  /// <param name="eventId">The row's event id (<c>wh_event_store.event_id</c>).</param>
  /// <returns>The message id the event was written with.</returns>
  /// <docs>data/event-store#row-values</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeMetadataRowValuesTests.cs</tests>
  public static MessageId MessageIdOf(EnvelopeMetadata? metadata, Guid eventId) =>
    metadata is not null && metadata.MessageId.Value != Guid.Empty ? metadata.MessageId : new MessageId(eventId);

  /// <summary>
  /// The slim stored form: what readers take from a stored event, and nothing else. It keeps the message id, the
  /// ephemeral TTL, the superseding key, and one Current hop carrying the message timestamp, correlation id, causation
  /// id, stream id and trace parent as the first hop holds them (where readers take them from), and the scope folded over
  /// every Current hop. The write paths build the same form in SQL (<c>_wh_slim_event_metadata</c>, migration 285).
  /// </summary>
  /// <remarks>
  /// Dispatch context, receptor invocations, the service instance, caller information, topic,
  /// partition, sequence, execution strategy, duration, policy trail, the hop metadata dictionary and causation hops
  /// are dropped: they matter while a message is delivered and are kept on the outbox and inbox rows for that.
  /// The hop's service instance is <see cref="ServiceInstanceInfo.Unknown"/>, which the hop writer leaves out.
  /// </remarks>
  /// <returns>A new metadata object in the slim form.</returns>
  /// <docs>messaging/message-envelopes#stored-form</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeMetadataSlimFormTests.cs</tests>
  public EnvelopeMetadata ToSlim() {
    if (Hops.Count == 0) {
      return new EnvelopeMetadata {
        MessageId = MessageId,
        Hops = [],
        EphemeralTtlSeconds = EphemeralTtlSeconds,
        SupersedingKey = SupersedingKey,
        SupersedingGroup = SupersedingGroup,
        SubjectIds = SubjectIds,
        Contract = Contract,
      };
    }

    ScopeContext? scope = null;
    foreach (var hop in Hops) {
      if (hop.Type == HopType.Current && hop.Scope is not null) {
        scope = hop.Scope.ApplyTo(scope);
      }
    }

    var first = Hops[0];
    return new EnvelopeMetadata {
      MessageId = MessageId,
      EphemeralTtlSeconds = EphemeralTtlSeconds,
      SupersedingKey = SupersedingKey,
      SupersedingGroup = SupersedingGroup,
      SubjectIds = SubjectIds,
      Contract = Contract,
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Timestamp = first.Timestamp,
          CorrelationId = first.CorrelationId,
          CausationId = first.CausationId,
          StreamId = first.StreamId,
          // #1725: the first hop's trace parent, so perspective and perspective-stage receptor spans keep joining the
          // trace the event started in.
          TraceParent = first.TraceParent,
          Scope = scope is null ? null : ScopeDelta.CreateDelta(null, scope),
        },
      ],
    };
  }
}
