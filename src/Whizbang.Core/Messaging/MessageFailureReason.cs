// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureReasonTests.cs:MessageFailureReason_HasExpectedValuesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureReasonTests.cs:MessageFailureReason_CanConvertToIntAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureReasonTests.cs:MessageFailureReason_CanConvertFromIntAsync</tests>
/// Classifies the reason a message failed processing.
/// Enables typed filtering and handling of different failure scenarios.
/// </summary>
public enum MessageFailureReason {
  /// <summary>
  /// No failure - message processed successfully.
  /// </summary>
  None = 0,

  /// <summary>
  /// Transport is not connected/ready to publish messages.
  /// Message is buffered awaiting transport readiness.
  /// </summary>
  TransportNotReady = 1,

  /// <summary>
  /// Transport exception occurred (e.g., ServiceBusException).
  /// Indicates connectivity or service issues with the message broker.
  /// </summary>
  TransportException = 2,

  /// <summary>
  /// JSON serialization/deserialization failed.
  /// Message payload may be malformed or incompatible with schema.
  /// </summary>
  SerializationError = 3,

  /// <summary>
  /// Message validation failed.
  /// Message payload does not meet validation requirements.
  /// </summary>
  ValidationError = 4,

  /// <summary>
  /// Maximum retry attempts exceeded.
  /// Message has been tried too many times without success.
  /// </summary>
  MaxAttemptsExceeded = 5,

  /// <summary>
  /// Message held in buffer too long without successful publish.
  /// Lease could not be renewed or max hold time exceeded.
  /// </summary>
  LeaseExpired = 6,

  /// <summary>
  /// Event storage failed in wh_event_store.
  /// Event could not be persisted to the event store (non-idempotent failure).
  /// </summary>
  EventStorageFailure = 7,

  /// <summary>
  /// Broker-side throttling (e.g., Azure Service Bus ServiceBusy 50009, RabbitMQ flow-control,
  /// connection.blocked). Distinguished from <see cref="TransportException"/> so dashboards
  /// can separate "we're going faster than the namespace tier can absorb" from "the broker is
  /// down or auth is broken." Retry semantics are typically the same — back off and try again —
  /// but the operational response differs (raise the tier / upgrade Premium MUs vs. fix the
  /// outage).
  /// </summary>
  Throttled = 8,

  /// <summary>
  /// Establishing the message security context (via
  /// <see cref="Whizbang.Core.Security.IMessageSecurityContextProvider"/>.EstablishContextAsync)
  /// hung past the worker's configured timeout. Distinguishes upstream
  /// extractor hangs (tenant lookup, role-resolution service timeout, etc.)
  /// from actual transport / serialization / business-logic failures.
  /// </summary>
  /// <remarks>
  /// Introduced in Slice 5a of release/v0.647.0-alpha.1 after a consumer's
  /// production stuck-row pattern was traced to the consumer's
  /// <c>IMessageSecurityContextProvider</c> implementation hanging
  /// indefinitely on a test-pattern tenant id. See
  /// operations/dead-letter-queue/internal-dlq doc page.
  /// </remarks>
  SecurityContextEstablishmentFailure = 10,

  /// <summary>
  /// Producer wrote a row whose <c>stream_id</c> is the all-zeros UUID
  /// (<c>Guid.Empty</c>, distinct from NULL). Under
  /// <see cref="Whizbang.Core.Configuration.EmptyStreamIdPolicy.DeadLetter"/>
  /// or <see cref="Whizbang.Core.Configuration.EmptyStreamIdPolicy.Purge"/>,
  /// the coordinator stamps this reason on the row to give operators a
  /// grep-able code distinct from generic transport / serialization failures.
  /// </summary>
  /// <remarks>
  /// Introduced in v0.657 after a production silent-stuck forensic investigation.
  /// See operations/configuration/empty-stream-id-policy.
  /// </remarks>
  EmptyStreamId = 11,

