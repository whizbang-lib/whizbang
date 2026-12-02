// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Whizbang.Core.Observability;

namespace Whizbang.Sagas.Generated;

/// <summary>
/// AOT-safe <see cref="JsonSerializerContext"/> for the runtime event types
/// Whizbang.Sagas itself publishes via the framework's
/// <see cref="Services.ISagaEventEmitter"/>. Consumers don't reference these
/// types directly (their per-saga generated contracts cover all the
/// lifecycle events), so the per-consumer <c>MessageJsonContextGenerator</c>
/// never sees them — the framework MUST own its own context or every
/// consumer trips a <code>JsonTypeInfo metadata for type ... was not
/// provided</code> failure the first time
/// <c>BaseSagaService.InitiateSagaAsync</c> publishes the auto-armed
/// watchdog tick.
/// </summary>
/// <remarks>
/// Registered with <see cref="Core.Serialization.JsonContextRegistry"/>
/// at assembly load via <see cref="SagasJsonContextInitializer"/>'s
/// <c>[ModuleInitializer]</c>. Add new entries here whenever Whizbang.Sagas
/// gains a new framework-published runtime event type — never expect
/// consumers to register framework-internal types in their own contexts.
/// </remarks>
/// <docs>fundamentals/sagas/completion-orchestration</docs>
// Bare event type — required for the saga emitter's PublishAsync<T> path.
[JsonSerializable(typeof(SagaCompletionWatchdogTickEvent))]
// Strongly-typed envelope wrapper — required for the transport consumer side
// (Service Bus / RabbitMQ) which receives `MessageEnvelope<T>` JSON and resolves
// the concrete generic via JsonTypeInfo. Without it, transport consumers throw
// `JsonTypeInfo metadata for type 'Whizbang.Core.Observability.MessageEnvelope`1[…]'
// was not provided` at watchdog-tick receive time.
[JsonSerializable(typeof(MessageEnvelope<SagaCompletionWatchdogTickEvent>))]
// SagaCompletionStalledEvent: bare + envelope. Emitted by
// BaseSagaService.TryRecoverViaWatchdogTickAsync when the stall limit is
// reached. Same publish path as the watchdog tick, so the same pair of
// registrations is needed for publish + transport-consume.
[JsonSerializable(typeof(SagaCompletionStalledEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaCompletionStalledEvent>))]
// SagaContinuationRequestedEvent — bare + envelope. Emitted by
// BaseSagaService.CompleteSagaAsync for each declared continuation whose trigger
// matches the final status. The request crosses the transport like any other
// framework-published saga event, so it needs the same pair.
[JsonSerializable(typeof(SagaContinuationRequestedEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaContinuationRequestedEvent>))]
[JsonSerializable(typeof(SagaCommittedEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaCommittedEvent>))]
[JsonSerializable(typeof(SagaRolledBackEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaRolledBackEvent>))]
[JsonSerializable(typeof(SagaClosedEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaClosedEvent>))]
[JsonSerializable(typeof(SagaCanceledEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaCanceledEvent>))]
[JsonSerializable(typeof(SagaAbandonedEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaAbandonedEvent>))]
[JsonSerializable(typeof(SagaAbandonDeadlineEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaAbandonDeadlineEvent>))]
// The reclaim trigger (#2695) is scheduled and received by the saga's own service, like the deadline.
[JsonSerializable(typeof(SagaReclaimDueEvent))]
[JsonSerializable(typeof(MessageEnvelope<SagaReclaimDueEvent>))]
// The cross-service cancel and its answer (#2694) cross the outbox, the transport and the inbox.
[JsonSerializable(typeof(CancelSagaCommand))]
[JsonSerializable(typeof(MessageEnvelope<CancelSagaCommand>))]
[JsonSerializable(typeof(SagaCancelAccepted))]
[JsonSerializable(typeof(MessageEnvelope<SagaCancelAccepted>))]
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public partial class SagasJsonContext : JsonSerializerContext;