  /// <summary>
  /// The serialized envelope exceeds the destination transport's
  /// <see cref="Whizbang.Core.Transports.ITransport.MaxMessageSizeBytes"/>
  /// AND no post-serialize hook (e.g., body offload / claim-check) substituted
  /// the body with a smaller wire envelope. The publish strategy raises this
  /// pre-flight so the outbox row stays put and ops can react — register a
  /// body-offload provider, raise the transport tier, or trim the payload.
  /// </summary>
  /// <remarks>
  /// Distinct from <see cref="TransportException"/> because the wire-send
  /// never happened; the transport hasn't been reached. Distinct from
  /// <see cref="SerializationError"/> because serialization succeeded — the
  /// payload is just larger than the broker will accept.
  /// </remarks>
  MessageBodyTooLarge = 12,

  /// <summary>
  /// An incoming wire message carried a body claim (<c>whizbang.is-claim</c>
  /// header) referencing a provider name that has no
  /// <see cref="Whizbang.Core.Offloads.IMessageBodyStore"/> registered.
  /// Receiver MUST dead-letter — silently dropping the message would lose
  /// the event; processing without the body would skip the actual payload.
  /// </summary>
  /// <remarks>
  /// Indicates a misconfiguration: the sender registered a provider name the
  /// receiver doesn't know. Fix by registering the matching
  /// <c>AddWhizbang*Offload(name)</c> on the receiver service.
  /// </remarks>
  BodyClaimProviderUnknown = 13,

  /// <summary>
  /// A body claim downloaded successfully but its SHA-256 content hash did
  /// NOT match the hash on the claim ticket. Indicates either storage
  /// corruption, a man-in-the-middle modification, or a provider bug.
  /// Receiver MUST dead-letter to prevent processing a payload the sender
  /// did not write.
  /// </summary>
  BodyClaimIntegrityFailure = 14,

  /// <summary>
  /// A composite event (<see cref="Whizbang.Core.Minting.ICompositeEvent"/>)
  /// yielded more inner events than its
  /// <see cref="Whizbang.Core.Minting.ICompositeEvent.MaxInnerEventsAllowed"/>
  /// cap. The receiver refuses to expand it — likely a producer bug
  /// (runaway enumerator, accidentally-nested composites).
  /// </summary>
  CompositeInnerEventLimitExceeded = 15,

  /// <summary>
  /// A composite event failed to expand at the receiver — either an
  /// inner event raised during enumeration, or the all-or-nothing
  /// event-store append rolled back. The whole composite is rejected
  /// (no partial inner events recorded).
  /// </summary>
  CompositeExpansionFailure = 16,

  /// <summary>
  /// The message was dead-lettered at the BROKER (delivery-attempt exhaustion, session churn,
  /// a build that could not deserialize it) and imported into <c>wh_dead_letters</c> by the
  /// transport dead-letter drain — custody transferred from the broker's opaque bucket to the
  /// recovery flow. The broker's own reason/description are preserved in <c>error_text</c>.
  /// </summary>
  BrokerDeadLetter = 17,

  /// <summary>
  /// The poison detector (topology arc phase 8.5) quarantined the message: this service has
  /// durably observed the same message id past the configured bound without ever settling it.
  /// <para>
  /// Distinct from <see cref="MaxAttemptsExceeded"/>, which counts PROCESSING attempts on a
  /// claimed row. This reason counts REDELIVERIES — the broker handing the same message back
  /// because the consumer died before acking. On session-enabled entities that loop increments no
  /// broker counter at all, so nothing else bounds it.
  /// </para>
  /// </summary>
  PoisonRedeliveryLoop = 18,

  /// <summary>
  /// A body claim carries a cipher descriptor whose cipher name the receiver has not registered
  /// (issue #704). The stored bytes verified against the claim hash but cannot be opened here.
  /// Fix by registering the matching <c>AddWhizbangMessageBodyCipher</c> /
  /// <c>AddWhizbangAesGcmBodyCipher</c> on the receiver with the same name and key.
  /// </summary>
  BodyClaimCipherUnknown = 19,

  /// <summary>
  /// The message's payload is larger than the limit that applies to it. Not retried: the same message is the
  /// same size every time. Recorded with the error code <c>WHIZ-PAYLOAD-TOO-LARGE</c> and both sizes.
  /// </summary>
  /// <docs>fundamentals/messages/payload-size-limit</docs>
  MessagePayloadTooLarge = 20,

  /// <summary>
  /// A body claim arrived with no cipher descriptor at a receiver that requires sealed bodies
  /// (<c>MessageBodyOffloadOptions.RequireSealedBodies</c>). Refused before the body is fetched. Fix by
  /// configuring a cipher on the sender, or leave the option off until every sender seals.
  /// </summary>
  /// <docs>fundamentals/offloads/message-body-store</docs>
  BodyClaimUnsealed = 21,

  /// <summary>
  /// The event would have made its stream hold both ephemeral and Sourced events (diagnostic <c>WHIZ133</c>), so the
  /// step that copies events into the event store refused it and dead-lettered the row. Not retried: the same event on
  /// the same stream is refused every time. The fix is in the producer: publish the ephemeral events on a stream of
  /// their own. The recorded error text starts with <c>WHIZ133</c> and names the stream, the refused event's type and
  /// the kind the stream holds.
  /// </summary>
  /// <docs>operations/diagnostics/whiz133</docs>
  MixedStreamRefused = 22,

  /// <summary>
  /// The outbox message was accepted by the producer-side batcher (an event a receptor returned, or one it published)
  /// and could not be stored in the outbox: the store kept failing with a transient database failure until its
  /// attempts ran out, failed with an error a retry cannot fix, or was abandoned by a stop past its deadline. The dead
  /// letter holds the whole message, and recovery stores it through the outbox store as if it had just been sent
  /// (#1871). The recorded error text is the store's last failure.
  /// </summary>
  /// <docs>extending/internals/outbox-batch-strategy#when-a-flush-fails</docs>
  OutboxStoreFailed = 23,

  /// <summary>
  /// The inbox message was accepted by the inbox batcher and could not be stored in the inbox: the store kept failing
  /// with a transient database failure until its attempts ran out, failed with an error a retry cannot fix, or was
  /// abandoned by a stop past its deadline. The batcher had already accepted it, so its broker may never deliver it
  /// again. The dead letter holds the message's envelope, and recovery stores it through the inbox store as a delivery
  /// of the same envelope is stored (#1885). The recorded error text is the store's last failure.
  /// </summary>
  /// <docs>extending/internals/inbox-batch-strategy#when-a-flush-fails</docs>
  InboxStoreFailed = 24,

  /// <summary>
  /// The event's stream is sealed (finalized, or ended by a terminal event), so the step that copies events into the
  /// event store refused it and dead-lettered the row; the other events of the same write were stored. Not retried: a
  /// sealed stream refuses the same event every time. The recorded error text is the refusal the store words for
  /// <see cref="StreamSealedException"/>: the stream, when it was sealed and why.
  /// </summary>
  /// <docs>fundamentals/events/stream-end-of-life#a-sealed-stream-refuses-appends</docs>
  StreamSealed = 25,

  /// <summary>
  /// The event's stream is archived whole and its type's <see cref="Archival.AppendToArchivedPolicy"/> is
  /// <see cref="Archival.AppendToArchivedPolicy.Refuse"/>, so the step that copies events into the event store refused it
  /// and dead-lettered the row; the other events of the same write were stored. Not retried: an archived stream refuses
  /// the same event every time until it is restored. The recorded error text is the refusal the store words for
  /// <see cref="Archival.StreamArchivedException"/>: the stream and the version its archive reaches.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#appending-to-an-archived-stream</docs>
  StreamArchived = 26,

  /// <summary>
  /// The event's stream is archived whole and its type's <see cref="Archival.AppendToArchivedPolicy"/> is
  /// <see cref="Archival.AppendToArchivedPolicy.AutoRestore"/>: the event was dead-lettered, the stream's restore was
  /// queued in the same transaction, and the dead letter is held by that restore request. Once a maintenance step has
  /// restored the stream, the dead letter is made due and the recovery worker redrives it; a restore that fails leaves it
  /// held for review with the request's error.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#restore-requests</docs>
  AwaitingRestore = 27,

  /// <summary>
  /// A receptor interceptor denied a receptor this message would have run with <c>DeniedAction.DeadLetter</c>, so the
  /// inbox worker moved the row to the dead-letter store before completing it, and no receptor ran. Not retried: the
  /// same message under the same scope is denied the same way every time. The recorded error text names the receptor
  /// and the interceptor's reason.
  /// </summary>
  /// <docs>fundamentals/security/security#receptor-permission-gate</docs>
  ReceptorDenied = 28,

  /// <summary>
  /// A receptor interceptor denied a receptor this message would have run with <c>DeniedAction.Quarantine</c>. The row
  /// is held in the dead-letter store under this reason, apart from failures, for review; no receptor ran and the rest
  /// of the stream is not blocked. Recover it through the dead-letter recovery flow once the denial is resolved.
  /// </summary>
  /// <docs>fundamentals/security/security#receptor-permission-gate</docs>
  ReceptorQuarantined = 29,

  /// <summary>
  /// Not a failure: a state an inbox row shows while it waits. The row is an event received after an earlier event of
  /// its stream that is not yet in the event store and that this instance does not hold, so the step that copies events
  /// into the event store holds it back, unstored and undispatched, until that earlier event (the stream's head) is
  /// stored; stored events keep the producer's order. The store writes it on <c>wh_inbox_state.failure_reason</c> with
  /// an error naming the stream and when the wait began, charges no attempt for the wait, and clears both when the row
  /// is stored. A lease that runs out while the row waits is recorded as this wait, never as a dispatch that ended
  /// without an outcome. A row that waits a long time points at the head: a peer that holds it, or a head that is
  /// failing. Only a row an instance already leases is marked so: a claim leases nothing behind a head it cannot take
  /// (#3325), and writes nothing to the rows it leaves there. <c>wh_report_inbox_rows_awaiting_head</c> reports those,
  /// with the head and what holds it.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/claim-loop#a-row-waiting-for-its-stream-head</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:StorePass_ARowTheInstanceHoldsBehindAPeersHead_RecordsTheWait_AndClearsItOnceStoredAsync</tests>
  AwaitingStreamHead = 30,

  /// <summary>
  /// The stored event a perspective work row names has no body: its pointer row is in the event store and its body is
  /// not, which is an ephemeral event whose body the reap deleted past its retention (#2591). The row is failed with an
  /// error naming the perspective, the stream and the event, retried a bounded number of times
  /// (<c>MaxPerspectiveEventAttempts</c>) and then dead-lettered; the other rows of its batch are applied.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.cs</tests>
  EventBodyMissing = 31,

  /// <summary>
  /// Not a failure: a state an inbox row shows while it waits. The row is a received order-critical event
  /// (<see cref="SequenceIntegrity.UntilStamped"/>) whose producer named the event of its stream that went out before it,
  /// of a type this service consumes, and that event is not stored here yet: the transport delivered the two out of order
  /// (#1627). The step that copies events into the event store holds the row back, unstored and undispatched, until the
  /// predecessor is stored or the event's gap wait runs out, whichever comes first; the rows of its stream behind it wait
  /// with it, showing <see cref="AwaitingStreamHead"/>. The error names the predecessor's position and when the wait ends;
  /// the wait is charged no attempt, and both clear when the row is stored. A row that shows it for its whole gap wait
  /// points at a predecessor that was lost, filtered or is failing at the producer; the event then proceeds and the
  /// rewind corrects the read model when the predecessor arrives.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:Reordered_TheEventWaits_UntilItsPredecessorArrives_ThenBothAreStoredInTheOriginsOrderAsync</tests>
  AwaitingPredecessor = 32,

  /// <summary>
  /// The handling's append named the stream version its unit of work read, and the stream had moved since: another writer
  /// appended between the read and the commit (#2659). Nothing of the attempt was stored; the message is delivered again,
  /// and its next handling reads the stream again.
  /// </summary>
  /// <docs>fundamentals/event-store/optimistic-concurrency#through-the-inbox</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamModels/StreamModelConcurrencyIntegrationTests.cs:AnInboxDeliveryThatLostTheRace_FailsItsAttempt_AndItsRedeliveryReadsAgainAndAppendsAsync</tests>
  StreamVersionConflict = 33,

  /// <summary>
  /// The message's id was derived (from its handling, or its composite) and the store already held that id for a different
  /// emission: the two derivations' fingerprints differ (#2832). Deduplicating it would have lost it silently, so it was
  /// refused and kept here for review. A retry of the same emission is never refused.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionSqlTests.cs</tests>
  DerivedIdCollision = 34,

  /// <summary>
  /// The receiver's security policy requires a security context and the message carries none it can establish one from
  /// (a <see cref="Whizbang.Core.Security.Exceptions.SecurityContextRequiredException"/>), so the inbox worker moved the
  /// row to the dead-letter store at its first refusal, before any receptor ran (#3079). Not retried: the same stored
  /// envelope is refused the same way every time, so recovery holds it for review. The fix is at the sender, which must
  /// send it with a context (<c>AsSystem()</c>, a tenant, or the caller's own), or in the receiver's policy (the type's
  /// exemption). Distinct from <see cref="SecurityContextEstablishmentFailure"/>, a timeout, which is transient.
  /// </summary>
  /// <docs>fundamentals/security/message-security#exceptions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerSecurityContextRequiredTests.cs:AMissingRequiredContext_DeadLettersAsSecurityContextRequired_NotMaxAttemptsAsync</tests>
  SecurityContextRequired = 35,

  /// <summary>
  /// The payload could not be read because the build that received it has no serializer registration for its type: the
  /// stored type name resolves to no registered type, or a type it needs has no JSON metadata in any registered context
  /// (#3220). The gap is in the build, not in the message: the same bytes read on a build that registers the type. Recovery
  /// holds it on the build that dead-lettered it, where a retry fails the same way, and the first start of a later build
  /// replays it once with no operator action (<c>DeadLetterRecoveryOptions.ReplayMissingRegistrationsAfterDeploy</c>); a
  /// replay that fails the same way is held for review and never replayed again. A payload the serializer refuses as
  /// malformed is <see cref="SerializationError"/>, which stays held for review.
  /// </summary>
  /// <docs>operations/dead-letter-queue/recovery#a-missing-registration-is-replayed-after-a-deploy</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerUndeserializablePayloadTests.cs:Dispatch_UnregisteredMessageType_DeadLettersWithBody_AndNeverCompletesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MissingRegistrationReplayIntegrationTests.cs:AMessageDeadLetteredForAMissingRegistration_IsHandledAfterTheFixedBuildStarts_WithNoOperatorActionAsync</tests>
  SerializerRegistrationMissing = 36,

  /// <summary>
  /// The payload was written as a later version of its message than this build has, and this build can't read it (#3375).
  /// Nothing is wrong with the message or the build: a service that sends the message was deployed first. Recovery holds it,
  /// and the first start of a build that has the version releases it, however many deploys that takes. An event is stored as
  /// it was received meanwhile, and only what reads it here waits.
  /// </summary>
  /// <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaterVersionReleaseSqlTests.cs</tests>
  WrittenByALaterVersion = 37,

  /// <summary>
  /// Unclassified error - reason not determined. Numbered far above the classified reasons so a
  /// new one can be appended without moving it, and last so the members read in value order.
  /// </summary>
  Unknown = 99
}
